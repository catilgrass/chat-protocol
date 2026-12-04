using System.Globalization;
using System.Text.Json.Nodes;

namespace ChatProto.ServerHost;

/// <summary>
/// Backend configuration. Precedence (lowest to highest): defaults → appsettings.json →
/// environment variables (<c>CHATPROTO_*</c>) → command-line flags.
/// </summary>
public sealed class ServerConfig
{
    public string Peer { get; set; } = "srv-a";
    public string Host { get; set; } = "0.0.0.0";
    public int TcpPort { get; set; } = 7480;
    public int HttpPort { get; set; } = 7481;
    public bool EnableTcp { get; set; } = true;
    public bool EnableWebSocket { get; set; } = true;
    public bool EnableHttp { get; set; } = true;
    public bool RequireAuth { get; set; }
    public bool EchoToSender { get; set; }
    public bool Verbose { get; set; }
    public long MaxFrameBytes { get; set; } = 16L * 1024 * 1024;
    public long MaxBodyBytes { get; set; } = 64L * 1024;
    public long RecallMaxAgeMs { get; set; } = 120_000;
    public string DataFile { get; set; } = "data/store.json";
    public int SnapshotIntervalMs { get; set; } = 5_000;

    public static ServerConfig Load(string[] args)
    {
        var config = new ServerConfig();
        config.ApplyFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"));
        config.ApplyFile(Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json"));
        config.ApplyEnvironment();
        config.ApplyArgs(args);
        return config;
    }

    private void ApplyFile(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is JsonObject root)
                ApplyNode(root);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[config] ignoring {path}: {ex.Message}");
        }
    }

    private void ApplyNode(JsonObject node)
    {
        foreach (var (key, value) in node)
        {
            if (value is null) continue;
            try
            {
                switch (key.ToLowerInvariant())
                {
                    case "peer": Peer = value.GetValue<string>(); break;
                    case "host": Host = value.GetValue<string>(); break;
                    case "tcpport": TcpPort = value.GetValue<int>(); break;
                    case "httpport": HttpPort = value.GetValue<int>(); break;
                    case "enabletcp": EnableTcp = value.GetValue<bool>(); break;
                    case "enablewebsocket": EnableWebSocket = value.GetValue<bool>(); break;
                    case "enablehttp": EnableHttp = value.GetValue<bool>(); break;
                    case "requireauth": RequireAuth = value.GetValue<bool>(); break;
                    case "echotosender": EchoToSender = value.GetValue<bool>(); break;
                    case "verbose": Verbose = value.GetValue<bool>(); break;
                    case "maxframebytes": MaxFrameBytes = value.GetValue<long>(); break;
                    case "maxbodybytes": MaxBodyBytes = value.GetValue<long>(); break;
                    case "recallmaxagems": RecallMaxAgeMs = value.GetValue<long>(); break;
                    case "datafile": DataFile = value.GetValue<string>(); break;
                    case "snapshotintervalms": SnapshotIntervalMs = value.GetValue<int>(); break;
                }
            }
            catch (Exception)
            {
                // Wrong JSON type for a known key: ignore that one entry.
            }
        }
    }

    private void ApplyEnvironment()
    {
        var node = new JsonObject();
        void Put(string env, string key)
        {
            var value = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrWhiteSpace(value)) node[key] = value;
        }

        Put("CHATPROTO_PEER", "peer");
        Put("CHATPROTO_HOST", "host");
        Put("CHATPROTO_TCP_PORT", "tcpPort");
        Put("CHATPROTO_HTTP_PORT", "httpPort");
        Put("CHATPROTO_REQUIRE_AUTH", "requireAuth");
        Put("CHATPROTO_ECHO", "echoToSender");
        Put("CHATPROTO_VERBOSE", "verbose");
        Put("CHATPROTO_MAX_BODY_BYTES", "maxBodyBytes");
        Put("CHATPROTO_DATA_FILE", "dataFile");
        Put("CHATPROTO_SNAPSHOT_INTERVAL_MS", "snapshotIntervalMs");
        ApplyNode(node);
    }

    private void ApplyArgs(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal)) continue;

            var body = arg[2..];
            string? inlineValue = null;
            var eq = body.IndexOf('=');
            if (eq >= 0)
            {
                inlineValue = body[(eq + 1)..];
                body = body[..eq];
            }

            string? Value(string name)
            {
                if (inlineValue is not null) return inlineValue;
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    return args[++i];
                return name; // boolean flag
            }

            switch (body.ToLowerInvariant())
            {
                case "peer": Peer = Value("peer")!; break;
                case "host": Host = Value("host")!; break;
                case "tcp-port": TcpPort = ParseInt(Value("tcp-port"), TcpPort); break;
                case "http-port": HttpPort = ParseInt(Value("http-port"), HttpPort); break;
                case "no-tcp": EnableTcp = false; break;
                case "no-ws": EnableWebSocket = false; break;
                case "no-http": EnableHttp = false; break;
                case "require-auth": RequireAuth = true; break;
                case "echo": EchoToSender = true; break;
                case "verbose": Verbose = true; break;
                case "max-frame": MaxFrameBytes = ParseLong(Value("max-frame"), MaxFrameBytes); break;
                case "max-body": MaxBodyBytes = ParseLong(Value("max-body"), MaxBodyBytes); break;
                case "recall-max-age": RecallMaxAgeMs = ParseLong(Value("recall-max-age"), RecallMaxAgeMs); break;
                case "data": DataFile = Value("data")!; break;
                case "snapshot-interval": SnapshotIntervalMs = ParseInt(Value("snapshot-interval"), SnapshotIntervalMs); break;
                case "help" or "h":
                    PrintHelp();
                    Environment.Exit(0);
                    break;
                default:
                    Console.Error.WriteLine($"[config] unknown flag --{body} (ignored)");
                    break;
            }
        }
    }

    private static int ParseInt(string? value, int fallback) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;

    private static long ParseLong(string? value, long fallback) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;

    private static void PrintHelp()
    {
        Console.WriteLine("chatproto-server — ChatProtocol backend");
        Console.WriteLine();
        Console.WriteLine("  chatproto-server [options]");
        Console.WriteLine();
        Console.WriteLine("  --peer <id>              peer id in welcome (default srv-a)");
        Console.WriteLine("  --host <addr>            bind address (default 0.0.0.0)");
        Console.WriteLine("  --tcp-port <port>        canonical TCP binding (0 = ephemeral)");
        Console.WriteLine("  --http-port <port>       WebSocket + HTTP bindings (0 = ephemeral)");
        Console.WriteLine("  --no-tcp | --no-ws | --no-http   disable a binding");
        Console.WriteLine("  --require-auth           reject hello without verifiable auth");
        Console.WriteLine("  --echo                   echo accepted messages to the sender too");
        Console.WriteLine("  --max-frame / --max-body advertised limits");
        Console.WriteLine("  --recall-max-age <ms>    recall window");
        Console.WriteLine("  --data <file>            snapshot file (default data/store.json)");
        Console.WriteLine("  --snapshot-interval <ms> autosave interval (default 5000)");
        Console.WriteLine("  --verbose                log frames");
    }
}
