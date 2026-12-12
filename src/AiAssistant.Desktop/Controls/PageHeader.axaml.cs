using Avalonia;
using Avalonia.Controls;

namespace AiAssistant.Desktop.Controls;

/// <summary>
/// Shared workspace header: page title, one-line subtitle and a right-aligned action host.
/// The settings and diagnostics windows use the same component so every screen opens the same way.
/// </summary>
public sealed partial class PageHeader : UserControl
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<PageHeader, string?>(nameof(Title));

    public static readonly StyledProperty<string?> SubtitleProperty =
        AvaloniaProperty.Register<PageHeader, string?>(nameof(Subtitle));

    public static readonly StyledProperty<object?> ActionsProperty =
        AvaloniaProperty.Register<PageHeader, object?>(nameof(Actions));

    public PageHeader()
    {
        InitializeComponent();
    }

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Subtitle
    {
        get => GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    /// <summary>Buttons or a toolbar placed on the trailing edge; keeps the header source-agnostic.</summary>
    public object? Actions
    {
        get => GetValue(ActionsProperty);
        set => SetValue(ActionsProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == TitleProperty)
        {
            TitleText.Text = Title;
        }
        else if (change.Property == SubtitleProperty)
        {
            SubtitleText.Text = Subtitle;
            SubtitleText.IsVisible = !string.IsNullOrWhiteSpace(Subtitle);
        }
        else if (change.Property == ActionsProperty)
        {
            ActionsHost.Content = Actions;
        }
    }
}
