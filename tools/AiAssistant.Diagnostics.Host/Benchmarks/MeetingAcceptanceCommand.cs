using System.Globalization;
using System.Text;
using System.Text.Json;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Summarization;

namespace AiAssistant.Diagnostics.Host.Benchmarks;

/// <summary>
/// Runs the real meeting review service over a controlled sample manifest. Meetings carry real
/// transcript text (for example AMI corpus utterances) but a synthetic window wrapper, so this
/// measures detection + model summarization, not live capture accuracy.
/// </summary>
internal static class MeetingAcceptanceCommand
{
    private static readonly JsonSerializerOptions SampleJsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions OutputJsonOptions = new() { WriteIndented = true };

    private const int RequiredMeetingSummaries = 8;
    private const int MaxFalsePositives = 1;

    public static async Task<int> RunAsync(
        string samplesPath,
        string outputPath,
        IModelGateway model,
        CancellationToken ct)
    {
        var samples = LoadSamples(samplesPath);
        var results = new List<AcceptanceResult>();
        foreach (var sample in samples.Meetings)
        {
            ct.ThrowIfCancellationRequested();
            var repository = new SampleEventRepository(BuildMeetingEvents(sample));
            var service = new MeetingReviewService(
                repository,
                model,
                new AiAssistant.Processing.SensitiveDataRedactor(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<MeetingReviewService>.Instance);
            var meetings = await service.ListMeetingsAsync(sample.Date, ct);
            if (meetings.Count != 1)
            {
                results.Add(new AcceptanceResult(
                    sample.Id,
                    IsMeeting: true,
                    Detected: meetings.Count,
                    SummaryPoints: 0,
                    EvidenceLinks: 0,
                    Passed: false,
                    $"expected 1 slice, got {meetings.Count}"));
                continue;
            }

            var slice = meetings[0];
            var summary = await service.SummarizeAsync(slice, ct);
            var points = summary.Points.Count;
            var evidenceLinks = summary.Points.Sum(point => point.Evidence.Count);
            var samplePassed = !summary.Degraded &&
                         points is >= 3 and <= 5 &&
                         summary.Points.All(point => point.Evidence.Count > 0);
            results.Add(new AcceptanceResult(
                sample.Id,
                IsMeeting: true,
                Detected: 1,
                SummaryPoints: points,
                EvidenceLinks: evidenceLinks,
                Passed: samplePassed,
                samplePassed
                    ? $"{slice.Duration.TotalMinutes:0} min, {slice.Transcripts.Count} transcripts"
                    : summary.Degraded
                        ? $"degraded: {summary.DegradedReason}"
                        : $"points={points}"));
        }

        foreach (var sample in samples.NonMeetings)
        {
            ct.ThrowIfCancellationRequested();
            var repository = new SampleEventRepository(BuildNonMeetingEvents(sample));
            var service = new MeetingReviewService(
                repository,
                model,
                new AiAssistant.Processing.SensitiveDataRedactor(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<MeetingReviewService>.Instance);
            var meetings = await service.ListMeetingsAsync(sample.Date, ct);
            results.Add(new AcceptanceResult(
                sample.Id,
                IsMeeting: false,
                Detected: meetings.Count,
                SummaryPoints: 0,
                EvidenceLinks: 0,
                Passed: meetings.Count == 0,
                meetings.Count == 0 ? "no meeting" : $"false positive: {meetings[0].Title}"));
        }

        var meetingResults = results.Where(result => result.IsMeeting).ToArray();
        var nonMeetingResults = results.Where(result => !result.IsMeeting).ToArray();
        var meetingSummaries = meetingResults.Count(result => result.Passed);
        var falsePositives = nonMeetingResults.Count(result => !result.Passed);
        var passed = meetingSummaries >= RequiredMeetingSummaries && falsePositives <= MaxFalsePositives;

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        await File.WriteAllTextAsync(outputPath, BuildMarkdown(model, results, passed), ct);
        var jsonPath = Path.ChangeExtension(outputPath, ".json");
        await File.WriteAllTextAsync(
            jsonPath,
            JsonSerializer.Serialize(
                new
                {
                    generatedAtUtc = DateTimeOffset.UtcNow,
                    model = model.ChatModelId,
                    meetingSampleCount = meetingResults.Length,
                    meetingSummaries,
                    nonMeetingSampleCount = nonMeetingResults.Length,
                    falsePositives,
                    passed,
                    results
                },
                OutputJsonOptions),
            ct);

        Console.WriteLine(
            $"meeting-acceptance: meetings={meetingSummaries}/{meetingResults.Length} falsePositives={falsePositives}/{nonMeetingResults.Length} passed={passed}");
        Console.WriteLine(outputPath);
        return passed ? 0 : 1;
    }

    private static string BuildMarkdown(
        IModelGateway model,
        IReadOnlyList<AcceptanceResult> results,
        bool passed)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# 会议薄切片受控样本验收");
        builder.AppendLine();
        builder.AppendLine(CultureInfo.InvariantCulture, $"- 生成时间（UTC）：{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"- 模型：`{model.ChatModelId}`");
        builder.AppendLine("- 会议样本：公开 AMI Meeting Corpus 转录（CC BY 4.0）+ 合成会议窗口包装；非会议样本为受控应用/标题组合。");
        builder.AppendLine("- 判定：会议摘要成功 = 未降级、3–5 条结论、每条都有证据；非会议误报 = 识别出任何片段。");
        builder.AppendLine(CultureInfo.InvariantCulture, $"- 结果：**{(passed ? "PASS" : "FAIL")}**");
        builder.AppendLine();
        builder.AppendLine("| 样本 | 类型 | 检出片段 | 摘要结论 | 证据链接 | 结果 | 说明 |");
        builder.AppendLine("|---|---|---:|---:|---:|---|---|");
        foreach (var result in results)
        {
            builder.AppendLine(CultureInfo.InvariantCulture,
                $"| {result.Id} | {(result.IsMeeting ? "会议" : "非会议")} | {result.Detected} | {result.SummaryPoints} | {result.EvidenceLinks} | {(result.Passed ? "通过" : "失败")} | {result.Detail.Replace("|", "\\|", StringComparison.Ordinal)} |");
        }

        builder.AppendLine();
        builder.AppendLine("> 说明：本验收验证识别规则、真实模型摘要与证据回链；真实桌面采集（窗口/麦克风/权限）仍需真机样本。");
        return builder.ToString();
    }

    private static AcceptanceSamples LoadSamples(string path)
    {
        return JsonSerializer.Deserialize<AcceptanceSamples>(File.ReadAllText(path), SampleJsonOptions)
               ?? throw new InvalidOperationException("Sample manifest is empty.");
    }

    private static List<ActivityEvent> BuildMeetingEvents(MeetingSample sample)
    {
        var events = new List<ActivityEvent>();
        var transcripts = sample.Transcripts
            .OrderBy(item => item.OffsetSeconds)
            .ToArray();
        if (transcripts.Length == 0)
        {
            return events;
        }

        var endOffset = transcripts[^1].OffsetSeconds;
        // Controlled window evidence: three snapshots are enough for the conservative rule.
        foreach (var offset in new[] { 0d, endOffset / 2, endOffset })
        {
            events.Add(Window(
                $"{sample.Id}_window_{offset:0}",
                ToInstant(sample.Date, offset),
                sample.App,
                sample.Title));
        }

        for (var index = 0; index < transcripts.Length; index++)
        {
            var transcript = transcripts[index];
            events.Add(new ActivityEvent(
                $"{sample.Id}_tr_{index}",
                ToInstant(sample.Date, transcript.OffsetSeconds),
                SourceKind.MicrophoneAudio,
                "会议转录",
                $"AMI {sample.Id} 片段",
                extractedText: transcript.Text,
                metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["audio.source"] = "meeting-transcription"
                }));
        }

        return events;
    }

    private static List<ActivityEvent> BuildNonMeetingEvents(NonMeetingSample sample)
    {
        var events = new List<ActivityEvent>();
        for (var index = 0; index < sample.Events.Count; index++)
        {
            var item = sample.Events[index];
            events.Add(Window(
                $"{sample.Id}_window_{index}",
                ToInstant(sample.Date, item.OffsetSeconds),
                item.App,
                item.Title));
        }

        return events;
    }

    private static ActivityEvent Window(
        string id,
        OccurredTimestamp timestamp,
        string app,
        string title) =>
        new(id, timestamp, SourceKind.WindowActivity, app, title);

    private static OccurredTimestamp ToInstant(DateOnly date, double offsetSeconds) =>
        OccurredTimestamp.FromInstant(
            new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
                .AddSeconds(Math.Max(0, offsetSeconds)),
            TimeZoneInfo.Utc);

    private sealed record AcceptanceResult(
        string Id,
        bool IsMeeting,
        int Detected,
        int SummaryPoints,
        int EvidenceLinks,
        bool Passed,
        string Detail);

    private sealed record AcceptanceSamples(
        List<MeetingSample> Meetings,
        List<NonMeetingSample> NonMeetings);

    private sealed record MeetingSample(
        string Id,
        DateOnly Date,
        string App,
        string Title,
        List<TranscriptSample> Transcripts);

    private sealed record TranscriptSample(double OffsetSeconds, string Text);

    private sealed record NonMeetingSample(
        string Id,
        DateOnly Date,
        List<WindowSample> Events);

    private sealed record WindowSample(double OffsetSeconds, string App, string Title);

    private sealed class SampleEventRepository(IReadOnlyList<ActivityEvent> events) : IEventRepository
    {
        public Task AppendBatchAsync(IReadOnlyList<ActivityEvent> items, CancellationToken ct) =>
            Task.CompletedTask;

        public Task AppendWithMediaBatchAsync(IReadOnlyList<EventWithMediaWrite> items, CancellationToken ct) =>
            Task.CompletedTask;

        public async IAsyncEnumerable<ActivityEvent> QueryAsync(
            EventQuery query,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            var matches = events.Where(item => query.LocalDate is null || item.Timestamp.LocalDate == query.LocalDate)
                .OrderByDescending(item => item.Timestamp.OccurredAtUtc)
                .ThenByDescending(item => item.Id, StringComparer.Ordinal)
                .Take(query.Limit);
            foreach (var item in matches)
            {
                ct.ThrowIfCancellationRequested();
                yield return item;
            }
        }

        public Task<ActivityEvent?> GetByIdAsync(string eventId, CancellationToken ct) =>
            Task.FromResult(events.FirstOrDefault(item => item.Id == eventId));

        public Task<IReadOnlyList<DateOnly>> ListActiveDatesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DateOnly>>(
                events.Select(item => item.Timestamp.LocalDate).Distinct().ToArray());

        public Task<bool> DeleteEventAsync(string eventId, CancellationToken ct) => Task.FromResult(false);

        public Task<int> PurgeDateAsync(DateOnly localDate, CancellationToken ct) => Task.FromResult(0);
    }
}
