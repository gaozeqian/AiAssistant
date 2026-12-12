using CommunityToolkit.Mvvm.ComponentModel;

namespace AiAssistant.Desktop.Dialogs;

/// <summary>Mutable form state for <see cref="PromptDialogWindow"/>; the request itself stays immutable.</summary>
public sealed class PromptDialogViewModel : ObservableObject
{
    private readonly DialogPromptRequest _request;
    private string _input;
    private bool _acknowledged;

    public PromptDialogViewModel(DialogPromptRequest request)
    {
        _request = request ?? throw new ArgumentNullException(nameof(request));
        _input = request.InitialValue;
    }

    public string Title => _request.Title;

    public string Message => _request.Message;

    public string Label => _request.Label;

    public string Placeholder => _request.Placeholder;

    public string ConfirmText => _request.ConfirmText;

    public string CancelText => _request.CancelText;

    public bool Destructive => _request.Destructive;

    public bool IsReadOnly => _request.IsReadOnly;

    public string? AcknowledgementText => _request.AcknowledgementText;

    public bool HasAcknowledgement => !string.IsNullOrWhiteSpace(AcknowledgementText);

    public bool Acknowledged
    {
        get => _acknowledged;
        set
        {
            if (SetProperty(ref _acknowledged, value))
            {
                OnPropertyChanged(nameof(CanConfirm));
            }
        }
    }

    public string Input
    {
        get => _input;
        set
        {
            if (SetProperty(ref _input, value))
            {
                OnPropertyChanged(nameof(CanConfirm));
                OnPropertyChanged(nameof(ValidationText));
                OnPropertyChanged(nameof(ShowValidation));
            }
        }
    }

    public bool CanConfirm
    {
        get
        {
            if (HasAcknowledgement && !Acknowledged)
            {
                return false;
            }

            if (_request.IsReadOnly)
            {
                return true;
            }

            if (_request.RequireInput && string.IsNullOrWhiteSpace(Input))
            {
                return false;
            }

            return _request.RequiredText is null ||
                   string.Equals(Input.Trim(), _request.RequiredText, StringComparison.Ordinal);
        }
    }

    public string ValidationText
    {
        get
        {
            if (_request.IsReadOnly)
            {
                return string.Empty;
            }

            if (HasAcknowledgement && !Acknowledged)
            {
                return string.Empty;
            }

            if (_request.RequireInput && string.IsNullOrWhiteSpace(Input))
            {
                return "请输入内容后继续。";
            }

            if (_request.RequiredText is { } required &&
                !string.Equals(Input.Trim(), required, StringComparison.Ordinal))
            {
                return $"输入「{required}」以继续。";
            }

            return string.Empty;
        }
    }

    public bool ShowValidation => ValidationText.Length > 0;
}
