using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using ChatProto.Json;
using ChatProto.Protocol;

namespace ChatProto.Bindings;

/// <summary>
/// WebSocket compatibility binding (SPEC/09 §9.2): one WebSocket message is exactly one frame, so
/// the TCP length prefix is not used. The subprotocol is <c>chatproto.v1</c>.
/// </summary>
public sealed class WebSocketBinding(Endpoint endpoint, bool insecure) : IBinding
{
    public const string SubProtocol = "chatproto.v1";

    private ClientWebSocket? _socket;

    public BindingKind Kind => endpoint.Kind;
    public string Description => $"{endpoint.Scheme} {endpoint.Url} (subprotocol {SubProtocol})";
    public long MaxFrameBytes { get; set; } = Wire.DefaultMaxFrameBytes;

    public async Task ConnectAsync(CancellationToken ct)
    {
        _socket = new ClientWebSocket();
        _socket.Options.AddSubProtocol(SubProtocol);
        _socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

        if (insecure)
        {
            _socket.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await _socket.ConnectAsync(new Uri(endpoint.Url), timeout.Token).ConfigureAwait(false);
    }

    public async Task SendAsync(JsonObject frame, CancellationToken ct)
    {
        var socket = _socket ?? throw new InvalidOperationException("binding is not connected");
        var payload = Encoding.UTF8.GetBytes(Js.Compact(frame));
        await socket.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<JsonObject> ReceiveAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var socket = _socket;
        if (socket is null) yield break;

        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();

        while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            WebSocketReceiveResult result;
            try
            {
                result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
                yield break;
            }

            if (result.MessageType == WebSocketMessageType.Close) yield break;

            message.Write(buffer, 0, result.Count);
            if (message.Length > MaxFrameBytes)
            {
                yield return new JsonObject
                {
                    ["v"] = 1,
                    ["kind"] = "error",
                    ["code"] = "frame_too_large",
                    ["message"] = $"frame exceeded max_frame_bytes {MaxFrameBytes}"
                };
                yield break;
            }

            if (!result.EndOfMessage) continue;

            var payload = message.ToArray();
            message.SetLength(0);

            JsonObject? frame = null;
            var malformed = false;
            try
            {
                frame = JsonNode.Parse(Encoding.UTF8.GetString(payload)) as JsonObject;
                if (frame is null) malformed = true;
            }
            catch (Exception)
            {
                malformed = true;
            }

            if (malformed || frame is null)
            {
                yield return new JsonObject
                {
                    ["v"] = 1,
                    ["kind"] = "error",
                    ["code"] = "malformed_frame",
                    ["message"] = "received a frame that is not a JSON object"
                };
                continue;
            }

            yield return frame;
        }
    }

    public async Task CloseAsync()
    {
        try
        {
            if (_socket is { State: WebSocketState.Open })
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", timeout.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // best-effort
        }
        finally
        {
            _socket?.Dispose();
            _socket = null;
        }
    }

    public async ValueTask DisposeAsync() => await CloseAsync().ConfigureAwait(false);
}
