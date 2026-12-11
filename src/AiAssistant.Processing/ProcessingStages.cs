using System.Globalization;
using AiAssistant.Application.Imaging;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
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

/// <summary>Marks near-duplicate frames so expensive OCR/ASR stages can skip them without dropping the raw event.</summary>
public sealed class PerceptualDeduplicationStage(TimeSpan? window = null)
    : ProcessingStageBase("dedupe", TimeSpan.FromMilliseconds(100), "cpu")
{
    private readonly TimeSpan _window = window ?? TimeSpan.FromSeconds(10);
    private readonly Lock _sync = new();
    private readonly Dictionary<string, (ulong Hash, DateTimeOffset SeenAtUtc)> _recent = new(StringComparer.Ordinal);

    public override Task<ProcessingEnvelope> ProcessAsync(ProcessingEnvelope input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (input.Event.PerceptualHash is not { } hash)
        {
            return Task.FromResult(input);
        }

        var key = $"{input.Event.AppName}\u001F{input.Event.WindowTitle}";
        var now = input.Event.Timestamp.OccurredAtUtc;
        var duplicate = false;
        lock (_sync)
        {
            if (_recent.TryGetValue(key, out var previous) &&
                now - previous.SeenAtUtc <= _window &&
                PerceptualHash.IsNearDuplicate(hash, previous.Hash))
            {
                duplicate = true;
            }

            if (_recent.Count >= 256 && !_recent.ContainsKey(key))
            {
                _recent.Remove(_recent.Keys.First());
            }

            _recent[key] = (hash, now);
        }

        return Task.FromResult(input with { IsDuplicate = duplicate });
    }
}

/// <summary>Accessibility-first text extraction with platform OCR fallback through the unified port.</summary>
public sealed class TextExtractionStage(ITextExtractor extractor)
    : ProcessingStageBase("text-extraction", TimeSpan.FromSeconds(2), "accessibility", "ocr")
{
    public override async Task<ProcessingEnvelope> ProcessAsync(ProcessingEnvelope input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (input.IsDuplicate ||
            !string.IsNullOrWhiteSpace(input.Text) ||
            (input.Request.NativeWindowHandle == 0 && input.ScreenshotPng is not { Length: > 0 }))
        {
            return input;
        }

        var result = await extractor.ExtractAsync(
            new TextExtractionRequest(
                input.Request.NativeWindowHandle,
                input.Event.AppName,
                input.Event.WindowTitle,
                input.ScreenshotPng),
            ct);

        if (result.Method == TextExtractionMethod.None || string.IsNullOrWhiteSpace(result.Text))
        {
            return input.WithMetadata("processing.text_method", "none");
        }

        var method = result.Method == TextExtractionMethod.AccessibilityTree ? "accessibility" : "ocr";
        return (input with { Text = result.Text })
            .WithMetadata("processing.text_method", method)
            .WithMetadata("processing.text_confidence", result.Confidence.ToString("F2", CultureInfo.InvariantCulture));
    }
}

/// <summary>
/// Masks high-risk text regions in the screenshot before it is persisted. It runs after text
/// extraction (raw text is still available) and before redaction (which replaces the text and would
/// erase the evidence of where a secret sat). Detection without usable OCR layout, or a failed
/// mask, withholds the screenshot entirely instead of storing the original bytes.
/// </summary>
public sealed class SensitiveMediaStage(
    IImageOcrRecognizer? ocr = null,
    IScreenshotMasker? masker = null,
    IUserPreferencesAdmin? preferences = null,
    Func<bool>? isMaskingEnabled = null)
    // The OCR sub-call is bounded internally (see LayoutOcrTimeout). An outer pipeline timeout
    // would leave the original screenshot in the envelope, which is exactly the fail-open case
    // this stage exists to prevent.
    : ProcessingStageBase("sensitive-media", TimeSpan.Zero, "ocr", "cpu")
{
    private const int MaskPaddingPixels = 4;
    private static readonly TimeSpan LayoutOcrTimeout = TimeSpan.FromSeconds(6);

    private readonly IScreenshotMasker _masker = masker ?? new ScreenshotMasker();

    public override async Task<ProcessingEnvelope> ProcessAsync(ProcessingEnvelope input, CancellationToken ct)
    {
        try
        {
            return await ProcessCoreAsync(input, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Any unexpected failure must withhold the screenshot, never persist the original.
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Processing.SensitiveMediaStage.Process",
                ex);
            return Suppress(input, "stage_failed");
        }
    }

    private async Task<ProcessingEnvelope> ProcessCoreAsync(ProcessingEnvelope input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (input.ScreenshotPng is not { Length: > 0 } png ||
            input.MediaSuppressed ||
            isMaskingEnabled?.Invoke() == false ||
            preferences?.Current.SensitiveScreenshotMasking == false)
        {
            return input;
        }

        var detectionText = input.Text ?? string.Empty;
        var extractionMissing = string.IsNullOrWhiteSpace(detectionText);
        if (!extractionMissing && !SensitiveContentDetector.IsHighRisk(detectionText))
        {
            return input;
        }

        if (ocr is null)
        {
            // With no extracted text there is no signal to mask; with text we know a secret is on
            // screen and cannot localize it, so fail closed.
            return extractionMissing ? input : Suppress(input, "no_layout");
        }

        if (!PngCodec.TryDecodeToBgra32(png, out var pixels, out var width, out var height, out _) ||
            pixels is null)
        {
            return extractionMissing ? input : Suppress(input, "decode_failed");
        }

        IReadOnlyList<OcrTextLine> lines;
        using var layoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        layoutCts.CancelAfter(LayoutOcrTimeout);
        try
        {
            lines = await ocr.RecognizeLinesAsync(new ImageFrameBuffer(pixels, width, height), layoutCts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // OCR unavailability is exactly the case that must fail closed when text already
            // evidenced a secret. Without extracted text there is no signal to act on.
            return extractionMissing ? input : Suppress(input, "no_layout");
        }

        // When accessibility/extraction produced nothing, use OCR layout text as the detection
        // source so a recognisable secret on screen is still masked.
        var joinedLines = string.Join('\n', lines.Select(line => line.Text));
        if (extractionMissing)
        {
            if (lines.Count == 0 || !SensitiveContentDetector.IsHighRisk(joinedLines))
            {
                return input;
            }

            detectionText = joinedLines;
        }

        var matches = SensitiveContentDetector.Detect(detectionText);
        if (matches.Count == 0)
        {
            return input;
        }

        // Every high-risk span from the source text must be locatable in an OCR line; otherwise the
        // unmatched secret would remain readable in the persisted image.
        var uncovered = matches.Any(match =>
            !joinedLines.Contains(
                detectionText.Substring(match.Start, match.Length),
                StringComparison.OrdinalIgnoreCase));
        if (uncovered)
        {
            return Suppress(input, "unmapped");
        }

        var rectangles = lines
            .Where(line => line.Width > 0 && line.Height > 0 && SensitiveContentDetector.IsHighRisk(line.Text))
            .Select(line => new MaskRectangle(line.X, line.Y, line.Width, line.Height))
            .ToArray();
        if (rectangles.Length == 0)
        {
            return Suppress(input, "no_layout");
        }

        var masked = _masker.Mask(png, rectangles, MaskPaddingPixels);
        if (masked is null)
        {
            return Suppress(input, "mask_failed");
        }

        return (input with { ScreenshotPng = masked }).WithMetadata(
            SensitiveMediaMetadata.MaskRectangles,
            string.Join(
                ';',
                rectangles.Select(rectangle =>
                    FormattableString.Invariant($"{rectangle.X},{rectangle.Y},{rectangle.Width},{rectangle.Height}"))));
    }

    private static ProcessingEnvelope Suppress(ProcessingEnvelope input, string reason) =>
        (input with { ScreenshotPng = null, MediaSuppressed = true })
            .WithMetadata(SensitiveMediaMetadata.MediaSuppressed, "1")
            .WithMetadata(SensitiveMediaMetadata.FallbackReason, reason);
}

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
