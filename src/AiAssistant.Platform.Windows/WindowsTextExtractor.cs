using AiAssistant.Application.Imaging;
using AiAssistant.Application.Ports;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Platform.Windows.Accessibility;

namespace AiAssistant.Platform.Windows;

/// <summary>
/// Accessibility-first text extractor. A window's accessible tree is read first — UI Automation for
/// composited renderers such as browsers and Electron apps, Win32 child controls otherwise — and the local
/// OCR recognizer is only used when the tree yields no text (implementation.md S2.3).
/// </summary>
public sealed class WindowsTextExtractor(
    IImageOcrRecognizer? ocr = null,
    IAccessibilityTextReader? accessibilityReader = null) : ITextExtractor
{
    /// <summary>Same ceiling the Win32 path always had; one event never carries more screen text than this.</summary>
    public const int MaxAccessibleCharacters = 2048;

    private readonly IAccessibilityTextReader _accessibility =
        accessibilityReader ?? new WindowsAccessibilityTextReader();

    public CapabilityState AccessibilityCapability => OperatingSystem.IsWindows()
        ? CapabilityState.Supported(CapabilityKind.AccessibilityText, "UI Automation + Win32 控件树（排除密码框）")
        : CapabilityState.Unavailable(CapabilityKind.AccessibilityText, "Windows 无障碍仅在 Windows 主机可用");

    /// <summary>
    /// Reports the recognizer's own state: assets present means OCR really works, missing assets
    /// means the row must ask for them instead of claiming a fallback that was never wired.
    /// </summary>
    public CapabilityState OcrCapability => ocr is not null
        ? ocr.Capability
        : CapabilityState.Unavailable(
            CapabilityKind.Ocr,
            "未接入图像 OCR 兜底（无障碍文本优先可用）",
            "请重新启动应用后点击「重新检查」。");

    public async Task<ExtractedTextResult> ExtractAsync(TextExtractionRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (OperatingSystem.IsWindows() && request.WindowHandle != 0)
        {
            var accessibleText = await _accessibility
                .ReadAsync(request.WindowHandle, MaxAccessibleCharacters, ct)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(accessibleText))
            {
                return new ExtractedTextResult(accessibleText, TextExtractionMethod.AccessibilityTree, 0.95);
            }
        }

        if (ocr is not null &&
            request.ScreenshotPngBytes is { Length: > 0 } png &&
            PngCodec.TryDecodeToBgra32(png, out var bgra, out var width, out var height, out _) &&
            bgra is not null)
        {
            var ocrText = await ocr.RecognizeAsync(new ImageFrameBuffer(bgra, width, height), ct);
            if (!string.IsNullOrWhiteSpace(ocrText))
            {
                return new ExtractedTextResult(ocrText.Trim(), TextExtractionMethod.SystemOcr, 0.80);
            }
        }

        var fallbackTitle = string.IsNullOrWhiteSpace(request.WindowTitle)
            ? request.AppName
            : $"{request.AppName} - {request.WindowTitle}";

        return new ExtractedTextResult(fallbackTitle, TextExtractionMethod.None, 0.50);
    }
}
