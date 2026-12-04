namespace ChatProto.Bindings;

public enum BindingKind
{
    Tcp,
    TcpTls,
    WebSocket,
    WebSocketTls,
    Http,
    Https
}

/// <summary>
/// A parsed endpoint. SPEC/08 defines the canonical TCP binding (default suggested ports 7480
/// plaintext / 7481 TLS) and SPEC/09 defines the WebSocket and HTTP compatibility bindings.
/// </summary>
public sealed record Endpoint(BindingKind Kind, string Host, int Port, string Path)
{
    public bool IsTcp => Kind is BindingKind.Tcp or BindingKind.TcpTls;
    public bool IsWebSocket => Kind is BindingKind.WebSocket or BindingKind.WebSocketTls;
    public bool IsHttp => Kind is BindingKind.Http or BindingKind.Https;
    public bool UsesTls => Kind is BindingKind.TcpTls or BindingKind.WebSocketTls or BindingKind.Https;

    public string Scheme => Kind switch
    {
        BindingKind.Tcp => "tcp",
        BindingKind.TcpTls => "tls",
        BindingKind.WebSocket => "ws",
        BindingKind.WebSocketTls => "wss",
        BindingKind.Http => "http",
        _ => "https"
    };

    public string Authority => Port is 80 or 443 && UsesTls ? Host : $"{Host}:{Port}";

    public string Url => $"{Scheme}://{Authority}{Path}";

    public override string ToString() => Url;

    public static Endpoint Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new FormatException("endpoint is empty");

        var raw = text.Trim();
        var separator = raw.IndexOf("://", StringComparison.Ordinal);
        if (separator < 0)
        {
            // Bare host:port means the canonical TCP binding.
            return Build(BindingKind.Tcp, raw, null);
        }

        var scheme = raw[..separator].ToLowerInvariant();
        var rest = raw[(separator + 3)..];

        return scheme switch
        {
            "tcp" => Build(BindingKind.Tcp, rest, null),
            "tls" or "tcps" => Build(BindingKind.TcpTls, rest, null),
            "ws" => Build(BindingKind.WebSocket, rest, "/chat"),
            "wss" => Build(BindingKind.WebSocketTls, rest, "/chat"),
            "http" => Build(BindingKind.Http, rest, "/chat"),
            "https" => Build(BindingKind.Https, rest, "/chat"),
            _ => throw new FormatException($"unsupported scheme '{scheme}' (use tcp, tls, ws, wss, http, https)")
        };
    }

    private static Endpoint Build(BindingKind kind, string authorityAndPath, string? defaultPath)
    {
        var path = defaultPath ?? "";
        var slash = authorityAndPath.IndexOf('/');
        if (slash >= 0)
        {
            path = authorityAndPath[slash..];
            authorityAndPath = authorityAndPath[..slash];
        }

        var host = authorityAndPath;
        var port = DefaultPort(kind);

        var colon = authorityAndPath.LastIndexOf(':');
        if (colon > 0 && !authorityAndPath.Contains(']'))
        {
            host = authorityAndPath[..colon];
            var portText = authorityAndPath[(colon + 1)..];
            if (!int.TryParse(portText, out port) || port is < 1 or > 65535)
                throw new FormatException($"invalid port '{portText}'");
        }

        if (string.IsNullOrWhiteSpace(host))
            throw new FormatException("endpoint host is empty");

        if (path.Length == 0) path = defaultPath ?? "";
        return new Endpoint(kind, host, port, path);
    }

    public static int DefaultPort(BindingKind kind) => kind switch
    {
        BindingKind.Tcp => 7480,
        BindingKind.TcpTls => 7481,
        BindingKind.WebSocket => 7481,
        BindingKind.WebSocketTls => 443,
        BindingKind.Http => 7482,
        BindingKind.Https => 443,
        _ => 7480
    };
}
