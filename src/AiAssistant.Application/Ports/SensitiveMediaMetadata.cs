namespace AiAssistant.Application.Ports;

/// <summary>Event metadata keys written when a screenshot was masked or withheld before persistence.</summary>
public static class SensitiveMediaMetadata
{
    /// <summary>Semicolon-separated <c>x,y,width,height</c> rectangles in screenshot pixels.</summary>
    public const string MaskRectangles = "privacy.mask_rectangles";

    /// <summary><c>1</c> when sensitive content was detected and no screenshot was persisted.</summary>
    public const string MediaSuppressed = "privacy.media_suppressed";

    /// <summary>Metadata-only fallback code (<c>no_layout</c>, <c>decode_failed</c>, <c>mask_failed</c>).</summary>
    public const string FallbackReason = "privacy.masking_fallback";
}
