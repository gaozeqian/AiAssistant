using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;

namespace AiAssistant.Application.Ports;

public interface IReportRepository
{
    Task<DailyReport?> GetLatestAsync(DateOnly localDate, CancellationToken ct);
    Task<IReadOnlyList<DailyReport>> ListVersionsAsync(DateOnly localDate, CancellationToken ct);

    Task<DailyReport> AppendAsync(
        DateOnly localDate,
        string markdown,
        string statsJson,
        string modelId,
        ModelEndpointTier endpointTier,
        bool redactionApplied,
        ReportTriggerSource triggerSource,
        DateTimeOffset generatedAtUtc,
        CancellationToken ct);

    /// <summary>一致性仓库应在写入事务内验证报告证据快照未被删除操作作废。</summary>
    Task<DailyReport> AppendAsync(
        DateOnly localDate,
        string markdown,
        string statsJson,
        string modelId,
        ModelEndpointTier endpointTier,
        bool redactionApplied,
        ReportTriggerSource triggerSource,
        DateTimeOffset generatedAtUtc,
        ReportEvidenceSnapshot snapshot,
        CancellationToken ct) =>
        AppendAsync(localDate, markdown, statsJson, modelId, endpointTier, redactionApplied, triggerSource, generatedAtUtc, ct);
}
