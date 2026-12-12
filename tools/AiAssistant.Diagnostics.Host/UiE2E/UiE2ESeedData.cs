using AiAssistant.Core.Configuration;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Host;

namespace AiAssistant.Diagnostics.Host.UiE2E;

/// <summary>
/// Creates an isolated encrypted data directory for the real UI E2E, writes a loopback model
/// configuration and seeds deterministic activity. The data directory is never the user's:
/// AIASSISTANT_DATA_DIRECTORY is pointed at artifacts/tmp for this process only.
/// </summary>
internal static class UiE2ESeedData
{
    private const string ModelsJson = """
        {
          "schemaVersion": 3,
          "chat": {
            "tier": "LocalOffline",
            "baseUrl": "http://127.0.0.1:11434",
            "model": "gemma4:12b"
          },
          "embedding": {
            "tier": "LocalOffline",
            "baseUrl": "http://127.0.0.1:11434",
            "model": "embeddinggemma-2:740m"
          }
        }
        """;

    public static async Task<string> PrepareAsync(CancellationToken ct)
    {
        var root = ArtifactPaths.Resolve(["tmp", "ui-e2e", Guid.NewGuid().ToString("N")]);
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable(EnvironmentNames.DataDirectory, root);
        Environment.SetEnvironmentVariable(EnvironmentNames.ReportDisableSchedule, "true");
        await File.WriteAllTextAsync(Path.Combine(root, "models.json"), ModelsJson, ct);

        var runtime = await AppRuntime.CreateAsync(ct);
        try
        {
            await runtime.Services.DatabaseMaintenance.InitializeAsync(ct);
            await runtime.Services.EventRepository.AppendBatchAsync(BuildEvents(), ct);
        }
        finally
        {
            await runtime.DisposeAsync();
        }

        return root;
    }

    private static List<ActivityEvent> BuildEvents()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var weekStart = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var previousWeekStart = weekStart.AddDays(-7);
        var events = new List<ActivityEvent>();

        // Current-week deep work and context switches: enough for categories and all three insights.
        for (var day = 0; day < 7; day++)
        {
            var date = weekStart.AddDays(day);
            if (date > today)
            {
                break;
            }

            events.AddRange(DeepWorkBlock($"cur-{day}-rider", date, 9, 0, 120, "Rider", "AiAssistant.sln"));
            events.AddRange(DeepWorkBlock($"cur-{day}-chrome", date, 11, 15, 35, "Chrome", "项目管理 - 数据库索引"));
            events.Add(Event($"cur-{day}-slack", date, 12, 0, SourceKind.WindowActivity, "Slack", "团队同步"));
        }

        for (var day = 0; day < 5; day++)
        {
            events.AddRange(DeepWorkBlock(
                $"prev-{day}-rider",
                previousWeekStart.AddDays(day),
                9,
                0,
                90,
                "Rider",
                "AiAssistant.sln"));
            events.Add(Event(
                $"prev-{day}-slack",
                previousWeekStart.AddDays(day),
                11,
                0,
                SourceKind.WindowActivity,
                "Slack",
                "团队同步"));
        }

        // A historical day outside every report window, with more rows than one timeline page
        // (TimelineUseCase.DefaultPageSize = 200), so "load earlier" pagination is exercised.
        var paginationDate = today.AddDays(-20);
        for (var index = 0; index < 220; index++)
        {
            var at = paginationDate.ToDateTime(new TimeOnly(8, 0)).AddMinutes(index * 2);
            events.Add(Event(
                $"page-{index:000}",
                paginationDate,
                at.Hour,
                at.Minute,
                SourceKind.WindowActivity,
                "E2E-Page",
                $"历史分页记录 {index:000}"));
        }

        // Today's timeline: searchable text, adjacent merge candidates, filterable apps and a temp row.
        events.Add(Event("today-rider-1", today, 8, 30, SourceKind.WindowActivity, "Rider", "AiAssistant.sln", "数据库迁移 repository 层实现"));
        events.Add(Event("today-rider-2", today, 8, 34, SourceKind.WindowActivity, "Rider", "AiAssistant.sln", "数据库迁移 单元测试"));
        events.Add(Event("today-chrome", today, 8, 40, SourceKind.WindowActivity, "Chrome", "项目管理 - 数据库索引", "数据库迁移 索引 计划"));
        events.Add(Event("today-slack", today, 9, 0, SourceKind.WindowActivity, "Slack", "团队周会", "讨论数据库迁移 与回滚方案"));
        events.Add(Event("today-word", today, 10, 0, SourceKind.WindowActivity, "WINWORD", "会议纪要.docx", "数据库迁移 会议纪要"));
        events.Add(Event("today-temp", today, 10, 30, SourceKind.WindowActivity, "E2E-Temp", "临时测试记录", "N5 删除与撤销验证"));

        // Real meeting shape for the N9 page: window evidence plus transcript rows.
        events.Add(Event("meeting-window-1", today, 14, 0, SourceKind.WindowActivity, "Zoom", "Zoom Meeting - 数据库迁移评审"));
        events.Add(Event("meeting-window-2", today, 14, 20, SourceKind.WindowActivity, "Zoom", "Zoom Meeting - 数据库迁移评审"));
        events.Add(Event("meeting-window-3", today, 14, 30, SourceKind.WindowActivity, "Zoom", "Zoom Meeting - 数据库迁移评审"));
        events.Add(Event("meeting-window-4", today, 14, 40, SourceKind.WindowActivity, "Zoom", "Zoom Meeting - 数据库迁移评审"));
        events.Add(Event("meeting-window-5", today, 14, 55, SourceKind.WindowActivity, "Zoom", "Zoom Meeting - 数据库迁移评审"));
        events.Add(Transcript("meeting-tr-1", today, 14, 2, "先确认数据库迁移范围。"));
        events.Add(Transcript("meeting-tr-2", today, 14, 10, "回滚方案安排到周五演练。"));
        events.Add(Transcript("meeting-tr-3", today, 14, 25, "灰度先覆盖内部账号。"));
        events.Add(Transcript("meeting-tr-4", today, 14, 40, "迁移完成后补一轮索引重建。"));
        events.Add(Transcript("meeting-tr-5", today, 14, 50, "今天先冻结旧的检索入口。"));
        return events;
    }

    private static IEnumerable<ActivityEvent> DeepWorkBlock(
        string prefix,
        DateOnly date,
        int startHour,
        int startMinute,
        int minutes,
        string app,
        string title)
    {
        var start = date.ToDateTime(new TimeOnly(startHour, startMinute));
        for (var offset = 0; offset < minutes; offset += 2)
        {
            var at = start.AddMinutes(offset);
            yield return Event(
                $"{prefix}-{offset}",
                date,
                at.Hour,
                at.Minute,
                SourceKind.WindowActivity,
                app,
                title,
                $"{app} 深度工作 {offset} 分钟");
        }
    }

    private static ActivityEvent Event(
        string id,
        DateOnly date,
        int hour,
        int minute,
        SourceKind source,
        string app,
        string title,
        string? text = null) =>
        new(
            id,
            At(date, hour, minute),
            source,
            app,
            title,
            extractedText: text);

    private static ActivityEvent Transcript(string id, DateOnly date, int hour, int minute, string text) =>
        new(
            id,
            At(date, hour, minute),
            SourceKind.MicrophoneAudio,
            "会议转录",
            "语音片段 8.0s",
            extractedText: text,
            metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["audio.source"] = "meeting-transcription"
            });

    private static OccurredTimestamp At(DateOnly date, int hour, int minute)
    {
        var local = date.ToDateTime(new TimeOnly(hour, minute));
        var offset = TimeZoneInfo.Local.GetUtcOffset(local);
        return OccurredTimestamp.FromInstant(new DateTimeOffset(local, offset), TimeZoneInfo.Local);
    }

}
