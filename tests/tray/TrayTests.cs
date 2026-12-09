extern alias TrayApp;

using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Velopack;
using Velopack.Locators;

namespace Hotspot.Tray;

/// <summary>Exercises the real tray handlers without starting a collector, hotkey, or autostart registration.</summary>
internal static class TrayTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static int _checks;

    /// <summary>Runs capture lifecycle checks on an STA thread; a failed check exits nonzero.</summary>
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.LastOrDefault() != IsolatedDesktop.ChildArgument) return IsolatedDesktop.Run();
        args = args[..^1];
        TrayApp::ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        string timeline = Path.GetTempFileName();
        // The handlers under test log bad messages, failed commands and kills; keep them out of the user's real tray.log.
        string realLog = TrayLog.FilePath;
        string logRoot = Path.Combine(Path.GetTempPath(), $"hotspot-tray-tests-{Environment.ProcessId}");
        Environment.SetEnvironmentVariable("LOCALAPPDATA", logRoot);
        try
        {
            Check(TrayLog.FilePath == Path.Combine(logRoot, "Hotspot", "tray.log") && TrayLog.FilePath != realLog,
                "test runs log to a private folder, not the user's tray.log");
            File.WriteAllText(timeline, "{\"type\":\"sample\",\"time\":1000}\n");
            RunCaptureChecks(timeline);
            RunInstallerChecks();
            RunUpdateChecks();
            RunFreezeChecks();
            RunPresentationChecks(timeline, args.FirstOrDefault());
            RunPowerModeActionChecks(args.FirstOrDefault());
            RunDiagnosisSpacingChecks(timeline, args.FirstOrDefault());
            RunLiveReviewChecks(args.FirstOrDefault());
            RunKillChecks(args.FirstOrDefault());
            RunTopMemoryChecks(args.FirstOrDefault());
            Check(File.Exists(TrayLog.FilePath), "handler log lines land in the private test log");
            Console.WriteLine($"{_checks} tray checks passed");
        }
        finally
        {
            File.Delete(timeline);
            if (Directory.Exists(logRoot)) Directory.Delete(logRoot, recursive: true);
        }
        return 0;
    }

    /// <summary>Checks that concurrent requests share a download and manual requests receive the outcome.</summary>
    private static void RunUpdateChecks()
    {
        var manager = new TestUpdateManager(new TestVelopackLocator("Hotspot.Desktop", "1.1.0", Path.GetTempPath()));
        using var updater = new AppUpdater(manager);

        manager.Response = Task.FromException<UpdateInfo?>(new HttpRequestException("GitHub unavailable"));
        Check(updater.CheckAsync().GetAwaiter().GetResult().Failed, "a failed request does not report up to date");
        manager.Response = Task.FromResult<UpdateInfo?>(null);
        var current = updater.CheckAsync().GetAwaiter().GetResult();
        Check(!current.Failed && current.Message.Contains("1.1.0") && current.Message.Contains("up to date"),
            "a successful retry reports the current version when no update is available");

        var response = new TaskCompletionSource<UpdateInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Response = response.Task;
        var first = updater.CheckAsync();
        var second = updater.CheckAsync();
        Check(ReferenceEquals(first, second), "another update request joins the in-progress check");
        var release = new VelopackAsset { Version = SemanticVersion.Parse("1.1.1") };
        response.SetResult(new UpdateInfo(release, false));
        var downloaded = second.GetAwaiter().GetResult();
        Check(!downloaded.Failed && downloaded.Message.Contains("1.1.1") && downloaded.Message.Contains("next time"),
            "a downloaded update names the version and tells the user when it installs");
        manager.Response = Task.FromResult<UpdateInfo?>(new UpdateInfo(
            release with { Version = SemanticVersion.Parse("1.1.1") }, false));
        Check(updater.CheckAsync().GetAwaiter().GetResult() == downloaded && manager.DownloadCount == 1,
            "an already downloaded update is reported without another download");
    }

    private sealed class TestUpdateManager(TestVelopackLocator locator) : UpdateManager(locator: locator)
    {
        private VelopackAsset? _pending;
        public override VelopackAsset? UpdatePendingRestart => _pending;
        public Task<UpdateInfo?> Response { get; set; } = Task.FromResult<UpdateInfo?>(null);
        public int DownloadCount { get; private set; }

        public override Task<UpdateInfo?> CheckForUpdatesAsync() => Response;

        public override Task DownloadUpdatesAsync(UpdateInfo updates, Action<int>? progress = null, CancellationToken cancelToken = default)
        {
            DownloadCount++;
            _pending = updates.TargetFullRelease;
            return Task.CompletedTask;
        }
    }

    /// <summary>Checks real window-message timeouts and the mouse detector's evidence boundary.</summary>
    private static void RunFreezeChecks()
    {
        var motion = new MouseMotionMonitor();
        foreach (int time in new[] { 100, 110, 120 })
            motion.ObserveMotion(time, time, 5, 0);
        Check(motion.ObserveMotion(420, 420, 8, 0) is null &&
            motion.ObserveMotion(426, 426, 10, 0) is null && motion.ObserveMotion(432, 432, 11, 0) is null,
            "a paused hand resuming normal motion does not produce a mouse incident");
        Check(motion.ObserveMotion(800, 800, 40, 0) is null && motion.ObserveMotion(805, 805, 4, 0) is null &&
            motion.ObserveMotion(810, 810, 4, 0) is { DurationMs: 368, RecoveredAt: 800, QueuedLate: false },
            "a delivery gap after ongoing movement needs a catch-up jump and a burst");
        long wrapped = (long)int.MaxValue + 500;
        var late = new MouseMotionMonitor();
        Check(late.ObserveMotion(wrapped, unchecked((int)(wrapped - 375)), 10, 0) is null &&
            late.ObserveMotion(wrapped + 3, unchecked((int)(wrapped - 372)), 12, 0) is null &&
            late.ObserveMotion(wrapped + 6, unchecked((int)(wrapped - 369)), 14, 0) is { DurationMs: 375, QueuedLate: true },
            "late mouse messages need sustained catch-up and keep their age across Windows timestamp wrap");
        var noJump = new MouseMotionMonitor();
        Check(noJump.ObserveMotion(600, 300, 35, 0) is null && noJump.ObserveMotion(604, 304, -35, 0) is null &&
            noJump.ObserveMotion(608, 308, 4, 0) is null, "late messages without net movement are not a catch-up jump");
        var resumed = new MouseMotionMonitor();
        Check(resumed.ObserveMotion(4000, 1000, 45, 0) is null && resumed.ObserveMotion(4004, 1004, 45, 0) is null &&
            resumed.ObserveMotion(4008, 1008, 45, 0) is null, "very stale input does not turn suspend or long idle into a reported freeze");

        var freeze = ServiceConnection.Parse("""
            {"type":"incident","freeze":"app","start":1000,"end":1350,"stall":true,
             "findings":[{"category":"app-freeze","culprit":"Test App","detail":"Cause not identified."}]}
            """)!;
        Check(IncidentPresentation.Duration(freeze) == "350 ms" && IncidentPresentation.What(freeze) == "App not responding" &&
            IncidentHistoryView.Matches(freeze, "Test App") && IncidentPresentation.Evidence(freeze) == "Cause not identified.",
            "History shows the app, measured sub-second duration, and unknown cause");
        Check(freeze.IncidentKey != new ServiceMessage { Start = 1000, End = 1350, Freeze = "mouse" }.IncidentKey,
            "a mouse and an app freeze at the same time are separate incidents");
        Check(CauseRanking.Sample(freeze) is null, "the affected app is not ranked as a system bottleneck");
        Check(new FreezeObservation("app", 1000, 1350, "App\nName", "Cause not identified.").BuildCommand() ==
            "freeze app 1000 1350 App_Name\tCause not identified.", "freeze commands cannot include a newline in the app name");

        using var mutex = new Mutex(initiallyOwned: true);
        using var waiting = new ManualResetEventSlim();
        var target = new TaskCompletionSource<(Form Form, nint Handle, uint Tid)>();
        var ui = new Thread(() =>
        {
            using var form = new Form { ShowInTaskbar = false };
            form.Shown += (_, _) => target.SetResult((form, form.Handle, GetCurrentThreadId()));
            Application.Run(form);
        }) { IsBackground = true };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        var (testForm, handle, threadId) = target.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        try
        {
            Check(AppFreezeProbe.ProbeWindow(handle) == WindowResponse.Responded, "a responsive real window does not time out");
            testForm.BeginInvoke(() =>
            {
                waiting.Set();
                // Managed waits on an STA can pump sent messages; use a non-pumping OS wait.
                if (WaitForSingleObject(mutex.SafeWaitHandle, 5_000) == 0) mutex.ReleaseMutex();
            });
            Check(waiting.Wait(TimeSpan.FromSeconds(3)), "the GUI fixture starts its lock wait");
            WindowResponse blocked = AppFreezeProbe.ProbeWindow(handle);
            Check(blocked == WindowResponse.TimedOut, $"a real UI thread blocked for less than five seconds times out: {blocked}");
            var (_, evidence) = AppThreadWait.DescribeWait((uint)Environment.ProcessId, threadId);
            Check(evidence.Contains("waiting for a lock", StringComparison.Ordinal) ||
                evidence.Contains(AppThreadWait.AdminLimit, StringComparison.Ordinal),
                $"captures the real UI thread's mutex wait (or reports that an elevated test app cannot be inspected): {evidence}");
        }
        finally
        {
            mutex.ReleaseMutex();
            Check(AppFreezeProbe.ProbeWindow(handle) == WindowResponse.Responded, "the real window can recover");
            testForm.BeginInvoke(testForm.Close);
            Check(ui.Join(TimeSpan.FromSeconds(5)), "the GUI fixture shuts down");
        }
        Check(AppFreezeProbe.ProbeWindow(handle) == WindowResponse.Unavailable, "a closed window is not a freeze");
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(Microsoft.Win32.SafeHandles.SafeWaitHandle handle, uint milliseconds);

    /// <summary>Verifies the compact dark UI, honest evidence, accessible history, and synchronized chart inspection.</summary>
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
        Check(IncidentHistoryView.Matches(incident, "RENDER-worker"), "search includes finding names case-insensitively");
        Check(!IncidentHistoryView.Matches(incident, "absent"), "unmatched history search is empty");
        Check(IncidentHistoryView.Matches(incident, "cpu"), "search includes resource categories");
        Check(IncidentPresentation.Duration(incident) == "0:04", "duration includes the final sample");
        var disk = new ServiceMessage { DiskLatencyMs = -1, Findings = [new FindingRow { Category = "disk" }] };
        Check(double.IsNaN(IncidentPresentation.Resource(disk).Value(disk)), "missing disk data is not labeled healthy");
        var missingPaging = ServiceConnection.Parse("{\"type\":\"sample\",\"hardFaults\":-1}");
        Check(missingPaging is not null && double.IsNaN(SignalMetric.Paging.Value(missingPaging)) &&
            SignalMetric.Paging.Value(new ServiceMessage { HardFaults = 0 }) == 0,
            "an unavailable paging rate is distinct from a measured zero");
        var oldSample = ServiceConnection.Parse("{\"type\":\"sample\"}");
        Check(oldSample is not null && double.IsNaN(SignalMetric.Gpu.Value(oldSample)) && double.IsNaN(SignalMetric.CpuClock.Value(oldSample)) &&
            oldSample.TopGpu.Count == 0 && oldSample.GpuEngine == "", "older timelines without GPU or clock data show them as not measured");
        Check(oldSample is not null && double.IsNaN(SignalMetric.CoreCpu.Value(oldSample)) &&
            double.IsNaN(SignalMetric.CpuLimit.Value(oldSample)) && double.IsNaN(SignalMetric.CpuQueue.Value(oldSample)) &&
            double.IsNaN(SignalMetric.PageTraffic.Value(oldSample)) && oldSample.CpuLimitFlags == -1,
            "older captures keep CPU limits, per-core usage, queues and page traffic unavailable");
        var topMemorySample = ServiceConnection.Parse(
            """{"type":"sample","topMemory":[{"pid":99,"name":"memory-user.exe","privateBytes":123,"created":456,"privateWorkingSetBytes":78}]}""");
        Check(topMemorySample is not null && topMemorySample.TopMemory is
            [{ Pid: 99, Name: "memory-user.exe", PrivateBytes: 123, Created: 456, PrivateWorkingSetBytes: 78 }],
            "the top memory process keeps its private RAM separate from its private allocation");
        var contention = ServiceConnection.Parse("""
            {"type":"sample","maxCoreCpu":99,"cpuPerformanceLimit":70,"cpuLimitFlags":2,
             "processorQueue":24,"logicalProcessors":8,"pagesInput":1000,"pagesOutput":500}
            """)!;
        Check(SignalMetric.CoreCpu.Value(contention) == 99 && SignalMetric.CpuLimit.Value(contention) == 70 &&
            SignalMetric.CpuQueue.Value(contention) == 24 && SignalMetric.PageTraffic.Value(contention) == 1500 &&
            contention.CpuLimitFlags == 2 && contention.LogicalProcessors == 8,
            "new counters round-trip through the tray protocol and retain their units");
        Check(oldSample is not null && double.IsNaN(SignalMetric.EfficiencyCores.Value(oldSample)) &&
            oldSample.PerformanceCoreBusy == -1 && oldSample.PowerMode == "",
            "older captures and non-hybrid CPUs show core types and power mode as not measured");
        var hybrid = ServiceConnection.Parse("""{"type":"sample","performanceCoreBusy":20,"efficiencyCoreBusy":95,"powerMode":"best-efficiency"}""")!;
        Check(SignalMetric.EfficiencyCores.Value(hybrid) == 95 && hybrid.PerformanceCoreBusy == 20 && hybrid.PowerMode == "best-efficiency",
            "core-type use and power mode round-trip through the tray protocol");
        SignalMetric[] pressureMetrics = [SignalMetric.GpuMemory, SignalMetric.KernelRam, SignalMetric.ThreadSwitches, SignalMetric.PendingWrites];
        Check(oldSample is not null && pressureMetrics.All(m => double.IsNaN(m.Value(oldSample))),
            "older samples do not plot a healthy zero for new resource counters");
        var pressure = ServiceConnection.Parse("""
            {"type":"sample","gpuMemoryUsedMb":3600,"gpuMemoryCapacityMb":4000,"gpuMemoryEngineBusy":28,
             "nonpagedPoolMb":1600,"modifiedPagesMb":800,"contextSwitchesPerSec":40000,"totalMemoryMb":16000,"diskWriteLatencyMs":25}
            """)!;
        Check(pressureMetrics.Select(m => m.Value(pressure)).SequenceEqual([90, 1600, 40000, 800]) &&
            pressure.GpuMemoryEngineBusy == 28 && pressure.TotalMemoryMb == 16000 && pressure.DiskWriteLatencyMs == 25,
            "saved values retain per-adapter GPU capacity and the corroborating RAM and write readings");
        var savedDrive = ServiceConnection.Parse("""
            {"type":"sample","windowsDrive":"C:","windowsDriveFreeMb":4096,"windowsDriveFreePercent":4,
             "windowsDriveLatencyMs":32,"findings":[{"category":"disk","culprit":"system"},
             {"category":"disk-space","culprit":"Windows drive","detail":"C: has 4.0 GB free (4.0%). Disk requests average 32 ms."}]}
            """)!;
        Check(oldSample is not null && double.IsNaN(SignalMetric.DriveFree.Value(oldSample)) &&
            SignalMetric.DriveFree.Worst([oldSample, savedDrive, new ServiceMessage { WindowsDriveFreePercent = 18 }]) == 4 &&
            IncidentPresentation.ResourceReadings(savedDrive).Contains("Windows drive C: free: 4096 MB (4%). Drive request time: 32 ms."),
            "captures show minimum free space and same-drive delay without treating missing space as zero");
        Check(IncidentPresentation.What(savedDrive) == "Storage delay" &&
            IncidentPresentation.Clues(savedDrive) == "Also: Low drive space may add lag" &&
            !savedDrive.Findings[1].BlamesProcess, "low space is a supporting clue and does not blame a process");
        var clues = new ServiceMessage { Findings = [
            new FindingRow { Category = "cpu", Culprit = "app.exe" },
            new FindingRow { Category = "power-mode", Culprit = "Power mode" },
            new FindingRow { Category = "core-type", Culprit = "Efficiency cores" },
            new FindingRow { Category = "latency", Culprit = "system" }] };
        Check(IncidentPresentation.What(clues) == "CPU contention" &&
            IncidentPresentation.Clues(clues) == "Also: Power saving mode, Efficiency cores busy",
            "power and core-type clues stay visible when another cause leads");
        Check(IncidentPresentation.Clues(new ServiceMessage { Findings = [new FindingRow { Category = "power-mode" }] }) == "" &&
            IncidentPresentation.What(new ServiceMessage { Findings = [new FindingRow { Category = "power-mode" }] }) == "Power saving mode" &&
            IncidentPresentation.NextStep(new ServiceMessage { Findings = [new FindingRow { Category = "power-mode" }] })
                .Contains("Best performance", StringComparison.Ordinal),
            "a power-mode lead names the mode and how to change it, with no duplicate clue line");
        Check(double.IsNaN(SignalMetric.PageTraffic.Value(new ServiceMessage { PagesInput = 10 })) &&
            SignalMetric.PageTraffic.Value(new ServiceMessage { PagesInput = 0, PagesOutput = 0 }) == 0,
            "partial paging data stays unavailable rather than showing a misleading combined total");
        Check(SignalMetric.CpuLimit.Worst([new ServiceMessage(), new ServiceMessage { CpuPerformanceLimit = 100 },
            new ServiceMessage { CpuPerformanceLimit = 70 }]) == 70 &&
            double.IsNaN(SignalMetric.CpuLimit.Worst([new ServiceMessage()])) &&
            SignalMetric.CoreCpu.Worst([new ServiceMessage { MaxCoreCpu = 20 }, new ServiceMessage { MaxCoreCpu = 99 }]) == 99,
            "saved peaks show the lowest CPU guarantee, highest core load, and never turn missing data into zero");
        var gpuSample = ServiceConnection.Parse("{\"type\":\"sample\",\"gpu\":97.5,\"gpuEngine\":\"3D\",\"cpuPerformance\":42," +
            "\"topGpu\":[{\"pid\":1234,\"name\":\"game.exe\",\"gpu\":96}]}");
        Check(gpuSample is not null && SignalMetric.Gpu.Value(gpuSample) == 97.5 && SignalMetric.CpuClock.Value(gpuSample) == 42 &&
            gpuSample.TopGpu is [{ Name: "game.exe", Gpu: 96 }], "GPU, engine, clock and GPU process rows are parsed");
        Check(ServiceConnection.Parse("{\"type\":\"sample\",\"topGpu\":[{\"pid\":1,\"name\":null}]}") is null, "GPU rows with null names are rejected");
        var gpuFinding = new ServiceMessage { Findings = [new FindingRow { Category = "gpu", Culprit = "game.exe", Pid = 1234, Created = 5 }] };
        Check(IncidentPresentation.Resource(gpuFinding) == SignalMetric.Gpu && gpuFinding.Findings[0].BlamesProcess,
            "a GPU finding graphs GPU load and can offer KILL for its process");
        Check(IncidentPresentation.Resource(new ServiceMessage { Findings = [new FindingRow { Category = "power", Culprit = "CPU clock" }] }) == SignalMetric.CpuClock,
            "a power finding graphs CPU clock");
        Check(IncidentPresentation.Evidence(new ServiceMessage { Stall = true }).Contains("unidentified"), "unexplained lag stays unidentified");
        const string savedRam = "RAM  92% used (  2505 MB free); largest user   2000 MB";
        const string newRam = "RAM is 92% full (2505 MB free). Process private memory: 2000 MB.";
        ServiceMessage Memory(string detail) => new() { Findings = [new FindingRow { Category = "memory", Detail = detail }] };
        Check(IncidentPresentation.Evidence(Memory(savedRam)) == "RAM is 92% full (2505 MB free).\nProcess private memory: 2000 MB." &&
            IncidentPresentation.Evidence(Memory(savedRam)) == IncidentPresentation.Evidence(Memory(newRam)),
            "saved and new RAM findings separate system use from process private memory, without padding or a semicolon");
        Check(IncidentPresentation.Evidence(Memory("RAM  99% used (    64 MB free); largest user not identified")) ==
            "RAM is 99% full (64 MB free).", "unattributed RAM evidence does not show a process value or an empty line");
        Check(IncidentPresentation.Who(incident) == "render-worker.exe", "culprit comes from a finding rather than top CPU");
        var storageFinding = ServiceConnection.Parse("""
            {"type":"incident","start":1000,"end":1000,
             "findings":[{"category":"disk","culprit":"copy.exe","detail":"Disk latency: 60 ms. Queue: 0. Top process I/O: read 1.2 MB/s, write 0.4 MB/s (all devices).",
             "processIoSharePercent":42.5}]}
            """)!;
        Check(IncidentPresentation.Who(storageFinding) == "copy.exe (43%)" &&
            IncidentPresentation.WhoTooltip(storageFinding).Contains("not disk-only") &&
            IncidentPresentation.WhoTooltip(storageFinding).Contains("not proof"),
            "storage findings show process I/O share in parentheses and clarify it does not prove disk-delay causation");
        Check(IncidentPresentation.Evidence(storageFinding) == "Disk latency: 60 ms. Queue: 0. Top process I/O: read 1.2 MB/s, write 0.4 MB/s (all devices).",
            "the Storage-delay incident details retain the measured process read and write rates");
        var oldStorageFinding = ServiceConnection.Parse("""
            {"type":"incident","start":1000,"end":1000,
             "findings":[{"category":"disk","culprit":"copy.exe"}]}
            """)!;
        Check(IncidentPresentation.Who(oldStorageFinding) == "copy.exe",
            "older storage findings without a measured process share keep their original culprit label");
        Check(IncidentPresentation.Who(new ServiceMessage
        {
            Findings = [new FindingRow { Category = "cpu", Culprit = "render-worker.exe", ProcessIoSharePercent = 42.5 }]
        }) == "render-worker.exe", "process I/O share is shown only for storage findings");
        Check(IncidentPresentation.Who(new ServiceMessage { TopCpu = first.TopCpu }) == "No bottleneck detected", "usage alone never fabricates a bottleneck");
        Check(IncidentPresentation.LiveTopProcess(new ServiceMessage { TopCpu = first.TopCpu,
            Findings = [new FindingRow { Category = "cpu-core", Culprit = "Core 3" }] }).Text == "Top CPU user: 88% of CPU / render-worker.exe",
            "a busy core names the biggest CPU user as context, using its share across all cores");
        Check(IncidentPresentation.Who(new ServiceMessage { Findings = [new FindingRow { Category = "stall", Culprit = "unknown" }] }) == "Unknown cause",
            "unknown finding does not implicate the System process");
        Check(IncidentPresentation.Who(new ServiceMessage { Findings = [new FindingRow { Category = "stall", Culprit = "unknown" },
            new FindingRow { Category = "memory", Culprit = "System memory" }] }) == "Unknown cause",
            "an unexplained stall ranked first stays the headline over load that cannot explain it");
        Check(IncidentPresentation.Who(new ServiceMessage { Findings = [new FindingRow { Category = "memory", Culprit = "system" }] }) == "Process not identified",
            "system-wide pressure without attribution never blames the Windows System process");
        Check(IncidentPresentation.Resource(new ServiceMessage { Findings = [new FindingRow { Category = "interrupts" }] }).Label == "Core interrupts",
            "per-core interrupt load is not relabeled CPU saturation");
        Check(ServiceConnection.Parse("{\"type\":\"incident\",\"start\":999999999999999999,\"end\":999999999999999999}") is null,
            "corrupt timestamps in saved metadata cannot crash date formatting");
        Check(ServiceConnection.Parse("{\"type\":\"incident\",\"start\":2,\"end\":1}") is null, "reversed incident windows are rejected");
        Check(ServiceConnection.Parse("{\"type\":\"sample\",\"findings\":null}") is null, "null finding arrays are rejected");
        Check(ServiceConnection.Parse("{\"type\":\"incident\",\"findings\":[null]}") is null, "null findings are rejected");
        const long Minute = 60_000, Hour = 60 * Minute, Day = 24 * Hour;
        Check(IncidentPresentation.Age(start, start + 59_000) == "just now" && IncidentPresentation.Age(start, start + 5 * Minute) == "5 min ago" &&
            IncidentPresentation.Age(start, start + Hour) == "1 hr ago" && IncidentPresentation.Age(start, start + 3 * Hour + 59 * Minute) == "3 hrs ago" &&
            IncidentPresentation.Age(start, start + Day) == "1 day ago" && IncidentPresentation.Age(start, start + 2 * Day) == "2 days ago" &&
            IncidentPresentation.Age(start + Minute, start) == "just now",
            "relative ages use the largest whole unit, singular where it is one, and never go negative under clock skew");
        Check(IncidentPresentation.ExactAge(start, start + 42_000) == "42s ago" && IncidentPresentation.ExactAge(start, start + 5 * Minute + 7_000) == "5m 07s ago" &&
            IncidentPresentation.ExactAge(start, start + 3 * Hour + 4 * Minute + 12_000) == "3h 04m 12s ago" &&
            IncidentPresentation.ExactAge(start, start + 2 * Day + 3 * Hour) == "2d 03h 00m 00s ago" && IncidentPresentation.ExactAge(start + Minute, start) == "0s ago",
            "exact ages count seconds, zero-pad lower units so the width holds while ticking, and never go negative");
        Check(IncidentPresentation.Span(Hour + 2 * Minute + 5_000) == "1:02:05" && IncidentPresentation.Span(59 * Minute) == "59:00",
            "long totals gain an hours field instead of overflowing minutes");
        Check(IncidentHistoryView.Matches(new ServiceMessage { Findings = [new FindingRow { Category = "stall", Culprit = "unknown" }] }, "unknown cause"),
            "History search finds a cause by the same name Top causes shows");
        var ranked = CauseRanking.Rank(
        [
            new("often.exe", "CPU pressure", start, 1_000), new("often.exe", "CPU pressure", start + 1, 1_000),
            new("often.exe", "Memory pressure", start + 2, 1_000), new("rare.exe", "Disk latency", start - Hour, 9_000),
            new("tie.exe", "CPU pressure", start, 3_000),
        ]);
        Check(ranked.Select(c => c.Name).SequenceEqual(["rare.exe", "often.exe", "tie.exe"]) &&
            ranked[1] is { Count: 3, TotalMs: 3_000, Mechanism: "CPU pressure", LastStart: var last1 } && last1 == start + 2,
            "causes rank by total disrupted time, then count, with the most frequent mechanism and the latest occurrence");
        Check(CauseRanking.Sample(new ServiceMessage { Type = "incident", Marked = true, TopCpu = first.TopCpu }) is null &&
            CauseRanking.Sample(incident) is { Name: "render-worker.exe" },
            "a capture with nothing measured implicates no cause");
        CauseSample Sample(string category, string detail = "", long duration = 1_000) =>
            new("system", category, start, duration, category, detail);
        var ram = Enumerable.Repeat(Sample("memory", "RAM is 92% full."), 30).ToArray();
        Check(BottleneckAdvice.Describe(ram[..29], true, true).Text.Contains("29 of 30 incidents") &&
            BottleneckAdvice.Describe(ram, true, true) is { Text: "More RAM may help.", Prominent: true } ramAdvice &&
            ramAdvice.Evidence.Contains("30 of 30 incidents"),
            "the card waits for 30 distinct incidents before suggesting RAM from recorded RAM pressure");
        Check(BottleneckAdvice.Describe(ram, false, true).Text == "Loading saved incidents..." &&
            BottleneckAdvice.Describe(ram, true, false).Text.Contains("Saved history unavailable") &&
            BottleneckAdvice.Describe(ram[..29], true, false).Text.Contains("29 incidents available"),
            "loading or incomplete history never produces a hardware suggestion");
        foreach (var (category, expected) in new[]
        {
            ("cpu", "faster CPU"), ("cpu-core", "faster single-core"), ("cpu-queue", "more cores"),
            ("gpu", "faster GPU"), ("gpu-memory", "more graphics memory"), ("paging", "More RAM"),
            ("disk", "Check storage activity"), ("driver", "don't identify a hardware upgrade")
        })
            Check(BottleneckAdvice.Describe(Enumerable.Repeat(Sample(category), 30).ToArray(), true, true).Text.Contains(expected),
                $"{category} uses an evidence-appropriate system suggestion");
        Check(!BottleneckAdvice.Describe(Enumerable.Repeat(Sample("memory", "Hard page faults: 900/s."), 30).ToArray(), true, true).Text.Contains("More RAM") &&
            !BottleneckAdvice.Describe(Enumerable.Repeat(Sample("memory", "Commit charge is 99% of its limit."), 30).ToArray(), true, true).Text.Contains("More RAM"),
            "hard faults and commit usage alone do not claim that more RAM is needed");
        var mixed = Enumerable.Repeat(Sample("cpu"), 29).Append(Sample("driver", duration: 30_000)).ToArray();
        Check(BottleneckAdvice.Describe(mixed, true, true).Text.Contains("don't identify a hardware upgrade") &&
            BottleneckAdvice.Describe(Enumerable.Repeat(Sample("cpu"), 15).Concat(Enumerable.Repeat(Sample("gpu"), 15)).ToArray(), true, true).Text.Contains("No clear main bottleneck"),
            "longer unsupported incidents and tied causes are not replaced with a convenient hardware recommendation");
        string logDirectory = Directory.CreateTempSubdirectory("hotspot-log").FullName;
        try
        {
            string Line(long at, string culprit) => System.Text.Json.JsonSerializer.Serialize(new ServiceMessage
            {
                Type = "incident", Start = at, End = at + 1000, Findings = [new FindingRow { Category = "cpu", Culprit = culprit }]
            }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            File.WriteAllLines(Path.Combine(logDirectory, "incidents.jsonl.1"), [Line(start - 2 * Day, "old.exe")]);
            File.WriteAllLines(Path.Combine(logDirectory, "incidents.jsonl"), [Line(start - Day, "new.exe"), "{not json", "", Line(start, "new.exe")]);
            Directory.CreateDirectory(Path.Combine(logDirectory, "captures"));
            var (saved, complete) = IncidentLog.Load(logDirectory);
            Check(!complete && saved.Select(i => IncidentPresentation.Who(i)).SequenceEqual(["old.exe", "new.exe", "new.exe"]),
                "the saved log reads the rotated file first and reports incomplete history when a line is malformed");
            File.WriteAllLines(Path.Combine(logDirectory, "incidents.jsonl"), [Line(start - Day, "new.exe"), Line(start, "new.exe")]);
            Check(IncidentLog.FindDirectory([new ServiceMessage { Timeline = Path.Combine(logDirectory, "captures", "t.jsonl") }]) == logDirectory,
                "the log is found beside a known timeline's captures folder");
            RunTopCausesChecks(logDirectory, incident, start, screenshots);
        }
        finally
        {
            Directory.Delete(logDirectory, recursive: true);
        }

        using var chart = new TimelineChart(incident) { Width = 900 };
        Check(chart.SelectedSample is null && chart.TabStop, "chart starts in peaks mode and supports keyboard focus");
        typeof(TimelineChart).GetMethod("OnKeyDown", PrivateInstance)!.Invoke(chart, [new KeyEventArgs(Keys.Home)]);
        Check(chart.SelectedSample?.Time == start, "Home selects the first measured second");
        typeof(TimelineChart).GetMethod("OnKeyDown", PrivateInstance)!.Invoke(chart, [new KeyEventArgs(Keys.End)]);
        Check(chart.SelectedSample?.Time == start + 3000, "End selects the last measured second");
        typeof(TimelineChart).GetMethod("OnKeyDown", PrivateInstance)!.Invoke(chart, [new KeyEventArgs(Keys.Escape)]);
        Check(chart.SelectedSample is null, "Escape clears pinned selection and restores peaks");
        Check(SignalPlot.X(start + 1500, [first, last], new Rectangle(0, 0, 100, 30)) == 50, "timeline uses elapsed time");
        Check(SignalPlot.ScaleTop([first, last], IncidentPresentation.Resource(first)) == 100, "CPU sparklines retain a stable percent scale");
        using (var gap = new Bitmap(100, 30))
        using (Graphics g = Graphics.FromImage(gap))
        {
            g.Clear(DarkUi.Background);
            SignalPlot.Draw(g, [first, last], IncidentPresentation.Resource(first), new Rectangle(2, 2, 96, 26), 100, DarkUi.Accent);
            Check(Enumerable.Range(10, 80).All(x => Enumerable.Range(0, 30).All(y => gap.GetPixel(x, y).ToArgb() == DarkUi.Background.ToArgb())),
                "recording gaps have no invented connecting line anywhere between the real samples");
        }

        ServiceMessage? opened = null;
        using var historyHost = new FlyoutForm();
        var history = (IncidentHistoryView)Get(historyHost, "_history")!;
        historyHost.IncidentClicked += i => opened = i;
        historyHost.UpdateContent(true, first, [incident], []);
        historyHost.ShowNear(new Point(Screen.PrimaryScreen!.WorkingArea.Right, Screen.PrimaryScreen.WorkingArea.Bottom));
        IntPtr popupHandle = historyHost.Handle;
        Rectangle popupBounds = historyHost.Bounds;
        int formsBeforeHistory = Application.OpenForms.Count;
        ((RadioButton)Get(historyHost, "_historyTab")!).PerformClick();
        Check(history.Visible && historyHost.Handle == popupHandle && historyHost.Bounds == popupBounds && Application.OpenForms.Count == formsBeforeHistory,
            "History changes the same popup content without creating, resizing, or moving a window");
        history.UpdateIncidents([incident, new ServiceMessage { Type = "incident", Start = start - 5000, End = start - 5000, Summary = "Older disk pressure" }]);
        var search = (TextBox)Get(history, "_search")!;
        var list = (IncidentList)Get(history, "_list")!;
        var actions = (FlowLayoutPanel)Get(history, "_actions")!;
        var historyStatus = (Label)Get(history, "_status")!;
        Check(list.Count == 2 && list.Selected is not null, "history exposes all incidents with a selection");
        Check(list.AccessibilityObject.GetChildCount() == 2, "painted history exposes real accessible rows");
        list.AccessibilityObject.GetChild(0)!.Select(AccessibleSelection.TakeSelection | AccessibleSelection.TakeFocus);
        Key(list, Keys.Enter);
        Check(ReferenceEquals(opened, incident), "accessible selection and Enter open the actual incident");
        historyHost.Show();
        search.Text = "render";
        int sectionGap = DarkUi.Scale(DarkUi.SectionGap, history.DeviceDpi);
        Check(list.Count == 1 && !historyStatus.Visible && actions.Top - list.Top - list.RowTextHeight == sectionGap &&
            historyHost.Bounds == popupBounds, "one matching row leaves only a section gap before the actions without resizing the popup");
        SaveScreenshot(historyHost, screenshots, "history-filtered.png");
        search.Text = "no matching process";
        Check(list.Count == 0 && list.Selected is null && list.Height == 0 && historyStatus is { Visible: true, Text: "No matches" } &&
            historyStatus.Top == list.Top && actions.Top - historyStatus.Bottom == sectionGap,
            "no matches replaces the rows with a single message and keeps actions nearby");
        SaveScreenshot(historyHost, screenshots, "history-no-matches.png");
        search.Clear();
        Key(list, Keys.Down);
        history.UpdateIncidents([incident, new ServiceMessage { Type = "incident", Start = start - 5000, End = start - 5000, Summary = "Older disk pressure" }]);
        Check(list.Selected?.Start == start - 5000, "history refresh preserves selection");
        Key(list, Keys.Enter);
        Check(opened?.Start == start - 5000, "Enter opens the keyboard-selected row");
        historyHost.Show();
        Application.DoEvents();
        search.Clear();
        history.UpdateIncidents(Enumerable.Range(0, 50).Select(i => new ServiceMessage
        {
            Type = "incident", Start = start - i * 5000, End = start - i * 5000, Findings = first.Findings
        }));
        int historyDpi = historyHost.DeviceDpi;
        foreach (int dpi in new[] { 96, 120, historyDpi }.Distinct())
        {
            if (historyHost.DeviceDpi != dpi) ChangeDpi(historyHost, dpi);
            Application.DoEvents();
            int rows = list.Height / list.ItemHeight;
            Check(rows > 1 && rows < list.Count && list.Height == rows * list.ItemHeight && actions.Top == list.Bottom &&
                history.ClientSize.Height - actions.Bottom < rows,
                $"History fills the available space with whole rows and no empty footer at {dpi} DPI");
            Key(list, Keys.Home);
            Key(list, Keys.End);
            Check(list.Selected?.Start == start - 49 * 5000 && list.TopIndex == list.Count - rows,
                $"keyboard navigation brings the last full page into view at {dpi} DPI (top {list.TopIndex}, visible rows {rows})");
        }
        if (historyHost.DeviceDpi != historyDpi) ChangeDpi(historyHost, historyDpi);
        Check(list.AccessibilityObject.GetChildCount() == 50, "all retained rows are accessible even when offscreen");
        const int ExtendedWindowStyle = -20;
        const int Composited = 0x02000000;
        const uint MouseWheelMessage = 0x020A;
        const int WheelDelta = 120;
        Check((GetWindowLong(historyHost.Handle, ExtendedWindowStyle) & Composited) == 0 &&
            Descendants(historyHost).Where(c => c is DarkLabel or IncidentList or Sparkline || c.GetType().Name is "DarkButton" or "DarkTab")
                .All(c => (bool)typeof(Control).GetMethod("GetStyle", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(c, [ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint])!),
            "each painted control presents its own buffered frame, so a hover or live update never repaints the whole popup");
        list.TopIndex = 0;
        int selectionBeforeScroll = list.SelectedIndex;
        int repaints = 0;
        list.Invalidated += (_, _) => repaints++;
        history.UpdateIncidents(list.Items.Cast<ServiceMessage>().ToArray());
        Check(repaints == 0 && list.TopIndex == 0, "unchanged live refresh never invalidates or resets a scrolled history list");
        for (int i = 0; i < 12; i++)
        {
            SendMessage(list.Handle, MouseWheelMessage, (IntPtr)(-WheelDelta << 16), IntPtr.Zero);
            list.Update();
        }
        int scrolledTop = list.TopIndex;
        Check(scrolledTop > 0 && list.SelectedIndex == selectionBeforeScroll,
            $"rapid native wheel scrolling moves history without changing the selected incident (top {scrolledTop}, height {list.Height}, items {list.Items.Count}, sel {list.SelectedIndex}/{selectionBeforeScroll})");
        for (int i = 0; i < 12; i++)
            SendMessage(list.Handle, MouseWheelMessage, (IntPtr)(WheelDelta << 16), IntPtr.Zero);
        Check(list.TopIndex < scrolledTop && list.AccessibilityObject.GetChildCount() == 50,
            "reverse wheel scrolling preserves all native accessible incident rows");
        list.TopIndex = 0;
        int halfNotch = -WheelDelta / 2;
        SendMessage(list.Handle, MouseWheelMessage, (IntPtr)(halfNotch << 16), IntPtr.Zero);
        Check(list.TopIndex == 0, "partial wheel movement accumulates without jumping an entire row");
        SendMessage(list.Handle, MouseWheelMessage, (IntPtr)(halfNotch << 16), IntPtr.Zero);
        Check(list.TopIndex > 0, "two partial wheel movements produce the configured scroll step");
        for (int i = 0; i < 30; i++)
            SendMessage(list.Handle, MouseWheelMessage, (IntPtr)(-WheelDelta << 16), IntPtr.Zero);
        Check(list.TopIndex >= 0 && list.TopIndex < list.Items.Count && list.SelectedIndex == selectionBeforeScroll,
            "scrolling beyond the last incident stays bounded without changing selection");
        Key(list, Keys.Home);
        Key(list, Keys.PageDown);
        Check(list.TopIndex > 0, "keyboard paging still scrolls the buffered list");
        int selectedBeforeHover = list.SelectedIndex;
        var hoverRow = new Point(12, 12);
        Mouse(list, "OnMouseMove", hoverRow);
        Check((int)Get(list, "_hoverIndex")! == list.IndexFromPoint(hoverRow) && list.SelectedIndex == selectedBeforeHover,
            "row hover feedback is synchronous and never steals the keyboard selection");
        Mouse(list, "OnMouseLeave", Point.Empty);
        historyHost.Show();
        search.Clear();
        CheckDarkWindow(historyHost);
        SaveScreenshot(historyHost, screenshots, "incident-history.png");
        CheckNoClippedText(historyHost, "History");
        search.Text = "render";
        ((RadioButton)Get(historyHost, "_liveTab")!).PerformClick();
        Check(!history.Visible && ((Panel)Get(historyHost, "_live")!).Visible, "Live returns in place to the diagnosis");
        ((RadioButton)Get(historyHost, "_historyTab")!).PerformClick();
        Check(search.Text == "render" && historyHost.Handle == popupHandle && Application.OpenForms.Count == formsBeforeHistory,
            "switching tabs preserves history search and creates no additional form");
        historyHost.UpdateContent(false, null, [incident], [], captureStatus: "Disconnected");
        Check(history.Visible && list.Count == 1 && search.Text == "render" && !((Button)Get(historyHost, "_capture")!).Enabled,
            "offline updates keep in-place history, preserve search, and disable the shared capture action");
        historyHost.UpdateContent(true, first, [incident], [], capturePending: true, captureStatus: "Saving");
        Check(history.Visible && ((Button)Get(historyHost, "_capture")!).Text == "Saving...",
            "capture progress updates in place without navigating away from history");
        int clears = 0;
        historyHost.ClearRequested += () => clears++;
        var clear = (Button)Get(history, "_clear")!;
        var clearWarning = (Label)Get(history, "_clearWarning")!;
        history.UpdateCaptureState(true, "");
        Check(clear.Enabled, "Clear is available while incidents exist");
        Point clearPosition = clear.PointToScreen(Point.Empty);
        clear.PerformClick();
        Check(clear.PointToScreen(Point.Empty) == clearPosition && clearWarning.Visible && clearWarning.Right <= actions.Width,
            "arming Clear keeps the second click in place and the warning fits beside it");
        historyHost.UpdateContent(true, first, [incident], [], captureStatus: "Saved capture");
        Check(clears == 0 && clear.Text.Contains("Confirm") && clearWarning is { Visible: true, Text: "Keeps WPR traces" },
            "the first Clear click only arms it, and its warning survives live status refreshes");
        clear.PerformClick();
        Check(clears == 1 && !clear.Text.Contains("Confirm"), "a second click confirms Clear once and disarms it");
        clear.PerformClick();
        SaveScreenshot(historyHost, screenshots, "history-clear-confirm.png");
        CheckNoClippedText(historyHost, "History clear confirmation");
        ((RadioButton)Get(historyHost, "_liveTab")!).PerformClick();
        ((RadioButton)Get(historyHost, "_historyTab")!).PerformClick();
        Check(clears == 1 && !clear.Text.Contains("Confirm"), "leaving History disarms an unconfirmed Clear");
        historyHost.UpdateContent(true, first, [], []);
        Check(!clear.Enabled, "Clear is disabled when there is nothing to delete");
        historyHost.Hide();

        using var flyout = new FlyoutForm();
        for (int i = 0; i < 60; i++)
            flyout.RecordSample(new ServiceMessage { Time = start - 60000 + i * 1000, Cpu = i < 35 ? 9 + i % 12 : 85 + i % 10, NormalLateMs = i < 35 ? 2 : 65 + i % 7 * 12 });
        long beforeRecentRender = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        flyout.UpdateContent(true, first, [incident], []);
        Check(((List<ServiceMessage>)Get(flyout, "_samples")!).Count == 60, "live trends collect while hidden and stay bounded to the last minute");
        flyout.RecordSample(first);
        Check(((List<ServiceMessage>)Get(flyout, "_samples")!).Count == 60, "duplicate samples never distort the sparkline time axis");
        Check(!Descendants(flyout).Any(c => c is TabControl or ListView), "live popup has no tabs or telemetry grid");
        flyout.ShowNear(new Point(Screen.PrimaryScreen!.WorkingArea.Right, Screen.PrimaryScreen.WorkingArea.Bottom));
        var recentList = (IncidentList)Get(flyout, "_recent")!;
        Check(recentList.Height >= recentList.RowTextHeight, "compact popup shows the whole recent incident row without clipping");
        var diagnosisView = (DiagnosisView)Get(flyout, "_diagnosis")!;
        var memoryGraph = (Sparkline)Get(flyout, "_memory")!;
        var resourceGraph = (Sparkline)Get(flyout, "_resource")!;
        var actionStrip = (Panel)Get(flyout, "_actions")!;
        var recentHeading = (Label)Get(flyout, "_recentHeading")!;
        var recentAgeTip = (ToolTip)Get(flyout, "_recentAgeTip")!;
        var statusLine = (Label)Get(flyout, "_status")!;
        Check(!statusLine.Visible && diagnosisView.Bottom <= recentHeading.Top &&
            recentHeading.Bottom == recentList.Top && recentList.Bottom == statusLine.Top &&
            statusLine.Bottom == memoryGraph.Top && memoryGraph.Bottom == resourceGraph.Top &&
            resourceGraph.Bottom == actionStrip.Top &&
            recentList.Bottom <= actionStrip.Top &&
            flyout.PointToClient(actionStrip.PointToScreen(new Point(0, actionStrip.Height))).Y == flyout.ClientSize.Height - flyout.Padding.Bottom,
            "Live groups diagnosis and Last incident above the graphs, with controls anchored to the bottom");
        using (var frame = new Bitmap(flyout.Width, flyout.Height))
        {
            flyout.DrawToBitmap(frame, new Rectangle(Point.Empty, flyout.Size));
            Label LabelOf(string name) => (Label)Get(Get(flyout, "_diagnosis")!, name)!;
            int eyebrowGap = InkSpan(frame, flyout, LabelOf("_who")).Top - InkSpan(frame, flyout, LabelOf("_what")).Bottom;
            Rectangle rowName = recentList.RectangleToScreen(new Rectangle(0, 0, recentList.Width / 2, (int)Get(recentList, "_nameLine")!));
            Rectangle rowDetail = recentList.RectangleToScreen(new Rectangle(0, (int)Get(recentList, "_nameLine")!,
                recentList.Width / 2, (int)Get(recentList, "_metaLine")!));
            int headingGap = InkSpan(frame, flyout, rowName).Top - InkSpan(frame, flyout, recentHeading).Bottom;
            int detailGap = InkSpan(frame, flyout, rowDetail).Top - InkSpan(frame, flyout, rowName).Bottom;
            Check(Math.Abs(headingGap - detailGap) <= DarkUi.Scale(2, flyout.DeviceDpi) && recentList.Top == recentHeading.Bottom,
                $"Last incident keeps balanced line gaps ({headingGap} and {detailGap} px; prior diagnosis gap {eyebrowGap} px)");
        }
        long ageCheckedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string? hoverAge = recentAgeTip.GetToolTip(recentHeading);
        Check(recentHeading.Visible && recentHeading.Text == $"Last incident / {IncidentPresentation.When(incident.Start)}" &&
            (hoverAge == IncidentPresentation.Age(incident.Start, ageCheckedAt) ||
             hoverAge == IncidentPresentation.Age(incident.Start, beforeRecentRender)) &&
            recentHeading.AccessibleDescription == hoverAge,
            "Last incident shows the exact time with its relative age in the tooltip and accessible description");
        var paintedRecentAges = (Dictionary<int, string>)Get(recentList, "_paintedAges")!;
        Check(paintedRecentAges.TryGetValue(0, out string? recentAge) && recentAge.Length == 0,
            "the recent incident's relative age is no longer repeated on the row's far right");
        Check(Screen.FromControl(flyout).WorkingArea.Contains(flyout.Bounds), "live window stays inside monitor working area after scaling");
        Rectangle trayArea = Screen.PrimaryScreen!.WorkingArea;
        int trayGap = DarkUi.Scale(DarkUi.Grid, flyout.DeviceDpi);
        Check(flyout.Bottom == trayArea.Bottom - trayGap && flyout.Right == trayArea.Right - trayGap,
            "popup docks to the notification-area corner, directly above the taskbar");
        flyout.Hide();
        flyout.ShowNear(new Point(trayArea.Left + trayArea.Width / 2, trayArea.Top));
        Check(flyout.Bottom == trayArea.Bottom - trayGap && flyout.Right == trayArea.Right - trayGap,
            "hotkey or menu invocation away from the taskbar still docks above the tray");
        Rectangle beforeDpiChange = flyout.Bounds;
        int originalDpi = flyout.DeviceDpi, movedDpi = originalDpi * 3 / 2;
        ChangeDpi(flyout, movedDpi);
        Application.DoEvents();
        int movedGap = DarkUi.Scale(DarkUi.Grid, movedDpi);
        Check(flyout.DeviceDpi == movedDpi &&
            flyout.Width == Math.Min(Math.Max(DarkUi.Scale(480, movedDpi), flyout.MinimumSize.Width), trayArea.Width) &&
            flyout.Right == trayArea.Right - movedGap && trayArea.Contains(flyout.Bounds),
            "a DPI change from a monitor disconnect rebuilds the popup's width at the new DPI and re-docks it above the tray");
        CheckNoClippedText(flyout, "Live after DPI change");
        ChangeDpi(flyout, originalDpi);
        Application.DoEvents();
        Check(flyout.Bounds == beforeDpiChange, "returning to the original DPI restores the exact docked bounds");
        int fittedHeight = flyout.Height;
        var captureAction = (Button)Get(flyout, "_capture")!;
        int memoryTop = memoryGraph.PointToScreen(Point.Empty).Y;
        Rectangle headingBounds = recentHeading.Bounds, recentBounds = recentList.Bounds;
        flyout.UpdateContent(true, first, [incident], [], captureStatus: "Saved capture");
        Check(statusLine.Visible && flyout.Height == fittedHeight && flyout.Bottom == trayArea.Bottom - trayGap &&
            memoryGraph.PointToScreen(Point.Empty).Y == memoryTop && statusLine.Top == recentList.Bottom &&
            memoryGraph.Top == statusLine.Bottom &&
            resourceGraph.Bottom == actionStrip.Top &&
            captureAction.Top == actionStrip.Padding.Top &&
            captureAction.Bottom == actionStrip.Height &&
            recentHeading.Bounds == headingBounds && recentList.Bounds == recentBounds,
            "a status line appears without moving Last incident, the graphs, or the popup");
        Check(statusLine.Left == memoryGraph.Left && statusLine.Right == memoryGraph.Right,
            "a visible status line uses the same content anchors as the graphs");
        flyout.UpdateContent(true, first, [incident], []);
        Check(!statusLine.Visible && flyout.Height == fittedHeight && flyout.Bottom == trayArea.Bottom - trayGap,
            "clearing the status keeps the popup's height");
        CheckDarkWindow(flyout);
        var liveTab = (RadioButton)Get(flyout, "_liveTab")!;
        var historyTab = (RadioButton)Get(flyout, "_historyTab")!;
        var causesTab = (RadioButton)Get(flyout, "_causesTab")!;
        var capture = (Button)Get(flyout, "_capture")!;
        int navigationGrid = (int)Math.Round(DarkUi.Grid * flyout.DeviceDpi / 96.0);
        Check(new Control[] { liveTab, historyTab, causesTab, capture }.All(c => c.Width % navigationGrid == 0) &&
            capture.Parent == actionStrip && actionStrip.Top > recentList.Bottom &&
            diagnosisView.TabIndex < recentHeading.TabIndex && recentHeading.TabIndex < recentList.TabIndex &&
            recentList.TabIndex < statusLine.TabIndex && statusLine.TabIndex < memoryGraph.TabIndex &&
            memoryGraph.TabIndex < resourceGraph.TabIndex && resourceGraph.TabIndex < actionStrip.TabIndex,
            "measured controls and keyboard order follow diagnosis, Last incident, graphs, then the control strip");
        Check(liveTab.Checked && !historyTab.Checked && !causesTab.Checked && (liveTab.AccessibilityObject.State & AccessibleStates.Checked) != 0,
            "Live, History and Top causes expose mutually exclusive navigation with an accessible selected state");
        Check(capture.Text == "&Capture now" && capture.Parent != liveTab.Parent &&
            capture.Left == 0 && capture.FlatAppearance.BorderSize > 0 &&
            liveTab.FlatAppearance.BorderSize == 0 && liveTab.FlatAppearance.CheckedBackColor == DarkUi.Background,
            "Capture now aligns with the diagnosis text and remains an outlined action, not a navigation tab");
        int captureRequests = 0;
        flyout.CaptureRequested += () => captureRequests++;
        capture.PerformClick();
        Check(captureRequests == 1 && liveTab.Checked && !historyTab.Checked,
            "Capture invokes its action without changing the selected page");
        historyTab.PerformClick();
        capture.PerformClick();
        Check(captureRequests == 1 && !capture.Visible && historyTab.Checked && !liveTab.Checked,
            "the contextual capture action is hidden while reviewing History");
        liveTab.PerformClick();
        PropertyInfo pressed = capture.GetType().GetProperty("Pressed")!, hovered = capture.GetType().GetProperty("Hover")!;
        Mouse(capture, "OnMouseEnter", Point.Empty);
        Mouse(capture, "OnMouseDown", Point.Empty);
        Check((bool)hovered.GetValue(capture)! && (bool)pressed.GetValue(capture)!, "actions show hover and pressed states in the same input message");
        Mouse(capture, "OnMouseLeave", Point.Empty);
        Check(!(bool)hovered.GetValue(capture)! && !(bool)pressed.GetValue(capture)!, "leaving an action clears hover and pressed immediately");
        Mouse(liveTab, "OnMouseEnter", Point.Empty);
        Check((bool)liveTab.GetType().GetProperty("Hover")!.GetValue(liveTab)!, "tabs show hover immediately");
        Mouse(liveTab, "OnMouseLeave", Point.Empty);
        liveTab.PerformClick();
        Control[] leftAligned = [diagnosisView, memoryGraph, resourceGraph, recentList, actionStrip];
        Check(leftAligned.All(c => flyout.PointToClient(c.PointToScreen(Point.Empty)).X == flyout.Padding.Left &&
            flyout.PointToClient(c.PointToScreen(new Point(c.Width, 0))).X == flyout.ClientSize.Width - flyout.Padding.Right),
            "diagnosis, graphs, recent incident and control strip share exact content anchors");
        Check(Descendants((Control)Get(flyout, "_diagnosis")!).OfType<Label>().All(l => l is DarkLabel && l.Left == 0),
            "every diagnosis line uses the same unpadded text origin, including the larger culprit font");
        Check(Descendants(flyout).OfType<Sparkline>().Count() == 2 && memoryGraph.AccessibleName == SignalMetric.Memory.Label &&
            resourceGraph.AccessibleName == SignalMetric.Cpu.Label, "Live always graphs RAM and CPU");
        Label liveEvidence = (Label)Get((DiagnosisView)Get(flyout, "_diagnosis")!, "_evidence")!;
        Check(liveEvidence.Height == DarkUi.LineHeight(liveEvidence.Font, flyout.DeviceDpi),
            "one-line evidence keeps the next step directly beneath it without an empty line");
        Check(diagnosisView.Controls.OfType<Label>().All(l => l.Visible == (l.Text.Length > 0)) &&
            diagnosisView.Controls.OfType<Label>().Where(l => l.Visible).Max(l => l.Bottom) <= diagnosisView.Height - diagnosisView.Padding.Bottom,
            "diagnosis stacks its non-empty lines at the top of its reserved block, ending at least one section gap above the graphs");
        SaveScreenshot(flyout, screenshots, "live-status.png");
        var graphicsDelay = new ServiceMessage
        {
            Type = "sample", Time = start + 1000, Health = "warn", NormalLateMs = 45, GpuMemoryUsedMb = 3680, GpuMemoryCapacityMb = 4000,
            Findings =
            [
                new FindingRow { Category = "gpu-memory", Culprit = "Graphics memory",
                    Detail = "3680 of 4000 MB used. An engine on that GPU is 28% busy.", Severity = "warn" },
                new FindingRow { Category = "power-mode", Culprit = "Power mode" },
                new FindingRow { Category = "core-type", Culprit = "Efficiency cores" }
            ]
        };
        flyout.RecordSample(graphicsDelay);
        flyout.UpdateContent(true, graphicsDelay, [incident], []);
        Check(diagnosisView.AccessibleDescription!.Contains("GPU memory near full / suspected") &&
            ((Label)Get(diagnosisView, "_evidence")!).Text == "GPU memory: 92%" &&
            ((Label)Get(diagnosisView, "_clues")!).Text == "Also: Power saving mode" &&
            ((Sparkline)Get(flyout, "_resource")!).AccessibleName == SignalMetric.Cpu.Label,
            "Live keeps the CPU graph while showing a short GPU diagnosis and one supporting clue");
        SaveScreenshot(flyout, screenshots, "live-gpu-memory-clue.png");
        flyout.RecordSample(new ServiceMessage { Time = start + 2000, Cpu = first.Cpu, NormalLateMs = first.NormalLateMs });
        flyout.UpdateContent(true, first, [incident], []);
        var pin = Descendants(flyout).OfType<Button>().Single(b => b.AccessibleName == "Keep on top");
        var closeAction = Descendants(flyout).OfType<Button>().Single(b => b.AccessibleName == "Close");
        Check(pin.Text == DarkUi.PinIcon && pin.Top == closeAction.Top && pin.Size == closeAction.Size &&
            closeAction.Left - pin.Right == DarkUi.Scale(DarkUi.Grid, flyout.DeviceDpi) && pin.TabIndex < closeAction.TabIndex,
            "pin is a Segoe icon action one grid step left of Close, aligned with it and before it in tab order");
        pin.PerformClick();
        typeof(Form).GetMethod("OnDeactivate", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(flyout, [EventArgs.Empty]);
        Check(flyout.TopMost && flyout.Visible && pin.Text == DarkUi.PinnedIcon && pin.ForeColor == DarkUi.Accent &&
            pin.AccessibleName == "Unpin" && flyout.Text == "hotspot",
            "a pinned popup stays open and on top when focus leaves, without changing its title");
        SaveScreenshot(flyout, screenshots, "live-pinned.png");
        (int pinnedInk, bool pinnedClean) = IconInk(pin);
        pin.PerformClick();
        Check(!flyout.TopMost && pin.Text == DarkUi.PinIcon && pin.AccessibleName == "Keep on top" && flyout.Text == "hotspot",
            "unpinning restores the transient popup");
        (int outlineInk, bool outlineClean) = IconInk(pin);
        Check(pinnedClean && outlineClean && pinnedInk > outlineInk && outlineInk > 0,
            "the pinned icon is the whole pin, filled in solid accent, with no ClearType color fringes");
        flyout.Size = flyout.MinimumSize;
        Application.DoEvents();
        Check(capture.Parent!.ClientRectangle.Contains(capture.Bounds) &&
            liveTab.Parent!.ClientRectangle.Contains(historyTab.Bounds) &&
            capture.ClientSize.Width >= TextRenderer.MeasureText(capture.Text.Replace("&", ""), capture.Font).Width + capture.Padding.Horizontal,
            "navigation and the complete Capture now label fit at the minimum popup width");
        SaveScreenshot(flyout, screenshots, "live-small.png");
        Check(recentList.Height >= recentList.RowTextHeight, "the minimum popup size still shows the whole recent incident row");
        var powerSavingLive = new ServiceMessage
        {
            Type = "sample", Time = start + 3000, Health = "warn",
            Findings = [new FindingRow { Category = "power-mode", Culprit = "Power mode", Detail = "Best power efficiency" }]
        };
        bool bestPerformanceSaved = new WindowsPowerModeController().IsBestPerformanceConfigured();
        flyout.UpdateContent(true, powerSavingLive, [incident], []);
        var powerAction = (Button)Get(diagnosisView, "_powerModeButton")!;
        var taskManager = (Button)Get(flyout, "_taskManager")!;
        int actionGap = DarkUi.Scale(DarkUi.ItemGap, flyout.DeviceDpi);
        var livePage = (Panel)Get(flyout, "_live")!;
        Check(powerAction.Visible == !bestPerformanceSaved &&
            (!powerAction.Visible || powerAction.Parent == capture.Parent && powerAction.Top == capture.Top &&
                powerAction.Parent == actionStrip && capture.Right + actionGap == powerAction.Left &&
                actionStrip.ClientRectangle.Contains(powerAction.Bounds)) &&
            actionStrip.Parent == livePage && actionStrip.Top >= statusLine.Bottom && capture.Left == 0 &&
            capture.TabIndex < powerAction.TabIndex && actionStrip.ClientRectangle.Contains(capture.Bounds),
            "Capture stays first in the fixed strip, and an unneeded power action is hidden");
        Check(taskManager.Visible && taskManager.Top == capture.Top && taskManager.Height == capture.Height &&
            taskManager.Right == actionStrip.ClientSize.Width && powerAction.Right + actionGap <= taskManager.Left &&
            powerAction.TabIndex < taskManager.TabIndex &&
            taskManager.Width >= TextRenderer.MeasureText("Task Manager", taskManager.Font).Width + taskManager.Padding.Horizontal,
            $"Task Manager fits at the right of the bottom row at minimum width (power ends at {powerAction.Right}, Task Manager starts at {taskManager.Left})");
        using (var stripFrame = new Bitmap(actionStrip.Width, actionStrip.Height))
        {
            actionStrip.DrawToBitmap(stripFrame, actionStrip.ClientRectangle);
            Check(stripFrame.GetPixel(0, 0).ToArgb() == DarkUi.Background.ToArgb() &&
                stripFrame.GetPixel(actionStrip.Width - 1, 0).ToArgb() == DarkUi.Background.ToArgb(),
                "no divider line separates the control strip from the display");
        }
        SaveScreenshot(flyout, screenshots, "live-power-actions-small.png");
        Rectangle captureSpot = capture.Bounds;
        Rectangle taskManagerSpot = taskManager.Bounds;
        flyout.UpdateContent(true, first, [incident], []);
        Check(!powerAction.Visible && capture.Visible && capture.Bounds == captureSpot && taskManager.Bounds == taskManagerSpot,
            "Capture now and Task Manager stay put when the power action no longer applies");
        flyout.UpdateContent(true, new ServiceMessage { Type = "sample", Time = start + 3000, Health = "ok", PowerMode = "balanced" }, [incident], []);
        Check(powerAction.Visible == !bestPerformanceSaved && (!powerAction.Visible || powerAction.Top == capture.Top) &&
            capture.Bounds == captureSpot,
            "Live respects the saved power mode even without a finding, and Capture now stays put");
        flyout.UpdateContent(true, new ServiceMessage { Type = "sample", Time = start + 3000, Health = "ok", PowerMode = "max-performance" }, [incident], []);
        Check(!powerAction.Visible, "the power action hides once Windows reports Best performance");
        flyout.UpdateContent(false, null, [incident], []);
        Check(!((Button)Get(flyout, "_capture")!).Enabled, "offline popup disables capture");
        int taskManagerRequests = 0;
        flyout.TaskManagerRequested += () => taskManagerRequests++;
        taskManager.PerformClick();
        Check(taskManager.Visible && taskManager.Enabled && taskManagerRequests == 1,
            "Task Manager remains available and requests a launch when the collector is offline");
        using (var disabled = new Bitmap(capture.Width, capture.Height))
        {
            capture.DrawToBitmap(disabled, capture.ClientRectangle);
            Check(disabled.GetPixel(0, 0).ToArgb() != capture.BackColor.ToArgb(),
                "disabled capture retains its button outline instead of resembling another tab");
        }
        Check(Descendants(flyout).OfType<Sparkline>().All(s => s.AccessibleDescription == "Not measured"), "offline graphs do not show stale data as live");
        SaveScreenshot(flyout, screenshots, "live-offline.png");
        flyout.UpdateContent(true, new ServiceMessage { Time = start - 60000 }, [incident], []);
        Check(((DiagnosisView)Get(flyout, "_diagnosis")!).AccessibleDescription!.Contains("delayed"), "stale data cannot appear healthy");
        flyout.RecordSample(new ServiceMessage { Time = start + 120000 });
        Check(((List<ServiceMessage>)Get(flyout, "_samples")!).Count == 1, "long reconnect gaps drop obsolete trend context");
        flyout.Size = new Size(DarkUi.Scale(480, flyout.DeviceDpi), flyout.Height);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var current = new ServiceMessage { Type = "sample", Time = now, Health = "bad", Cpu = 96, NormalLateMs = 160, Findings = first.Findings };
        var quiet = new ServiceMessage { Type = "sample", Time = now, Health = "good", Cpu = 12, NormalLateMs = 2 };
        var verbose = new ServiceMessage
        {
            Type = "sample", Time = now, Health = "bad", Cpu = 99, NormalLateMs = 900, Stall = true,
            Findings = [new FindingRow { Category = "memory", Culprit = "an-extremely-long-process-name-that-cannot-fit-anywhere.exe",
                Detail = "commit charge at 99% of limit with sustained hard faults, paging out working sets of every foreground application", Severity = "bad" }]
        };
        var longIncident = new ServiceMessage { Type = "incident", Start = now, End = now + 61000, Marked = true, Findings = verbose.Findings, Stall = true };
        var hungWindow = new HungWindow("an-extremely-long-hung-application-name.exe", "Untitled", TimeSpan.FromSeconds(12));
        (string Name, Action Apply)[] liveStates =
        [
            ("finding", () => flyout.UpdateContent(true, current, [incident], [])),
            ("finding then quiet", () => flyout.UpdateContent(true, quiet, [incident], [])),
            ("long values", () => flyout.UpdateContent(true, verbose, [longIncident], [], captureStatus: "Saved a capture with an extremely long status message to a deeply nested folder")),
            ("long values then quiet", () => flyout.UpdateContent(true, quiet, [longIncident], [])),
            ("hung window", () => flyout.UpdateContent(true, quiet, [incident], [hungWindow])),
            ("disconnected", () => flyout.UpdateContent(false, null, [longIncident], [], captureStatus: "Disconnected")),
            ("no incidents", () => flyout.UpdateContent(true, quiet, [], [])),
            ("quiet then finding", () => flyout.UpdateContent(true, current, [incident], [])),
            ("reopened after memory pressure", () =>
            {
                var memory = new ServiceMessage { Type = "sample", Time = now, Health = "bad", MemoryLoad = 91,
                    Findings = [new FindingRow { Category = "memory", Culprit = "whisper-flow.exe", Detail = "commit charge at 91% of limit", Severity = "bad" }] };
                Reopen(() => flyout.UpdateContent(true, memory, [incident], []), () => flyout.UpdateContent(true, quiet, [incident], []));
            }),
            ("reopened after disconnect", () => Reopen(() => flyout.UpdateContent(false, null, [incident], [], captureStatus: "Disconnected"),
                () => flyout.UpdateContent(true, quiet, [incident], []))),
            ("reopened after long values", () => Reopen(() => flyout.UpdateContent(true, verbose, [longIncident], []),
                () => flyout.UpdateContent(true, quiet, [longIncident], []))),
        ];
        // Hidden updates followed by a show are where stale layout used to survive into the next frame.
        void Reopen(Action before, Action after)
        {
            flyout.Hide();
            before();
            flyout.ShowNear(new Point(trayArea.Right, trayArea.Bottom));
            Application.DoEvents();
            flyout.Hide();
            after();
            flyout.ShowNear(new Point(trayArea.Right, trayArea.Bottom));
        }
        // Live content changes must not move the popup, Last incident, or the graphs.
        var edges = new List<Rectangle>();
        EventHandler recordEdge = (_, _) => edges.Add(flyout.Bounds);
        var diagnosisHeights = new HashSet<int>();
        var actionRows = new HashSet<(Rectangle Strip, Rectangle Capture)>();
        var lowerRows = new HashSet<(Rectangle Heading, Rectangle Incident, Rectangle Memory)>();
        flyout.SizeChanged += recordEdge;
        flyout.LocationChanged += recordEdge;
        foreach ((string _, Action apply) in liveStates.Take(6))
        {
            apply();
            diagnosisHeights.Add(diagnosisView.Controls.OfType<Label>().Where(label => label.Visible).Select(label => label.Bottom).DefaultIfEmpty().Max());
            actionRows.Add((actionStrip.Bounds, capture.Bounds));
            lowerRows.Add((recentHeading.Bounds, recentList.Bounds, memoryGraph.Bounds));
        }
        flyout.SizeChanged -= recordEdge;
        flyout.LocationChanged -= recordEdge;
        Check(diagnosisHeights.Count > 1 && edges.Count == 0 && lowerRows.Count == 1 && actionRows.Count == 1 &&
            recentHeading.Bottom == recentList.Top,
            "taller and shorter Live diagnoses leave Capture now, Last incident, both graphs and the popup in place");
        Check(statusLine.Top == recentList.Bottom &&
            memoryGraph.Top == statusLine.Bottom &&
            resourceGraph.Bottom == actionStrip.Top &&
            capture.Top == actionStrip.Padding.Top,
            "Last incident sits above the graphs and reserves its warning row before them");
        foreach ((string name, Action apply) in liveStates)
        {
            apply();
            CheckNoClippedText(flyout, $"Live {name}");
            if (name == "no incidents")
                Check(!recentHeading.Visible && string.IsNullOrEmpty(recentAgeTip.GetToolTip(recentHeading)),
                    "no previous hover age remains when there are no incidents");
            if (name == "finding then quiet") SaveScreenshot(flyout, screenshots, "live-quiet.png");
            if (name == "long values") SaveScreenshot(flyout, screenshots, "live-long.png");
        }
        flyout.Size = flyout.MinimumSize;
        CheckNoClippedText(flyout, "Live at minimum width");
        flyout.Hide();

        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        File.WriteAllLines(timeline, Enumerable.Range(0, 60).Where(i => i is not (25 or 26)).Select(i =>
            System.Text.Json.JsonSerializer.Serialize(new ServiceMessage
            {
                Type = "sample", Time = start - 30000 + i * 1000, Cpu = i is >= 30 and <= 45 ? 85 + i % 10 : 10 + i % 12,
                NormalLateMs = i is >= 30 and <= 45 ? 65 + i % 7 * 12 : 2 + i % 4, RtLateMs = i is >= 32 and <= 44 ? 8 + i % 5 : 0.4,
                MemoryLoad = 65 + i % 5, HardFaults = i == 0 ? -1 : i is >= 30 and <= 38 ? 550 + i % 5 * 90 : 12,
                DiskLatencyMs = i is >= 18 and <= 21 ? -1 : 2 + i % 4, Dpc = 0.4, Isr = 0.1, MaxCoreInterrupt = 3 + i % 5,
                MaxCoreCpu = 99, CpuPerformanceLimit = 70, CpuLimitFlags = 2,
                ProcessorQueue = 24, LogicalProcessors = 8, PagesInput = 1000, PagesOutput = 500,
                GpuMemoryUsedMb = i < 30 ? 512 + i * 5 : 3700 + i % 10, GpuMemoryCapacityMb = 4096,
                GpuMemoryEngineBusy = i < 30 ? 4 : 45, TotalMemoryMb = 16000, NonpagedPoolMb = 1650 + i,
                ContextSwitchesPerSec = i < 30 ? 6000 + i * 700 : 40000 + i * 200,
                ModifiedPagesMb = i < 30 ? 200 : 900 + i, DiskWriteLatencyMs = i < 30 ? 4 : 29,
                WindowsDrive = "C:", WindowsDriveFreeMb = 4096, WindowsDriveFreePercent = 4,
                WindowsDriveLatencyMs = i < 30 ? 4 : 32,
                Health = i is >= 30 and <= 45 ? "bad" : "good", Findings = i is >= 30 and <= 45 ? first.Findings : []
            }, options)));
        string copiedReport = "";
        using var viewer = new TimelineForm(incident, copyToClipboard: text => copiedReport = text);
        void CheckCopied(string expected, string description) =>
            CheckCopiedReport(viewer, () => copiedReport, expected, description);
        viewer.Show();
        Application.DoEvents();
        CheckDarkWindow(viewer);
        var reportChart = (TimelineChart)Get(viewer, "_chart")!;
        int lanes = ((SignalMetric[])Get(reportChart, "_metrics")!).Length;
        Check(lanes == 10, "the report graphs every measured signal, including GPU and CPU clock");
        Check(reportChart.Height >= viewer.Font.Height * lanes, "all aligned report graphs fit without a scrollbar");
        Rectangle plot = (Rectangle)typeof(TimelineChart).GetMethod("PlotBounds", PrivateInstance)!.Invoke(reportChart, null)!;
        int grid = (int)Math.Round(DarkUi.Grid * reportChart.DeviceDpi / 96.0);
        Check(plot.Left == 18 * grid && plot.Right + DarkUi.Scale(96, reportChart.DeviceDpi) == reportChart.Width &&
            plot.Top == 2 * DarkUi.LineHeight(reportChart.Font, reportChart.DeviceDpi) && plot.Top % grid == 0 && plot.Height / lanes % grid == 0,
            "graph labels, plot origin, right-side reading, and every row fit on the eight-point spacing grid");
        var helpTip = (ToolTip)Get(reportChart, "_tip")!;
        Check(helpTip.OwnerDraw, "signal help uses the custom dark tooltip renderer");
        var reportMetrics = (SignalMetric[])Get(reportChart, "_metrics")!;
        foreach (SignalMetric metric in reportMetrics.Concat([
            SignalMetric.CpuLimit, SignalMetric.CoreCpu, SignalMetric.CpuQueue, SignalMetric.PageTraffic, SignalMetric.Commit,
            SignalMetric.EfficiencyCores]))
            Check(metric.Help.Count(c => c == '.') <= 2 &&
                metric.Help.Split('\n') is [_, var reading] && reading.StartsWith("If High: ", StringComparison.Ordinal),
                $"{metric.Label} puts the high-reading explanation on its own line in at most two sentences");
        bool darkHelpPainted = false;
        int helpDraws = 0;
        bool helpFits = true;
        helpTip.Draw += (_, e) =>
        {
            helpDraws++;
            var metric = reportMetrics[(int)Get(reportChart, "_helpRow")!];
            int padding = DarkUi.Scale(DarkUi.ItemGap * 2, reportChart.DeviceDpi);
            int lineHeight = DarkUi.LineHeight(reportChart.Font, reportChart.DeviceDpi);
            int width = e.Bounds.Width - 2 * padding;
            const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
            using var bold = new Font(reportChart.Font, FontStyle.Bold);
            Size prefix = TextRenderer.MeasureText("If High: ", bold, Size.Empty, flags | TextFormatFlags.SingleLine);
            int WrappedHeight(string text, int availableWidth) => TextRenderer.MeasureText(text, reportChart.Font,
                new Size(availableWidth, int.MaxValue), flags | TextFormatFlags.WordBreak).Height;
            string scale = $"Scale: 0-{metric.Format(SignalPlot.ScaleTop(reportChart.Seconds, metric))}";
            helpFits &= 3 * lineHeight + WrappedHeight(metric.Definition, width) +
                Math.Max(prefix.Height, WrappedHeight(metric.HighReading, width - prefix.Width)) +
                WrappedHeight(scale, width) <= e.Bounds.Height - 2 * padding;
            nint dc = e.Graphics.GetHdc();
            try
            {
                int pixel = GetPixel(dc, 2, 2);
                darkHelpPainted |= pixel == (DarkUi.Background.R | DarkUi.Background.G << 8 | DarkUi.Background.B << 16);
                if (screenshots is not null && helpDraws == 1)
                {
                    Directory.CreateDirectory(screenshots);
                    using var image = new Bitmap(e.Bounds.Width, e.Bounds.Height);
                    using var graphics = Graphics.FromImage(image);
                    nint target = graphics.GetHdc();
                    try
                    {
                        if (!BitBlt(target, 0, 0, image.Width, image.Height, dc, 0, 0, 0x00CC0020))
                            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                    }
                    finally { graphics.ReleaseHdc(target); }
                    image.Save(Path.Combine(screenshots, "signal-tooltip.png"));
                }
            }
            finally { e.Graphics.ReleaseHdc(dc); }
        };
        for (int i = 0; i < lanes; i++)
        {
            Mouse(reportChart, "OnMouseMove", new Point(2, plot.Top + (i * plot.Height / lanes) + 1));
            Application.DoEvents();
            string scale = $"Scale: 0-{reportMetrics[i].Format(SignalPlot.ScaleTop(reportChart.Seconds, reportMetrics[i]))}";
            Check(helpTip.GetToolTip(reportChart) == $"{reportMetrics[i].Help}\n{scale}" && reportMetrics[i].Help.Length > 0,
                $"{reportMetrics[i].Label} shows its scale and explanation on the info icon");
            Check(TextRenderer.MeasureText(reportMetrics[i].Label, reportChart.Font, Size.Empty, TextFormatFlags.NoPadding).Width <= plot.Left - 26 * reportChart.DeviceDpi / 96,
                $"{reportMetrics[i].Label} fits beside its info icon");
        }
        Check(darkHelpPainted, "the displayed tooltip is painted with Hotspot's dark background");
        Check(helpDraws >= lanes && helpFits, "every signal tooltip fits its full explanation and a blank line");
        Check(reportChart.AccessibleDescription!.Contains(SignalMetric.AppWake.Help),
            "screen readers receive the signal explanations");
        Check(reportChart.AccessibleDescription.Contains("Scale: 0-"),
            "screen readers receive each signal's plotted range");
        Point hover = new(plot.Left + plot.Width / 2, plot.Top + 8);
        Mouse(reportChart, "OnMouseMove", hover);
        Check(string.IsNullOrEmpty(helpTip.GetToolTip(reportChart)), "moving to the plot clears signal help");
        Check(reportChart.SelectedSample is not null && ((DiagnosisView)Get(viewer, "_diagnosis")!).AccessibleDescription!.Contains(IncidentPresentation.Who(reportChart.SelectedSample)),
            "hover updates the selected sample and diagnosis synchronously in the input handler");
        SaveScreenshot(viewer, screenshots, "incident-details-hover.png");
        Mouse(reportChart, "OnMouseDown", hover);
        Check((bool)Get(reportChart, "_pinned")!, "click immediately pins the hovered second");
        Mouse(reportChart, "OnMouseDown", hover);
        Check(!(bool)Get(reportChart, "_pinned")!, "clicking the same pinned second immediately releases it");
        Key(reportChart, Keys.Home);
        Check(((DiagnosisView)Get(viewer, "_diagnosis")!).AccessibleDescription!.Contains("No bottleneck"), "graph selection updates the diagnosis to the same second");
        reportChart.Refresh();
        int headerLine = DarkUi.LineHeight(reportChart.Font, reportChart.DeviceDpi);
        Check(AgeIsCurrent((string)Get(reportChart, "_paintedAge")!, reportChart.SelectedSample!.Time) &&
            ((Rectangle)typeof(TimelineChart).GetMethod("PlotBounds", PrivateInstance)!.Invoke(reportChart, null)!).Top == 2 * headerLine,
            "the inspected second's age is drawn on its own measured line under its time, above the graphs");
        Key(reportChart, Keys.Escape);
        reportChart.Refresh();
        Check(reportChart.SelectedSample is null && AgeIsCurrent((string)Get(reportChart, "_paintedAge")!, incident.Start),
            "Escape clears graph inspection, and peaks mode shows how long ago the incident started");
        SaveScreenshot(viewer, screenshots, "incident-details.png");
        using (var peaks = new Bitmap(reportChart.Width, reportChart.Height))
        {
            reportChart.DrawToBitmap(peaks, reportChart.ClientRectangle);
            int incidentX = SignalPlot.X(incident.Start, (List<ServiceMessage>)Get(reportChart, "_seconds")!, plot);
            int bright = 0, gaps = 0;
            for (int y = plot.Top; y < plot.Bottom; y++)
            {
                Color pixel = peaks.GetPixel(incidentX, y);
                if (pixel.R >= (DarkUi.Surface.R + DarkUi.Muted.R) / 2) bright++;
                if (pixel.R <= DarkUi.Surface.R) gaps++;
            }
            Check(bright > plot.Height / 4 && gaps > plot.Height / 4,
                $"Saved peaks marks the incident start with a visible dotted guide ({bright} bright pixels and {gaps} gaps in {plot.Height} px)");
        }
        CheckNoClippedText(viewer, "Report");
        viewer.Size = viewer.MinimumSize;
        Application.DoEvents();
        CheckNoClippedText(viewer, "Report at minimum size");
        Rectangle smallPlot = (Rectangle)typeof(TimelineChart).GetMethod("PlotBounds", PrivateInstance)!.Invoke(reportChart, null)!;
        Check(smallPlot.Bottom + 4 * grid <= reportChart.Height, "smallest report retains every graph row and the time axis");
        Check(!viewer.Controls.OfType<ScrollableControl>().Any(c => c.VerticalScroll.Visible), "minimal report has no native white scrollbar");
        SaveScreenshot(viewer, screenshots, "incident-details-small.png");
        CheckCopied("Suspected findings, not proof", "copy report preserves diagnostic qualification");
        Key(reportChart, Keys.Home);
        CheckCopied("paging not measured", "copied reports identify an unavailable paging rate");
        CheckCopied("CPU limit 70% of nominal", "copied seconds include measured CPU limits");
        CheckCopied("Busiest CPU core (logical) 99%", "copied seconds identify the busiest logical CPU core");
        CheckCopied("24 ready threads", "copied seconds include the instantaneous CPU queue");
        CheckCopied("pages read 1000/s, written 500/s", "copied seconds keep page reads and writes separate");
        CheckCopied("GPU memory 512 of 4096 MB (same GPU engine busy: 4%); kernel RAM 1650 MB / 16000 MB total; " +
            "thread switches 6000/s; pending writes 200 MB (average write delay: 4 ms)", "copied seconds include all four added readings");
        CheckCopied("Windows drive C: free: 4096 MB (4%). Drive request time: 4 ms.",
            "copied seconds pair Windows drive free space with delay on the same drive");
        var signalsButton = (Button)Get(viewer, "_signalsButton")!;
        var signalsBar = (Panel)Get(viewer, "_signalsBar")!;
        ServiceMessage? inspected = reportChart.SelectedSample;
        Check(signalsBar.Visible && signalsButton.Text == "\uE70D" && signalsButton.AccessibleName == "Show more signals" &&
            signalsButton.FlatAppearance.BorderSize == 0 && signalsButton.Parent == reportChart &&
            signalsButton.Top == reportChart.MetricsBottom &&
            Math.Abs(signalsButton.Left - (reportChart.LabelColumnWidth - signalsButton.Width) / 2) <= 1 &&
            signalsBar.Top == reportChart.Bottom,
            $"a borderless down arrow sits immediately below the last metric label " +
            $"(button {signalsButton.Bounds}, chart {reportChart.Bounds}, rows end {reportChart.MetricsBottom}, " +
            $"text {signalsButton.Text}, name {signalsButton.AccessibleName}, border {signalsButton.FlatAppearance.BorderSize})");
        signalsButton.PerformClick();
        Application.DoEvents();
        var expandedMetrics = (SignalMetric[])Get(reportChart, "_metrics")!;
        Check(signalsButton.Text == "\uE70E" && signalsButton.AccessibleName == "Show main signals" &&
            ReferenceEquals(inspected, reportChart.SelectedSample) &&
            expandedMetrics.SequenceEqual([SignalMetric.GpuMemory, SignalMetric.KernelRam,
                SignalMetric.ThreadSwitches, SignalMetric.PendingWrites, SignalMetric.DriveFree]) &&
            !expandedMetrics.Intersect(reportMetrics).Any(),
            "More signals replaces every main graph with only the five additional measurements, without changing the inspected second");
        CheckNoClippedText(viewer, "More signals at minimum size");
        SaveScreenshot(viewer, screenshots, "incident-more-signals-small.png");
        signalsButton.PerformClick();
        Check(signalsButton.Text == "\uE70D" && signalsButton.AccessibleName == "Show more signals" &&
            ReferenceEquals(inspected, reportChart.SelectedSample) &&
            ((SignalMetric[])Get(reportChart, "_metrics")!).SequenceEqual(reportMetrics),
            "Main signals restores the original graphs and keeps the selected time");
        viewer.Close();
        foreach (var (category, metric) in new[] {
            ("cpu-limit", SignalMetric.CpuLimit), ("cpu-core", SignalMetric.CoreCpu),
            ("cpu-queue", SignalMetric.CpuQueue), ("paging", SignalMetric.PageTraffic),
            ("power-mode", SignalMetric.CpuClock), ("core-type", SignalMetric.EfficiencyCores),
            ("gpu-memory", SignalMetric.GpuMemory), ("kernel-ram", SignalMetric.KernelRam),
            ("thread-switches", SignalMetric.ThreadSwitches), ("pending-writes", SignalMetric.PendingWrites) })
        {
            var extra = new ServiceMessage { Type = "incident", Start = incident.Start, End = incident.End,
                Timeline = timeline, Findings = [new FindingRow { Category = category, Culprit = "system", Detail = "measured pressure" }] };
            using var extraViewer = new TimelineForm(extra);
            extraViewer.Show();
            Application.DoEvents();
            var extraChart = (TimelineChart)Get(extraViewer, "_chart")!;
            var metrics = (SignalMetric[])Get(extraChart, "_metrics")!;
            Check(metrics.Length == lanes && metrics.Contains(metric) && IncidentPresentation.Resource(extra) == metric,
                $"{category} chooses the relevant graph without adding overlapping lanes");
            Check(!extra.Findings[0].BlamesProcess && !ProcessKiller.CanTarget(extra.Findings[0]),
                $"{category} cannot offer KILL for an unattributed system mechanism");
            extraViewer.Size = extraViewer.MinimumSize;
            Application.DoEvents();
            Rectangle bounds = (Rectangle)typeof(TimelineChart).GetMethod("PlotBounds", PrivateInstance)!.Invoke(extraChart, null)!;
            Check(bounds.Bottom + 4 * grid <= extraChart.Height, $"{category} fits at minimum size");
            int row = Array.IndexOf(metrics, metric);
            Mouse(extraChart, "OnMouseMove", new Point(2, bounds.Top + row * bounds.Height / metrics.Length + 1));
            string scale = $"Scale: 0-{metric.Format(SignalPlot.ScaleTop(extraChart.Seconds, metric))}";
            Check(((ToolTip)Get(extraChart, "_tip")!).GetToolTip(extraChart) == $"{metric.Help}\n{scale}",
                $"{category} replacement lane shows its scale and explanation");
            if (category == "cpu-core")
            {
                Check(metric.Label == "Busy CPU core" && metric.Help.Contains("CPU core") && metric.Help.Contains("logical core"),
                    "the busiest-core graph and tooltip identify the logical CPU core");
                Check(TextRenderer.MeasureText(metric.Label, extraChart.Font, Size.Empty, TextFormatFlags.NoPadding).Width <=
                    bounds.Left - 26 * extraChart.DeviceDpi / 96, "CPU core label fits at minimum report size");
            }
            SaveScreenshot(extraViewer, screenshots, $"incident-{category}.png");
            extraViewer.Close();
        }
        RunInvestigateChecks(incident, screenshots);
        using var unknown = new TimelineForm(new ServiceMessage
        {
            Type = "incident", Start = start, End = start, Timeline = timeline, Stall = true,
            Findings = [new FindingRow { Category = "stall", Culprit = "unknown", Detail = "Lag measured; no measured cause." }]
        });
        unknown.Show();
        CheckNoClippedText(unknown, "Report with unknown cause");
        SaveScreenshot(unknown, screenshots, "unknown-cause.png");
        unknown.Close();
        using var missing = new TimelineForm(new ServiceMessage { Type = "incident", Start = start, End = start });
        missing.Show();
        Check(((TimelineChart)Get(missing, "_chart")!).Error == "No timeline saved.", "missing timeline has explicit in-report recovery");
        SaveScreenshot(missing, screenshots, "unavailable-timeline.png");
        missing.Close();
    }

    /// <summary>Checks the real copy action while tolerating brief contention on Windows' shared clipboard.</summary>
    private static void CheckCopiedReport(TimelineForm viewer, Func<string> copiedText, string expected, string description)
    {
        typeof(TimelineForm).GetMethod("CopyReport", PrivateInstance)!.Invoke(viewer, null);
        Check(((Label)Get(viewer, "_status")!).Text.StartsWith("Report copied", StringComparison.Ordinal) &&
            copiedText().Contains(expected), description);
    }

    /// <summary>Checks the power-mode action, source-specific setter selection, and Windows Settings fallback without changing system power settings.</summary>
    private static void RunPowerModeActionChecks(string? screenshots)
    {
        int acCalls = 0, dcCalls = 0;
        WindowsPowerModeController.SetForPowerSource(true, _ => { acCalls++; return 0; }, _ => { dcCalls++; return 0; });
        WindowsPowerModeController.SetForPowerSource(false, _ => { acCalls++; return 0; }, _ => { dcCalls++; return 0; });
        Check(acCalls == 1 && dcCalls == 1, "power-mode switching calls only the active AC or battery setter");

        var powerSaving = new ServiceMessage
        {
            Findings = [new FindingRow { Category = "power-mode", Culprit = "Power mode", Detail = "Best power efficiency" }]
        };
        var controller = new FakePowerModeController(new(PowerModeSwitchStatus.Applied));
        using var diagnosis = new DiagnosisView(powerModeController: controller);
        using var host = new Form { StartPosition = FormStartPosition.Manual, ShowInTaskbar = false, Size = new Size(500, 220) };
        diagnosis.Dock = DockStyle.Fill;
        host.Controls.Add(diagnosis);
        diagnosis.ShowDiagnosis(powerSaving);
        host.Show();
        Application.DoEvents();

        var action = (Button)Get(diagnosis, "_powerModeButton")!;
        SaveScreenshot(host, screenshots, "power-mode-switch.png");
        action.PerformClick();
        Check(controller.SwitchCalls == 1 && !action.Visible &&
            ((Label)Get(diagnosis, "_next")!).Text == "Best performance is active.",
            "the diagnosis switches the current source and reports only after Windows confirms the effective mode");
        diagnosis.ShowDiagnosis(new ServiceMessage { Findings = [new FindingRow { Category = "cpu", Culprit = "app.exe" }] });
        Check(!action.Visible, "the power-mode action is hidden for other diagnoses");

        diagnosis.SetCaptureAction(new Button { Text = "Capture now" });
        controller.BestPerformanceConfigured = true;
        var slowerSample = new ServiceMessage { Type = "sample", PowerMode = "best-efficiency" };
        diagnosis.ShowDiagnosis(slowerSample);
        Label savedFeedback = (Label)Get(diagnosis, "_next")!;
        Check(!action.Visible && savedFeedback.Text.Length == 0,
            "a saved but inactive power mode adds no background status message");
        diagnosis.ShowDiagnosis(new ServiceMessage
        {
            Type = "sample", PowerMode = "best-efficiency", Findings = powerSaving.Findings
        });
        Check(!action.Visible && savedFeedback.Text.Length == 0,
            "Live does not offer a redundant switch for a power-mode finding when Best performance is already saved");
        diagnosis.ShowDiagnosis(new ServiceMessage
        {
            Type = "sample", PowerMode = "best-efficiency",
            Findings = [new FindingRow { Category = "memory", Culprit = "java.exe" }]
        });
        Check(!action.Visible && savedFeedback.Text == "Close apps you don't need.",
            "the current diagnosis keeps its useful next step instead of a background power-mode message");
        using var incidentDiagnosis = new DiagnosisView(powerModeController: controller);
        incidentDiagnosis.ShowDiagnosis(new ServiceMessage
        {
            Type = "sample", PowerMode = "best-efficiency", Findings = powerSaving.Findings
        });
        Check(!((Button)Get(incidentDiagnosis, "_powerModeButton")!).Visible &&
            ((Label)Get(incidentDiagnosis, "_next")!).Text.Length == 0,
            "an incident review does not recommend setting Best performance when it is already saved");
        diagnosis.ShowDiagnosis(powerSaving, reviewing: true);
        Check(!action.Visible, "reviewing a sample with a power finding cannot bring back the Live power button");
        controller.BestPerformanceConfigured = false;
        diagnosis.ShowDiagnosis(slowerSample);
        Check(action.Visible && action.Text == "&Set Best performance" && savedFeedback.Text.Length == 0,
            "Live offers the switch again when Best performance is no longer saved");

        var blockedController = new FakePowerModeController(new(PowerModeSwitchStatus.NotApplied, "Windows kept a slower mode."));
        using var blockedDiagnosis = new DiagnosisView(powerModeController: blockedController);
        using var blockedHost = new Form { StartPosition = FormStartPosition.Manual, ShowInTaskbar = false, Size = new Size(500, 220) };
        blockedDiagnosis.Dock = DockStyle.Fill;
        blockedHost.Controls.Add(blockedDiagnosis);
        blockedDiagnosis.ShowDiagnosis(powerSaving);
        blockedHost.Show();
        Application.DoEvents();
        var fallback = (Button)Get(blockedDiagnosis, "_powerModeButton")!;
        fallback.PerformClick();
        Check(fallback.Visible && fallback.Text == "&Open Power settings" &&
            ((Label)Get(blockedDiagnosis, "_next")!).Text == "Windows kept a slower mode.",
            "Windows refusing the mode leaves a clear status and Settings fallback");
        blockedDiagnosis.ShowDiagnosis(new ServiceMessage { Findings = [new FindingRow { Category = "cpu", Culprit = "app.exe" }] },
            reviewing: true);
        blockedDiagnosis.ShowDiagnosis(null);
        blockedDiagnosis.ShowDiagnosis(powerSaving);
        Check(fallback.Visible && fallback.Text == "&Open Power settings" &&
            ((Label)Get(blockedDiagnosis, "_next")!).Text == "Windows kept a slower mode.",
            "reviewing a graph point or reconnecting keeps the switch result");
        Label feedback = (Label)Get(blockedDiagnosis, "_next")!;
        Check(TextRenderer.MeasureText(feedback.Text, feedback.Font, Size.Empty,
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width <= feedback.Width,
            "the mode failure and Settings fallback are both readable without truncation");
        fallback.PerformClick();
        Check(blockedController.OpenSettingsCalls == 1, "the fallback opens Power settings");
        SaveScreenshot(blockedHost, screenshots, "power-mode-switch-fallback.png");
        CheckNoClippedText(blockedHost, "power-mode fallback");

        var delayedResult = new TaskCompletionSource<PowerModeSwitchResult>();
        var delayedController = new FakePowerModeController(new(PowerModeSwitchStatus.Applied), delayedResult.Task);
        using var delayedDiagnosis = new DiagnosisView(powerModeController: delayedController);
        using var delayedHost = new Form { StartPosition = FormStartPosition.Manual, ShowInTaskbar = false, Size = new Size(500, 220) };
        delayedDiagnosis.Dock = DockStyle.Fill;
        delayedHost.Controls.Add(delayedDiagnosis);
        delayedDiagnosis.ShowDiagnosis(powerSaving);
        delayedHost.Show();
        Application.DoEvents();
        var delayedButton = (Button)Get(delayedDiagnosis, "_powerModeButton")!;
        delayedButton.PerformClick();
        delayedDiagnosis.ShowDiagnosis(new ServiceMessage { Findings = [new FindingRow { Category = "cpu", Culprit = "app.exe" }] });
        delayedResult.SetResult(new(PowerModeSwitchStatus.Applied));
        Application.DoEvents();
        Check(!delayedButton.Visible &&
            ((Label)Get(delayedDiagnosis, "_next")!).Text == "Check its workload or priority.",
            "a late switch result does not replace a newer diagnosis");
    }

    /// <summary>Exercises uninstall cleanup with a private HKCU view in this test process, never changing the user's startup entry.</summary>
    private static void RunInstallerChecks()
    {
        string path = $@"Software\HotspotInstallerTests\{Guid.NewGuid():N}";
        using Microsoft.Win32.RegistryKey hive = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(path);
        nint currentUser = unchecked((nint)(int)0x80000001);
        int error = RegOverridePredefKey(currentUser, hive.Handle.DangerousGetHandle());
        if (error != 0) throw new System.ComponentModel.Win32Exception(error);
        try
        {
            Autostart.Enabled = true;
            Autostart.RemoveIfOwned();
            Check(!Autostart.Enabled, "uninstall removes its own sign-in command");
            Autostart.RemoveIfOwned();
            Check(!Autostart.Enabled, "uninstall tolerates a missing sign-in command");
            const string OtherCopy = "\"C:\\Another Hotspot\\HotspotTray.exe\"";
            using Microsoft.Win32.RegistryKey run = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run");
            run.SetValue("Hotspot", OtherCopy);
            Autostart.RemoveIfOwned();
            Check((string?)run.GetValue("Hotspot") == OtherCopy, "uninstall leaves a different copy's sign-in command untouched");
        }
        finally
        {
            int restored = RegOverridePredefKey(currentUser, nint.Zero);
            if (restored != 0) throw new System.ComponentModel.Win32Exception(restored);
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(path);
        }
    }

    [DllImport("advapi32.dll")]
    private static extern int RegOverridePredefKey(nint key, nint replacement);

    [DllImport("gdi32.dll")]
    private static extern int GetPixel(nint dc, int x, int y);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(nint destination, int x, int y, int width, int height, nint source, int sourceX, int sourceY, int operation);

    /// <summary>Verifies Investigate builds a measured prompt, streams an answer into the report, stops, reports failures, and cancels on close.</summary>
    private static void RunInvestigateChecks(ServiceMessage incident, string? screenshots)
    {
        Check(CopilotInvestigator.ReasoningEffort == "high" && CopilotInvestigator.DisplayName.EndsWith("/ high"),
            "investigations request high reasoning and label it consistently");
        TaskCompletionSource<string> gate = new();
        Action<InvestigationProgress>? stream = null;
        string prompt = "";
        CancellationToken token = default;
        Task<string> Fake(string text, Action<InvestigationProgress> partial, CancellationToken cancel)
        {
            gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            (prompt, stream, token) = (text, partial, cancel);
            cancel.Register(() => gate.TrySetCanceled(cancel));
            return gate.Task;
        }
        // The app's message loop supplies the WinForms context the investigation's await resumes on.
        void Click(Button button)
        {
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            button.PerformClick();
        }
        static void Until(Func<bool> done)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!done() && clock.ElapsedMilliseconds < 5000) { Application.DoEvents(); Thread.Sleep(5); }
        }

        string empty = CopilotInvestigator.Prompt(new ServiceMessage { Type = "incident", Start = incident.Start, End = incident.End }, []);
        Check(empty.Contains("- none") && empty.Contains("No per-second timeline"), "an incident without findings or timeline says so instead of inventing data");
        string gapped = CopilotInvestigator.Prompt(incident,
            [new ServiceMessage { Type = "sample", Time = incident.Start }, new ServiceMessage { Type = "sample", Time = incident.Start + 20_000, HardFaults = 2 }]);
        Check(gapped.Contains("GAP 20.0 s with no samples between t+0 and t+20") && gapped.Contains("Driver trace: off") &&
            gapped.Contains("hard faults not measured") && gapped.Contains("hard faults 2/s"),
            "the prompt distinguishes missing seconds, untraced drivers and unavailable paging from measured values");
        string contention = CopilotInvestigator.Prompt(incident, [new ServiceMessage {
            Time = incident.Start, MaxCoreCpu = 99, CpuPerformanceLimit = 70, CpuLimitFlags = 2,
            ProcessorQueue = 24, LogicalProcessors = 8, PagesInput = 1000, PagesOutput = 500 }]);
        Check(contention.Contains("busiest cpu 99% cpu limit 70% limit flags 2") &&
            contention.Contains("cpu queue 24/8 logical CPUs pages in/out 1000/500/s") &&
            contention.Contains("p-cores/e-cores -1/-1% power mode unknown"),
            "Copilot receives the measured limit, busiest core, normalized queue context, separate page traffic and core-type/power context");
        string copiedReport = "";
        using var viewer = new TimelineForm(incident, Fake, text => copiedReport = text);
        void CheckCopied(string expected, string description) =>
            CheckCopiedReport(viewer, () => copiedReport, expected, description);
        viewer.Show();
        Application.DoEvents();
        var button = (Button)Get(viewer, "_investigateButton")!;
        var panel = (Panel)Get(viewer, "_answerPanel")!;
        var answer = (TextBox)Get(viewer, "_answer")!;
        var status = (Label)Get(viewer, "_status")!;
        var progress = (ScanIndicator)Get(viewer, "_progress")!;
        int height = viewer.Height, width = button.Width;
        Check(!panel.Visible && button.AccessibleDescription!.Contains(CopilotInvestigator.DisplayName), "Investigate names its model and keeps the report unchanged until used");

        Click(button);
        string[] lines = prompt.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Check(prompt.Contains(incident.Findings[0].Culprit) && lines.Count(l => l.StartsWith("t+") || l.StartsWith("t-")) == 58,
            "the prompt carries the ranked findings and one digest line per saved second");
        Check(button.Text == "&Stop" && button.Width == width && panel.Visible && viewer.Height > height &&
            Screen.FromControl(viewer).WorkingArea.Contains(viewer.Bounds), "a running investigation offers Stop in place and grows the report within the screen");
        var heading = (Label)Get(viewer, "_answerHeading")!;
        Check(progress.Phase == ScanPhase.Analyzing && progress.Top == heading.Bottom && progress.Height > progress.Padding.Bottom && !answer.Visible &&
            panel.Height == panel.Padding.Vertical + heading.Height + progress.Height,
            "while analyzing, the panel is only its heading and progress line; the answer area waits for text");
        (int inkLeft, int inkRight) = InkSpan(progress);
        int cell = TextRenderer.MeasureText("0", progress.Font, Size.Empty, TextFormatFlags.NoPadding).Width;
        Check(inkLeft > cell * 4 && Math.Abs(inkLeft - (progress.Width - 1 - inkRight)) <= cell,
            $"the compact progress group is centered on its line, not stretched across it ({inkLeft}..{inkRight} of {progress.Width})");
        int compact = viewer.Height;
        Until(() => MeterGlow(progress) > 0);
        Check(!SystemInformation.UIEffectsEnabled || MeterGlow(progress) > 0, "the scanner head sweeps the meter in the accent color while waiting");
        string Readout() => (string)progress.GetType().GetMethod("Readout", PrivateInstance)!.Invoke(progress, null)!;
        string readout = Readout();
        Check(readout.Length == "00:00 ~000.0k tok".Length && readout.StartsWith("00:0") && readout.EndsWith("~0.0k tok"),
            $"the readout is fixed-width, so the line never shifts, and starts at an estimated zero ({readout})");
        Task.Run(() => stream!(new InvestigationProgress("", 4800, null))).Wait();
        Until(() => Readout().EndsWith("~1.2k tok"));
        Check(Readout().EndsWith("~1.2k tok") && progress.Phase == ScanPhase.Analyzing && !answer.Visible,
            $"streamed thinking moves the estimated token count while still analyzing ({Readout()})");
        SaveScreenshot(viewer, screenshots, "investigate-analyzing.png");
        Task.Run(() => stream!(new InvestigationProgress("Likely cause: CPU", 4817, null))).Wait();
        Until(() => answer.Text.Length > 0);
        Check(answer.Visible && answer.Top == progress.Bottom && viewer.Height > compact, "the answer area opens only when the first text arrives");
        Check(!SystemInformation.UIEffectsEnabled || Typed(answer).Length < "Likely cause: CPU".Length && answer.Text.EndsWith('\u2588'),
            $"the answer types in behind a block cursor instead of appearing at once ({answer.Text})");
        Until(() => Typed(answer) == "Likely cause: CPU");
        Check(Typed(answer) == "Likely cause: CPU" && status.Text.StartsWith("Investigating") && answer.ScrollBars == ScrollBars.None, "partial answer text streams into the report without an idle scrollbar");
        Check(progress.Phase == ScanPhase.Writing, "the first streamed text moves the progress line to writing");
        CheckNoClippedText(viewer, "Investigating");
        SaveScreenshot(viewer, screenshots, "investigate-running.png");
        string longAnswer = string.Join("\n", Enumerable.Repeat("Evidence: line", 20));
        Task.Run(() => stream!(new InvestigationProgress(longAnswer, 4800 + longAnswer.Length, null))).Wait();
        Until(() => answer.ScrollBars == ScrollBars.Vertical);
        Check(answer.ScrollBars == ScrollBars.Vertical, "a long answer gains a scrollbar");
        const string Final = "Likely cause: CPU pressure.\nEvidence: cpu 95% at t+5.\nNext steps: close the busy app.";
        Task.Run(() => stream!(new InvestigationProgress(longAnswer, 4800 + longAnswer.Length, 2345))).Wait();
        Until(() => Readout().EndsWith(" 2.3k tok"));
        Check(Readout().EndsWith("   2.3k tok"), $"Copilot's reported output tokens replace the estimate, without the ~ ({Readout()})");
        gate.SetResult(Final);
        Until(() => status.Text.StartsWith("Suggested"));
        Until(() => answer.Text == Final.ReplaceLineEndings("\r\n"));
        Check(answer.Text == Final.ReplaceLineEndings("\r\n") && status.ForeColor == DarkUi.Muted && button.Text == "&Investigate" && answer.ScrollBars == ScrollBars.None,
            "the final answer replaces the stream, finishes typing without a cursor, and is labelled as a suggestion to verify");
        Check(progress.Phase == ScanPhase.Done && !progress.Running && progress.Visible, "a finished investigation keeps its progress line, marked done");
        CheckNoClippedText(viewer, "Investigated");
        SaveScreenshot(viewer, screenshots, "investigate-answer.png");

        int grown = viewer.Height;
        Click(button);
        Check(viewer.Height == grown && answer.Text.Length == 0, "a second investigation reuses the open answer panel");
        Click(button);
        Until(() => status.Text == "Investigation stopped");
        Check(token.IsCancellationRequested && button.Text == "&Investigate" && progress.Phase == ScanPhase.Stopped, "Stop cancels the running investigation");
        Click(button);
        gate.SetException(new InvalidOperationException("Not signed in to Copilot\nrun copilot login"));
        Until(() => status.Text.StartsWith("investigate:"));
        Check(status.Text == "investigate: Not signed in to Copilot" && status.ForeColor == DarkUi.Danger && progress.Phase == ScanPhase.Fault,
            "a failure shows its first line in the status color for errors");
        CheckCopied("Suspected findings", "copying still works after an investigation failure");
        Check(status.Text.Contains("Not signed in to Copilot") && status.ForeColor == DarkUi.Danger,
            "copy confirmation does not hide the investigation failure");
        SaveScreenshot(viewer, screenshots, "investigate-fault.png");
        Click(button);
        Check(status.Text.StartsWith("Investigating") && !status.Text.Contains("Not signed in") && status.ForeColor == DarkUi.Muted,
            "retry clears the previous failure");
        gate.SetException(new TimeoutException("SendAndWaitAsync timed out after 00:10:00"));
        Until(() => progress.Phase == ScanPhase.Fault);
        Check(status.Text == "Investigation timed out / select Investigate to retry",
            "a timeout explains what happened and how to retry");
        CheckCopied("Suspected findings", "copying still works after an investigation timeout");
        Check(status.Text.Contains("Investigation timed out") && status.ForeColor == DarkUi.Danger && progress.Phase == ScanPhase.Fault,
            "copy confirmation retains the timeout reason and fault state");
        Click(button);
        viewer.Close();
        Check(token.IsCancellationRequested, "closing the report cancels its investigation");
    }
    /// <summary>Answer text typed so far, without the block cursor.</summary>
    private static string Typed(TextBox answer) => answer.Text.TrimEnd('\u2588');

    /// <summary>Leftmost and rightmost columns of a control that differ from its background.</summary>
    private static (int Left, int Right) InkSpan(Control control)
    {
        using var bitmap = new Bitmap(control.Width, control.Height);
        control.DrawToBitmap(bitmap, control.ClientRectangle);
        int left = int.MaxValue, right = -1;
        Color back = bitmap.GetPixel(0, 0);
        for (int x = 0; x < bitmap.Width; x++)
            for (int y = 0; y < bitmap.Height; y++)
                if (bitmap.GetPixel(x, y).ToArgb() != back.ToArgb()) { left = Math.Min(left, x); right = Math.Max(right, x); }
        return (left, right);
    }

    /// <summary>Counts meter pixels lit toward the accent color: amber, clearly brighter in red than blue.</summary>
    private static int MeterGlow(Control control)
    {
        using var bitmap = new Bitmap(control.Width, control.Height);
        control.DrawToBitmap(bitmap, control.ClientRectangle);
        int lit = 0;
        for (int x = 0; x < bitmap.Width; x++)
            for (int y = 0; y < bitmap.Height; y++)
                if (bitmap.GetPixel(x, y) is { R: > 120 } c && c.R - c.B > 60 && c.G > 90) lit++;
        return lit;
    }

    /// <summary>Verifies Top causes ranks the saved log merged with replayed incidents, in place, and hands a chosen cause to History.</summary>
    private static void RunTopCausesChecks(string logDirectory, ServiceMessage incident, long start, string? screenshots)
    {
        const int LoadTimeoutMs = 5000;
        string timeline = Path.Combine(logDirectory, "captures", "t.jsonl");
        ServiceMessage Live(long at, long end, string culprit) => new()
        {
            Type = "incident", Start = at, End = end, Timeline = timeline, Findings = [new FindingRow { Category = "cpu", Culprit = culprit }]
        };
        ServiceMessage[] live =
        [
            Live(start, start + 1000, "new.exe"),
            new() { Type = "incident", Start = start + 10_000, End = start + 15_000, Timeline = timeline,
                Findings = [new FindingRow { Category = "memory", Culprit = "System memory", Detail = "RAM 92% used." }] },
            new() { Type = "incident", Start = incident.Start, End = incident.End, Marked = true, Timeline = timeline, Findings = incident.Findings },
        ];
        using var host = new FlyoutForm();
        host.UpdateContent(true, null, live, []);
        host.ShowNear(new Point(Screen.PrimaryScreen!.WorkingArea.Right, Screen.PrimaryScreen.WorkingArea.Bottom));
        IntPtr handle = host.Handle;
        Rectangle bounds = host.Bounds;
        int forms = Application.OpenForms.Count;
        var view = (TopCausesView)Get(host, "_causes")!;
        ((RadioButton)Get(host, "_causesTab")!).PerformClick();
        Check(view.Visible && !((IncidentHistoryView)Get(host, "_history")!).Visible && host.Handle == handle && host.Bounds == bounds &&
            Application.OpenForms.Count == forms, "Top causes changes the same popup content without creating, resizing, or moving a window");
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while ((bool)Get(view, "_loading")! && timer.ElapsedMilliseconds < LoadTimeoutMs) Application.DoEvents();
        var causes = (CauseList)Get(view, "_list")!;
        var status = (Label)Get(view, "_status")!;
        var advice = (Label)Get(view, "_mainAdvice")!;
        var evidence = (Label)Get(view, "_mainEvidence")!;
        var currentHeading = (Label)Get(view, "_mainHeading")!;
        var rankingHeading = (Label)Get(view, "_rankingHeading")!;
        string[] names = causes.Items.Cast<TopCause>().Select(c => c.Name).ToArray();
        Check(names.SequenceEqual(["System memory", "new.exe", "render-worker.exe", "old.exe"]) && status.Text.StartsWith("5 incidents since "),
            $"the saved log and replayed incidents rank together, counting a replayed incident once ({string.Join(", ", names)}; {status.Text})");
        Check(causes.Height == causes.Count * causes.ItemHeight && status.Top == causes.Bottom,
            "a short ranking keeps the incident summary directly beneath its last row");
        Check(advice.Text.Contains("5 of 30 incidents"),
            "Current System Bottleneck counts the same deduplicated incidents as Top causes");
        var headings = view.Controls.OfType<Label>().Where(label => label.Visible && label.ForeColor == DarkUi.Accent);
        int contentBottom = evidence.Visible ? evidence.Bottom : advice.Bottom;
        int minimumContentBottom = currentHeading.Bottom + 2 * DarkUi.LineHeight(view.Font, view.DeviceDpi);
        int recommendationGap = rankingHeading.Top - Math.Max(contentBottom, minimumContentBottom);
        Check(headings.Select(label => label.Text).SequenceEqual(["Current System Bottleneck", "Top Bottleneck"]) &&
            currentHeading.Bottom == advice.Top &&
            recommendationGap == DarkUi.Scale(DarkUi.SectionGap, view.DeviceDpi) &&
            rankingHeading.Bottom == causes.Top,
            "yellow headings label each group, with a section-sized gap before the ranked causes");
        int repaints = 0;
        causes.Invalidated += (_, _) => repaints++;
        host.UpdateContent(true, null, live, []);
        Check(repaints == 0, "an unchanged live refresh never repaints the ranking");
        CheckDarkWindow(host);
        SaveScreenshot(host, screenshots, "top-causes.png");
        CheckNoClippedText(host, "Top causes");
        int memoryIndex = Array.IndexOf(names, "System memory");
        int newIndex = Array.IndexOf(names, "new.exe");
        Rectangle memoryRow = causes.GetItemRectangle(memoryIndex);
        void CheckMemoryInk(Color background, string state)
        {
            using var frame = new Bitmap(causes.Width, causes.Height);
            causes.DrawToBitmap(frame, causes.ClientRectangle);
            bool white = false, yellow = false;
            for (int y = memoryRow.Top; y < memoryRow.Top + causes.RowTextHeight / 2; y++)
                for (int x = 0; x < causes.Width / 2; x++)
                {
                    int ink = frame.GetPixel(x, y).ToArgb();
                    white |= ink == DarkUi.Text.ToArgb();
                    yellow |= ink == DarkUi.Accent.ToArgb();
                }
            Check(white && !yellow && frame.GetPixel(causes.Width / 2, memoryRow.Top).ToArgb() == background.ToArgb(),
                $"{state} shades the System memory row without making its name yellow");
        }
        causes.SelectedIndex = newIndex;
        Mouse(causes, "OnMouseMove", new Point(10, memoryRow.Top + 5));
        CheckMemoryInk(DarkUi.Surface, "hovering");
        Mouse(causes, "OnMouseLeave", Point.Empty);
        causes.SelectedIndex = memoryIndex;
        causes.Focus();
        CheckMemoryInk(DarkUi.Border, "keyboard focus");
        causes.SelectedIndex = newIndex;
        Key(causes, Keys.Enter);
        var history = (IncidentHistoryView)Get(host, "_history")!;
        var historyList = (IncidentList)Get(history, "_list")!;
        Check(history.Visible && ((RadioButton)Get(host, "_historyTab")!).Checked && ((TextBox)Get(history, "_search")!).Text == "new.exe" &&
            historyList.Count == 1 && host.Handle == handle && host.Bounds == bounds,
            "choosing a cause shows its retained incidents in History, in place");
        var many = live.Concat(Enumerable.Range(1, 15).Select(i =>
            Live(start - i * 120_000L, start - i * 120_000L + i * 1000, $"worker-{i}.exe"))).ToArray();
        host.UpdateContent(true, null, many, []);
        ((RadioButton)Get(host, "_causesTab")!).PerformClick();
        Check(host.Bounds == bounds, "a full ranking still uses the same fixed popup");
        foreach (int dpi in new[] { host.DeviceDpi, 96, 120 }.Distinct())
        {
            if (host.DeviceDpi != dpi) ChangeDpi(host, dpi);
            Application.DoEvents();
            int rows = causes.Height / causes.ItemHeight;
            Check(rows > 1 && rows < causes.Count && causes.Height == rows * causes.ItemHeight &&
                status.Top == causes.Bottom && view.ClientSize.Height - status.Bottom < rows,
                $"overflowing causes fill the viewport with whole rows and only pixel rounding left over at {dpi} DPI");
            Key(causes, Keys.End);
            Check(causes.SelectedIndex == causes.Count - 1 && causes.TopIndex == causes.Count - rows,
                $"keyboard scrolling fills the last page at {dpi} DPI");
            Key(causes, Keys.Home);
            CheckNoClippedText(host, "Full Top causes");
            SaveScreenshot(host, screenshots, $"top-causes-full-{dpi}.png");
        }
        var thirty = Enumerable.Range(1, 30).Select(i =>
            Live(start - i * 120_000L, start - i * 120_000L + i * 1000, $"worker-{i}.exe")).ToArray();
        host.UpdateContent(true, null, thirty, []);
        Check(advice.Text.Contains("CPU") && advice.Font.Bold && advice.Font.Size > evidence.Font.Size &&
            evidence.ForeColor == DarkUi.Muted && evidence.Text.Contains("incidents") &&
            evidence.Top >= advice.Bottom && evidence.Bottom < rankingHeading.Top,
            "a recommendation has a larger, bold title with muted incident evidence below it");
        CheckNoClippedText(host, "Current System Bottleneck recommendation");
        SaveScreenshot(host, screenshots, "main-bottleneck-advice.png");
        foreach (int dpi in new[] { 96, 120 })
        {
            if (host.DeviceDpi != dpi) ChangeDpi(host, dpi);
            foreach (string category in new[] { "cpu-core", "gpu" })
            {
                view.Clear();
                var incidents = Enumerable.Range(1, 30).Select(i => new ServiceMessage
                {
                    Type = "incident", Start = start - i * 120_000L, End = start - i * 120_000L + 1000,
                    Findings = [new FindingRow { Category = category }]
                }).ToArray();
                host.UpdateContent(true, null, incidents, []);
                Application.DoEvents();
                Check(advice.Font.Size > evidence.Font.Size && evidence.Top >= advice.Bottom &&
                    evidence.Bottom + DarkUi.Scale(DarkUi.SectionGap, view.DeviceDpi) == rankingHeading.Top,
                    $"the {category} recommendation and its evidence fit without overlap at {dpi} DPI");
                CheckNoClippedText(host, $"Current System Bottleneck {category} at {dpi} DPI");
            }
        }
        view.Clear();
        Check(causes.Count == 0 && advice.Text.Contains("0 of 30 incidents") && advice.Font.Size == view.Font.Size && !evidence.Visible,
            "clearing history clears the card and the ranked incidents");
        host.Hide();
    }

    /// <summary>Checks report follow-up grouping and Live section spacing using rendered ink at different display scales.</summary>
    private static void RunDiagnosisSpacingChecks(string timeline, string? screenshots)
    {
        long start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var report = new TimelineForm(new ServiceMessage
        {
            Type = "incident", Start = start, End = start, Timeline = timeline,
            Findings =
            [
                new FindingRow { Category = "cpu", Detail = "CPU load was 96% while apps waited for processing." },
                new FindingRow { Category = "power-mode", Culprit = "Power mode",
                    Detail = "Windows is using Best power efficiency. This can slow the CPU to save power." },
                new FindingRow { Category = "cpu-queue" }
            ]
        });
        report.Show();
        var diagnosis = (DiagnosisView)Get(report, "_diagnosis")!;
        var evidence = (Label)Get(diagnosis, "_evidence")!;
        var next = (Label)Get(diagnosis, "_next")!;
        var clues = (Label)Get(diagnosis, "_clues")!;
        int originalDpi = report.DeviceDpi;
        foreach (int dpi in new[] { originalDpi, originalDpi * 5 / 4 })
        {
            if (report.DeviceDpi != dpi) ChangeDpi(report, dpi);
            CheckNoClippedText(report, $"Grouped follow-up at {dpi} DPI");
            using var frame = new Bitmap(report.Width, report.Height);
            report.DrawToBitmap(frame, new Rectangle(Point.Empty, report.Size));
            int groupGap = InkSpan(frame, report, clues).Top - InkSpan(frame, report, next).Bottom;
            int evidenceGap = InkSpan(frame, report, next).Top - InkSpan(frame, report, evidence).Bottom;
            Check(groupGap > 0 && groupGap < evidenceGap && clues.Top - next.Top < DarkUi.LineHeight(next.Font, dpi),
                $"the next step and clue are closer together than the evidence ({groupGap} vs {evidenceGap} px at {dpi} DPI)");
        }
        SaveScreenshot(report, screenshots, "incident-follow-up-group.png");
        report.Hide();

        using var flyout = new FlyoutForm { TopMost = true };
        var sample = new ServiceMessage
        {
            Type = "sample", Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), MemoryLoad = 98, Cpu = 23, PowerMode = "max-performance",
            Findings = [new FindingRow { Category = "memory", Culprit = "java.exe", Severity = "suspected" }]
        };
        var incident = new ServiceMessage { Type = "incident", Start = sample.Time - 60_000, End = sample.Time, Findings = sample.Findings };
        var shortDiagnosis = new ServiceMessage { Type = "sample", Time = sample.Time, MemoryLoad = 46, Cpu = 16 };
        var longDiagnosis = new ServiceMessage
        {
            Type = "sample", Time = sample.Time, MemoryLoad = sample.MemoryLoad, Cpu = sample.Cpu, PowerMode = sample.PowerMode,
            Findings = [.. sample.Findings, new FindingRow { Category = "paging", Culprit = "Paging" }]
        };
        var hung = new HungWindow("java.exe", "Unresponsive window", TimeSpan.FromSeconds(12));
        flyout.UpdateContent(true, sample, [incident], []);
        flyout.ShowNear(new Point(Screen.PrimaryScreen!.WorkingArea.Right, Screen.PrimaryScreen.WorkingArea.Bottom));
        var liveDiagnosis = (DiagnosisView)Get(flyout, "_diagnosis")!;
        var heading = (Label)Get(flyout, "_recentHeading")!;
        var recent = (IncidentList)Get(flyout, "_recent")!;
        var status = (Label)Get(flyout, "_status")!;
        var memory = (Sparkline)Get(flyout, "_memory")!;
        var cpu = (Sparkline)Get(flyout, "_resource")!;
        var actions = (Panel)Get(flyout, "_actions")!;
        var capture = (Button)Get(flyout, "_capture")!;
        foreach (int dpi in new[] { 96, 120, 144 })
        {
            if (flyout.DeviceDpi != dpi) ChangeDpi(flyout, dpi);
            using var frame = new Bitmap(flyout.Width, flyout.Height);
            flyout.DrawToBitmap(frame, new Rectangle(Point.Empty, flyout.Size));
            Label lastLine = liveDiagnosis.Controls.OfType<Label>().Where(label => label.Visible).MaxBy(label => label.Bottom)!;
            int diagnosisGap = InkSpan(frame, flyout, heading).Top - InkSpan(frame, flyout, lastLine).Bottom - 1;
            int incidentBottom = InkSpan(frame, flyout, recent).Bottom;
            Rectangle plot = (Rectangle)typeof(Sparkline).GetMethod("PlotBounds", PrivateInstance)!.Invoke(memory, null)!;
            Rectangle markerLane = memory.RectangleToScreen(new Rectangle(plot.Left, 0, plot.Width, memory.Padding.Top));
            int markerTop = InkSpan(frame, flyout, markerLane).Top;
            int incidentGap = markerTop - incidentBottom - 1;
            Check(markerTop >= 0 && Math.Abs(diagnosisGap - incidentGap) <= DarkUi.Scale(DarkUi.ItemGap, dpi) + 1,
                $"Live section ink gaps stay within one grid step ({diagnosisGap} and {incidentGap} px at {dpi} DPI)");
            Check(heading.Top == liveDiagnosis.Top + liveDiagnosis.ReservedHeight &&
                memory.Top == status.Bottom && cpu.Bottom == actions.Top &&
                capture.PointToScreen(Point.Empty).Y - cpu.PointToScreen(new Point(0, cpu.Height)).Y ==
                    DarkUi.Scale(DarkUi.SectionGap + DarkUi.ItemGap, dpi),
                $"Live leaves 24 logical pixels above the buttons at {dpi} DPI");
            CheckNoClippedText(flyout, $"Live spacing at {dpi} DPI");
            SaveScreenshot(flyout, screenshots, $"live-spacing-{dpi}.png");

            Rectangle bounds = flyout.Bounds, memoryBounds = memory.Bounds, actionBounds = actions.Bounds, headingBounds = heading.Bounds;
            flyout.UpdateContent(true, shortDiagnosis, [incident], [hung]);
            Check(status.Visible && status.Top >= liveDiagnosis.Bottom && status.Bottom == heading.Top && heading.Bounds == headingBounds,
                $"a short diagnosis leaves room for Not responding without moving Last incident at {dpi} DPI");
            flyout.UpdateContent(true, longDiagnosis, [incident], [hung]);
            Check(status.Top >= liveDiagnosis.Bottom && status.Bottom == heading.Top &&
                heading.Top > headingBounds.Top && recent.Bottom <= memory.Top &&
                flyout.Bounds == bounds && memory.Bounds == memoryBounds && actions.Bounds == actionBounds,
                $"a diagnosis with a next step and clue still fits Not responding and Last incident without moving the graphs or buttons at {dpi} DPI");
            CheckNoClippedText(flyout, $"Live unresponsive warning at {dpi} DPI");
            SaveScreenshot(flyout, screenshots, $"live-warning-spacing-{dpi}.png");
            flyout.UpdateContent(true, sample, [incident], []);
        }
    }

    /// <summary>Verifies hover scrubbing and event hits review the same recorded second in both graphs and the diagnosis.</summary>
    private static void RunLiveReviewChecks(string? screenshots)
    {
        long start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 61_000;
        ServiceMessage Sample(int second, double ram, FindingRow? finding = null) => new()
        {
            Type = "sample", Time = start + second * 1000, MemoryLoad = ram, Cpu = finding is null ? 12 : 96,
            Findings = finding is null ? [] : [finding], Health = finding is null ? "good" : "bad",
            NormalLateMs = finding is null ? 0 : 104, DiskLatencyMs = finding?.Category == "disk" ? 70 : 1
        };
        var cpu = new FindingRow { Category = "cpu", Culprit = "renderer.exe", Detail = "96% CPU", Pid = 1234, Created = 1 };
        var disk = new FindingRow { Category = "disk", Culprit = "Windows drive", Detail = "Requests averaged 70 ms." };
        var current = Sample(57, 55);
        using var flyout = new FlyoutForm { TopMost = true };
        foreach (ServiceMessage sample in new[]
        {
            Sample(0, 60, cpu), Sample(1, 61, cpu), Sample(2, 72, disk), Sample(3, 73, disk),
            Sample(4, 74, disk), Sample(7, 76, disk), Sample(54, 51), current
        })
            flyout.RecordSample(sample);
        var recent = new ServiceMessage { Type = "incident", Start = start, End = start + 1000, Findings = [cpu] };
        flyout.UpdateContent(true, current, [recent], []);
        Rectangle area = Screen.PrimaryScreen!.WorkingArea;
        flyout.ShowNear(new Point(area.Right, area.Bottom));
        Application.DoEvents();
        var resource = (Sparkline)Get(flyout, "_resource")!;
        var memory = (Sparkline)Get(flyout, "_memory")!;
        var diagnosis = (DiagnosisView)Get(flyout, "_diagnosis")!;
        var samples = (List<ServiceMessage>)Get(flyout, "_samples")!;
        var events = (List<BottleneckRun>)Get(flyout, "_bottlenecks")!;
        BottleneckRun Run(int from, int to) => new(start + from * 1000, start + to * 1000);
        Check(events.SequenceEqual(new[] { Run(0, 1), Run(2, 4), Run(7, 7) }),
            "bottleneck runs stop at a change of cause, a recording gap or a healthy sample");
        const uint WmMouseMove = 0x0200, WmMouseLeave = 0x02A3;
        Rectangle Plot(Sparkline graph) =>
            (Rectangle)typeof(Sparkline).GetMethod("PlotBounds", PrivateInstance)!.Invoke(graph, null)!;
        void Move(Sparkline graph, Point position) =>
            SendMessage(graph.Handle, WmMouseMove, IntPtr.Zero, (IntPtr)(position.Y << 16 | (ushort)position.X));
        void Hover(Sparkline graph, int second)
        {
            Rectangle bounds = Plot(graph);
            Move(graph, new Point(SignalPlot.X(start + second * 1000, samples, bounds), bounds.Top + bounds.Height / 2));
        }
        void Leave(Sparkline graph) => SendMessage(graph.Handle, WmMouseLeave, IntPtr.Zero, IntPtr.Zero);
        Point LanePoint(int second)
        {
            Rectangle memoryPlot = Plot(memory);
            return new Point(SignalPlot.X(start + second * 1000, samples, memoryPlot), memoryPlot.Top / 2);
        }
        void CheckGraphLayout(int? second = null)
        {
            Rectangle ramRow = flyout.RectangleToClient(memory.RectangleToScreen(memory.ClientRectangle));
            Rectangle cpuRow = flyout.RectangleToClient(resource.RectangleToScreen(resource.ClientRectangle));
            int PlayheadX(Sparkline graph) => second is int time
                ? SignalPlot.X(start + time * 1000, samples, Plot(graph)) : Plot(graph).Right;
            int x = ramRow.Left + PlayheadX(memory);
            Point dot = LanePoint(7);
            dot.Offset(ramRow.Location);
            int playheadTop = dot.Y;
            int inset = second.HasValue ? DarkUi.Scale(2, memory.DeviceDpi) : 0;
            using var frame = new Bitmap(flyout.ClientSize.Width, flyout.ClientSize.Height);
            flyout.DrawToBitmap(frame, flyout.ClientRectangle);
            Color guide = second.HasValue ? DarkUi.Muted : DarkUi.Border;
            int background = DarkUi.Background.ToArgb(), bandColor = DarkUi.Surface.ToArgb();
            Check(x == cpuRow.Left + PlayheadX(resource) &&
                frame.GetPixel(x, cpuRow.Top).ToArgb() == guide.ToArgb() &&
                Enumerable.Range(ramRow.Top, playheadTop - ramRow.Top - inset).All(y => frame.GetPixel(x, y).ToArgb() == background) &&
                Enumerable.Range(playheadTop, cpuRow.Bottom - playheadTop).All(y =>
                {
                    int pixel = frame.GetPixel(x, y).ToArgb();
                    return pixel != background && pixel != bandColor;
                }) &&
                (!second.HasValue || frame.GetPixel(ramRow.Left + Plot(memory).Right, cpuRow.Top).ToArgb() == background),
                $"one continuous {(second.HasValue ? "review" : "subtle Live")} playhead starts at the bottleneck lane and reaches through CPU at {flyout.DeviceDpi} DPI");
            foreach ((Sparkline graph, Rectangle row) in new[] { (memory, ramRow), (resource, cpuRow) })
            {
                Rectangle band = Plot(graph);
                band.Offset(row.Location);
                int gapStart = band.Left + band.Width / 4, gapWidth = band.Width / 2;
                int inkColumns = 0, blankColumns = 0;
                bool estimateStaysInBand = true, measuredInkInGap = false;
                foreach (int column in Enumerable.Range(gapStart, gapWidth))
                {
                    estimateStaysInBand &= frame.GetPixel(column, band.Top - 1).ToArgb() == background &&
                        frame.GetPixel(column, band.Bottom).ToArgb() == background;
                    bool ink = false;
                    for (int y = band.Top; y < band.Bottom; y++)
                    {
                        Color pixel = frame.GetPixel(column, y);
                        ink |= pixel.ToArgb() != bandColor;
                        measuredInkInGap |= NearColour(pixel, DarkUi.Accent);
                    }
                    if (ink) inkColumns++; else blankColumns++;
                }
                Check(inkColumns > gapWidth / 8 && blankColumns > gapWidth / 8 && estimateStaysInBand && !measuredInkInGap,
                    $"{graph.AccessibleName} draws a dotted, non-accent estimate inside the plot band " +
                    $"({inkColumns} dotted and {blankColumns} blank columns, inside: {estimateStaysInBand}, measured ink: {measuredInkInGap})");
            }
            if (!second.HasValue)
            {
                int left = Plot(memory).Left;
                int lastLabelPixel = Enumerable.Range(ramRow.Left, left).LastOrDefault(column =>
                    Enumerable.Range(ramRow.Top, ramRow.Height).Any(y => NearColour(frame.GetPixel(column, y), DarkUi.Muted)), -1);
                int gap = ramRow.Left + left - lastLabelPixel - 1;
                Check(lastLabelPixel >= ramRow.Left && gap > 0 && gap <= DarkUi.Scale(DarkUi.SectionGap, memory.DeviceDpi) &&
                    ramRow.Left + left == cpuRow.Left + Plot(resource).Left,
                    $"both Live plots start just after the Memory label ({gap} px at {flyout.DeviceDpi} DPI)");
                int gapBottom = ramRow.Top + Plot(memory).Top;
                int[] markerPixels = Enumerable.Range(ramRow.Top, gapBottom - ramRow.Top)
                    .Where(y => NearColour(frame.GetPixel(dot.X, y), DarkUi.Accent)).ToArray();
                Check(markerPixels.Length > 0 && Math.Abs(markerPixels[0] + markerPixels[^1] + 1 - 2 * dot.Y) <= 2,
                    $"the bottleneck dot is centred above both plot bands at {flyout.DeviceDpi} DPI");
                int lineMidpoint = ramRow.Left + (LanePoint(2).X + LanePoint(3).X) / 2;
                Check(NearColour(frame.GetPixel(lineMidpoint, dot.Y), DarkUi.Accent) &&
                    frame.GetPixel(ramRow.Left + LanePoint(5).X, dot.Y).ToArgb() == background,
                    $"a sustained bottleneck draws a line in the dot lane without bridging a recording gap at {flyout.DeviceDpi} DPI");
            }
        }
        Rectangle graphPosition = resource.RectangleToScreen(resource.ClientRectangle);
        Control? focus = flyout.ActiveControl;
        Hover(memory, 54);
        Check(memory.AccessibleDescription!.Contains("Memory: 51%") && flyout.ActiveControl == focus,
            "hovering RAM previews a recorded second without stealing focus");
        foreach (Sparkline graph in new[] { memory, resource })
            for (int y = 0; y < graph.Height; y++)
            {
                Move(graph, new Point(SignalPlot.X(start + 54000, samples, Plot(graph)), y));
                Check(memory.AccessibleDescription.Contains("Memory: 51%"),
                    $"hovering {graph.AccessibleName} at row {y} previews the same second, including blank space between traces");
            }
        Hover(resource, 3);
        Check(memory.AccessibleDescription.Contains("Memory: 73%") && resource.AccessibleName == SignalMetric.Cpu.Label &&
            diagnosis.AccessibleDescription!.Contains("Disk requests: 70 ms") &&
            resource.RectangleToScreen(resource.ClientRectangle) == graphPosition,
            "hovering either graph synchronizes both readings and previews that second's bottleneck without moving the graph");
        CheckGraphLayout(3);
        Hover(resource, 28);
        Check(memory.AccessibleDescription.StartsWith("Live.") &&
            memory.AccessibleDescription.Contains("Dotted lines are estimates where no reading was recorded."),
            "hovering a dotted estimate does not preview an invented reading");
        Hover(resource, 1);
        Leave(resource);
        Check(memory.AccessibleDescription.StartsWith("Live.") && memory.AccessibleDescription.Contains("Memory: 55%"),
            "moving off the graph immediately resumes current readings");
        CheckGraphLayout();

        Point firstDot = LanePoint(7);
        Move(memory, firstDot);
        ToolTip graphTip = (ToolTip)Get(memory, "_tip")!;
        Check(memory.AccessibleDescription.Contains("Memory: 76%") && string.IsNullOrEmpty(graphTip.GetToolTip(memory)),
            "hovering a one-sample bottleneck dot previews it without a tooltip");
        CheckGraphLayout(7);
        Move(memory, new Point(Plot(memory).Left, Plot(memory).Top + Plot(memory).Height / 2));
        Check(graphTip.GetToolTip(memory) == "Dotted lines are estimates where no reading was recorded.",
            "the gap estimate tooltip remains available away from bottleneck marks");
        Move(memory, firstDot);
        SaveScreenshot(flyout, screenshots, "live-bottleneck-hover.png");
        Mouse(memory, "OnMouseDown", firstDot);
        Leave(memory);
        Check(memory.AccessibleDescription.Contains("Memory: 76%"), "clicking a one-sample bottleneck dot pins that sample");
        Key(memory, Keys.Escape);
        Mouse(memory, "OnMouseDown", LanePoint(3));
        Leave(memory);
        Check(memory.AccessibleDescription.Contains("Memory: 73%"), "clicking within a bottleneck line pins the sample under the pointer");
        Key(memory, Keys.Escape);
        Mouse(memory, "OnMouseDown", LanePoint(0));
        Leave(memory);
        Check(diagnosis.AccessibleDescription is { } reviewed && reviewed.Contains("renderer.exe") &&
            reviewed.Contains(IncidentPresentation.When(start)) &&
            !((KillCommand)Get(diagnosis, "_kill")!).Button.Visible &&
            memory.AccessibleDescription.Contains("Memory: 60%"),
            "clicking a bottleneck line keeps its exact readings selected after leaving and does not offer a historical kill");
        Key(resource, Keys.Escape);
        Check(memory.AccessibleDescription.StartsWith("Live."), "Escape resumes current readings");
        Key(resource, Keys.Left);
        Hover(resource, 1);
        Check(memory.AccessibleDescription.Contains("Memory: 51%"), "hovering leaves a keyboard-selected sample pinned");
        Key(resource, Keys.End);
        int originalDpi = flyout.DeviceDpi;
        ChangeDpi(flyout, originalDpi * 5 / 4);
        Hover(memory, 3);
        Check(memory.AccessibleDescription.Contains("Memory: 73%"), "hover uses the scaled plot after a DPI change");
        CheckGraphLayout(3);
        SaveScreenshot(flyout, screenshots, "live-bottleneck-hover-scaled.png");
        Leave(memory);
        CheckGraphLayout();
        ChangeDpi(flyout, originalDpi);
        Mouse(memory, "OnMouseDown", LanePoint(0));
        Check(memory.AccessibleDescription.Contains("Memory: 60%"), "the bottleneck line still selects the correct timestamp after rescaling");
        flyout.UpdateContent(true, Sample(60, 58), [], []);
        Check(memory.AccessibleDescription.StartsWith("Live.") && events.SequenceEqual(new[] { Run(1, 1), Run(2, 4), Run(7, 7) }),
            "when the selected second ages out, Live resumes and clips the run to its remaining samples");
        flyout.UpdateContent(true, new ServiceMessage
        {
            Type = "sample", Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Cpu = 81, MemoryLoad = 98,
            HardFaults = 1064, Findings = [new FindingRow { Category = "memory", Culprit = "app.exe", Detail = "Hard page faults: 1064/s." }]
        }, [], []);
        Check(resource.AccessibleName == SignalMetric.Cpu.Label && memory.AccessibleName == SignalMetric.Memory.Label,
            "a paging diagnosis cannot replace either Live graph");
        SaveScreenshot(flyout, screenshots, "live-fixed-cpu-memory.png");

        (double Value, Color Colour)[] readings =
        [
            (79, DarkUi.Muted), (80, DarkUi.Muted), (81, DarkUi.HighUsage), (97.4, DarkUi.HighUsage),
            (97.5, DarkUi.Danger), (98, DarkUi.Danger), (100, DarkUi.Danger), (double.NaN, DarkUi.Muted)
        ];
        foreach ((Sparkline graph, SignalMetric metric) in new[]
            { (resource, SignalMetric.Cpu), (memory, SignalMetric.Memory) })
        {
            graph.Focus();
            foreach ((double value, Color expectedColour) in readings)
                foreach (int selected in new[] { -1, 0 })
                {
                    graph.UpdateSignal([new ServiceMessage { Time = start, Cpu = value, MemoryLoad = value }], metric, selected);
                    using var frame = new Bitmap(graph.Width, graph.Height);
                    graph.DrawToBitmap(frame, graph.ClientRectangle);
                    int valueLeft = Plot(graph).Right + 1;
                    int labelRight = Plot(graph).Left;
                    int inkLeft = frame.Width;
                    bool colouredLabel = false, expectedValue = false, wrongValue = false;
                    for (int x = 0; x < frame.Width; x++)
                        for (int y = graph.Padding.Top; y < frame.Height; y++)
                        {
                            Color pixel = frame.GetPixel(x, y);
                            bool alert = NearColour(pixel, DarkUi.HighUsage) || NearColour(pixel, DarkUi.Danger);
                            if (x < labelRight) colouredLabel |= alert || NearColour(pixel, DarkUi.Accent);
                            if (x >= valueLeft)
                            {
                                bool valueInk = alert || NearColour(pixel, DarkUi.Muted);
                                if (!valueInk) continue;
                                bool matches = NearColour(pixel, expectedColour);
                                expectedValue |= matches;
                                wrongValue |= !matches;
                                inkLeft = Math.Min(inkLeft, x);
                            }
                        }
                    Check(inkLeft - Plot(graph).Right <= DarkUi.Scale(3 * DarkUi.Grid, graph.DeviceDpi),
                        $"{metric.Label} {value}% sits close to the playhead ({inkLeft - Plot(graph).Right} px)");
                    Check(!colouredLabel && expectedValue && !wrongValue,
                        $"{metric.Label} labels stay grey when focused, and the reading for {value} uses {expectedColour} in {(selected < 0 ? "Live" : "preview")}");
                }
        }
        flyout.Hide();

        static bool NearColour(Color pixel, Color ink) => Math.Abs(pixel.R - ink.R) <= 3 &&
            Math.Abs(pixel.G - ink.G) <= 3 && Math.Abs(pixel.B - ink.B) <= 3;
    }

    /// <summary>Verifies the live kill command refuses every non-target, then ends exactly the confirmed instance of a disposable process.</summary>
    private static void RunKillChecks(string? screenshots)
    {
        const int SettleMs = 400, KillTimeoutMs = 5000;
        Check(!ProcessKiller.CanTarget(new FindingRow { Category = "memory", Culprit = "system" }), "an unattributed finding offers no kill");
        Check(!ProcessKiller.CanTarget(new FindingRow { Category = "driver", Culprit = "ndis.sys", Pid = 1234, Created = 1 }), "a driver finding offers no kill");
        Check(!ProcessKiller.CanTarget(new FindingRow { Category = "cpu", Culprit = "System", Pid = 4, Created = 1 }), "the Windows System process offers no kill");
        Check(!ProcessKiller.CanTarget(new FindingRow { Category = "cpu", Culprit = "hotspotd.exe", Pid = 1234, Created = 1 }), "the collector is never a target");
        using (var self = System.Diagnostics.Process.GetCurrentProcess())
            Check(!ProcessKiller.CanTarget(new FindingRow { Category = "cpu", Culprit = self.ProcessName + ".exe", Pid = self.Id, Created = self.StartTime.ToFileTimeUtc() }),
                "the tray's own process is never a target");
        Check(!ProcessKiller.CanTarget(new FindingRow { Category = "cpu", Culprit = "app.exe", Pid = 1234 }), "a finding without the instance's creation time offers no kill");
        if (System.Diagnostics.Process.GetProcessesByName("lsass").FirstOrDefault() is { } lsass)
            using (lsass)
            {
                KillResult denied = ProcessKiller.Kill(new FindingRow { Category = "memory", Culprit = "lsass.exe", Pid = lsass.Id, Created = 1 });
                Check(!denied.Killed && denied.Message.StartsWith("kill: "), $"a protected system process is refused with a reason ({denied.Message})");
            }

        using var victim = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ping.exe", "-n 120 127.0.0.1")
        {
            CreateNoWindow = true, UseShellExecute = false
        })!;
        try
        {
            long created = victim.StartTime.ToFileTimeUtc();
            FindingRow Suspect(int pid, long instance, string name = "ping.exe") => new()
            {
                Category = "memory", Culprit = name, Severity = "bad", Pid = pid, Created = instance,
                Detail = "RAM  92% used (  1203 MB free); largest user   2741 MB"
            };
            KillResult reused = ProcessKiller.Kill(Suspect(victim.Id, created + 1));
            Check(!reused.Killed && !victim.HasExited && reused.Message == "kill: PID reused by another process", "a reused PID with another creation time is refused");
            KillResult renamed = ProcessKiller.Kill(Suspect(victim.Id, created, "other.exe"));
            Check(!renamed.Killed && !victim.HasExited && renamed.Message.StartsWith("kill: image changed"), "a PID now running another image is refused");

            // The app's message loop supplies the WinForms context the kill's await resumes on; a test's DoEvents
            // loop restores an older one on exit, so install it right before the confirming click captures it.
            void ConfirmKill(Button kill)
            {
                SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                kill.PerformClick();
            }
            ServiceMessage Live(FindingRow finding, long? time = null) => new()
            {
                Type = "sample", Time = time ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Health = "bad", MemoryLoad = 92, Findings = [finding]
            };
            using var flyout = new FlyoutForm { TopMost = true };
            flyout.UpdateContent(true, Live(Suspect(victim.Id, created)), [], []);
            flyout.ShowNear(new Point(Screen.PrimaryScreen!.WorkingArea.Right, Screen.PrimaryScreen.WorkingArea.Bottom));
            Application.DoEvents();
            var view = (DiagnosisView)Get(flyout, "_diagnosis")!;
            var command = (KillCommand)Get(view, "_kill")!;
            TerminalButton kill = command.Button;
            var who = (Label)Get(view, "_who")!;
            var evidence = (Label)Get(view, "_evidence")!;
            var next = (Label)Get(view, "_next")!;
            string rest = next.Text;
            int gap = next.Top - evidence.Bottom;
            Check(evidence.Text == "RAM at 92%" && evidence.Height == DarkUi.LineHeight(evidence.Font, view.DeviceDpi) &&
                gap >= 0 && gap <= DarkUi.Scale(DarkUi.Grid / 2, view.DeviceDpi) && !rest.Contains(';'),
                "Live RAM evidence shows just the percentage on one line");
            Check(kill.Visible && kill.Text == "kill" && kill.AccessibleName == $"Kill ping.exe PID {victim.Id}" && kill.AccessibleDescription!.Contains("92%"),
                "a live suspect attributed to one process offers a named, accessible kill command");
            Check(kill.Right == view.ClientSize.Width && kill.Top == who.Top && kill.Height == who.Height &&
                who.Right == kill.Left - DarkUi.Scale(DarkUi.ItemGap, view.DeviceDpi),
                "kill sits on the suspect's line, flush with the right content edge, one item gap after the name");
            Check(!HasDanger(kill), "at rest the kill command shows no red");
            var memory = (Sparkline)Get(flyout, "_memory")!;
            Check(view.Left + kill.Right == memory.Right, "the kill command and the RAM value use the same right edge");
            int restingRight = InkRight(flyout, kill);
            Check(memory.AccessibleDescription!.Contains("Memory: 92%") && ((Sparkline)Get(flyout, "_resource")!).AccessibleName == SignalMetric.Cpu.Label,
                "memory pressure shows RAM once, alongside CPU rather than a duplicate graph");
            SaveScreenshot(flyout, screenshots, "kill-rest.png");
            Mouse(kill, "OnMouseEnter", Point.Empty);
            MethodInfo shown = typeof(TerminalButton).GetMethod("Shown", PrivateInstance)!;
            string decoding = (string)shown.Invoke(kill, ["kill"])!;
            Check(!SystemInformation.UIEffectsEnabled || decoding.Length == 4 && decoding != "kill",
                $"hover decodes the word through same-width terminal glyphs ({decoding})");
            PumpEvents(SettleMs);
            Check((float)Get(kill, "_progress")! == 1 && HasDanger(kill) && (string)shown.Invoke(kill, ["kill"])! == "kill",
                "hover eases the command fully into its red, framed state and the word locks in");
            kill.Pressed = true;
            using (var pressed = new Bitmap(kill.Width, kill.Height))
            {
                kill.DrawToBitmap(pressed, kill.ClientRectangle);
                Check(pressed.GetPixel(1, kill.Height / 2).ToArgb() == DarkUi.Background.ToArgb(), "pressing never fills a box behind the command");
            }
            kill.Pressed = false;
            Check(InkRight(flyout, kill) == restingRight, "hover does not move the closing bracket");
            SaveScreenshot(flyout, screenshots, "kill-hover.png");
            Mouse(kill, "OnMouseLeave", Point.Empty);
            PumpEvents(SettleMs);
            Check((float)Get(kill, "_progress")! == 0 && !HasDanger(kill), "leaving eases the command back to rest");

            FindingRow? hungTarget = ProcessKiller.IdentifyWindowOwner(victim.Id);
            Check(hungTarget is not null && hungTarget.Culprit.Equals("ping.exe", StringComparison.OrdinalIgnoreCase) && hungTarget.Created == created,
                "the window owner's executable and creation time identify the same process instance");
            var hung = new HungWindow(hungTarget!.Culprit, "Unresponsive window", TimeSpan.FromSeconds(12), hungTarget);
            var recent = new ServiceMessage { Type = "incident", Start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 8000, Findings = [] };
            flyout.Hide();
            var current = Live(Suspect(victim.Id, created));
            flyout.RecordSample(Live(Suspect(victim.Id, created), current.Time - 1000));
            flyout.UpdateContent(true, current, [recent], [hung], captureStatus: "Capture failed / try again");
            flyout.ShowNear(new Point(Screen.PrimaryScreen.WorkingArea.Right, Screen.PrimaryScreen.WorkingArea.Bottom));
            var status = (Label)Get(flyout, "_status")!;
            TerminalButton hungButton = ((KillCommand)Get(flyout, "_hungKill")!).Button;
            var captureAction = (Button)Get(flyout, "_capture")!;
            var actionStrip = (Panel)Get(flyout, "_actions")!;
            var heading = (Label)Get(flyout, "_recentHeading")!;
            var recentList = (IncidentList)Get(flyout, "_recent")!;
            SaveScreenshot(flyout, screenshots, "live-not-responding.png");
            Check(status.Visible && heading.Visible && status.ForeColor == DarkUi.Accent && status.Text.StartsWith($"Not responding: {hung.Process}", StringComparison.Ordinal) &&
                hungButton.Visible && !kill.Visible && hungButton.Right == status.Width && status.Top >= view.Bottom && status.Bottom == heading.Top,
                $"reopening shows the yellow unresponsive warning and its right-aligned Kill before Last incident " +
                $"({status.Text}, button {hungButton.Visible} at {hungButton.Right}/{status.Width}, rows {view.Bottom}, {status.Bounds}, {heading.Top})");
            Check(status.Padding.Top == 0 &&
                status.Padding.Bottom == DarkUi.Scale(DarkUi.ItemGap, flyout.DeviceDpi) &&
                view.TabIndex < status.TabIndex && status.TabIndex < heading.TabIndex &&
                ((Sparkline)Get(flyout, "_resource")!).Bottom == actionStrip.Top &&
                captureAction.Top == actionStrip.Padding.Top &&
                heading.Bottom == recentList.Top,
                "the reserved gap follows Not responding, separating the warning from Last incident while keyboard order stays visual");
            memory.Select();
            Key(memory, Keys.Left);
            Check(status.Visible && status.Text == "Capture failed / try again" && !hungButton.Visible && status.Top == recentList.Bottom,
                "reviewing a past sample hides the live warning and preserves capture errors below Last incident");
            Check(status.Padding.Top == DarkUi.Scale(DarkUi.ItemGap, flyout.DeviceDpi) && status.Padding.Bottom == 0,
                "capture errors keep their gap above the text below Last incident");
            Key(memory, Keys.Right);
            Check(hungButton.Visible && status.Bottom == heading.Top, "returning to Live restores the warning above Last incident");
            flyout.Width = flyout.MinimumSize.Width;
            Check(TextRenderer.MeasureText(status.Text, status.Font, Size.Empty, TextFormatFlags.NoPadding).Width <= status.Width - status.Padding.Horizontal,
                "the warning fits next to Kill at minimum width");
            hungButton.PerformClick();
            Check(hungButton.Armed && status.Text == $"$ kill -9 {victim.Id} {hung.Process}" && !victim.HasExited,
                "a first click on an unresponsive app's kill only arms its exact process");
            flyout.UpdateContent(true, Live(Suspect(victim.Id, created)), [], []);
            Check(!hungButton.Armed && !hungButton.Visible && !status.Visible && !victim.HasExited,
                "recovery clears the alert and cancels confirmation without ending the app");

            kill.PerformClick();
            Check(kill.Armed && kill.Text == "confirm" && next.Text == $"$ kill -9 {victim.Id} ping.exe" && next.ForeColor == DarkUi.Text && !victim.HasExited,
                "the first activation only prints the exact command under the evidence and waits for confirmation");
            Check(HasDanger(kill) && kill.AccessibleName == $"Confirm kill ping.exe PID {victim.Id}", "an armed kill stays red and says what confirming does");
            SaveScreenshot(flyout, screenshots, "kill-confirm.png");
            CheckNoClippedText(flyout, "kill armed");
            Key(kill, Keys.Escape);
            Check(!kill.Armed && kill.Text == "kill" && next.Text == rest && !victim.HasExited, "Esc cancels an armed kill");
            kill.PerformClick();
            Get(command, "_confirmTimer")!.GetType().GetMethod("OnTick", PrivateInstance)!.Invoke(Get(command, "_confirmTimer"), [EventArgs.Empty]);
            Check(!kill.Armed && next.Text == rest && !victim.HasExited, "an unconfirmed kill disarms when its window times out");
            kill.PerformClick();
            flyout.UpdateContent(true, Live(Suspect(victim.Id + 4, created)), [], []);
            Check(!kill.Armed && !victim.HasExited, "a changed suspect disarms the pending kill");
            flyout.UpdateContent(false, null, [], []);
            Check(!kill.Visible, "a disconnected popup offers no kill");
            using (var report = new DiagnosisView())
            {
                report.ShowDiagnosis(Live(Suspect(victim.Id, created)));
                Check(!((KillCommand)Get(report, "_kill")!).Button.Visible &&
                    ((Label)Get(report, "_evidence")!).Text == "RAM is 92% full (1203 MB free).\nProcess private memory: 2741 MB.",
                    "a historical diagnosis keeps the detailed RAM evidence and never offers to kill");
            }

            flyout.UpdateContent(true, Live(Suspect(victim.Id, created)), [], []);
            kill.PerformClick();
            ConfirmKill(kill);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (Get(command, "_killing") is not null && timer.ElapsedMilliseconds < KillTimeoutMs) Application.DoEvents();
            Check(victim.WaitForExit(KillTimeoutMs) && next.Text == $"killed {victim.Id} ping.exe" && next.ForeColor == DarkUi.Text,
                "confirming ends exactly that process and prints the result");
            SaveScreenshot(flyout, screenshots, "kill-done.png");
            kill.PerformClick();
            ConfirmKill(kill);
            timer.Restart();
            while (Get(command, "_killing") is not null && timer.ElapsedMilliseconds < KillTimeoutMs) Application.DoEvents();
            Check(next.Text == "kill: no such process (already exited)" && next.ForeColor == DarkUi.Danger, "a failed kill prints its reason in red, never silently");
            SaveScreenshot(flyout, screenshots, "kill-failed.png");
            CheckNoClippedText(flyout, "kill failed");
            flyout.Hide();
        }
        finally
        {
            if (!victim.HasExited) victim.Kill();
        }
        RunRecentKillChecks(screenshots);

        static bool HasDanger(Control control)
        {
            using var bitmap = new Bitmap(control.Width, control.Height);
            control.DrawToBitmap(bitmap, control.ClientRectangle);
            for (int x = 0; x < bitmap.Width; x++)
                for (int y = 0; y < bitmap.Height; y++)
                    if (bitmap.GetPixel(x, y) is { R: > 180, G: < 130, B: < 130 }) return true;
            return false;
        }
    }

    /// <summary>Verifies the top memory user is named, spaced evenly, and only its exact live process can be killed.</summary>
    private static void RunTopMemoryChecks(string? screenshots)
    {
        const int KillTimeoutMs = 5000;
        const int HoverSettleMs = 300;
        using var victim = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ping.exe", "-n 120 127.0.0.1")
        {
            CreateNoWindow = true, UseShellExecute = false
        })!;
        try
        {
            long created = victim.StartTime.ToFileTimeUtc();
            const long MiB = 1024 * 1024;
            ProcessRow User(long instance, long residentBytes) => new()
            {
                Pid = victim.Id, Name = "ping.exe", Created = instance, PrivateBytes = 512 * MiB,
                PrivateWorkingSetBytes = residentBytes
            };
            ServiceMessage Live(long instance, long residentBytes = 256 * MiB, bool includeUser = true) => new()
            {
                Type = "sample", Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Health = "warn", MemoryLoad = 92,
                TotalMemoryMb = 2048,
                Findings = [new FindingRow { Category = "memory", Culprit = "System memory", Detail = "RAM 92% used (1203 MB free)." }],
                TopMemory = includeUser ? [User(instance, residentBytes)] : []
            };

            using var flyout = new FlyoutForm { TopMost = true };
            flyout.UpdateContent(true, Live(created), [], []);
            flyout.ShowNear(new Point(Screen.PrimaryScreen!.WorkingArea.Right, Screen.PrimaryScreen.WorkingArea.Bottom));
            Application.DoEvents();
            var view = (DiagnosisView)Get(flyout, "_diagnosis")!;
            var who = (Label)Get(view, "_who")!;
            var evidence = (Label)Get(view, "_evidence")!;
            var next = (Label)Get(view, "_next")!;
            var topMemory = (Label)Get(view, "_topProcess")!;
            var command = (KillCommand)Get(view, "_topMemoryKill")!;
            TerminalButton kill = command.Button;
            string topMemoryReading = $"Top memory user: ping.exe ({12.5:0.#}%)";
            Check(who.Text == "System memory" && next.Text == "Close apps you don't need." &&
                topMemory.Text == topMemoryReading &&
                kill.Visible && kill.AccessibleName == $"Kill ping.exe PID {victim.Id}",
                "memory pressure names the largest app and shows its current RAM share in parentheses");
            SaveScreenshot(flyout, screenshots, "top-memory-kill.png");
            int captionWidth = TextRenderer.MeasureText("Top memory user:", topMemory.Font, Size.Empty,
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width;
            Check(HasColour(topMemory, DarkUi.Muted, right: captionWidth) &&
                HasColour(topMemory, DarkUi.Text, left: captionWidth) && !HasColour(kill, DarkUi.Accent),
                "the process name is white without brightening the caption or Kill at rest");
            foreach (Control target in new Control[] { topMemory, kill })
            {
                Mouse(target, "OnMouseEnter", Point.Empty);
                PumpEvents(HoverSettleMs);
                Check(HasColour(topMemory, DarkUi.Accent, left: captionWidth) &&
                    !HasColour(topMemory, DarkUi.Accent, right: captionWidth) &&
                    HasColour(kill, DarkUi.Accent) && !HasColour(kill, DarkUi.Danger),
                    $"hovering {target.GetType().Name} colours only the process name and Kill orange");
                if (target == kill) SaveScreenshot(flyout, screenshots, "top-memory-kill-hover.png");
                Mouse(target, "OnMouseLeave", Point.Empty);
                PumpEvents(HoverSettleMs);
                Check(HasColour(topMemory, DarkUi.Text, left: captionWidth) && !HasColour(kill, DarkUi.Accent),
                    "leaving the row restores the white process name and muted Kill");
            }
            int originalDpi = flyout.DeviceDpi;
            foreach (int dpi in new[] { originalDpi, originalDpi * 5 / 4 })
            {
                if (flyout.DeviceDpi != dpi) ChangeDpi(flyout, dpi);
                flyout.Width = flyout.MinimumSize.Width;
                Check(next.Top > evidence.Bottom && topMemory.Top == next.Bottom &&
                    topMemory.Top - next.Top < DarkUi.LineHeight(next.Font, view.DeviceDpi) &&
                    kill.Top == topMemory.Top && kill.Right == view.ClientSize.Width &&
                    topMemory.Right == kill.Left - DarkUi.Scale(DarkUi.ItemGap, view.DeviceDpi),
                    $"the recommendation and top memory user sit closer together without moving Kill off its row at {dpi} DPI");
                CheckNoClippedText(flyout, $"top memory user at {dpi} DPI");
            }

            flyout.UpdateContent(true, Live(created + 1), [], []);
            Mouse(topMemory, "OnMouseEnter", Point.Empty);
            bool whiteName = HasColour(topMemory, DarkUi.Text, left: captionWidth);
            Check(topMemory.Text == topMemoryReading && !kill.Visible && whiteName,
                $"a reused PID leaves the process name white and hides Kill (found '{topMemory.Text}', Kill visible: {kill.Visible}, white name: {whiteName})");
            Mouse(topMemory, "OnMouseLeave", Point.Empty);
            flyout.UpdateContent(true, Live(created + 1, residentBytes: -1), [], []);
            Check(topMemory.Text == "Top memory user: ping.exe" && !kill.Visible,
                "an older sample without resident RAM does not substitute the private allocation");
            flyout.UpdateContent(true, Live(created, includeUser: false), [], []);
            Check(topMemory.Text == "Top memory user: Not identified" && !kill.Visible,
                "missing process data is stated plainly and never offers Kill");

            flyout.UpdateContent(true, Live(created), [], []);
            kill.PerformClick();
            Check(kill.Armed && HasColour(kill, DarkUi.Danger) &&
                topMemory.Text == $"$ kill -9 {victim.Id} ping.exe" && !victim.HasExited,
                "the first Kill click prints the exact command and waits for confirmation in red");
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            kill.PerformClick();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (Get(command, "_killing") is not null && timer.ElapsedMilliseconds < KillTimeoutMs) Application.DoEvents();
            Check(victim.WaitForExit(KillTimeoutMs) && topMemory.Text == $"killed {victim.Id} ping.exe",
                "confirming the top-memory action ends that exact process and reports the result");

            var cpu = new ServiceMessage
            {
                Type = "sample", Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Cpu = 96,
                Findings = [new FindingRow { Category = "cpu", Culprit = "render-worker.exe", Pid = 42 }],
                TopCpu = [new ProcessRow { Pid = 42, Name = "render-worker.exe", Cpu = 88 }]
            };
            flyout.UpdateContent(true, cpu, [], []);
            Check(who.Text == "render-worker.exe" && evidence.Text == "CPU at 96%" &&
                topMemory.Visible && topMemory.Text == "Top CPU user: 88% of CPU" && !kill.Visible,
                $"Live distinguishes total CPU from the top app's CPU share without repeating its name (found '{evidence.Text}' and '{topMemory.Text}')");
            SaveScreenshot(flyout, screenshots, "top-cpu-usage.png");
            flyout.Hide();
        }
        finally
        {
            if (!victim.HasExited) victim.Kill();
        }

        static bool HasColour(Control control, Color colour, int left = 0, int right = int.MaxValue)
        {
            const int InkTolerance = 12;
            using var bitmap = new Bitmap(control.Width, control.Height);
            control.DrawToBitmap(bitmap, control.ClientRectangle);
            for (int x = left; x < Math.Min(right, bitmap.Width); x++)
            for (int y = 0; y < bitmap.Height; y++)
            {
                Color pixel = bitmap.GetPixel(x, y);
                if (Math.Abs(pixel.R - colour.R) <= InkTolerance && Math.Abs(pixel.G - colour.G) <= InkTolerance &&
                    Math.Abs(pixel.B - colour.B) <= InkTolerance) return true;
            }
            return false;
        }
    }

    /// <summary>Lets WinForms deliver pointer animation frames before checking the rendered state.</summary>
    private static void PumpEvents(int milliseconds)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < milliseconds) { Application.DoEvents(); Thread.Sleep(5); }
    }

    /// <summary>Verifies Last incident offers to kill its suspect only while that exact instance runs, from the heading line, and really ends it.</summary>
    private static void RunRecentKillChecks(string? screenshots)
    {
        const int KillTimeoutMs = 5000;
        using var victim = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ping.exe", "-n 120 127.0.0.1")
        {
            CreateNoWindow = true, UseShellExecute = false
        })!;
        try
        {
            long created = victim.StartTime.ToFileTimeUtc();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            ServiceMessage Incident(long instance) => new()
            {
                Type = "incident", Start = now - 8000, End = now - 3000, Summary = "cpu",
                Findings = [new FindingRow { Category = "cpu", Culprit = "ping.exe", Severity = "bad", Pid = victim.Id, Created = instance, Detail = "CPU  88%" }]
            };
            var sample = new ServiceMessage { Type = "sample", Time = now, Health = "good" };
            using var flyout = new FlyoutForm { TopMost = true };
            flyout.UpdateContent(true, sample, [Incident(created + 1)], []);
            flyout.ShowNear(new Point(Screen.PrimaryScreen!.WorkingArea.Right, Screen.PrimaryScreen.WorkingArea.Bottom));
            Application.DoEvents();
            var command = (KillCommand)Get(flyout, "_recentKill")!;
            TerminalButton kill = command.Button;
            var heading = (Label)Get(flyout, "_recentHeading")!;
            string timestamp = $"Last incident / {IncidentPresentation.When(now - 8000)}";
            var ageTip = (ToolTip)Get(flyout, "_recentAgeTip")!;
            Check(!kill.Visible && heading.Text == timestamp,
                "a last incident whose PID now belongs to another instance offers no kill");
            flyout.UpdateContent(true, sample, [Incident(created)], []);
            Check(kill.Visible && kill.AccessibleName == $"Kill ping.exe PID {victim.Id}", "a last incident whose suspect still runs offers a named kill");
            Check(kill.Right == heading.ClientSize.Width && kill.Top == heading.Padding.Top && kill.Height == heading.Height - heading.Padding.Vertical,
                "the kill sits on the heading's text line, flush with the right content edge");
            SaveScreenshot(flyout, screenshots, "recent-kill.png");
            var recent = (Control)Get(flyout, "_recent")!;
            int killRight = kill.PointToScreen(new Point(kill.Width, 0)).X;
            int rowRight = recent.PointToScreen(new Point(recent.ClientSize.Width, 0)).X;
            Check(killRight == rowRight, "the recent-incident kill stays aligned with the row's right edge");
            CheckNoClippedText(flyout, "recent kill");
            kill.PerformClick();
            Check(kill.Armed && heading.Text == $"$ kill -9 {victim.Id} ping.exe" && heading.ForeColor == DarkUi.Text &&
                string.IsNullOrEmpty(ageTip.GetToolTip(heading)) && !victim.HasExited,
                "the first activation prints the exact command in place of the heading");
            SaveScreenshot(flyout, screenshots, "recent-kill-confirm.png");
            flyout.Hide();
            Check(!kill.Armed && heading.Text == timestamp && ageTip.GetToolTip(heading) is { Length: > 0 },
                "hiding the popup cancels an armed kill and restores the saved time and its tooltip");
            flyout.ShowNear(new Point(Screen.PrimaryScreen.WorkingArea.Right, Screen.PrimaryScreen.WorkingArea.Bottom));
            kill.PerformClick();
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            kill.PerformClick();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (Get(command, "_killing") is not null && timer.ElapsedMilliseconds < KillTimeoutMs) Application.DoEvents();
            Check(victim.WaitForExit(KillTimeoutMs) && heading.Text == $"killed {victim.Id} ping.exe", "confirming ends the last incident's suspect and prints the result");
            flyout.UpdateContent(true, sample, [Incident(created)], []);
            Check(!kill.Visible && heading.Text == $"killed {victim.Id} ping.exe", "an exited suspect is no longer offered while its result stays readable");
            SaveScreenshot(flyout, screenshots, "recent-kill-done.png");
            flyout.Hide();
        }
        finally
        {
            if (!victim.HasExited) victim.Kill();
        }
    }

    /// <summary>The rightmost painted pixel inside <paramref name="control"/>'s middle band (clear of corner marks), in form coordinates.</summary>
    private static int InkRight(Form form, Control control)
    {
        using var bitmap = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size));
        Rectangle box = form.RectangleToClient(control.RectangleToScreen(control.ClientRectangle));
        box.Offset(form.PointToScreen(Point.Empty).X - form.Left, form.PointToScreen(Point.Empty).Y - form.Top);
        int right = -1;
        for (int y = box.Top + box.Height / 4; y < box.Bottom - box.Height / 4; y++)
            for (int x = box.Left; x < Math.Min(box.Right, bitmap.Width); x++)
                if (bitmap.GetPixel(x, y) is { } c && c.R + c.G + c.B > 3 * DarkUi.Border.R + 60) right = Math.Max(right, x);
        return right;
    }

    /// <summary>Whether two controls' text ends on the same right edge, within the glyphs' differing side bearings.</summary>
    private static bool InkAligned(Form form, Control a, Control b) => Math.Abs(InkRight(form, a) - InkRight(form, b)) <= DarkUi.Scale(2, a.DeviceDpi);

    /// <summary>Exercises the real key handler without adding test-only production entry points.</summary>
    private static void Key(Control control, Keys key) =>
        control.GetType().GetMethod("OnKeyDown", PrivateInstance)!.Invoke(control, [new KeyEventArgs(key)]);

    /// <summary>Checks the actual native list style, not the managed double-buffer flag that native ListBox ignores.</summary>
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);

    /// <summary>Exercises native window messages rather than only raising managed notifications.</summary>
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    /// <summary>Exercises immediate pointer feedback without a timer, tooltip delay, or test-only production API.</summary>
    private static void Mouse(Control control, string method, Point point) =>
        control.GetType().GetMethod(method, PrivateInstance)!.Invoke(control, [method == "OnMouseLeave"
            ? EventArgs.Empty : new MouseEventArgs(method == "OnMouseDown" ? MouseButtons.Left : MouseButtons.None, 1, point.X, point.Y, 0)]);

    /// <summary>Sends the real per-monitor DPI change message, with the window's current, unscaled bounds as the suggested rectangle,
    /// the way a monitor disconnect that moves the popup to another DPI can.</summary>
    private static void ChangeDpi(Form form, int dpi)
    {
        const uint WmDpiChanged = 0x02E0;
        int[] rect = [form.Left, form.Top, form.Right, form.Bottom];
        IntPtr suggested = Marshal.AllocHGlobal(sizeof(int) * rect.Length);
        try
        {
            Marshal.Copy(rect, 0, suggested, rect.Length);
            SendMessage(form.Handle, WmDpiChanged, (IntPtr)(dpi << 16 | dpi), suggested);
        }
        finally { Marshal.FreeHGlobal(suggested); }
    }

    /// <summary>Enumerates rendered children to verify the whole surface, not just its root color.</summary>
    private static IEnumerable<Control> Descendants(Control parent) =>
        parent.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(Descendants(c)));

    /// <summary>Counts an icon button's mostly-inked pixels and whether every pixel is a pure blend of background and icon color.</summary>
    private static (int Ink, bool Clean) IconInk(Button icon)
    {
        using var bitmap = new Bitmap(icon.Width, icon.Height);
        icon.DrawToBitmap(bitmap, icon.ClientRectangle);
        Color bg = icon.BackColor, fg = icon.ForeColor;
        int ink = 0;
        bool clean = true;
        for (int x = 0; x < bitmap.Width; x++)
            for (int y = 0; y < bitmap.Height; y++)
            {
                Color c = bitmap.GetPixel(x, y);
                double t = (c.R - bg.R) / (double)(fg.R - bg.R);
                if (t > 0.5) ink++;
                clean &= Math.Abs(c.G - (bg.G + t * (fg.G - bg.G))) <= 6 && Math.Abs(c.B - (bg.B + t * (fg.B - bg.B))) <= 6;
            }
        return (ink, clean);
    }

    /// <summary>Fails if any visible label's text is taller than its box, or its text box is cut by an ancestor's edge or covered by a sibling.</summary>
    private static void CheckNoClippedText(Form form, string state)
    {
        Application.DoEvents();
        Check(form.Visible, $"{state}: the window stays visible while text is checked");
        foreach (Label label in Descendants(form).OfType<Label>().Where(l => l.Visible && l.Text.Length > 0))
        {
            Rectangle inner = new(label.Padding.Left, label.Padding.Top,
                label.Width - label.Padding.Horizontal, label.Height - label.Padding.Vertical);
            int lineHeight = TextRenderer.MeasureText("Ag", label.Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Height;
            Check(inner.Height >= lineHeight, $"{state}: '{label.Text}' has room for a whole line ({inner.Height} < {lineHeight} px)");
            int textHeight = inner.Height >= 2 * lineHeight ? inner.Height : lineHeight;
            Rectangle text = label.RectangleToScreen(new Rectangle(inner.X, inner.Y + (inner.Height - textHeight) / 2, inner.Width, textHeight));
            for (Control child = label; child.Parent is Control parent; child = parent)
            {
                Check(parent.RectangleToScreen(parent.ClientRectangle).Contains(text),
                    $"{state}: '{label.Text}' is not cut off by {parent.GetType().Name}");
                foreach (Control sibling in parent.Controls.Cast<Control>().Where(s => s != child && s.Visible))
                    Check(!sibling.RectangleToScreen(sibling.ClientRectangle).IntersectsWith(text),
                        $"{state}: '{label.Text}' is not overlapped by {sibling.GetType().Name} '{sibling.Text}'");
            }
            Check(!InkOnEdge(label, inner), $"{state}: '{label.Text}' draws no glyph cut by its own box (wrapped lines included)");
        }
    }

    /// <summary>Whether a painted exact age matches <paramref name="unixMs"/> now, allowing for a second boundary passing since it was painted.</summary>
    private static bool AgeIsCurrent(string painted, long unixMs)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return painted == IncidentPresentation.ExactAge(unixMs, now) || painted == IncidentPresentation.ExactAge(unixMs, now - 1_000);
    }

    /// <summary>The first and last pixel rows with text ink inside a control's box (or a screen rectangle), in form-frame coordinates.</summary>
    private static (int Top, int Bottom) InkSpan(Bitmap frame, Form form, object area)
    {
        Rectangle box = form.RectangleToClient(area is Control c ? c.RectangleToScreen(c.ClientRectangle) : (Rectangle)area);
        box.Offset(form.PointToScreen(Point.Empty).X - form.Left, form.PointToScreen(Point.Empty).Y - form.Top);
        box.Intersect(new Rectangle(Point.Empty, frame.Size));
        int top = -1, bottom = -1;
        for (int y = box.Top; y < box.Bottom; y++)
            for (int x = box.Left; x < box.Right; x++)
            {
                Color pixel = frame.GetPixel(x, y);
                if (Math.Abs(pixel.R - DarkUi.Background.R) + Math.Abs(pixel.G - DarkUi.Background.G) + Math.Abs(pixel.B - DarkUi.Background.B) <= 60) continue;
                if (top < 0) top = y;
                bottom = y;
                break;
            }
        return (top, bottom);
    }

    /// <summary>Renders the label and reports text ink on the first or last pixel row of its text box, the signature of a cut-off line.</summary>
    private static bool InkOnEdge(Label label, Rectangle inner)
    {
        if (inner.Width <= 0 || inner.Height <= 0) return false;
        using var bitmap = new Bitmap(label.Width, label.Height);
        label.DrawToBitmap(bitmap, new Rectangle(Point.Empty, label.Size));
        foreach (int y in (int[])[inner.Top, inner.Bottom - 1])
            for (int x = inner.Left; x < inner.Right; x++)
            {
                Color pixel = bitmap.GetPixel(x, y), back = label.BackColor;
                if (Math.Abs(pixel.R - back.R) + Math.Abs(pixel.G - back.G) + Math.Abs(pixel.B - back.B) > 48) return true;
            }
        return false;
    }

    /// <summary>Checks borderless chrome, mono type, and dark backgrounds on every visible control.</summary>
    private static void CheckDarkWindow(Form form)
    {
        Check(form.FormBorderStyle == FormBorderStyle.None, "window has no Windows nonclient chrome");
        Check(form.Font.Name is "Cascadia Mono" or "Consolas", "window uses an installed mono face");
        var close = Descendants(form).OfType<Button>().Single(b => b.AccessibleName == "Close");
        Check(close.Text == DarkUi.CloseIcon && close.Font.Name is "Segoe Fluent Icons" or "Segoe MDL2 Assets" &&
            close.AccessibilityObject.Name == "Close" && close.Padding == Padding.Empty,
            "Close uses the proper Segoe icon glyph with a readable accessible name and a centered hit target");
        Check(Math.Abs(close.Font.Size - DarkUi.MetaPt) < 0.01f &&
            close.Size == new Size(DarkUi.Scale(32, form.DeviceDpi), DarkUi.Scale(32, form.DeviceDpi)),
            "title icons match the app-title text size and keep their full-size click targets");
        Check(Descendants(form).All(c => c.BackColor.GetBrightness() < 0.3f), "all child controls remain fully dark");
        int grid = (int)Math.Round(DarkUi.Grid * form.DeviceDpi / 96.0);
        Check(form.Padding.Left == 3 * grid && form.Padding.Top == 6 * grid, "shell and content use one DPI-scaled eight-point grid");
        ButtonBase[] clippedActions = Descendants(form).OfType<ButtonBase>().Where(b => b.Text.Length > 2 &&
            b.ClientSize.Width < TextRenderer.MeasureText(b.Text.Replace("&", ""), b.Font).Width + b.Padding.Horizontal).ToArray();
        Check(clippedActions.Length == 0,
            $"action labels are fully visible after DPI scaling ({string.Join("; ", clippedActions.Select(b => $"{b.AccessibleName}: {b.ClientSize.Width}px wide, text needs {TextRenderer.MeasureText(b.Text.Replace("&", ""), b.Font).Width + b.Padding.Horizontal}px"))})");
        Check(Descendants(form).OfType<Button>().Where(b => !DarkUi.IsIconFont(b.Font) && b is not TerminalButton).All(b => b.FlatAppearance.BorderSize > 0),
            "every text action except the bracketed terminal command is an outlined button, distinct from underlined tabs");
        foreach (Button first in Descendants(form).OfType<FlowLayoutPanel>().Select(p => p.Controls.OfType<Button>().FirstOrDefault()).OfType<Button>().Where(b => b.Visible))
            Check(form.PointToClient(first.PointToScreen(Point.Empty)).X == form.Padding.Left,
                $"action rows start exactly on the content edge ({first.Text} at {form.PointToClient(first.PointToScreen(Point.Empty)).X})");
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
        var hungProbe = (HungWindowProbe)RuntimeHelpers.GetUninitializedObject(typeof(HungWindowProbe));
        Set(hungProbe, "_current", Array.Empty<HungWindow>());
        Set(tray, "_hungProbe", hungProbe);
        Set(tray, "_appFreezeProbe", RuntimeHelpers.GetUninitializedObject(typeof(AppFreezeProbe)));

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
            Check(!Pending(tray) && firstViewer is { Visible: true } && (string)Get(tray, "_captureStatus")! == "",
                "saved marked incident opens viewer without a redundant success label");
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
            Check(flyout.Visible && ((IncidentHistoryView)Get(flyout, "_history")!).Visible,
                "tray history route uses the existing flyout instead of a separate window");
            flyout.Close();
            Check(!flyout.IsDisposed && !flyout.Visible, "closing history dismisses the reusable tray popup");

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

            output.SetLength(0);
            Invoke(tray, "ClearIncidents");
            var incidents = (LinkedList<ServiceMessage>)Get(tray, "_incidents")!;
            Check(System.Text.Encoding.UTF8.GetString(output.ToArray()).Trim() == "clear" && incidents.Count > 0,
                "Clear sends the clear command and keeps history until the collector confirms");
            Invoke(tray, "OnMessage", ServiceConnection.Parse("{\"type\":\"cleared\"}")!);
            Check(incidents.Count == 0 && Viewer(tray) is null && !(bool)Get(tray, "_clearPending")! && (string)Get(tray, "_captureStatus")! == "Incidents cleared",
                "the collector's confirmation empties history and closes the report whose files were deleted");
            Invoke(tray, "ClearIncidents");
            Invoke(tray, "OnConnectedChanged", false);
            Check((string)Get(tray, "_captureStatus")! == "Clear interrupted / try again", "a disconnect before confirmation reports an interrupted clear");
            Set(connection, "_writer", null);
            Invoke(tray, "ClearIncidents");
            Check((string)Get(tray, "_captureStatus")! == "Clear failed / collector offline" && !(bool)Get(tray, "_clearPending")!, "an offline clear fails visibly");
            Set(connection, "_writer", writer);
            Invoke(tray, "OnConnectedChanged", true);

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

    /// <summary>Supplies a deterministic power-mode result without changing the test machine's settings.</summary>
    private sealed class FakePowerModeController(PowerModeSwitchResult result, Task<PowerModeSwitchResult>? pending = null) : IPowerModeController
    {
        public int SwitchCalls { get; private set; }
        public int OpenSettingsCalls { get; private set; }
        public bool BestPerformanceConfigured { get; set; }

        /// <summary>Returns the saved setting independently of the effective mode in a sample.</summary>
        public bool IsBestPerformanceConfigured() => BestPerformanceConfigured;

        /// <summary>Returns the configured result for UI state checks.</summary>
        public Task<PowerModeSwitchResult> SetBestPerformanceAsync()
        {
            SwitchCalls++;
            return pending ?? Task.FromResult(result);
        }

        /// <summary>Records the Settings fallback action.</summary>
        public void OpenSettings() => OpenSettingsCalls++;
    }

    /// <summary>Reads whether the tray is awaiting a marked incident.</summary>
    private static bool Pending(TrayContext tray) => (bool)Get(tray, "_capturePending")!;

    /// <summary>Reads the current viewer without introducing test-only production APIs.</summary>
    private static Form? Viewer(TrayContext tray) => (Form?)Get(tray, "_timeline");

    /// <summary>Reads a private instance field.</summary>
    private static object? Get(object target, string name) => Field(target, name).GetValue(target);

    /// <summary>Initializes a private field in a fixture that skips external side effects.</summary>
    private static void Set(object target, string name, object? value) => Field(target, name).SetValue(target, value);

    /// <summary>Finds a private field on the target's type or the base type that declares it, such as the shared row list.</summary>
    private static FieldInfo Field(object target, string name)
    {
        for (Type? type = target.GetType(); type is not null; type = type.BaseType)
            if (type.GetField(name, PrivateInstance) is { } field) return field;
        throw new MissingFieldException(target.GetType().Name, name);
    }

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
