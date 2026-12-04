using AiAssistant.Application.Ports;
using AiAssistant.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace AiAssistant.LocalApi;

/// <summary>Diagnostics surface for the opt-in MCP endpoint: status, token reveal, token rotation and enable toggle.</summary>
public sealed class LocalMcpControl(
    LoopbackMcpServer server,
    LocalMcpTokenStore tokens,
    McpServerOptions options,
    McpEnabledStore store,
    ILogger<LocalMcpControl>? logger = null) : ILocalMcpControl
{
    public LocalMcpSnapshot GetSnapshot()
    {
        var snapshot = options.Enabled ? server.Status : server.Status with { Enabled = false, Running = false };
        return snapshot with
        {
            LockedByEnvironment = options.EnabledByEnvironment,
            PortFromUi = options.PortFromUi,
            PortFromEnvironment = options.PortFromEnvironment,
            MaxRequestsPerMinute = options.MaxRequestsPerMinute
        };
    }

    public Task<string> RevealTokenAsync(CancellationToken ct) => tokens.GetOrCreateAsync(ct);

    /// <summary>Stops the listener, replaces the token and restarts only if it was already running.</summary>
    public async Task<string> RotateTokenAsync(CancellationToken ct)
    {
        var wasRunning = server.IsRunning;
        await server.StopAsync(ct);
        var token = await tokens.RotateAsync(ct);
        if (wasRunning)
        {
            await server.StartAsync(ct);
        }

        return token;
    }

    /// <summary>Persists the opt-in flag and starts or stops the loopback listener to match.</summary>
    public async Task SetEnabledAsync(bool enabled, CancellationToken ct)
    {
        // An explicit environment value pins the listener (headless/enterprise). The UI switch is
        // disabled in that case; ignoring here keeps the contract even if a command slips through.
        if (options.EnabledByEnvironment)
        {
            logger?.LogInformation(
                "Local MCP is pinned by {EnvironmentVariable}; switch ignored.",
                EnvironmentNames.McpEnabled);
            return;
        }

        options.Enabled = enabled;
        await store.SaveAsync(enabled, ct);
        if (enabled)
        {
            await server.StartAsync(ct);
        }
        else
        {
            await server.StopAsync(ct);
        }
    }
}
