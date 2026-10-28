using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Hotspot.Tray;

/// <summary>A window that has stopped pumping messages, and for how long.</summary>
internal sealed record HungWindow(string Process, string Title, TimeSpan Duration);

/// <summary>
/// Finds "Not Responding" top-level windows in this session. The service runs in session 0 and
/// cannot see them, so this is the tray's own contribution. Runs on a thread-pool timer so a hung
/// UI thread elsewhere never blocks the tray.
/// </summary>
internal sealed class HungWindowProbe : IDisposable
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReportAfter = TimeSpan.FromSeconds(3);
    private const int MaxTitleChars = 80;

    private readonly System.Threading.Timer _timer;
    private readonly Dictionary<IntPtr, DateTime> _hungSince = [];
    private volatile IReadOnlyList<HungWindow> _current = [];
    private int _running;

    /// <summary>Starts probing immediately.</summary>
    public HungWindowProbe() => _timer = new System.Threading.Timer(_ => Probe(), null, TimeSpan.Zero, Period);

    /// <summary>Windows hung for at least <see cref="ReportAfter"/>, longest first. Safe to read from any thread.</summary>
    public IReadOnlyList<HungWindow> Current => _current;

    /// <summary>Stops the timer.</summary>
    public void Dispose() => _timer.Dispose();

    /// <summary>One probe pass. Overlapping passes are skipped rather than queued.</summary>
    private void Probe()
    {
        if (Interlocked.Exchange(ref _running, 1) == 1) return;
        try
        {
            var hung = new List<IntPtr>();
            Native.EnumWindows((hwnd, _) =>
            {
                if (Native.IsWindowVisible(hwnd) && Native.IsHungAppWindow(hwnd)) hung.Add(hwnd);
                return true;
            }, IntPtr.Zero);

            DateTime now = DateTime.UtcNow;
            foreach (IntPtr stale in _hungSince.Keys.Except(hung).ToList()) _hungSince.Remove(stale);
            var report = new List<HungWindow>();
            foreach (IntPtr hwnd in hung)
            {
                if (!_hungSince.TryGetValue(hwnd, out DateTime since)) _hungSince[hwnd] = since = now;
                TimeSpan duration = now - since;
                if (duration >= ReportAfter) report.Add(new HungWindow(ProcessName(hwnd), Title(hwnd), duration));
            }
            _current = report.OrderByDescending(h => h.Duration).ToList();
        }
        catch (Exception e)
        {
            TrayLog.Write($"hung-window probe failed: {e.Message}");
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    /// <summary>Owning process name, or "?" if it exited or is inaccessible.</summary>
    private static string ProcessName(IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "?";
        }
    }

    /// <summary>
    /// Window title without sending a message to the hung window (InternalGetWindowText reads the
    /// cached title; GetWindowText would block on a hung window).
    /// </summary>
    private static string Title(IntPtr hwnd)
    {
        var buffer = new char[MaxTitleChars + 1];
        int length = Native.InternalGetWindowText(hwnd, buffer, buffer.Length);
        return new string(buffer, 0, Math.Max(0, length));
    }

    private static class Native
    {
        public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsHungAppWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int InternalGetWindowText(IntPtr hwnd, [Out] char[] buffer, int maxCount);
    }
}
