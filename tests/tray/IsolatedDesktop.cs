using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Hotspot.Tray;

/// <summary>Runs GUI checks on a private desktop so user input cannot hide their test windows.</summary>
internal static class IsolatedDesktop
{
    public const string ChildArgument = "--isolated-desktop";
    private const uint DesktopAllAccess = 0x000F01FF;
    private const uint StartUseStandardHandles = 0x00000100;
    private const uint CreateNoWindow = 0x08000000;
    private const uint Infinite = 0xFFFFFFFF;
    private const uint WaitSucceeded = 0;
    private const int StandardInput = -10, StandardOutput = -11, StandardError = -12;

    /// <summary>Starts the current test executable on an unseen desktop and returns its real exit code.</summary>
    public static int Run()
    {
        string name = $"HotspotTrayTests-{Environment.ProcessId}";
        IntPtr desktop = CreateDesktop(name, IntPtr.Zero, IntPtr.Zero, 0, DesktopAllAccess, IntPtr.Zero);
        if (desktop == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot create the tray test desktop");
        try
        {
            string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the tray test executable");
            var command = new StringBuilder(Environment.CommandLine).Append(' ').Append(ChildArgument);
            var startup = new StartupInfo
            {
                Size = Marshal.SizeOf<StartupInfo>(), Desktop = name, Flags = StartUseStandardHandles,
                Input = GetStdHandle(StandardInput), Output = GetStdHandle(StandardOutput), Error = GetStdHandle(StandardError)
            };
            if (!CreateProcess(executable, command, IntPtr.Zero, IntPtr.Zero, true, CreateNoWindow, IntPtr.Zero,
                Environment.CurrentDirectory, ref startup, out ProcessInfo process))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot start tray tests on the private desktop");
            try
            {
                uint wait = WaitForSingleObject(process.Process, Infinite);
                if (wait != WaitSucceeded) throw new Win32Exception(Marshal.GetLastWin32Error(), $"Waiting for tray tests failed: {wait}");
                if (!GetExitCodeProcess(process.Process, out uint exit))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot read the tray test exit code");
                return unchecked((int)exit);
            }
            finally
            {
                CloseHandle(process.Thread);
                CloseHandle(process.Process);
            }
        }
        finally
        {
            if (!CloseDesktop(desktop))
                Console.Error.WriteLine($"Cannot close the tray test desktop: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCount, YCount, Fill;
        public uint Flags;
        public short Show, Reserved2;
        public IntPtr ReservedPointer, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("user32.dll", EntryPoint = "CreateDesktopW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, uint flags, uint access, IntPtr attributes);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int type);
    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint flags, IntPtr environment, string directory, ref StartupInfo startup, out ProcessInfo process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint timeout);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint exit);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
