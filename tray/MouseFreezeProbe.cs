using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Hotspot.Tray;

/// <summary>A short gap or a late message followed by a burst of relative mouse movement.</summary>
internal readonly record struct MouseInputStall(long RecoveredAt, int DurationMs, bool QueuedLate);

/// <summary>Distinguishes a catch-up jump from an ordinary resumption of mouse movement.</summary>
internal sealed class MouseMotionMonitor
{
    private const int FreezeMs = 250;
    private const int MaxGapMs = 2_000; // Do not turn suspend or a long idle interval into a mouse freeze.
    private const int ContinuousMs = 50;
    private const int CatchUpMs = 32;
    private const int MinimumReports = 3;
    private const int MinimumJump = 32;
    private const int LargeReportRatio = 4;
    private long _previousAt;
    private long _nextCandidateAt;
    private int _continuous;
    private long _typicalMovement;
    private MouseInputStall? _pending;
    private int _reports;
    private long _x, _y;

    /// <summary>Checks a nonzero relative report. The Windows message timestamp wraps every 49.7 days.</summary>
    public MouseInputStall? ObserveMotion(long deliveredAt, int messageTime, int x, int y)
    {
        long gap = deliveredAt - _previousAt;
        int age = unchecked((int)deliveredAt - messageTime);
        long movement = Math.Max(Math.Abs((long)x), Math.Abs((long)y));
        if (_pending is { } pending && deliveredAt - pending.RecoveredAt > CatchUpMs) _pending = null;

        if (_pending is null && deliveredAt >= _nextCandidateAt)
        {
            bool late = age is >= FreezeMs and <= MaxGapMs;
            bool jumpAfterGap = gap is >= FreezeMs and <= MaxGapMs && _continuous >= MinimumReports &&
                movement >= Math.Max(MinimumJump, LargeReportRatio * _typicalMovement);
            if (late || jumpAfterGap)
            {
                _pending = new(deliveredAt, late ? age : (int)gap, late);
                _reports = 0;
                _x = _y = 0;
            }
        }

        _typicalMovement = gap <= ContinuousMs ? (3 * _typicalMovement + movement + 3) / 4 : movement;
        _continuous = gap <= ContinuousMs ? Math.Min(MinimumReports, _continuous + 1) : 1;
        _previousAt = deliveredAt;
        if (_pending is not { } candidate) return null;

        _x += x;
        _y += y;
        if (++_reports < MinimumReports || Math.Max(Math.Abs(_x), Math.Abs(_y)) < MinimumJump) return null;
        _pending = null;
        _nextCandidateAt = deliveredAt + FreezeMs;
        return candidate;
    }
}

/// <summary>Listens for mouse movement on a private message loop; it never delays delivery to other apps.</summary>
internal sealed class MouseFreezeProbe : IDisposable
{
    private const int WmInput = 0x00FF, WmStop = 0x8001;
    private const uint InputData = 0x10000003, InputSink = 0x100, Remove = 1;
    private const ushort GenericDesktop = 1, Mouse = 2;
    private const ushort MoveAbsolute = 1;
    private readonly Action<FreezeObservation> _report;
    private nint _window;
    private int _stopping;

    /// <summary>Starts the passive listener in this interactive Windows session.</summary>
    public MouseFreezeProbe(Action<FreezeObservation> report)
    {
        _report = report;
        var thread = new Thread(ListenForMouse) { IsBackground = true, Name = "Hotspot mouse input" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    /// <summary>Asks the listener to unregister and exit on its own thread.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0) return;
        nint window = Volatile.Read(ref _window);
        if (window != 0 && !Native.PostMessage(window, WmStop, 0, 0) && Volatile.Read(ref _window) != 0)
            TrayLog.Write($"mouse input stop failed: Windows error {Marshal.GetLastPInvokeError()}");
    }

    /// <summary>Registers only mouse motion and leaves the foreground recipient's input unchanged.</summary>
    private void ListenForMouse()
    {
        var window = new InputWindow(_report);
        bool registered = false;
        var device = new InputDevice { UsagePage = GenericDesktop, Usage = Mouse, Flags = InputSink };
        try
        {
            window.CreateHandle(new CreateParams { Parent = new nint(-3) }); // HWND_MESSAGE
            device.Target = window.Handle;
            Volatile.Write(ref _window, device.Target);
            if (Volatile.Read(ref _stopping) != 0) return;
            registered = RegisterDevice(device);
            if (registered)
            {
                TrayLog.Write("mouse input listener ready");
                Application.Run();
            }
        }
        catch (Win32Exception e)
        {
            TrayLog.Write($"mouse input listener could not start: {e.Message}");
        }
        finally
        {
            Volatile.Write(ref _window, 0);
            if (registered)
            {
                device.Target = 0;
                device.Flags = Remove;
                RegisterDevice(device);
            }
            if (window.Handle != 0) window.DestroyHandle();
        }
    }

    /// <summary>Registers or removes the Windows mouse input subscription.</summary>
    private static bool RegisterDevice(InputDevice device)
    {
        bool ok = Native.RegisterRawInputDevices(in device, 1, (uint)Marshal.SizeOf<InputDevice>());
        if (!ok) TrayLog.Write($"mouse input registration failed (flags {device.Flags}): Windows error {Marshal.GetLastPInvokeError()}");
        return ok;
    }

    private sealed class InputWindow(Action<FreezeObservation> report) : NativeWindow
    {
        private MouseMotionMonitor _motion = new();
        private nint _device;
        private bool _reportedReadError;
        private static readonly uint HeaderBytes = (uint)Marshal.SizeOf<RawInputHeader>();
        private static readonly uint MouseBytes = (uint)Marshal.SizeOf<RawMouseInput>();

        /// <summary>Observes input without hooks, suppression or per-packet heap allocation.</summary>
        protected override void WndProc(ref Message message)
        {
            if (message.Msg == WmStop) { Application.ExitThread(); return; }
            if (message.Msg == WmInput) ReadMotion(message.LParam);
            base.WndProc(ref message);
        }

        /// <summary>Reads one relative motion packet and reports a confirmed catch-up burst.</summary>
        private void ReadMotion(nint handle)
        {
            uint bytes = MouseBytes;
            uint read = Native.GetRawInputData(handle, InputData, out RawMouseInput input, ref bytes, HeaderBytes);
            if (read != MouseBytes)
            {
                if (!_reportedReadError)
                    TrayLog.Write($"mouse input read failed: Windows error {Marshal.GetLastPInvokeError()} (bytes {read})");
                _reportedReadError = true;
                return;
            }
            if (input.Header.Type != 0 || (input.Flags & MoveAbsolute) != 0 || (input.X == 0 && input.Y == 0)) return;
            if (_device != input.Header.Device)
            {
                _motion = new();
                _device = input.Header.Device;
            }

            long now = Environment.TickCount64;
            if (_motion.ObserveMotion(now, Native.GetMessageTime(), input.X, input.Y) is not { } stall) return;
            long end = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - (now - stall.RecoveredAt);
            string evidence = stall.QueuedLate
                ? "Mouse input was delivered late, then caught up. Cause not identified."
                : "Mouse movement paused, then arrived in a burst. Cause not identified.";
            report(new("mouse", end - stall.DurationMs, end, "Mouse", evidence));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputDevice
    {
        public ushort UsagePage, Usage;
        public uint Flags;
        public nint Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader
    {
        public uint Type, Size;
        public nint Device, Parameter;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawMouseInput
    {
        public RawInputHeader Header;
        public ushort Flags;
        public uint Buttons, RawButtons;
        public int X, Y;
        public uint ExtraInformation;
    }

    private static class Native
    {
        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool RegisterRawInputDevices(in InputDevice devices, uint count, uint size);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetRawInputData(nint rawInput, uint command, out RawMouseInput data, ref uint size, uint headerSize);

        [DllImport("user32.dll")]
        public static extern int GetMessageTime();

        [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessage(nint window, int message, nint wParam, nint lParam);
    }
}
