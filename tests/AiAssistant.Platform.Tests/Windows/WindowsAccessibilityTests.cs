using System.Diagnostics;
using AiAssistant.Application.Ports;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Platform.Windows;
using AiAssistant.Platform.Windows.Accessibility;

namespace AiAssistant.Platform.Tests;

/// <summary>
/// Contract of the accessibility-first Windows path: composited renderers (browsers, Electron) go to UI
/// Automation, classic windows keep the cheap Win32 read, an empty tree still falls back to OCR, and a
/// wedged UIA call can never stall the capture loop.
/// </summary>
[Trait("Category", "Unit")]
[Trait("OS", "Windows")]
public sealed class WindowsAccessibilityTests
{
    [Fact]
    public void TextBuilder_CollapsesWhitespaceDeduplicatesAndHonoursTheBudget()
    {
        var builder = new AccessibilityTextBuilder(maxCharacters: 8, maxPartLength: 512);
        builder.Add("  页面\n标题 ");
        builder.Add("页面 标题");
        builder.Add("x");
        builder.Add(null);
        builder.Add("第二个片段");

        Assert.Equal("页面 标题 | 第二个片段", builder.Build());
        Assert.True(builder.IsFull);
    }

    [Fact]
    public void TextBuilder_TruncatesOneOversizedFragment()
    {
        var builder = new AccessibilityTextBuilder(maxCharacters: 2048, maxPartLength: 4);
        builder.Add("abcdefgh");

        Assert.Equal("abcd", builder.Build());
        Assert.False(builder.IsEmpty);
    }

    [Fact]
    public async Task Router_SendsCompositedRenderersStraightToUia()
    {
        var legacy = new RecordingReader("win32 child text");
        var uia = new RecordingReader("page text");
        var reader = new WindowsAccessibilityTextReader(_ => "Chrome_WidgetWin_1", legacy, uia);

        var text = await reader.ReadAsync(0x1234, 2048, CancellationToken.None);

        Assert.Equal("page text", text);
        Assert.Equal(0, legacy.Calls);
        Assert.Equal(1, uia.Calls);
    }

    [Fact]
    public async Task Router_PrefersTheCheapWin32ReadForClassicWindows()
    {
        var legacy = new RecordingReader("win32 child text");
        var uia = new RecordingReader("page text");
        var reader = new WindowsAccessibilityTextReader(_ => "Notepad", legacy, uia);

        var text = await reader.ReadAsync(0x1234, 2048, CancellationToken.None);

        Assert.Equal("win32 child text", text);
        Assert.Equal(0, uia.Calls);
    }

    [Fact]
    public async Task Router_FallsBackToUiaWhenWin32PublishesNothing()
    {
        var legacy = new RecordingReader(null);
        var uia = new RecordingReader("page text");
        var reader = new WindowsAccessibilityTextReader(_ => "CustomClass", legacy, uia);

        var text = await reader.ReadAsync(0x1234, 2048, CancellationToken.None);

        Assert.Equal("page text", text);
        Assert.Equal(1, legacy.Calls);
        Assert.Equal(1, uia.Calls);
    }

    [Fact]
    public async Task Extractor_PrefersAccessibleTextAndNeverSpendsOcr()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The window-handle branch only runs on Windows.");
        var ocr = new CountingOcr("ocr text");
        var extractor = new WindowsTextExtractor(ocr, new RecordingReader("accessible text"));

        var result = await extractor.ExtractAsync(
            new TextExtractionRequest(0x1234, "Chrome", "Page title", null),
            CancellationToken.None);

        Assert.Equal(TextExtractionMethod.AccessibilityTree, result.Method);
        Assert.Equal("accessible text", result.Text);
        Assert.Equal(0, ocr.Calls);
    }

    [Fact]
    public async Task Extractor_FallsBackToOcrWhenTheTreeIsEmpty()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The window-handle branch only runs on Windows.");
        var ocr = new CountingOcr("ocr text");
        var extractor = new WindowsTextExtractor(ocr, new RecordingReader(null));
        var screenshot = PngEncoder.EncodeBgra32(new byte[4 * 4 * 4], 4, 4, 4 * 4);

        var result = await extractor.ExtractAsync(
            new TextExtractionRequest(0x1234, "Canvas", "Drawing", screenshot),
            CancellationToken.None);

        Assert.Equal(TextExtractionMethod.SystemOcr, result.Method);
        Assert.Equal(1, ocr.Calls);
    }

    [Fact]
    public async Task Extractor_FallsBackToWindowTitleWhenNothingIsReadable()
    {
        var extractor = new WindowsTextExtractor(null, new RecordingReader(null));

        var result = await extractor.ExtractAsync(
            new TextExtractionRequest(0, "App", "Title", null),
            CancellationToken.None);

        Assert.Equal(TextExtractionMethod.None, result.Method);
        Assert.Equal("App - Title", result.Text);
    }

    [Fact]
    public async Task UiaReader_ReturnsTextWhenTheWalkCompletes()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "UI Automation interop only runs on Windows.");
        var reader = new UiaAccessibilityTextReader(
            textWalker: (_, _) => "page text",
            primer: _ => false);

        var text = await reader.ReadAsync(0x1234, 2048, CancellationToken.None);

        Assert.Equal("page text", text);
    }

    [Fact]
    public async Task UiaReader_TimeoutDegradesToOcrAndRefusesToStackWedgedThreads()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "UI Automation interop only runs on Windows.");
        var reader = new UiaAccessibilityTextReader(
            textWalker: (_, _) =>
            {
                Thread.Sleep(1500);
                return "too late";
            },
            timeout: TimeSpan.FromMilliseconds(80),
            primer: _ => false);

        Assert.Null(await reader.ReadAsync(0x1234, 2048, CancellationToken.None));

        // The wedged worker still owns the channel, so the next sample must return immediately instead
        // of waiting on (or stacking) another thread. The capture loop then keeps its OCR fallback.
        var stopwatch = Stopwatch.StartNew();
        Assert.Null(await reader.ReadAsync(0x1234, 2048, CancellationToken.None));
        stopwatch.Stop();

        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromMilliseconds(500),
            $"the second read took {stopwatch.ElapsedMilliseconds} ms; it must not wait on the wedged thread");
    }

    private sealed class RecordingReader(string? text) : IAccessibilityTextReader
    {
        public int Calls { get; private set; }

        public Task<string?> ReadAsync(nint windowHandle, int maxCharacters, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(text);
        }
    }

    private sealed class CountingOcr(string text) : IImageOcrRecognizer
    {
        public int Calls { get; private set; }

        public CapabilityState Capability => CapabilityState.Supported(CapabilityKind.Ocr, "counting ocr");

        public Task<string?> RecognizeAsync(ImageFrameBuffer frame, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult<string?>(text);
        }
    }
}
