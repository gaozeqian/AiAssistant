namespace AiAssistant.Application.Ports;

/// <summary>
/// One recognized text line with its axis-aligned box in original screenshot pixels. Only OCR
/// implementations that can report layout return these; accessibility-only paths leave the list empty.
/// </summary>
public sealed record OcrTextLine(
    string Text,
    int X,
    int Y,
    int Width,
    int Height,
    double Confidence);
