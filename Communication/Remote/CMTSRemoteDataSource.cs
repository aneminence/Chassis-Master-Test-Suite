using System.IO;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Chassis_Master_Test_Suite.Core;

namespace Chassis_Master_Test_Suite.Communication.Remote;

/// <summary>
/// CMTS remote Android data source (protocol v0.1).
/// WebSocket client: hello → subscribe → samples into <see cref="DataBus"/>.
/// Does not modify GSpot protocol or parsers.
/// </summary>
public sealed class CMTSRemoteDataSource : IDataSource
{
    private readonly DataBus _dataBus;
    private readonly CMTSRemoteOptions _options;

    private long _received;
    private long _valid;
    private long _lost;
    private long _outOfOrder;
    private long? _lastSeq;
    private static long _distanceSegmentSequence;
    private long _distanceSegment;
    private long? _distanceHighWater;
    private bool _startsNewDistanceSegment;
    private bool _firstAfterConnect;

    private DataSourceState _state = DataSourceState.Disconnected;
    private int _started;
    private int _disposed;

    private CancellationTokenSource? _loopCts;
    private Task? _runTask;

    private readonly object _sendGate = new();
    private ClientWebSocket? _ws;
    private string? _deviceId;
    private CMTSDiscoveredDevice? _resolvedEndpoint;
    private string? _deviceLabel;
    private string _recordState = "IDLE";
    private string? _lastError;

    private readonly object _statusGate = new();
    private CMTSRemoteParser.DeviceStatus? _lastDeviceStatus;
    private readonly object _seenChannelsGate = new();
    private readonly HashSet<string> _seenChannelIds = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, TaskCompletionSource<CMTSRemoteParser.Envelope>> _pending =
        new(StringComparer.Ordinal);

    public CMTSRemoteDataSource(DataBus dataBus, CMTSRemoteOptions options)
    {
        _dataBus = dataBus ?? throw new ArgumentNullException(nameof(dataBus));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public string Name => "CMTS-Remote";

    public DataSourceState State => _state;

    public DataSourceStats Stats => new(
        Interlocked.Read(ref _received),
        Interlocked.Read(ref _valid),
        Interlocked.Read(ref _lost),
        Interlocked.Read(ref _outOfOrder));

    public event EventHandler<DataSourceState>? StateChanged;

    public event EventHandler<string>? RecordStateChanged;

    /// <summary>
    /// Android explicit zero/tare (<c>stream.reset</c> / <c>device.zero</c>).
    /// UI must clear live curve buffers — later ~0 samples alone are not enough.
    /// </summary>
    public event EventHandler? LiveCurveResetRequested;

    public string? LastError => _lastError;

    public string? DeviceId => _deviceId;

    public string? DeviceLabel => _deviceLabel;

    public string RecordState => _recordState;

    public string Endpoint => _resolvedEndpoint is { } endpoint
        ? new UriBuilder("ws", endpoint.Host, endpoint.Port, endpoint.Path).Uri.ToString()
        : _options.BuildWebSocketUrl();

    public CMTSRemoteOptions Options => _options;

    /// <summary>
    /// Channel ids observed on stream.sample / device.status so far.
    /// Used to re-apply Available after UI SetLiveCore (connect race).
    /// </summary>
    public IReadOnlyList<string> SnapshotSeenChannelIds()
    {
        lock (_seenChannelsGate)
        {
            return _seenChannelIds
                .Where(CMTSRemoteParser.IsCurvesAvailableKey)
                .ToArray();
        }
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
            return Task.CompletedTask;

        _loopCts = new CancellationTokenSource();
        var token = _loopCts.Token;
        SetState(DataSourceState.Connecting);
        _runTask = Task.Run(() => RunLoopAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        var cts = _loopCts;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { /* ignore */ }
        }

        var runTask = _runTask;
        if (runTask is not null)
        {
            try { await runTask.ConfigureAwait(false); } catch { /* ignore */ }
        }

        Dispose();
    }

    public Task<CMTSRemoteParser.RecordStatus> StartRecordingAsync(
        CancellationToken cancellationToken = default) =>
        SendRecordCommandAsync("record.start", cancellationToken);

    public Task<CMTSRemoteParser.RecordStatus> StopRecordingAsync(
        CancellationToken cancellationToken = default) =>
        SendRecordCommandAsync("record.stop", cancellationToken);

    private async Task<CMTSRemoteParser.RecordStatus> SendRecordCommandAsync(
        string type,
        CancellationToken cancellationToken)
    {
        if (_state != DataSourceState.Connected || _ws is null)
        {
            throw new InvalidOperationException("Not connected to remote device.");
        }

        var requestId = Guid.NewGuid().ToString("N");
        var payload = new Dictionary<string, object?>
        {
            ["mode"] = "manual",
            ["requestId"] = requestId
        };

        var json = CMTSRemoteParser.BuildEnvelopeJson(
            type,
            requestId,
            payload,
            _deviceId);

        var tcs = new TaskCompletionSource<CMTSRemoteParser.Envelope>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[requestId] = tcs;

        try
        {
            await SendTextAsync(json, cancellationToken).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_options.CommandTimeoutMs);
            await using var reg = timeoutCts.Token.Register(
                () => tcs.TrySetCanceled(timeoutCts.Token));

            var env = await tcs.Task.ConfigureAwait(false);
            var status = CMTSRemoteParser.ParseRecordStatus(env.Payload);
            UpdateRecordState(status.State);
            return status;
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        var delayMs = _options.InitialReconnectDelayMs;
        var attempt = 0;

        while (!ct.IsCancellationRequested && _disposed == 0)
        {
            try
            {
                SetState(attempt == 0
                    ? DataSourceState.Connecting
                    : DataSourceState.Reconnecting);

                await ConnectSessionAsync(ct).ConfigureAwait(false);
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (UnauthorizedAccessException ex)
            {
                _lastError = ex.Message;
                FailPending(ex);
                break;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested || _disposed != 0)
                    break;

                if (_state == DataSourceState.Connected) delayMs = _options.InitialReconnectDelayMs;
                _lastError = ex.Message;
                FailPending(ex);
                SetState(DataSourceState.Reconnecting);
                attempt++;

                try
                {
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                delayMs = Math.Min(delayMs * 2, _options.MaxReconnectDelayMs);
            }
            finally
            {
                await CloseSocketAsync().ConfigureAwait(false);
            }
        }

        FailPending(new OperationCanceledException("Remote session ended."));

        if (_disposed != 0 || ct.IsCancellationRequested)
            SetState(DataSourceState.Disconnected);
        else
            SetState(DataSourceState.Faulted);

        Interlocked.Exchange(ref _started, 0);
    }

    private async Task ConnectSessionAsync(CancellationToken ct)
    {
        var expectedId = _options.ExpectedDeviceId ?? _deviceId;
        if (expectedId is not null && _state == DataSourceState.Reconnecting)
        {
            var found = await CMTSLanDiscovery.SearchAsync(new[] { _options.Host }, ct).ConfigureAwait(false);
            _resolvedEndpoint = found.FirstOrDefault(d => d.DeviceId == expectedId);
        }
        var url = _resolvedEndpoint is { } endpoint
            ? new UriBuilder("ws", endpoint.Host, endpoint.Port, endpoint.Path).Uri.ToString()
            : _options.BuildWebSocketUrl();
        var ws = new ClientWebSocket();
        _ws = ws;

        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectTimeout.CancelAfter(_options.CommandTimeoutMs);
        await ws.ConnectAsync(new Uri(url), connectTimeout.Token).ConfigureAwait(false);

        var helloId = Guid.NewGuid().ToString("N");
        var helloPayload = new Dictionary<string, object?>
        {
            ["client"] = "cmts-win",
            ["clientVer"] = _options.ClientVer,
            ["token"] = _options.Token ?? "",
            ["protoMin"] = CMTSRemoteParser.ProtocolVersion,
            ["protoMax"] = CMTSRemoteParser.ProtocolVersion
        };

        var helloJson = CMTSRemoteParser.BuildEnvelopeJson(
            "device.hello",
            helloId,
            helloPayload);

        var helloTcs = new TaskCompletionSource<CMTSRemoteParser.Envelope>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[helloId] = helloTcs;

        try
        {
            await SendTextAsync(helloJson, ct).ConfigureAwait(false);

            // Read until hello ack (control before subscribe).
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_options.CommandTimeoutMs);
            var helloCt = timeoutCts.Token;

            CMTSRemoteParser.Envelope helloEnv;
            try
            {
                while (!helloTcs.Task.IsCompleted)
                {
                    helloCt.ThrowIfCancellationRequested();
                    var msg = await ReceiveOneMessageAsync(helloCt).ConfigureAwait(false);
                    if (msg is null)
                    {
                        throw new IOException(
                            "Remote WebSocket closed during device.hello.");
                    }

                    HandleIncoming(msg);
                }

                helloEnv = await helloTcs.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException(
                    "device.hello timed out — is Android WS listening on " + url + "?");
            }
            var ack = CMTSRemoteParser.ParseHelloAck(helloEnv);
            if (!ack.Ok)
            {
                var code = ack.ErrorCode ?? "auth_failed";
                throw new UnauthorizedAccessException(
                    $"device.hello failed: {code}; please pair again.");
            }

            var actualId = ack.DeviceId ?? helloEnv.DeviceId;
            if (expectedId is not null && actualId != expectedId)
                throw new UnauthorizedAccessException("Remote device identity changed; please select and pair again.");
            _deviceId = actualId;
            _deviceLabel = ack.DeviceLabel;
            if (!string.IsNullOrWhiteSpace(ack.RecordState))
                UpdateRecordState(ack.RecordState!);

            _lastError = null;
            BeginSequenceWindow();
            SetState(DataSourceState.Connected);

            var subId = Guid.NewGuid().ToString("N");
            var subPayload = new Dictionary<string, object?>
            {
                ["channels"] = new[] { "core" },
                ["maxHz"] = _options.MaxHz
            };
            var subJson = CMTSRemoteParser.BuildEnvelopeJson(
                "stream.subscribe",
                subId,
                subPayload,
                _deviceId);
            await SendTextAsync(subJson, ct).ConfigureAwait(false);

            BeginDistanceSegment();
            await ReceiveLoopAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(helloId, out _);
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested &&
               _ws is { State: WebSocketState.Open })
        {
            var msg = await ReceiveOneMessageAsync(ct).ConfigureAwait(false);
            if (msg is null)
            {
                throw new IOException("Remote WebSocket closed.");
            }

            HandleIncoming(msg);
        }

        if (!ct.IsCancellationRequested)
            throw new IOException("Remote WebSocket disconnected.");
    }

    private async Task<string?> ReceiveOneMessageAsync(CancellationToken ct)
    {
        var ws = _ws;
        if (ws is null)
            return null;

        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();

        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                try
                {
                    await ws.CloseAsync(
                            WebSocketCloseStatus.NormalClosure,
                            "closed",
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // ignore
                }

                return null;
            }

            message.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
    }

    internal void HandleIncoming(string json)
    {
        Interlocked.Increment(ref _received);

        if (!CMTSRemoteParser.TryParseEnvelope(json, out var env) || env is null)
            return;

        // Complete pending control requests first (control priority).
        if (!string.IsNullOrWhiteSpace(env.Id) &&
            _pending.TryRemove(env.Id!, out var tcs))
        {
            tcs.TrySetResult(env);
        }

        switch (env.Type)
        {
            case "device.hello":
                // Already handled via pending if id matches; ignore stray.
                break;

            case "stream.sample":
                HandleSample(env);
                break;

            case "record.status":
                HandleRecordStatus(env);
                break;

            case "device.status":
                HandleDeviceStatus(env);
                break;

            case CMTSRemoteParser.MessageTypeStreamReset:
            case CMTSRemoteParser.MessageTypeDeviceZero:
                HandleStreamReset(env);
                break;
        }
    }

    /// <summary>
    /// Android <c>stream.reset</c> (d30e8d8): reason mount_zero / mount_zero_clear.
    /// Wire samples stay RAW — always clear live plot buffers; do not wait for ~0 values.
    /// </summary>
    private void HandleStreamReset(CMTSRemoteParser.Envelope env)
    {
        var info = CMTSRemoteParser.ParseStreamReset(env.Payload);
        // nextSeq is informational (Android continues process-level seq); do not rewind _lastSeq.
        _ = info;
        BeginDistanceSegment();
        LiveCurveResetRequested?.Invoke(this, EventArgs.Empty);
    }

    private void BeginDistanceSegment()
    {
        _distanceSegment = Interlocked.Increment(ref _distanceSegmentSequence);
        _distanceHighWater = null;
        _startsNewDistanceSegment = true;
    }

    private void HandleSample(CMTSRemoteParser.Envelope env)
    {
        var mapped = CMTSRemoteParser.TryMapSample(env, _deviceId, _startsNewDistanceSegment, _distanceSegment);
        if (mapped.Sample is null)
            return;

        mapped.Sample.NetworkGapBefore = TrackSequence(mapped.Seq);
        Interlocked.Increment(ref _valid);

        if (!string.IsNullOrWhiteSpace(mapped.Sample.VehicleId))
            _deviceId = mapped.Sample.VehicleId;
        if (!string.IsNullOrWhiteSpace(mapped.Sample.VehicleLabel))
            _deviceLabel = mapped.Sample.VehicleLabel;

        // Ride slow status fields (sats…) on the live sample Channels dict.
        // TryMapSample always supplies a mutable Dictionary under IReadOnlyDictionary.
        CMTSRemoteParser.DeviceStatus? status;
        lock (_statusGate)
            status = _lastDeviceStatus;

        if (status is not null &&
            mapped.Sample.Channels is Dictionary<string, double> dict)
        {
            CMTSRemoteParser.MergeStatusChannels(dict, status);
        }

        RegisterSeenChannels(mapped.Sample.Channels.Keys);

        var distanceMode = SampleEnricher.RemoteDistanceMode(mapped.Sample);
        // Carry an observed invalid span into the next valid generation even
        // when every invalid frame is evicted from the consumer queue.
        if (distanceMode == SampleEnricher.RemoteDistanceInvalidObservation && !_startsNewDistanceSegment)
            BeginDistanceSegment();
        else if (distanceMode != SampleEnricher.RemoteDistanceInvalidObservation)
        {
            // Recording runs before display enrichment. Mark every late row without
            // resetting the segment, so a second late row cannot restart integration.
            if (mapped.Sample.Timestamp < _distanceHighWater)
            {
                if (mapped.Sample.Channels is Dictionary<string, double> channels)
                    channels[SampleEnricher.RemoteDistanceColumn] = SampleEnricher.RemoteDistanceInvalidObservation;
            }
            else
                _distanceHighWater = mapped.Sample.Timestamp;
        }

        if (_dataBus.TryPublish(mapped.Sample) && distanceMode == SampleEnricher.RemoteDistanceNewSegment)
            _startsNewDistanceSegment = false;
    }

    private void HandleDeviceStatus(CMTSRemoteParser.Envelope env)
    {
        if (env.Payload.ValueKind != JsonValueKind.Object)
        {
            if (!string.IsNullOrWhiteSpace(env.DeviceId))
                _deviceId = env.DeviceId;
            return;
        }

        var status = CMTSRemoteParser.ParseDeviceStatus(env.Payload);
        if (!string.IsNullOrWhiteSpace(status.RecordState))
            UpdateRecordState(status.RecordState!);

        lock (_statusGate)
            _lastDeviceStatus = status;

        RegisterSeenChannels(status.Channels.Keys);

        if (!string.IsNullOrWhiteSpace(env.DeviceId))
            _deviceId = env.DeviceId;
    }

    private void RegisterSeenChannels(IEnumerable<string>? keys)
    {
        if (keys is null)
            return;

        // Remember vehicle-facing keys only (phone.* / sats stay off Curves Available
        // even if Android still sends them). EnterLiveSourceMode re-merges Snapshot.
        var candidates = new List<string>();
        lock (_seenChannelsGate)
        {
            foreach (var key in keys)
            {
                if (!CMTSRemoteParser.IsCurvesAvailableKey(key))
                    continue;
                _seenChannelIds.Add(key);
                candidates.Add(key);
            }
        }

        List<string>? toMerge = null;
        foreach (var key in candidates)
        {
            if (!ChannelRegistry.Instance.IsAvailable(key))
                (toMerge ??= new List<string>()).Add(key);
        }

        if (toMerge is { Count: > 0 })
            ChannelRegistry.Instance.MergeRemoteKeys(toMerge);
    }

    private void HandleRecordStatus(CMTSRemoteParser.Envelope env)
    {
        var status = CMTSRemoteParser.ParseRecordStatus(env.Payload);
        UpdateRecordState(status.State);

        if (!string.IsNullOrWhiteSpace(env.Id) &&
            _pending.TryGetValue(env.Id!, out var tcs))
        {
            // Idempotent status may arrive without removing if already completed.
            tcs.TrySetResult(env);
        }
    }

    // The handshake validates the device identity. A forward sequence
    // continues the previous stream, a rollback starts a new baseline.
    internal void BeginSequenceWindow() => _firstAfterConnect = true;

    private long TrackSequence(ulong seq)
    {
        // The parser stores the wire sequence's bits in signed VehicleSample.Sequence.
        // Compare as unsigned instead of overflowing signed +1 at the boundary.
        ulong? high = unchecked((ulong?)_lastSeq);
        if (_firstAfterConnect && high.HasValue && seq < high.Value) high = null;
        _firstAfterConnect = false;
        var gap = RecordingGap.Observe(ref high, seq, out var late);
        _lastSeq = unchecked((long?)high);
        if (gap > 0)
            Interlocked.Exchange(ref _lost, RecordingGap.Add(Interlocked.Read(ref _lost), gap));
        if (late)
            Interlocked.Increment(ref _outOfOrder);
        return gap;
    }

    private void UpdateRecordState(string state)
    {
        if (string.Equals(_recordState, state, StringComparison.Ordinal))
            return;

        _recordState = state;
        RecordStateChanged?.Invoke(this, state);
    }

    private async Task SendTextAsync(string json, CancellationToken ct)
    {
        var ws = _ws;
        if (ws is null || ws.State != WebSocketState.Open)
            throw new InvalidOperationException("WebSocket is not open.");

        var bytes = Encoding.UTF8.GetBytes(json);
        // Serialize sends — control frames must not race sample ACKs.
        var lockTaken = false;
        try
        {
            Monitor.Enter(_sendGate, ref lockTaken);
            await ws.SendAsync(
                    bytes,
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    ct)
                .ConfigureAwait(false);
        }
        finally
        {
            if (lockTaken)
                Monitor.Exit(_sendGate);
        }
    }

    private async Task CloseSocketAsync()
    {
        var ws = Interlocked.Exchange(ref _ws, null);
        if (ws is null)
            return;

        try
        {
            if (ws.State == WebSocketState.Open)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await ws.CloseAsync(
                        WebSocketCloseStatus.NormalClosure,
                        "bye",
                        cts.Token)
                    .ConfigureAwait(false);
            }
        }
        catch
        {
            // ignore
        }
        finally
        {
            try { ws.Dispose(); } catch { /* ignore */ }
        }
    }

    private void FailPending(Exception ex)
    {
        foreach (var kv in _pending)
        {
            if (_pending.TryRemove(kv.Key, out var tcs))
                tcs.TrySetException(ex);
        }
    }

    private void SetState(DataSourceState state)
    {
        if (_state == state)
            return;
        _state = state;
        StateChanged?.Invoke(this, state);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _loopCts?.Cancel(); } catch { /* ignore */ }
        try { _loopCts?.Dispose(); } catch { /* ignore */ }
        _loopCts = null;

        try
        {
            _ws?.Dispose();
        }
        catch
        {
            // ignore
        }

        _ws = null;

        if (_state is DataSourceState.Connected
            or DataSourceState.Connecting
            or DataSourceState.Reconnecting)
        {
            SetState(DataSourceState.Disconnected);
        }

        Interlocked.Exchange(ref _started, 0);
    }
}
