using System.Text;
using System.Text.Json.Nodes;
using ChatProto.Crypto;
using ChatProto.Json;
using ChatProto.Protocol;

namespace ChatProto.Cli;

/// <summary>Small, dependency-free helper commands.</summary>
public static class BasicCommands
{
    // ---------------------------------------------------------------- keygen

    public static int Keygen(Args args)
    {
        if (args.Has("help"))
        {
            Out.Bold("chatproto keygen — identity and device material (SPEC/11)");
            Console.WriteLine();
            Console.WriteLine("  chatproto keygen [--device-name <name>] [--peer <peer>] [--json]");
            Console.WriteLine();
            Console.WriteLine("Creates an Ed25519 + ML-DSA-65 identity, derives its actor id");
            Console.WriteLine("  actor = \"ad1_\" + HEX(SHA-256(JCS(identity_pubkey)))");
            Console.WriteLine("issues a device certificate signed by the identity key, and prints a ready-to-send");
            Console.WriteLine("`auth` object for the hello frame.");
            return 0;
        }

        using var identity = Identity.Create();
        using var device = Device.Create();
        var deviceName = args.Value("device-name", "chatproto-test-client")!;
        var peer = args.Value("peer", "srv-a");

        var cert = device.Certificate(identity, deviceName);
        var document = identity.IdentityDocument([cert]);
        var auth = Auth.Build(identity, device, peer, protocolVersion: 1);

        if (args.Has("json"))
        {
            Out.Raw(Js.Pretty(new JsonObject
            {
                ["actor"] = identity.Actor,
                ["ed25519_seed_hex"] = Convert.ToHexStringLower(identity.Keys.Ed25519Seed),
                ["mldsa65_seed_hex"] = Convert.ToHexStringLower(identity.Keys.MlDsaSeed),
                ["identity_key"] = identity.Keys.PublicKeyJson(),
                ["device"] = device.DeviceId,
                ["device_seed_hex"] = Convert.ToHexStringLower(device.Keys.Ed25519Seed),
                ["device_certificate"] = cert,
                ["identity_document"] = document,
                ["auth"] = auth
            }));
            return 0;
        }

        Out.Section("Identity");
        Out.Kv("actor", identity.Actor);
        Out.Kv("suite", Identity.SignatureSuite);
        Out.Kv("ed25519 seed (hex)", Convert.ToHexStringLower(identity.Keys.Ed25519Seed));
        Out.Kv("ml-dsa-65 seed (hex)", Convert.ToHexStringLower(identity.Keys.MlDsaSeed));
        Out.Kv("ed25519 pubkey (b64)", Convert.ToBase64String(identity.Keys.Ed25519PublicKey));
        Out.Kv("ml-dsa-65 pubkey (b64)", Convert.ToBase64String(identity.Keys.MlDsaPublicKey));

        Out.Section("Device");
        Out.Kv("device", device.DeviceId);
        Out.Kv("name", deviceName);

        Out.Section("Device certificate (§11.4)");
        Out.Raw(Js.Pretty(cert));

        Out.Section($"Auth payload for hello (§11.3, peer \"{peer}\")");
        Out.Raw(Js.Pretty(auth));
        Out.Dim("  signed bytes: \"chatproto-auth-v1\" 0x00 peer 0x00 version 0x00 nonce 0x00 ts 0x00 device");
        return 0;
    }

    // ------------------------------------------------------------- verifydoc

    public static int VerifyDoc(Args args)
    {
        var target = args.At(0);
        if (target is null || args.Has("help"))
        {
            Out.Bold("chatproto verifydoc — verify an identity document");
            Console.WriteLine();
            Console.WriteLine("  chatproto verifydoc <identity-document.json>");
            Console.WriteLine();
            Console.WriteLine("Checks the two §11.2 MUSTs: actor == ad1_ + SHA-256(JCS(identity_key)), and the");
            Console.WriteLine("document signature verifies with that identity key. Also verifies each embedded");
            Console.WriteLine("device certificate against the identity key.");
            return target is null && !args.Has("help") ? 2 : 0;
        }

        var input = target == "-" ? Console.In.ReadToEnd()
            : File.Exists(target) ? File.ReadAllText(target)
            : target;

        if (JsonNode.Parse(input) is not JsonObject document)
            throw new CliUsageException("input must be a JSON object", "");

        var checks = new Checks();
        var identityKey = Js.ChildObj(document, "identity_key");
        if (identityKey is null)
        {
            Out.Red("identity_key missing");
            return 1;
        }

        var actor = Js.Str(document, "actor") ?? "";
        var computed = Identity.ActorOf(identityKey);
        checks.Equals("actor reproduces from identity_key", actor, computed);
        Out.Kv("actor", actor);

        checks.Check(Identity.VerifyIdentityDocument(document, out var error), "identity document signature", error);

        if (Js.ChildArr(document, "devices") is { } devices)
        {
            var index = 0;
            foreach (var cert in devices)
            {
                index++;
                if (cert is not JsonObject certificate) continue;
                var ok = Device.VerifyCertificate(certificate, identityKey, out var certError);
                checks.Check(ok, $"device certificate [{index}] {Js.Str(certificate, "device")}", certError);
            }
        }

        return checks.Finish("verifydoc");
    }

    // -------------------------------------------------------------------- sig

    public static int Sig(Args args)
    {
        if (args.Has("help") || args.Positional.Count == 0)
        {
            Out.Bold("chatproto sig — raw Ed25519 signatures (auth-chain testing)");
            Console.WriteLine();
            Console.WriteLine("  chatproto sig sign   --seed <hex32> --message <text|@file>");
            Console.WriteLine("  chatproto sig verify --pubkey <hex32> --message <text|@file> --sig <hex128>");
            Console.WriteLine();
            Console.WriteLine("Useful for building/checking the device-key signature in hello.auth without");
            Console.WriteLine("standing up an identity. Seeds are 32-byte hex; signatures are 64-byte hex.");
            return args.Positional.Count == 0 && !args.Has("help") ? 2 : 0;
        }

        var mode = args.At(0);
        var message = ReadMessage(args.Value("message"));

        switch (mode)
        {
            case "sign":
                {
                    var seedHex = args.Value("seed") ?? throw new CliUsageException("--seed <hex32> is required", "");
                    var seed = ParseHex(seedHex, Ed25519.SeedSize, "seed");
                    var signature = Ed25519.Sign(seed, message);
                    Out.Raw(Convert.ToHexStringLower(signature));
                    return 0;
                }

            case "verify":
                {
                    var pubHex = args.Value("pubkey") ?? throw new CliUsageException("--pubkey <hex32> is required", "");
                    var sigHex = args.Value("sig") ?? throw new CliUsageException("--sig <hex128> is required", "");
                    var publicKey = ParseHex(pubHex, Ed25519.PublicKeySize, "pubkey");
                    var signature = ParseHex(sigHex, Ed25519.SignatureSize, "sig");

                    if (Ed25519.Verify(publicKey, message, signature))
                    {
                        Out.Green("valid signature");
                        return 0;
                    }
                    Out.Red("signature does not verify");
                    return 1;
                }

            default:
                throw new CliUsageException($"unknown sig mode '{mode}'", "use: chatproto sig sign|verify --help");
        }
    }

    private static byte[] ReadMessage(string? spec)
    {
        if (spec is null) return [];
        if (spec.StartsWith('@')) return File.ReadAllBytes(spec[1..]);
        return Encoding.UTF8.GetBytes(spec);
    }

    private static byte[] ParseHex(string hex, int expectedBytes, string label)
    {
        byte[] bytes;
        try { bytes = Convert.FromHexString(hex); }
        catch (FormatException) { throw new CliUsageException($"{label} is not valid hex", ""); }

        if (bytes.Length != expectedBytes)
            throw new CliUsageException($"{label} must be {expectedBytes} bytes ({expectedBytes * 2} hex chars), got {bytes.Length}",
                "");
        return bytes;
    }

    // ------------------------------------------------------------------ hash

    public static int Hash(Args args)
    {
        if (args.Has("help") || args.Positional.Count == 0)
        {
            Out.Bold("chatproto hash — extension type hash");
            Console.WriteLine();
            Console.WriteLine("  chatproto hash <type-name> <schema.json> [--salt <salt>] [--json]");
            Console.WriteLine("  chatproto hash <type-name> --schema '<inline json>'");
            Console.WriteLine();
            Console.WriteLine("Computes SPEC/06 §6.4:");
            Console.WriteLine("  HEX( SHA-256( UTF8(salt) || 0x00 || UTF8(name) || 0x00 || UTF8(JCS(schema)) ) )");
            return args.Positional.Count == 0 && !args.Has("help") ? 2 : 0;
        }

        var name = args.At(0)!;
        var schemaArg = args.Value("schema") ?? args.At(1);
        if (schemaArg is null)
            throw new CliUsageException("hash needs a schema file or --schema '<json>'",
                "example: chatproto hash acme/poll poll-schema.json");

        var json = File.Exists(schemaArg) ? File.ReadAllText(schemaArg) : schemaArg;
        var schema = JsonNode.Parse(json) ?? throw new CliUsageException("schema is empty", "");

        if (!TypeHash.IsExtensionName(name))
            Out.Warn($"'{name}' has no namespace (no '/'); extension types should use namespace/name");

        var salt = args.Value("salt") ?? TypeHash.DefaultSalt;
        var canonical = Jcs.Canonicalize(schema);
        var hash = TypeHash.Compute(name, schema, salt);

        if (args.Has("json"))
        {
            Out.Raw(Js.Pretty(new JsonObject
            {
                ["name"] = name,
                ["salt"] = salt,
                ["canonical"] = canonical,
                ["type_hash"] = hash
            }));
            return 0;
        }

        Out.Kv("type name", name);
        Out.Kv("salt", salt);
        Out.Kv("canonical (JCS)", canonical);
        Out.Kv("type hash", hash);
        return 0;
    }

    // ----------------------------------------------------------------- canon

    public static int Canon(Args args)
    {
        var target = args.At(0);
        if (target is null || args.Has("help"))
        {
            Out.Bold("chatproto canon — RFC 8785 (JCS) canonicalization");
            Console.WriteLine();
            Console.WriteLine("  chatproto canon <file.json>   |   chatproto canon -   (stdin)");
            Console.WriteLine("  chatproto canon '<inline json>'");
            Console.WriteLine();
            Console.WriteLine("Object members are sorted by UTF-16 code units, strings escaped like");
            Console.WriteLine("JSON.stringify, and numbers formatted per ECMAScript Number::toString.");
            return target is null && !args.Has("help") ? 2 : 0;
        }

        string input;
        if (target == "-")
        {
            input = Console.In.ReadToEnd();
        }
        else if (File.Exists(target))
        {
            input = File.ReadAllText(target);
        }
        else
        {
            input = target;
        }

        var node = JsonNode.Parse(input) ?? throw new CliUsageException("input is empty", "");
        var canonical = Jcs.Canonicalize(node);

        if (args.Has("hex")) Out.Raw(Convert.ToHexStringLower(Encoding.UTF8.GetBytes(canonical)));
        else if (args.Has("pretty")) Out.Raw(Js.Pretty(JsonNode.Parse(canonical)));
        else Out.Raw(canonical);

        return 0;
    }

    // ----------------------------------------------------------------- render

    public static int Render(Args args)
    {
        var target = args.At(0);
        if (target is null || args.Has("help"))
        {
            Out.Bold("chatproto render — parse and degrade a message envelope");
            Console.WriteLine();
            Console.WriteLine("  chatproto render <message.json> [--type <receiver-type>] [--hash <receiver-hash>]");
            Console.WriteLine();
            Console.WriteLine("Validates the envelope (03-message-model.md) and shows what a receiver that does");
            Console.WriteLine("not know the message type would see after degrading to the root type (§4.4).");
            return target is null && !args.Has("help") ? 2 : 0;
        }

        var input = target == "-" ? Console.In.ReadToEnd()
            : File.Exists(target) ? File.ReadAllText(target)
            : target;

        if (JsonNode.Parse(input) is not JsonObject msg)
            throw new CliUsageException("input must be a JSON object envelope", "");

        var errors = Envelope.Validate(msg, serverToClient: true);
        var type = Js.Str(msg, "type") ?? "?";
        var root = Js.Str(msg, "root") ?? "?";
        var body = Js.Get(msg, "body");

        Out.Section("Envelope");
        Out.Kv("v", Js.Long(msg, "v")?.ToString());
        Out.Kv("kind", Js.Str(msg, "kind"));
        Out.Kv("conv", Js.Str(msg, "conv"));
        Out.Kv("id", Js.Str(msg, "id"));
        Out.Kv("from", Js.Str(msg, "from"));
        Out.Kv("ts", Js.Long(msg, "ts") is { } ts ? $"{ts} ({DateTimeOffset.FromUnixTimeMilliseconds(ts):u})" : null);
        Out.Kv("seq", Js.Long(msg, "seq")?.ToString() ?? "(none)");
        Out.Kv("type", type);
        Out.Kv("root", root);
        Out.Kv("type_hash", Js.Str(msg, "type_hash") ?? "(null)");
        Out.Kv("ephemeral", (Js.Bool(msg, "ephemeral") ?? false).ToString());
        Out.Kv("reply_to", Js.Str(msg, "reply_to"));
        Out.Kv("mentions", Js.ChildArr(msg, "mentions") is { Count: > 0 } m ? string.Join(", ", m) : null);

        if (errors.Count == 0)
        {
            Out.Section("Validation");
            Out.Green("  envelope is valid");
        }
        else
        {
            Out.Section("Validation");
            foreach (var error in errors) Out.Fail(error.ToString());
        }

        var receiverType = args.Value("type");
        var receiverHash = args.Value("hash");
        var knowsType = receiverType is null
            ? !TypeHash.IsExtensionName(type)
            : receiverType == type && (receiverHash is null || receiverHash == Js.Str(msg, "type_hash"));

        Out.Section($"Rendering (this client shows it as {(knowsType ? "the type itself" : $"a degraded '{root}'")})");
        Out.Raw("  " + Content.Render(type, root, body));

        Out.Section($"Degradation (receiver does {(knowsType ? "" : "NOT ")}support '{type}')");
        if (knowsType)
        {
            Out.Dim("  receiver understands the type; no degradation needed");
        }
        else
        {
            var degraded = Content.Degrade(root, body);
            if (degraded.Count == 0) Out.Dim($"  nothing degradable for root '{root}'");
            foreach (var (key, value) in degraded)
                Out.Kv(key, value.Length > 120 ? value[..120] + "…" : value);
            Out.Info("");
            Out.Raw("  " + Content.Render(type, root, body));
        }

        return errors.Count == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------- ulid

    public static int Ulid(Args args)
    {
        if (args.Has("help"))
        {
            Out.Bold("chatproto ulid [--count n] [--uuid7]");
            Console.WriteLine();
            Console.WriteLine("Message ids (03-message-model.md §3.3): a 48-bit millisecond timestamp plus");
            Console.WriteLine("80 random bits, Crockford base32. --uuid7 prints RFC 9562 UUIDv7 instead.");
            return 0;
        }

        var count = Math.Clamp(args.Int("count", 1), 1, 10_000);
        for (var i = 0; i < count; i++)
            Out.Raw(args.Has("uuid7") ? Ids.NewUuidV7() : Ids.NewUlid());
        return 0;
    }

    // ---------------------------------------------------------------- vectors

    public static int Vectors(Args args)
    {
        if (args.Has("dump"))
        {
            var name = args.Value("dump")!;
            Out.Raw(Assets.ReadText(name));
            return 0;
        }

        if (args.At(0) is { } positional)
        {
            Out.Raw(Assets.ReadText(positional));
            return 0;
        }

        Out.Bold("Embedded conformance vectors");
        foreach (var name in Assets.Available.OrderBy(n => n, StringComparer.Ordinal))
            Out.Raw("  " + name);
        Console.WriteLine();
        Out.Dim("dump one with: chatproto vectors <name>   (or --dump <name>)");
        return 0;
    }
}
