using System.Security.Cryptography;
using System.Text;

namespace ChatProto.Server;

/// <summary>
/// Buffered reader/writer over a socket stream. The test server speaks just enough HTTP/1.1 and
/// RFC 6455 to host the WebSocket and HTTP compatibility bindings without depending on HttpListener
/// (which needs URL reservations on Windows).
/// </summary>
public sealed class RawConnection(Stream stream)
{
    private readonly byte[] _buffer = new byte[8192];
    private int _start;
    private int _end;

    public Stream Stream => stream;

    private async ValueTask<bool> FillAsync(CancellationToken ct)
    {
        if (_start < _end) return true;
        _start = 0;
        _end = 0;
        var n = await stream.ReadAsync(_buffer.AsMemory(0, _buffer.Length), ct).ConfigureAwait(false);
        if (n <= 0) return false;
        _end = n;
        return true;
    }

    /// <summary>Reads exactly <paramref name="count"/> bytes, or fewer at EOF (null when nothing was read).</summary>
    public async Task<byte[]?> ReadExactAsync(int count, CancellationToken ct)
    {
        if (count == 0) return [];
        var result = new byte[count];
        var got = 0;

        while (got < count)
        {
            if (_start == _end && !await FillAsync(ct).ConfigureAwait(false))
                return got == 0 ? null : result[..got];

            var take = Math.Min(count - got, _end - _start);
            Array.Copy(_buffer, _start, result, got, take);
            _start += take;
            got += take;
        }

        return result;
    }

    public async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        var sb = new StringBuilder(128);
        while (true)
        {
            if (_start == _end && !await FillAsync(ct).ConfigureAwait(false)) return null;

            var b = _buffer[_start++];
            if (b == (byte)'\n')
            {
                if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
                return sb.ToString();
            }

            sb.Append((char)b);
            if (sb.Length > 32 * 1024) return null;
        }
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        await stream.WriteAsync(data, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }
}

public sealed record HttpRequest(
    string Method,
    string Path,
    string Query,
    Dictionary<string, string> Headers,
    byte[] Body,
    bool BodyTooLarge)
{
    public string? Header(string name) => Headers.GetValueOrDefault(name);

    public string? QueryValue(string name)
    {
        foreach (var pair in Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = eq < 0 ? pair : pair[..eq];
            if (!string.Equals(Uri.UnescapeDataString(key), name, StringComparison.Ordinal)) continue;
            return eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
        }
        return null;
    }

    public static async Task<HttpRequest?> ReadAsync(RawConnection conn, int maxBodyBytes, CancellationToken ct)
    {
        string? requestLine;
        do
        {
            requestLine = await conn.ReadLineAsync(ct).ConfigureAwait(false);
            if (requestLine is null) return null;
        }
        while (requestLine.Length == 0);

        var parts = requestLine.Split(' ');
        if (parts.Length < 2) return null;

        var method = parts[0];
        var target = parts[1];
        var questionMark = target.IndexOf('?');
        var path = questionMark < 0 ? target : target[..questionMark];
        var query = questionMark < 0 ? "" : target[questionMark..];

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            var line = await conn.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) return null;
            if (line.Length == 0) break;

            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        byte[] body = [];
        var tooLarge = false;

        if (headers.TryGetValue("Content-Length", out var contentLength) &&
            int.TryParse(contentLength, out var length) && length > 0)
        {
            if (length > maxBodyBytes)
            {
                tooLarge = true;
            }
            else
            {
                body = await conn.ReadExactAsync(length, ct).ConfigureAwait(false) ?? [];
            }
        }

        return new HttpRequest(method, path, query, headers, body, tooLarge);
    }
}

public static class HttpResponses
{
    public static async Task WriteAsync(
        RawConnection conn,
        int status,
        string reason,
        string contentType,
        string body,
        CancellationToken ct)
    {
        var payload = Encoding.UTF8.GetBytes(body);
        var head =
            $"HTTP/1.1 {status} {reason}\r\n" +
            $"Content-Type: {contentType}; charset=utf-8\r\n" +
            $"Content-Length: {payload.Length}\r\n" +
            "Connection: keep-alive\r\n" +
            "Cache-Control: no-store\r\n" +
            "\r\n";

        await conn.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
        await conn.WriteAsync(payload, ct).ConfigureAwait(false);
    }

    public static Task WriteJsonAsync(RawConnection conn, int status, string reason, string json, CancellationToken ct) =>
        WriteAsync(conn, status, reason, "application/json", json, ct);

    public static Task WriteEmptyAsync(RawConnection conn, int status, string reason, CancellationToken ct) =>
        WriteJsonAsync(conn, status, reason, "{}", ct);
}

/// <summary>Minimal RFC 6455 server-side framing for the WebSocket compatibility binding.</summary>
public static class WsFraming
{
    public const string Guid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    public static bool IsUpgradeRequest(HttpRequest request) =>
        request.Headers.TryGetValue("Upgrade", out var upgrade) &&
        upgrade.Contains("websocket", StringComparison.OrdinalIgnoreCase);

    public static string AcceptKey(string clientKey) =>
        Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(clientKey + Guid)));

    public static async Task WriteHandshakeAsync(RawConnection conn, HttpRequest request, CancellationToken ct)
    {
        var key = request.Header("Sec-WebSocket-Key") ?? "";
        var subProtocol = request.Header("Sec-WebSocket-Protocol");

        var head = new StringBuilder()
            .Append("HTTP/1.1 101 Switching Protocols\r\n")
            .Append("Upgrade: websocket\r\n")
            .Append("Connection: Upgrade\r\n")
            .Append("Sec-WebSocket-Accept: ").Append(AcceptKey(key)).Append("\r\n");

        if (!string.IsNullOrWhiteSpace(subProtocol))
        {
            // SPEC/09 §9.2: the subprotocol is chatproto.v1.
            var chosen = subProtocol.Split(',')
                .Select(s => s.Trim())
                .FirstOrDefault(s => s.Equals("chatproto.v1", StringComparison.OrdinalIgnoreCase));
            if (chosen is not null) head.Append("Sec-WebSocket-Protocol: ").Append(chosen).Append("\r\n");
        }

        head.Append("\r\n");
        await conn.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), ct).ConfigureAwait(false);
    }

    /// <summary>Reads one complete WebSocket message. Returns null on close/EOF.</summary>
    public static async Task<byte[]?> ReadMessageAsync(RawConnection conn, long maxFrameBytes, CancellationToken ct)
    {
        using var message = new MemoryStream();

        while (true)
        {
            var header = await conn.ReadExactAsync(2, ct).ConfigureAwait(false);
            if (header is null || header.Length < 2) return null;

            var fin = (header[0] & 0x80) != 0;
            var opcode = header[0] & 0x0F;
            var masked = (header[1] & 0x80) != 0;
            long length = header[1] & 0x7F;

            if (length == 126)
            {
                var extended = await conn.ReadExactAsync(2, ct).ConfigureAwait(false);
                if (extended is null || extended.Length < 2) return null;
                length = (extended[0] << 8) | extended[1];
            }
            else if (length == 127)
            {
                var extended = await conn.ReadExactAsync(8, ct).ConfigureAwait(false);
                if (extended is null || extended.Length < 8) return null;
                length = 0;
                foreach (var b in extended) length = (length << 8) | b;
            }

            if (length > maxFrameBytes)
                throw new Protocol.FrameTooLargeException(length, maxFrameBytes);

            var mask = masked ? await conn.ReadExactAsync(4, ct).ConfigureAwait(false) ?? [] : [];
            var payload = length == 0 ? [] : await conn.ReadExactAsync((int)length, ct).ConfigureAwait(false) ?? [];

            if (masked)
                for (var i = 0; i < payload.Length; i++) payload[i] ^= mask[i & 3];

            switch (opcode)
            {
                case 0x8: // close
                    return null;
                case 0x9: // ping -> pong
                    await WriteFrameAsync(conn, 0xA, payload, ct).ConfigureAwait(false);
                    continue;
                case 0xA: // pong
                    continue;
                case 0x0: // continuation
                case 0x1: // text
                case 0x2: // binary
                    message.Write(payload);
                    break;
                default:
                    continue;
            }

            if (fin) return message.ToArray();
        }
    }

    public static Task SendTextAsync(RawConnection conn, string text, CancellationToken ct) =>
        WriteFrameAsync(conn, 0x1, Encoding.UTF8.GetBytes(text), ct);

    public static async Task WriteFrameAsync(RawConnection conn, int opcode, byte[] payload, CancellationToken ct)
    {
        var header = new List<byte>(10) { (byte)(0x80 | opcode) };

        if (payload.Length < 126)
        {
            header.Add((byte)payload.Length);
        }
        else if (payload.Length <= 0xFFFF)
        {
            header.Add(126);
            header.Add((byte)(payload.Length >> 8));
            header.Add((byte)payload.Length);
        }
        else
        {
            header.Add(127);
            for (var shift = 56; shift >= 0; shift -= 8)
                header.Add((byte)((long)payload.Length >> shift));
        }

        var frame = new byte[header.Count + payload.Length];
        header.CopyTo(frame, 0);
        payload.CopyTo(frame, header.Count);
        await conn.WriteAsync(frame, ct).ConfigureAwait(false);
    }

    public static Task SendCloseAsync(RawConnection conn, CancellationToken ct) =>
        WriteFrameAsync(conn, 0x8, [], ct);
}
