using Avalonia.Controls;

namespace AiAssistant.Desktop.Views.Workspaces;

/// <summary>
/// Left column of the reports workspace: type switch, date/range, audience, generate actions and
/// the version list. Automatic schedules and report defaults live in the settings window.
/// </summary>
public sealed partial class ReportsGenerateView : DesktopViewBase
{
    public ReportsGenerateView()
    {
        InitializeComponent();
    }
}
