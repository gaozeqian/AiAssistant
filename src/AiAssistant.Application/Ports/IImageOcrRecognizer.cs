using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;

namespace AiAssistant.Application.Ports;

/// <summary>
/// Image-to-text OCR fallback used when the accessibility tree yields nothing.
/// Implementations stay replaceable; missing model assets only degrade OCR, never text capture.
/// </summary>
public interface IImageOcrRecognizer
{
    CapabilityState Capability { get; }

    Task<string?> RecognizeAsync(ImageFrameBuffer frame, CancellationToken ct);

    /// <summary>
    /// Recognizes text together with pixel boxes. The default returns no layout so an older
    /// implementation keeps compiling; sensitive-media masking then fails closed instead of
    /// guessing where a sensitive value sits in the image.
    /// </summary>
    Task<IReadOnlyList<OcrTextLine>> RecognizeLinesAsync(ImageFrameBuffer frame, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<OcrTextLine>>([]);
}
