using Velopack;
using Velopack.Sources;

namespace Hotspot.Tray;

/// <summary>
/// Checks the GitHub releases of the public Hotspot repository shortly after start and then periodically, and
/// downloads a newer version in the background. Velopack applies a downloaded update the next time the tray
/// starts, so monitoring is never interrupted mid-session. Does nothing when running outside an installed copy.
/// </summary>
internal sealed class AppUpdater : IDisposable
{
    private const string RepositoryUrl = "https://github.com/sguergachi-tdy/hotspot";
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(4);

    private readonly UpdateManager _manager = new(new GithubSource(RepositoryUrl, null, false));
    private readonly System.Threading.Timer? _timer;
    private int _checking;

    /// <summary>Schedules update checks when this copy was installed by the Hotspot installer.</summary>
    public AppUpdater()
    {
        if (!_manager.IsInstalled) return;
        _timer = new System.Threading.Timer(_ => _ = CheckAsync(), null, FirstCheckDelay, CheckInterval);
    }

    /// <summary>Downloads the newest release if one exists; a network or GitHub failure is logged and retried at the next interval.</summary>
    private async Task CheckAsync()
    {
        if (Interlocked.Exchange(ref _checking, 1) == 1) return;
        try
        {
            UpdateInfo? update = await _manager.CheckForUpdatesAsync().ConfigureAwait(false);
            if (update is null)
            {
                TrayLog.Write($"update check: {_manager.CurrentVersion} is the latest release");
                return;
            }
            string version = update.TargetFullRelease.Version.ToString();
            if (_manager.UpdatePendingRestart?.Version.ToString() == version) return;
            await _manager.DownloadUpdatesAsync(update).ConfigureAwait(false);
            TrayLog.Write($"update {version} downloaded; installs when Hotspot next starts");
        }
        catch (Exception e)
        {
            TrayLog.Write($"update check failed: {e.Message}");
        }
        finally
        {
            Volatile.Write(ref _checking, 0);
        }
    }

    /// <summary>Stops further checks.</summary>
    public void Dispose() => _timer?.Dispose();
}
