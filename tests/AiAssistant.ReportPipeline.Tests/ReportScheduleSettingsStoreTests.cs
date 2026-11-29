using AiAssistant.Application.Ports;
using AiAssistant.Scheduler;
using AiAssistant.Testing.Common;

namespace AiAssistant.Report.Tests;

[Trait("Category", "Unit")]
public sealed class ReportScheduleSettingsStoreTests
{
    [Fact]
    public async Task Store_RoundTripsSettingsAcrossInstances()
    {
        var directory = TempArtifactDirectory.CreatePath("report-schedule");
        try
        {
            var store = new ReportScheduleSettingsStore(directory);
            await store.SaveAsync(
                new ReportScheduleSettings(new TimeOnly(2, 15), Enabled: false),
                CancellationToken.None);

            var reloaded = new ReportScheduleSettingsStore(directory);
            var settings = reloaded.Load();

            Assert.Equal(new TimeOnly(2, 15), settings.DailyLocalTime);
            Assert.False(settings.Enabled);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void DefaultPolicy_ChecksPreviousDayAtMidnightThirty()
    {
        Assert.Equal(new TimeOnly(0, 30), ReportScheduleSettings.Default.DailyLocalTime);
        Assert.True(ReportScheduleSettings.Default.Enabled);
    }

    /// <summary>
    /// 评审项 [14]：桌面与 CLI 同时运行时，任何一方保存后另一方必须立即看到。
    /// store 早先在构造时缓存快照，导致两个进程各持一份旧值（last-writer-wins 且互不可见）；
    /// 现在 <see cref="IReportScheduleSettingsStore.Load"/> 每次读盘。
    /// </summary>
    [Fact]
    public async Task TwoLiveInstances_SeeEachOthersWritesWithoutRestart()
    {
        var directory = TempArtifactDirectory.CreatePath("report-schedule-two-processes");
        try
        {
            var desktop = new ReportScheduleSettingsStore(directory);
            var cli = new ReportScheduleSettingsStore(directory);

            await cli.SaveAsync(
                new ReportScheduleSettings(new TimeOnly(7, 0), Enabled: true),
                CancellationToken.None);

            // CLI 写盘后，已经在跑的桌面实例下一次 Load 就能看到。
            Assert.Equal(new TimeOnly(7, 0), desktop.Load().DailyLocalTime);

            await desktop.SaveAsync(
                new ReportScheduleSettings(new TimeOnly(9, 0), Enabled: false),
                CancellationToken.None);

            // 反向同样成立，不需要重启任何一方。
            Assert.Equal(new TimeOnly(9, 0), cli.Load().DailyLocalTime);
            Assert.False(cli.Load().Enabled);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Store_KeepsLastKnownSettings_WhenTheFileBecomesUnreadable()
    {
        var directory = TempArtifactDirectory.CreatePath("report-schedule-corrupt");
        try
        {
            var store = new ReportScheduleSettingsStore(directory);
            await store.SaveAsync(
                new ReportScheduleSettings(new TimeOnly(6, 45), Enabled: true),
                CancellationToken.None);

            // 模拟另一个进程写了半个文件：解析失败时保留上一次生效的值，而不是回落到 00:30。
            await File.WriteAllTextAsync(Path.Combine(directory, "report-schedule.json"), "{ \"time\": ");

            Assert.Equal(new TimeOnly(6, 45), store.Load().DailyLocalTime);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
}
