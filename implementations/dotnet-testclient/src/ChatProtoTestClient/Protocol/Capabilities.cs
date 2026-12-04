using System.Text.Json.Nodes;
using ChatProto.Json;

namespace ChatProto.Protocol;

/// <summary>
/// Capability objects and negotiation (SPEC/07-capabilities.md). The client declares what it can
/// send/render; the server answers with server/client/effective in welcome.
/// </summary>
public static class Capabilities
{
    public static JsonObject ClientDefault()
    {
        var derived = new JsonArray();
        foreach (var d in Content.StandardDerived.Keys) derived.Add(d);

        return new JsonObject
        {
            ["protocol"] = 1,
            ["types"] = new JsonObject
            {
                ["roots"] = Js.Arr(Content.Roots),
                ["derived"] = derived,
                ["extensions"] = new JsonObject()
            },
            ["features"] = new JsonObject
            {
                ["recall"] = new JsonObject { ["max_age_ms"] = 120000 },
                ["edit"] = true,
                ["reply"] = true,
                ["read"] = "aggregate",
                ["typing"] = true,
                ["mentions"] = true,
                ["resume"] = true
            },
            ["conversations"] = new JsonObject
            {
                ["kinds"] = Js.Arr(["direct", "group"]),
                ["history"] = new JsonObject { ["page_size_max"] = 100 },
                ["group"] = new JsonObject { ["max_participants"] = 500 }
            },
            ["confidentiality"] = "plaintext",
            ["security"] = new JsonObject
            {
                ["suite"] = "x25519+mlkem768/xchacha20poly1305/ed25519+ml-dsa65",
                ["key_epoch"] = 0,
                ["prekey_dir"] = true
            },
            ["encodings"] = Js.Arr(["json"]),
            ["transports"] = Js.Arr(["tcp", "ws", "http"])
        };
    }

    /// <summary>Picks the effective capability object out of a welcome frame, tolerating both shapes.</summary>
    public static JsonObject? EffectiveOf(JsonNode? welcomeCaps)
    {
        if (welcomeCaps is not JsonObject caps) return null;

        // SPEC/07 §7.3 shape: { server, client, effective }
        if (caps["effective"] is JsonObject eff) return eff;

        // SPEC/02 §2.6 shape: the capability object itself.
        return caps;
    }

    public static JsonObject? ServerOf(JsonNode? welcomeCaps) =>
        welcomeCaps is JsonObject caps && caps["server"] is JsonObject srv ? srv : null;

    public static JsonObject? ClientEchoOf(JsonNode? welcomeCaps) =>
        welcomeCaps is JsonObject caps && caps["client"] is JsonObject c ? c : null;

    /// <summary>Dotted lookup, e.g. Feature(effective, "typing") or Feature(effective, "read").</summary>
    public static JsonNode? Path(JsonNode? node, string dotted)
    {
        var cur = node;
        foreach (var part in dotted.Split('.'))
        {
            cur = Js.Get(cur, part);
            if (cur is null) return null;
        }
        return cur;
    }

    public static bool SupportsFeature(JsonNode? effective, string name)
    {
        var node = Path(effective, "features." + name);
        if (node is null) return true;                     // not advertised: roots are always allowed
        if (node is JsonObject) return true;               // e.g. recall: { max_age_ms: n }

        if (Js.AsBool(node) is { } flag) return flag;
        if (Js.AsString(node) is { } text) return text != "false";
        return true;
    }

    public static long? RecallMaxAgeMs(JsonNode? effective) =>
        Js.AsLong(Path(effective, "features.recall.max_age_ms"));

    /// <summary>Extension types the effective capability set allows: name -> hash.</summary>
    public static Dictionary<string, string> Extensions(JsonNode? effective)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Path(effective, "types.extensions") is JsonObject ext)
        {
            foreach (var kv in ext)
                if (Js.AsString(kv.Value) is { } hash)
                    result[kv.Key] = hash;
        }
        return result;
    }

    public static string Confidentiality(JsonNode? effective) =>
        Js.AsString(Path(effective, "confidentiality")) ?? "plaintext";

    public static long MaxFrameBytes(JsonNode? limits) =>
        Js.Long(limits, "max_frame_bytes") ?? 16 * 1024 * 1024;

    public static long MaxBodyBytes(JsonNode? limits) =>
        Js.Long(limits, "max_body_bytes") ?? 64 * 1024;
}
