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
/// 手动、启动补查和定时触发共用单消费者持久化队列。自动校验仅覆盖上一日和最近到期的已结束周。
/// </summary>
public sealed class ReportJobWorker : IAsyncDisposable
{
    private static readonly TimeSpan EvidenceRecheckInterval = TimeSpan.FromMinutes(5);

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
    private (DateOnly Target, DateTimeOffset At)? _lastDailyCheck;
    private (DateOnly Target, DateTimeOffset At)? _lastWeeklyCheck;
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
                await EvaluateDailyIfDueAsync(ReportTriggerSource.StartupCatchUp, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(
                    "Startup daily-report check failed with {ExceptionType}; the scheduled check will retry.",
                    ex.GetType().Name);
            }

            try
            {
                await EvaluateWeeklyIfDueAsync(ReportTriggerSource.StartupCatchUp, ct);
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
                await EvaluateDailyIfDueAsync(ReportTriggerSource.ScheduledDaily, ct);
                await EvaluateWeeklyIfDueAsync(ReportTriggerSource.ScheduledWeekly, ct);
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

    private async Task EvaluateDailyIfDueAsync(ReportTriggerSource triggerSource, CancellationToken ct)
    {
        var settings = _scheduleSettings.Load();
        if (!settings.Enabled)
        {
            return;
        }

        var now = _clock.LocalNow;
        var today = DateOnly.FromDateTime(now.DateTime);
        var target = today.AddDays(-1);
        if (triggerSource != ReportTriggerSource.StartupCatchUp &&
            _lastDailyCheck?.Target != target && TimeOnly.FromDateTime(now.DateTime) < settings.DailyLocalTime)
        {
            return;
        }

        if (WasRecentlyChecked(_lastDailyCheck, target, now))
        {
            return;
        }

        _lastDailyCheck = (target, now);
        var latest = await _reports.GetLatestAsync(target, ct);
        var snapshot = await _events.ReadReportSnapshotAsync(target, target, ct);
        var evidence = ReportEvidenceStamp.From(snapshot, target, today);
        if (latest is null ? snapshot.Events.Count == 0 : ReportEvidenceStamp.FromDailyStats(latest.StatsJson) == evidence)
        {
            return;
        }

        await EnqueueAutomaticAsync(target, triggerSource, ReportJobKind.Daily, ct);
    }

    private async Task EvaluateWeeklyIfDueAsync(ReportTriggerSource triggerSource, CancellationToken ct)
    {
        var settings = _scheduleSettings.Load();
        if (_weeklyReports is null || !settings.WeeklyEnabled)
        {
            return;
        }

        var now = _clock.LocalNow;
        var today = DateOnly.FromDateTime(now.DateTime);
        // 周日尚未闭周，周日配置统一顺延到周一零点。
        var dueDay = settings.WeeklyDay == DayOfWeek.Sunday ? DayOfWeek.Monday : settings.WeeklyDay;
        var dueTime = settings.WeeklyDay == DayOfWeek.Sunday ? TimeOnly.MinValue : settings.WeeklyLocalTime;
        var daysSince = ((int)today.DayOfWeek - (int)dueDay + 7) % 7;
        var lastDueDate = today.AddDays(-daysSince);
        if (daysSince == 0 && TimeOnly.FromDateTime(now.DateTime) < dueTime)
        {
            lastDueDate = lastDueDate.AddDays(-7);
        }

        if (!_options.EnableStartupCatchUp && _lastWeeklyCheck is null && lastDueDate != today)
        {
            return;
        }

        var from = RangeReportUseCase.WeekContaining(lastDueDate).From.AddDays(-7);
        if (WasRecentlyChecked(_lastWeeklyCheck, from, now))
        {
            return;
        }

        _lastWeeklyCheck = (from, now);
        var to = from.AddDays(6);
        var latest = await _weeklyReports.GetLatestAsync(from, ct);
        var snapshot = await _events.ReadReportSnapshotAsync(from, to, ct);
        var evidence = ReportEvidenceStamp.From(snapshot, to, today);
        if (latest is null ? snapshot.Events.Count == 0 : WeeklyReportUseCase.ToRangeReport(latest)?.Evidence == evidence)
        {
            return;
        }

        await EnqueueAutomaticAsync(from, triggerSource, ReportJobKind.Weekly, ct);
    }

    private static bool WasRecentlyChecked(
        (DateOnly Target, DateTimeOffset At)? lastCheck,
        DateOnly target,
        DateTimeOffset now) =>
        lastCheck is { } previous && previous.Target == target &&
        now >= previous.At && now - previous.At < EvidenceRecheckInterval;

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
