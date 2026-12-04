using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using ChatProto.Bindings;
using ChatProto.Crypto;
using ChatProto.Json;
using ChatProto.Protocol;

namespace ChatProto.Client;

public enum ChatEventKind
{
    Log,
    Warning,
    Error,
    Handshaked,
    Disconnected,
    Message,
    History,
    Ack,
    Control,
    Typing,
    Read,
    Caps,
    Ping,
    Pong,
    Keys,
    Raw
}

public sealed record MessageView(
    string Conv,
    string Id,
    string From,
    string Type,
    string Root,
    long? Seq,
    bool Ephemeral,
    string Rendered,
    JsonObject Envelope)
{
    public string FromShort => From.Length > 12 ? From[..12] + "…" : From;
}

public sealed class ChatEvent
{
    public required ChatEventKind Kind { get; init; }
    public string Text { get; init; } = "";
    public JsonObject? Frame { get; init; }
    public MessageView? Message { get; init; }

    public override string ToString() => $"{Kind}: {Text}";
}

/// <summary>
/// Client-side session: handshake, capability handling, seq tracking, ack correlation, keepalive
/// and automatic resume. Carries no assumptions about which binding is underneath.
/// </summary>
public sealed class ChatSession : IAsyncDisposable
{
    private readonly ClientOptions _options;
    private readonly IBinding _binding;
    private readonly CancellationTokenSource _cts;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly TaskCompletionSource<JsonObject> _handshake =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<MessageView> _received = [];
    private readonly Lock _receivedLock = new();

    private IdentityStore.Material? _material;
    private Task? _receiveTask;
    private Task? _pingTask;
    private long _lastPongMs;

    public ChatSession(ClientOptions options)
    {
        _options = options;
        _binding = BindingFactory.Create(options.Endpoint, options.Insecure, TimeSpan.FromMilliseconds(options.RequestTimeoutMs));
        _binding.MaxFrameBytes = Wire.DefaultMaxFrameBytes;
        _cts = new CancellationTokenSource();
    }

    public event Action<ChatEvent>? Event;

    public IBinding Binding => _binding;
    public JsonObject? Welcome { get; private set; }
    public JsonObject? Effective { get; private set; }
    public string? SessionId { get; private set; }
    public string Actor { get; private set; } = "anon";
    public string? ResumeToken { get; private set; }
    public long MaxFrameBytes { get; private set; } = Wire.DefaultMaxFrameBytes;
    public long MaxBodyBytes { get; private set; } = 64 * 1024;
    public bool Connected { get; private set; }
    public string? IdentityPath => _material?.Path;

    public ConcurrentDictionary<string, long> LastSeq { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> PendingAcks { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, int> SeqGaps { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, int> DuplicateSeqs { get; } = new(StringComparer.Ordinal);

    public IReadOnlyList<MessageView> Received
    {
        get { lock (_receivedLock) return _received.ToList(); }
    }

    // ------------------------------------------------------------------ connect

    public async Task<JsonObject> ConnectAsync(CancellationToken ct)
    {
        await _binding.ConnectAsync(ct).ConfigureAwait(false);

        _material = _options.LoadMaterial();
        if (_material is not null) Actor = _material.Identity.Actor;
        if (_options.Actor is not null) Actor = _options.Actor;

        _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token), CancellationToken.None);

        var hello = BuildHello();
        if (_options.Trace) Emit(ChatEventKind.Log, "→ " + Js.Compact(hello));
        await SendAsync(hello, ct).ConfigureAwait(false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.HandshakeTimeoutMs);

        try
        {
            await using var registration = timeout.Token.Register(() =>
                _handshake.TrySetException(new TimeoutException(
                    $"no welcome within {_options.HandshakeTimeoutMs}ms (handshake_timeout, SPEC/08 §8.3)")));

            var welcome = await _handshake.Task.ConfigureAwait(false);
            Connected = true;
            _lastPongMs = NowMs();
            _pingTask = Task.Run(() => PingLoopAsync(_cts.Token), CancellationToken.None);
            return welcome;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"handshake timed out after {_options.HandshakeTimeoutMs}ms");
        }
    }

    private JsonObject BuildHello()
    {
        var client = new JsonObject
        {
            ["name"] = _options.ClientName,
            ["version"] = _options.ClientVersion,
            ["actor"] = Actor,
            ["convs"] = Js.Arr([_options.Conv])
        };

        var hello = new JsonObject
        {
            ["v"] = 1,
            ["kind"] = "hello",
            ["client"] = client,
            ["capabilities"] = Capabilities.ClientDefault()
        };

        if (_material is not null && _options.Auth != AuthMode.None)
        {
            var mode = _options.Auth == AuthMode.Ed25519 ? "ed25519" : "hybrid";
            hello["auth"] = Auth.Build(_material.Identity, _material.Device, peer: null, protocolVersion: 1, mode: mode);

            // Convenience so the server can verify the chain without an extra round trip.
            var certificate = _material.Device.Certificate(_material.Identity, _options.DeviceName);
            hello["identity_document"] = _material.Identity.IdentityDocument([certificate]);
        }

        if (_options.Resume && _options.ResumeToken is { Length: > 0 } token)
        {
            var cursors = new JsonObject();
            foreach (var (conv, seq) in _options.ResumeCursors ?? [])
                cursors[conv] = seq;

            hello["resume"] = new JsonObject
            {
                ["token"] = token,
                ["cursors"] = cursors
            };
        }

        return hello;
    }

    // ------------------------------------------------------------------ receive

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var frame in _binding.ReceiveAsync(ct).ConfigureAwait(false))
            {
                if (_options.Trace) Emit(ChatEventKind.Log, "← " + Js.Compact(frame));
                await DispatchAsync(frame, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (FrameTooLargeException ex)
        {
            Emit(ChatEventKind.Error, $"server sent an oversized frame: {ex.Message}");
            _handshake.TrySetException(ex);
        }
        catch (Exception ex)
        {
            Emit(ChatEventKind.Error, $"receive loop failed: {ex.GetType().Name}: {ex.Message}");
            _handshake.TrySetException(ex);
        }
        finally
        {
            Connected = false;
            Emit(ChatEventKind.Disconnected, "connection closed");
            foreach (var pending in PendingAcks.Values)
                pending.TrySetException(new IOException("connection closed before ack"));
            _handshake.TrySetException(new IOException("connection closed during handshake"));
        }
    }

    private async Task DispatchAsync(JsonObject frame, CancellationToken ct)
    {
        var kind = Js.Str(frame, "kind");

        switch (kind)
        {
            case "welcome":
                Welcome = frame;
                SessionId = Js.Str(frame, "session");
                Actor = Js.Str(frame, "actor") ?? Actor;
                ResumeToken = Js.Str(frame, "resume_token");
                Effective = Capabilities.EffectiveOf(Js.Get(frame, "capabilities"));
                MaxFrameBytes = Capabilities.MaxFrameBytes(Js.Get(frame, "limits"));
                MaxBodyBytes = Capabilities.MaxBodyBytes(Js.Get(frame, "limits"));
                _binding.MaxFrameBytes = MaxFrameBytes;
                _binding.SetSessionHint(SessionId);
                Emit(ChatEventKind.Handshaked, $"session {SessionId} on peer {Js.Str(frame, "peer")}");
                _handshake.TrySetResult(frame);
                return;

            case "message":
                {
                    var view = ToView(frame);
                    if (view is not null)
                    {
                        TrackSeq(view);
                        lock (_receivedLock) _received.Add(view);

                        if (view.Type == Content.Control)
                        {
                            var op = Js.Str(Js.Get(frame, "body"), "op");
                            Emit(op switch
                            {
                                "typing" => ChatEventKind.Typing,
                                "read" => ChatEventKind.Read,
                                _ => ChatEventKind.Control
                            }, view.Rendered, frame, view);
                        }
                        else
                        {
                            Emit(ChatEventKind.Message, view.Rendered, frame, view);
                        }
                    }
                    return;
                }

            case "ack":
                {
                    var id = Js.Str(frame, "id");
                    if (id is not null && PendingAcks.TryRemove(id, out var waiter))
                        waiter.TrySetResult(frame);
                    TrackAck(frame);
                    Emit(ChatEventKind.Ack, $"ack {id} seq={Js.Long(frame, "seq")}", frame);
                    return;
                }

            case "history":
                {
                    var conv = Js.Str(frame, "conv") ?? "";
                    var messages = Js.ChildArr(frame, "messages");
                    if (messages is not null)
                    {
                        foreach (var node in messages)
                        {
                            if (node is not JsonObject message) continue;
                            var view = ToView(message);
                            if (view is null) continue;
                            TrackSeq(view);
                            lock (_receivedLock) _received.Add(view);
                        }
                    }
                    Emit(ChatEventKind.History,
                        $"history {conv}: {messages?.Count ?? 0} message(s), has_more={Js.Bool(frame, "has_more")}",
                        frame);
                    return;
                }

            case "ping":
                {
                    var pong = new JsonObject { ["v"] = 1, ["kind"] = "pong" };
                    if (Js.Long(frame, "ts") is { } ts) pong["ts"] = ts;
                    await SendAsync(pong, ct).ConfigureAwait(false);
                    return;
                }

            case "pong":
                _lastPongMs = NowMs();
                Emit(ChatEventKind.Pong, "", frame);
                return;

            case "caps":
                Effective = Capabilities.EffectiveOf(Js.Get(frame, "capabilities")) ?? Effective;
                Emit(ChatEventKind.Caps, "capabilities updated", frame);
                return;

            case "keys":
                Emit(ChatEventKind.Keys, $"keys {Js.Str(frame, "op")}", frame);
                return;

            case "error":
                {
                    var code = Js.Str(frame, "code") ?? "?";
                    var message = Js.Str(frame, "message") ?? "";
                    Emit(ChatEventKind.Error, $"{code}: {message}", frame);
                    _handshake.TrySetException(new InvalidOperationException($"server rejected handshake: {code}: {message}"));
                    return;
                }

            default:
                Emit(ChatEventKind.Raw, $"unknown frame kind '{kind}'", frame);
                return;
        }
    }

    private MessageView? ToView(JsonObject frame)
    {
        var conv = Js.Str(frame, "conv");
        var id = Js.Str(frame, "id");
        var type = Js.Str(frame, "type");
        var root = Js.Str(frame, "root");
        if (conv is null || id is null || type is null || root is null) return null;

        var body = Js.Get(frame, "body");
        return new MessageView(
            conv, id,
            Js.Str(frame, "from") ?? "?",
            type, root,
            Js.Long(frame, "seq"),
            Js.Bool(frame, "ephemeral") ?? false,
            Content.Render(type, root, body),
            frame);
    }

    /// <summary>Detects lost and duplicated messages per conversation using (conv, seq) (§3.4).</summary>
    private void TrackSeq(MessageView view)
    {
        if (view.Ephemeral || view.Seq is not { } seq) return;

        // A message we sent ourselves is accounted for by its ack, so it can never be a "gap"
        // even when the server does not echo it back to us.
        if (view.From == Actor)
        {
            LastSeq.AddOrUpdate(view.Conv, seq, (_, last) => Math.Max(last, seq));
            return;
        }

        if (!LastSeq.TryGetValue(view.Conv, out var last))
        {
            if (seq > 1) SeqGaps.AddOrUpdate(view.Conv, (int)(seq - 1), (_, v) => v + (int)(seq - 1));
            LastSeq[view.Conv] = seq;
            return;
        }

        if (seq == last) return; // same seq re-delivered: expected on multi-binding or resume

        if (seq <= last)
        {
            DuplicateSeqs.AddOrUpdate(view.Conv, 1, (_, v) => v + 1);
            return;
        }

        if (seq > last + 1)
        {
            var missing = (int)(seq - last - 1);
            SeqGaps.AddOrUpdate(view.Conv, missing, (_, v) => v + missing);
            Emit(ChatEventKind.Warning, $"{missing} message(s) missing in {view.Conv} ({last} → {seq})");
        }

        LastSeq[view.Conv] = seq;
    }

    /// <summary>Our own accepted messages occupy a seq too, so fold the ack into the cursor.</summary>
    private void TrackAck(JsonObject ack)
    {
        var conv = Js.Str(ack, "conv");
        if (conv is null) return;
        if (Js.Long(ack, "seq") is not { } seq) return;
        LastSeq.AddOrUpdate(conv, seq, (_, last) => Math.Max(last, seq));
    }

    // --------------------------------------------------------------------- send

    public async Task SendAsync(JsonObject frame, CancellationToken ct = default)
    {
        if (_options.Quiet && _options.Trace) { }
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _binding.SendAsync(frame, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Sends a message and waits for its <c>ack</c> (§3.5).</summary>
    public async Task<JsonObject> SendMessageAsync(JsonObject message, CancellationToken ct = default)
    {
        var id = Js.Str(message, "id") ?? throw new ArgumentException("message has no id", nameof(message));
        var waiter = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        PendingAcks[id] = waiter;

        await SendAsync(message, ct).ConfigureAwait(false);

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_options.RequestTimeoutMs);
            await using var registration = timeout.Token.Register(() =>
                waiter.TrySetException(new TimeoutException($"no ack for {id} within {_options.RequestTimeoutMs}ms")));
            return await waiter.Task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            PendingAcks.TryRemove(id, out _);
            throw;
        }
    }

    public Task<JsonObject> SendTextAsync(string text, string? replyTo = null, string? lang = null, CancellationToken ct = default) =>
        SendMessageAsync(Envelope.Text(_options.Conv, Actor, text, lang, replyTo), ct);

    public Task<JsonObject> SendAddressAsync(string url, string? title, CancellationToken ct = default) =>
        SendMessageAsync(Envelope.Build(_options.Conv, Actor, Content.Address, Content.Address,
            Js.Obj(("url", Js.V(url)), ("title", Js.V(title)))), ct);

    public Task<JsonObject> SendImageAsync(string url, string? alt, long? width, long? height, CancellationToken ct = default) =>
        SendMessageAsync(Envelope.Build(_options.Conv, Actor, Content.Image, Content.Image,
            Js.Obj(("url", Js.V(url)), ("alt", Js.V(alt)), ("width", Js.V(width)), ("height", Js.V(height)))), ct);

    public Task<JsonObject> SendInlineImageAsync(byte[] bytes, string mime, string? alt, CancellationToken ct = default)
    {
        var body = Js.Obj(
            ("data", Js.Obj(
                ("base64", Js.V(Convert.ToBase64String(bytes))),
                ("mime", Js.V(mime)),
                ("size", Js.V((long)bytes.Length)),
                ("sha256", Js.V(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)))))),
            ("alt", Js.V(alt)));

        return SendMessageAsync(Envelope.Build(_options.Conv, Actor, Content.Image, Content.Image, body), ct);
    }

    public Task<JsonObject> SendVoiceAsync(string url, long? durationMs, string? transcript, CancellationToken ct = default) =>
        SendMessageAsync(Envelope.Build(_options.Conv, Actor, Content.Voice, Content.Voice,
            Js.Obj(("url", Js.V(url)), ("duration_ms", Js.V(durationMs)), ("transcript", Js.V(transcript)))), ct);

    public Task<JsonObject> SendFileAsync(string url, string? name, long? size, string? mime, CancellationToken ct = default) =>
        SendMessageAsync(Envelope.Build(_options.Conv, Actor, "file", Content.Address,
            Js.Obj(("url", Js.V(url)), ("title", Js.V(name)), ("name", Js.V(name)), ("size", Js.V(size)), ("mime", Js.V(mime)))), ct);

    public Task<JsonObject> SendVideoAsync(string url, string? title, long? durationMs, CancellationToken ct = default) =>
        SendMessageAsync(Envelope.Build(_options.Conv, Actor, "video", Content.Address,
            Js.Obj(("url", Js.V(url)), ("title", Js.V(title)), ("duration_ms", Js.V(durationMs)))), ct);

    public Task<JsonObject> SendExtensionAsync(string type, string root, string typeHash, JsonObject body, CancellationToken ct = default) =>
        SendMessageAsync(Envelope.Build(_options.Conv, Actor, type, root, body, typeHash: typeHash), ct);

    public Task<JsonObject> SendControlAsync(JsonObject control, CancellationToken ct = default) =>
        SendMessageAsync(control, ct);

    public Task<JsonObject> RecallAsync(string targetId, CancellationToken ct = default) =>
        SendMessageAsync(Control.Recall(_options.Conv, Actor, targetId), ct);

    public Task<JsonObject> EditAsync(string targetId, string type, JsonObject body, CancellationToken ct = default) =>
        SendMessageAsync(Control.Edit(_options.Conv, Actor, targetId, type, body), ct);

    /// <summary>Read receipts and typing indicators are not acked (not stored), so they are fire-and-forget.</summary>
    public Task SendReadAsync(long upToSeq, CancellationToken ct = default) =>
        SendAsync(Control.Read(_options.Conv, Actor, upToSeq), ct);

    public Task SendTypingAsync(bool start, CancellationToken ct = default) =>
        SendAsync(Control.Typing(_options.Conv, Actor, start), ct);

    public Task RequestHistoryAsync(string? conv = null, long fromSeq = 0, int limit = 100, CancellationToken ct = default) =>
        SendAsync(new JsonObject
        {
            ["v"] = 1,
            ["kind"] = "history",
            ["conv"] = conv ?? _options.Conv,
            ["from_seq"] = fromSeq,
            ["limit"] = limit
        }, ct);

    public Task SendCapsAsync(JsonObject capabilities, CancellationToken ct = default) =>
        SendAsync(new JsonObject { ["v"] = 1, ["kind"] = "caps", ["capabilities"] = capabilities }, ct);

    public Task SendKeysAsync(JsonObject keysFrame, CancellationToken ct = default) => SendAsync(keysFrame, ct);

    public async Task<long> PingAsync(CancellationToken ct = default)
    {
        var ts = NowMs();
        await SendAsync(new JsonObject { ["v"] = 1, ["kind"] = "ping", ["ts"] = ts }, ct).ConfigureAwait(false);
        return ts;
    }

    public long MillisecondsSincePong => NowMs() - _lastPongMs;

    // -------------------------------------------------------------------- keepalive

    private async Task PingLoopAsync(CancellationToken ct)
    {
        if (_options.PingIntervalMs <= 0) return;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_options.PingIntervalMs, ct).ConfigureAwait(false);
                if (!Connected) return;

                if (MillisecondsSincePong > _options.PingIntervalMs + _options.PongTimeoutMs)
                {
                    Emit(ChatEventKind.Warning,
                        $"no pong for {MillisecondsSincePong}ms; treating the connection as dead (SPEC/08 §8.4)");
                    Connected = false;
                    return;
                }

                await PingAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception)
            {
                return;
            }
        }
    }

    // ----------------------------------------------------------------------- misc

    private void Emit(ChatEventKind kind, string text, JsonObject? frame = null, MessageView? message = null) =>
        Event?.Invoke(new ChatEvent { Kind = kind, Text = text, Frame = frame, Message = message });

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public JsonObject? FindReceived(string messageId)
    {
        lock (_receivedLock) return _received.FirstOrDefault(m => m.Id == messageId)?.Envelope;
    }

    public async Task CloseAsync()
    {
        _cts.Cancel();
        await _binding.CloseAsync().ConfigureAwait(false);
        if (_receiveTask is not null)
            await Task.WhenAny(_receiveTask, Task.Delay(1500)).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        _cts.Dispose();
        _sendLock.Dispose();
        if (_material is not null)
        {
            _material.Identity.Dispose();
            _material.Device.Dispose();
        }
    }
}
