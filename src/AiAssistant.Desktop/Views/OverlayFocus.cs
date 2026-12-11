using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AiAssistant.Desktop.Views;

/// <summary>
/// Keeps the keyboard inside a layer that covers the window (shortcut help, first-run wizard).
/// </summary>
/// <remarks>
/// <para>
/// A covering <c>Border</c> only hides the controls underneath; they stay in the tab order. Measured
/// on the real shell before this behaviour existed: with the shortcut sheet open, every Tab press
/// moved focus to a header button behind the scrim, and the sheet's own 「关闭」 button was
/// reachable only after tabbing through the whole window.
/// </para>
/// <para>
/// Attach <c>OverlayFocus.IsOpen</c> to the layer and bind it to the same property as
/// <c>IsVisible</c>. Opening moves focus to the first focusable control inside the layer and makes
/// Tab / Shift+Tab cycle within it; closing returns focus to the control that had it before.
/// </para>
/// </remarks>
public sealed class OverlayFocus
{
    private OverlayFocus()
    {
    }

    /// <summary>True while the layer is shown and should own the keyboard focus.</summary>
    public static readonly AttachedProperty<bool> IsOpenProperty =
        AvaloniaProperty.RegisterAttached<OverlayFocus, Control, bool>("IsOpen");

    // Stored on the layer so two overlays never restore the same control into each other.
    private static readonly AttachedProperty<Control?> ReturnTargetProperty =
        AvaloniaProperty.RegisterAttached<OverlayFocus, Control, Control?>("ReturnTarget");

    static OverlayFocus()
    {
        IsOpenProperty.Changed.AddClassHandler<Control>(OnIsOpenChanged);
    }

    public static bool GetIsOpen(Control control) => control.GetValue(IsOpenProperty);

    public static void SetIsOpen(Control control, bool value) => control.SetValue(IsOpenProperty, value);

    private static void OnIsOpenChanged(Control layer, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            Open(layer);
        }
        else
        {
            Restore(layer);
        }
    }

    private static void Open(Control layer)
    {
        // Tab cycles inside the layer instead of walking out to the controls it covers.
        KeyboardNavigation.SetTabNavigation(layer, KeyboardNavigationMode.Cycle);

        // IsVisible is bound to the same source and may still be propagating, so the first
        // focusable descendant is resolved one tick later, once the tree reflects the new state.
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!layer.IsEffectivelyVisible)
                {
                    return;
                }

                var focused = TopLevel.GetTopLevel(layer)?.FocusManager?.GetFocusedElement();
                if (focused is Control previous && previous != layer && !IsInside(layer, previous))
                {
                    layer.SetValue(ReturnTargetProperty, previous);
                }

                var first = layer.GetVisualDescendants().OfType<Control>()
                    .FirstOrDefault(control => control.Focusable && control.IsEffectivelyEnabled && control.IsEffectivelyVisible);
                first?.Focus(NavigationMethod.Tab);
            },
            DispatcherPriority.Background);
    }

    private static void Restore(Control layer)
    {
        var previous = layer.GetValue(ReturnTargetProperty);
        layer.ClearValue(ReturnTargetProperty);
        if (previous is null || TopLevel.GetTopLevel(previous) is null || !previous.IsEffectivelyVisible)
        {
            return;
        }

        previous.Focus(NavigationMethod.Tab);
    }

    private static bool IsInside(Control layer, Control candidate) =>
        candidate == layer || layer.GetVisualDescendants().Contains(candidate);
}
