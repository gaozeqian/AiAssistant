namespace AiAssistant.Desktop.Dialogs;

/// <summary>
/// What a confirmation dialog shows. The request is UI-agnostic so view models can be tested
/// without a window; the Desktop <see cref="DialogService"/> turns it into a modal window.
/// </summary>
/// <param name="Title">Window and heading text.</param>
/// <param name="Message">Consequence of confirming, written as a complete sentence.</param>
/// <param name="ConfirmText">Label of the action that commits the change.</param>
/// <param name="CancelText">Label of the action that leaves everything unchanged.</param>
/// <param name="Destructive">True when confirming deletes data or stops capture.</param>
/// <param name="DefaultConfirm">
/// True to focus/Enter-confirm the primary action. Destructive requests should leave this false so
/// Enter chooses the safe action.
/// </param>
public sealed record DialogConfirmRequest(
    string Title,
    string Message,
    string ConfirmText = "确定",
    string CancelText = "取消",
    bool Destructive = false,
    bool DefaultConfirm = false);
