using AiAssistant.Application.Policies;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Storage;
using AiAssistant.Testing.Common;
using AiAssistant.Voice;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiAssistant.Host.Tests;

[Trait("Category", "Unit")]
public sealed class CalendarSyncServiceTests : IDisposable
{
    private readonly TempArtifactDirectory _directory = new("calendar-sync");

    public void Dispose() => _directory.Dispose();

    [Fact]
    public async Task IcsSource_SyncsIntoRepository_AndReportsCount()
    {
        var clock = new SystemClock();
        var localNow = TimeZoneInfo.ConvertTime(clock.UtcNow, clock.LocalTimeZone);
        var day = DateOnly.FromDateTime(localNow.DateTime);
        var icsPath = Path.Combine(_directory.Path, "calendar.ics");
        await File.WriteAllTextAsync(
            icsPath,
            $"""
            BEGIN:VCALENDAR
            VERSION:2.0
            BEGIN:VEVENT
            UID:sync-1
            DTSTART:{day:yyyyMMdd}T090000Z
            DTEND:{day:yyyyMMdd}T100000Z
            SUMMARY:同步测试会议
            END:VEVENT
            END:VCALENDAR
            """);
        var preferences = CreatePreferences(icsPath);
        var repository = new FakeCalendarRepository();
        var service = new CalendarSyncService(
            preferences,
            repository,
            new FakeCalendarCredentials(),
            new IcsFileCalendarSource(clock),
            new CalDavCalendarSource(clock),
            clock,
            NullLogger<CalendarSyncService>.Instance);

        var result = await service.SyncAsync(CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Equal(1, result.EventCount);
        Assert.Single(repository.Events);
        Assert.Equal("同步测试会议", repository.Events[0].Summary);
        Assert.Equal(CalendarSourceKind.IcsFile, repository.Events[0].Source);
    }

    [Fact]
    public async Task DisabledCalendar_ReturnsActionableFailure()
    {
        var clock = new SystemClock();
        var preferences = CreatePreferences(icsPath: null);
        var service = new CalendarSyncService(
            preferences,
            new FakeCalendarRepository(),
            new FakeCalendarCredentials(),
            new IcsFileCalendarSource(clock),
            new CalDavCalendarSource(clock),
            clock,
            NullLogger<CalendarSyncService>.Instance);

        var result = await service.SyncAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("尚未启用", result.Message, StringComparison.Ordinal);
    }

    private UserPreferencesAdmin CreatePreferences(string? icsPath) =>
        new(
            new UserPreferencesStore(_directory.Path),
            new UserPreferencesData(
                CalendarSource: icsPath is null ? null : CalendarSourceKind.IcsFile,
                CalendarIcsPath: icsPath),
            new UserPreferenceDefaults(
                Theme: "light",
                CaptureDirectories: [],
                CaptureIdleSeconds: 90,
                CaptureMaxFrameSeconds: 90,
                WakeChimeEnabled: true,
                RecordCommandAudio: false,
                AsrEngine: "sherpa",
                WhisperModelPath: null,
                McpPort: 47831),
            new VoiceSessionOptions(),
            new ScreenCaptureCadenceOptions());

    private sealed class FakeCalendarRepository : ICalendarRepository
    {
        public List<CalendarEvent> Events { get; } = [];

        public Task ReplaceSourceAsync(
            CalendarSourceKind source,
            IReadOnlyList<CalendarEvent> events,
            CancellationToken ct)
        {
            Events.Clear();
            Events.AddRange(events);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<CalendarEvent>> ListAsync(
            DateOnly fromDate,
            DateOnly toDate,
            CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CalendarEvent>>(Events);

        public Task<int> CountAsync(CancellationToken ct) => Task.FromResult(Events.Count);

        public Task<DateTimeOffset?> GetLastSyncedAtUtcAsync(CancellationToken ct) =>
            Task.FromResult(Events.Count == 0 ? (DateTimeOffset?)null : Events.Max(item => item.LastSyncedAtUtc));

        public Task ClearAsync(CancellationToken ct)
        {
            Events.Clear();
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCalendarCredentials : ICalendarCredentialAdmin
    {
        public Task<bool> HasPasswordAsync(CancellationToken ct = default) => Task.FromResult(false);

        public Task<string?> GetPasswordAsync(CancellationToken ct = default) =>
            Task.FromResult<string?>(null);

        public Task SetPasswordAsync(string password, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<bool> DeletePasswordAsync(CancellationToken ct = default) => Task.FromResult(false);
    }
}
