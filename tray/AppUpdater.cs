using System.Text.Json;
using Velopack;
using Velopack.Exceptions;
using Velopack.Sources;

namespace Hotspot.Tray;

/// <summary>What the tray should tell the user after a manual update check.</summary>
internal readonly record struct UpdateCheckResult(string Message, bool Failed = false);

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

    private readonly UpdateManager _manager;
    private readonly object _gate = new();
    private readonly System.Threading.Timer? _timer;
    private Task<UpdateCheckResult>? _check;

    /// <summary>Only copies managed by Velopack can download and apply updates.</summary>
    public bool CanCheck => _manager.IsInstalled;

    /// <summary>Schedules update checks when this copy was installed by the Hotspot installer.</summary>
    public AppUpdater(UpdateManager? manager = null)
    {
        _manager = manager ?? new UpdateManager(new GithubSource(RepositoryUrl, null, false));
        if (!CanCheck) return;
        _timer = new System.Threading.Timer(_ => _ = CheckAsync(), null, FirstCheckDelay, CheckInterval);
    }

    /// <summary>Checks and downloads once, sharing any check already started by the timer or the menu.</summary>
    public Task<UpdateCheckResult> CheckAsync()
    {
        lock (_gate)
        {
            if (_check is { IsCompleted: false }) return _check;
            return _check = Task.Run(CheckCoreAsync);
        }
    }

    /// <summary>Checks GitHub and stages a newer version without interrupting monitoring.</summary>
    private async Task<UpdateCheckResult> CheckCoreAsync()
    {
        try
        {
            UpdateInfo? update = await _manager.CheckForUpdatesAsync().ConfigureAwait(false);
            if (update is null)
            {
                TrayLog.Write($"update check: {_manager.CurrentVersion} is the latest release");
                return new($"Hotspot {_manager.CurrentVersion} is up to date.");
            }
            var version = update.TargetFullRelease.Version;
            if (_manager.UpdatePendingRestart?.Version != version)
            {
                await _manager.DownloadUpdatesAsync(update).ConfigureAwait(false);
                TrayLog.Write($"update {version} downloaded; installs when Hotspot next starts");
            }
            return new($"Hotspot {version} is ready. It will install the next time Hotspot starts.");
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException
            or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException or FormatException
            or AcquireLockFailedException or ChecksumFailedException or NotInstalledException)
        {
            TrayLog.Write($"update check failed: {e}");
            return new("Couldn't check for or download updates. Try again later.", Failed: true);
        }
    }

    /// <summary>Stops further checks.</summary>
    public void Dispose() => _timer?.Dispose();
}
