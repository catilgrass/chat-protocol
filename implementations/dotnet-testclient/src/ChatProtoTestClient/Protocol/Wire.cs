using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using ChatProto.Json;

namespace ChatProto.Protocol;

public sealed class FrameTooLargeException(long length, long limit)
    : Exception($"frame length {length} exceeds max_frame_bytes {limit}")
{
    public long Length { get; } = length;
    public long Limit { get; } = limit;
}

public sealed class MalformedFrameException(string message) : Exception(message);

/// <summary>
/// The wire frame codec shared by every binding (SPEC/02 §2.3, SPEC/08 §8.2):
/// <c>u32 big-endian length + len bytes of UTF-8 JSON</c>.
/// </summary>
public static class Wire
{
    public const int HeaderSize = 4;
    public const long DefaultMaxFrameBytes = 16L * 1024 * 1024;

    public static byte[] Pack(string json) => PackUtf8(Encoding.UTF8.GetBytes(json));

    public static byte[] PackUtf8(ReadOnlySpan<byte> payload)
    {
        var buffer = new byte[HeaderSize + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(0, HeaderSize), (uint)payload.Length);
        payload.CopyTo(buffer.AsSpan(HeaderSize));
        return buffer;
    }

    /// <summary>Reads one frame payload. Returns null when the stream ends cleanly before a header.</summary>
    public static async Task<byte[]?> ReadPayloadAsync(Stream stream, long maxFrameBytes, CancellationToken ct)
    {
        var header = new byte[HeaderSize];
        var read = await ReadFullAsync(stream, header, allowEof: true, ct).ConfigureAwait(false);
        if (read == 0) return null;
        if (read < HeaderSize) throw new MalformedFrameException($"truncated frame header ({read}/{HeaderSize} bytes)");

        var length = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (length > maxFrameBytes)
            throw new FrameTooLargeException(length, maxFrameBytes);

        if (length == 0) return [];

        var payload = new byte[length];
        var got = await ReadFullAsync(stream, payload, allowEof: false, ct).ConfigureAwait(false);
        if (got < length) throw new MalformedFrameException($"truncated frame body ({got}/{length} bytes)");
        return payload;
    }

    private static async Task<int> ReadFullAsync(Stream stream, byte[] buffer, bool allowEof, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset), ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (allowEof && offset == 0) return 0;
                break;
            }
            offset += n;
        }
        return offset;
    }

    public static async Task WriteFrameAsync(Stream stream, string json, CancellationToken ct)
    {
        var bytes = Pack(json);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static JsonObject DecodeJson(byte[] payload)
    {
        var text = Encoding.UTF8.GetString(payload);
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (Exception ex)
        {
            throw new MalformedFrameException($"payload is not valid JSON: {ex.Message}");
        }

        return node as JsonObject
            ?? throw new MalformedFrameException("payload top level must be a JSON object");
    }

    /// <summary>Parses a frame payload into a JSON object, keeping the raw text for logging.</summary>
    public static (JsonObject Frame, string Raw) Decode(byte[] payload)
    {
        var text = Encoding.UTF8.GetString(payload);
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (Exception ex)
        {
            throw new MalformedFrameException($"payload is not valid JSON: {ex.Message}");
        }

        var obj = node as JsonObject
            ?? throw new MalformedFrameException("payload top level must be a JSON object");
        return (obj, text);
    }
}
