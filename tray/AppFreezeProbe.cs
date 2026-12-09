using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ThreadState = System.Diagnostics.ThreadState;

namespace Hotspot.Tray;

internal enum WindowResponse { Unavailable, Responded, TimedOut }

/// <summary>Measures responsiveness of the foreground app without blocking the tray or asking for admin access.</summary>
internal sealed class AppFreezeProbe : IDisposable
{
    private const int ProbeMs = 250;
    private const int MaxUnobservedMs = 2_000;
    private const uint WmNull = 0, SmtoBlock = 1, SmtoAbortIfHung = 2, SmtoErrorOnExit = 0x20;
    private const int ErrorTimeout = 1460;

    private readonly Action<FreezeObservation> _report;
    private readonly System.Threading.Timer _timer;
    private FreezeObservation? _active;
    private nint _window;
    private uint _pid, _tid;
    private long _startedAt, _lastObservedAt;
    private int _probing;
    private int _stopping;
    private volatile HungWindow? _current;

    /// <summary>Starts the foreground probe on a thread-pool timer.</summary>
    public AppFreezeProbe(Action<FreezeObservation> report)
    {
        _report = report;
        _timer = new System.Threading.Timer(_ => ProbeForeground(), null, 0, ProbeMs);
    }

    /// <summary>The foreground app currently not responding, if any.</summary>
    public HungWindow? Current => _current;

    /// <summary>Stops new probes without waiting on an unresponsive app.</summary>
    public void Dispose()
    {
        Volatile.Write(ref _stopping, 1);
        _timer.Dispose();
    }

    /// <summary>Probes the current foreground window; ends observation if it closes or loses focus.</summary>
    private void ProbeForeground()
    {
        if (Volatile.Read(ref _stopping) != 0 || Interlocked.Exchange(ref _probing, 1) != 0) return;
        try
        {
            long before = Environment.TickCount64;
            nint window = Native.GetForegroundWindow();
            uint tid = Native.GetWindowThreadProcessId(window, out uint pid);
            if (_active is not null && (window != _window || tid != _tid || pid != _pid || before - _lastObservedAt > MaxUnobservedMs))
                FinishFreeze(false, before);
            if (tid == 0 || pid == (uint)Environment.ProcessId) return;

            long start = _active?.Start ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            WindowResponse response = ProbeWindow(window);
            long after = Environment.TickCount64;
            if (after - before > MaxUnobservedMs || response == WindowResponse.Unavailable)
            {
                FinishFreeze(false, before);
                return;
            }
            if (response == WindowResponse.Responded)
            {
                FinishFreeze(true, after);
                return;
            }

            if (_active is null)
            {
                if (Native.GetWindowThreadProcessId(window, out uint currentPid) != tid || currentPid != pid) return;
                (string app, string evidence) = AppThreadWait.DescribeWait(pid, tid);
                _window = window;
                _pid = pid;
                _tid = tid;
                _startedAt = before;
                _active = new("app", start, start + Math.Max(ProbeMs, after - before), app, evidence);
            }
            _lastObservedAt = after;
            long duration = Math.Max(ProbeMs, after - _startedAt);
            _active = _active with { End = start + duration };
            _current = new(_active.App, "", TimeSpan.FromMilliseconds(duration));
        }
        finally
        {
            Volatile.Write(ref _probing, 0);
        }
    }

    /// <summary>Reports one episode, using the last proven timeout if the window never replied.</summary>
    private void FinishFreeze(bool responded, long now)
    {
        if (_active is not { } freeze) return;
        _active = null;
        _current = null;
        if (Volatile.Read(ref _stopping) == 0)
            _report(responded ? freeze with { End = Math.Max(freeze.End, freeze.Start + now - _startedAt) } : freeze);
    }

    /// <summary>Uses Windows' timeout result, not elapsed time alone, to avoid blaming an app when the tray was descheduled.</summary>
    internal static WindowResponse ProbeWindow(nint window)
    {
        long start = Environment.TickCount64;
        nint sent = Native.SendMessageTimeout(window, WmNull, 0, 0, SmtoBlock | SmtoAbortIfHung | SmtoErrorOnExit, ProbeMs, out _);
        int error = Marshal.GetLastPInvokeError();
        if (sent != 0) return WindowResponse.Responded;
        // Windows can fail without setting LastError, including when it gives up early on an already hung GUI.
        return error == ErrorTimeout || (error == 0 &&
            (Environment.TickCount64 - start >= ProbeMs || Native.IsHungAppWindow(window)))
            ? WindowResponse.TimedOut : WindowResponse.Unavailable;
    }

    private static class Native
    {
        [DllImport("user32.dll")]
        public static extern nint GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(nint window, out uint processId);

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
        public static extern nint SendMessageTimeout(nint window, uint message, nint wParam, nint lParam, uint flags, uint timeout, out nuint result);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsHungAppWindow(nint window);
    }
}

/// <summary>Collects one wait-chain and thread-state snapshot while a GUI timeout is in progress.</summary>
internal static class AppThreadWait
{
    private const uint QueryLimitedInformation = 0x1000, TokenQuery = 8, TokenElevation = 20;
    private const uint OutOfProcess = 1;
    private const int MaxChainNodes = 16;
    private const string NotIdentified = "Cause not identified.";
    internal const string AdminLimit = "Apps running as administrator can't be inspected.";

    /// <summary>Names the observed dependency when possible; never inspects an elevated process's threads.</summary>
    public static (string App, string Evidence) DescribeWait(uint pid, uint tid)
    {
        string name = "App not identified";
        try
        {
            using var process = Process.GetProcessById((int)pid);
            name = process.ProcessName;
            if (ReadElevation(pid) is not false) return (name, $"{NotIdentified} {AdminLimit}");
            string? dependency = ReadWaitChain(tid);
            string? reason = null;
            string? state = null;
            foreach (ProcessThread thread in process.Threads)
            {
                using (thread)
                {
                    if (thread.Id != tid) continue;
                    ThreadState current = thread.ThreadState;
                    state = current switch
                    {
                        ThreadState.Wait => "UI thread was waiting.",
                        ThreadState.Running => "UI thread was running.",
                        ThreadState.Ready or ThreadState.Standby => "UI thread was ready to run.",
                        _ => null
                    };
                    if (current == ThreadState.Wait)
                        reason = thread.WaitReason switch
                        {
                            ThreadWaitReason.ExecutionDelay => "UI thread was waiting on a sleep or timer.",
                            ThreadWaitReason.PageIn => "UI thread was waiting for memory pages to load.",
                            ThreadWaitReason.Suspended => "UI thread was suspended.",
                            _ => null
                        };
                }
            }
            return (name, dependency ?? reason ?? $"{NotIdentified} {state}".TrimEnd());
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or ArgumentException)
        {
            TrayLog.Write($"app wait snapshot unavailable for process {pid}, thread {tid}: {e.Message}");
            return (name, NotIdentified);
        }
    }

    /// <summary>Returns null if the process token cannot be read (access denied or process exited).</summary>
    private static bool? ReadElevation(uint pid)
    {
        using SafeProcessHandle process = Native.OpenProcess(QueryLimitedInformation, false, pid);
        if (process.IsInvalid || !Native.OpenProcessToken(process, TokenQuery, out var token)) return null;
        using (token)
            return Native.GetTokenInformation(token, TokenElevation, out int elevated, sizeof(int), out _) ? elevated != 0 : null;
    }

    /// <summary>Reads the blocked thread's first dependency, without recording lock names or window titles.</summary>
    private static string? ReadWaitChain(uint tid)
    {
        nint chain = Native.OpenThreadWaitChainSession(0, 0);
        if (chain == 0)
        {
            TrayLog.Write($"could not open wait chain: Windows error {Marshal.GetLastPInvokeError()}");
            return null;
        }
        try
        {
            uint count = MaxChainNodes;
            var nodes = new WaitNode[count];
            if (!Native.GetThreadWaitChain(chain, 0, OutOfProcess, tid, ref count, nodes, out bool cycle))
            {
                TrayLog.Write($"wait chain unavailable for thread {tid}: Windows error {Marshal.GetLastPInvokeError()}");
                return null;
            }
            if (cycle) return "Windows found a cycle in what the UI thread was waiting on.";
            if (count < 2 || nodes[0].Status != WaitStatus.Blocked) return null;
            return nodes[1].Type switch
            {
                WaitObject.CriticalSection or WaitObject.Mutex => "UI thread was waiting for a lock.",
                WaitObject.SendMessage => "UI thread was waiting for another window to reply.",
                WaitObject.Alpc or WaitObject.Com or WaitObject.ComActivation => "UI thread was waiting for a reply from another component.",
                WaitObject.ThreadWait or WaitObject.Thread => "UI thread was waiting for another thread.",
                WaitObject.ProcessWait => "UI thread was waiting for another process.",
                WaitObject.SocketIo or WaitObject.SmbIo => "UI thread was waiting for network I/O.",
                _ => null
            };
        }
        finally { Native.CloseThreadWaitChainSession(chain); }
    }

    private enum WaitStatus { Blocked = 3 }
    private enum WaitObject { CriticalSection = 1, SendMessage, Mutex, Alpc, Com, ThreadWait, ProcessWait, Thread, ComActivation, Unknown, SocketIo, SmbIo }

    // WAITCHAIN_NODE_INFO includes a union with a 128-character name, LARGE_INTEGER, and BOOL.
    [StructLayout(LayoutKind.Explicit, Size = 280)]
    private struct WaitNode
    {
        [FieldOffset(0)] public WaitObject Type;
        [FieldOffset(4)] public WaitStatus Status;
    }

    private static class Native
    {
        [DllImport("kernel32.dll")]
        public static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

        [DllImport("advapi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

        [DllImport("advapi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetTokenInformation(SafeAccessTokenHandle token, uint infoClass, out int info, uint infoLength, out uint returnedLength);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern nint OpenThreadWaitChainSession(uint flags, nint callback);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetThreadWaitChain(nint chain, nuint context, uint flags, uint threadId,
            ref uint count, [Out] WaitNode[] nodes, [MarshalAs(UnmanagedType.Bool)] out bool cycle);

        [DllImport("advapi32.dll")]
        public static extern void CloseThreadWaitChainSession(nint chain);
    }
}
