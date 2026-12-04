namespace AiAssistant.Application.Ports;

public sealed record LocalMcpSnapshot(
    bool Enabled,
    bool Running,
    int Port,
    string? Endpoint,
    long RequestCount,
    long UnauthorizedCount,
    long RateLimitedCount,
    long ToolCallCount,
    bool TokenAvailable)
{
    public static LocalMcpSnapshot Disabled { get; } =
        new(false, false, 0, null, 0, 0, 0, 0, false);

    /// <summary>An explicit <c>AIASSISTANT_MCP_ENABLED</c> pins the switch; the UI renders it read-only.</summary>
    public bool LockedByEnvironment { get; init; }

    /// <summary>True when the port came from a value saved on the diagnostics page.</summary>
    public bool PortFromUi { get; init; }

    /// <summary>True when <c>AIASSISTANT_MCP_PORT</c> is set, whether or not it won.</summary>
    public bool PortFromEnvironment { get; init; }

    /// <summary>Rate-limit ceiling, shown read-only so support can read it without the variable.</summary>
    public int MaxRequestsPerMinute { get; init; }
}
