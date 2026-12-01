namespace Hotspot.Tray;

/// <summary>Entry point. Exit code 0 means "user closed the tray"; anything else asks the service to relaunch it.</summary>
internal static class Program
{
    private const int ExitUserClosed = 0;
    private const int ExitCrashed = 1;
    private const string SingleInstanceMutex = @"Local\HotspotTray";

    /// <summary>Runs the tray on an STA thread; a second instance in the same session exits immediately.</summary>
    [STAThread]
    private static int Main()
    {
        Velopack.VelopackApp.Build()
            .OnBeforeUninstallFastCallback(_ => Autostart.RemoveIfOwned())
            .Run();
        using var mutex = new Mutex(true, SingleInstanceMutex, out bool owned);
        if (!owned) return ExitUserClosed;
        TrayLog.Write($"tray started (pid {Environment.ProcessId})");
        Microsoft.Win32.SystemEvents.SessionEnding += (_, e) => TrayLog.Write($"Windows session ending ({e.Reason})");

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Crash(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Crash(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { TrayLog.Write($"unobserved task exception: {e.Exception}"); e.SetObserved(); };

        ApplicationConfiguration.Initialize();
        using var updater = new AppUpdater();
        using var context = new TrayContext(updater);
        Application.Run(context);
        TrayLog.Write("tray exited");
        return ExitUserClosed;
    }

    /// <summary>Logs a fatal exception and exits non-zero so the service restarts the tray with backoff.</summary>
    private static void Crash(Exception? exception)
    {
        TrayLog.Write($"fatal: {exception}");
        Environment.Exit(ExitCrashed);
    }
}

/// <summary>Tiny append-only log at %LOCALAPPDATA%\Hotspot\tray.log, rotated to tray.log.1 when it grows too large.</summary>
internal static class TrayLog
{
    private const long MaxBytes = 1024 * 1024;
    private static readonly object Gate = new();

    /// <summary>Resolved like the per-user collector's data folder (%LOCALAPPDATA%\Hotspot), so both logs sit together
    /// and a process given another LOCALAPPDATA, such as the test run, logs there instead of the user's real log.</summary>
    private static string Directory => Path.Combine(
        Environment.GetEnvironmentVariable("LOCALAPPDATA") is { Length: > 0 } local ? local
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hotspot");

    /// <summary>The current log file.</summary>
    public static string FilePath => Path.Combine(Directory, "tray.log");

    /// <summary>Appends a timestamped line. Never throws: logging must not be a failure source.</summary>
    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                string path = FilePath;
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var info = new FileInfo(path);
                if (info.Exists && info.Length > MaxBytes) File.Move(path, path + ".1", overwrite: true);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch (Exception)
        {
            // Best effort only.
        }
    }
}
