using System.Diagnostics;
using AiAssistant.Application.Diagnostics;
using AiAssistant.Application.Ports;
using AiAssistant.Desktop.Services;
using AiAssistant.Desktop.UiState;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>
/// General settings: theme (system/light/dark), startup/show behavior, data directory and the
/// first-run wizard entry point. Theme and startup apply immediately; there is no explicit save.
/// </summary>
public sealed class GeneralSettingsViewModel : ObservableObject
{
    private readonly Action<ThemeChoice>? _applyTheme;
    private readonly Action? _showShortcuts;
    private readonly Action? _reopenOnboarding;
    private DesktopUiStateStore? _uiStateStore;
    private ThemeChoice _selectedTheme;
    private bool _showMainWindowOnStart;
    private bool _suppressStoreSave;

    public GeneralSettingsViewModel(
        IUserPreferencesAdmin? preferences,
        string? dataDirectory,
        Action<ThemeChoice>? applyTheme,
        Action? showShortcuts,
        Action? reopenOnboarding)
    {
        _applyTheme = applyTheme;
        _showShortcuts = showShortcuts;
        _reopenOnboarding = reopenOnboarding;
        DataDirectory = string.IsNullOrWhiteSpace(dataDirectory) ? "未接入数据目录" : dataDirectory;
        _selectedTheme = preferences?.Current.Theme switch
        {
            "light" => ThemeChoice.Light,
            "dark" => ThemeChoice.Dark,
            _ => ThemeChoice.System,
        };

        SelectSystemThemeCommand = new RelayCommand(() => SelectedTheme = ThemeChoice.System);
        SelectLightThemeCommand = new RelayCommand(() => SelectedTheme = ThemeChoice.Light);
        SelectDarkThemeCommand = new RelayCommand(() => SelectedTheme = ThemeChoice.Dark);
        OpenDataDirectoryCommand = new RelayCommand(OpenDataDirectory);
        ShowShortcutsCommand = new RelayCommand(() => _showShortcuts?.Invoke());
        ReopenOnboardingCommand = new RelayCommand(() => _reopenOnboarding?.Invoke());
    }

    public string DataDirectory { get; }

    public bool HasDataDirectory => DataDirectory != "未接入数据目录";

    public bool CanEditStartup => _uiStateStore is not null;

    public ThemeChoice SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            if (!SetProperty(ref _selectedTheme, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsSystemTheme));
            OnPropertyChanged(nameof(IsLightTheme));
            OnPropertyChanged(nameof(IsDarkTheme));
            _applyTheme?.Invoke(value);
        }
    }

    public bool IsSystemTheme => SelectedTheme == ThemeChoice.System;

    public bool IsLightTheme => SelectedTheme == ThemeChoice.Light;

    public bool IsDarkTheme => SelectedTheme == ThemeChoice.Dark;

    /// <summary>Loaded from ui-state.json when the shell attaches its store; written back immediately.</summary>
    public bool ShowMainWindowOnStart
    {
        get => _showMainWindowOnStart;
        set
        {
            if (!SetProperty(ref _showMainWindowOnStart, value) || _suppressStoreSave || _uiStateStore is null)
            {
                return;
            }

            var state = _uiStateStore.Load() with { ShowMainWindowOnStart = value };
            _uiStateStore.Save(state);
        }
    }

    public IRelayCommand SelectSystemThemeCommand { get; }

    public IRelayCommand SelectLightThemeCommand { get; }

    public IRelayCommand SelectDarkThemeCommand { get; }

    public IRelayCommand OpenDataDirectoryCommand { get; }

    public IRelayCommand ShowShortcutsCommand { get; }

    public IRelayCommand ReopenOnboardingCommand { get; }

    /// <summary>Called by ShellApp once the launch-time ui-state store is available.</summary>
    public void AttachUiStateStore(DesktopUiStateStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _uiStateStore = store;
        var state = store.Load();
        _suppressStoreSave = true;
        try
        {
            ShowMainWindowOnStart = state.ShowMainWindowOnStart;
        }
        finally
        {
            _suppressStoreSave = false;
        }

        OnPropertyChanged(nameof(CanEditStartup));
    }

    /// <summary>Keeps the segmented control in sync when the shell menu toggles the theme.</summary>
    public void SyncTheme(ThemeChoice choice)
    {
        if (_selectedTheme == choice)
        {
            return;
        }

        _selectedTheme = choice;
        OnPropertyChanged(nameof(SelectedTheme));
        OnPropertyChanged(nameof(IsSystemTheme));
        OnPropertyChanged(nameof(IsLightTheme));
        OnPropertyChanged(nameof(IsDarkTheme));
    }

    private void OpenDataDirectory()
    {
        if (!HasDataDirectory)
        {
            return;
        }

        try
        {
            var startInfo = OperatingSystem.IsWindows()
                ? new ProcessStartInfo("explorer.exe", $"\"{DataDirectory}\"") { UseShellExecute = true }
                : OperatingSystem.IsMacOS()
                    ? new ProcessStartInfo("open", $"\"{DataDirectory}\"") { UseShellExecute = true }
                    : new ProcessStartInfo("xdg-open", $"\"{DataDirectory}\"") { UseShellExecute = true };
            Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            SuppressedExceptionLog.Trace("Desktop.GeneralSettingsViewModel.OpenDataDirectory", ex);
        }
    }
}
