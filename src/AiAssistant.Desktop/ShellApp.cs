using System.ComponentModel;
using System.Diagnostics;
using AiAssistant.Core.Configuration;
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
    private ShellViewModel? _shell;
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
            if (_context.ShowReportsOnStart)
            {
                shell.ShowReports();
            }

            var icon = CreateApplicationIcon();
            var window = new MainWindow
            {
                DataContext = shell,
                Icon = icon,
                TrayAvailable = _context.TrayAvailable,
                ShutdownRequested = () => desktop.Shutdown()
            };

            desktop.MainWindow = window;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // Wire the save-file dialog into export-capable view models once a TopLevel exists.
            var topLevel = TopLevel.GetTopLevel(window);
            if (topLevel?.Clipboard is { } clipboard)
            {
                shell.Reports.ClipboardWriter = text => clipboard.SetTextAsync(text);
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
            // shell follows the system theme. Manual toggles are persisted by the view model.
            var themeOverride = shell.ThemePreference
                ?? Environment.GetEnvironmentVariable(EnvironmentNames.Theme);
            shell.ThemeVariant = themeOverride switch
            {
                "light" => ThemeVariant.Light,
                "dark" => ThemeVariant.Dark,
                _ => ActualThemeVariant == ThemeVariant.Dark ? ThemeVariant.Dark : ThemeVariant.Light
            };
            RequestedThemeVariant = EffectiveThemeVariant(shell);
            shell.ThemeVariantChanged += _ => RequestedThemeVariant = EffectiveThemeVariant(shell);

            // 高对比度下主题变体必须跟系统方向走，否则 Fluent 控件按应用偏好取明暗色：
            // 用户把应用切到浅色时，浅色主题的深色文字会落在黑色 HC 画布上，几乎不可读。
            if (PlatformSettings is { } platformSettings)
            {
                platformSettings.ColorValuesChanged += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(
                    () => RequestedThemeVariant = EffectiveThemeVariant(shell));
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
            // Tray-only on desktops that actually have a tray; without one the window must be
            // visible, otherwise the app would start with no reachable UI at all. A fresh install
            // always shows the window: starting tray-only made the first launch look like nothing
            // happened, and the user has not been told yet that closing keeps capture running.
            if (showWindow || _context.ShowWindowOnStart || _context.ShowReportsOnStart || runUiE2E || !_context.TrayAvailable || shell.IsFirstRun)
            {
                window.Show();
            }

            window.Activated += (_, _) => shell.Onboarding?.RefreshPermissionsCommand.Execute(null);
            ConfigureTray(desktop, window, shell, icon);
            shell.ExitRequested += (_, _) => desktop.Shutdown();
            shell.RestartRequested += () => Restart(desktop, shell);
            desktop.ShutdownRequested += (_, _) =>
            {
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
    /// The variant actually rendered: the user's choice normally, the system high contrast direction
    /// while high contrast is on. Fluent's own control colours follow this value, our palette follows
    /// the contrast preference, so both have to move together.
    /// </summary>
    private ThemeVariant EffectiveThemeVariant(ShellViewModel shell)
    {
        if (!ShellTheme.IsHighContrast(PlatformSettings))
        {
            return shell.ThemeVariant;
        }

        return PlatformSettings!.GetColorValues().ThemeVariant == PlatformThemeVariant.Dark
            ? ThemeVariant.Dark
            : ThemeVariant.Light;
    }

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

    private void ConfigureTray(
        IClassicDesktopStyleApplicationLifetime desktop,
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
            Header = "本地诊断",
            Command = new RelayCommand(() =>
            {
                shell.ShowDiagnostics();
                window.ShowFromTray();
            })
        });
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(new NativeMenuItem
        {
            Header = "退出并清理",
            Command = new RelayCommand(() =>
            {
                shell.IsExitRequested = true;
                desktop.Shutdown();
            })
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
        if (e.PropertyName is not (nameof(ShellViewModel.CaptureStatus) or nameof(ShellViewModel.DataBoundaryStatus)))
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
    }

    public void Dispose()
    {
        if (_shell is not null)
        {
            _shell.PropertyChanged -= OnShellPropertyChanged;
            _shell = null;
        }

        _trayPauseMenuItem = null;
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
