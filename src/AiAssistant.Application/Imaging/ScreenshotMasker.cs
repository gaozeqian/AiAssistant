using AiAssistant.Application.Diagnostics;

namespace AiAssistant.Application.Imaging;

/// <summary>Axis-aligned pixel rectangle before padding and clamping.</summary>
public readonly record struct MaskRectangle(int X, int Y, int Width, int Height);

public interface IScreenshotMasker
{
    /// <summary>Returns a re-encoded PNG with black rectangles, or null when masking cannot be guaranteed.</summary>
    byte[]? Mask(ReadOnlySpan<byte> png, IReadOnlyList<MaskRectangle> rectangles, int padding);
}

/// <summary>
/// Fills sensitive regions with opaque black and re-encodes the PNG. Any decode/encode failure
/// returns null so the caller can fail closed (withhold the screenshot) instead of storing the
/// original bytes.
/// </summary>
public sealed class ScreenshotMasker : IScreenshotMasker
{
    public byte[]? Mask(ReadOnlySpan<byte> png, IReadOnlyList<MaskRectangle> rectangles, int padding)
    {
        ArgumentNullException.ThrowIfNull(rectangles);
        if (rectangles.Count == 0)
        {
            return null;
        }

        try
        {
            if (!PngCodec.TryDecodeToBgra32(png, out var pixels, out var width, out var height, out _) ||
                pixels is null)
            {
                return null;
            }

            var safePadding = Math.Clamp(padding, 0, 64);
            foreach (var rectangle in rectangles)
            {
                var left = Math.Clamp(rectangle.X - safePadding, 0, width - 1);
                var top = Math.Clamp(rectangle.Y - safePadding, 0, height - 1);
                var right = Math.Clamp(rectangle.X + rectangle.Width + safePadding, left + 1, width);
                var bottom = Math.Clamp(rectangle.Y + rectangle.Height + safePadding, top + 1, height);

                for (var y = top; y < bottom; y++)
                {
                    var row = y * width * 4;
                    for (var x = left; x < right; x++)
                    {
                        var index = row + x * 4;
                        pixels[index] = 0;
                        pixels[index + 1] = 0;
                        pixels[index + 2] = 0;
                        pixels[index + 3] = 255;
                    }
                }
            }

            return PngCodec.EncodeBgra32(pixels, width, height);
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException or InvalidOperationException or IOException)
        {
            SuppressedExceptionLog.Trace("Application.ScreenshotMasker.Mask", ex);
            return null;
        }
    }
}
