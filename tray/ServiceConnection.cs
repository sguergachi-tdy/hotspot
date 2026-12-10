using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Hotspot.Tray;

/// <summary>A desktop freeze measured by the tray and saved by the collector.</summary>
internal sealed record FreezeObservation(string Kind, long Start, long End, string App, string Evidence)
{
    /// <summary>Frames a bounded, single-line report without including window titles.</summary>
    public string BuildCommand()
    {
        string name = string.Concat(App.EnumerateRunes().Take(40)
            .Select(rune => Rune.IsControl(rune) ? "_" : rune.ToString()));
        return FormattableString.Invariant($"freeze {Kind} {Start} {End} {name}\t{Evidence}");
    }
}

/// <summary>
/// Keeps a connection to the service pipe forever: reads one JSON message per line, posts each to
/// the UI thread, and reconnects with capped backoff whenever the pipe breaks.
/// </summary>
internal sealed class ServiceConnection : IDisposable
{
    private const string PipeName = "Hotspot";
    private const int ConnectTimeoutMs = 2000;
    private const int MinBackoffMs = 1000;
    private const int MaxBackoffMs = 10000;
    private const int MaxLineChars = 1024 * 1024;
    private const int MaxQueuedFreezes = 50;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly SynchronizationContext _ui;
    private readonly Action<ServiceMessage> _onMessage;
    private readonly Action<bool> _onConnectedChanged;
    private readonly Action _whileDisconnected;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _writeGate = new();
    private readonly Channel<FreezeObservation> _freezes;
    private int _droppedFreezes;
    private StreamWriter? _writer;

    /// <summary>
    /// Starts the background loop. <paramref name="onMessage"/> and <paramref name="onConnectedChanged"/>
    /// run on <paramref name="ui"/>; <paramref name="whileDisconnected"/> runs on the background thread
    /// after each failed attempt (used to start the collector).
    /// </summary>
    public ServiceConnection(SynchronizationContext ui, Action<ServiceMessage> onMessage, Action<bool> onConnectedChanged,
        Action whileDisconnected)
    {
        _ui = ui;
        _onMessage = onMessage;
        _onConnectedChanged = onConnectedChanged;
        _whileDisconnected = whileDisconnected;
        _freezes = Channel.CreateBounded<FreezeObservation>(
            new BoundedChannelOptions(MaxQueuedFreezes) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest },
            _ => Interlocked.Increment(ref _droppedFreezes));
        _ = Task.Run(RunAsync);
        _ = Task.Run(SendFreezesAsync);
    }

    /// <summary>Sends a command line; returns false and logs if disconnected or the write fails.</summary>
    public bool Send(string command) => SendCommand(command, logDisconnect: true);

    /// <summary>Queues a report without doing pipe or disk I/O on a detector thread.</summary>
    public void QueueFreeze(FreezeObservation observation) => _freezes.Writer.TryWrite(observation);

    /// <summary>Sends queued reports on a separate worker and holds them across a collector reconnect.</summary>
    private async Task SendFreezesAsync()
    {
        try
        {
            await foreach (FreezeObservation freeze in _freezes.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                string command = freeze.BuildCommand();
                while (!SendCommand(command, logDisconnect: false))
                    await Task.Delay(MinBackoffMs, _stop.Token).ConfigureAwait(false);
                int dropped = Interlocked.Exchange(ref _droppedFreezes, 0);
                if (dropped > 0) TrayLog.Write($"freeze queue full; dropped {dropped} unsent reports");
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // Tray is exiting.
        }
    }

    /// <summary>Serializes writes with the existing capture, mode and clear commands.</summary>
    private bool SendCommand(string command, bool logDisconnect)
    {
        lock (_writeGate)
        {
            try
            {
                if (_writer is null)
                {
                    if (logDisconnect) TrayLog.Write($"command not sent (disconnected): {command}");
                    return false;
                }
                _writer.WriteLine(command);
                return true;
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                TrayLog.Write($"command failed: {command}: {e.Message}");
                return false; // The read loop notices the broken pipe and reconnects.
            }
        }
    }

    /// <summary>Stops the loop and closes the pipe.</summary>
    public void Dispose()
    {
        _stop.Cancel();
        _freezes.Writer.TryComplete();
        lock (_writeGate) _writer = null;
    }

    /// <summary>Connect / read / reconnect loop. Exits only on dispose.</summary>
    private async Task RunAsync()
    {
        int backoffMs = MinBackoffMs;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(ConnectTimeoutMs, _stop.Token).ConfigureAwait(false);
                using var reader = new StreamReader(pipe, new UTF8Encoding(false));
                lock (_writeGate) _writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                _ui.Post(_ => _onConnectedChanged(true), null);
                backoffMs = MinBackoffMs;

                while (await reader.ReadLineAsync(_stop.Token).ConfigureAwait(false) is { } line)
                {
                    if (line.Length > MaxLineChars) continue;
                    ServiceMessage? message = Parse(line);
                    if (message is not null) _ui.Post(_ => _onMessage(message), null);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException or OperationCanceledException)
            {
                // Service not running, restarting, or pipe broke: retry below.
            }
            finally
            {
                lock (_writeGate) _writer = null;
            }

            if (_stop.IsCancellationRequested) return;
            _ui.Post(_ => _onConnectedChanged(false), null);
            _whileDisconnected();
            try
            {
                await Task.Delay(backoffMs, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            backoffMs = Math.Min(backoffMs * 2, MaxBackoffMs);
        }
    }

    /// <summary>Parses one line; malformed input is logged and skipped rather than tearing down the connection.</summary>
    internal static ServiceMessage? Parse(string line)
    {
        try
        {
            ServiceMessage? message = JsonSerializer.Deserialize<ServiceMessage>(line, JsonOptions);
            if (message is { Type: "cleared" }) return message;
            long minimumTime = DateTimeOffset.MinValue.ToUnixTimeMilliseconds();
            long maximumTime = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();
            bool validTime = message is { Type: "sample" } ? message.Time >= minimumTime && message.Time <= maximumTime
                : message is { Type: "incident" } && message.Start >= minimumTime && message.End <= maximumTime && message.End >= message.Start;
            if (!validTime || message is null || message.Findings is null || message.Capture is null ||
                message.TopCpu is null || message.TopHardFaults is null || message.TopIo is null || message.TopMemory is null ||
                message.TopGpu is null || message.GpuEngine is null || message.PowerMode is null || message.WindowsDrive is null ||
                message.Drivers is null || message.Summary is null || message.Timeline is null || message.Freeze is not ("" or "app" or "mouse") ||
                message.Capture.LastFile is null || message.Capture.Mode is null || message.Capture.State is null ||
                message.Findings.Any(f => f is null || f.Category is null || f.Culprit is null || f.Detail is null) ||
                message.TopCpu.Any(p => p is null || p.Name is null) ||
                message.TopHardFaults.Any(p => p is null || p.Name is null) ||
                message.TopIo.Any(p => p is null || p.Name is null) ||
                message.TopMemory.Any(p => p is null || p.Name is null) ||
                message.TopGpu.Any(p => p is null || p.Name is null) ||
                message.Drivers.Any(d => d is null || d.Name is null))
            {
                TrayLog.Write("bad message: unsupported type, invalid timestamp, or missing fields");
                return null;
            }
            return message;
        }
        catch (JsonException e)
        {
            TrayLog.Write($"bad message: {e.Message}");
            return null;
        }
    }
}
