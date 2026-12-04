using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChatProto.Crypto;
using ChatProto.Json;
using ChatProto.Protocol;

namespace ChatProto.Cli;

/// <summary>
/// Runs the spec's conformance vectors (SPEC/conformance/README.md) plus the client's own
/// codec/crypto self-checks. Everything needed is embedded in the executable, so this command
/// works from a bare single-file exe with no side files.
/// </summary>
public static class ConformanceCommand
{
    public static int Run(Args args)
    {
        var dir = args.Value("vectors");
        var checks = new Checks();

        Out.Bold("ChatProtocol conformance");
        Out.Dim($"protocol version 1 · generated {DateTimeOffset.UtcNow:u}" +
                (dir is null ? " · vectors: embedded" : $" · vectors: {dir}"));

        JcsGroup(checks, dir);
        TypeHashGroup(checks, dir);
        MessageGroup(checks, dir);
        FrameGroup(checks);
        IdGroup(checks);
        Ed25519Group(checks);
        IdentityGroup(checks);

        return checks.Finish("conformance");
    }

    private static JsonObject Load(string? dir, string fileName) =>
        dir is null
            ? Assets.ReadJson(fileName)
            : Assets.LoadJson(Path.Combine(dir, fileName), fileName);

    // ---------------------------------------------------------------- JCS

    private static void JcsGroup(Checks checks, string? dir)
    {
        Out.Section("JCS — RFC 8785 canonicalization");
        var vectors = Load(dir, "jcs-vectors.json");

        var i = 0;
        foreach (var vector in vectors["numbers"]!.AsArray())
        {
            i++;
            var value = vector!["value"]!.GetValue<double>();
            var expected = vector["canonical"]!.GetValue<string>();
            string actual;
            try { actual = Jcs.FormatNumber(value); }
            catch (Exception ex) { actual = "<" + ex.Message + ">"; }
            checks.Equals($"number[{i}] {expected}", expected, actual);
        }

        i = 0;
        foreach (var vector in vectors["strings"]!.AsArray())
        {
            i++;
            var input = vector!["input"]!.GetValue<string>();
            var expected = vector["canonical"]!.GetValue<string>();
            string actual;
            try { actual = Jcs.Canonicalize(JsonValue.Create(input)); }
            catch (Exception ex) { actual = "<" + ex.Message + ">"; }
            checks.Equals($"string[{i}] {Printable(input)}", expected, actual);
        }

        foreach (var vector in vectors["objects"]!.AsArray())
        {
            var id = vector!["id"]!.GetValue<string>();
            var expected = vector["canonical"]!.GetValue<string>();
            var actual = Jcs.Canonicalize(vector["value"]);
            checks.Equals($"object {id}", expected, actual);
        }

        // Non-finite numbers are not representable and MUST be rejected.
        foreach (var bad in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            try { _ = Jcs.FormatNumber(bad); checks.Fail($"reject {bad}", "no exception"); }
            catch (JcsException) { checks.Pass($"reject {bad}"); }
            catch (Exception ex) { checks.Fail($"reject {bad}", ex.GetType().Name); }
        }

        // Lone surrogates are not valid I-JSON text.
        try
        {
            _ = Jcs.Canonicalize(JsonValue.Create("bad \ud800 here"));
            checks.Fail("reject lone surrogate", "no exception");
        }
        catch (JcsException) { checks.Pass("reject lone surrogate"); }

        // Canonical output is a fixed point: canonicalizing it again must not change it.
        var node = JsonNode.Parse("{\"b\":2,\"a\":{\"d\":null,\"c\":[1,2]}}")!;
        var once = Jcs.Canonicalize(node);
        var twice = Jcs.Canonicalize(JsonNode.Parse(once));
        checks.Equals("canonicalization is idempotent", once, twice);

        // Regression: values built in code (not parsed from text) must canonicalize identically to
        // their parsed form. JsonValue<long> used to throw when read as a double.
        var built = new JsonObject
        {
            ["issued"] = JsonValue.Create(1730000000000L),
            ["expires"] = JsonValue.Create(1761536000000L),
            ["v"] = JsonValue.Create(1),
            ["ok"] = JsonValue.Create(true),
            ["nothing"] = null,
            ["name"] = JsonValue.Create("device")
        };
        var parsedEquivalent = JsonNode.Parse(
            "{\"issued\":1730000000000,\"expires\":1761536000000,\"v\":1,\"ok\":true,\"nothing\":null,\"name\":\"device\"}")!;

        string builtCanonical;
        try
        {
            builtCanonical = Jcs.Canonicalize(built);
            checks.Equals("code-built object canonicalizes", Jcs.Canonicalize(parsedEquivalent), builtCanonical);
        }
        catch (Exception ex)
        {
            checks.Fail("code-built object canonicalizes", $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    // ------------------------------------------------------------ type hash

    private static void TypeHashGroup(Checks checks, string? dir)
    {
        Out.Section("Extension type hashes — SHA-256(salt || 0x00 || name || 0x00 || JCS(schema))");
        var vectors = Load(dir, "type-hashes.json");
        var salt = Js.Str(vectors, "salt") ?? TypeHash.DefaultSalt;
        checks.Equals("salt is chatproto-ext-v1", TypeHash.DefaultSalt, salt);

        var seen = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var vector in vectors["vectors"]!.AsArray())
        {
            var v = vector!;
            var id = Js.Str(v, "id") ?? "?";
            var name = Js.Str(v, "name") ?? throw new InvalidDataException($"{id}: missing name");
            var schema = v["schema"] ?? throw new InvalidDataException($"{id}: missing schema");
            var expectedCanonical = Js.Str(v, "canonical") ?? "";
            var expectedHash = Js.Str(v, "hash") ?? "";

            var canonical = Jcs.Canonicalize(schema);
            checks.Equals($"{id} canonical", expectedCanonical, canonical);

            var hash = TypeHash.Compute(name, schema, salt);
            checks.Equals($"{id} hash", expectedHash, hash);

            // A hash MUST pin both the name and the schema: identical hashes only for identical pairs.
            var key = name + "\u0000" + canonical;
            if (seen.TryGetValue(hash, out var existing))
                checks.Check(existing == key, $"{id} hash collision check",
                    $"hash {hash} shared by different (name, schema) pairs");
            else
                seen[hash] = key;

            // The declared degrade target must be a content root (§6.3).
            var xRoot = Js.Str(schema, "x-root");
            checks.Check(xRoot is not null && Content.IsContentRoot(xRoot),
                $"{id} x-root '{xRoot}' is a content root", "x-root missing or not a content root");

            // A text-rooted schema must require the root's mandatory field.
            if (xRoot == "text")
            {
                var required = (Js.ChildArr(schema, "required") ?? []).Select(n => n?.GetValue<string>()).ToList();
                checks.Check(required.Contains("text"), $"{id} requires 'text'", "text-rooted schema must require 'text'");
            }
        }

        // ext-neg-001 must not collide with ext-001 (same name, different schema).
        var positives = vectors["vectors"]!.AsArray()
            .Select(v => (Id: Js.Str(v, "id"), Name: Js.Str(v, "name"), Hash: Js.Str(v, "hash")))
            .ToList();
        var poll = positives.FirstOrDefault(p => p.Id == "ext-001");
        var neg = positives.FirstOrDefault(p => p.Id == "ext-neg-001");
        if (poll.Hash is not null && neg.Hash is not null)
            checks.Check(poll.Name == neg.Name && poll.Hash != neg.Hash,
                "ext-neg-001 is a different type from ext-001",
                $"expected same name and different hash, got {poll.Name}/{poll.Hash} vs {neg.Name}/{neg.Hash}");
    }

    // -------------------------------------------------------------- messages

    private static void MessageGroup(Checks checks, string? dir)
    {
        Out.Section("Message envelopes, root types and degradation");
        var vectors = Load(dir, "messages.json");
        var typeHashes = Load(dir, "type-hashes.json");

        var pollHash = typeHashes["vectors"]!.AsArray()
            .FirstOrDefault(v => Js.Str(v, "id") == "ext-001") is { } pv ? Js.Str(pv, "hash") : null;

        foreach (var vector in vectors["vectors"]!.AsArray())
        {
            var v = vector!;
            var id = Js.Str(v, "id") ?? "?";
            var msgNode = v["message"] ?? throw new InvalidDataException($"{id}: missing message");
            var expect = Js.ChildObj(v, "expect") ?? new JsonObject();
            var msg = msgNode.AsObject();

            // 1. envelope validity (as a message stored by the server: seq may be present)
            var errors = Envelope.Validate(msg, serverToClient: true);
            checks.Check(errors.Count == 0, $"{id} envelope valid",
                string.Join("; ", errors.Select(e => e.ToString())));

            // 2. expect.root == message.root
            var root = Js.Str(msg, "root") ?? "";
            var expectRoot = Js.Str(expect, "root") ?? "";
            checks.Equals($"{id} root", expectRoot, root);

            // 3. degradation: every declared field readable after degrading to root
            var degraded = Content.Degrade(root, Js.Get(msg, "body"));
            var degradeFields = (Js.ChildArr(expect, "degrade") ?? [])
                .Select(n => n?.GetValue<string>())
                .Where(s => s is not null)
                .Cast<string>()
                .ToList();
            var missing = degradeFields.Where(f => !degraded.ContainsKey(f)).ToList();
            checks.Check(missing.Count == 0, $"{id} degrades to '{root}' ({string.Join("+", degradeFields)})",
                $"missing degraded fields: {string.Join(", ", missing)}");

            // 4. seq rules
            var seqRequired = Js.Bool(expect, "seq_required") ?? true;
            var hasSeq = Js.Long(msg, "seq") is not null;
            checks.Check(seqRequired == hasSeq, $"{id} seq {(seqRequired ? "required" : "absent")}",
                $"seq_required={seqRequired} but message seq={(hasSeq ? Js.Long(msg, "seq") : "null")}");

            // 5. ephemeral flag
            if (Js.Bool(expect, "ephemeral") is { } wantEphemeral)
                checks.Check((Js.Bool(msg, "ephemeral") ?? false) == wantEphemeral,
                    $"{id} ephemeral={wantEphemeral}", "ephemeral flag mismatch");

            // 6. control op
            if (Js.Str(expect, "op") is { } expectedOp)
                checks.Equals($"{id} op", expectedOp, Js.Str(Js.Get(msg, "body"), "op") ?? "");

            // 7. extension types carry a matching hash
            var type = Js.Str(msg, "type") ?? "";
            if (TypeHash.IsExtensionName(type))
            {
                var hash = Js.Str(msg, "type_hash");
                checks.Check(hash is { Length: 64 }, $"{id} carries type_hash", "extension type without a 64-char hash");
                if (id == "msg-extension-poll" && pollHash is not null)
                    checks.Equals("msg-extension-poll ↔ ext-001 hash link", pollHash, hash ?? "");
            }

            // 8. rendering never throws and never loses the degraded content
            try
            {
                var rendered = Content.Render(type, root, Js.Get(msg, "body"));
                checks.Check(rendered.Length > 0, $"{id} renders", "empty rendering");
            }
            catch (Exception ex)
            {
                checks.Fail($"{id} renders", ex.Message);
            }

            // 9. client-built messages must satisfy the same validator
            var rebuilt = Envelope.Build(
                Js.Str(msg, "conv")!, Js.Str(msg, "from")!, type, root,
                Js.Get(msg, "body")!.DeepClone().AsObject(),
                id: Js.Str(msg, "id"), ts: Js.Long(msg, "ts"),
                ephemeral: Js.Bool(msg, "ephemeral") ?? false,
                typeHash: Js.Str(msg, "type_hash"),
                fromDevice: Js.Str(msg, "from_device"));
            var rebuildErrors = Envelope.Validate(rebuilt, serverToClient: false);
            checks.Check(rebuildErrors.Count == 0, $"{id} rebuild valid as client message",
                string.Join("; ", rebuildErrors.Select(e => e.ToString())));
        }
    }

    // ----------------------------------------------------------------- frames

    private static void FrameGroup(Checks checks)
    {
        Out.Section("Frame codec — u32 big-endian length + UTF-8 JSON");

        var payload = Js.Compact(Envelope.Text("c_1", "u_1", "héllo 世界"));
        var packed = Wire.Pack(payload);
        var declared = (packed[0] << 24) | (packed[1] << 16) | (packed[2] << 8) | packed[3];
        checks.Check(declared == packed.Length - 4, "length prefix is payload byte count (not char count)",
            $"declared {declared}, payload bytes {packed.Length - 4}");

        using var ms = new MemoryStream(packed);
        var readBack = Wire.ReadPayloadAsync(ms, Wire.DefaultMaxFrameBytes, CancellationToken.None).GetAwaiter().GetResult();
        checks.Check(readBack is not null && Encoding.UTF8.GetString(readBack) == payload,
            "pack/read roundtrip preserves bytes", "payload mismatch");

        // Oversized length must be rejected without allocating the payload.
        var bomb = new byte[] { 0x7F, 0xFF, 0xFF, 0xFF };
        using var bombStream = new MemoryStream(bomb);
        try
        {
            _ = Wire.ReadPayloadAsync(bombStream, Wire.DefaultMaxFrameBytes, CancellationToken.None).GetAwaiter().GetResult();
            checks.Fail("oversized frame rejected", "no exception");
        }
        catch (FrameTooLargeException) { checks.Pass("oversized frame rejected"); }
        catch (Exception ex) { checks.Fail("oversized frame rejected", ex.GetType().Name); }

        // Clean EOF before a header is not an error.
        using var eof = new MemoryStream();
        var none = Wire.ReadPayloadAsync(eof, Wire.DefaultMaxFrameBytes, CancellationToken.None).GetAwaiter().GetResult();
        checks.Check(none is null, "clean EOF returns null", "expected null");

        // Truncated payload is a malformed frame.
        var truncated = new byte[] { 0, 0, 0, 10, 1, 2, 3 };
        using var truncStream = new MemoryStream(truncated);
        try
        {
            _ = Wire.ReadPayloadAsync(truncStream, Wire.DefaultMaxFrameBytes, CancellationToken.None).GetAwaiter().GetResult();
            checks.Fail("truncated payload rejected", "no exception");
        }
        catch (MalformedFrameException) { checks.Pass("truncated payload rejected"); }
    }

    // -------------------------------------------------------------------- ids

    private static void IdGroup(Checks checks)
    {
        Out.Section("Message ids — ULID / UUIDv7");

        for (var i = 0; i < 200; i++)
        {
            var ulid = Ids.NewUlid();
            if (ulid.Length != 26)
            {
                checks.Fail("ULID is 26 chars", $"got {ulid.Length}: {ulid}");
                break;
            }
            if (!ulid.All(c => "0123456789ABCDEFGHJKMNPQRSTVWXYZ".Contains(c)))
            {
                checks.Fail("ULID uses Crockford base32", ulid);
                break;
            }
        }
        checks.Pass("ULID shape (26 chars, Crockford base32)");

        var many = Enumerable.Range(0, 2000).Select(_ => Ids.NewUlid()).ToList();
        checks.Check(many.Distinct(StringComparer.Ordinal).Count() == many.Count,
            "2000 ULIDs are unique", "collision detected");

        // The 48-bit timestamp prefix must decode back to now (§3.3: ids sort by time).
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var decoded = DecodeUlidTime(Ids.Ulid(now));
        checks.Check(Math.Abs(decoded - now) <= 2, "ULID timestamp round-trips",
            $"encoded {now}, decoded {decoded}");

        var uuid = Ids.NewUuidV7();
        checks.Check(uuid.Length == 36 && uuid[14] == '7', "UUIDv7 shape (36 chars, version 7)", uuid);
    }

    private static long DecodeUlidTime(string ulid)
    {
        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        long value = 0;
        foreach (var c in ulid[..10]) value = value * 32 + alphabet.IndexOf(c);
        return value;
    }

    // ---------------------------------------------------------------- Ed25519

    private static void Ed25519Group(Checks checks)
    {
        Out.Section("Ed25519 — RFC 8032 signatures used by the identity chain");

        foreach (var vector in Ed25519.Rfc8032Vectors())
        {
            var secret = Convert.FromHexString(vector.SecretKeyHex);
            var publicKey = Ed25519.PublicKeyFromSecret(secret);
            checks.Equals($"{vector.Id} public key", vector.PublicKeyHex, Convert.ToHexStringLower(publicKey));

            var signature = Ed25519.Sign(secret, Convert.FromHexString(vector.MessageHex));
            checks.Equals($"{vector.Id} signature", vector.SignatureHex, Convert.ToHexStringLower(signature));

            checks.Check(Ed25519.Verify(publicKey, Convert.FromHexString(vector.MessageHex), signature),
                $"{vector.Id} verifies", "verify() rejected a valid signature");
        }

        // Negative path: a flipped message bit must not verify.
        var key = Ed25519.PrivateKeyFromSeed(Convert.FromHexString(Ed25519.Rfc8032Vectors()[0].SecretKeyHex));
        var sig = Ed25519.Sign(key, "attack at dawn"u8);
        checks.Check(!Ed25519.Verify(Ed25519.PublicKeyFromSecret(key), "attack at dusk"u8, sig),
            "tampered message does not verify", "verify() accepted a tampered message");

        var sig2 = Ed25519.Sign(key, "attack at dawn"u8);
        checks.Check(Ed25519.Sign(key, "attack at dawn"u8).SequenceEqual(sig2),
            "Ed25519 is deterministic", "two signatures over the same input differ");
    }

    // -------------------------------------------------------------- identity

    private static void IdentityGroup(Checks checks)
    {
        Out.Section("Identity, device certificates and auth (SPEC/11)");

        using var identity = Identity.Create();
        using var device = Device.Create();
        const string peer = "srv-a";

        var actor = identity.Actor;
        checks.Check(actor.StartsWith(Identity.ActorPrefix, StringComparison.Ordinal) && actor.Length == 4 + 64,
            $"actor shape '{Identity.ActorPrefix}<64 hex>'", actor);
        checks.Check(actor[Identity.ActorPrefix.Length..].All(Uri.IsHexDigit), "actor suffix is hex", actor);

        // §11.2: actor MUST be reproducible from the public key, and nothing else.
        checks.Equals("actor reproduces from identity_key", actor, Identity.ActorOf(identity.Keys.PublicKeyJson()));
        checks.Equals("actor is deterministic", actor, Identities.ActorOf(identity.Keys.PublicKeyJson()));

        using var other = Identity.Create();
        checks.Check(other.Actor != actor, "different keys give a different actor", "actor collision");

        // Identity document: signature covers v/actor/identity_key/devices/ts.
        var cert = device.Certificate(identity, "conformance-device");
        var document = identity.IdentityDocument([cert]);
        checks.Check(Identity.VerifyIdentityDocument(document, out var docError), "identity document verifies", docError);

        var tampered = document.DeepClone().AsObject();
        tampered["actor"] = other.Actor;
        checks.Check(!Identity.VerifyIdentityDocument(tampered, out _),
            "identity document with a swapped actor is rejected", "tampered document verified");

        var tamperedTs = document.DeepClone().AsObject();
        tamperedTs["ts"] = (Js.Long(document, "ts") ?? 0) + 1;
        checks.Check(!Identity.VerifyIdentityDocument(tamperedTs, out _),
            "identity document with an edited ts is rejected", "tampered document verified");

        // Device certificate: signed by the identity key over the device key and validity window.
        checks.Check(Device.VerifyCertificate(cert, identity.Keys.PublicKeyJson(), out var certError),
            "device certificate verifies against the identity key", certError);
        checks.Check(!Device.VerifyCertificate(cert, other.Keys.PublicKeyJson(), out _),
            "device certificate rejected under another identity key", "wrong identity key accepted");

        var badCert = cert.DeepClone().AsObject();
        badCert["name"] = "renamed-device";
        checks.Check(!Device.VerifyCertificate(badCert, identity.Keys.PublicKeyJson(), out _),
            "device certificate with an edited name is rejected", "tampered certificate verified");

        // Auth message layout (§11.3), byte for byte.
        const string nonce = "AAAAAAAAAAAAAAAAAAAAAA==";
        const long ts = 1730000000000;
        var expected = Encoding.UTF8.GetBytes(
            "chatproto-auth-v1\u0000" + peer + "\u0000" + "1" + "\u0000" + nonce + "\u0000" +
            ts.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\u0000" + device.DeviceId);
        var actual = Auth.AuthMessage(peer, 1, nonce, ts, device.DeviceId);
        checks.Check(actual.SequenceEqual(expected), "auth signed-bytes layout",
            $"expected {Encoding.UTF8.GetString(expected).Replace("\0", "\\0")}, got {Encoding.UTF8.GetString(actual).Replace("\0", "\\0")}");

        // Auth roundtrip through the same bytes the server sees. The timestamp must be current:
        // the spec enforces a ±window on ts, so a hard-coded vector would age out.
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var auth = Auth.Build(identity, device, peer, 1, nonce, now);
        checks.Check(Auth.Verify(auth, device.Keys.PublicKeyJson(), peer, 1, 120_000, out var authError),
            "auth verifies against the device key", authError);

        checks.Check(!Auth.Verify(auth, device.Keys.PublicKeyJson(), "srv-b", 1, 120_000, out _),
            "auth bound to peer is rejected for another peer", "peer substitution accepted");

        checks.Check(!Auth.Verify(auth, device.Keys.PublicKeyJson(), peer, 1, 1, out _),
            "auth outside the timestamp window is rejected", "stale auth accepted");

        var badAuth = auth.DeepClone().AsObject();
        badAuth["device"] = "d_deadbeef";
        checks.Check(!Auth.Verify(badAuth, device.Keys.PublicKeyJson(), peer, 1, 120_000, out _),
            "auth with a swapped device id is rejected", "device substitution accepted");

        // Ed25519-only mode (smaller payload for servers that do not do ML-DSA yet).
        var edAuth = Auth.Build(identity, device, peer, 1, nonce, now, mode: "ed25519");
        checks.Check(Auth.Verify(edAuth, device.Keys.PublicKeyJson(), peer, 1, 120_000, out var edError),
            "ed25519-only auth verifies", edError);
        checks.Check(Js.Str(edAuth, "suite") == "ed25519", "ed25519-only auth advertises its suite", "suite missing");

        // Hybrid signature sizes are part of the wire contract this client documents.
        checks.Check(Convert.FromBase64String(Js.Str(auth, "sig")!).Length == HybridSigner.HybridSignatureSize,
            $"hybrid signature is {HybridSigner.HybridSignatureSize} bytes (64 + 3309)", "unexpected signature length");
    }

    /// <summary>Thin alias so the determinism check reads clearly without creating a second identity.</summary>
    private static class Identities
    {
        public static string ActorOf(JsonObject publicKey) => Identity.ActorOf(publicKey);
    }

    private static string Printable(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s)
        {
            if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
            else if (c > 0x7e) sb.Append("\\u").Append(((int)c).ToString("x4"));
            else sb.Append(c);
        }
        var text = sb.ToString();
        return text.Length > 24 ? text[..24] + "…" : text;
    }
}
