namespace AiAssistant.LocalApi;

/// <summary>Assembly marker for architecture boundary verification.</summary>
public static class LocalApiAssemblyMarker;

/// <summary>Opt-in configuration. The local MCP endpoint is always disabled unless explicitly enabled.</summary>
public sealed class McpServerOptions
{
    public bool Enabled { get; set; }
    public int Port { get; init; } = 47831;
    public int MaxRequestsPerMinute { get; init; } = 60;
    public int MaxBodyBytes { get; init; } = 64 * 1024;

    /// <summary>
    /// <c>AIASSISTANT_MCP_ENABLED</c> was set at startup, so the value is pinned for this process and
    /// the diagnostics switch renders read-only instead of silently reverting on the next start.
    /// </summary>
    public bool EnabledByEnvironment { get; init; }

    /// <summary>The port came from a value saved on the diagnostics page.</summary>
    public bool PortFromUi { get; init; }

    /// <summary><c>AIASSISTANT_MCP_PORT</c> is set; it only seeds the first launch.</summary>
    public bool PortFromEnvironment { get; init; }
}
