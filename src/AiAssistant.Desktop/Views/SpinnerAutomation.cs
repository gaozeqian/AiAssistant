using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AiAssistant.Desktop.Views;

/// <summary>
/// Gives the text editor inside a <see cref="NumericUpDown"/> the same accessible name as the
/// spinner itself.
/// </summary>
/// <remarks>
/// <para>
/// Keyboard focus lands on the editor, not on the spinner, while the accessible name is declared on
/// the spinner. Without this copy a screen reader announces every numeric field as a bare "编辑框".
/// </para>
/// <para>
/// Enabled for every spinner from the shared style sheet, so a page only has to name the spinner.
/// The editor is created with the control template, which is why the copy waits for the first
/// layout pass and repeats when the spinner's name changes.
/// </para>
/// </remarks>
public sealed class SpinnerAutomation
{
    /// <summary>Set to true to forward the spinner's accessible name to its inner editor.</summary>
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<SpinnerAutomation, NumericUpDown, bool>("IsEnabled");

    private SpinnerAutomation()
    {
    }

    static SpinnerAutomation()
    {
        IsEnabledProperty.Changed.AddClassHandler<NumericUpDown>(OnIsEnabledChanged);
        AutomationProperties.NameProperty.Changed.AddClassHandler<NumericUpDown>(OnNameChanged);
    }

    public static bool GetIsEnabled(NumericUpDown spinner) => spinner.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(NumericUpDown spinner, bool value) => spinner.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(NumericUpDown spinner, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.NewValue is not true)
        {
            return;
        }

        spinner.Loaded += OnSpinnerLoaded;
        CopyName(spinner);
    }

    private static void OnNameChanged(NumericUpDown spinner, AvaloniaPropertyChangedEventArgs change) => CopyName(spinner);

    private static void OnSpinnerLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is NumericUpDown spinner)
        {
            CopyName(spinner);
        }
    }

    private static void CopyName(NumericUpDown spinner)
    {
        if (spinner.GetValue(IsEnabledProperty) is not true)
        {
            return;
        }

        var name = AutomationProperties.GetName(spinner);
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        // The editor exists only after the template has been applied and laid out.
        Dispatcher.UIThread.Post(
            () =>
            {
                var editor = spinner.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
                if (editor is not null)
                {
                    AutomationProperties.SetName(editor, name);
                }
            },
            DispatcherPriority.Background);
    }
}
