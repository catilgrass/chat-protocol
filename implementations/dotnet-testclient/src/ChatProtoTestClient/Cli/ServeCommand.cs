using ChatProto.Bindings;
using ChatProto.Server;

namespace ChatProto.Cli;

/// <summary>Runs the built-in ChatProtocol test peer.</summary>
public static class ServeCommand
{
    public static int Run(Args args)
    {
        if (args.Has("help"))
        {
            Out.Bold("chatproto serve — built-in ChatProtocol test server");
            Console.WriteLine();
            Console.WriteLine("  chatproto serve [--listen <endpoint[,endpoint...]>] [options]");
            Console.WriteLine();
            Console.WriteLine("OPTIONS");
            Out.Kv("--listen", "127.0.0.1:7480, ws://127.0.0.1:7481/chat  (default: tcp + ws + http)");
            Out.Kv("--peer", "peer id announced in welcome (default srv-a)");
            Out.Kv("--tcp-port / --http-port", "use 0 for an ephemeral port (default 0)");
            Out.Kv("--max-frame / --max-body", "limits advertised in welcome");
            Out.Kv("--require-auth", "reject a hello that has no verifiable auth");
            Out.Kv("--echo", "echo accepted messages back to the sender as well");
            Out.Kv("--lax", "accept non-conformant input (useful for client fuzzing)");
            Out.Kv("--latency <ms>", "delay every inbound frame");
            Out.Kv("--verbose", "log every frame in both directions");
            return 0;
        }

        var options = new ServerOptions
        {
            Peer = args.Value("peer", "srv-a")!,
            Host = args.Value("host", "127.0.0.1")!,
            RequireAuth = args.Has("require-auth"),
            EchoToSender = args.Has("echo"),
            Lax = args.Has("lax"),
            Verbose = args.Has("verbose"),
            LatencyMs = args.Int("latency", 0),
            MaxFrameBytes = args.Long("max-frame", ServerDefaults.MaxFrameBytes),
            MaxBodyBytes = args.Long("max-body", ServerDefaults.MaxBodyBytes)
        };

        var listen = args.Value("listen");
        if (listen is null)
        {
            options.TcpPort = 0;
            options.HttpPort = 0;
            options.EnableTcp = !args.Has("no-tcp");
            options.EnableWebSocket = !args.Has("no-ws");
            options.EnableHttp = !args.Has("no-http");
        }
        else
        {
            options.EnableTcp = false;
            options.EnableWebSocket = false;
            options.EnableHttp = false;

            foreach (var raw in listen.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var endpoint = Endpoint.Parse(raw);
                switch (endpoint.Kind)
                {
                    case BindingKind.Tcp:
                        options.EnableTcp = true;
                        options.TcpPort = endpoint.Port;
                        options.Host = endpoint.Host;
                        break;
                    case BindingKind.WebSocket:
                    case BindingKind.Http:
                        options.EnableWebSocket |= endpoint.Kind == BindingKind.WebSocket;
                        options.EnableHttp |= endpoint.Kind == BindingKind.Http;
                        options.HttpPort = endpoint.Port;
                        options.Host = endpoint.Host;
                        break;
                    default:
                        throw new CliUsageException(
                            $"serve does not host '{endpoint.Scheme}' (TLS termination belongs to a proxy)",
                            "use tcp://, ws:// or http://");
                }
            }
        }

        if (args.Has("tcp-port")) { options.EnableTcp = true; options.TcpPort = args.Int("tcp-port", 0); }
        if (args.Has("http-port")) { options.EnableWebSocket = true; options.EnableHttp = true; options.HttpPort = args.Int("http-port", 0); }

        using var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            shutdown.Cancel();
        };

        var server = TestServer.Start(options, message => Out.Dim(message));

        Out.Section("ChatProtocol test server");
        Out.Kv("peer", options.Peer);
        foreach (var endpoint in server.Endpoints)
            Out.Kv(endpoint.Scheme, endpoint.Url);
        Out.Kv("auth", options.RequireAuth ? "required" : "optional");
        Out.Kv("echo to sender", options.EchoToSender ? "yes" : "no");
        Out.Kv("limits", $"max_frame_bytes={options.MaxFrameBytes}, max_body_bytes={options.MaxBodyBytes}");

        Console.WriteLine();
        Out.Dim("  connect a client:");
        foreach (var endpoint in server.Endpoints)
            Out.Dim($"    chatproto connect {endpoint.Url} -c general");
        Out.Dim("  press Ctrl+C to stop");

        try
        {
            shutdown.Token.WaitHandle.WaitOne();
        }
        finally
        {
            Out.Section("Shutting down");
            server.StopAsync().GetAwaiter().GetResult();
            foreach (var conversation in server.Store.All())
                Out.Kv($"conv {conversation.Conv}", $"{conversation.Messages.Count} message(s), last seq {conversation.LastSeq}");
        }

        return 0;
    }
}

public static class ServerDefaults
{
    public const long MaxFrameBytes = 16L * 1024 * 1024;
    public const long MaxBodyBytes = 64L * 1024;
}
