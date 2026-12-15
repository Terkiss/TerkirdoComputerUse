using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using TerkirdoComputer.Core;
using TerkirdoComputer.Mcp;
using TerkirdoComputer.Windows;

namespace TerkirdoComputer.Rest;

public readonly record struct TkrfHeader(
    uint Magic,
    byte Version,
    byte Format,
    ushort Flags,
    uint FrameSeq,
    ushort Width,
    ushort Height,
    ulong TimestampQpcUs,
    int OriginX,
    int OriginY);

/// <summary>
/// Pillar 2 (v2.0.0 — WS /ws/control):
/// Real-time full-duplex single-agent WebSocket control &amp; binary frame streaming hub.
/// Enforces CSWSH Origin validation, query-token ban, atomic post-auth Session Takeover (Close 4001 + ReleaseAll),
/// 256 KiB inbound frame cap (Close 1009), single-writer SendAsync serialization, and O(1) FramePool conflation.
/// </summary>
public sealed class WebSocketControlHub
{
    public const uint MagicTkrf = 0x46524B54; // 'TKRF' in little-endian ASCII
    public const byte ProtocolVersion = 1;
    public const int TkrfHeaderBytes = 32;
    public const int MaxInboundMessageBytes = 256 * 1024; // 256 KiB
    public const int CloseCodeSessionSuperseded = 4001;

    public const byte FormatBgra32 = 0;
    public const byte FormatJpeg = 1;
    public const byte FormatPng = 2;

    public const ushort FlagClientOnly = 0x0001;
    public const ushort FlagRegionRoi = 0x0002;
    public const ushort FlagOnlyOnChange = 0x0004;

    private static readonly JsonSerializerOptions WsJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private readonly AutomationService _automationService;
    private readonly ToolHandlers _toolHandlers;
    private readonly bool _allowRemote;
    private readonly SemaphoreSlim _wsSessionGate = new(1, 1);
    private WsControlSession? _activeWsSession;

    private static long _totalWsFramesPublishedForTest;
    private static long _totalWsGdiEncodesForTest;
    private static long _totalWsStaticShortCircuitSkipsForTest;

    internal static long TotalWsFramesPublishedForTest => Volatile.Read(ref _totalWsFramesPublishedForTest);
    internal static long TotalWsGdiEncodesForTest => Volatile.Read(ref _totalWsGdiEncodesForTest);
    internal static long TotalWsStaticShortCircuitSkipsForTest => Volatile.Read(ref _totalWsStaticShortCircuitSkipsForTest);

    public WebSocketControlHub(AutomationService automationService, ToolHandlers toolHandlers, bool allowRemote)
    {
        _automationService = automationService;
        _toolHandlers = toolHandlers;
        _allowRemote = allowRemote;
    }

    public static void WriteTkrfHeader(
        Span<byte> dest,
        byte format,
        ushort flags,
        uint frameSeq,
        ushort width,
        ushort height,
        ulong timestampQpcUs,
        int originX,
        int originY)
    {
        if (dest.Length < TkrfHeaderBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(dest), "TKRF header requires at least 32 bytes.");
        }

        BinaryPrimitives.WriteUInt32LittleEndian(dest[0..4], MagicTkrf);
        dest[4] = ProtocolVersion;
        dest[5] = format;
        BinaryPrimitives.WriteUInt16LittleEndian(dest[6..8], flags);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[8..12], frameSeq);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[12..14], width);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[14..16], height);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[16..24], timestampQpcUs);
        BinaryPrimitives.WriteInt32LittleEndian(dest[24..28], originX);
        BinaryPrimitives.WriteInt32LittleEndian(dest[28..32], originY);
    }

    public static bool TryParseTkrfHeader(ReadOnlySpan<byte> packet, out TkrfHeader header, out ReadOnlySpan<byte> payload)
    {
        header = default;
        payload = default;
        if (packet.Length < TkrfHeaderBytes)
        {
            return false;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(packet[0..4]);
        if (magic != MagicTkrf)
        {
            return false;
        }

        header = new TkrfHeader(
            Magic: magic,
            Version: packet[4],
            Format: packet[5],
            Flags: BinaryPrimitives.ReadUInt16LittleEndian(packet[6..8]),
            FrameSeq: BinaryPrimitives.ReadUInt32LittleEndian(packet[8..12]),
            Width: BinaryPrimitives.ReadUInt16LittleEndian(packet[12..14]),
            Height: BinaryPrimitives.ReadUInt16LittleEndian(packet[14..16]),
            TimestampQpcUs: BinaryPrimitives.ReadUInt64LittleEndian(packet[16..24]),
            OriginX: BinaryPrimitives.ReadInt32LittleEndian(packet[24..28]),
            OriginY: BinaryPrimitives.ReadInt32LittleEndian(packet[28..32]));

        payload = packet[TkrfHeaderBytes..];
        return true;
    }

    /// <summary>
    /// Validates CSWSH Origin header and query-token hygiene BEFORE WebSocket upgrade or auth.
    /// Returns true if allowed; writes HTTP 400/403 ProblemDetails and returns false if rejected.
    /// </summary>
    public static async Task<bool> ValidatePreUpgradeSecurityAsync(HttpContext context, bool allowRemote)
    {
        if (context.Request.Query.ContainsKey("token") || context.Request.Query.ContainsKey("access_token"))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(ProblemDetails.QueryTokenForbidden()).ConfigureAwait(false);
            return false;
        }

        if (context.Request.Headers.TryGetValue("Origin", out var originValues))
        {
            string rawOrigin = originValues.ToString().Trim();
            if (!string.IsNullOrEmpty(rawOrigin))
            {
                if (!IsPermittedOrigin(rawOrigin, context.Request.Host.Host, allowRemote))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsJsonAsync(ProblemDetails.ForbiddenOrigin(rawOrigin)).ConfigureAwait(false);
                    return false;
                }
            }
        }

        return true;
    }

    private static bool IsPermittedOrigin(string rawOrigin, string requestHost, bool allowRemote)
    {
        if (string.Equals(rawOrigin, "null", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!Uri.TryCreate(rawOrigin, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool isLoopbackOrigin =
            string.Equals(uri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(uri.Host, "::1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(uri.Host, "[::1]", StringComparison.OrdinalIgnoreCase);

        if (isLoopbackOrigin)
        {
            return true;
        }

        if (allowRemote && string.Equals(uri.Host, requestHost, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public async Task HandleWebSocketAsync(HttpContext context)
    {
        if (!await ValidatePreUpgradeSecurityAsync(context, _allowRemote).ConfigureAwait(false))
        {
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(
                ProblemDetails.InvalidArguments("Expected WebSocket upgrade request on /ws/control.")).ConfigureAwait(false);
            return;
        }

        using WebSocket webSocket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        using var currentSession = new WsControlSession(webSocket, _automationService, _toolHandlers, context.RequestAborted);

        await _wsSessionGate.WaitAsync(context.RequestAborted).ConfigureAwait(false);
        try
        {
            var prior = _activeWsSession;
            if (prior != null)
            {
                await prior.StopWorkLoopsAsync(500).ConfigureAwait(false);
                _ = ActiveInputTracker.ReleaseAll();
                await prior.SendSupersededAndCloseAsync().ConfigureAwait(false);
                prior.ScheduleTransportAbort(1500);
            }

            _activeWsSession = currentSession;
            currentSession.StartBackgroundLoops();
            currentSession.EnqueueJson(new
            {
                @event = "session_ready",
                version = "2.1.0",
                sessionId = currentSession.SessionId
            });
        }
        finally
        {
            _wsSessionGate.Release();
        }

        try
        {
            await currentSession.RunReceiveLoopAsync().ConfigureAwait(false);
        }
        finally
        {
            await currentSession.ShutdownAsync().ConfigureAwait(false);

            await _wsSessionGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (ReferenceEquals(_activeWsSession, currentSession))
                {
                    _activeWsSession = null;
                    _ = ActiveInputTracker.ReleaseAll();
                }
            }
            finally
            {
                _wsSessionGate.Release();
            }
        }
    }

    private sealed record QueuedInputCommand(string? Id, string Op, Dictionary<string, object?> Args);

    private sealed class WsControlSession : IDisposable
    {
        public string SessionId { get; } = Guid.NewGuid().ToString("N")[..12];

        private readonly WebSocket _socket;
        private readonly AutomationService _automation;
        private readonly ToolHandlers _handlers;
        private readonly CancellationTokenSource _workCts;
        private readonly CancellationTokenSource _transportAbortCts;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly Channel<string> _textOutbox = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        private readonly Channel<QueuedInputCommand> _inputInbox = Channel.CreateBounded<QueuedInputCommand>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        private readonly LatestFrameBox _frameBox = new();
        private readonly SemaphoreSlim _outboundWake = new(0, int.MaxValue);

        private Task? _writerTask;
        private Task? _inputWorkerTask;

        private readonly object _streamSync = new();
        private readonly object _framePublishGate = new();
        private CancellationTokenSource? _streamCts;
        private Task? _streamTask;
        private long _frameStreamEpoch;
        private long _publishedFrameEpoch;
        private uint _frameSeq;

        private readonly object _waitSync = new();
        private CancellationTokenSource? _activeWaitCts;
        private Guid _panicBroadcasterId;

        private int _superseded;
        private int _disposed;

        public WsControlSession(
            WebSocket socket,
            AutomationService automation,
            ToolHandlers handlers,
            CancellationToken requestAborted)
        {
            _socket = socket;
            _automation = automation;
            _handlers = handlers;
            _workCts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
            _transportAbortCts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        }

        public void StartBackgroundLoops()
        {
            _panicBroadcasterId = PanicBrake.RegisterBroadcaster(OnPanicBrakeBroadcast);
            _writerTask = Task.Run(OutboundWriterLoopAsync);
            _inputWorkerTask = Task.Run(InputWorkerLoopAsync);
        }

        private void OnPanicBrakeBroadcast(PanicEmergencyEvent evt)
        {
            if (Volatile.Read(ref _superseded) != 0 || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            EnqueueJson(new
            {
                @event = evt.Event,
                chord = evt.Chord,
                ts_ms = evt.TsMs,
                released = evt.Released,
                aborted_op = evt.AbortedOp
            });
        }

        public void CancelWork()
        {
            Interlocked.Exchange(ref _superseded, 1);
            if (_panicBroadcasterId != Guid.Empty)
            {
                PanicBrake.UnregisterBroadcaster(_panicBroadcasterId);
                _panicBroadcasterId = Guid.Empty;
            }
            try { _workCts.Cancel(); } catch { }
            CancelActiveWait();
            StopFrameStream();
            _inputInbox.Writer.TryComplete();
            SignalOutbound();
        }

        public async Task StopWorkLoopsAsync(int maxWaitMs)
        {
            CancelWork();

            var tasks = new List<Task>(3);
            if (_inputWorkerTask != null) tasks.Add(_inputWorkerTask);
            if (_writerTask != null) tasks.Add(_writerTask);
            lock (_streamSync)
            {
                if (_streamTask != null) tasks.Add(_streamTask);
            }

            if (tasks.Count > 0)
            {
                await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(maxWaitMs)).ConfigureAwait(false);
            }
        }

        public void ScheduleTransportAbort(int delayMs)
        {
            try { _transportAbortCts.CancelAfter(delayMs); } catch { }
        }

        public void AbortTransport()
        {
            try { _transportAbortCts.Cancel(); } catch { }
        }

        public async Task SendSupersededAndCloseAsync()
        {
            using var closeTimeout = new CancellationTokenSource(400);
            bool lockAcquired = false;
            try
            {
                await _sendLock.WaitAsync(closeTimeout.Token).ConfigureAwait(false);
                lockAcquired = true;

                if (_socket.State == WebSocketState.Open)
                {
                    byte[] notice = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        @event = "session_superseded",
                        code = CloseCodeSessionSuperseded,
                        reason = "Superseded by newer single-agent control session"
                    }, WsJsonOptions));

                    await _socket.SendAsync(
                        notice,
                        WebSocketMessageType.Text,
                        endOfMessage: true,
                        closeTimeout.Token).ConfigureAwait(false);
                }

                if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    await _socket.CloseOutputAsync(
                        (WebSocketCloseStatus)CloseCodeSessionSuperseded,
                        "SessionSuperseded",
                        closeTimeout.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                // Best-effort close on displaced socket
            }
            finally
            {
                if (lockAcquired)
                {
                    _sendLock.Release();
                }
            }
        }

        public void EnqueueJson(object payload)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            string json = JsonSerializer.Serialize(payload, WsJsonOptions);
            if (_textOutbox.Writer.TryWrite(json))
            {
                SignalOutbound();
            }
        }

        private void SignalOutbound()
        {
            try
            {
                _outboundWake.Release();
            }
            catch
            {
                // Disposed or saturated
            }
        }

        public async Task RunReceiveLoopAsync()
        {
            byte[] chunkBuf = ArrayPool<byte>.Shared.Rent(16 * 1024);
            byte[] msgBuf = ArrayPool<byte>.Shared.Rent(64 * 1024);

            try
            {
                while (!_transportAbortCts.IsCancellationRequested &&
                       (_socket.State == WebSocketState.Open || _socket.State == WebSocketState.CloseSent))
                {
                    int totalBytes = 0;
                    WebSocketReceiveResult result;

                    do
                    {
                        result = await _socket.ReceiveAsync(chunkBuf, _transportAbortCts.Token).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            if (_socket.State == WebSocketState.CloseReceived)
                            {
                                await SafeCloseAsync(WebSocketCloseStatus.NormalClosure, "Client closed").ConfigureAwait(false);
                            }
                            return;
                        }

                        if (totalBytes + result.Count > MaxInboundMessageBytes)
                        {
                            await SafeCloseAsync(
                                WebSocketCloseStatus.MessageTooBig,
                                "Inbound message exceeds 256 KiB limit.").ConfigureAwait(false);
                            return;
                        }

                        if (totalBytes + result.Count > msgBuf.Length)
                        {
                            int nextSize = Math.Min(MaxInboundMessageBytes, Math.Max(msgBuf.Length * 2, totalBytes + result.Count));
                            byte[] grown = ArrayPool<byte>.Shared.Rent(nextSize);
                            Buffer.BlockCopy(msgBuf, 0, grown, 0, totalBytes);
                            ArrayPool<byte>.Shared.Return(msgBuf);
                            msgBuf = grown;
                        }

                        if (result.Count > 0)
                        {
                            Buffer.BlockCopy(chunkBuf, 0, msgBuf, totalBytes, result.Count);
                            totalBytes += result.Count;
                        }
                    }
                    while (!result.EndOfMessage);

                    if (_workCts.IsCancellationRequested)
                    {
                        continue;
                    }

                    if (result.MessageType != WebSocketMessageType.Text)
                    {
                        EnqueueJson(new { ok = false, error = "Inbound binary frames are not supported; send UTF-8 JSON text commands." });
                        continue;
                    }

                    HandleInboundTextMessage(msgBuf.AsSpan(0, totalBytes));
                }
            }
            catch (OperationCanceledException)
            {
                // Session cancelled or superseded
            }
            catch (WebSocketException)
            {
                // Peer disconnected abruptly
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunkBuf);
                ArrayPool<byte>.Shared.Return(msgBuf);
            }
        }

        private void HandleInboundTextMessage(ReadOnlySpan<byte> utf8Bytes)
        {
            string? reqId = null;
            string? op = null;

            try
            {
                var docOpts = new JsonDocumentOptions { MaxDepth = 32 };
                using var doc = JsonDocument.Parse(utf8Bytes.ToArray(), docOpts);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    EnqueueJson(new { ok = false, error = "Command payload must be a JSON object." });
                    return;
                }

                if (root.TryGetProperty("id", out var idProp) && idProp.ValueKind != JsonValueKind.Null)
                {
                    reqId = idProp.ToString();
                }

                if (root.TryGetProperty("op", out var opProp) && opProp.ValueKind == JsonValueKind.String)
                {
                    op = opProp.GetString();
                }
                else if (root.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String)
                {
                    op = typeProp.GetString();
                }

                if (string.IsNullOrWhiteSpace(op))
                {
                    EnqueueJson(new { id = reqId, ok = false, error = "Missing required 'op' field." });
                    return;
                }

                var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                if (root.TryGetProperty("args", out var argsProp) && argsProp.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in argsProp.EnumerateObject())
                    {
                        args[p.Name] = ToolHandlers.JsonElementToObject(p.Value);
                    }
                }
                else
                {
                    foreach (var p in root.EnumerateObject())
                    {
                        if (!string.Equals(p.Name, "id", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(p.Name, "op", StringComparison.OrdinalIgnoreCase))
                        {
                            args[p.Name] = ToolHandlers.JsonElementToObject(p.Value);
                        }
                    }
                }

                string normOp = op.Trim().ToLowerInvariant();
                if (normOp is "timeslices" or "execute-timeslices")
                {
                    normOp = "execute_timeslices";
                }
                switch (normOp)
                {
                    case "ping":
                        EnqueueJson(new
                        {
                            id = reqId,
                            ok = true,
                            op = "ping",
                            result = new
                            {
                                pong = true,
                                timestampQpcUs = (ulong)((double)Stopwatch.GetTimestamp() * 1_000_000.0 / Stopwatch.Frequency),
                                droppedFrames = _frameBox.DroppedFrames
                            }
                        });
                        break;

                    case "release_inputs" or "release-inputs":
                        var released = ActiveInputTracker.ReleaseAll();
                        EnqueueJson(new { id = reqId, ok = true, op = "release_inputs", result = released });
                        break;

                    case "probe" or "probe_screen" or "probe-screen":
                        _ = Task.Run(() =>
                        {
                            var probeRes = _handlers.CallTool("probe_screen", args);
                            SendToolCallAck(reqId, "probe_screen", probeRes);
                        });
                        break;

                    case "manage_shared_frame" or "shared_frame" or "shared-frame":
                        _ = Task.Run(() =>
                        {
                            var shmRes = _handlers.ManageSharedFrame(args);
                            SendToolCallAck(reqId, "manage_shared_frame", shmRes);
                        });
                        break;

                    case "subscribe_frames":
                        StartFrameStream(reqId, args);
                        break;

                    case "unsubscribe_frames":
                        StopFrameStream();
                        EnqueueJson(new { id = reqId, ok = true, op = "unsubscribe_frames", result = new { subscribed = false, droppedFrames = _frameBox.DroppedFrames } });
                        break;

                    case "cancel_wait":
                        CancelActiveWait();
                        EnqueueJson(new { id = reqId, ok = true, op = "cancel_wait" });
                        break;

                    case "wait_for" or "wait-for":
                        _ = Task.Run(() => ExecuteWaitOnSocketAsync(reqId, args));
                        break;

                    case "get_app_state" or "query" or "list_apps" or "capture_screen":
                        _ = Task.Run(() =>
                        {
                            var readRes = _handlers.CallTool(normOp, args);
                            SendToolCallAck(reqId, normOp, readRes);
                        });
                        break;

                    default:
                        if (!_inputInbox.Writer.TryWrite(new QueuedInputCommand(reqId, normOp, args)))
                        {
                            EnqueueJson(new { id = reqId, ok = false, op = normOp, error = "Session input command queue is full (64)." });
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                EnqueueJson(new { id = reqId, ok = false, op, error = $"Invalid JSON message: {ex.Message}" });
            }
        }

        private async Task ExecuteWaitOnSocketAsync(string? reqId, Dictionary<string, object?> args)
        {
            using var linkedWaitCts = CancellationTokenSource.CreateLinkedTokenSource(_workCts.Token);
            lock (_waitSync)
            {
                _activeWaitCts?.Cancel();
                _activeWaitCts = linkedWaitCts;
            }

            try
            {
                var waitResult = await _handlers.WaitForAsync(args, linkedWaitCts.Token).ConfigureAwait(false);
                EnqueueJson(new { id = reqId, ok = waitResult.Ok, op = "wait_for", result = waitResult, error = waitResult.ReactionError });
            }
            catch (OperationCanceledException)
            {
                if (!_workCts.IsCancellationRequested)
                {
                    EnqueueJson(new { id = reqId, ok = false, op = "wait_for", error = "wait_for cancelled." });
                }
            }
            catch (Exception ex)
            {
                EnqueueJson(new { id = reqId, ok = false, op = "wait_for", error = ex.Message });
            }
            finally
            {
                lock (_waitSync)
                {
                    if (ReferenceEquals(_activeWaitCts, linkedWaitCts))
                    {
                        _activeWaitCts = null;
                    }
                }
            }
        }

        private void CancelActiveWait()
        {
            lock (_waitSync)
            {
                try { _activeWaitCts?.Cancel(); } catch { }
                _activeWaitCts = null;
            }
        }

        private async Task InputWorkerLoopAsync()
        {
            try
            {
                await foreach (var cmd in _inputInbox.Reader.ReadAllAsync(_workCts.Token).ConfigureAwait(false))
                {
                    try
                    {
                        if (!cmd.Args.ContainsKey("skip_snapshot") && !cmd.Args.ContainsKey("skipSnapshot"))
                        {
                            cmd.Args["skip_snapshot"] = true;
                        }

                        var res = await ActionLock.ExecuteAsync(
                            () => _handlers.ExecuteActionLocked(cmd.Op, cmd.Args, _workCts.Token),
                            timeoutMs: 35_000,
                            cancellationToken: _workCts.Token).ConfigureAwait(false);

                        SendToolCallAck(cmd.Id, cmd.Op, res);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        EnqueueJson(new { id = cmd.Id, ok = false, op = cmd.Op, error = ex.Message });
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Clean shutdown
            }
        }

        private void SendToolCallAck(string? reqId, string op, ToolCallResult res)
        {
            string? text = res.Content.FirstOrDefault()?.Text;
            if (res.IsError)
            {
                if (res.TimesliceResult != null)
                {
                    EnqueueJson(new
                    {
                        id = reqId,
                        ok = false,
                        op,
                        result = res.TimesliceResult,
                        error = res.TimesliceResult.Error ?? res.TimesliceResult.Status
                    });
                    return;
                }

                if (res.Problem != null)
                {
                    EnqueueJson(new
                    {
                        id = reqId,
                        ok = false,
                        op,
                        problem = res.Problem,
                        error = res.Problem.Detail ?? res.Problem.Title
                    });
                    return;
                }

                if (!string.IsNullOrEmpty(text) && text.StartsWith('{'))
                {
                    try
                    {
                        var errJson = JsonSerializer.Deserialize<JsonElement>(text);
                        if (errJson.ValueKind == JsonValueKind.Object && errJson.TryGetProperty("status", out var stProp))
                        {
                            string errMsg = errJson.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String
                                ? errProp.GetString()!
                                : (stProp.ValueKind == JsonValueKind.String ? stProp.GetString()! : "Action failed");
                            EnqueueJson(new { id = reqId, ok = false, op, result = errJson, error = errMsg });
                            return;
                        }
                    }
                    catch
                    {
                    }
                }

                EnqueueJson(new { id = reqId, ok = false, op, error = text ?? "Action failed" });
                return;
            }

            if (res.TimesliceResult != null)
            {
                EnqueueJson(new { id = reqId, ok = true, op, result = res.TimesliceResult });
                return;
            }

            object? parsedPayload = text;
            if (!string.IsNullOrEmpty(text) && (text.StartsWith('{') || text.StartsWith('[')))
            {
                try
                {
                    parsedPayload = JsonSerializer.Deserialize<JsonElement>(text);
                }
                catch
                {
                    parsedPayload = text;
                }
            }

            EnqueueJson(new { id = reqId, ok = true, op, result = parsedPayload });
        }

        private void StartFrameStream(string? reqId, Dictionary<string, object?> args)
        {
            var cfg = OcuConfig.GetEffectiveValues();
            string defaultFormat = cfg.TryGetValue("stream.format", out var sf) && sf is string sFmt ? sFmt : "jpg";
            int defaultMaxFps = cfg.TryGetValue("stream.maxFps", out var smf) && smf is int iFps ? iFps : 30;

            string? app = args.TryGetValue("app", out var rawApp) ? rawApp?.ToString()?.Trim() : null;
            int? pid = null;
            if (args.TryGetValue("pid", out var rawPid) && rawPid != null)
            {
                if (!int.TryParse(rawPid.ToString(), out int parsedPid) || parsedPid <= 0)
                {
                    EnqueueJson(new { id = reqId, ok = false, op = "subscribe_frames", error = "Invalid pid: must be a positive integer." });
                    return;
                }
                pid = parsedPid;
            }

            string? display = args.TryGetValue("display", out var rawDisp) ? rawDisp?.ToString()?.Trim() : null;
            string rawFmt = (args.TryGetValue("format", out var fObj) ? fObj?.ToString() : null) ?? defaultFormat;
            if (!OcuConfig.TryNormalizeStreamFormat(rawFmt, out string normFmt))
            {
                EnqueueJson(new { id = reqId, ok = false, op = "subscribe_frames", error = $"Invalid stream format '{rawFmt}'. Supported: bgra32, jpg, png." });
                return;
            }

            int maxFps = defaultMaxFps;
            if ((args.TryGetValue("max_fps", out var fpsObj) || args.TryGetValue("maxFps", out fpsObj)) && fpsObj != null)
            {
                if (!int.TryParse(fpsObj.ToString(), out maxFps) || maxFps < 1 || maxFps > 120)
                {
                    EnqueueJson(new { id = reqId, ok = false, op = "subscribe_frames", error = "max_fps must be between 1 and 120." });
                    return;
                }
            }

            bool clientOnly = true;
            if ((args.TryGetValue("client_only", out var coObj) || args.TryGetValue("clientOnly", out coObj)) && coObj != null &&
                bool.TryParse(coObj.ToString(), out bool parsedCo))
            {
                clientOnly = parsedCo;
            }

            bool onlyOnChange = true;
            if ((args.TryGetValue("only_on_change", out var oocObj) || args.TryGetValue("onlyOnChange", out oocObj)) && oocObj != null &&
                bool.TryParse(oocObj.ToString(), out bool parsedOoc))
            {
                onlyOnChange = parsedOoc;
            }

            double? regX = TryReadDouble(args, "region_x") ?? TryReadDouble(args, "regionX");
            double? regY = TryReadDouble(args, "region_y") ?? TryReadDouble(args, "regionY");
            double? regW = TryReadDouble(args, "region_width") ?? TryReadDouble(args, "regionWidth");
            double? regH = TryReadDouble(args, "region_height") ?? TryReadDouble(args, "regionHeight");

            IntPtr initialHwnd = IntPtr.Zero;
            int initialPid = pid ?? 0;
            try
            {
                _ = ScreenCapture.ValidateOptionalRegion(regX, regY, regW, regH, "region_");
                if (!string.IsNullOrWhiteSpace(app) || pid.HasValue)
                {
                    var resolvedProc = _automation.ResolveApp(app, pid);
                    initialPid = resolvedProc.Id;
                    initialHwnd = WindowManager.GetTargetHwnd(resolvedProc);
                    if (initialHwnd == IntPtr.Zero) initialHwnd = resolvedProc.MainWindowHandle;
                }
            }
            catch (Exception ex)
            {
                EnqueueJson(new { id = reqId, ok = false, op = "subscribe_frames", error = ex.Message });
                return;
            }

            StopFrameStream();

            long streamEpoch;
            CancellationToken linkedToken;
            lock (_streamSync)
            {
                lock (_framePublishGate)
                {
                    streamEpoch = Interlocked.Increment(ref _frameStreamEpoch);
                    _publishedFrameEpoch = 0;
                    _frameBox.TryTake()?.Dispose();
                }

                _streamCts = CancellationTokenSource.CreateLinkedTokenSource(_workCts.Token);
                linkedToken = _streamCts.Token;
            }

            EnqueueJson(new
            {
                id = reqId,
                ok = true,
                op = "subscribe_frames",
                result = new
                {
                    subscribed = true,
                    format = normFmt,
                    maxFps,
                    clientOnly,
                    onlyOnChange
                }
            });

            lock (_streamSync)
            {
                if (!linkedToken.IsCancellationRequested && Volatile.Read(ref _frameStreamEpoch) == streamEpoch)
                {
                    _streamTask = Task.Run(() => FrameProducerLoopAsync(
                        app,
                        pid,
                        initialHwnd,
                        initialPid,
                        display,
                        normFmt,
                        maxFps,
                        clientOnly,
                        onlyOnChange,
                        regX,
                        regY,
                        regW,
                        regH,
                        streamEpoch,
                        linkedToken));
                }
            }
        }

        private void StopFrameStream()
        {
            CancellationTokenSource? cts;
            Task? prevTask;
            lock (_streamSync)
            {
                cts = _streamCts;
                prevTask = _streamTask;
                _streamCts = null;
                _streamTask = null;
                lock (_framePublishGate)
                {
                    Interlocked.Increment(ref _frameStreamEpoch);
                    _publishedFrameEpoch = 0;
                    _frameBox.TryTake()?.Dispose();
                }
            }

            try { cts?.Cancel(); } catch { }
            try { prevTask?.Wait(250); } catch { }
            lock (_framePublishGate)
            {
                _frameBox.TryTake()?.Dispose();
            }
            if (prevTask == null || prevTask.IsCompleted)
            {
                try { cts?.Dispose(); } catch { }
            }
        }

        private bool TryPublishStreamFrame(PooledFrame candidate, long streamEpoch, CancellationToken token)
        {
            if (token.IsCancellationRequested || Volatile.Read(ref _frameStreamEpoch) != streamEpoch)
            {
                candidate.Dispose();
                return false;
            }

            lock (_framePublishGate)
            {
                if (token.IsCancellationRequested || _frameStreamEpoch != streamEpoch)
                {
                    candidate.Dispose();
                    return false;
                }

                _frameBox.Publish(candidate);
                _publishedFrameEpoch = streamEpoch;
            }

            Interlocked.Increment(ref _totalWsFramesPublishedForTest);
            SignalOutbound();
            return true;
        }

        private async Task FrameProducerLoopAsync(
            string? app,
            int? pid,
            IntPtr initialHwnd,
            int initialPid,
            string? display,
            string normFormat,
            int maxFps,
            bool clientOnly,
            bool onlyOnChange,
            double? regionX,
            double? regionY,
            double? regionWidth,
            double? regionHeight,
            long streamEpoch,
            CancellationToken token)
        {
            double intervalMs = 1000.0 / maxFps;
            double ticksPerMs = Stopwatch.Frequency / 1000.0;
            long epochTicks = Stopwatch.GetTimestamp();
            long tickIndex = 0;
            ulong lastHash = 0;
            int lastW = 0;
            int lastH = 0;
            bool hasPrev = false;
            StaticFrameKey lastStaticKey = default;
            IntPtr cachedHwnd = initialHwnd;
            int cachedPid = initialPid;

            byte fmtCode = normFormat switch
            {
                "bgra32" => FormatBgra32,
                "png" => FormatPng,
                _ => FormatJpeg
            };

            bool hasRegion = regionWidth.HasValue && regionHeight.HasValue;
            ushort flags = (ushort)((clientOnly ? FlagClientOnly : 0) |
                                    (hasRegion ? FlagRegionRoi : 0) |
                                    (onlyOnChange ? FlagOnlyOnChange : 0));

            try
            {
                while (!token.IsCancellationRequested && Volatile.Read(ref _frameStreamEpoch) == streamEpoch)
                {
                    try
                    {
                        ProduceSingleFrame(
                            app,
                            pid,
                            ref cachedHwnd,
                            ref cachedPid,
                            display,
                            normFormat,
                            fmtCode,
                            flags,
                            clientOnly,
                            onlyOnChange,
                            regionX,
                            regionY,
                            regionWidth,
                            regionHeight,
                            streamEpoch,
                            token,
                            ref lastHash,
                            ref lastW,
                            ref lastH,
                            ref hasPrev,
                            ref lastStaticKey);
                    }
                    catch
                    {
                        // Transient capture miss
                    }

                    tickIndex++;
                    long targetTicks = epochTicks + (long)Math.Round(tickIndex * intervalMs * ticksPerMs);
                    long remTicks = targetTicks - Stopwatch.GetTimestamp();
                    if (remTicks > 0)
                    {
                        double remMs = remTicks / ticksPerMs;
                        if (remMs >= 3.0)
                        {
                            await Task.Delay(Math.Max(1, (int)(remMs - 1.0)), token).ConfigureAwait(false);
                        }
                        else
                        {
                            PrecisionTimer.WaitUntilTimestamp(targetTicks);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal unsubscribe / disconnect
            }
        }

        private void ProduceSingleFrame(
            string? app,
            int? pid,
            ref IntPtr cachedHwnd,
            ref int cachedPid,
            string? display,
            string normFormat,
            byte fmtCode,
            ushort flags,
            bool clientOnly,
            bool onlyOnChange,
            double? regionX,
            double? regionY,
            double? regionWidth,
            double? regionHeight,
            long streamEpoch,
            CancellationToken token,
            ref ulong lastHash,
            ref int lastW,
            ref int lastH,
            ref bool hasPrev,
            ref StaticFrameKey lastStaticKey)
        {
            if (token.IsCancellationRequested || Volatile.Read(ref _frameStreamEpoch) != streamEpoch)
            {
                return;
            }

            int originX = (int)Math.Round(regionX ?? 0.0);
            int originY = (int)Math.Round(regionY ?? 0.0);
            bool hasTargetApp = !string.IsNullOrWhiteSpace(app) || pid.HasValue;
            string coordSpace = hasTargetApp ? (clientOnly ? "client" : "window") : "screen";
            string targetDisp = string.IsNullOrWhiteSpace(display) ? "1" : display!;

            Process? proc = null;
            IntPtr hwnd = IntPtr.Zero;
            DxgiFrameLease lease = default;
            int screenX = 0;
            int screenY = 0;

            if (hasTargetApp)
            {
                if (cachedHwnd != IntPtr.Zero &&
                    NativeMethods.IsWindow(cachedHwnd) &&
                    NativeMethods.GetWindowThreadProcessId(cachedHwnd, out uint ownerPid) != 0 &&
                    (cachedPid <= 0 || ownerPid == (uint)cachedPid))
                {
                    hwnd = cachedHwnd;
                }
                else
                {
                    proc = _automation.ResolveApp(app, pid);
                    cachedPid = proc.Id;
                    hwnd = WindowManager.GetTargetHwnd(proc);
                    if (hwnd == IntPtr.Zero) hwnd = proc.MainWindowHandle;
                    cachedHwnd = hwnd;
                }

                _ = ScreenCapture.TryAcquireWindowRegionLease(
                    hwnd,
                    clientOnly,
                    regionX,
                    regionY,
                    regionWidth,
                    regionHeight,
                    fastNonBlocking: true,
                    out lease,
                    out screenX,
                    out screenY);
            }
            else
            {
                _ = ScreenCapture.TryAcquireScreenRegionLease(
                    targetDisp,
                    regionX,
                    regionY,
                    regionWidth,
                    regionHeight,
                    fastNonBlocking: true,
                    out lease,
                    out screenX,
                    out screenY);
            }

            if (lease.IsValid)
            {
                using (lease)
                {
                    int w = lease.RoiWidth;
                    int h = lease.RoiHeight;
                    if (w <= 0 || h <= 0 || w > ushort.MaxValue || h > ushort.MaxValue)
                    {
                        return;
                    }

                    var currentKey = new StaticFrameKey(
                        lease.MonitorKey,
                        lease.FrameGeneration,
                        screenX,
                        screenY,
                        w,
                        h,
                        coordSpace);

                    if (onlyOnChange && hasPrev && currentKey.FrameGeneration != 0 && currentKey == lastStaticKey)
                    {
                        Interlocked.Increment(ref _totalWsStaticShortCircuitSkipsForTest);
                        return;
                    }

                    if (fmtCode == FormatBgra32)
                    {
                        ulong hash = ScreenProbe.ComputeFnv1aHashBgra32Ptr(lease.RoiPtr, w, h, lease.Stride);
                        GC.KeepAlive(lease.Buffer);

                        if (onlyOnChange && hasPrev && hash == lastHash && w == lastW && h == lastH)
                        {
                            lastStaticKey = currentKey;
                            return;
                        }

                        ulong qpcUs = (ulong)((double)Stopwatch.GetTimestamp() * 1_000_000.0 / Stopwatch.Frequency);
                        int payloadBytes = w * h * 4;
                        int totalPacketBytes = TkrfHeaderBytes + payloadBytes;
                        byte[] rented = FramePool.Rent(totalPacketBytes);

                        ScreenCapture.CopyPinnedBgra32(in lease, rented.AsSpan(TkrfHeaderBytes, payloadBytes));

                        uint seq = Interlocked.Increment(ref _frameSeq);
                        WriteTkrfHeader(
                            rented.AsSpan(0, TkrfHeaderBytes),
                            fmtCode,
                            flags,
                            seq,
                            (ushort)w,
                            (ushort)h,
                            qpcUs,
                            originX,
                            originY);

                        if (!TryPublishStreamFrame(
                                new PooledFrame(rented, totalPacketBytes, seq, w, h, fmtCode, flags, qpcUs, originX, originY, hash),
                                streamEpoch,
                                token))
                        {
                            return;
                        }

                        lastHash = hash;
                        lastW = w;
                        lastH = h;
                        lastStaticKey = currentKey;
                        hasPrev = true;
                        return;
                    }
                    else
                    {
                        ulong contentHash = ScreenProbe.ComputeFnv1aHashBgra32Ptr(lease.RoiPtr, w, h, lease.Stride);
                        GC.KeepAlive(lease.Buffer);

                        if (onlyOnChange && hasPrev && contentHash == lastHash && w == lastW && h == lastH)
                        {
                            lastStaticKey = currentKey;
                            return;
                        }

                        if (token.IsCancellationRequested || Volatile.Read(ref _frameStreamEpoch) != streamEpoch)
                        {
                            return;
                        }

                        ulong qpcUs = (ulong)((double)Stopwatch.GetTimestamp() * 1_000_000.0 / Stopwatch.Frequency);
                        var imgCfg = ScreenCapture.ApplyOverrides(OcuConfig.LoadImageCaptureConfig(), normFormat, null);
                        byte[] encoded = ScreenCapture.EncodePinnedBgraToBytes(in lease, imgCfg, out int finalW, out int finalH, out _);
                        Interlocked.Increment(ref _totalWsGdiEncodesForTest);

                        int packetLen = TkrfHeaderBytes + encoded.Length;
                        byte[] packetBuf = FramePool.Rent(packetLen);
                        uint encSeq = Interlocked.Increment(ref _frameSeq);
                        WriteTkrfHeader(
                            packetBuf.AsSpan(0, TkrfHeaderBytes),
                            fmtCode,
                            flags,
                            encSeq,
                            (ushort)finalW,
                            (ushort)finalH,
                            qpcUs,
                            originX,
                            originY);
                        Buffer.BlockCopy(encoded, 0, packetBuf, TkrfHeaderBytes, encoded.Length);

                        if (!TryPublishStreamFrame(
                                new PooledFrame(packetBuf, packetLen, encSeq, finalW, finalH, fmtCode, flags, qpcUs, originX, originY, contentHash),
                                streamEpoch,
                                token))
                        {
                            return;
                        }

                        lastHash = contentHash;
                        lastW = w;
                        lastH = h;
                        lastStaticKey = currentKey;
                        hasPrev = true;
                        return;
                    }
                }
            }

            if (token.IsCancellationRequested || Volatile.Read(ref _frameStreamEpoch) != streamEpoch)
            {
                return;
            }

            // Fallback GDI / PrintWindow path: reset lastStaticKey so non-DXGI captures never skip via generation
            lastStaticKey = default;
            Bitmap? rawBmp = null;

            if (hasTargetApp)
            {
                Frame? winBounds = null;
                if (!clientOnly)
                {
                    if (hwnd != IntPtr.Zero && NativeMethods.IsCapturableWindow(hwnd, out var fastBounds) && fastBounds != null)
                    {
                        winBounds = fastBounds;
                    }
                    else if (hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(hwnd, out var wr) && wr.Right > wr.Left && wr.Bottom > wr.Top)
                    {
                        winBounds = new Frame(wr.Left, wr.Top, wr.Right - wr.Left, wr.Bottom - wr.Top);
                    }
                    else
                    {
                        proc ??= _automation.ResolveApp(app, pid);
                        winBounds = _automation.GetWindowBounds(proc, null, hwnd);
                    }
                }

                rawBmp = ScreenCapture.CaptureWindowRawBitmap(
                    winBounds,
                    hwnd,
                    regionX,
                    regionY,
                    regionWidth,
                    regionHeight,
                    clientOnly: clientOnly,
                    fastNonBlocking: true);
            }
            else
            {
                rawBmp = ScreenCapture.CaptureScreenRegionBitmap(
                    targetDisp,
                    regionX,
                    regionY,
                    regionWidth,
                    regionHeight,
                    fastNonBlocking: true);
            }

            if (rawBmp == null)
            {
                return;
            }

            using (rawBmp)
            {
                if (token.IsCancellationRequested || Volatile.Read(ref _frameStreamEpoch) != streamEpoch)
                {
                    return;
                }
                ulong qpcUs = (ulong)((double)Stopwatch.GetTimestamp() * 1_000_000.0 / Stopwatch.Frequency);
                int w = rawBmp.Width;
                int h = rawBmp.Height;
                if (w <= 0 || h <= 0 || w > ushort.MaxValue || h > ushort.MaxValue)
                {
                    return;
                }

                if (fmtCode == FormatBgra32)
                {
                    if (onlyOnChange && hasPrev && w == lastW && h == lastH)
                    {
                        ulong checkHash = ScreenCapture.ComputeBitmapFnv1aHash(rawBmp);
                        if (checkHash == lastHash)
                        {
                            return;
                        }
                    }

                    int payloadBytes = w * h * 4;
                    int totalPacketBytes = TkrfHeaderBytes + payloadBytes;
                    byte[] rented = FramePool.Rent(totalPacketBytes);

                    var (hash, _) = ScreenCapture.CopyBitmapBgra32AndHash(
                        rawBmp,
                        rented.AsSpan(TkrfHeaderBytes, payloadBytes),
                        out _,
                        out _,
                        out _);

                    if (onlyOnChange && hasPrev && hash == lastHash && w == lastW && h == lastH)
                    {
                        FramePool.Return(rented);
                        return;
                    }

                    uint seq = Interlocked.Increment(ref _frameSeq);
                    WriteTkrfHeader(
                        rented.AsSpan(0, TkrfHeaderBytes),
                        fmtCode,
                        flags,
                        seq,
                        (ushort)w,
                        (ushort)h,
                        qpcUs,
                        originX,
                        originY);

                    if (!TryPublishStreamFrame(
                            new PooledFrame(rented, totalPacketBytes, seq, w, h, fmtCode, flags, qpcUs, originX, originY, hash),
                            streamEpoch,
                            token))
                    {
                        return;
                    }

                    lastHash = hash;
                    lastW = w;
                    lastH = h;
                    hasPrev = true;
                    return;
                }

                // JPEG or PNG encoded binary frame (zero scratch-buffer allocation)
                ulong contentHashFallback = ScreenCapture.ComputeBitmapFnv1aHash(rawBmp);

                if (onlyOnChange && hasPrev && contentHashFallback == lastHash && w == lastW && h == lastH)
                {
                    return;
                }

                if (token.IsCancellationRequested || Volatile.Read(ref _frameStreamEpoch) != streamEpoch)
                {
                    return;
                }

                var imgCfgFallback = ScreenCapture.ApplyOverrides(OcuConfig.LoadImageCaptureConfig(), normFormat, null);
                byte[] encodedFallback = ScreenCapture.EncodeBitmapToBytes(rawBmp, imgCfgFallback, out int finalWFallback, out int finalHFallback, out _);
                Interlocked.Increment(ref _totalWsGdiEncodesForTest);

                int packetLenFallback = TkrfHeaderBytes + encodedFallback.Length;
                byte[] packetBufFallback = FramePool.Rent(packetLenFallback);
                uint encSeqFallback = Interlocked.Increment(ref _frameSeq);
                WriteTkrfHeader(
                    packetBufFallback.AsSpan(0, TkrfHeaderBytes),
                    fmtCode,
                    flags,
                    encSeqFallback,
                    (ushort)finalWFallback,
                    (ushort)finalHFallback,
                    qpcUs,
                    originX,
                    originY);
                Buffer.BlockCopy(encodedFallback, 0, packetBufFallback, TkrfHeaderBytes, encodedFallback.Length);

                if (!TryPublishStreamFrame(
                        new PooledFrame(packetBufFallback, packetLenFallback, encSeqFallback, finalWFallback, finalHFallback, fmtCode, flags, qpcUs, originX, originY, contentHashFallback),
                        streamEpoch,
                        token))
                {
                    return;
                }

                lastHash = contentHashFallback;
                lastW = w;
                lastH = h;
                hasPrev = true;
            }
        }

        private async Task OutboundWriterLoopAsync()
        {
            try
            {
                while (!_workCts.IsCancellationRequested && !_transportAbortCts.IsCancellationRequested && _socket.State == WebSocketState.Open)
                {
                    bool sentAny = false;

                    // 1. Priority-drain all pending JSON control/ACK text messages first
                    while (!_workCts.IsCancellationRequested && _textOutbox.Reader.TryRead(out string? jsonMsg))
                    {
                        sentAny = true;
                        byte[] utf8 = Encoding.UTF8.GetBytes(jsonMsg);
                        await _sendLock.WaitAsync(_transportAbortCts.Token).ConfigureAwait(false);
                        try
                        {
                            if (!_workCts.IsCancellationRequested && _socket.State == WebSocketState.Open)
                            {
                                await _socket.SendAsync(
                                    utf8,
                                    WebSocketMessageType.Text,
                                    endOfMessage: true,
                                    _transportAbortCts.Token).ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            _sendLock.Release();
                        }
                    }

                    // 2. Send latest conflated binary video frame (at most 1 per cycle so control ACKs never starve)
                    if (!_workCts.IsCancellationRequested)
                    {
                        PooledFrame? frame = null;
                        long frameEpoch = 0;
                        lock (_framePublishGate)
                        {
                            long curEpoch = _frameStreamEpoch;
                            var taken = _frameBox.TryTake();
                            if (taken != null)
                            {
                                if (curEpoch != 0 && _publishedFrameEpoch == curEpoch)
                                {
                                    frame = taken;
                                    frameEpoch = curEpoch;
                                }
                                else
                                {
                                    taken.Dispose();
                                }
                            }
                        }

                        if (frame != null)
                        {
                            using (frame)
                            {
                                if (frame.Buffer != null && Volatile.Read(ref _frameStreamEpoch) == frameEpoch)
                                {
                                    sentAny = true;
                                    await _sendLock.WaitAsync(_transportAbortCts.Token).ConfigureAwait(false);
                                    try
                                    {
                                        if (!_workCts.IsCancellationRequested &&
                                            _socket.State == WebSocketState.Open &&
                                            Volatile.Read(ref _frameStreamEpoch) == frameEpoch)
                                        {
                                            await _socket.SendAsync(
                                                new ArraySegment<byte>(frame.Buffer, 0, frame.Length),
                                                WebSocketMessageType.Binary,
                                                endOfMessage: true,
                                                _transportAbortCts.Token).ConfigureAwait(false);
                                        }
                                    }
                                    finally
                                    {
                                        _sendLock.Release();
                                    }
                                }
                            }
                        }
                    }

                    if (_workCts.IsCancellationRequested)
                    {
                        break;
                    }

                    if (!sentAny)
                    {
                        await _outboundWake.WaitAsync(_workCts.Token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Clean exit
            }
            catch (WebSocketException)
            {
                // Socket disconnected
            }
        }

        private async Task SafeCloseAsync(WebSocketCloseStatus status, string description)
        {
            using var closeCts = new CancellationTokenSource(500);
            try
            {
                await _sendLock.WaitAsync(closeCts.Token).ConfigureAwait(false);
                try
                {
                    if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    {
                        await _socket.CloseOutputAsync(status, description, closeCts.Token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _sendLock.Release();
                }
            }
            catch
            {
                // Ignore if socket already closed
            }
        }

        public async Task ShutdownAsync()
        {
            await StopWorkLoopsAsync(300).ConfigureAwait(false);
            AbortTransport();
        }

        private static double? TryReadDouble(Dictionary<string, object?> args, string key)
        {
            if (!args.TryGetValue(key, out var val) || val == null) return null;
            if (val is double d) return d;
            if (val is float f) return f;
            if (val is int i) return i;
            if (val is long l) return l;
            return double.TryParse(val.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double p) ? p : null;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            CancelWork();
            AbortTransport();
            _frameBox.Dispose();
            try { _outboundWake.Dispose(); } catch { }
            try { _sendLock.Dispose(); } catch { }
            try { _workCts.Dispose(); } catch { }
            try { _transportAbortCts.Dispose(); } catch { }
        }
    }
}
