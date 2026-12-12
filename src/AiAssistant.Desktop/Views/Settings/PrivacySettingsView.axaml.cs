using Avalonia;
using Avalonia.Controls;

namespace AiAssistant.Desktop.Views.Settings;

public sealed partial class PrivacySettingsView : DesktopViewBase
{
    public PrivacySettingsView()
    {
        InitializeComponent();
    }

    /// <summary>Wide: masking | channels, then transparency and the blacklist; narrow: one column.</summary>
    protected override void OnCompactChanged(bool compact)
    {
        SetCardGridShape(RootGrid, rows: compact ? 4 : 3, starRow: -1, twoColumns: !compact);

        if (compact)
        {
            var gap = new Thickness(0, 0, 0, 12);
            PlaceCard(CardMasking, 0, 0, 1, gap);
            PlaceCard(CardChannels, 1, 0, 1, gap);
            PlaceCard(CardTransparency, 2, 0, 1, gap);
            PlaceCard(CardBlacklist, 3, 0, 1, default);
            return;
        }

        PlaceCard(CardMasking, 0, 0, 1, new Thickness(0, 0, 8, 12));
        PlaceCard(CardChannels, 0, 1, 1, new Thickness(8, 0, 0, 12));
        PlaceCard(CardTransparency, 1, 0, 2, new Thickness(0, 0, 0, 12));
        PlaceCard(CardBlacklist, 2, 0, 2, default);
    }
}
