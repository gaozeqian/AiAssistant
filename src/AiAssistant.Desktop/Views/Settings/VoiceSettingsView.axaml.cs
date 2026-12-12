using Avalonia;
using Avalonia.Controls;

namespace AiAssistant.Desktop.Views.Settings;

public sealed partial class VoiceSettingsView : DesktopViewBase
{
    public VoiceSettingsView()
    {
        InitializeComponent();
    }

    /// <summary>窄屏把「本地语音命令 | 最近一次交互」改为上下堆叠，引擎与命令记录顺延。</summary>
    protected override void OnCompactChanged(bool compact)
    {
        SetCardGridShape(RootGrid, rows: compact ? 4 : 3, starRow: compact ? 3 : 2, twoColumns: !compact);

        if (compact)
        {
            PlaceCard(CardCommand, 0, 0, 1, new Thickness(0, 0, 0, 12));
            PlaceCard(CardInteraction, 1, 0, 1, new Thickness(0, 0, 0, 12));
            PlaceCard(CardEngine, 2, 0, 1, new Thickness(0, 0, 0, 12));
            PlaceCard(CardHistory, 3, 0, 1, default);
            return;
        }

        PlaceCard(CardCommand, 0, 0, 1, new Thickness(0, 0, 8, 12));
        PlaceCard(CardInteraction, 0, 1, 1, new Thickness(8, 0, 0, 12));
        PlaceCard(CardEngine, 1, 0, 2, new Thickness(0, 0, 0, 12));
        PlaceCard(CardHistory, 2, 0, 2, default);
    }
}
