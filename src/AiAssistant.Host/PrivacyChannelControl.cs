using AiAssistant.Application.Policies;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Configuration;
using AiAssistant.Processing;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Host;

/// <summary>
/// Runtime owner of the two opt-in evidence channels. The environment values are resolved once at
/// startup (null means "not set"); when one is present it pins the channel, otherwise the switch in
/// 「隐私与控制」 changes the live option and persists the choice for the next start.
/// </summary>
internal sealed class PrivacyChannelControl(
    MeetingTranscriptionOptions meetingOptions,
    MeetingTranscriptionService meetingService,
    BrowserTabIngestOptions browserOptions,
    IPrivacyChannelSettingsStore store,
    bool? meetingEnvironmentValue,
    bool? browserEnvironmentValue,
    ILogger<PrivacyChannelControl> logger) : IPrivacyChannelControl
{
    public PrivacyChannelState GetState(PrivacyChannel channel) => channel switch
    {
        PrivacyChannel.MeetingTranscription => Describe(
            meetingOptions.Enabled,
            meetingEnvironmentValue is not null,
            EnvironmentNames.MeetingTranscription,
            "会议转录已开启：麦克风仅在本机转写，文本脱敏后写入加密库，音频不落盘。",
            "会议转录已关闭：不订阅麦克风。"),
        PrivacyChannel.BrowserTabIngest => Describe(
            browserOptions.Enabled,
            browserEnvironmentValue is not null,
            EnvironmentNames.BrowserTabIngest,
            "浏览器标签页上报已开启：仅本地端点可用，扩展需携带令牌，URL 去掉查询串与锚点。",
            "浏览器标签页上报已关闭：/ingest/browser-tab 直接拒绝，不会写入任何内容。"),
        _ => throw new ArgumentOutOfRangeException(nameof(channel), channel, null)
    };

    public async Task SetEnabledAsync(PrivacyChannel channel, bool enabled, CancellationToken ct = default)
    {
        PrivacyChannelSettings settings;
        switch (channel)
        {
            case PrivacyChannel.MeetingTranscription:
                if (meetingEnvironmentValue is not null)
                {
                    logger.LogInformation("Meeting transcription is pinned by {EnvironmentVariable}; switch ignored.", EnvironmentNames.MeetingTranscription);
                    return;
                }

                await meetingService.SetEnabledAsync(enabled, ct);
                settings = store.Load() with { MeetingTranscriptionEnabled = enabled };
                break;
            case PrivacyChannel.BrowserTabIngest:
                if (browserEnvironmentValue is not null)
                {
                    logger.LogInformation("Browser tab ingest is pinned by {EnvironmentVariable}; switch ignored.", EnvironmentNames.BrowserTabIngest);
                    return;
                }

                browserOptions.Enabled = enabled;
                settings = store.Load() with { BrowserTabIngestEnabled = enabled };
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(channel), channel, null);
        }

        await store.SaveAsync(settings, ct);
        logger.LogInformation("Evidence channel {Channel} switched to {Enabled}.", channel, enabled);
    }

    private static PrivacyChannelState Describe(
        bool enabled,
        bool lockedByEnvironment,
        string environmentVariable,
        string enabledDetail,
        string disabledDetail)
    {
        var detail = enabled ? enabledDetail : disabledDetail;
        if (!lockedByEnvironment)
        {
            return new PrivacyChannelState(enabled, false, detail);
        }

        return new PrivacyChannelState(
            enabled,
            true,
            $"已由环境变量 {environmentVariable} 固定，界面开关不可更改。{detail}");
    }
}
