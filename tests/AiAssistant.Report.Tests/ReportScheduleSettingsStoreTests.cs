using AiAssistant.Application.Ports;
using AiAssistant.Core.Configuration;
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
    public void DefaultPolicy_GeneratesSameDayDailyAndFridayWeeklyReports()
    {
        Assert.Equal(new TimeOnly(18, 30), ReportScheduleSettings.Default.DailyLocalTime);
        Assert.True(ReportScheduleSettings.Default.Enabled);
        Assert.True(ReportScheduleSettings.Default.WeeklyEnabled);
        Assert.Equal(DayOfWeek.Friday, ReportScheduleSettings.Default.WeeklyDay);
        Assert.Equal(new TimeOnly(18, 30), ReportScheduleSettings.Default.WeeklyLocalTime);
    }

    [Fact]
    public void Store_FillsWeeklyDefaults_WhenLegacyFileHasNoWeeklyFields()
    {
        var directory = TempArtifactDirectory.CreatePath("report-schedule-legacy");
        try
        {
            File.WriteAllText(
                Path.Combine(directory, "report-schedule.json"),
                """{"time":"09:15","enabled":true}""");

            var settings = new ReportScheduleSettingsStore(directory).Load();

            Assert.Equal(new TimeOnly(9, 15), settings.DailyLocalTime);
            Assert.True(settings.Enabled);
            Assert.True(settings.WeeklyEnabled);
            Assert.Equal(DayOfWeek.Friday, settings.WeeklyDay);
            Assert.Equal(new TimeOnly(18, 30), settings.WeeklyLocalTime);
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

[Trait("Category", "Unit")]
[Collection(ProcessEnvironmentCollectionName.Value)]
public sealed class ReportScheduleEnvironmentFallbackTests
{
    [Fact]
    public void NoSavedSettings_UsesSameDayAndFridayDefaults()
    {
        var directory = TempArtifactDirectory.CreatePath("report-schedule-env-default");
        try
        {
            using var scope = new ProcessEnvironmentScope(new Dictionary<string, string?>
            {
                [EnvironmentNames.ReportDisableSchedule] = null,
                [EnvironmentNames.ReportTime] = null
            });

            var settings = new ReportScheduleSettingsStore(directory).Load();

            Assert.True(settings.Enabled);
            Assert.Equal(new TimeOnly(18, 30), settings.DailyLocalTime);
            Assert.True(settings.WeeklyEnabled);
            Assert.Equal(DayOfWeek.Friday, settings.WeeklyDay);
            Assert.Equal(new TimeOnly(18, 30), settings.WeeklyLocalTime);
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
    public void DisableScheduleEnvironment_DisablesDailyAndWeeklyReports()
    {
        var directory = TempArtifactDirectory.CreatePath("report-schedule-env-disabled");
        try
        {
            using var scope = new ProcessEnvironmentScope(new Dictionary<string, string?>
            {
                [EnvironmentNames.ReportDisableSchedule] = "true"
            });

            var settings = new ReportScheduleSettingsStore(directory).Load();

            Assert.False(settings.Enabled);
            Assert.False(settings.WeeklyEnabled);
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
