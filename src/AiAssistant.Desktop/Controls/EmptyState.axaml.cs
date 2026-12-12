using Avalonia;
using Avalonia.Controls;

namespace AiAssistant.Desktop.Controls;

/// <summary>
/// Shared list/document empty state: what is missing, why, and the next action.
/// The caller supplies an optional icon and action so the control stays free of navigation logic.
/// </summary>
public sealed partial class EmptyState : UserControl
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<EmptyState, string?>(nameof(Title));

    public static readonly StyledProperty<string?> DescriptionProperty =
        AvaloniaProperty.Register<EmptyState, string?>(nameof(Description));

    public static readonly StyledProperty<object?> IconProperty =
        AvaloniaProperty.Register<EmptyState, object?>(nameof(Icon));

    public static readonly StyledProperty<object?> ActionProperty =
        AvaloniaProperty.Register<EmptyState, object?>(nameof(Action));

    public EmptyState()
    {
        InitializeComponent();
    }

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Description
    {
        get => GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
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

        if (change.Property == TitleProperty)
        {
            TitleText.Text = Title;
        }
        else if (change.Property == DescriptionProperty)
        {
            DescriptionText.Text = Description;
            DescriptionText.IsVisible = !string.IsNullOrWhiteSpace(Description);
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
}
