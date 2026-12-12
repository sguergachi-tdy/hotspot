using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Hotspot.Tray;

/// <summary>The outcome of one kill attempt: whether the process ended, and a short terminal-style line saying so.</summary>
internal readonly record struct KillResult(bool Killed, string Message);

/// <summary>
/// Ends the live suspect process, and only that exact instance: the collector's PID plus creation time must still match,
/// the image name must still be the blamed one, and critical, protected, elevated, system and Hotspot's own processes are refused.
/// The tray runs without admin, so Windows itself denies anything the user could not end in Task Manager. Every attempt is logged.
/// </summary>
internal static class ProcessKiller
{
    /// <summary>PIDs 0 (Idle) and 4 (System), and anything below, are never user processes.</summary>
    private const int MaxSystemPid = 4;
    private const uint ProcessTerminate = 0x0001;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x00100000;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidParameter = 87;
    private const uint StillActive = 259;
    private const uint WaitObject0 = 0;
    /// <summary>Exit code reported by the killed process, as Task Manager uses.</summary>
    private const uint KilledExitCode = 1;
    private const int ExitWaitMs = 2000;
    private const int MaxPathChars = 32768;
    private static readonly string[] HotspotImages = ["hotspotd.exe", "HotspotTray.exe"];

    /// <summary>Whether a finding blames one specific, identifiable user process that Hotspot may offer to end.</summary>
    public static bool CanTarget(FindingRow? finding) =>
        finding is { BlamesProcess: true, Pid: > MaxSystemPid, Created: > 0 }
        && finding.Culprit is not ("system" or "unknown" or "System" or "")
        && finding.Pid != Environment.ProcessId
        && !IsHotspot(finding.Culprit);

    /// <summary>Reads the image and creation time from the same process handle for a window's owner.</summary>
    public static FindingRow? IdentifyWindowOwner(int pid)
    {
        if (pid <= MaxSystemPid) return null;
        using SafeProcessHandle handle = Native.OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
        if (handle.IsInvalid || !Native.GetProcessTimes(handle, out long created, out _, out _, out _)) return null;
        string image = ImageName(handle);
        return image.Length == 0 ? null : new FindingRow
        {
            Category = "hung-window", Culprit = image, Pid = pid, Created = created,
            Detail = "Windows reports this app is not responding."
        };
    }

    /// <summary>Whether the finding's exact process instance (PID, creation time and image) is still running; never throws.</summary>
    public static bool IsRunning(FindingRow finding)
    {
        using SafeProcessHandle handle = Native.OpenProcess(ProcessQueryLimitedInformation, false, (uint)finding.Pid);
        return !handle.IsInvalid
            && Native.GetProcessTimes(handle, out long created, out _, out _, out _) && created == finding.Created
            && Native.GetExitCodeProcess(handle, out uint code) && code == StillActive
            && string.Equals(ImageName(handle), finding.Culprit, StringComparison.OrdinalIgnoreCase);
    }
    /// <summary>Ends the finding's exact process instance and waits briefly for it to exit; never throws.</summary>
    public static KillResult Kill(FindingRow finding)
    {
        KillResult result = Attempt(finding);
        TrayLog.Write($"kill {finding.Pid} {finding.Culprit} ({finding.Category}: {finding.Detail.Trim()}): {result.Message}");
        return result;
    }

    /// <summary>One guarded attempt; each refusal names its reason.</summary>
    private static KillResult Attempt(FindingRow finding)
    {
        if (!CanTarget(finding)) return Refused("not a user process");
        using SafeProcessHandle handle = Native.OpenProcess(ProcessTerminate | ProcessQueryLimitedInformation | Synchronize, false, (uint)finding.Pid);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            return error switch
            {
                ErrorInvalidParameter => Refused("no such process (already exited)"),
                ErrorAccessDenied => Refused("access denied (protected, elevated, or another user's)"),
                _ => Refused($"cannot open process (error {error})")
            };
        }
        if (!Native.GetProcessTimes(handle, out long created, out _, out _, out _)) return Refused($"cannot verify process (error {Marshal.GetLastPInvokeError()})");
        if (created != finding.Created) return Refused("PID reused by another process");
        if (Native.GetExitCodeProcess(handle, out uint code) && code != StillActive) return Refused("no such process (already exited)");
        string image = ImageName(handle);
        if (!string.Equals(image, finding.Culprit, StringComparison.OrdinalIgnoreCase)) return Refused($"image changed ({(image.Length > 0 ? image : "unknown")})");
        if (IsHotspot(image)) return Refused("refusing to terminate Hotspot");
        if (!Native.IsProcessCritical(handle, out bool critical)) return Refused($"cannot check criticality (error {Marshal.GetLastPInvokeError()})");
        if (critical) return Refused("critical system process");
        if (!Native.TerminateProcess(handle, KilledExitCode))
        {
            int error = Marshal.GetLastPInvokeError();
            return Refused(error == ErrorAccessDenied ? "access denied (protected or needs admin)" : $"terminate failed (error {error})");
        }
        return Native.WaitForSingleObject(handle, ExitWaitMs) == WaitObject0
            ? new KillResult(true, $"terminated {finding.Pid} {finding.Culprit}")
            : new KillResult(false, $"terminate: {finding.Pid} still exiting");
    }

    /// <summary>A failed attempt in the shell's "command: reason" form.</summary>
    private static KillResult Refused(string reason) => new(false, $"terminate: {reason}");

    /// <summary>Whether an image name is Hotspot's collector or tray, including this tray under any file name.</summary>
    private static bool IsHotspot(string image) =>
        HotspotImages.Contains(image, StringComparer.OrdinalIgnoreCase)
        || string.Equals(image, Path.GetFileName(Environment.ProcessPath), StringComparison.OrdinalIgnoreCase);

    /// <summary>The opened process's executable file name, or empty when Windows won't say.</summary>
    private static string ImageName(SafeProcessHandle handle)
    {
        var path = new StringBuilder(MaxPathChars);
        int length = path.Capacity;
        return Native.QueryFullProcessImageName(handle, 0, path, ref length) ? Path.GetFileName(path.ToString(0, length)) : "";
    }

    private static class Native
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int length);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsProcessCritical(SafeProcessHandle process, [MarshalAs(UnmanagedType.Bool)] out bool critical);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(SafeProcessHandle handle, int milliseconds);
    }
}
