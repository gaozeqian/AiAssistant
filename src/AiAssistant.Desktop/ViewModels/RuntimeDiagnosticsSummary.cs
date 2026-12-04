namespace AiAssistant.Desktop.ViewModels;

/// <summary>
/// Read-only runtime facts resolved once at startup, mostly from environment variables that
/// deliberately have no editable control. The diagnostics page shows them so support can read the
/// effective state without asking the user to inspect a shell. Paths are reduced to their source
/// (custom / data directory / bundled) to keep the "no full paths in diagnostics" promise.
/// </summary>
public sealed record RuntimeDiagnosticsSummary(
    string CaptureCadenceText,
    string? DisplayBackendText,
    string AsrTuningText,
    string AsrModelSourceText)
{
    public bool HasDisplayBackend => !string.IsNullOrWhiteSpace(DisplayBackendText);
}
