using ChatProto.Server;

namespace ChatProto.ServerHost;

/// <summary>
/// Durable ChatProtocol backend host. Reuses the tested <see cref="TestServer"/> engine for all
/// protocol behaviour (framing, handshake, capabilities, control, history, resume) and adds:
/// configuration, snapshot persistence and graceful shutdown.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var config = ServerConfig.Load(args);
        var snapshot = new SnapshotStore(config.DataFile);
        var store = new MessageStore();

        var restored = snapshot.Load();
        if (restored.Count > 0)
        {
            store.Restore(restored);
            Console.WriteLine($"[store] restored {restored.Sum(c => c.Messages.Count)} message(s) from {snapshot.Path}");
        }

        var options = new ServerOptions
        {
            Peer = config.Peer,
            Host = config.Host,
            TcpPort = config.TcpPort,
            HttpPort = config.HttpPort,
            EnableTcp = config.EnableTcp,
            EnableWebSocket = config.EnableWebSocket,
            EnableHttp = config.EnableHttp,
            RequireAuth = config.RequireAuth,
            EchoToSender = config.EchoToSender,
            Verbose = config.Verbose,
            MaxFrameBytes = config.MaxFrameBytes,
            MaxBodyBytes = config.MaxBodyBytes,
            RecallMaxAgeMs = config.RecallMaxAgeMs
        };

        using var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            shutdown.Cancel();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => SafelySave(snapshot, store);

        TestServer server;
        try
        {
            server = TestServer.Start(options, config.Verbose ? Console.WriteLine : null, store);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[server] failed to start: {ex.Message}");
            return 1;
        }

        PrintBanner(config, server);

        var autosave = AutosaveAsync(snapshot, store, config.SnapshotIntervalMs, shutdown.Token);

        try
        {
            await Task.Delay(Timeout.Infinite, shutdown.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C / SIGTERM.
        }

        Console.WriteLine();
        Console.WriteLine("[server] shutting down…");
        await autosave.ConfigureAwait(false);
        await server.StopAsync().ConfigureAwait(false);
        SafelySave(snapshot, store);
        Console.WriteLine($"[store] saved to {snapshot.Path}");
        return 0;
    }

    private static async Task AutosaveAsync(SnapshotStore snapshot, MessageStore store, int intervalMs, CancellationToken ct)
    {
        if (intervalMs <= 0) return;

        while (true)
        {
            try
            {
                await Task.Delay(intervalMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            SafelySave(snapshot, store);
        }
    }

    private static void SafelySave(SnapshotStore snapshot, MessageStore store)
    {
        try
        {
            snapshot.Save(store.All());
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[store] save failed: {ex.Message}");
        }
    }

    private static void PrintBanner(ServerConfig config, TestServer server)
    {
        Console.WriteLine();
        Console.WriteLine("== ChatProtocol backend ==");
        Console.WriteLine($"  peer              {config.Peer}");
        foreach (var endpoint in server.Endpoints)
            Console.WriteLine($"  {endpoint.Scheme,-17} {endpoint.Url}");
        Console.WriteLine($"  auth              {(config.RequireAuth ? "required" : "optional")}");
        Console.WriteLine($"  echo to sender    {(config.EchoToSender ? "yes" : "no")}");
        Console.WriteLine($"  store             {config.DataFile} (every {config.SnapshotIntervalMs} ms)");
        Console.WriteLine($"  limits            max_frame_bytes={config.MaxFrameBytes}, max_body_bytes={config.MaxBodyBytes}");
        Console.WriteLine();
        foreach (var endpoint in server.Endpoints)
            Console.WriteLine($"    connect: chatproto connect {endpoint.Url} -c general");
        Console.WriteLine("  press Ctrl+C to stop");
    }
}
