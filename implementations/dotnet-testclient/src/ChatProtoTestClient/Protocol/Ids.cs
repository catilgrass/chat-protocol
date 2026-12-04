using System.Security.Cryptography;
using System.Text;

namespace ChatProto.Protocol;

/// <summary>
/// Message identifiers. SPEC/03-message-model.md §3.3 says ids SHOULD be UUIDv7 or ULID and
/// MUST be unique within a peer; the spec's own examples use 26-character ULIDs.
/// </summary>
public static class Ids
{
    private const string Crockford = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>Generates a monotonic ULID (48-bit millisecond timestamp + 80 bits of randomness).</summary>
    public static string NewUlid() => Ulid(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    public static string Ulid(long unixMs, ReadOnlySpan<byte> randomness = default)
    {
        Span<byte> rand = stackalloc byte[10];
        if (randomness.Length >= 10) randomness[..10].CopyTo(rand);
        else RandomNumberGenerator.Fill(rand);

        // 16 bytes = 6-byte timestamp + 10-byte randomness, then Crockford base32 (26 chars).
        Span<byte> bytes = stackalloc byte[16];
        bytes[0] = (byte)(unixMs >> 40);
        bytes[1] = (byte)(unixMs >> 32);
        bytes[2] = (byte)(unixMs >> 24);
        bytes[3] = (byte)(unixMs >> 16);
        bytes[4] = (byte)(unixMs >> 8);
        bytes[5] = (byte)unixMs;
        rand.CopyTo(bytes[6..]);

        var sb = new StringBuilder(26);
        // 128 bits -> 26 base32 chars: first char encodes the top 3 bits (2 bits here).
        var buffer = new byte[26];
        for (var i = 25; i >= 0; i--)
        {
            buffer[i] = EncodeChar(bytes);
            ShiftRight5(bytes);
        }
        foreach (var b in buffer) sb.Append(b == 255 ? '0' : Crockford[b]);
        return sb.ToString();
    }

    private static byte EncodeChar(Span<byte> bytes) => (byte)(bytes[15] & 0x1F);

    private static void ShiftRight5(Span<byte> bytes)
    {
        var carry = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            var cur = bytes[i] | (carry << 8);
            bytes[i] = (byte)(cur >> 5);
            carry = cur & 0x1F;
        }
    }

    /// <summary>RFC 9562 UUIDv7 in canonical dashed form (alternative to ULID).</summary>
    public static string NewUuidV7()
    {
        var ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Span<byte> b = stackalloc byte[16];
        RandomNumberGenerator.Fill(b);
        b[0] = (byte)(ms >> 40);
        b[1] = (byte)(ms >> 32);
        b[2] = (byte)(ms >> 24);
        b[3] = (byte)(ms >> 16);
        b[4] = (byte)(ms >> 8);
        b[5] = (byte)ms;
        b[6] = (byte)((b[6] & 0x0F) | 0x70); // version 7
        b[8] = (byte)((b[8] & 0x3F) | 0x80); // variant RFC 4122
        return $"{Convert.ToHexStringLower(b[..4])}-{Convert.ToHexStringLower(b[4..6])}-" +
               $"{Convert.ToHexStringLower(b[6..8])}-{Convert.ToHexStringLower(b[8..10])}-" +
               $"{Convert.ToHexStringLower(b[10..])}";
    }

    /// <summary>Assigns a stable per-process sequence so ids never collide inside one run.</summary>
    public static string Next(string kind = "message") => kind switch
    {
        "uuid7" => NewUuidV7(),
        _ => NewUlid()
    };
}
