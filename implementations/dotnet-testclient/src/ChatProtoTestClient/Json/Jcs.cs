using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChatProto.Json;

/// <summary>Raised when a value cannot be canonicalized under RFC 8785.</summary>
public sealed class JcsException(string message) : Exception(message);

/// <summary>
/// RFC 8785 JSON Canonicalization Scheme (JCS).
///
/// Rules implemented:
///  * object members sorted by UTF-16 code units of the member name (ordinal);
///  * no insignificant whitespace;
///  * strings serialized with the ECMAScript JSON.stringify escaping rules;
///  * numbers serialized with the ECMAScript Number::toString() algorithm and
///    rejected when not representable as an IEEE-754 double (NaN / Infinity);
///  * literal true / false / null;
///  * lone surrogates are rejected (they are not valid I-JSON text).
/// </summary>
public static class Jcs
{
    private const int MaxDepth = 128;

    public static string Canonicalize(JsonNode? node)
    {
        var sb = new StringBuilder(256);
        Write(sb, node, 0);
        return sb.ToString();
    }

    public static string Canonicalize(JsonElement element)
    {
        var sb = new StringBuilder(256);
        WriteElement(sb, element, 0);
        return sb.ToString();
    }

    /// <summary>Canonicalize and return the UTF-8 bytes (what a hash or signature consumes).</summary>
    public static byte[] CanonicalizeUtf8(JsonNode? node) => Encoding.UTF8.GetBytes(Canonicalize(node));

    private static void Write(StringBuilder sb, JsonNode? node, int depth)
    {
        if (depth > MaxDepth)
            throw new JcsException($"nesting deeper than {MaxDepth} levels");

        switch (node)
        {
            case null:
                sb.Append("null");
                return;
            case JsonObject obj:
                WriteObject(sb, obj, depth);
                return;
            case JsonArray arr:
                WriteArray(sb, arr, depth);
                return;
            case JsonValue value:
                WriteValue(sb, value);
                return;
            default:
                throw new JcsException($"unsupported node type {node.GetType().Name}");
        }
    }

    private static void WriteElement(StringBuilder sb, JsonElement el, int depth)
    {
        if (depth > MaxDepth)
            throw new JcsException($"nesting deeper than {MaxDepth} levels");

        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                {
                    var members = el.EnumerateObject().ToList();
                    members.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
                    sb.Append('{');
                    for (var i = 0; i < members.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        WriteString(sb, members[i].Name);
                        sb.Append(':');
                        WriteElement(sb, members[i].Value, depth + 1);
                    }
                    sb.Append('}');
                    return;
                }
            case JsonValueKind.Array:
                {
                    sb.Append('[');
                    var first = true;
                    foreach (var item in el.EnumerateArray())
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        WriteElement(sb, item, depth + 1);
                    }
                    sb.Append(']');
                    return;
                }
            case JsonValueKind.String:
                WriteString(sb, el.GetString()!);
                return;
            case JsonValueKind.Number:
                sb.Append(FormatNumber(el.GetDouble()));
                return;
            case JsonValueKind.True:
                sb.Append("true");
                return;
            case JsonValueKind.False:
                sb.Append("false");
                return;
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                sb.Append("null");
                return;
            default:
                throw new JcsException($"unsupported JSON value kind {el.ValueKind}");
        }
    }

    private static void WriteObject(StringBuilder sb, JsonObject obj, int depth)
    {
        var names = obj.Select(kv => kv.Key).ToList();
        names.Sort(string.CompareOrdinal);
        sb.Append('{');
        for (var i = 0; i < names.Count; i++)
        {
            if (i > 0) sb.Append(',');
            WriteString(sb, names[i]);
            sb.Append(':');
            Write(sb, obj[names[i]], depth + 1);
        }
        sb.Append('}');
    }

    private static void WriteArray(StringBuilder sb, JsonArray arr, int depth)
    {
        sb.Append('[');
        for (var i = 0; i < arr.Count; i++)
        {
            if (i > 0) sb.Append(',');
            Write(sb, arr[i], depth + 1);
        }
        sb.Append(']');
    }

    private static void WriteValue(StringBuilder sb, JsonValue value)
    {
        // Strings must go through WriteString so a lone surrogate is rejected (§I-JSON) rather than
        // silently replaced by the serializer.
        if (value.GetValueKind() == JsonValueKind.String)
        {
            string text;
            try
            {
                text = value.GetValue<string>();
            }
            catch (Exception ex)
            {
                throw new JcsException($"cannot read string value: {ex.Message}");
            }
            WriteString(sb, text);
            return;
        }

        // Everything else (numbers, booleans, null) is normalized through its JSON form so that
        // values built in code and values parsed from text behave identically.
        JsonElement element;
        try
        {
            if (value.TryGetValue<JsonElement>(out var parsed))
            {
                WriteElement(sb, parsed, 0);
                return;
            }
        }
        catch (InvalidOperationException)
        {
            // not element-backed; fall through to normalization
        }

        try
        {
            element = JsonSerializer.SerializeToElement(value);
        }
        catch (Exception ex)
        {
            throw new JcsException($"cannot read value of kind {value.GetValueKind()}: {ex.Message}");
        }

        WriteElement(sb, element, 0);
    }

    /// <summary>ECMAScript-compatible string escaping used by JSON.stringify and required by JCS.</summary>
    private static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); continue;
                case '\\': sb.Append("\\\\"); continue;
                case '\b': sb.Append("\\b"); continue;
                case '\f': sb.Append("\\f"); continue;
                case '\n': sb.Append("\\n"); continue;
                case '\r': sb.Append("\\r"); continue;
                case '\t': sb.Append("\\t"); continue;
            }

            if (c < 0x20)
            {
                sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                continue;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1]))
                    throw new JcsException("string contains a lone high surrogate");
                sb.Append(c).Append(s[i + 1]);
                i++;
                continue;
            }

            if (char.IsLowSurrogate(c))
                throw new JcsException("string contains a lone low surrogate");

            sb.Append(c);
        }
        sb.Append('"');
    }

    /// <summary>
    /// Formats a double exactly like ECMAScript's Number::toString(value, 10), which is the
    /// number serialization RFC 8785 mandates.
    /// </summary>
    public static string FormatNumber(double d)
    {
        if (double.IsNaN(d)) throw new JcsException("NaN is not a valid JSON number");
        if (double.IsInfinity(d)) throw new JcsException("Infinity is not a valid JSON number");
        if (d == 0) return "0"; // also normalizes negative zero

        var negative = d < 0;
        // "R" on .NET Core 3.0+ yields the shortest round-trippable representation.
        var repr = Math.Abs(d).ToString("R", CultureInfo.InvariantCulture);

        var exponent = 0;
        var mantissa = repr;
        var eIndex = repr.IndexOfAny(['E', 'e']);
        if (eIndex >= 0)
        {
            mantissa = repr[..eIndex];
            exponent = int.Parse(repr[(eIndex + 1)..], CultureInfo.InvariantCulture);
        }

        string intPart, fracPart;
        var dot = mantissa.IndexOf('.');
        if (dot >= 0)
        {
            intPart = mantissa[..dot];
            fracPart = mantissa[(dot + 1)..];
        }
        else
        {
            intPart = mantissa;
            fracPart = "";
        }

        var digits = (intPart + fracPart).TrimStart('0');
        if (digits.Length == 0) return "0";

        exponent -= fracPart.Length;

        var k = digits.Length;          // number of significant digits
        var n = k + exponent;           // value == 0.<digits> * 10^n

        var body = n switch
        {
            _ when k <= n && n <= 21 => digits + new string('0', n - k),
            _ when n > 0 && n <= 21 => digits[..n] + "." + digits[n..],
            _ when n > -6 && n <= 0 => "0." + new string('0', -n) + digits,
            _ when k == 1 => digits + "e" + (n - 1 >= 0 ? "+" : "") + (n - 1).ToString(CultureInfo.InvariantCulture),
            _ => digits[..1] + "." + digits[1..] + "e" + (n - 1 >= 0 ? "+" : "") + (n - 1).ToString(CultureInfo.InvariantCulture)
        };

        return negative ? "-" + body : body;
    }
}
