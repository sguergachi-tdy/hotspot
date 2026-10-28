using System.Reflection;
using System.Runtime.CompilerServices;

namespace Hotspot.Tray;

/// <summary>Exercises the real tray handlers without starting a collector, hotkey, or autostart registration.</summary>
internal static class TrayTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static int _checks;

    /// <summary>Runs capture lifecycle checks on an STA thread; a failed check exits nonzero.</summary>
    [STAThread]
    private static void Main()
    {
        string timeline = Path.GetTempFileName();
        try
        {
            File.WriteAllText(timeline, "{\"type\":\"sample\",\"time\":1000}\n");
            RunCaptureChecks(timeline);
            Console.WriteLine($"{_checks} tray checks passed");
        }
        finally
        {
            File.Delete(timeline);
        }
    }

    /// <summary>Checks request failures, coalescing, completion, reconnects, and viewer replacement.</summary>
    private static void RunCaptureChecks(string timeline)
    {
        // Skip constructors with external side effects; use actual handlers and forms.
        var tray = (TrayContext)RuntimeHelpers.GetUninitializedObject(typeof(TrayContext));
        var connection = (ServiceConnection)RuntimeHelpers.GetUninitializedObject(typeof(ServiceConnection));
        using var icon = new NotifyIcon();
        using var flyout = new FlyoutForm();
        using var output = new MemoryStream();
        using var writer = new StreamWriter(output) { AutoFlush = true };
        Set(connection, "_writeGate", new object());
        Set(tray, "_connection", connection);
        Set(tray, "_icon", icon);
        Set(tray, "_flyout", flyout);
        Set(tray, "_icons", new Dictionary<string, Icon> { ["offline"] = SystemIcons.Application });
        Set(tray, "_incidents", new LinkedList<ServiceMessage>());
        Set(tray, "_modeItems", Array.Empty<ToolStripMenuItem>());
        Set(tray, "_collector", new CollectorSupervisor());

        var sample = new ServiceMessage { Type = "sample", Time = 1000, Health = "offline" };
        var marked = new ServiceMessage { Type = "incident", Marked = true, Start = 1000, End = 1000, Timeline = timeline };
        try
        {
            Check(!connection.Send("capture"), "disconnected send reports failure");
            Invoke(tray, "CaptureNow");
            Check(!Pending(tray), "offline capture is not pending");
            Invoke(tray, "OnConnectedChanged", true);
            Invoke(tray, "OnMessage", marked);
            Check(Viewer(tray) is null, "marked backlog does not open a viewer");
            Set(connection, "_writer", writer);
            Invoke(tray, "CaptureNow");
            Check(output.Length == 0 && !Pending(tray), "capture waits for backlog to drain");
            Invoke(tray, "OnMessage", sample);
            Set(connection, "_writer", null);
            Invoke(tray, "CaptureNow");
            Check(!Pending(tray), "failed capture send is not pending");
            Set(connection, "_writer", writer);
            Invoke(tray, "CaptureNow");
            Check(Pending(tray), "successful capture waits for completion");
            long firstRequestBytes = output.Length;
            Invoke(tray, "CaptureNow");
            Check(output.Length == firstRequestBytes, "repeated capture coalesces while pending");
            Check(System.Text.Encoding.UTF8.GetString(output.ToArray()).Trim() == "capture", "capture command is sent");
            Invoke(tray, "OnMessage", new ServiceMessage { Type = "incident" });
            Check(Pending(tray) && Viewer(tray) is null, "automatic incident does not consume request");
            Invoke(tray, "OnMessage", marked);
            Form? firstViewer = Viewer(tray);
            Check(!Pending(tray) && firstViewer is { Visible: true }, "saved marked incident opens viewer");
            Invoke(tray, "OnMessage", marked);
            Check(ReferenceEquals(firstViewer, Viewer(tray)), "unsolicited marked incident does not replace viewer");

            Invoke(tray, "CaptureNow");
            Invoke(tray, "OnMessage", marked);
            Check(firstViewer!.IsDisposed && Viewer(tray) is { Visible: true }, "new capture replaces prior viewer");
            Viewer(tray)!.Close();
            Invoke(tray, "CaptureNow");
            Invoke(tray, "OnMessage", new ServiceMessage { Type = "incident", Marked = true });
            Check(!Pending(tray) && Viewer(tray) is null, "failed timeline save clears pending without opening");

            Invoke(tray, "CaptureNow");
            Invoke(tray, "OnConnectedChanged", false);
            Check(!Pending(tray), "disconnect cancels pending capture");
            Invoke(tray, "OnConnectedChanged", true);
            Invoke(tray, "OnMessage", marked);
            Check(Viewer(tray) is null, "replayed pending capture does not open on reconnect");
            Invoke(tray, "CaptureNow");
            Check(!Pending(tray), "reconnected capture still waits for first sample");
            Invoke(tray, "OnMessage", sample);
            Invoke(tray, "CaptureNow");
            Invoke(tray, "OnMessage", marked);
            Check(Viewer(tray) is { Visible: true }, "fresh capture works after reconnect");

            writer.Dispose();
            Check(!connection.Send("capture"), "disposed writer reports failure");
            Invoke(tray, "CaptureNow");
            Check(!Pending(tray), "disposed writer does not leave capture pending");
            using var brokenWriter = new BrokenWriter();
            Set(connection, "_writer", brokenWriter);
            Check(!connection.Send("capture"), "broken pipe reports failure");
            Invoke(tray, "CaptureNow");
            Check(!Pending(tray), "broken pipe does not leave capture pending");
        }
        finally
        {
            Viewer(tray)?.Close();
        }
    }

    /// <summary>Simulates a pipe that fails during a command write.</summary>
    private sealed class BrokenWriter() : StreamWriter(Stream.Null)
    {
        /// <summary>Reports the same I/O failure as a disconnected pipe.</summary>
        public override void WriteLine(string? value) => throw new IOException("Test pipe disconnected");
    }

    /// <summary>Reads whether the tray is awaiting a marked incident.</summary>
    private static bool Pending(TrayContext tray) => (bool)Get(tray, "_capturePending")!;

    /// <summary>Reads the current viewer without introducing test-only production APIs.</summary>
    private static Form? Viewer(TrayContext tray) => (Form?)Get(tray, "_timeline");

    /// <summary>Reads a private instance field.</summary>
    private static object? Get(object target, string name) =>
        target.GetType().GetField(name, PrivateInstance)!.GetValue(target);

    /// <summary>Initializes a private field in a fixture that skips external side effects.</summary>
    private static void Set(object target, string name, object? value) =>
        target.GetType().GetField(name, PrivateInstance)!.SetValue(target, value);

    /// <summary>Invokes a real tray event handler.</summary>
    private static void Invoke(TrayContext tray, string name, params object[] arguments) =>
        typeof(TrayContext).GetMethod(name, PrivateInstance)!.Invoke(tray, arguments);

    /// <summary>Counts successful assertions and throws on failure.</summary>
    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        _checks++;
    }
}
