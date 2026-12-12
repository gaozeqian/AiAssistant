namespace AiAssistant.Desktop.Dialogs;

/// <summary>
/// Text-input confirmation for destructive actions that need a typed acknowledgement (for example
/// clearing all local data) or a secret that must be entered rather than shown.
/// </summary>
public sealed record DialogPromptRequest(
    string Title,
    string Message,
    string Label,
    string Placeholder = "",
    string InitialValue = "",
    string? RequiredText = null,
    bool RequireInput = false,
    string ConfirmText = "确定",
    string CancelText = "取消",
    bool Destructive = false,
    bool DefaultConfirm = false,
    bool IsReadOnly = false,
    string? AcknowledgementText = null);
