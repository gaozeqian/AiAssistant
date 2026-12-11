using AiAssistant.Application.Imaging;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Processing;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiAssistant.Processing.Tests;

[Trait("Category", "Unit")]
public sealed class SensitiveMediaTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Detector_FlagsHighRiskCategories_ButNotContactHeuristics()
    {
        const string sensitive =
            "password=Sup3rSecret! api_key=sk-abcdefghijklmnopqrstuvwxyz012345 " +
            "card 4111 1111 1111 1111 id 11010519491231002X";
        var matches = SensitiveContentDetector.Detect(sensitive);

        Assert.Contains(matches, match => match.Category == SensitiveCategory.Credential);
        Assert.Contains(matches, match => match.Category == SensitiveCategory.ApiKey);
        Assert.Contains(matches, match => match.Category == SensitiveCategory.PaymentCard);
        Assert.Contains(matches, match => match.Category == SensitiveCategory.IdentityDocument);

        Assert.False(SensitiveContentDetector.IsHighRisk("联系 test@example.com 手机 13800138000"));
        Assert.False(SensitiveContentDetector.IsHighRisk("卡号 4111 1111 1111 1112"));
        Assert.False(SensitiveContentDetector.IsHighRisk("今天完成了架构评审与发布。"));
    }

    [Fact]
    public void Redactor_RemovesLuhnValidCard_ButKeepsInvalidNumber()
    {
        var result = new SensitiveDataRedactor().Redact(
            "付款卡 4111 1111 1111 1111，无效 4111 1111 1111 1112");

        Assert.Contains("[REDACTED_CARD]", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("4111 1111 1111 1111", result.Text, StringComparison.Ordinal);
        Assert.Contains("4111 1111 1111 1112", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Masker_BlacksPaddedRegion_AndLeavesOtherPixels()
    {
        var png = WhitePng(120, 80);

        var masked = new ScreenshotMasker().Mask(
            png,
            [new MaskRectangle(30, 20, 20, 10)],
            padding: 2);

        Assert.NotNull(masked);
        var (pixels, width, _) = Decode(masked!);
        AssertPixel(pixels, width, 32, 22, black: true);
        AssertPixel(pixels, width, Math.Clamp(30 - 2, 0, 119), 18, black: true);
        AssertPixel(pixels, width, 5, 5, black: false);
        AssertPixel(pixels, width, 60, 40, black: false);
    }

    [Fact]
    public async Task Stage_MasksOnlySensitiveLines_AndRecordsRectangles()
    {
        var png = WhitePng(200, 100);
        var ocr = new FakeLayoutOcr(
        [
            new OcrTextLine("password=Sup3rSecret!", 20, 10, 160, 20, 0.95),
            new OcrTextLine("普通的工作笔记", 20, 50, 80, 20, 0.9)
        ]);
        var stage = new SensitiveMediaStage(ocr);
        var envelope = Envelope("password=Sup3rSecret!", png);

        var output = await stage.ProcessAsync(envelope, CancellationToken.None);

        Assert.False(output.MediaSuppressed);
        Assert.NotNull(output.ScreenshotPng);
        Assert.NotEqual(png, output.ScreenshotPng);
        Assert.Equal("20,10,160,20", output.Metadata[SensitiveMediaMetadata.MaskRectangles]);

        var (pixels, width, _) = Decode(output.ScreenshotPng!);
        AssertPixel(pixels, width, 25, 15, black: true);
        AssertPixel(pixels, width, 25, 55, black: false);
    }

    [Fact]
    public async Task Stage_SuppressesScreenshot_WhenLayoutIsUnavailable()
    {
        var png = WhitePng(60, 60);
        var stage = new SensitiveMediaStage(new FakeLayoutOcr([]));

        var output = await stage.ProcessAsync(Envelope("api_key=abc123", png), CancellationToken.None);

        Assert.True(output.MediaSuppressed);
        Assert.Null(output.ScreenshotPng);
        Assert.Equal("1", output.Metadata[SensitiveMediaMetadata.MediaSuppressed]);
        Assert.Equal("unmapped", output.Metadata[SensitiveMediaMetadata.FallbackReason]);
    }

    [Fact]
    public async Task Stage_UsesOcrTextWhenExtractionMissing()
    {
        var png = WhitePng(160, 80);
        var ocr = new FakeLayoutOcr(
            [new OcrTextLine("card 4111 1111 1111 1111", 10, 10, 120, 18, 0.9)]);
        var stage = new SensitiveMediaStage(ocr);

        var output = await stage.ProcessAsync(Envelope(string.Empty, png), CancellationToken.None);

        Assert.False(output.MediaSuppressed);
        Assert.NotNull(output.ScreenshotPng);
        Assert.Equal("10,10,120,18", output.Metadata[SensitiveMediaMetadata.MaskRectangles]);
    }

    [Fact]
    public async Task Stage_Suppresses_WhenOnlyPartOfSensitiveTextIsLocatable()
    {
        var png = WhitePng(200, 80);
        var ocr = new FakeLayoutOcr(
            [new OcrTextLine("password=Sup3rSecret!", 10, 10, 160, 18, 0.9)]);
        var stage = new SensitiveMediaStage(ocr);
        var envelope = Envelope("password=Sup3rSecret! api_key=abc123", png);

        var output = await stage.ProcessAsync(envelope, CancellationToken.None);

        Assert.True(output.MediaSuppressed);
        Assert.Null(output.ScreenshotPng);
        Assert.Equal("unmapped", output.Metadata[SensitiveMediaMetadata.FallbackReason]);
    }

    [Fact]
    public async Task Stage_SuppressesScreenshot_WhenMaskingFails()
    {
        var png = WhitePng(60, 60);
        var ocr = new FakeLayoutOcr([new OcrTextLine("api_key=abc123", 5, 5, 40, 12, 0.9)]);
        var stage = new SensitiveMediaStage(ocr, new FailingMasker());

        var output = await stage.ProcessAsync(Envelope("api_key=abc123", png), CancellationToken.None);

        Assert.True(output.MediaSuppressed);
        Assert.Null(output.ScreenshotPng);
        Assert.Equal("mask_failed", output.Metadata[SensitiveMediaMetadata.FallbackReason]);
    }

    [Fact]
    public async Task Stage_LeavesScreenshot_WhenTextIsNotHighRisk()
    {
        var png = WhitePng(40, 40);
        var stage = new SensitiveMediaStage(new FakeLayoutOcr([]));

        var output = await stage.ProcessAsync(Envelope("普通工作笔记", png), CancellationToken.None);

        Assert.False(output.MediaSuppressed);
        Assert.Same(png, output.ScreenshotPng);
    }

    [Fact]
    public async Task Stage_RespectsDisabledToggle()
    {
        var png = WhitePng(40, 40);
        var stage = new SensitiveMediaStage(new FakeLayoutOcr([]), isMaskingEnabled: () => false);

        var output = await stage.ProcessAsync(Envelope("password=secret1", png), CancellationToken.None);

        Assert.False(output.MediaSuppressed);
        Assert.Same(png, output.ScreenshotPng);
    }

    [Fact]
    public async Task Pipeline_ReturnsMaskedMediaFromEnrichWithMedia()
    {
        var png = WhitePng(120, 60);
        var ocr = new FakeLayoutOcr([new OcrTextLine("password=Sup3rSecret!", 10, 10, 90, 16, 0.95)]);
        var pipeline = new ProcessingPipeline(
            [new SensitiveMediaStage(ocr)],
            NullLogger<ProcessingPipeline>.Instance);
        var raw = CreateEvent("evt-secret", "password=Sup3rSecret!");

        var result = await pipeline.EnrichWithMediaAsync(
            new EventProcessingRequest(raw, png),
            CancellationToken.None);

        Assert.False(result.MediaSuppressed);
        Assert.NotNull(result.ScreenshotPng);
        Assert.NotEqual(png, result.ScreenshotPng);
        Assert.True(result.Event.Metadata.ContainsKey(SensitiveMediaMetadata.MaskRectangles));
    }

    private static ProcessingEnvelope Envelope(string text, byte[] png) =>
        ProcessingEnvelope.FromRequest(new EventProcessingRequest(CreateEvent("evt-1", text), png));

    private static ActivityEvent CreateEvent(string id, string text) =>
        new(
            id,
            OccurredTimestamp.FromInstant(BaseUtc, TimeZoneInfo.Utc),
            SourceKind.ScreenFrame,
            "App",
            "Window",
            extractedText: text);

    private static byte[] WhitePng(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)255);
        return PngCodec.EncodeBgra32(pixels, width, height);
    }

    private static (byte[] Pixels, int Width, int Height) Decode(byte[] png)
    {
        Assert.True(PngCodec.TryDecodeToBgra32(png, out var pixels, out var width, out var height, out _));
        Assert.NotNull(pixels);
        return (pixels!, width, height);
    }

    private static void AssertPixel(byte[] pixels, int width, int x, int y, bool black)
    {
        var index = ((y * width) + x) * 4;
        if (black)
        {
            Assert.Equal(0, pixels[index]);
            Assert.Equal(0, pixels[index + 1]);
            Assert.Equal(0, pixels[index + 2]);
            Assert.Equal(255, pixels[index + 3]);
        }
        else
        {
            Assert.Equal(255, pixels[index]);
            Assert.Equal(255, pixels[index + 1]);
            Assert.Equal(255, pixels[index + 2]);
        }
    }

    private sealed class FakeLayoutOcr(IReadOnlyList<OcrTextLine> lines) : IImageOcrRecognizer
    {
        public CapabilityState Capability =>
            CapabilityState.Supported(CapabilityKind.Ocr, "fake layout OCR");

        public Task<string?> RecognizeAsync(ImageFrameBuffer frame, CancellationToken ct) =>
            Task.FromResult<string?>(string.Join('\n', lines.Select(line => line.Text)));

        public Task<IReadOnlyList<OcrTextLine>> RecognizeLinesAsync(
            ImageFrameBuffer frame,
            CancellationToken ct) => Task.FromResult(lines);
    }

    private sealed class FailingMasker : IScreenshotMasker
    {
        public byte[]? Mask(ReadOnlySpan<byte> png, IReadOnlyList<MaskRectangle> rectangles, int padding) =>
            null;
    }
}
