namespace AiAssistant.Application.Ports;

/// <summary>Stable vector-index names shared by the index, rebuild checkpoint and diagnostics.</summary>
public static class VectorIndexNames
{
    public const string Primary = "events_semantic_v1";

    /// <summary>Checkpoint/meta name for an in-progress rebuild that must not disturb the live index.</summary>
    public const string Staging = "events_semantic_v1_staging";
}
