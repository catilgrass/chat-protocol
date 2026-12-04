using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using ChatProto.Json;

namespace ChatProto.Protocol;

/// <summary>
/// Extension type identity: the type hash defined by SPEC/06-extension-types.md §6.4.
///
///   salt   = UTF8("chatproto-ext-v1")
///   name   = UTF8(type_name)
///   schema = UTF8(JCS(schema))
///   hash   = HEX( SHA-256( salt || 0x00 || name || 0x00 || schema ) )
/// </summary>
public static class TypeHash
{
    public const string DefaultSalt = "chatproto-ext-v1";

    public static byte[] ComputeRaw(string typeName, JsonNode schema, string salt = DefaultSalt)
    {
        var jcs = Jcs.CanonicalizeUtf8(schema);
        var saltBytes = Encoding.UTF8.GetBytes(salt);
        var nameBytes = Encoding.UTF8.GetBytes(typeName);

        var buf = new byte[saltBytes.Length + 1 + nameBytes.Length + 1 + jcs.Length];
        var offset = 0;
        saltBytes.CopyTo(buf, offset); offset += saltBytes.Length;
        buf[offset++] = 0x00;
        nameBytes.CopyTo(buf, offset); offset += nameBytes.Length;
        buf[offset++] = 0x00;
        jcs.CopyTo(buf, offset);

        return SHA256.HashData(buf);
    }

    public static string Compute(string typeName, JsonNode schema, string salt = DefaultSalt) =>
        Convert.ToHexStringLower(ComputeRaw(typeName, schema, salt));

    /// <summary>An extension type name MUST be namespace/name (contains a slash).</summary>
    public static bool IsExtensionName(string type) => type.Contains('/');

    public static bool IsStandardName(string type) => !IsExtensionName(type);
}
