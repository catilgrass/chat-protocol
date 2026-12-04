using System.Text.Json.Nodes;

namespace ChatProto.Bindings;

/// <summary>
/// A transport that carries ChatProtocol frames. Every binding carries the same frame semantics;
/// only the way frames are moved differs (SPEC/02 §2.2, SPEC/09 §9.4).
/// </summary>
public interface IBinding : IAsyncDisposable
{
    BindingKind Kind { get; }
    string Description { get; }
    long MaxFrameBytes { get; set; }

    Task ConnectAsync(CancellationToken ct);
    Task SendAsync(JsonObject frame, CancellationToken ct);
    IAsyncEnumerable<JsonObject> ReceiveAsync(CancellationToken ct);
    Task CloseAsync();

    /// <summary>
    /// Tells the binding which session the server assigned. TCP and WebSocket always keep their
    /// connection; the stateless HTTP binding needs it to address the same session again.
    /// </summary>
    void SetSessionHint(string? sessionId) { }

    /// <summary>Raw frame text for `--trace`, when the binding has it.</summary>
    string? LastSentRaw => null;
}

public static class BindingFactory
{
    /// <summary>Creates a binding for an endpoint. <paramref name="insecure"/> skips TLS certificate checks.</summary>
    public static IBinding Create(Endpoint endpoint, bool insecure, TimeSpan? requestTimeout = null) => endpoint.Kind switch
    {
        BindingKind.Tcp or BindingKind.TcpTls => new TcpBinding(endpoint, insecure),
        BindingKind.WebSocket or BindingKind.WebSocketTls => new WebSocketBinding(endpoint, insecure),
        BindingKind.Http or BindingKind.Https => new HttpBinding(endpoint, insecure, requestTimeout),
        _ => throw new NotSupportedException($"no binding for {endpoint.Kind}")
    };
}
