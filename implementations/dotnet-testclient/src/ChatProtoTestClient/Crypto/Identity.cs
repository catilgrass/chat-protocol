using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using ChatProto.Json;

namespace ChatProto.Crypto;

/// <summary>
/// Hybrid signing key: Ed25519 + ML-DSA-65, as specified in SPEC/10 §10.4 and used for identities
/// and devices in SPEC/11.
///
/// Signature layout (the draft does not pin how the two signatures are combined, so this client
/// defines and documents one): <c>ed25519_sig (64) || ml-dsa-65_sig (3309)</c>, both computed over
/// the same message bytes.
/// </summary>
public sealed class HybridSigner : IDisposable
{
    public const int Ed25519SeedSize = 32;
    public const int MlDsaSeedSize = 32;
    public const int Ed25519SignatureSize = 64;
    public const int MlDsa65SignatureSize = 3309;
    public const int HybridSignatureSize = Ed25519SignatureSize + MlDsa65SignatureSize;

    private readonly byte[] _edSeed;
    private readonly byte[] _mlSeed;
    private MLDsa? _mlDsa;

    private HybridSigner(byte[] edSeed, byte[] mlSeed)
    {
        _edSeed = edSeed;
        _mlSeed = mlSeed;
    }

    public static HybridSigner Generate() => new(
        Ed25519.GenerateSeed(),
        RandomNumberGenerator.GetBytes(MlDsaSeedSize));

    public static HybridSigner FromSeeds(byte[] edSeed, byte[] mlSeed)
    {
        if (edSeed.Length != Ed25519SeedSize) throw new ArgumentException("ed25519 seed must be 32 bytes", nameof(edSeed));
        if (mlSeed.Length != MlDsaSeedSize) throw new ArgumentException("ml-dsa-65 seed must be 32 bytes", nameof(mlSeed));
        return new HybridSigner(edSeed, mlSeed);
    }

    public byte[] Ed25519Seed => _edSeed;
    public byte[] MlDsaSeed => _mlSeed;

    public byte[] Ed25519PublicKey => Ed25519.PublicKeyFromSecret(_edSeed);

    public byte[] MlDsaPublicKey
    {
        get
        {
            _mlDsa ??= MLDsa.ImportMLDsaPrivateSeed(MLDsaAlgorithm.MLDsa65, _mlSeed);
            return _mlDsa.ExportMLDsaPublicKey();
        }
    }

    /// <summary>The <c>{ "ed25519": b64, "ml-dsa-65": b64 }</c> object these keys publish.</summary>
    public JsonObject PublicKeyJson() => new()
    {
        ["ed25519"] = Convert.ToBase64String(Ed25519PublicKey),
        ["ml-dsa-65"] = Convert.ToBase64String(MlDsaPublicKey)
    };

    public byte[] Sign(ReadOnlySpan<byte> message)
    {
        _mlDsa ??= MLDsa.ImportMLDsaPrivateSeed(MLDsaAlgorithm.MLDsa65, _mlSeed);
        var messageArray = message.ToArray();
        var ed = Ed25519.Sign(_edSeed, messageArray);
        var ml = _mlDsa.SignData(messageArray, []);

        var signature = new byte[Ed25519SignatureSize + ml.Length];
        ed.CopyTo(signature, 0);
        ml.CopyTo(signature, Ed25519SignatureSize);
        return signature;
    }

    /// <summary>Verify with only the published public keys (no secret material needed).</summary>
    public static bool Verify(JsonObject publicKeyJson, byte[] message, byte[] signature) =>
        Verify(publicKeyJson, "hybrid", message, signature);

    /// <param name="mode">"hybrid" (both components) or "ed25519" (first 64 bytes only).</param>
    public static bool Verify(JsonObject publicKeyJson, string mode, byte[] message, byte[] signature)
    {
        var edB64 = Js.Str(publicKeyJson, "ed25519");
        if (edB64 is null) return false;

        byte[] edPublic;
        try { edPublic = Convert.FromBase64String(edB64); }
        catch (FormatException) { return false; }

        if (signature.Length < Ed25519SignatureSize) return false;
        if (!Ed25519.Verify(edPublic, message, signature[..Ed25519SignatureSize])) return false;

        if (mode == "ed25519") return signature.Length == Ed25519SignatureSize;

        var mlB64 = Js.Str(publicKeyJson, "ml-dsa-65");
        if (mlB64 is null) return false;

        try
        {
            using var mlDsa = MLDsa.ImportMLDsaPublicKey(MLDsaAlgorithm.MLDsa65, Convert.FromBase64String(mlB64));
            if (signature.Length != HybridSignatureSize) return false;
            return mlDsa.VerifyData(message, signature[Ed25519SignatureSize..], ReadOnlySpan<byte>.Empty);
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            // ML-DSA is not available on every runtime/OS (e.g. some Windows builds). Treat an
            // unavailable algorithm as a failed verification instead of crashing the server.
            return false;
        }
    }

    public void Dispose() => _mlDsa?.Dispose();
}

/// <summary>
/// Identity = key pair whose public key is the account's absolute name (SPEC/11 §11.1–11.2).
/// The transferred short form is <c>actor = "ad1_" + HEX(SHA-256(JCS(identity_pubkey)))</c>.
/// </summary>
public sealed class Identity : IDisposable
{
    public const string ActorPrefix = "ad1_";
    public const string SignatureSuite = "ed25519+ml-dsa65";
    public const string HybridSuiteId = "x25519+mlkem768/xchacha20poly1305/ed25519+ml-dsa65";

    public HybridSigner Keys { get; }

    private Identity(HybridSigner keys) => Keys = keys;

    public static Identity Create() => new(HybridSigner.Generate());

    public static Identity FromSeeds(byte[] edSeed, byte[] mlSeed) => new(HybridSigner.FromSeeds(edSeed, mlSeed));

    public string Actor => ActorOf(Keys.PublicKeyJson());

    /// <summary>The only definition of <c>actor</c> in the spec (§11.2).</summary>
    public static string ActorOf(JsonObject identityPublicKey)
    {
        var canonical = Jcs.CanonicalizeUtf8(identityPublicKey);
        return ActorPrefix + Convert.ToHexStringLower(SHA256.HashData(canonical));
    }

    /// <summary>Recomputes <c>actor</c> from a full identity key and checks it matches (§11.2 MUST).</summary>
    public static bool ActorMatches(string actor, JsonObject identityPublicKey) =>
        string.Equals(actor, ActorOf(identityPublicKey), StringComparison.Ordinal);

    /// <summary>Identity document (§11.2), including the device certificates this identity issued.</summary>
    public JsonObject IdentityDocument(IEnumerable<JsonObject> deviceCertificates, long? ts = null)
    {
        var issuedAt = ts ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var devices = new JsonArray();
        foreach (var cert in deviceCertificates) devices.Add(cert.DeepClone());

        var payload = new JsonObject
        {
            ["v"] = 1,
            ["actor"] = Actor,
            ["identity_key"] = Keys.PublicKeyJson().DeepClone(),
            ["devices"] = devices,
            ["ts"] = issuedAt
        };

        var signed = Jcs.CanonicalizeUtf8(payload);
        payload["sig"] = Convert.ToBase64String(Keys.Sign(signed));
        return payload;
    }

    /// <summary>Verifies an identity document: actor reproduces from the key, and sig covers it.</summary>
    public static bool VerifyIdentityDocument(JsonObject document, out string error)
    {
        error = "";
        if (Js.ChildObj(document, "identity_key") is not { } identityKey)
        {
            error = "identity_key missing";
            return false;
        }

        var actor = Js.Str(document, "actor");
        if (actor is null || !ActorMatches(actor, identityKey))
        {
            error = "actor does not equal ad1_ + SHA-256(JCS(identity_key))";
            return false;
        }

        var sig = Js.Str(document, "sig");
        if (sig is null)
        {
            error = "sig missing";
            return false;
        }

        // The signature covers v/actor/identity_key/devices/ts, so rebuild that exact object.
        var signed = new JsonObject
        {
            ["v"] = Js.Long(document, "v") ?? 1,
            ["actor"] = actor,
            ["identity_key"] = identityKey.DeepClone(),
            ["devices"] = Js.Get(document, "devices")?.DeepClone() ?? new JsonArray(),
            ["ts"] = Js.Long(document, "ts") ?? 0
        };

        byte[] signature;
        try { signature = Convert.FromBase64String(sig); }
        catch (FormatException) { error = "sig is not valid base64"; return false; }

        if (!HybridSigner.Verify(identityKey, Jcs.CanonicalizeUtf8(signed), signature))
        {
            error = "identity document signature does not verify";
            return false;
        }

        return true;
    }

    public void Dispose() => Keys.Dispose();
}

/// <summary>A device belonging to an identity, with the certificate the identity issued for it (§11.4).</summary>
public sealed class Device : IDisposable
{
    public HybridSigner Keys { get; }
    public string DeviceId { get; }

    public Device(string deviceId, HybridSigner keys)
    {
        DeviceId = deviceId;
        Keys = keys;
    }

    public static Device Create(string? name = null)
    {
        var id = "d_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        return new Device(id, HybridSigner.Generate());
    }

    /// <summary>Device certificate signed by the owning identity's private key (§11.4).</summary>
    public JsonObject Certificate(Identity identity, string name, long? issued = null, long? expires = null)
    {
        var issuedAt = issued ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var expiresAt = expires ?? issuedAt + 365L * 24 * 60 * 60 * 1000;

        var payload = new JsonObject
        {
            ["v"] = 1,
            ["actor"] = identity.Actor,
            ["device"] = DeviceId,
            ["device_key"] = Keys.PublicKeyJson().DeepClone(),
            ["name"] = name,
            ["issued"] = issuedAt,
            ["expires"] = expiresAt
        };

        payload["sig"] = Convert.ToBase64String(identity.Keys.Sign(Jcs.CanonicalizeUtf8(payload)));
        return payload;
    }

    public static bool VerifyCertificate(JsonObject certificate, JsonObject identityPublicKey, out string error)
    {
        error = "";
        var deviceKey = Js.ChildObj(certificate, "device_key");
        if (deviceKey is null) { error = "device_key missing"; return false; }

        var sig = Js.Str(certificate, "sig");
        if (sig is null) { error = "sig missing"; return false; }

        var payload = new JsonObject
        {
            ["v"] = Js.Long(certificate, "v") ?? 1,
            ["actor"] = Js.Str(certificate, "actor"),
            ["device"] = Js.Str(certificate, "device"),
            ["device_key"] = deviceKey.DeepClone(),
            ["name"] = Js.Str(certificate, "name"),
            ["issued"] = Js.Long(certificate, "issued") ?? 0,
            ["expires"] = Js.Long(certificate, "expires") ?? 0
        };

        byte[] signature;
        try { signature = Convert.FromBase64String(sig); }
        catch (FormatException) { error = "sig is not valid base64"; return false; }

        if (!HybridSigner.Verify(identityPublicKey, Jcs.CanonicalizeUtf8(payload), signature))
        {
            error = "certificate signature does not verify against the identity key";
            return false;
        }

        return true;
    }

    public void Dispose() => Keys.Dispose();
}

/// <summary>
/// Authentication payload carried in <c>hello</c> (SPEC/11 §11.3).
///
/// Signed bytes (0x00 separated, exactly as the spec writes them):
/// <code>
/// "chatproto-auth-v1" || 0x00 || peer_or_empty || 0x00 || protocol_version || 0x00
///                     || nonce || 0x00 || ts || 0x00 || device
/// </code>
/// Because the wire form encodes <c>nonce</c> as base64 and <c>ts</c>/<c>protocol_version</c> as
/// JSON numbers, this client signs the *transmitted text* (base64 string, decimal digits). Both
/// sides must agree on that, so the built-in server verifies with the same convention.
/// </summary>
public static class Auth
{
    public const string Context = "chatproto-auth-v1";

    public static byte[] AuthMessage(string? peer, int protocolVersion, string nonceB64, long ts, string device)
    {
        using var ms = new MemoryStream();
        void Write(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            ms.Write(bytes);
        }

        Write(Context);
        ms.WriteByte(0x00);
        Write(peer ?? "");
        ms.WriteByte(0x00);
        Write(protocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        ms.WriteByte(0x00);
        Write(nonceB64);
        ms.WriteByte(0x00);
        Write(ts.ToString(System.Globalization.CultureInfo.InvariantCulture));
        ms.WriteByte(0x00);
        Write(device);
        return ms.ToArray();
    }

    public static string NewNonce() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));

    /// <summary>Builds the <c>auth</c> object placed in <c>hello</c>.</summary>
    public static JsonObject Build(Identity identity, Device device, string? peer, int protocolVersion, string? nonce = null, long? ts = null, string mode = "hybrid")
    {
        var nonceValue = nonce ?? NewNonce();
        var timestamp = ts ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var message = AuthMessage(peer, protocolVersion, nonceValue, timestamp, device.DeviceId);

        var signature = mode == "ed25519"
            ? Ed25519.Sign(device.Keys.Ed25519Seed, message)
            : device.Keys.Sign(message);

        return new JsonObject
        {
            ["actor"] = identity.Actor,
            ["device"] = device.DeviceId,
            ["nonce"] = nonceValue,
            ["ts"] = timestamp,
            ["suite"] = mode == "ed25519" ? "ed25519" : Identity.SignatureSuite,
            ["sig"] = Convert.ToBase64String(signature)
        };
    }

    /// <summary>Server-side check of an auth object (§11.3 steps 2-5).</summary>
    public static bool Verify(
        JsonObject auth,
        JsonObject devicePublicKey,
        string? peer,
        int protocolVersion,
        long timestampWindowMs,
        out string error)
    {
        error = "";

        var device = Js.Str(auth, "device");
        var nonce = Js.Str(auth, "nonce");
        var ts = Js.Long(auth, "ts");
        var sigB64 = Js.Str(auth, "sig");

        if (device is null) { error = "auth.device missing"; return false; }
        if (nonce is null) { error = "auth.nonce missing"; return false; }
        if (ts is null) { error = "auth.ts missing"; return false; }
        if (sigB64 is null) { error = "auth.sig missing"; return false; }

        var skew = Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ts.Value);
        if (skew > timestampWindowMs) { error = $"auth.ts outside ±{timestampWindowMs}ms window (skew {skew}ms)"; return false; }

        byte[] signature;
        try { signature = Convert.FromBase64String(sigB64); }
        catch (FormatException) { error = "auth.sig is not valid base64"; return false; }

        var mode = Js.Str(auth, "suite") == "ed25519" ? "ed25519" : "hybrid";
        var message = AuthMessage(peer, protocolVersion, nonce, ts.Value, device);

        if (!HybridSigner.Verify(devicePublicKey, mode, message, signature))
        {
            error = "auth.sig does not verify against the device key";
            return false;
        }

        return true;
    }
}
