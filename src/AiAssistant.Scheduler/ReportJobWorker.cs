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

/// <summary>
/// Single-consumer persistent report worker. Manual, startup and scheduled triggers all enter the same
/// idempotent report_jobs queue (ADR-0010). The daily schedule targets the current local date (ADR-0012),
/// while every check also completes the previous local date so evening activity is appended as a new
/// version. A report is created only when the target date has activity.
/// </summary>
public sealed class ReportJobWorker : IAsyncDisposable, IReportProgressSource
{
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
    private DateOnly? _lastScheduledDate;
    private DateOnly? _lastWeeklyDate;
    private bool _started;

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

    public async Task StartAsync(CancellationToken ct)
    {
        if (_started)
        {
            return;
        }

        _started = true;
        if (_options.EnableStartupCatchUp)
        {
            try
            {
                await EvaluateStartupCatchUpAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(
                    "Startup daily-report check failed with {ExceptionType}; the scheduled check will retry.",
                    ex.GetType().Name);
            }

            try
            {
                await EvaluateWeeklyCatchUpAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(
                    "Startup weekly-report check failed with {ExceptionType}; the scheduled check will retry.",
                    ex.GetType().Name);
            }
        }

        _workerTask = Task.Run(() => RunAsync(_shutdown.Token), CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync();
        if (_workerTask is not null)
        {
            try
            {
                await _workerTask;
            }
            catch (OperationCanceledException ex)
            {
                // Expected shutdown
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
                await EvaluateScheduledIfDueAsync(ct);
                await EvaluateWeeklyIfDueAsync(ct);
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

                Raise(job, ReportProgressStage.Collecting, "任务已开始", 5);
                var outcome = await _runner.GenerateAsync(
                    new ReportJobRequest(job.TargetDate, job.TriggerSource, job.ForceOverwrite),
                    ct,
                    new InlineProgress(update => Raise(
                        job,
                        MapStage(update.Stage),
                        update.Message,
                        update.Percent)));

                if (outcome.FailureReason is not null)
                {
                    job.RecordFailure(outcome.FailureReason, _clock.UtcNow);
                    await _queue.UpdateAsync(job, ct);
                    Raise(job, ReportProgressStage.Failed, "日报生成失败", error: outcome.FailureReason);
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
                Raise(
                    job,
                    outcome.SkippedExisting ? ReportProgressStage.Skipped : ReportProgressStage.Completed,
                    outcome.SkippedExisting ? "已存在日报，跳过重复生成" : "日报已生成",
                    100);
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
            Raise(job, ReportProgressStage.Failed, "周报生成失败", error: job.LastError);
            return;
        }

        Raise(job, ReportProgressStage.Summarizing, "正在生成周报", 20);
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
            Raise(
                job,
                created ? ReportProgressStage.Completed : ReportProgressStage.Skipped,
                created ? $"周报 v{report.Version} 已生成" : "已存在周报，跳过重复生成",
                100);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            job.RecordFailure(ex.Message, _clock.UtcNow);
            await _queue.UpdateAsync(job, ct);
            Raise(job, ReportProgressStage.Failed, "周报生成失败", error: ex.Message);
        }
    }

    private async Task EvaluateStartupCatchUpAsync(CancellationToken ct)
    {
        var settings = _scheduleSettings.Load();
        if (!settings.Enabled)
        {
            return;
        }

        var now = _clock.Now();
        // 前一个本地日期：补齐关机/休眠期间错过的日报，并把生成时刻之后的晚间活动追加为版本。
        await EvaluateDateAsync(now.LocalDate.AddDays(-1), ReportTriggerSource.StartupCatchUp, ct);

        // 当天已过生成时刻：补生成错过的当天日报；未到点前保持空窗，等定时触发。
        if (IsAtOrAfter(now.ToCapturedLocalTime(), settings.DailyLocalTime))
        {
            await EvaluateDateAsync(now.LocalDate, ReportTriggerSource.StartupCatchUp, ct);
        }
    }

    private async Task EvaluateScheduledIfDueAsync(CancellationToken ct)
    {
        var settings = _scheduleSettings.Load();
        if (!settings.Enabled)
        {
            return;
        }

        var now = _clock.Now();
        if (!IsAtOrAfter(now.ToCapturedLocalTime(), settings.DailyLocalTime) ||
            _lastScheduledDate == now.LocalDate)
        {
            return;
        }

        // 先补前一天的晚间活动版本，再生成当天的日报快照。
        await EvaluateDateAsync(now.LocalDate.AddDays(-1), ReportTriggerSource.ScheduledDaily, ct);
        await EvaluateDateAsync(now.LocalDate, ReportTriggerSource.ScheduledDaily, ct);
        // Mark only after a successful check: a transient storage failure must retry on the next tick.
        _lastScheduledDate = now.LocalDate;
    }

    private static bool IsAtOrAfter(DateTimeOffset capturedLocalNow, TimeOnly localTime) =>
        TimeOnly.FromDateTime(capturedLocalNow.DateTime) >= localTime;

    /// <summary>
    /// Startup compensation for weekly reports (ADR-0012): finds the most recent scheduled occurrence
    /// and, if the week containing that day has no report yet, enqueues one. A Friday-evening run
    /// therefore summarises the current week; a run before the weekly time catches up the previous week.
    /// </summary>
    private async Task EvaluateWeeklyCatchUpAsync(CancellationToken ct)
    {
        if (_weeklyReports is null)
        {
            return;
        }

        var settings = _scheduleSettings.Load();
        if (!settings.WeeklyEnabled)
        {
            return;
        }

        var now = _clock.Now();
        var localTime = TimeOnly.FromDateTime(now.ToCapturedLocalTime().DateTime);
        var daysSince = ((int)now.LocalDate.DayOfWeek - (int)settings.WeeklyDay + 7) % 7;
        var lastDueDate = now.LocalDate.AddDays(-daysSince);
        if (daysSince == 0 && localTime < settings.WeeklyLocalTime)
        {
            // 今天就是触发日但还没到点：最近一次是上周。
            lastDueDate = lastDueDate.AddDays(-7);
        }

        // 触发日当天生成的是"触发日所在的那一周"（周一至周日）。
        var weekStart = RangeReportUseCase.WeekContaining(lastDueDate).From;
        if (await _weeklyReports.ListVersionsAsync(weekStart, ct) is { Count: > 0 })
        {
            if (lastDueDate == now.LocalDate)
            {
                // 本周已有版本：定时触发没有可做的事，标记今天已处理。
                _lastWeeklyDate = now.LocalDate;
            }

            return;
        }

        var weekEnd = weekStart.AddDays(6);
        if (!await HasRangeActivityAsync(weekStart, weekEnd, ct))
        {
            _logger.LogInformation(
                "Skipping weekly catch-up for {From}..{To}: no activity records.",
                weekStart,
                weekEnd);
            return;
        }

        if (await HasActiveJobAsync(weekStart, forceOverwrite: false, ReportJobKind.Weekly, ct))
        {
            if (lastDueDate == now.LocalDate)
            {
                _lastWeeklyDate = now.LocalDate;
            }

            return;
        }

        var enqueued = await _queue.EnqueueAsync(
            new ReportJobRequest(weekStart, ReportTriggerSource.StartupCatchUp, ForceOverwrite: false, ReportJobKind.Weekly),
            ct);
        if (lastDueDate == now.LocalDate)
        {
            // 当天的启动补偿已经覆盖了定时触发，避免 Worker 循环再排一个必然跳过的任务。
            _lastWeeklyDate = now.LocalDate;
        }

        _logger.LogInformation(
            "Queued weekly catch-up for week {WeekStart} (job={JobId}, deduplicated={Deduplicated}).",
            weekStart,
            enqueued.JobId,
            enqueued.DeduplicatedExistingPendingJob);
    }

    private async Task EvaluateWeeklyIfDueAsync(CancellationToken ct)
    {
        if (_weeklyReports is null)
        {
            return;
        }

        var settings = _scheduleSettings.Load();
        if (!settings.WeeklyEnabled)
        {
            return;
        }

        var now = _clock.Now();
        if (now.LocalDate.DayOfWeek != settings.WeeklyDay)
        {
            return;
        }

        var localTime = TimeOnly.FromDateTime(now.ToCapturedLocalTime().DateTime);
        if (localTime < settings.WeeklyLocalTime || _lastWeeklyDate == now.LocalDate)
        {
            return;
        }

        try
        {
            // 周报和日报走同一条队列：重试次数、退避与失败记录都由 report_jobs 负责。
            // 周五（或用户配置的触发日）到点生成的是本周周报。
            var weekStart = RangeReportUseCase.WeekContaining(now.LocalDate).From;
            var weekEnd = weekStart.AddDays(6);
            if (!await HasRangeActivityAsync(weekStart, weekEnd, ct))
            {
                // 触发时本周还没有活动：不生成空周报，本日不再重试。
                _lastWeeklyDate = now.LocalDate;
                _logger.LogInformation(
                    "Skipping scheduled weekly report for {From}..{To}: no activity records.",
                    weekStart,
                    weekEnd);
                return;
            }

            if (await HasActiveJobAsync(weekStart, forceOverwrite: false, ReportJobKind.Weekly, ct))
            {
                // 今天已经有排队中的周报任务，交给它完成即可。
                _lastWeeklyDate = now.LocalDate;
                return;
            }

            var enqueued = await _queue.EnqueueAsync(
                new ReportJobRequest(
                    weekStart,
                    ReportTriggerSource.ScheduledWeekly,
                    ForceOverwrite: false,
                    ReportJobKind.Weekly),
                ct);
            _lastWeeklyDate = now.LocalDate;
            _logger.LogInformation(
                "Queued scheduled weekly report for week {WeekStart} (job={JobId}, deduplicated={Deduplicated}).",
                weekStart,
                enqueued.JobId,
                enqueued.DeduplicatedExistingPendingJob);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Keep the day unmarked so the next tick retries, mirroring the daily path.
            _logger.LogWarning("Scheduled weekly report failed with {ExceptionType}.", ex.GetType().Name);
        }
    }

    private async Task EvaluateDateAsync(
        DateOnly targetDate,
        ReportTriggerSource triggerSource,
        CancellationToken ct)
    {
        var latest = await _reports.GetLatestAsync(targetDate, ct);
        var forceOverwrite = false;
        if (latest is null)
        {
            if (!await HasActivityAsync(targetDate, fromUtc: null, ct))
            {
                _logger.LogInformation(
                    "Skipping {TriggerSource} daily report for {Date}: no activity records.",
                    triggerSource,
                    targetDate);
                return;
            }
        }
        else
        {
            // The latest version was persisted at GeneratedAtUtc; activity captured afterwards
            // is not in it and requires an appended version.
            var boundary = latest.GeneratedAtUtc.AddTicks(1);
            if (!await HasActivityAsync(targetDate, boundary, ct))
            {
                return;
            }

            forceOverwrite = true;
        }

        if (await HasActiveJobAsync(targetDate, forceOverwrite, ReportJobKind.Daily, ct))
        {
            return;
        }

        var enqueued = await _queue.EnqueueAsync(
            new ReportJobRequest(targetDate, triggerSource, forceOverwrite),
            ct);
        _logger.LogInformation(
            "Queued {TriggerSource} daily report for {Date} (job={JobId}, force={ForceOverwrite}, deduplicated={Deduplicated}).",
            triggerSource,
            targetDate,
            enqueued.JobId,
            forceOverwrite,
            enqueued.DeduplicatedExistingPendingJob);
    }

    private async Task<bool> HasActivityAsync(DateOnly targetDate, DateTimeOffset? fromUtc, CancellationToken ct)
    {
        await foreach (var _ in _events.QueryAsync(
                           new EventQuery(LocalDate: targetDate, FromUtc: fromUtc, Limit: 1),
                           ct))
        {
            return true;
        }

        return false;
    }

    private async Task<bool> HasRangeActivityAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        await foreach (var _ in _events.QueryAsync(
                           new EventQuery(FromLocalDate: from, ToLocalDate: to, Limit: 1),
                           ct))
        {
            return true;
        }

        return false;
    }

    private async Task<bool> HasActiveJobAsync(
        DateOnly targetDate,
        bool forceOverwrite,
        ReportJobKind kind,
        CancellationToken ct)
    {
        var jobs = await _queue.ListRecentJobsAsync(200, ct);
        return jobs.Any(job =>
            job.Kind == kind &&
            job.TargetDate == targetDate &&
            job.Status is ReportJobStatus.Pending or ReportJobStatus.Running &&
            (job.ForceOverwrite || !forceOverwrite));
    }

    private void Raise(
        ReportJob job,
        ReportProgressStage stage,
        string message,
        int? percent = null,
        string? error = null) =>
        ProgressChanged?.Invoke(
            this,
            new ReportProgress(
                job.Id,
                job.TargetDate,
                job.Kind,
                job.TriggerSource,
                job.Status,
                stage,
                message,
                percent,
                error));

    private static ReportProgressStage MapStage(ReportGenerationStage stage) => stage switch
    {
        ReportGenerationStage.Collecting => ReportProgressStage.Collecting,
        ReportGenerationStage.Summarizing => ReportProgressStage.Summarizing,
        ReportGenerationStage.Persisting => ReportProgressStage.Persisting,
        _ => ReportProgressStage.Summarizing
    };

    /// <summary>Invokes the callback inline on the worker thread; <see cref="Progress{T}"/> would post asynchronously.</summary>
    private sealed class InlineProgress(Action<ReportGenerationProgress> report) : IProgress<ReportGenerationProgress>
    {
        public void Report(ReportGenerationProgress value) => report(value);
    }
}
