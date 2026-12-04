using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using ChatProto.Json;
using ChatProto.Protocol;

namespace ChatProto.Bindings;

/// <summary>
/// HTTP compatibility binding (SPEC/09 §9.3): send with POST, receive with long polling.
/// <c>POST {path}/frames</c> carries one frame and answers with the immediate frames (ack/error);
/// <c>GET {path}/frames?cursor=…&amp;wait=…&amp;max=…</c> drains server-pushed frames.
/// </summary>
public sealed class HttpBinding(Endpoint endpoint, bool insecure, TimeSpan? requestTimeout) : IBinding
{
    private readonly Channel<JsonObject> _inbound = Channel.CreateUnbounded<JsonObject>(
        new UnboundedChannelOptions { SingleWriter = false, SingleReader = true });

    private HttpClient? _http;
    private CancellationTokenSource? _pollCts;
    private Task? _pollTask;
    private string? _sessionId;

    public BindingKind Kind => endpoint.Kind;
    public string Description => $"{endpoint.Scheme} {endpoint.Url}/frames (POST + long poll)";
    public long MaxFrameBytes { get; set; } = Wire.DefaultMaxFrameBytes;

    private string FramesPath => endpoint.Path.TrimEnd('/') + "/frames";

    public string? Cursor { get; private set; }

    public void SetSessionHint(string? sessionId) => _sessionId = sessionId;

    public Task ConnectAsync(CancellationToken ct)
    {
        var handler = new HttpClientHandler();
        if (insecure)
            handler.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;

        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri($"{endpoint.Scheme}://{endpoint.Authority}"),
            Timeout = Timeout.InfiniteTimeSpan
        };
        _http.DefaultRequestHeaders.Add("User-Agent", $"{ProtocolInfo.AppName}/{ProtocolInfo.ClientVersion}");

        _pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _pollTask = Task.Run(() => PollLoopAsync(_pollCts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task SendAsync(JsonObject frame, CancellationToken ct)
    {
        var http = _http ?? throw new InvalidOperationException("binding is not connected");

        using var request = new HttpRequestMessage(HttpMethod.Post, FramesPath)
        {
            Content = new StringContent(Js.Compact(frame), Encoding.UTF8, "application/json")
        };
        if (_sessionId is not null) request.Headers.TryAddWithoutValidation("X-ChatProto-Session", _sessionId);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(requestTimeout ?? TimeSpan.FromSeconds(30));

        using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            // §9.5: non-2xx answers should carry { error, message }.
            var error = Js.TryParse(body);
            var code = Js.Str(error, "error") ?? $"http_{(int)response.StatusCode}";
            var message = Js.Str(error, "message") ?? body;

            _inbound.Writer.TryWrite(new JsonObject
            {
                ["v"] = 1,
                ["kind"] = "error",
                ["code"] = code,
                ["message"] = message
            });
            return;
        }

        EnqueueFrames(body);
    }

    public async IAsyncEnumerable<JsonObject> ReceiveAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var frame in _inbound.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            yield return frame;
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        var http = _http;
        if (http is null) return;

        var backoff = TimeSpan.FromMilliseconds(200);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var url = $"{FramesPath}?wait=25000&max=100";
                if (Cursor is not null) url += $"&cursor={Uri.EscapeDataString(Cursor)}";
                if (_sessionId is not null) url += $"&session={Uri.EscapeDataString(_sessionId)}";

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(40));

                using var response = await http.GetAsync(url, timeout.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                    EnqueueFrames(body);
                    backoff = TimeSpan.FromMilliseconds(200);
                }
                else
                {
                    await Task.Delay(backoff, ct).ConfigureAwait(false);
                    backoff = Min(backoff * 2, TimeSpan.FromSeconds(5));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                try { await Task.Delay(backoff, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                backoff = Min(backoff * 2, TimeSpan.FromSeconds(5));
            }
        }

        _inbound.Writer.TryComplete();
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private void EnqueueFrames(string body)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(body); }
        catch (Exception) { return; }
        if (node is null) return;

        // The receive endpoint answers { frames, cursor, has_more }; the send endpoint answers a
        // bare array of frames. Accept both, plus a single frame object.
        if (node is JsonObject obj)
        {
            if (Js.Str(obj, "cursor") is { } cursor) Cursor = cursor;
            if (obj["frames"] is JsonArray frames)
            {
                foreach (var frame in frames)
                    if (frame is JsonObject f) _inbound.Writer.TryWrite(f);
                return;
            }
            _inbound.Writer.TryWrite(obj);
        }
        else if (node is JsonArray array)
        {
            foreach (var frame in array)
                if (frame is JsonObject f) _inbound.Writer.TryWrite(f);
        }
    }

    public async Task CloseAsync()
    {
        try
        {
            _pollCts?.Cancel();
            if (_pollTask is not null)
                await Task.WhenAny(_pollTask, Task.Delay(2000)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // best-effort
        }
        finally
        {
            _pollCts?.Dispose();
            _pollCts = null;
            _pollTask = null;
            _http?.Dispose();
            _http = null;
            _inbound.Writer.TryComplete();
        }
    }

    public async ValueTask DisposeAsync() => await CloseAsync().ConfigureAwait(false);
}
