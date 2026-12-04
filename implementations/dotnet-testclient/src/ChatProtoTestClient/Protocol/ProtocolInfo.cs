namespace ChatProto.Protocol;

/// <summary>
/// Protocol-wide constants shared by clients, servers and the CLI. Kept in the core assembly so
/// neither the client nor the server has to reference the CLI (or each other).
/// </summary>
public static class ProtocolInfo
{
    /// <summary>Human-facing version reported in User-Agent / hello metadata.</summary>
    public const string ClientVersion = "1.0.0";

    /// <summary>Wire protocol major version.</summary>
    public const int Version = 1;

    /// <summary>Application name used in User-Agent and default client metadata.</summary>
    public const string AppName = "chatproto";
}
