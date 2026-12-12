using Avalonia;
using Avalonia.Controls;

namespace AiAssistant.Desktop.Views.Settings;

public sealed partial class CaptureSettingsView : DesktopViewBase
{
    public CaptureSettingsView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 宽屏两张卡并排（采集状态 | 开机与隐私），窄屏改为单列纵向堆叠：860px 窗口下两列各只剩
    /// 约 400px，170px 高的黑名单输入框与三个数字输入会被压到难以辨认。
    /// </summary>
    protected override void OnCompactChanged(bool compact)
    {
        SetCardGridShape(RootGrid, rows: compact ? 6 : 5, starRow: -1, twoColumns: !compact);

        if (compact)
        {
            var gap = new Thickness(0, 0, 0, 12);
            PlaceCard(CardCapture, 0, 0, 1, gap);
            PlaceCard(CardPrivacy, 1, 0, 1, gap);
            PlaceCard(CardTransparency, 2, 0, 1, gap);
            PlaceCard(CardChannels, 3, 0, 1, gap);
            PlaceCard(CardBlacklist, 4, 0, 1, gap);
            PlaceCard(CardAdvanced, 5, 0, 1, default);
            return;
        }

        PlaceCard(CardCapture, 0, 0, 1, new Thickness(0, 0, 8, 12));
        PlaceCard(CardPrivacy, 0, 1, 1, new Thickness(8, 0, 0, 12));
        PlaceCard(CardTransparency, 1, 0, 2, new Thickness(0, 0, 0, 12));
        PlaceCard(CardChannels, 2, 0, 2, new Thickness(0, 0, 0, 12));
        PlaceCard(CardBlacklist, 3, 0, 2, new Thickness(0, 0, 0, 12));
        PlaceCard(CardAdvanced, 4, 0, 2, default);
    }
}
