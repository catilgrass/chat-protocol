namespace ChatProto.Cli;

/// <summary>Command dispatch.</summary>
public static class CliRunner
{
    public const string Version = ChatProto.Protocol.ProtocolInfo.ClientVersion;

    public static int Run(string[] argv)
    {
        if (argv.Length == 0)
        {
            Help();
            return 2;
        }

        var command = argv[0];
        var rest = argv.Skip(1).ToArray();

        // Global help/version short-circuits.
        if (command is "-h" or "--help" or "help" or "/?")
        {
            Help();
            return 0;
        }
        if (command is "-V" or "--version" or "version")
        {
            Out.Raw($"{BuildInfo.Name} {Version} (.NET {Environment.Version}, {BuildInfo.Runtime})");
            return 0;
        }

        var args = Args.Parse(rest);

        try
        {
            return command switch
            {
                "conformance" or "conf" => ConformanceCommand.Run(args),
                "hash" => BasicCommands.Hash(args),
                "canon" or "canonicalize" => BasicCommands.Canon(args),
                "render" => BasicCommands.Render(args),
                "ulid" => BasicCommands.Ulid(args),
                "keygen" => BasicCommands.Keygen(args),
                "verifydoc" => BasicCommands.VerifyDoc(args),
                "sig" => BasicCommands.Sig(args),
                "vectors" => BasicCommands.Vectors(args),
                "serve" => ServeCommand.Run(args),
                "connect" => ConnectCommand.Run(args),
                "selftest" => SelfTestCommand.Run(args),
                "fuzz" => FuzzCommand.Run(args),
                _ => Unknown(command)
            };
        }
        catch (CliUsageException ex)
        {
            Out.Red(ex.Message);
            Console.WriteLine();
            Console.WriteLine(ex.Hint);
            return 2;
        }
        catch (Exception ex)
        {
            Out.Red($"{command} failed: {ex.GetType().Name}: {ex.Message}");
            if (args.Has("verbose") || args.Has("trace")) Console.WriteLine(ex);
            return 1;
        }
    }

    private static int Unknown(string command)
    {
        Out.Red($"unknown command '{command}'");
        Console.WriteLine();
        Help();
        return 2;
    }

    public static void Help()
    {
        Out.Bold("chatproto — ChatProtocol v1 test client & test server");
        Out.Dim($"version {Version} · protocol version 1 · spec: github.com/catilgrass/chat-protocol");

        Console.WriteLine();
        Out.BoldInline("USAGE");
        Console.WriteLine("  chatproto <command> [options]");
        Console.WriteLine("  Run `chatproto <command> --help` for a command's options.");

        Console.WriteLine();
        Out.BoldInline("COMMANDS");
        var rows = new (string Name, string Desc)[]
        {
            ("conformance", "Run the spec's conformance vectors (works offline, vectors embedded)"),
            ("selftest",    "End-to-end self-test: built-in server + client over all three bindings"),
            ("serve",       "Run the built-in ChatProtocol test server"),
            ("connect",     "Connect to a server and chat; also runs scripted scenarios"),
            ("fuzz",        "Send malformed / hostile frames to a server and check it survives"),
            ("hash",        "Compute an extension type hash from a JSON schema"),
            ("canon",       "Print the RFC 8785 (JCS) canonical form of a JSON document"),
            ("render",      "Render a message envelope, including root-type degradation"),
            ("keygen",      "Generate an Ed25519 identity/device key and its actor id"),
            ("vectors",     "List or dump the embedded conformance vectors"),
            ("ulid",        "Print fresh message ids"),
            ("version",     "Print version information"),
        };
        foreach (var (name, desc) in rows)
        {
            Console.Write("  ");
            Out.BoldInline(name.PadRight(14));
            Console.WriteLine(desc);
        }

        Console.WriteLine();
        Out.BoldInline("ENDPOINTS");
        Console.WriteLine("  tcp://127.0.0.1:7480        canonical binding (u32 length + JSON)");
        Console.WriteLine("  ws://127.0.0.1:7481/chat     WebSocket binding, subprotocol chatproto.v1");
        Console.WriteLine("  http://127.0.0.1:7482        HTTP binding (POST /chat/frames + long-poll)");
        Console.WriteLine("  tls://host:7481             TCP inside TLS; use --insecure to skip cert checks");

        Console.WriteLine();
        Out.BoldInline("QUICK START");
        Console.WriteLine("  chatproto conformance");
        Console.WriteLine("  chatproto selftest");
        Console.WriteLine("  chatproto serve --listen tcp://127.0.0.1:7480");
        Console.WriteLine("  chatproto connect tcp://127.0.0.1:7480 -c general");
    }
}

public sealed class CliUsageException(string message, string hint) : Exception(message)
{
    public string Hint { get; } = hint;
}

public static class BuildInfo
{
    public const string Name = "chatproto";
    public static string Runtime =>
        System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier;
}
