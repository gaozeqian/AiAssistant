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

    /// <summary>迟到数据合并窗口：证据需稳定这么久才生成新版本，避免同一天版本抖动。</summary>
    private static readonly TimeSpan EvidenceQuietPeriod = TimeSpan.FromMinutes(4);

    /// <summary>
    /// 上一个版本超过这么久，才允许「首次观察即生成」。版本还新鲜时必须等静默期，
    /// 否则持续流入的迟到数据会每 5 分钟长出一个版本。
    /// </summary>
    private static readonly TimeSpan StaleVersionThreshold = TimeSpan.FromHours(1);

    /// <summary>入队后这么久报告仍未落地（生成失败）才允许再次入队，避免失败重试把队列打满。</summary>
    private static readonly TimeSpan EvidenceRetryAfterEnqueue = TimeSpan.FromMinutes(30);

    /// <summary>退出时等待在途生成的上限；超时后放弃等待，任务由下次启动的恢复流程复位。</summary>
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);

    /// <summary>队列空闲时的轮询上限。起始值是 PollInterval，逐次翻倍到这里。</summary>
    private static readonly TimeSpan MaxIdlePollInterval = TimeSpan.FromSeconds(10);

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
    private TimeSpan _idleInterval;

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
        _idleInterval = options.PollInterval;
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
        var running = new[] { _workerTask, _freshnessTask }.OfType<Task>().ToArray();
        if (running.Length > 0)
        {
            try
            {
                // Cancellation is cooperative: a model call that ignores the token must not hold the
                // whole shutdown hostage. The job stays Running and is recovered on next start.
                await Task.WhenAll(running).WaitAsync(ShutdownTimeout);
            }
            catch (OperationCanceledException ex)
            {
                AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace("Scheduler.ReportJobWorker.DisposeAsync", ex);
            }
            catch (TimeoutException ex)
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
            // Declared outside the try so the catch can put a claimed-but-failed job back into a
            // retryable state. Leaving it in Running wedges that date forever: ClaimNextPendingAsync
            // only takes status 0, and EnqueueAsync deduplicates on status IN (0,1), so every later
            // request for the same date is treated as "already queued".
            ReportJob? job = null;
            try
            {
                job = await _queue.ClaimNextPendingAsync(ct);
                if (job is null)
                {
                    await WaitForWorkAsync(ct);
                    continue;
                }

                _idleInterval = _options.PollInterval;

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
                await RecoverFromIterationFailureAsync(job, ex);
                await Task.Delay(_options.PollInterval, ct);
            }
        }
    }

    /// <summary>
    /// Waits for the next wake-up, doubling the interval each empty round up to
    /// <see cref="MaxIdlePollInterval"/>. Combined with the queue's wake-up signal this removes the
    /// "open one encrypted connection per second while idle" cost without changing the port contract:
    /// stores that do not implement <see cref="IReportJobQueueWakeup"/> keep working via timed polling.
    /// </summary>
    private async Task WaitForWorkAsync(CancellationToken ct)
    {
        var wait = _idleInterval;
        _idleInterval = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, MaxIdlePollInterval.Ticks));

        if (_queue is IReportJobQueueWakeup wakeup)
        {
            await wakeup.WaitForWorkAsync(wait, ct);
            return;
        }

        await Task.Delay(wait, ct);
    }

    /// <summary>
    /// Puts a job that was already claimed back into a retryable state. A failure to persist the
    /// failure is logged rather than thrown: the job then stays Running and the next start's
    /// RecoverInterruptedJobsAsync resets it.
    /// </summary>
    private async Task RecoverFromIterationFailureAsync(ReportJob? job, Exception cause)
    {
        if (job is null || job.Status != ReportJobStatus.Running)
        {
            return;
        }

        job.RecordFailure($"worker iteration failed ({cause.GetType().Name})", _clock.UtcNow);
        try
        {
            // Independent short budget: the worker token may already be cancelled or the store busy.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _queue.UpdateAsync(job, timeout.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "Failed to persist failure state for report job {JobId} ({ExceptionType}).",
                job.Id,
                ex.GetType().Name);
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
                        var count = _options.EnableStartupCatchUp
                            ? WeeklyLookbackWeeks
                            : Math.Clamp(1 + (due.DayNumber - startDate.DayNumber) / 7, 1, WeeklyLookbackWeeks);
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

            foreach (var expired in window.States.Keys.Where(target => target < oldest || target > newest).ToArray())
            {
                window.States.Remove(expired);
            }

            foreach (var expired in window.Pending.Keys.Where(target => target < oldest || target > newest).ToArray())
            {
                window.Pending.Remove(expired);
            }

            (window.Oldest, window.Newest) = (oldest, newest);
        }

        // 只有最新目标需要合并迟到数据；较早周期按小时轮转，直接生成即可。
        await CheckTargetIfDueAsync(window, newest, startupTarget, now, EvidenceRecheckInterval, coalesce: true, ct);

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
            await CheckTargetIfDueAsync(window, older, startupTarget, now, OlderEvidenceRecheckInterval, coalesce: false, ct);
        }
    }

    private async Task CheckTargetIfDueAsync(
        FreshnessWindow window, DateOnly target, DateOnly? startupTarget, DateTimeOffset now,
        TimeSpan recheckInterval, bool coalesce, CancellationToken ct)
    {
        var attempt = window.Attempts.GetValueOrDefault(target);
        if (!attempt.IsDue(now, recheckInterval))
        {
            return;
        }

        var kind = window.Kind;
        var to = kind == ReportJobKind.Daily ? target : target.AddDays(6);
        try
        {
            ct.ThrowIfCancellationRequested();
            ReportEvidenceStamp? existingEvidence;
            bool exists;
            bool summaryRetryDue;
            DateTimeOffset? latestGeneratedAt;
            if (kind == ReportJobKind.Daily)
            {
                var latest = await _reports.GetLatestAsync(target, ct);
                exists = latest is not null;
                existingEvidence = latest is null ? null : ReportEvidenceStamp.FromDailyStats(latest.StatsJson);
                summaryRetryDue = latest is not null && _runner.CanRetrySummary(latest, now);
                latestGeneratedAt = latest?.GeneratedAtUtc;
            }
            else
            {
                var latest = await _weeklyReports!.GetLatestAsync(target, ct);
                exists = latest is not null;
                existingEvidence = latest is null ? null : WeeklyReportUseCase.ToRangeReport(latest)?.Evidence;
                summaryRetryDue = latest is not null && _weeklyReports.CanRetrySummary(latest, now);
                latestGeneratedAt = latest?.GeneratedAtUtc;
            }

            // 启动补查只针对「启动时待处理的那一个周期」的首次检查；较早周期的轮转与后续补查都算定时检查。
            var trigger = startupTarget is { } startup && target == startup && !attempt.Verified
                ? ReportTriggerSource.StartupCatchUp
                : kind == ReportJobKind.Daily ? ReportTriggerSource.ScheduledDaily : ReportTriggerSource.ScheduledWeekly;

            // 已降级但模型已恢复：无需重读全量快照，直接入队补摘要。
            if (summaryRetryDue)
            {
                await EnqueueAutomaticAsync(target, trigger, kind, ct);
                window.States[target] = new TargetState(null, now, Enqueued: true);
                window.Attempts[target] = new CheckAttempt(now, Verified: true, TimeSpan.Zero);
                return;
            }

            // 廉价探针：行数、最大 rowid、最新时间都没变时，证据指纹不可能变化，跳过全量读取与哈希。
            // 正在合并迟到数据时必须继续检查，否则静默期永远无法确认。
            var token = await _events.ReadChangeTokenAsync(target, to, ct);
            if (exists && token is not null && window.States.TryGetValue(target, out var state) && state.Token == token &&
                !window.Pending.ContainsKey(target) &&
                (!state.Enqueued || now - state.At < EvidenceRetryAfterEnqueue))
            {
                window.Attempts[target] = new CheckAttempt(now, Verified: true, TimeSpan.Zero);
                return;
            }

            var snapshot = await _events.ReadReportSnapshotAsync(target, to, ct);
            if (snapshot.Events.Count == 0)
            {
                // 没有证据可写：既不生成空报告，也不在下一轮重复入队。
                _logger.LogInformation(
                    "{Kind} report for {Date} has no evidence left; skipping generation (existing version: {HasExisting}).",
                    kind, target, exists);
                window.States[target] = new TargetState(token, now, Enqueued: false);
                window.Pending.Remove(target);
                window.Attempts[target] = new CheckAttempt(now, Verified: true, TimeSpan.Zero);
                return;
            }

            var evidence = ReportEvidenceStamp.From(snapshot, to, DateOnly.FromDateTime(now.DateTime));
            if (exists && existingEvidence == evidence)
            {
                window.States[target] = new TargetState(token, now, Enqueued: false);
                window.Pending.Remove(target);
                window.Attempts[target] = new CheckAttempt(now, Verified: true, TimeSpan.Zero);
                return;
            }

            if (exists && coalesce && token is not null)
            {
                // 版本已经过期（例如隔夜启动补查）时立即生成；版本还新鲜时必须等证据稳定一个静默期，
                // 否则持续流入的迟到数据会每 5 分钟长出一个新版本。
                var stale = latestGeneratedAt is { } generatedAt && now - generatedAt >= StaleVersionThreshold;
                var stableSince = window.Pending.TryGetValue(target, out var pending) && pending.Token == token
                    ? pending.Since
                    : (DateTimeOffset?)null;
                if (!stale && (stableSince is null || now - stableSince.Value < EvidenceQuietPeriod))
                {
                    window.Pending[target] = new PendingChange(token, stableSince ?? now);
                    window.Attempts[target] = new CheckAttempt(now, Verified: true, TimeSpan.Zero);
                    return;
                }

                window.Pending.Remove(target);
            }

            await EnqueueAutomaticAsync(target, trigger, kind, ct);
            window.States[target] = new TargetState(token, now, Enqueued: true);
            window.Attempts[target] = new CheckAttempt(now, Verified: true, TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var retryDelay = attempt.RetryDelay == TimeSpan.Zero ? TimeSpan.FromMinutes(1)
                : TimeSpan.FromTicks(Math.Min(attempt.RetryDelay.Ticks * 2, MaxEvidenceRetryDelay.Ticks));
            window.Attempts[target] = new CheckAttempt(now, attempt.Verified, retryDelay);
            _logger.LogWarning(
                "{Kind} report evidence check for {Date} failed with {ExceptionType}; retry in {RetryDelay}.",
                kind, target, ex.GetType().Name, retryDelay);
        }
    }

    private sealed class FreshnessWindow(ReportJobKind kind, DateTimeOffset startedAt)
    {
        public ReportJobKind Kind { get; } = kind;
        public Dictionary<DateOnly, CheckAttempt> Attempts { get; } = [];
        public Dictionary<DateOnly, TargetState> States { get; } = [];
        public Dictionary<DateOnly, PendingChange> Pending { get; } = [];
        public DateOnly? Oldest { get; set; }
        public DateOnly? Newest { get; set; }
        public DateTimeOffset LastOlderBatch { get; set; } = startedAt;
        public bool OlderBatchIsDue(DateTimeOffset now) =>
            now < LastOlderBatch || now - LastOlderBatch >= TimeSpan.FromMinutes(1);
    }

    private sealed record TargetState(EventChangeToken? Token, DateTimeOffset At, bool Enqueued);

    private sealed record PendingChange(EventChangeToken Token, DateTimeOffset Since);

    private readonly record struct CheckAttempt(DateTimeOffset At, bool Verified, TimeSpan RetryDelay)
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

    /// <summary>
    /// Progress notifications are advisory: a UI subscriber that throws (window already closed,
    /// dispatcher shut down) must not abort the job and leave it Running.
    /// </summary>
    private void Raise(ReportJob job, string message)
    {
        var handlers = ProgressChanged;
        if (handlers is null)
        {
            return;
        }

        try
        {
            handlers.Invoke(this, new ReportProgress(job.Id, job.TargetDate, job.Status, message));
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Report progress observer failed ({ExceptionType}).", ex.GetType().Name);
        }
    }
}
