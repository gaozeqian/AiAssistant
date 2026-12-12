using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;

namespace AiAssistant.Desktop.Controls;

/// <summary>Severity of a <see cref="Banner"/>; drives colour, automation live setting and optional icon.</summary>
public enum BannerSeverity
{
    Info,
    Success,
    Warning,
    Danger,
}

/// <summary>
/// Shared inline message. Errors use Assertive so screen readers announce them immediately;
/// informational and success messages use Polite and never interrupt the current reading.
/// </summary>
public sealed partial class Banner : UserControl
{
    public static readonly StyledProperty<string?> MessageProperty =
        AvaloniaProperty.Register<Banner, string?>(nameof(Message));

    public static readonly StyledProperty<BannerSeverity> SeverityProperty =
        AvaloniaProperty.Register<Banner, BannerSeverity>(nameof(Severity));

    public static readonly StyledProperty<object?> IconProperty =
        AvaloniaProperty.Register<Banner, object?>(nameof(Icon));

    public static readonly StyledProperty<object?> ActionProperty =
        AvaloniaProperty.Register<Banner, object?>(nameof(Action));

    public Banner()
    {
        InitializeComponent();
        ApplySeverity();
    }

    public string? Message
    {
        get => GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    public BannerSeverity Severity
    {
        get => GetValue(SeverityProperty);
        set => SetValue(SeverityProperty, value);
    }

    public object? Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public object? Action
    {
        get => GetValue(ActionProperty);
        set => SetValue(ActionProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == MessageProperty)
        {
            MessageText.Text = Message;
            IsVisible = !string.IsNullOrWhiteSpace(Message);
        }
        else if (change.Property == SeverityProperty)
        {
            ApplySeverity();
        }
        else if (change.Property == IconProperty)
        {
            IconHost.Content = Icon;
            IconHost.IsVisible = Icon is not null;
        }
        else if (change.Property == ActionProperty)
        {
            ActionHost.Content = Action;
            ActionHost.IsVisible = Action is not null;
        }
    }

    private void ApplySeverity()
    {
        BannerBorder.Classes.Remove("info");
        BannerBorder.Classes.Remove("success");
        BannerBorder.Classes.Remove("warning");
        BannerBorder.Classes.Remove("danger");

        var className = Severity switch
        {
            BannerSeverity.Success => "success",
            BannerSeverity.Warning => "warning",
            BannerSeverity.Danger => "danger",
            _ => "info",
        };

        BannerBorder.Classes.Add(className);
        AutomationProperties.SetLiveSetting(
            MessageText,
            Severity == BannerSeverity.Danger ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Polite);
    }
}
