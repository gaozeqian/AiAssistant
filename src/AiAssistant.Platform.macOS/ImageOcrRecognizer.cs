using AiAssistant.Application.Imaging;
using AiAssistant.Application.Ports;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Platform.macOS.Ipc;

namespace AiAssistant.Platform.macOS;

/// <summary>
/// macOS Vision OCR over the Swift helper's versioned IPC (`text.extract` with PNG bytes and no
/// Accessibility target). Powers the OCR golden-set command and any image-only extraction path,
/// independent of the accessibility tree (S4-R2).
/// </summary>
public sealed class ImageOcrRecognizer(IMacHelperSupervisor supervisor) : IImageOcrRecognizer
{
    public CapabilityState Capability => supervisor.Status == MacHelperSupervisorStatus.Healthy
        ? CapabilityState.Supported(CapabilityKind.Ocr, "Vision 文字识别（Swift Helper）")
        : CapabilityState.Degraded(
            CapabilityKind.Ocr,
            $"macOS helper {supervisor.Status}; Vision OCR unavailable",
            "请在诊断页检查 Helper 状态。");

    public async Task<string?> RecognizeAsync(ImageFrameBuffer frame, CancellationToken ct)
    {
        var extracted = await RecognizeResponseAsync(frame, ct);
        if (extracted is null)
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(extracted.Text) ? null : extracted.Text;
    }

    /// <summary>
    /// Returns Vision layout boxes when the helper reports them. An older helper omits the field;
    /// callers treat the empty list as "layout unavailable" and withhold the screenshot.
    /// </summary>
    public async Task<IReadOnlyList<OcrTextLine>> RecognizeLinesAsync(
        ImageFrameBuffer frame,
        CancellationToken ct)
    {
        var extracted = await RecognizeResponseAsync(frame, ct);
        if (extracted?.Lines is not { Count: > 0 } lines)
        {
            return [];
        }

        return lines
            .Where(line => !string.IsNullOrWhiteSpace(line.Text) && line.Width > 0 && line.Height > 0)
            .Select(line => new OcrTextLine(
                line.Text,
                line.X,
                line.Y,
                line.Width,
                line.Height,
                Math.Clamp(line.Confidence, 0.0, 1.0)))
            .ToArray();
    }

    private async Task<MacExtractedTextDto?> RecognizeResponseAsync(
        ImageFrameBuffer frame,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Width <= 0 || frame.Height <= 0 ||
            frame.Bgra32Pixels.Length < (long)frame.Width * frame.Height * 4)
        {
            return null;
        }

        var png = PngCodec.EncodeBgra32(frame.Bgra32Pixels, frame.Width, frame.Height);
        var response = await supervisor.InvokeAsync(
            new MacIpcRequest(
                string.Empty,
                MacHelperProtocol.Methods.ExtractText,
                PngBase64: Convert.ToBase64String(png)),
            ct);

        if (!response.Ok)
        {
            if (string.Equals(
                    response.ErrorCode,
                    MacHelperProtocol.ErrorCodes.Disconnected,
                    StringComparison.OrdinalIgnoreCase))
            {
                // Helper restarting: degrade to "no text" instead of failing the caller.
                return null;
            }

            // Surface real IPC-level failures instead of pretending the image had no text.
            throw new InvalidOperationException(
                $"macOS Vision OCR failed: {response.ErrorCode ?? "unknown"} {response.ErrorMessage}".Trim());
        }

        return response.ExtractedText;
    }
}
