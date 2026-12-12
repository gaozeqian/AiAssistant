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

    public string DiagnosticsSummary { get; }

    public bool HasLicense { get; }

    public IRelayCommand OpenDataDirectoryCommand { get; }

    public IRelayCommand OpenDiagnosticsCommand { get; }

    public IRelayCommand OpenLicenseCommand { get; }
}
