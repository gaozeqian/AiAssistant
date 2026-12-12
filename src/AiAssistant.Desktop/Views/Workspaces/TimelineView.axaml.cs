using AiAssistant.Desktop.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace AiAssistant.Desktop.Views.Workspaces;

public sealed partial class TimelineView : DesktopViewBase
{
    /// <summary>最大放大倍数：再大也只剩插值出来的像素，1280px 截图到 6 倍已足够看细节。</summary>
    private const double MaxPreviewZoom = 6;

    /// <summary>每格滚轮的缩放步长（乘性），上下滚动互为倒数，来回滚不会累积漂移。</summary>
    private const double PreviewZoomStep = 1.15;

    private static readonly Cursor PanCursor = new(StandardCursorType.SizeAll);

    private readonly ScaleTransform _previewZoom = new(1, 1);
    private readonly TranslateTransform _previewPan = new();
    private Point _panOrigin;
    private bool _isPanning;

    public TimelineView()
    {
        InitializeComponent();

        // 先缩放再平移：横向拖动 N 像素就移动 N 像素，不会被当前缩放系数放大。
        var transform = new TransformGroup();
        transform.Children.Add(_previewZoom);
        transform.Children.Add(_previewPan);
        PreviewZoomImage.RenderTransform = transform;
        PreviewZoomImage.RenderTransformOrigin = RelativePoint.Center;

        PreviewZoomLayer.PropertyChanged += OnPreviewZoomLayerPropertyChanged;
    }

    /// <summary>Compact 时列表列收窄，把宽度让给右侧事件详情（长标题需要更多排版宽度）。</summary>
    protected override void OnCompactChanged(bool compact) =>
        LayoutGrid.ColumnDefinitions[0].Width = SidebarWidth(compact);

    /// <summary>方向键移动列表选择，Enter 把焦点送进右侧详情，键盘可完成回看。</summary>
    private void OnEventListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not TimelineViewModel { HasSelectedEvent: true })
        {
            return;
        }

        DetailScroll.Focus();
        e.Handled = true;
    }

    /// <summary>
    /// 每次打开都回到 100%（上一张图的缩放/平移不能带到下一张上），并把键盘焦点移进遮罩：
    /// 点缩略图打开时焦点可能还停在窗口上，只有在遮罩内部，Esc 才能冒泡到本控件的 KeyBinding。
    /// </summary>
    private void OnPreviewZoomLayerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != IsVisibleProperty)
        {
            return;
        }

        if (PreviewZoomLayer.IsVisible)
        {
            ResetPreviewZoom();
            PreviewZoomCloseButton.Focus();
        }
        else
        {
            PreviewZoomOpenButton.Focus();
        }
    }

    private void OnPreviewThumbnailPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (PreviewZoomLayer.DataContext is TimelineViewModel timeline)
        {
            timeline.OpenPreviewZoomCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnPreviewZoomPointerWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y == 0)
        {
            return;
        }

        var next = Math.Clamp(
            _previewZoom.ScaleX * (e.Delta.Y > 0 ? PreviewZoomStep : 1 / PreviewZoomStep),
            1,
            MaxPreviewZoom);
        e.Handled = true;
        if (Math.Abs(next - _previewZoom.ScaleX) < 0.001)
        {
            return;
        }

        _previewZoom.ScaleX = next;
        _previewZoom.ScaleY = next;
        if (next <= 1)
        {
            // 回到适应窗口就没有可平移的余量，平移量必须归零，否则图会停在偏心的位置。
            _previewPan.X = 0;
            _previewPan.Y = 0;
        }

        UpdatePreviewZoomReadout();
    }

    private void OnPreviewZoomPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_previewZoom.ScaleX <= 1 || !e.GetCurrentPoint(PreviewZoomViewport).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _isPanning = true;
        _panOrigin = e.GetPosition(PreviewZoomViewport);
        PreviewZoomImage.Cursor = PanCursor;
        e.Pointer.Capture(PreviewZoomImage);
        e.Handled = true;
    }

    private void OnPreviewZoomPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isPanning)
        {
            return;
        }

        var current = e.GetPosition(PreviewZoomViewport);
        _previewPan.X += current.X - _panOrigin.X;
        _previewPan.Y += current.Y - _panOrigin.Y;
        _panOrigin = current;
        e.Handled = true;
    }

    private void OnPreviewZoomPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isPanning)
        {
            return;
        }

        EndPan();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnPreviewZoomPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => EndPan();

    private void EndPan()
    {
        _isPanning = false;
        PreviewZoomImage.Cursor = null;
    }

    private void ResetPreviewZoom()
    {
        EndPan();
        _panOrigin = default;
        _previewZoom.ScaleX = 1;
        _previewZoom.ScaleY = 1;
        _previewPan.X = 0;
        _previewPan.Y = 0;
        UpdatePreviewZoomReadout();
    }

    private void UpdatePreviewZoomReadout() => PreviewZoomReadout.Text = $"{_previewZoom.ScaleX * 100:0}%";
}
