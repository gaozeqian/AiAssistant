using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Voice;

/// <summary>Opt-in encrypted retention of post-wake command audio.</summary>
internal sealed class VoiceCommandAudioRecorder(
    IMediaStore? commandAudioStore,
    VoiceSessionOptions options,
    IClock clock,
    ILogger<VoiceSessionController> logger)
{
    /// <summary>A transient SQLite lock or disk hiccup is worth one more attempt.</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(150);

    public bool IsAvailable => commandAudioStore is not null;

    public bool RecordsCommandAudio => IsAvailable && options.RecordCommandAudio;

    public void SetEnabled(bool enabled)
    {
        if (enabled && commandAudioStore is null)
        {
            throw new InvalidOperationException("Command audio storage is not available in this session.");
        }

        options.RecordCommandAudio = enabled;
    }

    public async Task<string?> PersistAsync(float[] samples, CancellationToken ct)
    {
        if (commandAudioStore is null || !options.RecordCommandAudio || samples.Length == 0)
        {
            return null;
        }

        var wav = CommandAudioWavEncoder.Encode(samples, 16_000);
        for (var attempt = 0; ; attempt++)
        {
            var now = clock.UtcNow;
            try
            {
                var reference = await commandAudioStore.PutAsync(
                    new ContentWriteRequest(
                        StableId.NewContentId(now),
                        ContentKind.AudioPcm16Wav,
                        wav,
                        now,
                        now + options.CommandAudioRetention),
                    ct);
                return reference.ContentId;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (attempt == 0)
            {
                // Retry once so a momentary lock or quota check does not silently drop the audio that
                // the user explicitly asked to keep. The command log row is written either way.
                logger.LogInformation(
                    "Command audio persistence retried after {ExceptionType}.",
                    ex.GetType().Name);
                await Task.Delay(RetryDelay, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning("Command audio persistence skipped ({ExceptionType}).", ex.GetType().Name);
                return null;
            }
        }
    }
}
