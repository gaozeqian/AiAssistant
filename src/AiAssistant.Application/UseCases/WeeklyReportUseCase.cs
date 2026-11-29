using System.Text.Json;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;

namespace AiAssistant.Application.UseCases;

/// <summary>
/// Generates and persists weekly range reports. Daily reports go through <see cref="ReportUseCase"/>
/// and its job queue; weekly ones are generated on demand and stored versioned so the reports tab can
/// list, refresh and export them exactly like daily versions.
/// </summary>
public sealed class WeeklyReportUseCase(
    RangeReportUseCase range,
    IWeeklyReportRepository repository,
    IClock clock,
    IEventRepository? events = null) : IDisposable
{
    private static readonly JsonSerializerOptions PayloadOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _generationGate = new(1, 1);

    /// <summary>生成指定日期所在周的报告。未要求强制生成时，只复用证据和周期状态均未变化的版本。</summary>
    public async Task<WeeklyReport> GenerateAsync(
        DateOnly anyDateInWeek,
        bool forceOverwrite,
        ReportTriggerSource triggerSource,
        CancellationToken ct = default) =>
        (await GenerateWithOutcomeAsync(anyDateInWeek, forceOverwrite, triggerSource, ct)).Report;

    /// <summary>
    /// Same as <see cref="GenerateAsync"/> but also reports whether a new version was written, so the
    /// job worker can mark the queued job as completed or skipped.
    /// </summary>
    public async Task<(WeeklyReport Report, bool Created)> GenerateWithOutcomeAsync(
        DateOnly anyDateInWeek,
        bool forceOverwrite,
        ReportTriggerSource triggerSource,
        CancellationToken ct = default)
    {
        // The desktop invokes this directly while the scheduler uses the queue. Serialize both so
        // a slower preview cannot become the latest version after a newer snapshot is saved.
        await _generationGate.WaitAsync(ct);
        try
        {
            return await GenerateCoreAsync(anyDateInWeek, forceOverwrite, triggerSource, ct);
        }
        finally
        {
            _generationGate.Release();
        }
    }

    private async Task<(WeeklyReport Report, bool Created)> GenerateCoreAsync(
        DateOnly anyDateInWeek, bool forceOverwrite, ReportTriggerSource triggerSource, CancellationToken ct)
    {
        var (from, to) = RangeReportUseCase.WeekContaining(anyDateInWeek);
        var existing = forceOverwrite ? null : await repository.GetLatestAsync(from, ct);
        RangeReport report;
        ReportEvidenceSnapshot? snapshot = null;
        if (events is null)
        {
            if (existing is not null)
            {
                return (existing, false);
            }

            report = await range.GenerateAsync(from, to, ct);
        }
        else
        {
            var localToday = clock.Now().LocalDate;
            snapshot = await events.ReadReportSnapshotAsync(from, to, ct);
            var evidence = ReportEvidenceStamp.From(snapshot, to, localToday);
            if (existing is not null && ToRangeReport(existing) is { } saved && saved.Evidence == evidence &&
                !(range.CanAttemptSummary && saved.SummaryStatus?.CanRetry(clock.UtcNow) == true))
            {
                return (existing, false);
            }

            report = await range.GenerateAsync(from, to, snapshot, evidence, ct);
            if (report.SummaryStatus is { } status)
            {
                var previous = existing is null ? null : ToRangeReport(existing);
                report = report with
                {
                    SummaryStatus = status.AfterPreviousFailure(previous?.Evidence == evidence ? previous.SummaryStatus : null, clock.UtcNow)
                };
            }
        }

        var payload = JsonSerializer.Serialize(report, PayloadOptions);
        var stored = snapshot is null
            ? await repository.AppendAsync(from, to, report.Markdown, payload, report.ModelId, triggerSource, clock.UtcNow, ct)
            : await repository.AppendAsync(from, to, report.Markdown, payload, report.ModelId, triggerSource, clock.UtcNow, snapshot, ct);
        return (stored, true);
    }

    public bool CanRetrySummary(WeeklyReport report, DateTimeOffset now) =>
        range.CanAttemptSummary && ToRangeReport(report)?.SummaryStatus?.CanRetry(now) == true;

    public void Dispose() => _generationGate.Dispose();

    public Task<WeeklyReport?> GetLatestAsync(DateOnly anyDateInWeek, CancellationToken ct = default) =>
        repository.GetLatestAsync(RangeReportUseCase.WeekContaining(anyDateInWeek).From, ct);

    public Task<IReadOnlyList<WeeklyReport>> ListVersionsAsync(
        DateOnly anyDateInWeek,
        CancellationToken ct = default) =>
        repository.ListVersionsAsync(RangeReportUseCase.WeekContaining(anyDateInWeek).From, ct);

    /// <summary>Rebuilds the exportable payload of a stored version; null when the payload is unreadable.</summary>
    public static RangeReport? ToRangeReport(WeeklyReport stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        try
        {
            return JsonSerializer.Deserialize<RangeReport>(stored.PayloadJson, PayloadOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
