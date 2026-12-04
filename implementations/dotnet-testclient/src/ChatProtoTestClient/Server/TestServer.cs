using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using ChatProto.Bindings;
using ChatProto.Crypto;
using ChatProto.Json;
using ChatProto.Protocol;

namespace ChatProto.Server;

public interface ISessionSink
{
    Task SendAsync(JsonObject frame, CancellationToken ct);
}

/// <summary>TCP sink: the canonical framing (u32 length + UTF-8 JSON).</summary>
public sealed class TcpFrameSink(RawConnection conn) : ISessionSink
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public async Task SendAsync(JsonObject frame, CancellationToken ct)
    {
        var bytes = Wire.Pack(Js.Compact(frame));
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try { await conn.WriteAsync(bytes, ct).ConfigureAwait(false); }
        finally { _writeLock.Release(); }
    }
}

/// <summary>WebSocket sink: one WebSocket message per frame, no length prefix.</summary>
public sealed class WsFrameSink(RawConnection conn) : ISessionSink
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public async Task SendAsync(JsonObject frame, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try { await WsFraming.SendTextAsync(conn, Js.Compact(frame), ct).ConfigureAwait(false); }
        finally { _writeLock.Release(); }
    }
}

/// <summary>
/// HTTP sink: frames produced while a POST is being handled go into that POST's response; frames
/// pushed later (broadcasts) wait in a queue for the next GET long-poll.
/// </summary>
public sealed class HttpSessionSink : ISessionSink
{
    private readonly Channel<JsonObject> _pending = Channel.CreateUnbounded<JsonObject>();
    private readonly SemaphoreSlim _requestLock = new(1, 1);
    private readonly SemaphoreSlim _drainLock = new(1, 1);
    private List<JsonObject>? _capture;

    public async Task<JsonObject[]> ProcessAsync(Func<Task> action, CancellationToken ct)
    {
        await _requestLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _capture = [];
            await action().ConfigureAwait(false);
            var captured = _capture;
            _capture = null;
            return captured.ToArray();
        }
        finally
        {
            _capture = null;
            _requestLock.Release();
        }
    }

    public Task SendAsync(JsonObject frame, CancellationToken ct)
    {
        if (_capture is not null)
        {
            _capture.Add(frame);
            return Task.CompletedTask;
        }

        _pending.Writer.TryWrite(frame);
        return Task.CompletedTask;
    }

    public async Task<(List<JsonObject> Frames, bool HasMore)> DrainAsync(int max, int waitMs, CancellationToken ct)
    {
        await _drainLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var frames = new List<JsonObject>();

            if (waitMs > 0)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(waitMs);
                try
                {
                    if (!await _pending.Reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false))
                        return (frames, false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return (frames, false); // long-poll timed out with nothing to send
                }
            }

            while (frames.Count < max && _pending.Reader.TryRead(out var frame))
                frames.Add(frame);

            var hasMore = _pending.Reader.Count > 0;
            return (frames, hasMore);
        }
        finally
        {
            _drainLock.Release();
        }
    }
}

public sealed class Session
{
    public required string Id { get; init; }
    public required string Peer { get; init; }
    public ISessionSink Sink { get; set; } = null!;
    public string Actor { get; set; } = "anon";
    public string? Device { get; set; }
    public string ResumeToken { get; set; } = "";
    public JsonObject ClientCapabilities { get; set; } = new();
    public JsonObject Effective { get; set; } = new();
    public bool Handshaked { get; set; }
    public long ConnectedAtMs { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public HashSet<string> Conversations { get; } = new(StringComparer.Ordinal);
    public bool Closed { get; set; }

    /// <summary>Set when a write to this session's transport failed; the session stays resumable.</summary>
    public bool SinkFailed { get; set; }
}

/// <summary>
/// A ChatProtocol peer: handshake, capability negotiation, seq allocation, idempotency, control
/// operations, history paging and resume, served over the TCP, WebSocket and HTTP bindings.
/// </summary>
public sealed class TestServer : IAsyncDisposable
{
    private readonly ServerOptions _options;
    private readonly Action<string>? _log;
    private readonly MessageStore _store;
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, JsonObject> _prekeyBundles = new(StringComparer.Ordinal);
    private readonly List<TcpListener> _listeners = [];
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _loops = [];
    private int _sessionCounter;

    private TestServer(ServerOptions options, Action<string>? log, MessageStore store)
    {
        _options = options;
        _log = log;
        _store = store;
    }

    public IReadOnlyList<Endpoint> Endpoints { get; private set; } = [];

    public MessageStore Store => _store;

    public IEnumerable<Session> Sessions => _sessions.Values;

    // ------------------------------------------------------------------ lifecycle

    public static TestServer Start(ServerOptions options, Action<string>? log = null) =>
        Start(options, log, new MessageStore());

    public static TestServer Start(ServerOptions options, Action<string>? log, MessageStore store)
    {
        var server = new TestServer(options, log, store);
        server.Bind();
        return server;
    }

    private void Bind()
    {
        var endpoints = new List<Endpoint>();
        var address = IPAddress.Parse(_options.Host);

        if (_options.EnableTcp)
        {
            var listener = new TcpListener(address, _options.TcpPort);
            listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            listener.Start();
            _listeners.Add(listener);
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            endpoints.Add(new Endpoint(BindingKind.Tcp, _options.Host, port, ""));
            _loops.Add(Task.Run(() => AcceptLoopAsync(listener, ConnectionKind.Tcp, _cts.Token)));
            _log?.Invoke($"[tcp]  listening on {_options.Host}:{port}");
        }

        if (_options.EnableWebSocket || _options.EnableHttp)
        {
            var listener = new TcpListener(address, _options.HttpPort);
            listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            listener.Start();
            _listeners.Add(listener);
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            if (_options.EnableWebSocket)
                endpoints.Add(new Endpoint(BindingKind.WebSocket, _options.Host, port, "/chat"));
            if (_options.EnableHttp)
                endpoints.Add(new Endpoint(BindingKind.Http, _options.Host, port, "/chat"));

            _loops.Add(Task.Run(() => AcceptLoopAsync(listener, ConnectionKind.HttpOrWs, _cts.Token)));
            _log?.Invoke($"[http] listening on {_options.Host}:{port}  (ws path /chat, http path /chat/frames)");
        }

        Endpoints = endpoints;
    }

    private enum ConnectionKind { Tcp, HttpOrWs }

    private async Task AcceptLoopAsync(TcpListener listener, ConnectionKind kind, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (Exception ex)
            {
                _log?.Invoke($"[accept] {ex.GetType().Name}: {ex.Message}");
                continue;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    if (kind == ConnectionKind.Tcp) await HandleTcpConnectionAsync(client, ct).ConfigureAwait(false);
                    else await HandleHttpConnectionAsync(client, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    _log?.Invoke($"[conn] {ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    try { client.Dispose(); } catch (Exception) { }
                }
            }, ct);
        }
    }

    // ------------------------------------------------------------------ TCP session

    private async Task HandleTcpConnectionAsync(TcpClient client, CancellationToken ct)
    {
        client.NoDelay = true;
        await using var stream = client.GetStream();
        var conn = new RawConnection(stream);
        var sink = new TcpFrameSink(conn);

        while (!ct.IsCancellationRequested)
        {
            byte[]? payload;
            try
            {
                payload = await Wire.ReadPayloadAsync(stream, _options.MaxFrameBytes, ct).ConfigureAwait(false);
            }
            catch (FrameTooLargeException ex)
            {
                // §8.10: do not read the oversized payload, answer and close.
                await sink.SendAsync(Error(null, "frame_too_large",
                    $"declared frame length {ex.Length} exceeds max_frame_bytes {ex.Limit}"), ct).ConfigureAwait(false);
                return;
            }
            catch (Exception) { return; }

            if (payload is null) return;

            JsonObject frame;
            try
            {
                frame = Wire.DecodeJson(payload);
            }
            catch (MalformedFrameException ex)
            {
                await sink.SendAsync(Error(null, "malformed_frame", ex.Message), ct).ConfigureAwait(false);
                continue;
            }

            if (!await RouteAsync(sink, frame, kind: "tcp", ct).ConfigureAwait(false)) return;
        }
    }

    // --------------------------------------------------------------- HTTP + WS

    private async Task HandleHttpConnectionAsync(TcpClient client, CancellationToken ct)
    {
        client.NoDelay = true;
        await using var stream = client.GetStream();
        var conn = new RawConnection(stream);

        while (!ct.IsCancellationRequested)
        {
            HttpRequest? request;
            try
            {
                // A POST body carries whole frames, and a hello can carry an identity document with
                // post-quantum keys and signatures, so the cap is the frame limit — not max_body_bytes.
                var requestBodyLimit = (int)Math.Min(
                    Math.Max(_options.MaxFrameBytes, _options.MaxBodyBytes),
                    32L * 1024 * 1024);
                request = await HttpRequest.ReadAsync(conn, requestBodyLimit, ct).ConfigureAwait(false);
            }
            catch (Exception) { return; }

            if (request is null) return;

            if (request.BodyTooLarge)
            {
                await HttpResponses.WriteJsonAsync(conn, 413, "Payload Too Large",
                    """{"error":"body_too_large","message":"request body exceeded the limit"}""", ct).ConfigureAwait(false);
                return;
            }

            if (WsFraming.IsUpgradeRequest(request))
            {
                await HandleWebSocketAsync(conn, request, ct).ConfigureAwait(false);
                return;
            }

            await HandleHttpRequestAsync(conn, request, ct).ConfigureAwait(false);
        }
    }

    private async Task HandleWebSocketAsync(RawConnection conn, HttpRequest request, CancellationToken ct)
    {
        await WsFraming.WriteHandshakeAsync(conn, request, ct).ConfigureAwait(false);
        var sink = new WsFrameSink(conn);

        while (!ct.IsCancellationRequested)
        {
            byte[]? message;
            try
            {
                message = await WsFraming.ReadMessageAsync(conn, _options.MaxFrameBytes, ct).ConfigureAwait(false);
            }
            catch (FrameTooLargeException ex)
            {
                await sink.SendAsync(Error(null, "frame_too_large",
                    $"frame length {ex.Length} exceeds max_frame_bytes {ex.Limit}"), ct).ConfigureAwait(false);
                await WsFraming.SendCloseAsync(conn, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception) { return; }

            if (message is null)
            {
                await WsFraming.SendCloseAsync(conn, ct).ConfigureAwait(false);
                return;
            }

            JsonObject frame;
            try
            {
                frame = JsonNode.Parse(Encoding.UTF8.GetString(message)) as JsonObject
                        ?? throw new MalformedFrameException("frame top level must be a JSON object");
            }
            catch (Exception)
            {
                await sink.SendAsync(Error(null, "malformed_frame", "frame is not a JSON object"), ct).ConfigureAwait(false);
                continue;
            }

            if (!await RouteAsync(sink, frame, kind: "ws", ct).ConfigureAwait(false)) return;
        }
    }

    private async Task HandleHttpRequestAsync(RawConnection conn, HttpRequest request, CancellationToken ct)
    {
        var path = request.Path.TrimEnd('/');

        if (!path.EndsWith("/chat/frames", StringComparison.OrdinalIgnoreCase))
        {
            await HttpResponses.WriteJsonAsync(conn, 404, "Not Found",
                """{"error":"not_found","message":"use /chat/frames"}""", ct).ConfigureAwait(false);
            return;
        }

        if (request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            await HandleHttpPollAsync(conn, request, ct).ConfigureAwait(false);
            return;
        }

        if (!request.Method.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            await HttpResponses.WriteJsonAsync(conn, 405, "Method Not Allowed",
                """{"error":"method_not_allowed","message":"use POST or GET"}""", ct).ConfigureAwait(false);
            return;
        }

        await HandleHttpPostAsync(conn, request, ct).ConfigureAwait(false);
    }

    private async Task HandleHttpPostAsync(RawConnection conn, HttpRequest request, CancellationToken ct)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(Encoding.UTF8.GetString(request.Body)); }
        catch (Exception)
        {
            await HttpResponses.WriteJsonAsync(conn, 400, "Bad Request",
                """{"error":"malformed_frame","message":"body is not valid JSON"}""", ct).ConfigureAwait(false);
            return;
        }

        var frames = node switch
        {
            JsonArray array => array.OfType<JsonObject>().ToList(),
            JsonObject single => [single],
            _ => []
        };

        if (frames.Count == 0)
        {
            await HttpResponses.WriteJsonAsync(conn, 400, "Bad Request",
                """{"error":"malformed_frame","message":"body must be a frame object or an array of frames"}""", ct).ConfigureAwait(false);
            return;
        }

        // The hello POST creates the session; later POSTs address it.
        var sessionId = request.Header("X-ChatProto-Session") ?? request.QueryValue("session");
        HttpSessionSink? sink = null;

        if (frames[0] is { } first && Js.Str(first, "kind") == "hello")
        {
            var session = CreateSession(new HttpSessionSink(), out sink);
            sessionId = session.Id;
        }
        else if (sessionId is null || !_sessions.TryGetValue(sessionId, out var existing) ||
                 existing.Sink is not HttpSessionSink httpSink)
        {
            await HttpResponses.WriteJsonAsync(conn, 409, "Conflict",
                """{"error":"handshake_required","message":"POST hello first or pass X-ChatProto-Session"}""", ct).ConfigureAwait(false);
            return;
        }
        else
        {
            sink = httpSink;
        }

        if (sink is null)
        {
            await HttpResponses.WriteJsonAsync(conn, 500, "Internal Server Error",
                """{"error":"internal","message":"no session sink"}""", ct).ConfigureAwait(false);
            return;
        }

        var outgoing = await sink.ProcessAsync(async () =>
        {
            foreach (var frame in frames)
            {
                if (!await RouteAsync(sink, frame, kind: "http", ct).ConfigureAwait(false)) break;
            }
        }, ct).ConfigureAwait(false);

        var response = new JsonArray();
        foreach (var frame in outgoing) response.Add(frame.DeepClone());

        var head = new StringBuilder()
            .Append("HTTP/1.1 200 OK\r\n")
            .Append("Content-Type: application/json; charset=utf-8\r\n")
            .Append("Cache-Control: no-store\r\n")
            .Append("Connection: keep-alive\r\n")
            .Append("X-ChatProto-Session: ").Append(sessionId).Append("\r\n");

        var body = Encoding.UTF8.GetBytes(Js.Compact(response));
        head.Append("Content-Length: ").Append(body.Length).Append("\r\n\r\n");

        await conn.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), ct).ConfigureAwait(false);
        await conn.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private async Task HandleHttpPollAsync(RawConnection conn, HttpRequest request, CancellationToken ct)
    {
        var sessionId = request.QueryValue("session") ?? request.QueryValue("cursor");
        if (sessionId is null || !_sessions.TryGetValue(sessionId, out var session) ||
            session.Sink is not HttpSessionSink sink)
        {
            await HttpResponses.WriteJsonAsync(conn, 200, "OK",
                """{"frames":[],"cursor":null,"has_more":false}""", ct).ConfigureAwait(false);
            return;
        }

        var wait = Math.Clamp(int.TryParse(request.QueryValue("wait"), out var w) ? w : 0, 0, 60_000);
        var max = Math.Clamp(int.TryParse(request.QueryValue("max"), out var m) ? m : 100, 1, 500);

        var (frames, hasMore) = await sink.DrainAsync(max, wait, ct).ConfigureAwait(false);

        var array = new JsonArray();
        foreach (var frame in frames) array.Add(frame.DeepClone());

        var payload = new JsonObject
        {
            ["frames"] = array,
            ["cursor"] = session.Id,
            ["has_more"] = hasMore
        };

        await HttpResponses.WriteJsonAsync(conn, 200, "OK", Js.Compact(payload), ct).ConfigureAwait(false);
    }

    // -------------------------------------------------------------------- routing

    private Session CreateSession(ISessionSink sink, out HttpSessionSink? httpSink)
    {
        httpSink = sink as HttpSessionSink;
        var id = $"s_{(uint)Interlocked.Increment(ref _sessionCounter):x4}{Random.Shared.Next(0x100, 0xfff):x3}";
        var session = new Session
        {
            Id = id,
            Peer = _options.Peer,
            Sink = sink,
            ResumeToken = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16))
        };
        _sessions[id] = session;
        return session;
    }

    /// <summary>Routes one inbound frame. Returns false when the connection should be closed.</summary>
    private async Task<bool> RouteAsync(ISessionSink sink, JsonObject frame, string kind, CancellationToken ct)
    {
        if (_options.LatencyMs > 0)
            await Task.Delay(_options.LatencyMs, ct).ConfigureAwait(false);

        var frameKind = Js.Str(frame, "kind");
        if (_options.Verbose)
            _log?.Invoke($"[{kind} <-] {Abbreviate(Js.Compact(frame))}");

        // The session bound to this sink, if it was established by an earlier hello.
        var session = FindSessionBySink(sink);

        if (frameKind == "hello")
        {
            var (newSession, close) = await HandleHelloAsync(sink, frame, ct).ConfigureAwait(false);
            return !close;
        }

        if (session is null || !session.Handshaked)
        {
            // §8.3: before the handshake only hello/welcome/error are allowed.
            await sink.SendAsync(Error(null, "handshake_required", "send hello before other frames"), ct).ConfigureAwait(false);
            return true;
        }

        switch (frameKind)
        {
            case "message":
                await HandleMessageAsync(session, frame, ct).ConfigureAwait(false);
                return true;

            case "ping":
                {
                    var pong = new JsonObject { ["v"] = 1, ["kind"] = "pong" };
                    if (Js.Long(frame, "ts") is { } ts) pong["ts"] = ts;
                    await session.Sink.SendAsync(pong, ct).ConfigureAwait(false);
                    return true;
                }

            case "pong":
                return true;

            case "history":
                await HandleHistoryRequestAsync(session, frame, ct).ConfigureAwait(false);
                return true;

            case "caps":
                session.ClientCapabilities = Js.ChildObj(frame, "capabilities") ?? new JsonObject();
                session.Effective = ComputeEffective(session.ClientCapabilities);
                await session.Sink.SendAsync(new JsonObject
                {
                    ["v"] = 1,
                    ["kind"] = "caps",
                    ["capabilities"] = new JsonObject
                    {
                        ["server"] = _options.ServerCapabilities(),
                        ["client"] = session.ClientCapabilities.DeepClone(),
                        ["effective"] = session.Effective.DeepClone()
                    }
                }, ct).ConfigureAwait(false);
                return true;

            case "keys":
                await HandleKeysAsync(session, frame, ct).ConfigureAwait(false);
                return true;

            case "ack":
                await session.Sink.SendAsync(Error(frame, "unexpected_frame",
                    "ack is server-to-client; clients must not send it"), ct).ConfigureAwait(false);
                return true;

            case "welcome":
                await session.Sink.SendAsync(Error(frame, "unexpected_frame", "welcome is server-to-client"), ct).ConfigureAwait(false);
                return true;

            case null:
                await session.Sink.SendAsync(Error(frame, "malformed_frame", "frame has no kind"), ct).ConfigureAwait(false);
                return true;

            default:
                // §8.10: unknown kind -> error, connection stays open.
                await session.Sink.SendAsync(Error(frame, "unknown_kind", $"unsupported frame kind '{frameKind}'"), ct).ConfigureAwait(false);
                return true;
        }
    }

    private Session? FindSessionBySink(ISessionSink sink)
    {
        foreach (var session in _sessions.Values)
            if (ReferenceEquals(session.Sink, sink)) return session;
        return null;
    }

    // ------------------------------------------------------------------ handshake

    private async Task<(Session? Session, bool Close)> HandleHelloAsync(ISessionSink sink, JsonObject hello, CancellationToken ct)
    {
        var version = Js.Long(hello, "v") ?? 0;
        if (version != 1)
        {
            await sink.SendAsync(Error(hello, "unsupported_version", $"protocol version {version} is not supported"), ct).ConfigureAwait(false);
            return (null, true);
        }

        var clientCaps = Js.ChildObj(hello, "capabilities") ?? new JsonObject();

        // A session may already exist for this sink (re-hello) — reuse it if a resume token matches.
        var existing = FindSessionBySink(sink);

        // ----- capability sanity (§7.2: an implementation MUST declare all five roots)
        var roots = Js.ChildArr(Js.ChildObj(clientCaps, "types"), "roots");
        if (roots is not null && !_options.Lax)
        {
            var declared = roots.Select(n => n?.GetValue<string>()).Where(s => s is not null).ToHashSet();
            var missing = Content.Roots.Where(r => !declared.Contains(r)).ToList();
            if (missing.Count > 0)
            {
                await sink.SendAsync(Error(hello, "invalid_capabilities",
                    $"types.roots MUST declare all five root types; missing {string.Join(", ", missing)}"), ct).ConfigureAwait(false);
                return (null, true);
            }
        }

        // ----- auth (§11.3)
        var actor = Js.Str(Js.ChildObj(hello, "client"), "actor") ?? Js.Str(hello, "actor") ?? "anon";
        string? device = null;

        if (Js.ChildObj(hello, "auth") is { } auth)
        {
            var check = VerifyAuth(hello, auth);
            if (!check.Ok)
            {
                await sink.SendAsync(Error(hello, "unauthorized", check.Error), ct).ConfigureAwait(false);
                return (null, true);
            }
            actor = check.Actor;
            device = check.Device;
        }
        else if (_options.RequireAuth)
        {
            await sink.SendAsync(Error(hello, "unauthorized", "this server requires auth"), ct).ConfigureAwait(false);
            return (null, true);
        }

        // ----- resume (§8.6)
        JsonArray? backfill = null;
        if (Js.ChildObj(hello, "resume") is { } resume)
        {
            var token = Js.Str(resume, "token");
            var target = _sessions.Values.FirstOrDefault(s => !s.Closed && s.ResumeToken == token);

            if (target is null)
            {
                // §8.6: an unknown or expired token means the client must do a full sync.
                await sink.SendAsync(Error(hello, "resume_expired",
                    "resume token is unknown or expired; do a full sync"), ct).ConfigureAwait(false);
                return (null, true);
            }

            // Drop the throwaway session this connection created before we knew it was a resume.
            if (existing is not null && !ReferenceEquals(existing, target))
            {
                existing.Closed = true;
                _sessions.TryRemove(existing.Id, out _);
            }

            target.Sink = sink; // reattach to the new connection/queue
            target.Closed = false;
            target.SinkFailed = false;
            target.Handshaked = true;
            backfill = BuildResumeBackfill(target, Js.ChildObj(resume, "cursors"));
            _log?.Invoke($"[resume] session {target.Id} resumed, {backfill.Count} frame(s) backfilled");

            await SendWelcomeAsync(target, clientCaps, ct).ConfigureAwait(false);
            foreach (var frame in backfill)
                await target.Sink.SendAsync(frame!.DeepClone().AsObject(), ct).ConfigureAwait(false);
            return (target, false);
        }

        // ----- new session
        if (existing is not null)
        {
            existing.Closed = true;
            _sessions.TryRemove(existing.Id, out _);
        }

        var session = CreateSession(sink, out _);
        session.Actor = actor;
        session.Device = device;
        session.ClientCapabilities = clientCaps;
        session.Effective = ComputeEffective(clientCaps);
        session.Handshaked = true;

        // Optional convenience: pre-subscribe to conversations.
        if (Js.ChildArr(Js.ChildObj(hello, "client"), "convs") is { } convs)
            foreach (var conv in convs)
                if (conv?.GetValue<string>() is { Length: > 0 } c)
                    session.Conversations.Add(c);

        await SendWelcomeAsync(session, clientCaps, ct).ConfigureAwait(false);
        _log?.Invoke($"[hello] session {session.Id} peer={session.Peer} actor={session.Actor} device={session.Device ?? "-"}");
        return (session, false);
    }

    private async Task SendWelcomeAsync(Session session, JsonObject clientCaps, CancellationToken ct)
    {
        var welcome = new JsonObject
        {
            ["v"] = 1,
            ["kind"] = "welcome",
            ["peer"] = session.Peer,
            ["session"] = session.Id,
            ["actor"] = session.Actor,
            ["capabilities"] = new JsonObject
            {
                ["server"] = _options.ServerCapabilities(),
                ["client"] = clientCaps.DeepClone(),
                ["effective"] = session.Effective.DeepClone()
            },
            ["limits"] = _options.Limits(),
            ["resume_token"] = session.ResumeToken
        };

        await session.Sink.SendAsync(welcome, ct).ConfigureAwait(false);
    }

    private sealed record AuthCheck(bool Ok, string Actor, string? Device, string Error);

    /// <summary>
    /// Verifies the hello auth object (SPEC/11 §11.3). This test client also ships its identity
    /// document inside the hello, so the server can walk the whole chain in one round trip instead
    /// of asking for the document separately.
    /// </summary>
    private AuthCheck VerifyAuth(JsonObject hello, JsonObject auth)
    {
        var device = Js.Str(auth, "device");
        var claimedActor = Js.Str(auth, "actor") ?? "";

        if (device is null) return new AuthCheck(false, "", null, "auth.device is required");

        var document = Js.ChildObj(hello, "identity_document");
        if (document is not null)
        {
            if (!Identity.VerifyIdentityDocument(document, out var documentError))
                return new AuthCheck(false, "", device, documentError);

            if (Js.Str(document, "actor") != claimedActor)
                return new AuthCheck(false, "", device, "auth.actor does not match the identity document");

            if (Js.ChildObj(document, "identity_key") is not { } identityKey)
                return new AuthCheck(false, "", device, "identity document has no identity_key");

            var certificate = (Js.ChildArr(document, "devices") ?? [])
                .OfType<JsonObject>()
                .FirstOrDefault(c => Js.Str(c, "device") == device);

            if (certificate is null)
                return new AuthCheck(false, "", device, $"identity document has no certificate for device {device}");

            if (!Device.VerifyCertificate(certificate, identityKey, out var certificateError))
                return new AuthCheck(false, "", device, certificateError);

            if (Js.ChildObj(certificate, "device_key") is not { } deviceKey)
                return new AuthCheck(false, "", device, "device certificate has no device_key");

            if (!VerifyAuthSignature(auth, deviceKey, out var authError))
                return new AuthCheck(false, "", device, authError);

            return new AuthCheck(true, claimedActor, device, "");
        }

        // No document means the chain cannot be verified at all.
        if (_options.RequireAuth)
            return new AuthCheck(false, "", device, "cannot verify auth without an identity_document in hello");

        if (Js.ChildObj(hello, "client_device_key") is { } inlineKey)
        {
            if (!VerifyAuthSignature(auth, inlineKey, out var inlineError))
                return new AuthCheck(false, "", device, "auth signature does not verify against client_device_key: " + inlineError);
            return new AuthCheck(true, claimedActor, device, "");
        }

        _log?.Invoke($"[auth] unverified auth accepted for {claimedActor}");
        return new AuthCheck(true, claimedActor, device, "");
    }

    private static long? CursorOf(JsonNode? node) => Js.AsLong(node);

    /// <summary>
    /// Verifies the device signature over the auth AAD. SPEC/11 §11.3 uses "peer_or_empty", and a
    /// client cannot know the peer id before it receives <c>welcome</c>, so the peer-bound form is
    /// tried first and the empty-peer form is accepted as the pre-handshake variant.
    /// </summary>
    private bool VerifyAuthSignature(JsonObject auth, JsonObject deviceKey, out string error)
    {
        if (Auth.Verify(auth, deviceKey, _options.Peer, 1, _options.AuthTimestampWindowMs, out error))
            return true;

        var peerBoundError = error;
        if (Auth.Verify(auth, deviceKey, null, 1, _options.AuthTimestampWindowMs, out var emptyError))
        {
            _log?.Invoke("[auth] signature verified with the empty-peer variant (peer not known yet)");
            error = "";
            return true;
        }

        error = $"peer-bound: {peerBoundError}; empty-peer: {emptyError}";
        return false;
    }

    private JsonArray BuildResumeBackfill(Session session, JsonObject? cursors)
    {
        var frames = new JsonArray();
        if (cursors is null) return frames;

        foreach (var (conv, node) in cursors)
        {
            if (CursorOf(node) is not { } cursor) continue;

            var (messages, hasMore) = _store.History(conv, cursor, 200);
            if (messages.Count == 0) continue;

            var array = new JsonArray();
            foreach (var message in messages) array.Add(message);

            frames.Add(new JsonObject
            {
                ["v"] = 1,
                ["kind"] = "history",
                ["conv"] = conv,
                ["messages"] = array,
                ["has_more"] = hasMore
            });
        }

        return frames;
    }

    // ---------------------------------------------------------------- capabilities

    private JsonObject ComputeEffective(JsonObject clientCaps)
    {
        var clientDerived = Js.ChildArr(Js.ChildObj(clientCaps, "types"), "derived")?
            .Select(n => n?.GetValue<string>()).Where(s => s is not null).ToHashSet() ?? [];

        var derived = new JsonArray();
        foreach (var name in Content.StandardDerived.Keys.Where(clientDerived.Contains))
            derived.Add(name);

        // Extensions are usable only when name AND hash agree (§6.5).
        var extensions = new JsonObject();
        var clientExtensions = Js.ChildObj(Js.ChildObj(clientCaps, "types"), "extensions");
        var serverExtensions = Js.ChildObj(_options.ServerCapabilities()["types"], "extensions");
        if (clientExtensions is not null && serverExtensions is not null)
        {
            foreach (var (name, clientHash) in clientExtensions)
            {
                if (Js.Get(serverExtensions, name) is JsonValue serverHash &&
                    Js.Str(serverExtensions, name) == Js.Compact(clientHash).Trim('"'))
                {
                    extensions[name] = Js.Compact(clientHash).Trim('"');
                }
            }
        }

        return new JsonObject
        {
            ["types"] = new JsonObject
            {
                // §7.3: root types can never be negotiated away.
                ["roots"] = Js.Arr(Content.Roots),
                ["derived"] = derived,
                ["extensions"] = extensions
            },
            ["features"] = new JsonObject
            {
                ["recall"] = new JsonObject { ["max_age_ms"] = _options.RecallMaxAgeMs },
                ["edit"] = Capabilities.SupportsFeature(clientCaps, "edit"),
                ["reply"] = Capabilities.SupportsFeature(clientCaps, "reply"),
                ["read"] = "aggregate",
                ["typing"] = Capabilities.SupportsFeature(clientCaps, "typing"),
                ["mentions"] = Capabilities.SupportsFeature(clientCaps, "mentions"),
                ["resume"] = Capabilities.SupportsFeature(clientCaps, "resume")
            },
            ["conversations"] = new JsonObject
            {
                ["kinds"] = Js.Arr(["direct", "group"]),
                ["history"] = new JsonObject { ["page_size_max"] = 100 },
                ["group"] = new JsonObject { ["max_participants"] = 500 }
            },
            ["confidentiality"] = "plaintext",
            ["encodings"] = Js.Arr(["json"]),
            ["transports"] = _options.ServerCapabilities()["transports"]!.DeepClone()
        };
    }

    // ------------------------------------------------------------------- messages

    private static bool IsPersisted(JsonObject message)
    {
        var type = Js.Str(message, "type");
        if (type == Content.Control)
        {
            var op = Js.Str(Js.Get(message, "body"), "op");
            if (op is not null && Control.IsStandardOp(op)) return Control.IsStoredOp(op);
            return !(Js.Bool(message, "ephemeral") ?? false);
        }
        return !(Js.Bool(message, "ephemeral") ?? false);
    }

    private async Task HandleMessageAsync(Session session, JsonObject message, CancellationToken ct)
    {
        var conv = Js.Str(message, "conv");
        var id = Js.Str(message, "id");

        if (conv is null || id is null)
        {
            await session.Sink.SendAsync(Error(message, "invalid_message", "conv and id are required"), ct).ConfigureAwait(false);
            return;
        }

        // §7.7: body size limit.
        var bodyText = Js.Compact(Js.Get(message, "body"));
        if (Encoding.UTF8.GetByteCount(bodyText) > _options.MaxBodyBytes)
        {
            await session.Sink.SendAsync(Error(message, "body_too_large",
                $"body is {Encoding.UTF8.GetByteCount(bodyText)} bytes, limit is {_options.MaxBodyBytes}"), ct).ConfigureAwait(false);
            return;
        }

        // §3.2 envelope validation.
        var errors = Envelope.Validate(message, serverToClient: false);
        if (errors.Count > 0)
        {
            if (!_options.Lax)
            {
                await session.Sink.SendAsync(Error(message, "invalid_message",
                    string.Join("; ", errors.Select(e => e.ToString()))), ct).ConfigureAwait(false);
                return;
            }
            _log?.Invoke($"[lax] accepted invalid message: {string.Join("; ", errors.Select(e => e.ToString()))}");
        }

        // Server-side `from` binding: with auth the sender may only speak for its own actor.
        if (session.Actor != "anon" && Js.Str(message, "from") != session.Actor && !_options.Lax)
        {
            await session.Sink.SendAsync(Error(message, "forbidden",
                $"'from' must be the authenticated actor {session.Actor}"), ct).ConfigureAwait(false);
            return;
        }

        session.Conversations.Add(conv);

        // Control preconditions (§5.4, §5.5) are checked BEFORE the message is accepted, so a
        // rejected operation is answered with `error` rather than `ack`. An ack means the server
        // persisted the message and assigned a seq (§3.5), which must not happen for an operation
        // it is going to refuse.
        if (Js.Str(message, "type") == Content.Control &&
            !await ValidateControlAsync(session, message, conv, ct).ConfigureAwait(false))
        {
            return;
        }

        var persists = IsPersisted(message);
        var result = _store.Append(message, persists, conv);

        // §3.3: the ack always reports the seq assigned on first acceptance.
        await session.Sink.SendAsync(result.Ack, ct).ConfigureAwait(false);

        if (result.Duplicate)
        {
            _log?.Invoke($"[idempotent] duplicate id {id} in {conv}, re-acked seq={result.Ack["seq"]}");
            return;
        }

        // Control operation side effects (§5).
        if (Js.Str(message, "type") == Content.Control)
            ApplyControl(session, message, conv);

        // Broadcast the accepted message to the conversation's other sessions (§2.5).
        await BroadcastAsync(conv, message, session, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates a control operation's preconditions without mutating anything. Returns false when
    /// an error frame was sent and the message must not be acked.
    /// </summary>
    private async Task<bool> ValidateControlAsync(Session session, JsonObject message, string conv, CancellationToken ct)
    {
        var body = Js.Get(message, "body");
        var op = Js.Str(body, "op");

        switch (op)
        {
            case "recall":
                {
                    var targetId = Js.Str(body, "target");
                    if (targetId is null) return true; // shape errors are already reported by Envelope.Validate

                    var target = _store.Lookup(conv, targetId);
                    if (target is null)
                    {
                        await session.Sink.SendAsync(Error(message, "not_found",
                            $"no message {targetId} in {conv}"), ct).ConfigureAwait(false);
                        return false;
                    }

                    if (target.Recalled)
                    {
                        await session.Sink.SendAsync(Error(message, "already_recalled",
                            $"{targetId} is already recalled"), ct).ConfigureAwait(false);
                        return false;
                    }

                    // §5.4: the recall window is a server-enforced capability.
                    if (Js.Long(target.Envelope, "ts") is { } sentAt &&
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - sentAt > _options.RecallMaxAgeMs)
                    {
                        await session.Sink.SendAsync(Error(message, "recall_expired",
                            $"message is older than {_options.RecallMaxAgeMs}ms"), ct).ConfigureAwait(false);
                        return false;
                    }

                    // §5.4: authorisation is decided by the server from identity. Here a sender may
                    // recall its own message; richer policies belong to a real deployment.
                    if (Js.Str(target.Envelope, "from") != Js.Str(message, "from") && !_options.Lax)
                    {
                        await session.Sink.SendAsync(Error(message, "forbidden",
                            "cannot recall a message you did not send"), ct).ConfigureAwait(false);
                        return false;
                    }

                    return true;
                }

            case "edit":
                {
                    var targetId = Js.Str(body, "target");
                    var newType = Js.Str(body, "type");
                    if (targetId is null || newType is null) return true;

                    var target = _store.Lookup(conv, targetId);
                    if (target is null)
                    {
                        await session.Sink.SendAsync(Error(message, "not_found",
                            $"no message {targetId} in {conv}"), ct).ConfigureAwait(false);
                        return false;
                    }

                    if (target.Recalled)
                    {
                        await session.Sink.SendAsync(Error(message, "already_recalled",
                            "recalled messages cannot be edited"), ct).ConfigureAwait(false);
                        return false;
                    }

                    // §5.5: an edit may not change the message's root type.
                    var targetRoot = Js.Str(target.Envelope, "root");
                    if (newType != targetRoot && newType != Js.Str(target.Envelope, "type") && !_options.Lax)
                    {
                        await session.Sink.SendAsync(Error(message, "invalid_edit",
                            $"edit type '{newType}' must match the message root '{targetRoot}'"), ct).ConfigureAwait(false);
                        return false;
                    }

                    return true;
                }

            default:
                return true;
        }
    }

    private void ApplyControl(Session session, JsonObject message, string conv)
    {
        var body = Js.Get(message, "body");
        var op = Js.Str(body, "op");
        if (op is null) return;

        switch (op)
        {
            case "recall":
                {
                    // Preconditions were verified by ValidateControlAsync before the ack.
                    var targetId = Js.Str(body, "target");
                    if (targetId is null) return;

                    if (_store.TryRecall(conv, targetId, out _))
                        _log?.Invoke($"[recall] {targetId} in {conv}");
                    return;
                }

            case "edit":
                {
                    var targetId = Js.Str(body, "target");
                    var newBody = Js.Get(body, "body");
                    if (targetId is null || newBody is null) return;

                    var target = _store.Lookup(conv, targetId);
                    if (target is null || target.Recalled) return;

                    target.Envelope["body"] = newBody.DeepClone();
                    target.EditedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    _log?.Invoke($"[edit] {targetId} in {conv}");
                    return;
                }

            case "read":
                {
                    var upTo = Js.Long(body, "up_to_seq");
                    if (upTo is null) return;

                    var actor = Js.Str(message, "from") ?? session.Actor;
                    _store.MarkRead(conv, actor, upTo.Value);
                    var (readers, participants) = _store.ReadAggregate(conv, upTo.Value);

                    // §5.6: the server broadcasts the aggregate, never per-member detail. Rewrite
                    // the body in place so the single broadcast in HandleMessageAsync carries it.
                    message["body"] = new JsonObject
                    {
                        ["op"] = "read",
                        ["up_to_seq"] = upTo.Value,
                        ["aggregate"] = new JsonObject
                        {
                            ["readers"] = readers,
                            ["participants"] = participants
                        }
                    };

                    _log?.Invoke($"[read] {conv} up_to={upTo} aggregate {readers}/{participants}");
                    return;
                }

            case "typing":
                // Ephemeral: never stored, never sequenced (§5.7).
                return;

            case "delivered":
                return;

            default:
                // §5.8/5.9: unknown ops are carried, not interpreted.
                _log?.Invoke($"[control] unhandled op '{op}' in {conv}");
                return;
        }
    }

    private async Task BroadcastAsync(string conv, JsonObject message, Session origin, CancellationToken ct)
    {
        foreach (var session in _sessions.Values)
        {
            if (session.Closed || session.SinkFailed || !session.Handshaked) continue;
            if (!session.Conversations.Contains(conv)) continue;
            if (ReferenceEquals(session, origin) && !_options.EchoToSender) continue;

            var copy = message.DeepClone().AsObject();
            try
            {
                await session.Sink.SendAsync(copy, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The transport is gone, but the session state stays so a resume can reattach.
                _log?.Invoke($"[broadcast] {session.Id} unreachable: {ex.GetType().Name}");
                session.SinkFailed = true;
            }
        }
    }

    // -------------------------------------------------------------- history / keys

    private async Task HandleHistoryRequestAsync(Session session, JsonObject request, CancellationToken ct)
    {
        var conv = Js.Str(request, "conv");
        if (conv is null)
        {
            await session.Sink.SendAsync(Error(request, "invalid_history", "conv is required"), ct).ConfigureAwait(false);
            return;
        }

        session.Conversations.Add(conv);

        var fromSeq = Js.Long(request, "from_seq") ?? 0;
        var limit = (int)Math.Clamp(Js.Long(request, "limit") ?? 100, 1, 500);
        var (messages, hasMore) = _store.History(conv, fromSeq, limit);

        var array = new JsonArray();
        foreach (var message in messages) array.Add(message);

        await session.Sink.SendAsync(new JsonObject
        {
            ["v"] = 1,
            ["kind"] = "history",
            ["conv"] = conv,
            ["messages"] = array,
            ["has_more"] = hasMore
        }, ct).ConfigureAwait(false);
    }

    private async Task HandleKeysAsync(Session session, JsonObject request, CancellationToken ct)
    {
        var op = Js.Str(request, "op");

        switch (op)
        {
            case "publish":
                foreach (var bundle in (Js.ChildArr(request, "bundles") ?? []).OfType<JsonObject>())
                {
                    var device = Js.Str(bundle, "device");
                    if (device is null) continue;
                    _prekeyBundles[device] = bundle.DeepClone().AsObject();
                }
                _log?.Invoke($"[keys] published {_prekeyBundles.Count} bundle(s)");
                return;

            case "fetch":
                {
                    var wanted = Js.ChildArr(request, "devices")?.Select(n => n?.GetValue<string>()).Where(s => s is not null).ToList() ?? [];
                    var bundles = new JsonArray();
                    foreach (var device in wanted)
                        if (_prekeyBundles.TryGetValue(device!, out var bundle))
                            bundles.Add(bundle.DeepClone());

                    await session.Sink.SendAsync(new JsonObject
                    {
                        ["v"] = 1,
                        ["kind"] = "keys",
                        ["op"] = "bundle",
                        ["bundles"] = bundles
                    }, ct).ConfigureAwait(false);
                    return;
                }

            default:
                await session.Sink.SendAsync(Error(request, "unknown_op", $"unsupported keys op '{op}'"), ct).ConfigureAwait(false);
                return;
        }
    }

    // ------------------------------------------------------------------- helpers

    private static JsonObject Error(JsonObject? reference, string code, string message)
    {
        var error = new JsonObject
        {
            ["v"] = 1,
            ["kind"] = "error",
            ["code"] = code,
            ["message"] = message
        };

        var id = Js.Str(reference, "id");
        if (id is not null) error["ref"] = id;
        return error;
    }

    private static string Abbreviate(string text) =>
        text.Length <= 400 ? text : text[..400] + $"… (+{text.Length - 400} chars)";

    // ------------------------------------------------------------------ shutdown

    public Task StopAsync()
    {
        _cts.Cancel();

        foreach (var listener in _listeners)
        {
            try { listener.Stop(); } catch (Exception) { }
        }

        _listeners.Clear();
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAny(Task.WhenAll(_loops), Task.Delay(1000)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // ignore shutdown races
        }
        _cts.Dispose();
    }
}
