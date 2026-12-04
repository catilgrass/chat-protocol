using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChatProto.Json;

/// <summary>Small helpers for reading and building JSON without reflection-based serialization.</summary>
public static class Js
{
    public static readonly JsonSerializerOptions CompactOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static readonly JsonSerializerOptions PrettyOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static JsonNode? Parse(string text) => JsonNode.Parse(text);

    public static JsonNode? TryParse(string text)
    {
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }

    /// <summary>Compact (non-canonical) serialization preserving insertion order.</summary>
    public static string Compact(JsonNode? node) =>
        node is null ? "null" : node.ToJsonString(CompactOptions);

    public static string Pretty(JsonNode? node) =>
        node is null ? "null" : node.ToJsonString(PrettyOptions);

    /// <summary>Build an object, skipping members whose value is null.</summary>
    public static JsonObject Obj(params (string Key, JsonNode? Value)[] members)
    {
        var o = new JsonObject();
        foreach (var (key, value) in members)
        {
            if (value is null) continue;
            o[key] = value;
        }
        return o;
    }

    public static JsonObject Obj()
    {
        return new JsonObject();
    }

    public static JsonArray Arr(params JsonNode?[] items) => new(items);

    public static JsonArray Arr(IEnumerable<string> items) => new(items.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray());

    public static JsonValue? V(string? s) => s is null ? null : JsonValue.Create(s);
    public static JsonValue? V(long v) => JsonValue.Create(v);
    public static JsonValue? V(long? v) => v is null ? null : JsonValue.Create(v.Value);
    public static JsonValue? V(int v) => JsonValue.Create((long)v);
    public static JsonValue? V(bool v) => JsonValue.Create(v);
    public static JsonValue? V(bool? v) => v is null ? null : JsonValue.Create(v.Value);
    public static JsonValue? V(double v) => JsonValue.Create(v);

    // ---- reading ----

    /// <summary>
    /// Normalizes any member to a <see cref="JsonElement"/> so the same accessor works for nodes
    /// parsed from text and for nodes built in code (where the backing type is JsonValue&lt;long&gt;
    /// and a direct TryGetValue&lt;double&gt; would throw instead of returning false).
    /// </summary>
    public static JsonElement? Element(JsonNode? node, string name)
    {
        var value = Get(node, name);
        if (value is null) return null;

        if (value is JsonValue jsonValue)
        {
            try
            {
                if (jsonValue.TryGetValue<JsonElement>(out var parsed)) return parsed;
            }
            catch (InvalidOperationException)
            {
                // not element-backed; fall through to serialization
            }
        }

        try
        {
            return JsonSerializer.SerializeToElement(value);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static string? Str(JsonNode? node, string name)
    {
        var element = Element(node, name);
        return element is { ValueKind: JsonValueKind.String } e ? e.GetString() : null;
    }

    public static long? Long(JsonNode? node, string name)
    {
        var element = Element(node, name);
        if (element is not { } e) return null;

        switch (e.ValueKind)
        {
            case JsonValueKind.Number:
                if (e.TryGetInt64(out var l)) return l;
                if (e.TryGetDouble(out var d)) return (long)d;
                return null;
            case JsonValueKind.String when long.TryParse(e.GetString(), out var parsed):
                return parsed;
            default:
                return null;
        }
    }

    public static int? Int(JsonNode? node, string name) => (int?)Long(node, name);

    public static bool? Bool(JsonNode? node, string name)
    {
        var element = Element(node, name);
        return element is { } e
            ? e.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            }
            : null;
    }

    public static double? Double(JsonNode? node, string name)
    {
        var element = Element(node, name);
        return element is { ValueKind: JsonValueKind.Number } e && e.TryGetDouble(out var d) ? d : null;
    }

    // ---- scalar coercion of a bare node ----

    private static JsonElement? ToElement(JsonNode? node)
    {
        if (node is null) return null;

        if (node is JsonValue value)
        {
            try
            {
                if (value.TryGetValue<JsonElement>(out var parsed)) return parsed;
            }
            catch (InvalidOperationException)
            {
                // fall through
            }
        }

        try { return JsonSerializer.SerializeToElement(node); }
        catch (Exception) { return null; }
    }

    public static string? AsString(JsonNode? node)
    {
        var e = ToElement(node);
        return e is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    }

    public static long? AsLong(JsonNode? node)
    {
        var e = ToElement(node);
        if (e is not { } v) return null;

        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt64(out var l) => l,
            JsonValueKind.Number when v.TryGetDouble(out var d) => (long)d,
            JsonValueKind.String when long.TryParse(v.GetString(), out var parsed) => parsed,
            _ => null
        };
    }

    public static bool? AsBool(JsonNode? node)
    {
        var e = ToElement(node);
        return e is { } v
            ? v.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            }
            : null;
    }

    public static JsonObject? ChildObj(JsonNode? node, string name) => Get(node, name) as JsonObject;

    public static JsonArray? ChildArr(JsonNode? node, string name) => Get(node, name) as JsonArray;

    public static JsonNode? Get(JsonNode? node, string name) =>
        node is JsonObject o && o.TryGetPropertyValue(name, out var v) ? v : null;

    public static IEnumerable<string> Keys(JsonNode? node) =>
        node is JsonObject o ? o.Select(kv => kv.Key) : [];

    public static bool Has(JsonNode? node, string name) => Get(node, name) is not null;

    /// <summary>True when the member exists and is JSON null.</summary>
    public static bool IsExplicitNull(JsonNode? node, string name) =>
        node is JsonObject o && o.TryGetPropertyValue(name, out var v) && v is null;

    public static string KindOf(JsonNode? node) => Str(node, "kind") ?? "";

    public static long VOf(JsonNode? node) => Long(node, "v") ?? 0;

    public static string Utf8(JsonNode? node) => Compact(node);

    public static byte[] Utf8Bytes(JsonNode? node) => Encoding.UTF8.GetBytes(Compact(node));
}
