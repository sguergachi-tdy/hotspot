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
        using var mutex = new Mutex(true, SingleInstanceMutex, out bool owned);
        if (!owned) return ExitUserClosed;
        TrayLog.Write($"tray started (pid {Environment.ProcessId})");
        Microsoft.Win32.SystemEvents.SessionEnding += (_, e) => TrayLog.Write($"Windows session ending ({e.Reason})");

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Crash(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Crash(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { TrayLog.Write($"unobserved task exception: {e.Exception}"); e.SetObserved(); };

        ApplicationConfiguration.Initialize();
        using var context = new TrayContext();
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
    private static readonly string Directory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hotspot");
    private static readonly string FilePath = Path.Combine(Directory, "tray.log");

    /// <summary>Appends a timestamped line. Never throws: logging must not be a failure source.</summary>
    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                System.IO.Directory.CreateDirectory(Directory);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > MaxBytes) File.Move(FilePath, FilePath + ".1", overwrite: true);
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch (Exception)
        {
            // Best effort only.
        }
    }
}
