using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Configuration;
using AiAssistant.Desktop.ViewModels;
using AiAssistant.Desktop.Views;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;

namespace AiAssistant.Desktop.Tests;

/// <summary>
/// 「隐私与控制」page contract for the two evidence channels that used to be environment-only: the
/// switches apply immediately, a channel pinned by an environment variable stays inert, and the page
/// still renders for a runtime that has no control wired (tests, headless).
/// </summary>
[Trait("Category", "UI")]
public sealed partial class DesktopViewModelTests
{
    [Fact]
    public Task PrivacyPage_SwitchesBothEvidenceChannelsAtRuntime() => RunInHeadlessSession(async () =>
    {
        var control = new FakePrivacyChannelControl();
        using var viewModel = new CaptureControlViewModel(
            new CaptureControlUseCase(new FakeCaptureCoordinator(), new FakeAutoStartService()),
            control);
        await viewModel.InitializeAsync();

        // Documented defaults: meeting transcription off, browser tab ingest on.
        Assert.False(viewModel.Channels.MeetingTranscriptionEnabled);
        Assert.True(viewModel.Channels.BrowserTabIngestEnabled);
        Assert.True(viewModel.Channels.CanToggleMeetingTranscription);

        await viewModel.Channels.ToggleMeetingTranscriptionCommand.ExecuteAsync(null);
        Assert.True(control.MeetingEnabled);
        Assert.True(viewModel.Channels.MeetingTranscriptionEnabled);
        Assert.Contains("音频不落盘", viewModel.Channels.MeetingTranscriptionDetail, StringComparison.Ordinal);

        await viewModel.Channels.ToggleBrowserTabIngestCommand.ExecuteAsync(null);
        Assert.False(control.BrowserEnabled);
        Assert.False(viewModel.Channels.BrowserTabIngestEnabled);
        Assert.Contains("直接拒绝", viewModel.Channels.BrowserTabIngestDetail, StringComparison.Ordinal);
    });

    [Fact]
    public Task PrivacyPage_ChannelPinnedByEnvironmentRefusesTheToggle() => RunInHeadlessSession(async () =>
    {
        var control = new FakePrivacyChannelControl { MeetingLocked = true };
        using var viewModel = new CaptureControlViewModel(
            new CaptureControlUseCase(new FakeCaptureCoordinator(), new FakeAutoStartService()),
            control);
        await viewModel.InitializeAsync();

        Assert.False(viewModel.Channels.CanToggleMeetingTranscription);
        Assert.Contains(
            EnvironmentNames.MeetingTranscription,
            viewModel.Channels.MeetingTranscriptionDetail,
            StringComparison.Ordinal);
        Assert.True(viewModel.Channels.CanToggleBrowserTabIngest);

        // Even if the command runs (stale button, keyboard shortcut), the channel must not move.
        await viewModel.Channels.ToggleMeetingTranscriptionCommand.ExecuteAsync(null);
        Assert.Equal(0, control.SetCalls);
        Assert.False(control.MeetingEnabled);
        Assert.False(viewModel.Channels.MeetingTranscriptionEnabled);
    });

    [Fact]
    public Task FullWindow_PrivacyPageExposesTheEvidenceChannelSwitches() => RunInHeadlessSession(async () =>
    {
        using var shell = CreateShell();
        var window = new MainWindow { DataContext = shell };
        window.Show();
        await shell.InitializeAsync();
        shell.SelectedSectionIndex = ShellSection.Capture; // 隐私与控制

        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<ToggleSwitch>()
            .Any(toggle => AutomationProperties.GetName(toggle) == "浏览器标签页上报"));

        var meeting = window.GetVisualDescendants().OfType<ToggleSwitch>()
            .Single(toggle => AutomationProperties.GetName(toggle) == "会议转录");
        var browser = window.GetVisualDescendants().OfType<ToggleSwitch>()
            .Single(toggle => AutomationProperties.GetName(toggle) == "浏览器标签页上报");

        Assert.False(meeting.IsChecked);
        Assert.True(browser.IsChecked);
        Assert.True(meeting.IsEnabled);
        Assert.NotNull(meeting.Command);

        meeting.Command!.Execute(meeting.CommandParameter);
        await WaitUntilAsync(() => shell.Capture.Channels.MeetingTranscriptionEnabled);
        Assert.True(meeting.IsChecked);

        browser.Command!.Execute(browser.CommandParameter);
        await WaitUntilAsync(() => !shell.Capture.Channels.BrowserTabIngestEnabled);
        Assert.False(browser.IsChecked);

        window.Close();
    });

    private sealed class FakePrivacyChannelControl : IPrivacyChannelControl
    {
        public bool MeetingEnabled { get; set; }

        public bool BrowserEnabled { get; set; } = true;

        public bool MeetingLocked { get; set; }

        public bool BrowserLocked { get; set; }

        public int SetCalls { get; private set; }

        public PrivacyChannelState GetState(PrivacyChannel channel) => channel switch
        {
            PrivacyChannel.MeetingTranscription => new PrivacyChannelState(
                MeetingEnabled,
                MeetingLocked,
                MeetingLocked
                    ? $"已由环境变量 AIASSISTANT_MEETING_TRANSCRIPTION 固定，界面开关不可更改。会议转录已关闭。"
                    : MeetingEnabled
                        ? "会议转录已开启：麦克风仅在本机转写，文本脱敏后写入加密库，音频不落盘。"
                        : "会议转录已关闭：不订阅麦克风。"),
            _ => new PrivacyChannelState(
                BrowserEnabled,
                BrowserLocked,
                BrowserEnabled
                    ? "浏览器标签页上报已开启：仅本地端点可用。"
                    : "浏览器标签页上报已关闭：/ingest/browser-tab 直接拒绝。")
        };

        public Task SetEnabledAsync(PrivacyChannel channel, bool enabled, CancellationToken ct = default)
        {
            SetCalls++;
            if (channel == PrivacyChannel.MeetingTranscription)
            {
                MeetingEnabled = enabled;
            }
            else
            {
                BrowserEnabled = enabled;
            }

            return Task.CompletedTask;
        }
    }
}
