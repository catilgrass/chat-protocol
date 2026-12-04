using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using ChatProto.Bindings;
using ChatProto.Client;
using ChatProto.Json;
using ChatProto.Protocol;
using ChatProto.Server;

namespace ChatProto.Cli;

/// <summary>
/// End-to-end self-test: starts the built-in peer, then drives real clients through the handshake,
/// sequencing, idempotency, degradation, control operations, history and resume over every binding.
/// </summary>
public static class SelfTestCommand
{
    public static int Run(Args args)
    {
        if (args.Has("help"))
        {
            Out.Bold("chatproto selftest — end-to-end check of client + server");
            Console.WriteLine();
            Console.WriteLine("  chatproto selftest [--binding tcp|ws|http] [--verbose] [--keep]");
            Console.WriteLine();
            Console.WriteLine("Starts the built-in server on ephemeral ports and runs the same scenario over");
            Console.WriteLine("the TCP, WebSocket and HTTP bindings, asserting on the protocol rules in");
            Console.WriteLine("SPEC/02 (frames, handshake), SPEC/03 (seq, idempotency), SPEC/04 (degradation),");
            Console.WriteLine("SPEC/05 (control), SPEC/07 (capabilities) and SPEC/08 (resume).");
            Console.WriteLine();
            Out.Kv("--verbose", "log every server frame");
            Out.Kv("--keep", "keep the temporary identity files");
            return 0;
        }

        return RunAsync(args).GetAwaiter().GetResult();
    }

    private static async Task<int> RunAsync(Args args)
    {
        var only = args.Value("binding") ?? args.Value("only");
        var verbose = args.Has("verbose");
        var keep = args.Has("keep");
        var checks = new Checks();

        Out.Bold("ChatProtocol end-to-end self-test");
        Out.Dim("built-in server + real clients over every binding");

        var workDir = Path.Combine(Path.GetTempPath(), "chatproto-selftest-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(workDir);

        var server = TestServer.Start(new ServerOptions
        {
            Peer = "srv-selftest",
            EchoToSender = true,
            MaxBodyBytes = 4096,
            Verbose = verbose
        }, verbose ? message => Out.Dim("      " + message) : null);

        try
        {
            var endpoints = server.Endpoints
                .Where(e => only is null || e.Scheme.Equals(only, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (endpoints.Count == 0)
                throw new CliUsageException($"no binding matched '{only}'", "use tcp, ws or http");

            foreach (var endpoint in endpoints)
            {
                Out.Section($"{endpoint.Scheme} binding  ·  {endpoint.Url}");
                await RunScenarioAsync(server, endpoint, checks, workDir, verbose).ConfigureAwait(false);
            }

            await CrossBindingAsync(server, endpoints, checks, workDir).ConfigureAwait(false);
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
            if (!keep)
            {
                try { Directory.Delete(workDir, true); } catch (Exception) { }
            }
            else
            {
                Out.Dim($"identity files kept in {workDir}");
            }
        }

        return checks.Finish("selftest");
    }

    private sealed class Recorder
    {
        private readonly ConcurrentQueue<ChatEvent> _events = new();

        public Recorder(ChatSession session) => session.Event += e => _events.Enqueue(e);

        public IReadOnlyList<ChatEvent> Events => _events.ToList();

        public bool HasError(string code) =>
            _events.Any(e => e.Kind == ChatEventKind.Error && Js.Str(e.Frame, "code") == code);

        public bool Has(ChatEventKind kind) => _events.Any(e => e.Kind == kind);

        public ChatEvent? LastOf(ChatEventKind kind) => _events.LastOrDefault(e => e.Kind == kind);
    }

    private static async Task<ChatSession> ConnectAsync(Endpoint endpoint, string conv, string identityPath)
    {
        var session = new ChatSession(new ClientOptions
        {
            Endpoint = endpoint,
            Conv = conv,
            ClientName = "chatproto-selftest",
            Auth = AuthMode.Hybrid,
            IdentityPath = identityPath,
            PingIntervalMs = 0,
            RequestTimeoutMs = 10_000,
            HandshakeTimeoutMs = 10_000
        });

        await session.ConnectAsync(CancellationToken.None).ConfigureAwait(false);
        return session;
    }

    private static async Task RunScenarioAsync(
        TestServer server,
        Endpoint endpoint,
        Checks checks,
        string workDir,
        bool verbose)
    {
        var tag = endpoint.Scheme;
        var conv = "st_" + tag;
        var identityA = Path.Combine(workDir, $"a_{tag}.json");
        var identityB = Path.Combine(workDir, $"b_{tag}.json");

        await using var a = await ConnectAsync(endpoint, conv, identityA).ConfigureAwait(false);
        var recA = new Recorder(a);

        // ---------------------------------------------------------- handshake (§02, §07)
        checks.Check(Js.Str(a.Welcome, "peer") == "srv-selftest",
            $"{tag}: welcome carries the peer id", Js.Str(a.Welcome, "peer") ?? "null");
        checks.Check(Js.Str(a.Welcome, "session") is { Length: > 0 },
            $"{tag}: welcome assigns a session", "no session id");
        checks.Check(a.Actor.StartsWith("ad1_", StringComparison.Ordinal),
            $"{tag}: authenticated actor is a key fingerprint", a.Actor);

        var roots = (Js.ChildArr(Js.ChildObj(a.Effective, "types"), "roots") ?? [])
            .Select(n => n?.GetValue<string>()).Where(s => s is not null).ToList();
        checks.Check(Content.Roots.All(roots.Contains),
            $"{tag}: effective capabilities keep all five roots", string.Join(",", roots));

        // ------------------------------------------------------- sequencing (§03 §3.4)
        var ack1 = await a.SendTextAsync("hello from A").ConfigureAwait(false);
        checks.Equals($"{tag}: first message is assigned seq 1", "1",
            (Js.Long(ack1, "seq") ?? -1).ToString());

        // ------------------------------------------------------ idempotency (§03 §3.3)
        var duplicate = Envelope.Text(conv, a.Actor, "idempotent message");
        var firstAck = await a.SendMessageAsync(duplicate).ConfigureAwait(false);
        var storedBefore = server.Store.Get(conv).Messages.Count;
        var secondAck = await a.SendMessageAsync(duplicate.DeepClone().AsObject()).ConfigureAwait(false);
        var storedAfter = server.Store.Get(conv).Messages.Count;

        checks.Check(Js.Long(firstAck, "seq") == Js.Long(secondAck, "seq"),
            $"{tag}: resubmitting an id re-acks the original seq",
            $"{Js.Long(firstAck, "seq")} vs {Js.Long(secondAck, "seq")}");
        checks.Check(storedBefore == storedAfter,
            $"{tag}: a duplicate id creates no second message", $"{storedBefore} → {storedAfter}");

        // --------------------------------------------------------- fan-out (§02 §2.5)
        await using var b = await ConnectAsync(endpoint, conv, identityB).ConfigureAwait(false);
        var recB = new Recorder(b);

        var ackB = await b.SendTextAsync("hello from B").ConfigureAwait(false);
        checks.Check((Js.Long(ackB, "seq") ?? 0) > (Js.Long(ack1, "seq") ?? 0),
            $"{tag}: seq keeps increasing across sessions",
            $"{Js.Long(ack1, "seq")} → {Js.Long(ackB, "seq")}");

        checks.Check(await WaitAsync(() => a.Received.Any(m => m.Id == Js.Str(ackB, "id"))).ConfigureAwait(false),
            $"{tag}: A receives B's message", "not delivered");
        checks.Check(a.LastSeq.GetValueOrDefault(conv) == (Js.Long(ackB, "seq") ?? -1),
            $"{tag}: A's cursor tracks the conversation seq",
            $"{a.LastSeq.GetValueOrDefault(conv)} vs {Js.Long(ackB, "seq")}");

        var ackA2 = await a.SendTextAsync("second from A").ConfigureAwait(false);
        checks.Check(await WaitAsync(() => b.Received.Any(m => m.Id == Js.Str(ackA2, "id"))).ConfigureAwait(false),
            $"{tag}: B receives A's message", "not delivered");

        // ---------------------------------------------------------- content types (§04)
        var ackAddress = await a.SendAddressAsync("https://example.com/a", "an address").ConfigureAwait(false);
        checks.Check(Js.Long(ackAddress, "seq") is not null, $"{tag}: address root accepted", "no seq");

        var ackImage = await a.SendImageAsync("https://cdn.example/i/a.webp", "a picture", 1280, 720).ConfigureAwait(false);
        checks.Check(Js.Long(ackImage, "seq") is not null, $"{tag}: image root accepted", "no seq");

        var ackVoice = await a.SendVoiceAsync("https://cdn.example/v/a.m4a", 4200, "transcript").ConfigureAwait(false);
        checks.Check(Js.Long(ackVoice, "seq") is not null, $"{tag}: voice root accepted", "no seq");

        var ackFile = await a.SendFileAsync("https://cdn.example/f/a.pdf", "report.pdf", 204800, "application/pdf").ConfigureAwait(false);
        checks.Check(Js.Long(ackFile, "seq") is not null, $"{tag}: file derived type accepted", "no seq");

        // Extension type with the hash the spec's own vector defines.
        var pollSchema = JsonNode.Parse(Assets.ReadText("type-hashes.json"))!["vectors"]![0]!["schema"]!;
        var pollHash = TypeHash.Compute("acme/poll", pollSchema);
        var ackPoll = await a.SendExtensionAsync("acme/poll", Content.Text, pollHash,
            Js.Obj(("text", "lunch?"), ("options", Js.Arr(["noodles", "rice"])))).ConfigureAwait(false);
        checks.Check(Js.Long(ackPoll, "seq") is not null, $"{tag}: extension type accepted", "no seq");

        var pollSeen = await WaitAsync(() => b.Received.Any(m => m.Type == "acme/poll")).ConfigureAwait(false);
        checks.Check(pollSeen, $"{tag}: extension type reaches the other client", "not delivered");
        if (b.Received.LastOrDefault(m => m.Type == "acme/poll") is { } pollView)
        {
            checks.Check(pollView.Rendered.Contains("lunch?", StringComparison.Ordinal),
                $"{tag}: unknown-to-renderer extension still shows degraded text", pollView.Rendered);
        }

        // ------------------------------------------------------- control ops (§05)
        await a.SendTypingAsync(true).ConfigureAwait(false);
        checks.Check(await WaitAsync(() => recB.Has(ChatEventKind.Typing)).ConfigureAwait(false),
            $"{tag}: typing reaches the other client", "no typing event");

        if (b.Received.LastOrDefault(m => m.Type == Content.Control) is { } typingView)
        {
            checks.Check(typingView.Seq is null, $"{tag}: typing carries no seq", typingView.Seq?.ToString() ?? "null");
            checks.Check(typingView.Ephemeral, $"{tag}: typing is marked ephemeral", "ephemeral=false");
        }

        var readUpTo = a.LastSeq.GetValueOrDefault(conv);
        await a.SendReadAsync(readUpTo).ConfigureAwait(false);
        checks.Check(await WaitAsync(() => recB.Has(ChatEventKind.Read)).ConfigureAwait(false),
            $"{tag}: read receipt is broadcast", "no read event");
        if (recB.LastOf(ChatEventKind.Read)?.Frame is { } readFrame)
        {
            checks.Check(Js.ChildObj(Js.Get(readFrame, "body"), "aggregate") is not null,
                $"{tag}: read is broadcast as an aggregate (§5.6)", "no aggregate object");
        }

        var recallTarget = Js.Str(ack1, "id")!;
        var recallAck = await a.RecallAsync(recallTarget).ConfigureAwait(false);
        checks.Check(Js.Long(recallAck, "seq") is not null, $"{tag}: recall accepted", "no seq");
        checks.Check(await WaitAsync(() => server.Store.Lookup(conv, recallTarget)?.Recalled == true).ConfigureAwait(false),
            $"{tag}: server marks the recalled message", "target still live");

        await a.SendAsync(Control.Edit(conv, a.Actor, recallTarget, Content.Text, Js.Obj(("text", "edited"))),
            CancellationToken.None).ConfigureAwait(false);
        checks.Check(await WaitAsync(() => recA.HasError("already_recalled")).ConfigureAwait(false),
            $"{tag}: editing a recalled message fails with already_recalled", "no error returned");

        // ----------------------------------------------------------- keepalive (§08 §8.4)
        await a.PingAsync().ConfigureAwait(false);
        checks.Check(await WaitAsync(() => a.MillisecondsSincePong < 1000).ConfigureAwait(false),
            $"{tag}: ping is answered with pong", "no pong");

        // ------------------------------------------------------------- history (§03 §3.8)
        var historySeen = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        a.Event += e =>
        {
            if (e.Kind == ChatEventKind.History && e.Frame is not null) historySeen.TrySetResult(e.Frame);
        };
        await a.RequestHistoryAsync(conv, 0, 100).ConfigureAwait(false);

        var historyFrame = await WithTimeout(historySeen.Task, 5000).ConfigureAwait(false);
        if (historyFrame is null)
        {
            checks.Fail($"{tag}: history returns stored messages", "no history frame");
        }
        else
        {
            var messages = Js.ChildArr(historyFrame, "messages") ?? [];
            var seqs = messages.Select(m => Js.Long(m!, "seq") ?? -1).ToList();
            checks.Check(messages.Count > 0, $"{tag}: history returns stored messages", "empty");
            checks.Check(seqs.SequenceEqual(seqs.OrderBy(s => s)), $"{tag}: history is seq-ascending", string.Join(",", seqs));
        }

        // --------------------------------------------------------- error paths (§08 §8.10)
        await a.SendAsync(new JsonObject
        {
            ["v"] = 1,
            ["kind"] = "message",
            ["id"] = Ids.NewUlid(),
            ["from"] = a.Actor,
            ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["type"] = "text",
            ["root"] = "text",
            ["body"] = Js.Obj(("text", "no conv field"))
        }, CancellationToken.None).ConfigureAwait(false);
        checks.Check(await WaitAsync(() => recA.HasError("invalid_message")).ConfigureAwait(false),
            $"{tag}: envelope without conv is rejected with invalid_message", "no error");

        await a.SendAsync(new JsonObject { ["v"] = 1, ["kind"] = "nonsense" }, CancellationToken.None).ConfigureAwait(false);
        checks.Check(await WaitAsync(() => recA.HasError("unknown_kind")).ConfigureAwait(false),
            $"{tag}: unknown frame kind is rejected with unknown_kind", "no error");

        await a.SendAsync(Envelope.Text(conv, a.Actor, new string('x', 6000)), CancellationToken.None)
            .ConfigureAwait(false);
        checks.Check(await WaitAsync(() => recA.HasError("body_too_large")).ConfigureAwait(false),
            $"{tag}: oversized body is rejected with body_too_large", "no error");

        // ------------------------------------------------------------- resume (§08 §8.6)
        var resumeToken = a.ResumeToken;
        var resumeSession = a.SessionId;
        var cursors = new Dictionary<string, long>(a.LastSeq);
        await a.CloseAsync().ConfigureAwait(false);

        var whileOffline = await b.SendTextAsync("while you were away").ConfigureAwait(false);

        await using var resumed = new ChatSession(new ClientOptions
        {
            Endpoint = endpoint,
            Conv = conv,
            ClientName = "chatproto-selftest",
            Auth = AuthMode.Hybrid,
            IdentityPath = identityA,
            PingIntervalMs = 0,
            Resume = true,
            ResumeToken = resumeToken,
            ResumeCursors = cursors
        });
        var recResumed = new Recorder(resumed);

        var welcome2 = await resumed.ConnectAsync(CancellationToken.None).ConfigureAwait(false);
        checks.Check(Js.Str(welcome2, "session") == resumeSession,
            $"{tag}: resume keeps the original session id", $"{resumeSession} → {Js.Str(welcome2, "session")}");

        checks.Check(await WaitAsync(() => recResumed.Has(ChatEventKind.History)).ConfigureAwait(false),
            $"{tag}: resume backfills missed messages", "no history frame");

        checks.Check(await WaitAsync(() => resumed.FindReceived(Js.Str(whileOffline, "id")!) is not null).ConfigureAwait(false),
            $"{tag}: the message sent while offline is recovered", "message lost");

        checks.Check(b.Connected, $"{tag}: the other client is still connected", "peer dropped");

        if (verbose) Out.Dim($"      {tag}: scenario finished");
    }

    /// <summary>Every binding of the same peer must expose the same effective capabilities (§09 §9.4).</summary>
    private static async Task CrossBindingAsync(TestServer server, List<Endpoint> endpoints, Checks checks, string workDir)
    {
        Out.Section("cross-binding consistency");

        var seen = new List<(string Scheme, string Effective)>();

        foreach (var endpoint in endpoints)
        {
            var identity = Path.Combine(workDir, $"x_{endpoint.Scheme}.json");
            await using var session = await ConnectAsync(endpoint, "st_cross", identity).ConfigureAwait(false);
            seen.Add((endpoint.Scheme, Js.Compact(session.Effective)));
        }

        checks.Equals("effective capabilities identical on every binding",
            seen[0].Effective, seen[1].Effective);

        if (seen.Count > 2)
            checks.Equals("effective capabilities identical on every binding (3)",
                seen[0].Effective, seen[2].Effective);
    }

    private static async Task<bool> WaitAsync(Func<bool> condition, int timeoutMs = 6000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            await Task.Delay(20).ConfigureAwait(false);
        }
        return condition();
    }

    private static async Task<T?> WithTimeout<T>(Task<T> task, int timeoutMs) where T : class
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeoutMs)).ConfigureAwait(false);
        return completed == task ? await task.ConfigureAwait(false) : null;
    }
}
