using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;

namespace AiAssistant.Desktop.Views;

/// <summary>
/// Shared DatePicker polish for desktop views: keep the wheel below the picker and restyle its popup
/// buttons. DatePickerPresenter lives in the Popup's own visual tree, so Window.Styles cannot reach it.
/// </summary>
public abstract class DesktopViewBase : UserControl
{
    /// <summary>
    /// Below this width the shell switches to its compact layout: the 360px list column becomes 300
    /// and the reading pane keeps a usable measure. The window minimum (860) stays above the point
    /// where two-column card grids stop being readable.
    /// </summary>
    protected const double CompactWidthThreshold = 1100;

    /// <summary>True while the current tab content is narrower than <see cref="CompactWidthThreshold"/>.</summary>
    protected bool IsCompact { get; private set; }

    /// <summary>Called once per crossing of <see cref="CompactWidthThreshold"/>, never during init.</summary>
    protected virtual void OnCompactChanged(bool compact)
    {
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        var compact = e.NewSize.Width > 0 && e.NewSize.Width < CompactWidthThreshold;
        if (compact == IsCompact)
        {
            return;
        }

        IsCompact = compact;
        OnCompactChanged(compact);
    }

    /// <summary>Sidebar width for the master-detail tabs: 360 wide, 300 compact.</summary>
    protected static GridLength SidebarWidth(bool compact) => new(compact ? 300 : 360);

    /// <summary>
    /// Rebuilds a card grid's shape. <c>Grid.ColumnDefinitions</c> is a direct property, so the
    /// two-column/one-column switch cannot be expressed as a style and has to happen here.
    /// </summary>
    /// <param name="grid">Root card grid of the tab.</param>
    /// <param name="rows">Number of rows the current mode needs.</param>
    /// <param name="starRow">Row index that should absorb the remaining height, or -1 for all Auto.</param>
    /// <param name="twoColumns">True for the wide layout.</param>
    protected static void SetCardGridShape(Grid grid, int rows, int starRow, bool twoColumns)
    {
        grid.ColumnDefinitions.Clear();
        grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        if (twoColumns)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        }

        grid.RowDefinitions.Clear();
        for (var i = 0; i < rows; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition(i == starRow
                ? new GridLength(1, GridUnitType.Star)
                : GridLength.Auto));
        }
    }

    /// <summary>Places a card in the grid without leaving stale row/column spans behind.</summary>
    protected static void PlaceCard(Control card, int row, int column, int columnSpan, Thickness margin)
    {
        Grid.SetRow(card, row);
        Grid.SetColumn(card, column);
        Grid.SetColumnSpan(card, columnSpan);
        card.Margin = margin;
    }

    protected void OnDatePickerInitialized(object? sender, EventArgs e)
    {
        if (sender is not DatePicker picker)
        {
            return;
        }

        picker.Loaded += (_, _) =>
        {
            // Defer until the template has been applied and laid out.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                var popups = picker.GetVisualDescendants().OfType<Popup>().ToArray();
                foreach (var popup in popups)
                {
                    // Keep the wheel below its DatePicker instead of flipping over the tab strip.
                    popup.Placement = PlacementMode.Bottom;
                    popup.Opened -= OnPickerPopupOpened;
                    popup.Opened += OnPickerPopupOpened;
                }
            }, Avalonia.Threading.DispatcherPriority.Background);
        };
    }

    private void OnPickerPopupOpened(object? sender, EventArgs e)
    {
        if (sender is not Popup popup)
        {
            return;
        }

        var presenter = popup.Child?.GetVisualDescendants().OfType<DatePickerPresenter>().FirstOrDefault();
        presenter ??= popup.Child as DatePickerPresenter;
        if (presenter is null)
        {
            return;
        }

        SetButtonText(presenter, "PART_AcceptButton", "确定");
        SetButtonText(presenter, "PART_DismissButton", "取消");
        // Soft top/bottom fade so edge items don't look abruptly clipped.
        foreach (var scroll in presenter.GetVisualDescendants().OfType<ScrollViewer>())
        {
            scroll.Padding = new Avalonia.Thickness(0, 24);
        }
    }

    private static void SetButtonText(DatePickerPresenter presenter, string partName, string text)
    {
        var buttons = presenter.GetVisualDescendants().OfType<Button>().ToArray();
        var button = buttons.FirstOrDefault(candidate => candidate.Name == partName);
        if (button is not null)
        {
            button.Content = new TextBlock
            {
                Text = text,
                FontSize = DesignTokens.FontSize.Label,
                Foreground = button.Foreground,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
        }
    }
}
