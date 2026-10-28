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
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        string timeline = Path.GetTempFileName();
        try
        {
            File.WriteAllText(timeline, "{\"type\":\"sample\",\"time\":1000}\n");
            RunCaptureChecks(timeline);
            RunPresentationChecks(timeline, args.FirstOrDefault());
            Console.WriteLine($"{_checks} tray checks passed");
        }
        finally
        {
            File.Delete(timeline);
        }
    }

    /// <summary>Verifies native controls, filter semantics, missing data, and keyboard chart exploration.</summary>
    private static void RunPresentationChecks(string timeline, string? screenshots)
    {
        long start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 3000;
        var first = new ServiceMessage
        {
            Type = "sample", Time = start, Health = "bad", Cpu = 96, NormalLateMs = 160, RtLateMs = 5,
            DiskLatencyMs = -1, MemoryLoad = 65, HardFaults = 120, MaxCoreInterrupt = 8,
            Summary = "render-worker.exe: sustained CPU pressure",
            Findings = [new FindingRow { Category = "cpu", Culprit = "render-worker.exe", Detail = "96% CPU; a suspected source of delayed app work", Severity = "bad" }],
            TopCpu = [new ProcessRow { Pid = 42, Name = "render-worker.exe", Cpu = 88 }],
            Capture = new CaptureInfo { Mode = "adaptive", State = "unavailable" }
        };
        var last = new ServiceMessage { Type = "sample", Time = start + 3000, Health = "good", DiskLatencyMs = 2, Cpu = 12 };
        File.WriteAllText(timeline, System.Text.Json.JsonSerializer.Serialize(first, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)) + "\n" +
            System.Text.Json.JsonSerializer.Serialize(last, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)) + "\n");
        var incident = new ServiceMessage
        {
            Type = "incident", Start = start, End = start + 3000, Marked = true, Stall = true, Health = "bad",
            Timeline = timeline, Summary = "App wake delay with CPU pressure", Findings = first.Findings
        };
        Check(IncidentHistoryForm.Matches(incident, "RENDER-worker", 1), "search includes finding names case-insensitively");
        Check(!IncidentHistoryForm.Matches(incident, "absent", 0), "unmatched history search is empty");
        Check(!IncidentHistoryForm.Matches(incident, "", 2), "automatic filter excludes manual capture");
        Check(IncidentHistoryForm.Matches(incident, " ", 3), "stall filter includes marked stalls");
        Check(IncidentPresentation.Duration(incident) == "0:04", "duration includes the final sample");
        Check(IncidentPresentation.Signals(first).Contains("not measured"), "missing disk data is not labeled healthy");
        Check(IncidentPresentation.Evidence(new ServiceMessage { Stall = true }).Contains("unidentified"), "unexplained lag stays unidentified");
        Check(IncidentPresentation.Evidence(incident).Contains("not proof"), "suspected causes remain qualified");
        Check(ServiceConnection.Parse("{\"type\":\"incident\",\"start\":999999999999999999,\"end\":999999999999999999}") is null,
            "corrupt timestamps in saved metadata cannot crash date formatting");
        Check(ServiceConnection.Parse("{\"type\":\"incident\",\"start\":2,\"end\":1}") is null, "reversed incident windows are rejected");
        Check(ServiceConnection.Parse("{\"type\":\"sample\",\"findings\":null}") is null, "null finding arrays are rejected");
        Check(ServiceConnection.Parse("{\"type\":\"incident\",\"findings\":[null]}") is null, "null findings are rejected");

        using var chart = new TimelineChart(incident) { Width = 900 };
        Check(chart.SelectedSample is null && chart.TabStop, "chart starts in peaks mode and supports keyboard focus");
        typeof(TimelineChart).GetMethod("OnKeyDown", PrivateInstance)!.Invoke(chart, [new KeyEventArgs(Keys.Home)]);
        Check(chart.SelectedSample?.Time == start, "Home selects the first measured second");
        typeof(TimelineChart).GetMethod("OnKeyDown", PrivateInstance)!.Invoke(chart, [new KeyEventArgs(Keys.End)]);
        Check(chart.SelectedSample?.Time == start + 3000, "End selects the last measured second");
        chart.ShowPeaks();
        Check(chart.SelectedSample is null, "show peaks clears pinned selection");

        using var history = new IncidentHistoryForm(_ => { }, () => { }, () => { });
        history.Show();
        history.UpdateIncidents([incident, new ServiceMessage { Type = "incident", Start = start - 5000, End = start - 5000, Summary = "Older disk pressure" }]);
        var search = (TextBox)Get(history, "_search")!;
        var list = (ListView)Get(history, "_list")!;
        Check(list.Items.Count == 2 && list.SelectedItems.Count == 1, "history exposes all incidents with a native selection");
        search.Text = "render";
        Check(list.Items.Count == 1, "search updates the visible native list");
        search.Text = "no matching process";
        Check(list.Items.Count == 0 && !((Button)Get(history, "_open")!).Enabled, "empty results disable open");
        search.Clear();
        list.Items[1].Selected = true;
        history.UpdateIncidents([incident, new ServiceMessage { Type = "incident", Start = start - 5000, End = start - 5000, Summary = "Older disk pressure" }]);
        Check(list.SelectedItems[0].Text == IncidentPresentation.When(start - 5000), "history refresh preserves selection");
        SaveScreenshot(history, screenshots, "incident-history.png");
        history.Close();

        using var flyout = new FlyoutForm();
        flyout.UpdateContent(true, first, [incident], []);
        Check(flyout.Controls.Count > 0, "live status exposes native accessible controls");
        flyout.ShowNear(new Point(Screen.PrimaryScreen!.WorkingArea.Right, Screen.PrimaryScreen.WorkingArea.Bottom));
        var recentList = (ListView)Get(flyout, "_recent")!;
        Check(recentList.ClientSize.Height >= recentList.Font.Height * 2 + SystemInformation.HorizontalScrollBarHeight,
            "compact overview leaves room for the recent incident header and row");
        Check(Screen.FromControl(flyout).WorkingArea.Contains(flyout.Bounds), "live window stays inside monitor working area after scaling");
        SaveScreenshot(flyout, screenshots, "live-status.png");
        flyout.Hide();
        using var viewer = new TimelineForm(incident);
        viewer.Show();
        Application.DoEvents();
        Panel viewport = viewer.Controls.OfType<Panel>().Single(p => p.AutoScroll);
        Check(viewport.AutoScroll, "timeline has a native scroll viewport");
        SaveScreenshot(viewer, screenshots, "incident-details.png");
        viewer.Size = new Size(740, 450);
        Application.DoEvents();
        Check(viewport.VerticalScroll.Visible, "short windows can scroll to lower chart rows");
        SaveScreenshot(viewer, screenshots, "incident-details-small.png");
        viewer.Close();
        using var missing = new TimelineForm(new ServiceMessage { Type = "incident", Start = start, End = start });
        missing.Show();
        SaveScreenshot(missing, screenshots, "unavailable-timeline.png");
        missing.Close();
    }

    /// <summary>Optionally captures native rendering as review artifacts, never production app data.</summary>
    private static void SaveScreenshot(Form form, string? directory, string name)
    {
        if (directory is null) return;
        Directory.CreateDirectory(directory);
        Application.DoEvents();
        using var bitmap = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size));
        bitmap.Save(Path.Combine(directory, name));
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
            Invoke(tray, "ShowHistory");
            ((Form)Get(tray, "_history")!).Close();
            Check(Get(tray, "_history") is null, "closing history clears its reference before future samples and incidents");

            Invoke(tray, "CaptureNow");
            Invoke(tray, "OnConnectedChanged", false);
            Check(!Pending(tray), "disconnect cancels pending capture");
            Invoke(tray, "OnConnectedChanged", true);
            Invoke(tray, "OnMessage", marked);
            Check(Viewer(tray) is null, "replayed pending capture does not open on reconnect");
            Check(((LinkedList<ServiceMessage>)Get(tray, "_incidents")!).Count(i => i.Start == marked.Start && i.End == marked.End && i.Marked) == 1,
                "reconnect replay does not duplicate retained incidents");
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
