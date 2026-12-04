using ChatProto.Bindings;
using ChatProto.Crypto;

namespace ChatProto.Client;

public enum AuthMode
{
    None,
    Ed25519,
    Hybrid
}

public sealed class ClientOptions
{
    public required Endpoint Endpoint { get; init; }
    public string Conv { get; set; } = "general";
    public string ClientName { get; set; } = "chatproto-testclient";
    public string ClientVersion { get; set; } = ChatProto.Protocol.ProtocolInfo.ClientVersion;

    public bool Insecure { get; set; }
    public bool Trace { get; set; }
    public bool Quiet { get; set; }

    public int HandshakeTimeoutMs { get; set; } = 10_000;
    public int RequestTimeoutMs { get; set; } = 15_000;
    public int PingIntervalMs { get; set; } = 30_000;
    public int PongTimeoutMs { get; set; } = 10_000;

    public AuthMode Auth { get; set; } = AuthMode.None;
    public string? IdentityPath { get; set; }
    public string DeviceName { get; set; } = "chatproto-testclient";

    public bool Resume { get; set; }

    /// <summary>Resume token from a previous <c>welcome</c> (SPEC/08 §8.6).</summary>
    public string? ResumeToken { get; set; }

    /// <summary>Per-conversation <c>last_seq</c> cursors to send alongside the resume token.</summary>
    public Dictionary<string, long>? ResumeCursors { get; set; }

    /// <summary>Override the actor the client claims (only meaningful without auth).</summary>
    public string? Actor { get; set; }

    public IdentityStore.Material? LoadMaterial()
    {
        if (Auth == AuthMode.None && Actor is not null) return null;
        return IdentityPath is not null
            ? IdentityStore.LoadOrCreate(IdentityPath, DeviceName)
            : IdentityStore.Fresh(DeviceName);
    }
}
