using AiAssistant.Core.Domain;

namespace AiAssistant.Application.Ports;

public sealed record FocusRecommendation(
    string Title,
    string Detail,
    DateOnly? EvidenceDate,
    string? AppName = null,
    SourceKind? Source = null,
    int EvidenceCount = 0);

/// <summary>
/// Explainable focus summary. Scores are heuristic and deliberately stay out of the capture path;
/// every recommendation points at the deterministic evidence that produced it.
/// </summary>
public sealed record FocusScore(
    int Score,
    string Level,
    string Summary,
    IReadOnlyList<FocusRecommendation> Recommendations)
{
    public static FocusScore Insufficient { get; } =
        new(0, "样本不足", "本期活跃时间不足 30 分钟，暂不计算专注度。", []);
}
