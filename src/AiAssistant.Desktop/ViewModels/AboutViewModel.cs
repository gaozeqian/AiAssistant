using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>Read-only product/about surface: version, local data location, diagnostics summary and licenses.</summary>
public sealed class AboutViewModel : ObservableObject
{
    public AboutViewModel(
        string version,
        string dataDirectory,
        string diagnosticsSummary,
        bool hasLicense,
        IRelayCommand openDataDirectoryCommand,
        IRelayCommand openDiagnosticsCommand,
        IRelayCommand openLicenseCommand)
    {
        Version = version;
        DataDirectory = dataDirectory;
        DiagnosticsSummary = diagnosticsSummary;
        HasLicense = hasLicense;
        OpenDataDirectoryCommand = openDataDirectoryCommand;
        OpenDiagnosticsCommand = openDiagnosticsCommand;
        OpenLicenseCommand = openLicenseCommand;
    }

    public string ProductName { get; } = "时光 AiAssistant";

    public string Version { get; }

    public string DataDirectory { get; }

    public bool HasDataDirectory => DataDirectory != "未接入数据目录";

    /// <summary>
    /// Snapshot shown while the about box is open. Diagnostics refresh asynchronously after it
    /// opens, so this follows the shared snapshot instead of freezing at whatever was last read.
    /// </summary>
    public string DiagnosticsSummary { get; private set; }

    public void UpdateDiagnosticsSummary(string summary)
    {
        if (string.Equals(DiagnosticsSummary, summary, StringComparison.Ordinal))
        {
            return;
        }

        DiagnosticsSummary = summary;
        OnPropertyChanged(nameof(DiagnosticsSummary));
    }

    public bool HasLicense { get; }

    public IRelayCommand OpenDataDirectoryCommand { get; }

    public IRelayCommand OpenDiagnosticsCommand { get; }

    public IRelayCommand OpenLicenseCommand { get; }
}
