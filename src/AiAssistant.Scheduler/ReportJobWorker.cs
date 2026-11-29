using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Scheduler;

public sealed class ReportScheduleOptions
{
    public bool EnableStartupCatchUp { get; init; } = true;
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);
}

public sealed record ReportProgress(
    string JobId,
    DateOnly TargetDate,
    ReportJobStatus Status,
    string Message);

/// <summary>
/// 手动、启动补查和定时触发共用单消费者持久化队列；近期证据补查独立于生成队列运行。
/// </summary>
public sealed class ReportJobWorker : IAsyncDisposable
{
    private const int DailyLookbackDays = 7;
    private const int WeeklyLookbackWeeks = 4;
    private static readonly TimeSpan EvidenceRecheckInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan OlderEvidenceRecheckInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan MaxEvidenceRetryDelay = TimeSpan.FromMinutes(15);

    private readonly IReportJobQueue _queue;
    private readonly IReportGenerationRunner _runner;
    private readonly IReportRepository _reports;
    private readonly IEventRepository _events;
    private readonly IClock _clock;
    private readonly IReportScheduleSettingsStore _scheduleSettings;
    private readonly WeeklyReportUseCase? _weeklyReports;
    private readonly ReportScheduleOptions _options;
    private readonly ILogger<ReportJobWorker> _logger;
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _workerTask;
    private Task? _freshnessTask;

    public ReportJobWorker(
        IReportJobQueue queue,
        IReportGenerationRunner runner,
        IReportRepository reports,
        IEventRepository events,
        IClock clock,
        IReportScheduleSettingsStore scheduleSettings,
        ReportScheduleOptions options,
        ILogger<ReportJobWorker> logger,
        WeeklyReportUseCase? weeklyReports = null)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(reports);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(scheduleSettings);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _queue = queue;
        _runner = runner;
        _reports = reports;
        _events = events;
        _clock = clock;
        _scheduleSettings = scheduleSettings;
        _weeklyReports = weeklyReports;
        _options = options;
        _logger = logger;
    }

    public event EventHandler<ReportProgress>? ProgressChanged;

    public Task StartAsync(CancellationToken ct)
    {
        if (_workerTask is not null)
        {
            return Task.CompletedTask;
        }

        ct.ThrowIfCancellationRequested();
        var startedAt = _clock.LocalNow;
        _workerTask = Task.Run(() => RunAsync(_shutdown.Token), CancellationToken.None);
        _freshnessTask = Task.Run(() => RunFreshnessChecksAsync(startedAt, _shutdown.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync();
        if (_workerTask is not null && _freshnessTask is not null)
        {
            try
            {
                await Task.WhenAll(_workerTask, _freshnessTask);
            }
            catch (OperationCanceledException ex)
            {
                AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace("Scheduler.ReportJobWorker.DisposeAsync", ex);
            }
        }

        _shutdown.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var job = await _queue.ClaimNextPendingAsync(ct);
                if (job is null)
                {
                    await Task.Delay(_options.PollInterval, ct);
                    continue;
                }

                if (job.Kind == ReportJobKind.Weekly)
                {
                    await RunWeeklyJobAsync(job, ct);
                    continue;
                }

                Raise(job, "正在生成日报");
                var outcome = await _runner.GenerateAsync(
                    new ReportJobRequest(job.TargetDate, job.TriggerSource, job.ForceOverwrite),
                    ct);

                if (outcome.FailureReason is not null)
                {
                    job.RecordFailure(outcome.FailureReason, _clock.UtcNow);
                    await _queue.UpdateAsync(job, ct);
                    Raise(job, "日报生成失败");
                    continue;
                }

                if (outcome.SkippedExisting)
                {
                    job.MarkSkippedAlreadyExists(_clock.UtcNow);
                }
                else
                {
                    job.MarkCompleted(_clock.UtcNow);
                }

                await _queue.UpdateAsync(job, ct);
                Raise(job, outcome.SkippedExisting ? "已存在日报，跳过重复生成" : "日报已生成");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Report worker iteration failed with {ExceptionType}.", ex.GetType().Name);
                await Task.Delay(_options.PollInterval, ct);
            }
        }
    }

    private async Task RunWeeklyJobAsync(ReportJob job, CancellationToken ct)
    {
        if (_weeklyReports is null)
        {
            job.RecordFailure("weekly report use case is not configured", _clock.UtcNow);
            await _queue.UpdateAsync(job, ct);
            Raise(job, "周报生成失败");
            return;
        }

        Raise(job, "正在生成周报");
        try
        {
            var (report, created) = await _weeklyReports.GenerateWithOutcomeAsync(
                job.TargetDate,
                job.ForceOverwrite,
                job.TriggerSource,
                ct);
            if (created)
            {
                job.MarkCompleted(_clock.UtcNow);
            }
            else
            {
                job.MarkSkippedAlreadyExists(_clock.UtcNow);
            }

            await _queue.UpdateAsync(job, ct);
            Raise(job, created ? $"周报 v{report.Version} 已生成" : "已存在周报，跳过重复生成");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            job.RecordFailure($"{ex.GetType().Name}: {ex.Message}", _clock.UtcNow);
            await _queue.UpdateAsync(job, ct);
            Raise(job, "周报生成失败");
        }
    }

    private async Task RunFreshnessChecksAsync(DateTimeOffset startedAt, CancellationToken ct)
    {
        var startDate = DateOnly.FromDateTime(startedAt.DateTime);
        var firstDailyTarget = startDate.AddDays(-1);
        var daily = new FreshnessWindow(ReportJobKind.Daily, startedAt);
        var weekly = new FreshnessWindow(ReportJobKind.Weekly, startedAt);
        (DateOnly? Daily, DateOnly? Weekly)? startupTargets = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var settings = _scheduleSettings.Load();
                startupTargets ??= (
                    _options.EnableStartupCatchUp && settings.Enabled ? firstDailyTarget : null,
                    _options.EnableStartupCatchUp && settings.WeeklyEnabled
                        ? RangeReportUseCase.WeekContaining(GetLatestWeeklyDueDate(startedAt, settings)).From.AddDays(-7)
                        : null);
                var now = _clock.LocalNow;
                var today = DateOnly.FromDateTime(now.DateTime);
                if (settings.Enabled)
                {
                    var yesterday = today.AddDays(-1);
                    var yesterdayDue = TimeOnly.FromDateTime(now.DateTime) >= settings.DailyLocalTime ||
                        yesterday == startupTargets.Value.Daily || daily.Attempts.ContainsKey(yesterday);
                    var newest = yesterdayDue ? yesterday : yesterday.AddDays(-1);
                    var oldest = today.AddDays(-DailyLookbackDays);
                    if (!_options.EnableStartupCatchUp && oldest < firstDailyTarget)
                    {
                        // 关闭启动补查时，不补启动日前已经错过的计划。
                        oldest = firstDailyTarget;
                    }

                    await CheckWindowAsync(daily, oldest, newest, startupTargets.Value.Daily, now, ct);
                }

                if (_weeklyReports is not null && settings.WeeklyEnabled)
                {
                    var due = GetLatestWeeklyDueDate(now, settings);
                    if (_options.EnableStartupCatchUp || due >= startDate)
                    {
                        var newest = RangeReportUseCase.WeekContaining(due).From.AddDays(-7);
                        var count = _options.EnableStartupCatchUp ? WeeklyLookbackWeeks
                            : Math.Min(WeeklyLookbackWeeks, 1 + (due.DayNumber - startDate.DayNumber) / 7);
                        await CheckWindowAsync(weekly, newest.AddDays(-7 * (count - 1)), newest, startupTargets.Value.Weekly, now, ct);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning("Report schedule check failed with {ExceptionType}.", ex.GetType().Name);
            }

            await Task.Delay(_options.PollInterval, ct);
        }
    }

    private static DateOnly GetLatestWeeklyDueDate(DateTimeOffset now, ReportScheduleSettings settings)
    {
        var today = DateOnly.FromDateTime(now.DateTime);
        // 周日尚未闭周，周日配置统一顺延到周一零点。
        var dueDay = settings.WeeklyDay == DayOfWeek.Sunday ? DayOfWeek.Monday : settings.WeeklyDay;
        var dueTime = settings.WeeklyDay == DayOfWeek.Sunday ? TimeOnly.MinValue : settings.WeeklyLocalTime;
        var daysSince = ((int)today.DayOfWeek - (int)dueDay + 7) % 7;
        var due = today.AddDays(-daysSince);
        return daysSince == 0 && TimeOnly.FromDateTime(now.DateTime) < dueTime ? due.AddDays(-7) : due;
    }

    private async Task CheckWindowAsync(
        FreshnessWindow window, DateOnly oldest, DateOnly newest, DateOnly? startupTarget,
        DateTimeOffset now, CancellationToken ct)
    {
        if (oldest > newest)
        {
            return;
        }

        if (window.Newest != newest || window.Oldest != oldest)
        {
            foreach (var expired in window.Attempts.Keys.Where(target => target < oldest || target > newest).ToArray())
            {
                window.Attempts.Remove(expired);
            }

            (window.Oldest, window.Newest) = (oldest, newest);
        }

        await CheckTargetIfDueAsync(window, newest, startupTarget, now, EvidenceRecheckInterval, ct);

        // 各类型每分钟最多补查一个较早周期；到期失败优先，其余按最久未查轮转。
        if (!window.OlderBatchIsDue(now))
        {
            return;
        }

        var step = window.Kind == ReportJobKind.Daily ? 1 : 7;
        DateOnly? candidate = null;
        var candidateAttempt = default(CheckAttempt);
        for (var target = newest.AddDays(-step); target >= oldest; target = target.AddDays(-step))
        {
            var attempt = window.Attempts.GetValueOrDefault(target);
            if (attempt.IsDue(now, OlderEvidenceRecheckInterval) &&
                (candidate is null || attempt.HasPriorityOver(candidateAttempt)))
            {
                candidate = target;
                candidateAttempt = attempt;
            }
        }

        if (candidate is { } older)
        {
            window.LastOlderBatch = now;
            await CheckTargetIfDueAsync(window, older, startupTarget, now, OlderEvidenceRecheckInterval, ct);
        }
    }

    private async Task CheckTargetIfDueAsync(
        FreshnessWindow window, DateOnly target, DateOnly? startupTarget, DateTimeOffset now,
        TimeSpan recheckInterval, CancellationToken ct)
    {
        var attempt = window.Attempts.GetValueOrDefault(target);
        if (!attempt.IsDue(now, recheckInterval))
        {
            return;
        }

        var kind = window.Kind;
        var trigger = !attempt.HasSucceeded && target <= startupTarget
            ? ReportTriggerSource.StartupCatchUp
            : kind == ReportJobKind.Daily ? ReportTriggerSource.ScheduledDaily : ReportTriggerSource.ScheduledWeekly;
        try
        {
            ct.ThrowIfCancellationRequested();
            var to = kind == ReportJobKind.Daily ? target : target.AddDays(6);
            ReportEvidenceStamp? existingEvidence;
            bool exists;
            bool summaryRetryDue;
            if (kind == ReportJobKind.Daily)
            {
                var latest = await _reports.GetLatestAsync(target, ct);
                exists = latest is not null;
                existingEvidence = latest is null ? null : ReportEvidenceStamp.FromDailyStats(latest.StatsJson);
                summaryRetryDue = latest is not null && _runner.CanRetrySummary(latest, now);
            }
            else
            {
                var latest = await _weeklyReports!.GetLatestAsync(target, ct);
                exists = latest is not null;
                existingEvidence = latest is null ? null : WeeklyReportUseCase.ToRangeReport(latest)?.Evidence;
                summaryRetryDue = latest is not null && _weeklyReports.CanRetrySummary(latest, now);
            }

            // 已降级但模型已恢复：无需重读全量快照，直接入队补摘要。
            if (summaryRetryDue)
            {
                await EnqueueAutomaticAsync(target, trigger, kind, ct);
            }
            else
            {
                var snapshot = await _events.ReadReportSnapshotAsync(target, to, ct);
                var evidence = ReportEvidenceStamp.From(snapshot, to, DateOnly.FromDateTime(now.DateTime));
                if (exists ? existingEvidence != evidence : snapshot.Events.Count != 0)
                {
                    await EnqueueAutomaticAsync(target, trigger, kind, ct);
                }
            }

            window.Attempts[target] = new CheckAttempt(now, HasSucceeded: true, RetryDelay: TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var retryDelay = attempt.RetryDelay == TimeSpan.Zero ? TimeSpan.FromMinutes(1)
                : TimeSpan.FromTicks(Math.Min(attempt.RetryDelay.Ticks * 2, MaxEvidenceRetryDelay.Ticks));
            window.Attempts[target] = new CheckAttempt(now, attempt.HasSucceeded, retryDelay);
            _logger.LogWarning(
                "{Kind} report evidence check for {Date} failed with {ExceptionType}; retry in {RetryDelay}.",
                kind, target, ex.GetType().Name, retryDelay);
        }
    }

    private sealed class FreshnessWindow(ReportJobKind kind, DateTimeOffset startedAt)
    {
        public ReportJobKind Kind { get; } = kind;
        public Dictionary<DateOnly, CheckAttempt> Attempts { get; } = [];
        public DateOnly? Oldest { get; set; }
        public DateOnly? Newest { get; set; }
        public DateTimeOffset LastOlderBatch { get; set; } = startedAt;
        public bool OlderBatchIsDue(DateTimeOffset now) =>
            now < LastOlderBatch || now - LastOlderBatch >= TimeSpan.FromMinutes(1);
    }

    private readonly record struct CheckAttempt(DateTimeOffset At, bool HasSucceeded, TimeSpan RetryDelay)
    {
        public bool IsDue(DateTimeOffset now, TimeSpan recheckInterval) =>
            At == default || now < At || now - At >= (RetryDelay == TimeSpan.Zero ? recheckInterval : RetryDelay);

        public bool HasPriorityOver(CheckAttempt other) =>
            (RetryDelay != TimeSpan.Zero) == (other.RetryDelay != TimeSpan.Zero) ? At < other.At : RetryDelay != TimeSpan.Zero;
    }

    private async Task EnqueueAutomaticAsync(
        DateOnly target,
        ReportTriggerSource triggerSource,
        ReportJobKind kind,
        CancellationToken ct)
    {
        // 让生成器重新核对实际证据；普通请求由队列去重，无需强制生成。
        var enqueued = await _queue.EnqueueAsync(new ReportJobRequest(target, triggerSource, ForceOverwrite: false, kind), ct);
        _logger.LogInformation(
            "Queued {TriggerSource} {Kind} report for {Date} (job={JobId}, deduplicated={Deduplicated}).",
            triggerSource,
            kind,
            target,
            enqueued.JobId,
            enqueued.DeduplicatedExistingPendingJob);
    }

    private void Raise(ReportJob job, string message) =>
        ProgressChanged?.Invoke(this, new ReportProgress(job.Id, job.TargetDate, job.Status, message));
}
