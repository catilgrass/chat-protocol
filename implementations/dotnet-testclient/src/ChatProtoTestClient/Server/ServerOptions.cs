using System.Text.Json.Nodes;
using ChatProto.Json;
using ChatProto.Protocol;

namespace ChatProto.Server;

public sealed class ServerOptions
{
    public string Peer { get; set; } = "srv-a";
    public string Host { get; set; } = "127.0.0.1";

    /// <summary>0 means "pick an ephemeral port".</summary>
    public int TcpPort { get; set; }
    public int HttpPort { get; set; }

    public bool EnableTcp { get; set; } = true;
    public bool EnableWebSocket { get; set; } = true;
    public bool EnableHttp { get; set; } = true;

    public long MaxFrameBytes { get; set; } = Wire.DefaultMaxFrameBytes;
    public long MaxBodyBytes { get; set; } = 64 * 1024;

    /// <summary>When true a hello without a valid auth object is rejected with unauthorized.</summary>
    public bool RequireAuth { get; set; }

    /// <summary>Echo accepted messages back to the sending session too (handy for one-client tests).</summary>
    public bool EchoToSender { get; set; }

    public long RecallMaxAgeMs { get; set; } = 120_000;
    public long AuthTimestampWindowMs { get; set; } = 120_000;

    /// <summary>Skip strict capability and envelope checks so malformed-but-testable input gets through.</summary>
    public bool Lax { get; set; }

    public bool Verbose { get; set; }

    /// <summary>Extra artificial delay before answering, to exercise client timeouts.</summary>
    public int LatencyMs { get; set; }

    public JsonObject ServerCapabilities() => new()
    {
        ["protocol"] = 1,
        ["types"] = new JsonObject
        {
            ["roots"] = Js.Arr(Content.Roots),
            ["derived"] = Js.Arr(Content.StandardDerived.Keys),
            ["extensions"] = new JsonObject()
        },
        ["features"] = new JsonObject
        {
            ["recall"] = new JsonObject { ["max_age_ms"] = RecallMaxAgeMs },
            ["edit"] = true,
            ["reply"] = true,
            ["read"] = "aggregate",
            ["typing"] = true,
            ["mentions"] = true,
            ["resume"] = true
        },
        ["conversations"] = new JsonObject
        {
            ["kinds"] = Js.Arr(["direct", "group"]),
            ["history"] = new JsonObject { ["page_size_max"] = 100 },
            ["group"] = new JsonObject { ["max_participants"] = 500 }
        },
        ["confidentiality"] = "plaintext",
        ["security"] = new JsonObject
        {
            ["suite"] = "ed25519+ml-dsa65",
            ["key_epoch"] = 0,
            ["prekey_dir"] = true
        },
        ["encodings"] = Js.Arr(["json"]),
        ["transports"] = Js.Arr(TransportList())
    };

    private IEnumerable<string> TransportList()
    {
        if (EnableTcp) yield return "tcp";
        if (EnableWebSocket) yield return "ws";
        if (EnableHttp) yield return "http";
    }

    public JsonObject Limits() => new()
    {
        ["max_frame_bytes"] = MaxFrameBytes,
        ["max_body_bytes"] = MaxBodyBytes,
        ["max_participants"] = 500,
        ["max_extensions"] = 64
    };
}
