using System.Text.Json.Nodes;
using ChatProto.Json;

namespace ChatProto.Protocol;

/// <summary>
/// Content types, root types and the receiver-side degradation rules from
/// SPEC/04-content-types.md.
/// </summary>
public static class Content
{
    public const string Text = "text";
    public const string Address = "address";
    public const string Image = "image";
    public const string Voice = "voice";
    public const string Control = "control";

    /// <summary>The five root types. Every implementation MUST support all of them.</summary>
    public static readonly string[] Roots = [Text, Address, Image, Voice, Control];

    /// <summary>Root types a derived or extension type may degrade to.</summary>
    public static readonly string[] ContentRoots = [Text, Address, Image, Voice];

    /// <summary>Standard derived types defined by §4.3 and the root each one degrades to.</summary>
    public static readonly Dictionary<string, string> StandardDerived = new(StringComparer.Ordinal)
    {
        ["video"] = Address,
        ["file"] = Address
    };

    public static bool IsRoot(string type) => Array.IndexOf(Roots, type) >= 0;

    public static bool IsContentRoot(string type) => Array.IndexOf(ContentRoots, type) >= 0;

    public static bool IsStandardDerived(string type) => StandardDerived.ContainsKey(type);

    /// <summary>Fields an implementation must be able to read after degrading body to <paramref name="root"/>.</summary>
    public static string[] RequiredFieldsForRoot(string root) => root switch
    {
        Text => ["text"],
        Address => ["url"],
        Image => [],
        Voice => [],
        Control => ["op"],
        _ => []
    };

    /// <summary>
    /// Validates a body against its root schema. Because a derived/extension body MUST be a
    /// superset of the root schema, this single check covers every type.
    /// </summary>
    public static bool ValidateBody(string root, JsonNode? bodyNode, out string error)
    {
        error = "";
        if (bodyNode is not JsonObject body)
        {
            error = "body must be a JSON object";
            return false;
        }

        switch (root)
        {
            case Text:
                if (Js.Str(body, "text") is null) { error = "text body requires string field 'text'"; return false; }
                return true;

            case Address:
                if (Js.Str(body, "url") is not { } url || url.Length == 0) { error = "address body requires string field 'url'"; return false; }
                if (!IsAbsoluteHttpUrl(url)) { error = $"address 'url' must be an absolute http(s) URL, got '{url}'"; return false; }
                return true;

            case Image:
            case Voice:
                return ValidateMediaBody(root, body, out error);

            case Control:
                if (Js.Str(body, "op") is not { } op || op.Length == 0) { error = "control body requires string field 'op'"; return false; }
                return true;

            default:
                error = $"'{root}' is not a root type";
                return false;
        }
    }

    private static bool ValidateMediaBody(string root, JsonObject body, out string error)
    {
        error = "";
        var url = Js.Str(body, "url");
        var data = Js.ChildObj(body, "data");

        if (url is null && data is null)
        {
            error = $"{root} body requires 'url' or 'data'";
            return false;
        }

        if (url is not null)
        {
            if (url.Length == 0) { error = $"{root} 'url' must not be empty"; return false; }
            if (!IsAbsoluteHttpUrl(url)) { error = $"{root} 'url' must be an absolute http(s) URL, got '{url}'"; return false; }
        }

        if (data is not null)
        {
            if (Js.Str(data, "base64") is null) { error = $"{root} inline data requires string field 'base64'"; return false; }
            if (Js.Str(data, "mime") is null) { error = $"{root} inline data requires string field 'mime'"; return false; }
        }

        return true;
    }

    public static bool IsAbsoluteHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    /// <summary>
    /// Fields each root type defines. Degrading to a root means reading exactly these members out
    /// of a body that may also carry fields the receiver does not understand (§4.4 rule 3).
    /// </summary>
    private static readonly Dictionary<string, string[]> RootFields = new(StringComparer.Ordinal)
    {
        [Text] = ["text", "lang"],
        [Address] = ["url", "title"],
        [Image] = ["url", "data", "width", "height", "mime", "sha256", "alt", "thumbnail_url"],
        [Voice] = ["url", "data", "duration_ms", "mime", "sha256", "transcript"],
        [Control] = ["op", "target", "up_to_seq", "state", "aggregate", "type", "body"]
    };

    /// <summary>
    /// Degrade <paramref name="body"/> to <paramref name="root"/>: returns the fields the root
    /// schema defines that are present in the body. Unknown extra fields are ignored, never an
    /// error (§4.4 rule 3).
    /// </summary>
    public static Dictionary<string, string> Degrade(string root, JsonNode? bodyNode)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (bodyNode is not JsonObject body) return result;
        if (!RootFields.TryGetValue(root, out var fields)) return result;

        foreach (var key in fields)
        {
            var v = body[key];
            if (v is null) continue;
            result[key] = Js.Str(body, key) ?? Js.Compact(v);
        }

        return result;
    }

    /// <summary>Human-readable single-line rendering used by the REPL and the wire log.</summary>
    public static string Render(string type, string root, JsonNode? bodyNode)
    {
        var body = bodyNode as JsonObject;

        switch (type)
        {
            case Text:
                return Js.Str(body, "text") ?? "";

            case Address:
                return $"{Js.Str(body, "title") ?? "(link)"} <{Js.Str(body, "url")}>";

            case Image:
                return $"[image {DescribeMedia(body)}] {Js.Str(body, "alt") ?? ""}".TrimEnd();

            case Voice:
                {
                    var ms = Js.Long(body, "duration_ms");
                    var transcript = Js.Str(body, "transcript");
                    var head = $"[voice {(ms is null ? "" : $"{ms}ms ")}{DescribeMedia(body).Trim()}]".Replace(" ]", "]");
                    return transcript is null ? head : $"{head} “{transcript}”";
                }

            case Control:
                return RenderControl(body);

            case "video":
                return $"[video {Js.Long(body, "width")}x{Js.Long(body, "height")}] {Js.Str(body, "title") ?? ""} <{Js.Str(body, "url")}>";

            case "file":
                return $"[file {Js.Str(body, "name") ?? Js.Str(body, "title") ?? "?"} " +
                       $"{FormatSize(Js.Long(body, "size"))}] <{Js.Str(body, "url")}>";

            default:
                {
                    // Unknown type: degrade to root and mark the message as degraded (§4.4).
                    var degraded = Degrade(root, body);
                    var shown = degraded.TryGetValue("text", out var t) ? t
                        : degraded.TryGetValue("url", out var u) ? u
                        : degraded.TryGetValue("op", out var op) ? op
                        : Js.Compact(body);
                    return $"{shown} (degraded {type} → {root})";
                }
        }
    }

    private static string DescribeMedia(JsonObject? body)
    {
        if (body is null) return "";
        var bits = new List<string>();
        if (Js.Long(body, "width") is { } w && Js.Long(body, "height") is { } h) bits.Add($"{w}x{h}");
        if (Js.Str(body, "mime") is { } mime) bits.Add(mime);
        if (Js.ChildObj(body, "data") is { } data)
        {
            var b64 = Js.Str(data, "base64") ?? "";
            bits.Add($"inline {Js.Str(data, "mime") ?? "?"} ~{EstimateBytes(b64.Length)}B");
        }
        else if (Js.Str(body, "url") is { } url)
        {
            bits.Add(url);
        }
        return string.Join(" ", bits);
    }

    private static string RenderControl(JsonObject? body)
    {
        var op = Js.Str(body, "op") ?? "?";
        return op switch
        {
            "recall" => $"[recall {Js.Str(body, "target")}]",
            "edit" => $"[edit {Js.Str(body, "target")}]",
            "read" => $"[read up_to {Js.Long(body, "up_to_seq")}{(Js.ChildObj(body, "aggregate") is { } agg ? $" {Js.Long(agg, "readers")}/{Js.Long(agg, "participants")}" : "")}]",
            "typing" => $"[typing {Js.Str(body, "state")}]",
            "delivered" => $"[delivered up_to {Js.Long(body, "up_to_seq")}]",
            _ => $"[control {op}]"
        };
    }

    private static string FormatSize(long? size) => size switch
    {
        null => "?",
        < 1024 => $"{size}B",
        < 1024 * 1024 => $"{size / 1024.0:0.#}KiB",
        _ => $"{size / (1024.0 * 1024):0.#}MiB"
    };

    private static int EstimateBytes(int base64Length) => base64Length / 4 * 3;
}
