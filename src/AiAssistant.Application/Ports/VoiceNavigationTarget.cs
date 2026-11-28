namespace AiAssistant.Application.Ports;

/// <summary>Pages voice commands can reach without the voice module referencing Avalonia.</summary>
public enum VoiceNavigationTarget
{
    Timeline = 0,
    Search = 1,
    DailyReports = 2,
    WeeklyReports = 3,
    Capture = 4,
    Voice = 5,
    Data = 6,
    Diagnostics = 7
}
