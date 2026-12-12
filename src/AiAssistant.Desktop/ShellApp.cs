using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Input;
using AiAssistant.Core.Configuration;
using AiAssistant.Desktop.Dialogs;
using AiAssistant.Desktop.Services;
using AiAssistant.Desktop.UiState;
using AiAssistant.Desktop.ViewModels;
using AiAssistant.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop;

public sealed class ShellApp : Avalonia.Application, IDisposable
{
    private readonly DesktopLaunchContext _context;
    private TrayIcon? _trayIcon;
    private NativeMenuItem? _trayPauseMenuItem;
    private NativeMenuItem? _trayThemeMenuItem;
    private ShellViewModel? _shell;
    private MainWindow? _mainWindow;
    private DialogService? _dialogService;
    private SettingsWindow? _settingsWindow;
    private DiagnosticsWindow? _diagnosticsWindow;
    private WindowGeometryTracker? _settingsGeometry;
    private WindowGeometryTracker? _diagnosticsGeometry;
    private AboutDialogWindow? _aboutWindow;
    private SingleInstance? _singleInstance;

    public ShellApp(DesktopLaunchContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        // Overrides Avalonia's default "Avalonia Application" so the macOS menu bar / Dock label read 「时光」.
        Name = "时光";
    }

    public override void Initialize() => ShellTheme.Apply(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var shell = _context.ViewModelFactory();
            var uiState = _context.UiStateStore?.Load() ?? new DesktopUiState();
            shell.LastSettingsCategory = ResolveLastSettingsCategory(uiState);
            if (_context.UiStateStore is { } uiStateStore)
            {
                shell.GeneralSettings.AttachUiStateStore(uiStateStore);
            }

            shell.IsSidebarCollapsed = uiState.SidebarCollapsed;
            if (_context.ShowReportsOnStart)
            {
                shell.ShowReports();
            }
            else
            {
                shell.SelectedWorkspaceIndex = uiState.LastSectionIndex is >= 0 and <= (int)WorkspaceKind.Meetings
                    ? uiState.LastSectionIndex
                    : (int)WorkspaceKind.Timeline;
            }

            var icon = CreateApplicationIcon();
            var window = new MainWindow
            {
                DataContext = shell,
                Icon = icon,
                TrayAvailable = _context.TrayAvailable,
                ShutdownRequested = () => desktop.Shutdown()
            };
            _mainWindow = window;

            desktop.MainWindow = window;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // Dialogs need the owner window; attach before any command can run. Tests inject their
            // own fake through ShellViewModel.DialogService.
            var dialogs = new DialogService();
            dialogs.Attach(window);
            _dialogService = dialogs;
            shell.DialogService = dialogs;

            // Wire the save-file dialog into export-capable view models once a TopLevel exists.
            var topLevel = TopLevel.GetTopLevel(window);
            if (topLevel?.Clipboard is { } clipboard)
            {
                shell.Reports.ClipboardWriter = text => clipboard.SetTextAsync(text);
                shell.Diagnostics.ClipboardWriter = text => clipboard.SetTextAsync(text);
                if (shell.Search is not null)
                {
                    shell.Search.ClipboardWriter = text => clipboard.SetTextAsync(text);
                }
            }

            var storage = topLevel?.StorageProvider;
            if (storage is not null)
            {
                var picker = new AvaloniaSaveFilePicker(storage);
                shell.Reports.SaveFilePicker = picker;
                if (shell.Search is not null)
                {
                    shell.Search.SaveFilePicker = picker;
                }

                shell.Diagnostics.SaveFilePicker = picker;
                // The calendar card picks an .ics file; the data page also picks restore archives.
                shell.Settings.Calendar.FilePicker = new AvaloniaOpenFilePicker(storage);
                if (shell.Data is not null)
                {
                    // Backup writes a file; restore picks one, so the data page needs both dialogs.
                    shell.Data.SaveFilePicker = picker;
                    shell.Data.OpenFilePicker = new AvaloniaOpenFilePicker(storage);
                }
            }

            // Wayland resolves the dock/top-bar icon by matching app_id to <app_id>.desktop;
            // X11 uses StartupWMClass=AiAssistant.Host from the same desktop entry.
            if (OperatingSystem.IsLinux())
            {
                WaylandProperties.SetAppId(window, "aiassistant");
            }

            // Closing hides the window; launching again (dock icon / desktop entry) shows it.
            if (!string.IsNullOrWhiteSpace(_context.InstanceSocketPath))
            {
                _singleInstance = new SingleInstance(_context.InstanceSocketPath);
                try
                {
                    _singleInstance.Start(message => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (string.Equals(message, "show-reports", StringComparison.Ordinal))
                        {
                            shell.ShowReports();
                        }

                        window.ShowFromTray();
                    }));
                    // Two launches can race past the pre-start check. If this process did not get
                    // the listener, an existing instance owns capture: ask it to show and exit.
                    if (!_singleInstance.IsActive &&
                        SingleInstance.TryActivateExisting(_context.InstanceSocketPath))
                    {
                        _singleInstance.Dispose();
                        _singleInstance = null;
                        desktop.Shutdown();
                        return;
                    }
                }
                catch (Exception ex)
                {
                    // Activation is best-effort; capture keeps running regardless.
                    AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace("Desktop.ShellApp.OnFrameworkInitializationCompleted", ex);
                }
            }

            // A saved UI choice wins, AIASSISTANT_THEME seeds the first launch, and otherwise the
            // shell follows the system theme. "system" is an explicit choice and survives restart.
            var initialTheme = ResolveShellTheme(shell);
            shell.ThemeVariant = initialTheme;
            RequestedThemeVariant = initialTheme;
            shell.ThemeVariantChanged += variant =>
                RequestedThemeVariant = ThemeService.Resolve(
                    variant == ThemeVariant.Dark ? "dark" : "light",
                    environment: null,
                    OsThemeVariant(),
                    ShellTheme.IsHighContrast(PlatformSettings));

            // Follow OS light/dark changes while the preference is "system" (or unset), and always
            // re-resolve high contrast: Fluent controls take their palette from RequestedThemeVariant.
            if (PlatformSettings is { } platformSettings)
            {
                platformSettings.ColorValuesChanged += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    var resolved = ResolveShellTheme(shell);
                    RequestedThemeVariant = resolved;
                    if (shell.ThemeVariant != resolved)
                    {
                        shell.ThemeVariant = resolved;
                    }
                });
            }

            // UI E2E hook: the app normally starts as a tray-only agent; this shows the window
            // immediately so an external driver (or the in-app runner below) can exercise the real window.
            // Debug/CI only: a shipped binary must not let a user environment variable drive its own UI.
#if DEBUG
            var showWindow = string.Equals(
                Environment.GetEnvironmentVariable(EnvironmentNames.UiE2EShow),
                "1",
                StringComparison.Ordinal);
            var runUiE2E = string.Equals(
                Environment.GetEnvironmentVariable(EnvironmentNames.UiE2E),
                "1",
                StringComparison.Ordinal);
#else
            var showWindow = false;
            var runUiE2E = false;
#endif
            // E2E drives a deterministic window; restoring a previous run's geometry would make
            // screenshots and layout assertions depend on machine history.
            if (!runUiE2E)
            {
                window.UiStateStore = _context.UiStateStore;
                window.InitialUiState = uiState;
            }

            // Tray-only on desktops that actually have a tray; without one the window must be
            // visible, otherwise the app would start with no reachable UI at all. A fresh install
            // always shows the window: starting tray-only made the first launch look like nothing
            // happened, and the user has not been told yet that closing keeps capture running.
            if (showWindow || _context.ShowWindowOnStart || _context.ShowReportsOnStart || uiState.ShowMainWindowOnStart || runUiE2E || !_context.TrayAvailable || shell.IsFirstRun)
            {
                window.Show();
            }

            window.Activated += (_, _) => shell.Onboarding?.RefreshPermissionsCommand.Execute(null);
            ConfigureTray(window, shell, icon);
            if (OperatingSystem.IsMacOS())
            {
                ConfigureNativeMenu(shell);
            }

            shell.SettingsRequested += OpenSettings;
            shell.MainWindowActivationRequested += ActivateMainWindow;
            shell.DiagnosticsRequested += OpenDiagnostics;
            shell.AboutRequested += ShowAbout;
            shell.ExitRequested += (_, _) => desktop.Shutdown();
            shell.RestartRequested += () => Restart(desktop, shell);
            desktop.ShutdownRequested += (_, _) =>
            {
                window.SaveUiState();
                _settingsWindow?.CloseWithoutPrompt();
                _diagnosticsWindow?.Close();
                Dispose();
                shell.Dispose();
            };
            var initialization = InitializeShellSafelyAsync(shell);

            if (runUiE2E && _context.UiE2ERunner is { } runner)
            {
                var outputRoot = Environment.GetEnvironmentVariable(EnvironmentNames.UiE2EOutput)
                    ?? AiAssistant.Core.Configuration.ArtifactPaths.Resolve("test-results", "e2e");
                Directory.CreateDirectory(outputRoot);
                _ = RunUiE2EAsync(runner, window, shell, initialization, desktop, outputRoot);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static async Task RunUiE2EAsync(
        Func<MainWindow, ShellViewModel, Task<Exception?>, Action<int>, string, Task<int>> runner,
        MainWindow window,
        ShellViewModel shell,
        Task<Exception?> initialization,
        IClassicDesktopStyleApplicationLifetime desktop,
        string outputRoot)
    {
        try
        {
            var exitCode = await runner(window, shell, initialization, desktop.Shutdown, outputRoot);
            desktop.Shutdown(exitCode);
        }
        catch (Exception ex)
        {
            Trace.TraceError("UI E2E runner failed ({0}).", ex.GetType().Name);
            desktop.Shutdown(2);
        }
    }

    /// <summary>
    /// The variant actually rendered: the user's choice normally, the environment seed only when no
    /// choice exists, and the OS direction while high contrast is on.
    /// </summary>
    private ThemeVariant ResolveShellTheme(ShellViewModel shell) => ThemeService.Resolve(
        shell.ThemePreference,
        Environment.GetEnvironmentVariable(EnvironmentNames.Theme),
        OsThemeVariant(),
        ShellTheme.IsHighContrast(PlatformSettings));

    private ThemeVariant OsThemeVariant() =>
        PlatformSettings?.GetColorValues().ThemeVariant == PlatformThemeVariant.Dark
            ? ThemeVariant.Dark
            : ThemeVariant.Light;

    /// <summary>Relaunches the process and shuts the current instance down so model config can apply.</summary>
    private void Restart(IClassicDesktopStyleApplicationLifetime desktop, ShellViewModel shell)
    {
        // Release the single-instance socket before relaunching so the new process starts fresh.
        _singleInstance?.Dispose();
        _singleInstance = null;

        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
        {
            shell.ReportRestartFailure("自动重启失败：找不到应用可执行文件，请手动关闭并重新打开应用。");
            return;
        }

        try
        {
            // A restart is user-initiated, so the new process must show its window even when it
            // would normally start in the tray; otherwise saving looks like the app disappeared.
            Process.Start(new ProcessStartInfo(executable)
            {
                UseShellExecute = true,
                Arguments = "--show-window"
            });
        }
        catch (Exception ex)
        {
            // Keep the current instance alive so the user does not lose the window; the saved
            // settings apply the next time the app is started manually.
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace("Desktop.ShellApp.Restart", ex);
            shell.ReportRestartFailure("自动重启失败：请手动关闭并重新打开应用以应用设置。");
            return;
        }

        desktop.Shutdown();
    }

    private static async Task<Exception?> InitializeShellSafelyAsync(ShellViewModel shell)
    {
        try
        {
            await shell.InitializeAsync();
            return null;
        }
        catch (Exception ex)
        {
            Trace.TraceError("Desktop shell initialization failed ({0}).", ex.GetType().Name);
            return ex;
        }
    }

    /// <summary>
    /// Shortcut help and the first-run wizard are layers inside the main window. When they are
    /// opened from the independent settings window, that window stays above its owner, so hide it
    /// first and then raise the main window; otherwise the new layer is rendered behind settings.
    /// </summary>
    private void ActivateMainWindow()
    {
        if (_settingsWindow is { } settings)
        {
            // Hiding keeps unsaved edits alive, so dialogs must move back to the visible owner
            // without waiting for the settings window's Closed handler.
            settings.Hide();
            if (_mainWindow is { } owner)
            {
                _dialogService?.Attach(owner);
            }
        }

        _mainWindow?.ShowFromTray();
    }

    private void OpenSettings(SettingsCategory category)
    {
        if (_shell?.SettingsWindow is not { } settings || _mainWindow is not { } owner)
        {
            return;
        }

        settings.SelectCategory(category);
        if (_settingsWindow is null)
        {
            var state = _context.UiStateStore?.Load() ?? new DesktopUiState();
            _settingsWindow = new SettingsWindow
            {
                DataContext = settings,
                Icon = owner.Icon
            };
            _settingsGeometry = new WindowGeometryTracker(_settingsWindow);
            _settingsGeometry.Apply(state.SettingsWindow, _settingsWindow.MinWidth, _settingsWindow.MinHeight);
            // Destructive actions on the data page use the shell-wide dialog service; while
            // settings is open, its dialogs must be owned by that window or they open behind it.
            var dialogService = _dialogService;
            if (dialogService is not null)
            {
                _settingsWindow.Opened += (_, _) => dialogService.Attach(_settingsWindow);
                _settingsWindow.Closed += (_, _) => dialogService.Attach(owner);
            }

            var window = _settingsWindow;
            window.Closed += (_, _) =>
            {
                SaveSettingsWindowState(window);
                _settingsGeometry?.Dispose();
                _settingsGeometry = null;
                _settingsWindow = null;
            };
        }

        if (!owner.IsVisible)
        {
            owner.ShowFromTray();
        }

        if (_settingsWindow.IsVisible)
        {
            _settingsWindow.Activate();
        }
        else
        {
            _settingsWindow.Show(owner);
        }

        // The window may have been hidden by an overlay request rather than closed, which does not
        // re-run the Opened handler; re-attach so later dialogs are owned by the visible window.
        _dialogService?.Attach(_settingsWindow);
    }

    private void OpenDiagnostics()
    {
        if (_shell is null || _mainWindow is not { } owner)
        {
            return;
        }

        if (_diagnosticsWindow is null)
        {
            var state = _context.UiStateStore?.Load() ?? new DesktopUiState();
            _diagnosticsWindow = new DiagnosticsWindow
            {
                DataContext = _shell.Diagnostics,
                Icon = owner.Icon,
                SelectedTabIndex = state.LastDiagnosticsTab,
            };
            _diagnosticsGeometry = new WindowGeometryTracker(_diagnosticsWindow);
            _diagnosticsGeometry.Apply(state.DiagnosticsWindow, _diagnosticsWindow.MinWidth, _diagnosticsWindow.MinHeight);
            var window = _diagnosticsWindow;
            window.Closed += (_, _) =>
            {
                SaveDiagnosticsWindowState(window);
                _diagnosticsGeometry?.Dispose();
                _diagnosticsGeometry = null;
                _diagnosticsWindow = null;
            };
        }

        if (!owner.IsVisible)
        {
            owner.ShowFromTray();
        }

        if (_diagnosticsWindow.IsVisible)
        {
            _diagnosticsWindow.Activate();
        }
        else
        {
            _diagnosticsWindow.Show(owner);
        }

        // A diagnostics window opened after a data deletion or a background job must not show the
        // snapshot taken at startup. Refresh on every open; the label keeps the read time visible.
        _ = _shell.Diagnostics.RefreshCommand.ExecuteAsync(null);
    }

    /// <summary>
    /// macOS application menu. The dock menu (tray) stays available, but the menu bar is the native
    /// place for settings, workspaces, diagnostics and quit.
    /// </summary>
    private void ConfigureNativeMenu(ShellViewModel shell)
    {
        var shortcuts = ShellShortcutRegistry.Build(true)
            .ToDictionary(shortcut => shortcut.Id, StringComparer.Ordinal);

        NativeMenuItem Item(string header, ICommand command, string? shortcutId = null) => new()
        {
            Header = header,
            Command = command,
            Gesture = shortcutId is not null ? shortcuts[shortcutId].Gesture : null,
        };

        var appMenu = new NativeMenuItem { Header = "时光" };
        appMenu.Menu = new NativeMenu();
        appMenu.Menu.Items.Add(Item("关于时光", shell.OpenAboutCommand));
        appMenu.Menu.Items.Add(new NativeMenuItemSeparator());
        appMenu.Menu.Items.Add(Item("设置…", shell.OpenSettingsCommand, ShellShortcutRegistry.Settings));
        appMenu.Menu.Items.Add(new NativeMenuItemSeparator());
        appMenu.Menu.Items.Add(Item("隐藏时光", shell.HideWindowCommand, ShellShortcutRegistry.Hide));
        appMenu.Menu.Items.Add(Item("退出时光", shell.RequestQuitCommand, ShellShortcutRegistry.Quit));

        var viewMenu = new NativeMenuItem { Header = "显示" };
        viewMenu.Menu = new NativeMenu();
        viewMenu.Menu.Items.Add(Item("时间线", new RelayCommand(() => shell.SelectWorkspaceCommand.Execute("0")), ShellShortcutRegistry.Timeline));
        viewMenu.Menu.Items.Add(Item("检索与问答", new RelayCommand(() => shell.SelectWorkspaceCommand.Execute("1")), ShellShortcutRegistry.SearchWorkspace));
        viewMenu.Menu.Items.Add(Item("日报与周报", new RelayCommand(() => shell.SelectWorkspaceCommand.Execute("2")), ShellShortcutRegistry.Reports));
        viewMenu.Menu.Items.Add(Item("会议", new RelayCommand(() => shell.SelectWorkspaceCommand.Execute("3")), ShellShortcutRegistry.Meetings));
        viewMenu.Menu.Items.Add(new NativeMenuItemSeparator());
        viewMenu.Menu.Items.Add(Item("收起 / 展开侧栏", shell.ToggleSidebarCommand, ShellShortcutRegistry.Sidebar));
        viewMenu.Menu.Items.Add(Item(shell.ThemeToggleText, shell.ToggleThemeCommand));
        viewMenu.Menu.Items.Add(Item("本地诊断", shell.OpenDiagnosticsCommand, ShellShortcutRegistry.Diagnostics));

        var helpMenu = new NativeMenuItem { Header = "帮助" };
        helpMenu.Menu = new NativeMenu();
        helpMenu.Menu.Items.Add(Item("键盘快捷键", shell.ToggleShortcutHelpCommand, ShellShortcutRegistry.Help));

        var menu = new NativeMenu();
        menu.Items.Add(appMenu);
        menu.Items.Add(viewMenu);
        menu.Items.Add(helpMenu);
        NativeDock.SetMenu(this, menu);
    }

    private void SaveSettingsWindowState(SettingsWindow window)
    {
        if (_context.UiStateStore is not { } store)
        {
            return;
        }

        var category = _shell?.SettingsWindow.SelectedCategory?.Key;
        var state = store.Load() with
        {
            SettingsWindow = _settingsGeometry?.Capture(),
            LastSettingsCategory = category is null ? null : (int)category.Value,
        };
        store.Save(state);
    }

    private void SaveDiagnosticsWindowState(DiagnosticsWindow window)
    {
        if (_context.UiStateStore is not { } store)
        {
            return;
        }

        var state = store.Load() with
        {
            DiagnosticsWindow = _diagnosticsGeometry?.Capture(),
            LastDiagnosticsTab = window.SelectedTabIndex,
        };
        store.Save(state);
    }

    private static SettingsCategory ResolveLastSettingsCategory(DesktopUiState state) =>
        state.LastSettingsCategory is { } raw && Enum.IsDefined(typeof(SettingsCategory), raw)
            ? (SettingsCategory)raw
            : SettingsCategory.General;

    private void ShowAbout()
    {
        if (_aboutWindow is { } existing)
        {
            existing.Activate();
            _ = _shell?.Diagnostics.RefreshCommand.ExecuteAsync(null);
            return;
        }

        if (_shell is not { } shell || _mainWindow is not { } owner)
        {
            return;
        }

        if (!owner.IsVisible)
        {
            owner.ShowFromTray();
        }

        var licensePath = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.md");
        var about = new AboutViewModel(
            AppVersion.Display,
            shell.Data?.DataDirectory ?? string.Empty,
            shell.Diagnostics.DatabaseText,
            File.Exists(licensePath),
            shell.Data?.OpenDataDirectoryCommand ?? new RelayCommand(() => { }),
            new RelayCommand(() =>
            {
                _aboutWindow?.Close();
                OpenDiagnostics();
            }),
            new RelayCommand(() => OpenPath(licensePath)));

        void OnDiagnosticsChanged(object? _, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(DiagnosticsViewModel.DatabaseText))
            {
                about.UpdateDiagnosticsSummary(shell.Diagnostics.DatabaseText);
            }
        }

        shell.Diagnostics.PropertyChanged += OnDiagnosticsChanged;
        _aboutWindow = new AboutDialogWindow
        {
            DataContext = about,
            Icon = owner.Icon,
        };
        _aboutWindow.Closed += (_, _) =>
        {
            shell.Diagnostics.PropertyChanged -= OnDiagnosticsChanged;
            _aboutWindow = null;
        };
        _ = _aboutWindow.ShowDialog(owner);
        _ = shell.Diagnostics.RefreshCommand.ExecuteAsync(null);
    }

    private static void OpenPath(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace("Desktop.ShellApp.OpenPath", ex);
        }
    }

    private void ConfigureTray(
        MainWindow window,
        ShellViewModel shell,
        WindowIcon icon)
    {
        var menu = new NativeMenu();
        menu.Items.Add(new NativeMenuItem
        {
            Header = "打开时间线",
            Command = new RelayCommand(() =>
            {
                shell.ShowTimeline();
                window.ShowFromTray();
            })
        });
        _trayPauseMenuItem = new NativeMenuItem
        {
            Header = shell.Capture.IsPaused ? "恢复采集" : "暂停采集",
            Command = shell.Capture.TogglePauseCommand
        };
        menu.Items.Add(_trayPauseMenuItem);
        menu.Items.Add(new NativeMenuItem
        {
            Header = "立即快照",
            Command = shell.Capture.CaptureSnapshotCommand
        });
        menu.Items.Add(new NativeMenuItem
        {
            Header = "日报与站会",
            Command = new RelayCommand(() =>
            {
                shell.ShowReports();
                window.ShowFromTray();
            })
        });
        menu.Items.Add(new NativeMenuItem
        {
            Header = "设置…",
            Command = new RelayCommand(() =>
            {
                shell.OpenSettingsCommand.Execute(null);
                window.ShowFromTray();
            })
        });
        menu.Items.Add(new NativeMenuItem
        {
            Header = "本地诊断",
            Command = new RelayCommand(() =>
            {
                shell.ShowDiagnostics();
                window.ShowFromTray();
            })
        });
        menu.Items.Add(new NativeMenuItem
        {
            Header = "键盘快捷键",
            Command = new RelayCommand(() =>
            {
                window.ShowFromTray();
                shell.ToggleShortcutHelpCommand.Execute(null);
            })
        });
        _trayThemeMenuItem = new NativeMenuItem
        {
            Header = shell.ThemeToggleText,
            Command = shell.ToggleThemeCommand
        };
        menu.Items.Add(_trayThemeMenuItem);
        menu.Items.Add(new NativeMenuItem
        {
            Header = "关于时光",
            Command = shell.OpenAboutCommand
        });
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(new NativeMenuItem
        {
            Header = "退出",
            Command = shell.RequestQuitCommand
        });

        _trayIcon = new TrayIcon
        {
            Icon = icon,
            ToolTipText = shell.TrayStatusText,
            Menu = menu,
            IsVisible = true,
            Command = new RelayCommand(window.ShowFromTray)
        };
        TrayIcon.SetIcons(this, [_trayIcon]);
        _shell = shell;
        _shell.PropertyChanged += OnShellPropertyChanged;
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(ShellViewModel.CaptureStatus)
            or nameof(ShellViewModel.DataBoundaryStatus)
            or nameof(ShellViewModel.ThemeToggleText)))
        {
            return;
        }

        if (_shell is null)
        {
            return;
        }

        if (_trayIcon is not null)
        {
            _trayIcon.ToolTipText = _shell.TrayStatusText;
        }

        if (_trayPauseMenuItem is not null)
        {
            _trayPauseMenuItem.Header = _shell.Capture.IsPaused ? "恢复采集" : "暂停采集";
        }

        if (_trayThemeMenuItem is not null)
        {
            _trayThemeMenuItem.Header = _shell.ThemeToggleText;
        }
    }

    public void Dispose()
    {
        if (_shell is not null)
        {
            _shell.PropertyChanged -= OnShellPropertyChanged;
            _shell = null;
        }

        _settingsWindow = null;
        _diagnosticsWindow = null;
        _aboutWindow = null;
        _settingsGeometry?.Dispose();
        _settingsGeometry = null;
        _diagnosticsGeometry?.Dispose();
        _diagnosticsGeometry = null;
        _mainWindow = null;
        _trayPauseMenuItem = null;
        _trayThemeMenuItem = null;
        _trayIcon?.Dispose();
        _trayIcon = null;
        _singleInstance?.Dispose();
        _singleInstance = null;
        GC.SuppressFinalize(this);
    }

    private static WindowIcon CreateApplicationIcon()
    {
        using var stream = typeof(ShellApp).Assembly.GetManifestResourceStream(
            "AiAssistant.Desktop.Assets.aiassistant.png")
            ?? throw new InvalidOperationException("Embedded app icon 'AiAssistant.Desktop.Assets.aiassistant.png' is missing.");
        return new WindowIcon(new Bitmap(stream));
    }
}
