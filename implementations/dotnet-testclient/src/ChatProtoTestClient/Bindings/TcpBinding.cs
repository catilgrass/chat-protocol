using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using ChatProto.Json;
using ChatProto.Protocol;

namespace ChatProto.Bindings;

/// <summary>
/// The canonical binding (SPEC/08): a reliable ordered byte stream carrying
/// <c>u32 big-endian length + UTF-8 JSON</c> frames. Optionally wrapped in TLS 1.3 (§8.1).
/// </summary>
public sealed class TcpBinding(Endpoint endpoint, bool insecure) : IBinding
{
    private TcpClient? _client;
    private Stream? _stream;
    private SslStream? _ssl;

    public BindingKind Kind => endpoint.Kind;
    public string Description => $"{endpoint.Scheme} {endpoint.Host}:{endpoint.Port}" + (endpoint.UsesTls ? " (TLS 1.3, u32-length frames)" : " (u32-length frames)");
    public long MaxFrameBytes { get; set; } = Wire.DefaultMaxFrameBytes;

    public async Task ConnectAsync(CancellationToken ct)
    {
        _client = new TcpClient { NoDelay = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));

        await _client.ConnectAsync(endpoint.Host, endpoint.Port, timeout.Token).ConfigureAwait(false);

        if (!endpoint.UsesTls)
        {
            _stream = _client.GetStream();
            return;
        }

        _ssl = new SslStream(_client.GetStream(), leaveInnerStreamOpen: false, ValidateCertificate);
        await _ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = endpoint.Host,
            EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls13
                | System.Security.Authentication.SslProtocols.Tls12
        }, timeout.Token).ConfigureAwait(false);

        _stream = _ssl;
    }

    private bool ValidateCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (insecure) return true;
        return errors == SslPolicyErrors.None;
    }

    public async Task SendAsync(JsonObject frame, CancellationToken ct)
    {
        if (_stream is null) throw new InvalidOperationException("binding is not connected");
        await Wire.WriteFrameAsync(_stream, Js.Compact(frame), ct).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<JsonObject> ReceiveAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (_stream is null) yield break;

        while (!ct.IsCancellationRequested)
        {
            byte[]? payload;
            try
            {
                payload = await Wire.ReadPayloadAsync(_stream, MaxFrameBytes, ct).ConfigureAwait(false);
            }
            catch (IOException) { yield break; }
            catch (ObjectDisposedException) { yield break; }

            if (payload is null) yield break; // peer closed cleanly

            JsonObject? frame = null;
            var malformed = false;
            try
            {
                frame = Wire.DecodeJson(payload);
            }
            catch (MalformedFrameException)
            {
                malformed = true;
            }

            if (malformed || frame is null)
            {
                // §8.10: a frame that is not valid JSON may be answered with an error and the
                // connection kept open; surfaces to the session layer as a synthetic error frame.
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
            if (_ssl is not null) await _ssl.DisposeAsync().ConfigureAwait(false);
            _client?.Close();
        }
        catch (Exception)
        {
            // Closing a broken connection is best-effort.
        }
        finally
        {
            _stream = null;
            _ssl = null;
            _client = null;
        }
    }

    public async ValueTask DisposeAsync() => await CloseAsync().ConfigureAwait(false);
}
