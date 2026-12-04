using System.Text;
using System.Text.Json.Nodes;
using ChatProto.Bindings;
using ChatProto.Client;
using ChatProto.Json;
using ChatProto.Protocol;

namespace ChatProto.Cli;

/// <summary>Connects to a server: interactive REPL, one-shot send, or a scripted scenario.</summary>
public static class ConnectCommand
{
    public static int Run(Args args)
    {
        if (args.Has("help") || args.Positional.Count == 0)
        {
            Help();
            return args.Has("help") ? 0 : 2;
        }

        Endpoint endpoint;
        try
        {
            endpoint = Endpoint.Parse(args.At(0)!);
        }
        catch (FormatException ex)
        {
            throw new CliUsageException($"invalid endpoint: {ex.Message}",
                "examples: tcp://127.0.0.1:7480, ws://127.0.0.1:7481/chat, http://127.0.0.1:7482");
        }

        var auth = (args.Value("auth", "none") ?? "none").ToLowerInvariant() switch
        {
            "none" or "off" => AuthMode.None,
            "ed25519" or "ed" => AuthMode.Ed25519,
            "hybrid" or "full" => AuthMode.Hybrid,
            var other => throw new CliUsageException($"unknown --auth mode '{other}'", "use none, ed25519 or hybrid")
        };

        var options = new ClientOptions
        {
            Endpoint = endpoint,
            Conv = args.Value("conv", args.Value("c", "general"))!,
            ClientName = args.Value("name", "chatproto-testclient")!,
            Insecure = args.Has("insecure"),
            Trace = args.Has("trace"),
            Quiet = args.Has("quiet"),
            HandshakeTimeoutMs = args.Int("handshake-timeout", 10_000),
            RequestTimeoutMs = args.Int("timeout", 15_000),
            PingIntervalMs = args.Has("no-ping") ? 0 : args.Int("ping-interval", 30_000),
            Auth = auth,
            IdentityPath = args.Value("identity"),
            DeviceName = args.Value("device-name", "chatproto-testclient")!,
            Resume = args.Has("resume"),
            Actor = args.Value("actor")
        };

        var autoRead = args.Has("auto-read");
        var asJson = args.Has("json");

        var session = new ChatSession(options);
        var repl = new Repl(session, options, asJson);

        if (autoRead)
        {
            session.Event += e =>
            {
                if (e.Kind == ChatEventKind.Message && e.Message?.Seq is { } seq)
                    _ = session.SendReadAsync(seq).ContinueWith(_ => { }, TaskScheduler.Default);
            };
        }

        try
        {
            var welcome = session.ConnectAsync(CancellationToken.None).GetAwaiter().GetResult();
            var oneShot = args.Value("send");

            if (asJson)
            {
                Out.Raw(Js.Compact(welcome));
            }
            else if (oneShot is null)
            {
                // A one-shot send should print its result, not an interactive banner.
                PrintSessionBanner(session, options);
            }

            if (oneShot is not null)
            {
                var text = oneShot == "-" ? Console.In.ReadToEnd().TrimEnd() : oneShot;
                var ack = session.SendTextAsync(text).GetAwaiter().GetResult();
                if (!asJson) Out.Kv("ack", $"seq={Js.Long(ack, "seq")} id={Js.Str(ack, "id")}");
                else Out.Raw(Js.Compact(ack));
                return 0;
            }

            if (args.Value("script") is { } scriptPath)
                return repl.RunScript(scriptPath);

            return repl.RunInteractive();
        }
        catch (Exception ex)
        {
            Out.Red($"connect failed: {ex.Message}");
            if (args.Has("verbose")) Console.WriteLine(ex);
            return 1;
        }
        finally
        {
            session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void Help()
    {
        Out.Bold("chatproto connect — talk to a ChatProtocol server");
        Console.WriteLine();
        Console.WriteLine("  chatproto connect <endpoint> [options]");
        Console.WriteLine();
        Out.BoldInline("OPTIONS");
        Out.Kv("-c, --conv <id>", "conversation id (default: general)");
        Out.Kv("--auth <mode>", "none | ed25519 | hybrid  (hybrid = Ed25519 + ML-DSA-65, SPEC/11)");
        Out.Kv("--identity <file>", "reuse/create an identity so the actor stays stable across runs");
        Out.Kv("--actor <id>", "claim an actor id without auth");
        Out.Kv("--send <text>", "send one message and exit (- reads stdin)");
        Out.Kv("--script <file>", "run a scenario file instead of the REPL");
        Out.Kv("--auto-read", "send a read receipt for every received message");
        Out.Kv("--resume", "ask the server to resume a previous session");
        Out.Kv("--trace", "print every frame in both directions");
        Out.Kv("--json", "emit frames as compact JSON lines (script-friendly)");
        Out.Kv("--insecure", "skip TLS certificate verification (tls:// and wss:// only)");
        Out.Kv("--no-ping", "disable the keepalive");
        Console.WriteLine();
        Out.BoldInline("ENDPOINTS");
        Console.WriteLine("  tcp://127.0.0.1:7480   canonical binding (u32 length + JSON)");
        Console.WriteLine("  tls://127.0.0.1:7481   same, inside TLS");
        Console.WriteLine("  ws://127.0.0.1:7481/chat   WebSocket, subprotocol chatproto.v1");
        Console.WriteLine("  http://127.0.0.1:7482      POST + long-poll");
        Console.WriteLine();
        Out.BoldInline("REPL");
        Console.WriteLine("  anything not starting with '/' is sent as a text message; /help lists commands");
    }

    private static void PrintSessionBanner(ChatSession session, ClientOptions options)
    {
        Out.Section("Connected");
        Out.Kv("binding", session.Binding.Description);
        Out.Kv("peer", Js.Str(session.Welcome, "peer"));
        Out.Kv("session", session.SessionId);
        Out.Kv("actor", session.Actor);
        Out.Kv("conv", options.Conv);
        Out.Kv("protocol", $"v{Js.Long(session.Welcome, "v") ?? 1}");
        Out.Kv("limits", $"max_frame_bytes={session.MaxFrameBytes}, max_body_bytes={session.MaxBodyBytes}" +
                         (session.ResumeToken is null ? "" : $", resume_token={Trim(session.ResumeToken, 12)}"));

        if (session.Effective is { } effective)
        {
            var roots = Js.ChildArr(Js.ChildObj(effective, "types"), "roots");
            var derived = Js.ChildArr(Js.ChildObj(effective, "types"), "derived");
            Out.Kv("effective roots", roots is null ? "(none)" : string.Join(", ", roots.Select(r => r?.GetValue<string>())));
            Out.Kv("effective derived", derived is null || derived.Count == 0 ? "(none)" : string.Join(", ", derived.Select(d => d?.GetValue<string>())));
            Out.Kv("effective features",
                $"edit={Capabilities.SupportsFeature(effective, "edit")}, typing={Capabilities.SupportsFeature(effective, "typing")}, " +
                $"recall_max_age_ms={Capabilities.RecallMaxAgeMs(effective)?.ToString() ?? "null"}, " +
                $"confidentiality={Capabilities.Confidentiality(effective)}");
        }

        Console.WriteLine();
        Out.Dim("  type a message and press Enter; /help for commands, /quit to exit");
        Console.WriteLine();
    }

    private static string Trim(string value, int max) => value.Length <= max ? value : value[..max] + "…";
}

/// <summary>Interactive REPL and script runner over a connected <see cref="ChatSession"/>.</summary>
public sealed class Repl(ChatSession session, ClientOptions options, bool asJson)
{
    private bool _running = true;
    private bool _typing;

    /// <summary>Directory of the running scenario file, used to resolve relative file arguments.</summary>
    private string _baseDir = "";

    /// <summary>
    /// Resolves a scenario-relative path so a script's file arguments work no matter what the
    /// working directory is.
    /// </summary>
    private string ResolvePath(string path)
    {
        if (path.Length == 0 || Path.IsPathRooted(path) || _baseDir.Length == 0) return path;
        var candidate = Path.Combine(_baseDir, path);
        return File.Exists(candidate) ? candidate : path;
    }

    public int RunInteractive()
    {
        session.Event += OnEvent;

        while (_running)
        {
            Console.Write($"[{session.SessionId}] > ");
            var line = Console.ReadLine();
            if (line is null) break;
            if (line.Length == 0) continue;

            try
            {
                if (!Dispatch(line))
                {
                    // Message send failed: report but keep the session alive.
                }
            }
            catch (Exception ex)
            {
                Out.Red($"  ! {ex.Message}");
            }
        }

        session.Event -= OnEvent;
        Out.Dim("bye");
        return 0;
    }

    public int RunScript(string path)
    {
        if (!File.Exists(path))
            throw new CliUsageException($"script not found: {path}", "");

        _baseDir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? "";

        session.Event += OnEvent;

        var failures = 0;
        var lineNumber = 0;

        foreach (var raw in File.ReadAllLines(path))
        {
            lineNumber++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            if (line.StartsWith("sleep ", StringComparison.OrdinalIgnoreCase))
            {
                var ms = int.TryParse(line[6..].Trim(), out var parsed) ? parsed : 200;
                Thread.Sleep(Math.Clamp(ms, 0, 30_000));
                continue;
            }

            try
            {
                Dispatch(line);
            }
            catch (Exception ex)
            {
                failures++;
                Out.Red($"  {path}:{lineNumber}  {line}");
                Out.Red($"    ! {ex.Message}");
            }
        }

        // Give the receive loop a moment to drain anything still in flight.
        Thread.Sleep(300);

        session.Event -= OnEvent;
        return failures == 0 ? 0 : 1;
    }

    private void OnEvent(ChatEvent e)
    {
        if (asJson)
        {
            if (e.Frame is not null) Out.Raw(Js.Compact(e.Frame));
            return;
        }

        switch (e.Kind)
        {
            case ChatEventKind.Message:
                Console.WriteLine();
                var view = e.Message!;
                Out.BoldInline($"  #{view.Seq?.ToString() ?? "-"} ");
                Out.Dim($"{view.FromShort} {view.Type}  ");
                Console.WriteLine(view.Rendered);
                _ = ReplyPrompt();
                return;

            case ChatEventKind.Control:
            case ChatEventKind.Typing:
            case ChatEventKind.Read:
                Console.WriteLine();
                Out.Dim($"  {e.Message?.FromShort}: {e.Text}");
                _ = ReplyPrompt();
                return;

            case ChatEventKind.Error:
                Console.WriteLine();
                Out.Red($"  error {e.Text}");
                _ = ReplyPrompt();
                return;

            case ChatEventKind.Warning:
                Console.WriteLine();
                Out.Yellow($"  warning {e.Text}");
                _ = ReplyPrompt();
                return;

            case ChatEventKind.Ack:
            case ChatEventKind.Pong:
                if (VerboseOnly(e)) return;
                return;

            case ChatEventKind.Handshaked:
                Out.Dim($"  {e.Text}");
                return;

            case ChatEventKind.Disconnected:
                Out.Yellow($"  {e.Text}");
                return;

            case ChatEventKind.History:
                Console.WriteLine();
                Out.Dim($"  {e.Text}");
                _ = ReplyPrompt();
                return;

            default:
                if (e.Text.Length > 0)
                {
                    Console.WriteLine();
                    Out.Dim($"  {e.Kind}: {e.Text}");
                    _ = ReplyPrompt();
                }
                return;
        }
    }

    private static bool VerboseOnly(ChatEvent e) => e.Kind == ChatEventKind.Ack;

    private static Task ReplyPrompt() => Task.CompletedTask;

    /// <summary>Executes one REPL/script line. Returns false when nothing was sent.</summary>
    private bool Dispatch(string line)
    {
        if (!line.StartsWith('/'))
        {
            var ack = session.SendTextAsync(line).GetAwaiter().GetResult();
            if (!asJson) Out.Dim($"  sent ack seq={Js.Long(ack, "seq")}");
            return true;
        }

        var command = line[1..];
        var space = command.IndexOf(' ');
        var name = (space < 0 ? command : command[..space]).ToLowerInvariant();
        var rest = space < 0 ? "" : command[(space + 1)..].Trim();

        switch (name)
        {
            case "quit":
            case "exit":
            case "q":
                _running = false;
                return true;

            case "help":
            case "?":
                Help();
                return true;

            case "status":
                Out.Kv("session", session.SessionId);
                Out.Kv("actor", session.Actor);
                Out.Kv("conv", options.Conv);
                Out.Kv("connected", session.Connected.ToString());
                Out.Kv("last seq", session.LastSeq.TryGetValue(options.Conv, out var last) ? last.ToString() : "none");
                Out.Kv("received", session.Received.Count.ToString());
                foreach (var (conv, gap) in session.SeqGaps) Out.Kv($"gaps in {conv}", gap.ToString());
                return true;

            case "text":
                return Send(session.SendTextAsync(rest));

            case "reply":
                {
                    var (id, text) = SplitFirst(rest);
                    return Send(session.SendTextAsync(text, replyTo: id));
                }

            case "address":
                {
                    var (url, title) = SplitFirst(rest);
                    return Send(session.SendAddressAsync(url, title.Length > 0 ? title : null));
                }

            case "image":
                {
                    var (url, alt) = SplitFirst(rest);
                    return Send(session.SendImageAsync(url, alt.Length > 0 ? alt : null, null, null));
                }

            case "inline":
                {
                    var (file, alt) = SplitFirst(rest);
                    var resolved = ResolvePath(file);
                    if (!File.Exists(resolved)) throw new FileNotFoundException($"no such file: {file}");
                    var mime = GuessMime(resolved);
                    return Send(session.SendInlineImageAsync(File.ReadAllBytes(resolved), mime, alt.Length > 0 ? alt : null));
                }

            case "voice":
                {
                    var parts = rest.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 0) throw new CliUsageException("/voice <url> [duration_ms] [transcript]", "");
                    var duration = parts.Length > 1 && long.TryParse(parts[1], out var d) ? d : (long?)null;
                    var transcript = parts.Length > 2 ? parts[2] : null;
                    return Send(session.SendVoiceAsync(parts[0], duration, transcript));
                }

            case "file":
                {
                    var parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 0) throw new CliUsageException("/file <url> [name]", "");
                    return Send(session.SendFileAsync(parts[0], parts.Length > 1 ? parts[1] : null, null, null));
                }

            case "video":
                {
                    var (url, title) = SplitFirst(rest);
                    return Send(session.SendVideoAsync(url, title.Length > 0 ? title : null, null));
                }

            case "ext":
                {
                    var (type, remainder) = SplitFirst(rest);
                    var (schemaArg, bodyJson) = SplitFirst(remainder);
                    if (bodyJson.Length == 0)
                        throw new CliUsageException("/ext <type> <schema.json> <body-json>", "");

                    var resolvedSchema = ResolvePath(schemaArg);
                    string schemaText;
                    if (File.Exists(resolvedSchema))
                    {
                        schemaText = File.ReadAllText(resolvedSchema);
                    }
                    else if (schemaArg.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                             schemaArg.Contains('/') || schemaArg.Contains('\\'))
                    {
                        throw new FileNotFoundException(
                            $"schema file not found: {schemaArg} (looked in the working directory and next to the script)");
                    }
                    else
                    {
                        schemaText = schemaArg; // an inline JSON schema was supplied
                    }
                    var schema = JsonNode.Parse(schemaText) ?? throw new InvalidDataException("empty schema");
                    var root = Js.Str(schema, "x-root") ?? Content.Text;
                    var hash = TypeHash.Compute(type, schema);
                    var body = JsonNode.Parse(bodyJson) as JsonObject ?? throw new InvalidDataException("body must be an object");

                    if (!asJson) Out.Dim($"  type_hash({type}) = {hash}");
                    return Send(session.SendExtensionAsync(type, root, hash, body));
                }

            case "recall":
                return Send(session.RecallAsync(rest));

            case "edit":
                {
                    var (id, text) = SplitFirst(rest);
                    return Send(session.EditAsync(id, Content.Text, Js.Obj(("text", Js.V(text)))));
                }

            case "read":
                {
                    var upTo = long.TryParse(rest, out var parsed)
                        ? parsed
                        : session.LastSeq.GetValueOrDefault(options.Conv);
                    session.SendReadAsync(upTo).GetAwaiter().GetResult();
                    if (!asJson) Out.Dim($"  read up_to_seq={upTo}");
                    return true;
                }

            case "typing":
                {
                    _typing = rest.Equals("stop", StringComparison.OrdinalIgnoreCase) ? false : true;
                    session.SendTypingAsync(_typing).GetAwaiter().GetResult();
                    if (!asJson) Out.Dim($"  typing {(_typing ? "start" : "stop")}");
                    return true;
                }

            case "history":
                {
                    var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    var from = parts.Length > 0 && long.TryParse(parts[0], out var f) ? f : 0;
                    var limit = parts.Length > 1 && int.TryParse(parts[1], out var l) ? l : 100;
                    session.RequestHistoryAsync(options.Conv, from, limit).GetAwaiter().GetResult();
                    if (!asJson) Out.Dim($"  requested history from_seq={from} limit={limit}");
                    return true;
                }

            case "ping":
                session.PingAsync().GetAwaiter().GetResult();
                if (!asJson) Out.Dim("  ping sent");
                return true;

            case "caps":
                session.SendCapsAsync(Capabilities.ClientDefault()).GetAwaiter().GetResult();
                if (!asJson) Out.Dim("  caps sent");
                return true;

            case "raw":
                {
                    var frame = JsonNode.Parse(rest) as JsonObject
                                ?? throw new CliUsageException("/raw <json frame object>", "");
                    session.SendAsync(frame).GetAwaiter().GetResult();
                    if (!asJson) Out.Dim("  raw frame sent");
                    return true;
                }

            case "echo":
                Out.Raw(rest);
                return true;

            default:
                Out.Red($"  unknown command '/{name}' — try /help");
                return false;
        }
    }

    private bool Send(Task<JsonObject> send)
    {
        var ack = send.GetAwaiter().GetResult();
        if (!asJson) Out.Dim($"  sent ack seq={Js.Long(ack, "seq")} id={Js.Str(ack, "id")}");
        return true;
    }

    private static (string First, string Remainder) SplitFirst(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return ("", "");
        var space = trimmed.IndexOf(' ');
        return space < 0 ? (trimmed, "") : (trimmed[..space], trimmed[(space + 1)..].Trim());
    }

    private static string GuessMime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".m4a" => "audio/mp4",
        ".mp3" => "audio/mpeg",
        ".ogg" => "audio/ogg",
        ".wav" => "audio/wav",
        _ => "application/octet-stream"
    };

    private static void Help()
    {
        Console.WriteLine();
        Out.BoldInline("MESSAGES");
        Console.WriteLine("  <text>                    send a text message");
        Console.WriteLine("  /text <text>              same, explicitly");
        Console.WriteLine("  /reply <id> <text>        send with reply_to");
        Console.WriteLine("  /address <url> [title]     address root type");
        Console.WriteLine("  /image <url> [alt]         image root type");
        Console.WriteLine("  /inline <file> [alt]       inline base64 image (image.data)");
        Console.WriteLine("  /voice <url> [ms] [text]   voice root type");
        Console.WriteLine("  /file <url> [name]         file (root=address)");
        Console.WriteLine("  /video <url> [title]       video (root=address)");
        Console.WriteLine("  /ext <type> <schema> <body>  extension type; hash computed from the schema");
        Console.WriteLine();
        Out.BoldInline("CONTROL");
        Console.WriteLine("  /recall <id>              control/recall");
        Console.WriteLine("  /edit <id> <text>         control/edit");
        Console.WriteLine("  /read [up_to_seq]         control/read (aggregate)");
        Console.WriteLine("  /typing start|stop        control/typing (ephemeral)");
        Console.WriteLine();
        Out.BoldInline("SESSION");
        Console.WriteLine("  /history [from_seq] [n]   request history frames");
        Console.WriteLine("  /ping                     keepalive");
        Console.WriteLine("  /caps                     re-announce capabilities");
        Console.WriteLine("  /raw <json>               send an arbitrary frame");
        Console.WriteLine("  /status                   session state and gap counters");
        Console.WriteLine("  /quit                     exit");
        Console.WriteLine();
    }
}
