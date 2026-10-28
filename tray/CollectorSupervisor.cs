using System.Diagnostics;

namespace Hotspot.Tray;

/// <summary>
/// Starts the per-user collector (<c>hotspotd.exe user</c>, no admin needed) when the tray cannot
/// reach any collector. Together with the collector relaunching a crashed tray, each process keeps
/// the other alive. Thread-safe; attempts back off so a broken collector is not restarted in a loop.
/// </summary>
internal sealed class CollectorSupervisor
{
    private const string CollectorName = "hotspotd";
    private const string CollectorArguments = "user";
    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private readonly string _path = Path.Combine(AppContext.BaseDirectory, CollectorName + ".exe");
    private DateTime _nextAttempt = DateTime.MinValue;
    private TimeSpan _backoff = MinBackoff;
    private bool _reportedMissing;

    /// <summary>Called while disconnected: launches the collector unless one is running or we are backing off.</summary>
    public void EnsureRunning()
    {
        lock (_gate)
        {
            DateTime now = DateTime.UtcNow;
            if (now < _nextAttempt || CollectorProcessExists()) return;
            if (!File.Exists(_path))
            {
                if (!_reportedMissing) TrayLog.Write($"collector not found: {_path}");
                _reportedMissing = true;
                return;
            }

            _nextAttempt = now + _backoff;
            _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, MaxBackoff.Ticks));
            try
            {
                var start = new ProcessStartInfo(_path, CollectorArguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = AppContext.BaseDirectory,
                };
                using Process? process = Process.Start(start);
                TrayLog.Write($"started collector (pid {process?.Id})");
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                TrayLog.Write($"collector start failed: {e.Message}");
            }
        }
    }

    /// <summary>Called once connected: the next outage starts with a short backoff again.</summary>
    public void OnConnected()
    {
        lock (_gate)
        {
            _backoff = MinBackoff;
            _nextAttempt = DateTime.MinValue;
        }
    }

    /// <summary>
    /// Any hotspotd (the per-user collector still starting up, or the admin-installed service)
    /// means we should wait for the pipe rather than start another.
    /// </summary>
    private static bool CollectorProcessExists()
    {
        Process[] found = Process.GetProcessesByName(CollectorName);
        foreach (Process p in found) p.Dispose();
        return found.Length > 0;
    }
}
