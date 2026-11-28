using System.Globalization;
using AiAssistant.Application.Ports;
using AiAssistant.Core.ValueObjects;

namespace AiAssistant.Processing;

public abstract class ProcessingStageBase(
    string name,
    TimeSpan defaultTimeout,
    params string[] resourceClaims) : IProcessingStage<ProcessingEnvelope, ProcessingEnvelope>
{
    public string StageName { get; } = name;
    public string StageVersion => "1.0";
    public TimeSpan DefaultTimeout { get; } = defaultTimeout;
    public IReadOnlyCollection<string> ResourceClaims { get; } = resourceClaims;

    public abstract Task<ProcessingEnvelope> ProcessAsync(ProcessingEnvelope input, CancellationToken ct);
}

// 文本提取与感知去重都只在采集侧做（CaptureSampleProcessor）：只有那里同时知道显示器与本次采集轮次，
// 去重基线和每轮预算都需要这两个信息。此前管线里各放一份，等于把同一份 OCR 成本烧两遍，
// 多屏交替时去重还永不命中。
/// <summary>Always-on local redaction stage. It never depends on a model or network availability.</summary>
public sealed class RedactionStage(SensitiveDataRedactor? redactor = null)
    : ProcessingStageBase("redaction", TimeSpan.FromMilliseconds(300), "cpu")
{
    private readonly SensitiveDataRedactor _redactor = redactor ?? new SensitiveDataRedactor();

    public override Task<ProcessingEnvelope> ProcessAsync(ProcessingEnvelope input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var text = _redactor.Redact(input.Text);
        var transcript = _redactor.Redact(input.Transcript);
        var count = text.RedactionCount + transcript.RedactionCount;
        var output = input with
        {
            Text = text.Text,
            Transcript = transcript.Text
        };
        return Task.FromResult(count == 0
            ? output
            : output.WithMetadata("processing.redactions", count.ToString(CultureInfo.InvariantCulture)));
    }
}

public sealed class AudioTranscriptionStage(IAsrEngine? asrEngine, int minimumSamples = 1600)
    : ProcessingStageBase("asr", TimeSpan.FromSeconds(8), "asr", "cpu")
{
    public override async Task<ProcessingEnvelope> ProcessAsync(ProcessingEnvelope input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (asrEngine is null ||
            input.Audio is not { } audio ||
            audio.Samples.Length < minimumSamples ||
            !asrEngine.Capability.IsOperational)
        {
            return input;
        }

        var result = await asrEngine.TranscribeAsync(
            new AudioTranscriptionRequest(audio.Samples, audio.SampleRateHz),
            ct);
        if (string.IsNullOrWhiteSpace(result.Text))
        {
            return input.WithMetadata("processing.asr", "empty");
        }

        return (input with
        {
            Transcript = result.Text,
            AsrConfidence = result.Confidence,
            AsrModelVersion = result.ModelVersion
        })
            .WithMetadata("processing.asr_model", result.ModelVersion)
            .WithMetadata("processing.asr_confidence", result.Confidence.ToString("F3", CultureInfo.InvariantCulture));
    }
}

public sealed class SpeakerDiarizationStage(ISpeakerDiarizationEngine? engine, int minimumSamples = 8000)
    : ProcessingStageBase("diarization", TimeSpan.FromSeconds(10), "diarization", "cpu")
{
    public override async Task<ProcessingEnvelope> ProcessAsync(ProcessingEnvelope input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (engine is null ||
            input.Audio is not { } audio ||
            audio.Samples.Length < minimumSamples ||
            !engine.Capability.IsOperational)
        {
            return input;
        }

        var turns = await engine.DiarizeAsync(audio.Samples, audio.SampleRateHz, ct);
        if (turns.Count == 0)
        {
            return input.WithMetadata("processing.speakers", "0");
        }

        return (input with { Speakers = turns })
            .WithMetadata("processing.speakers", turns.Select(t => t.SpeakerId).Distinct(StringComparer.Ordinal).Count().ToString(CultureInfo.InvariantCulture))
            .WithMetadata("processing.diarization_model", engine.ModelVersion);
    }
}

/// <summary>
/// Deterministic no-model fallback for environments without diarization assets.
/// It segments by energy gaps and labels alternating turns, and is always reported as Degraded.
/// </summary>
internal sealed class EnergyTurnDiarizationEngine(int minimumTurnMs = 800) : ISpeakerDiarizationEngine
{
    public CapabilityState Capability => CapabilityState.Degraded(
        CapabilityKind.AudioCapture,
        "Energy-gap speaker turn heuristic (no embedding model)",
        "请安装说话人嵌入模型与 sherpa-onnx 说话人分离以提升准确度。");

    public string ModelVersion => "energy-turn-v1";

    public Task<IReadOnlyList<SpeakerTurn>> DiarizeAsync(
        ReadOnlyMemory<float> samples,
        int sampleRateHz,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (sampleRateHz <= 0 || samples.Length == 0)
        {
            return Task.FromResult<IReadOnlyList<SpeakerTurn>>([]);
        }
        var window = Math.Max(1, sampleRateHz / 10);
        var turns = new List<SpeakerTurn>();
        var speaker = 0;
        var segmentStart = 0;
        var silenceWindows = 0;
        var minSilenceWindows = Math.Max(1, minimumTurnMs / 100);

        for (var offset = 0; offset + window <= samples.Length; offset += window)
        {
            var energy = 0.0;
            for (var i = 0; i < window; i++)
            {
                energy += samples.Span[offset + i] * samples.Span[offset + i];
            }

            var rms = Math.Sqrt(energy / window);
            if (rms < 0.01)
            {
                silenceWindows++;
                if (silenceWindows >= minSilenceWindows && offset > segmentStart)
                {
                    turns.Add(new SpeakerTurn($"speaker_{speaker}", Seconds(segmentStart), Seconds(offset)));
                    speaker = 1 - speaker;
                    segmentStart = offset + window;
                }
            }
            else
            {
                silenceWindows = 0;
            }
        }

        if (segmentStart < samples.Length)
        {
            turns.Add(new SpeakerTurn($"speaker_{speaker}", Seconds(segmentStart), Seconds(samples.Length)));
        }

        return Task.FromResult<IReadOnlyList<SpeakerTurn>>(turns);

        TimeSpan Seconds(int sampleIndex) => TimeSpan.FromSeconds((double)sampleIndex / sampleRateHz);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
