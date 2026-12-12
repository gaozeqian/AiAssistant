using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Desktop.ViewModels;
using AiAssistant.Desktop.Views;
using AiAssistant.Desktop.Views.Workspaces;
using Avalonia.VisualTree;

namespace AiAssistant.Desktop.Tests;

[Trait("Category", "UI")]
public sealed partial class DesktopViewModelTests
{
    [Fact]
    public async Task Meetings_LoadsSlicesAndSummaryEvidenceNavigatesToTimeline()
    {
        var clock = new SystemClock();
        var now = ((IClock)clock).Now();
        var evidence = new MeetingEvidence(
            "evt_meeting",
            now.OccurredAtUtc.AddMinutes(-10),
            now.LocalDate,
            SourceKind.MicrophoneAudio,
            "会议转录",
            "语音片段 8.0s",
            "先确认迁移范围。",
            HasMedia: false);
        var slice = new MeetingSlice(
            "meeting-1",
            now.LocalDate,
            evidence.OccurredAtUtc.AddMinutes(-5),
            evidence.OccurredAtUtc.AddMinutes(25),
            "Zoom Meeting",
            ["Zoom"],
            IsManual: false,
            ["会议应用：Zoom"],
            [evidence],
            [evidence]);
        var service = new FakeMeetingReviewService
        {
            Slices = [slice],
            Summary = new MeetingSummary(
                slice.Id,
                "fake-model",
                Degraded: false,
                DegradedReason: null,
                [new MeetingSummaryPoint("决定分阶段迁移 [E1]", [evidence])])
        };
        using var viewModel = new MeetingsViewModel(service, clock);
        EvidenceNavigationRequest? navigation = null;
        viewModel.EvidenceNavigationRequested += (_, request) => navigation = request;

        await viewModel.InitializeAsync();

        var item = Assert.Single(viewModel.Meetings);
        Assert.True(viewModel.HasSelectedMeeting);
        var expectedRange = $"{slice.StartedAtUtc.ToLocalTime():HH:mm}–{slice.EndedAtUtc.ToLocalTime():HH:mm}";
        Assert.Equal(expectedRange, item.TimeRangeText);
        Assert.Single(item.Transcripts);
        Assert.True(viewModel.GenerateSummaryCommand.CanExecute(null));

        await viewModel.GenerateSummaryCommand.ExecuteAsync(null);

        Assert.True(viewModel.HasSummary);
        var point = Assert.Single(viewModel.SummaryPoints);
        Assert.True(point.HasEvidence);
        point.Evidence[0].OpenCommand.Execute(null);
        Assert.Equal("evt_meeting", navigation?.EventId);
        Assert.Equal(now.LocalDate, navigation?.LocalDate);
    }

    [Fact]
    public async Task Meetings_WithoutModel_ShowsEmptyStateAndDisablesSummary()
    {
        var clock = new SystemClock();
        var now = ((IClock)clock).Now();
        var service = new FakeMeetingReviewService
        {
            CanSummarize = false,
            Slices =
            [
                new MeetingSlice(
                    "meeting-1",
                    now.LocalDate,
                    now.OccurredAtUtc.AddMinutes(-10),
                    now.OccurredAtUtc,
                    "Zoom Meeting",
                    ["Zoom"],
                    IsManual: true,
                    ["用户手动标记"],
                    [],
                    [])
            ]
        };
        using var viewModel = new MeetingsViewModel(service, clock);

        await viewModel.InitializeAsync();

        Assert.False(viewModel.CanSummarize);
        Assert.False(viewModel.GenerateSummaryCommand.CanExecute(null));
        Assert.Equal("未配置可用模型", viewModel.SummaryEmptyTitle);
        Assert.Equal("手动标记", Assert.Single(viewModel.Meetings).BadgeText);
    }

    [Fact]
    public async Task Timeline_TogglesMeetingMarkerOnSelectedEvent()
    {
        var clock = new SystemClock();
        var repository = new InMemoryEventRepository();
        var timestamp = ((IClock)clock).Now();
        repository.Events.Add(new ActivityEvent(
            "evt_mark",
            timestamp,
            SourceKind.WindowActivity,
            "Zoom",
            "Zoom Meeting"));
        using var viewModel = new TimelineViewModel(
            new TimelineUseCase(repository, new FakeMediaStore(), clock));

        await viewModel.InitializeAsync();
        viewModel.SelectedEvent = Assert.Single(viewModel.Events);

        Assert.True(viewModel.CanToggleMeetingMarker);
        Assert.Equal("标记为会议", viewModel.MeetingMarkerButtonText);
        await viewModel.ToggleMeetingMarkerCommand.ExecuteAsync(null);

        Assert.True(MeetingMetadata.IsManual(repository.Events.Single().Metadata));
        Assert.Equal("取消会议标记", viewModel.MeetingMarkerButtonText);

        await viewModel.ToggleMeetingMarkerCommand.ExecuteAsync(null);
        Assert.False(MeetingMetadata.IsManual(repository.Events.Single().Metadata));
    }

    [Fact]
    public Task Shell_SelectsMeetingTabAndRefreshesIt() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var service = new FakeMeetingReviewService();
        using var meetings = new MeetingsViewModel(service, clock);
        using var shell = CreateShell(meetings);
        await shell.InitializeAsync();

        shell.SelectWorkspaceCommand.Execute("3");

        Assert.Equal((int)WorkspaceKind.Meetings, shell.SelectedWorkspaceIndex);
        var listCalls = service.ListCalls;
        await shell.RefreshCurrentCommand.ExecuteAsync(null);
        Assert.Equal(listCalls + 1, service.ListCalls);
    });

    [Fact]
    public Task MainWindow_MeetingsTabLoadsAndExposesAutomationNames() => RunInHeadlessSession(async () =>
    {
        var clock = new SystemClock();
        var now = ((IClock)clock).Now();
        var evidence = new MeetingEvidence(
            "evt_meeting",
            now.OccurredAtUtc.AddMinutes(-10),
            now.LocalDate,
            SourceKind.MicrophoneAudio,
            "会议转录",
            "语音片段 8.0s",
            "先确认迁移范围。",
            HasMedia: false);
        var slice = new MeetingSlice(
            "meeting-1",
            now.LocalDate,
            evidence.OccurredAtUtc.AddMinutes(-5),
            evidence.OccurredAtUtc.AddMinutes(25),
            "Zoom Meeting",
            ["Zoom"],
            IsManual: false,
            ["会议应用：Zoom"],
            [evidence],
            [evidence]);
        var service = new FakeMeetingReviewService { Slices = [slice] };
        using var meetings = new MeetingsViewModel(service, clock);
        using var shell = CreateShell(meetings);
        var window = new MainWindow { DataContext = shell };
        window.Show();
        await shell.InitializeAsync();
        shell.SelectedWorkspaceIndex = (int)WorkspaceKind.Meetings;

        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<MeetingsView>().Any());
        var names = Names(window);
        Assert.Contains("会议日期", names);
        Assert.Contains("刷新会议片段", names);
        Assert.Contains("会议片段列表", names);
        Assert.Contains("会议摘要", names);
        window.Close();
    });

    private sealed class FakeMeetingReviewService : IMeetingReviewService
    {
        public bool CanSummarize { get; init; } = true;

        public IReadOnlyList<MeetingSlice> Slices { get; init; } = [];

        public MeetingSummary? Summary { get; init; }

        public int ListCalls { get; private set; }

        public Task<IReadOnlyList<MeetingSlice>> ListMeetingsAsync(
            DateOnly localDate,
            CancellationToken ct = default)
        {
            ListCalls++;
            return Task.FromResult<IReadOnlyList<MeetingSlice>>(
                Slices.Where(item => item.LocalDate == localDate).ToArray());
        }

        public Task<MeetingSummary> SummarizeAsync(
            MeetingSlice meeting,
            CancellationToken ct = default) =>
            Task.FromResult(Summary ?? new MeetingSummary(
                meeting.Id,
                "none",
                Degraded: true,
                "model-unavailable",
                []));
    }
}
