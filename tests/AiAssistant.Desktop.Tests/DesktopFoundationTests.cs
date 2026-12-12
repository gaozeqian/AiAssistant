using AiAssistant.Desktop.Services;
using AiAssistant.Desktop.UiState;
using AiAssistant.Desktop.ViewModels;
using AiAssistant.Testing.Common;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Styling;

namespace AiAssistant.Desktop.Tests;

/// <summary>
/// Foundation contracts: theme precedence, window-state persistence/clamping, shortcut uniqueness,
/// the native-menu bridge and the navigation hub. These are pure tests; rendering has headless coverage.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DesktopFoundationTests
{
    [Theory]
    [InlineData("dark", "light", false, "dark")] // UI choice wins the environment seed
    [InlineData("system", "dark", false, "os")]  // explicit system wins the environment seed
    [InlineData(null, "dark", false, "dark")]    // environment seeds the first launch
    [InlineData(null, null, false, "os")]        // nothing chosen follows the OS
    [InlineData("light", "dark", true, "os")]    // high contrast always takes the OS direction
    public void ThemePrecedence_IsUiThenEnvironmentThenOperatingSystem(
        string? preference,
        string? environment,
        bool highContrast,
        string expected)
    {
        var resolved = ThemeService.Resolve(
            preference,
            environment,
            ThemeVariant.Light,
            highContrast);

        var expectedVariant = expected switch
        {
            "dark" => ThemeVariant.Dark,
            "light" => ThemeVariant.Light,
            _ => ThemeVariant.Light,
        };
        Assert.Equal(expectedVariant, resolved);
    }

    [Fact]
    public void ThemeService_NormalizesUnknownValuesToNotChosen()
    {
        Assert.Null(ThemeService.Normalize("SYSTEM"));
        Assert.Null(ThemeService.Normalize("auto"));
        Assert.Equal("system", ThemeService.Normalize("system"));
        Assert.Equal("system", ThemeService.ToPreference(ThemeChoice.System));
    }

    [Fact]
    public void UiState_RoundTripsThroughTheDataDirectory()
    {
        using var directory = new TempArtifactDirectory("ui-state");
        var store = new DesktopUiStateStore(directory.Path);
        var state = new DesktopUiState(
            new WindowPlacement(120, 80, 1180, 760, IsMaximized: true),
            LastSectionIndex: 3,
            SidebarCollapsed: true,
            ShowMainWindowOnStart: true);

        store.Save(state);

        Assert.Equal(state, store.Load());
    }

    [Fact]
    public void UiState_LegacyFileWithoutVersionResetsTheWholeState()
    {
        using var directory = new TempArtifactDirectory("ui-state-legacy");
        File.WriteAllText(
            Path.Combine(directory.Path, "ui-state.json"),
            """{"lastSectionIndex":8,"sidebarCollapsed":true,"showMainWindowOnStart":true}""");

        var state = new DesktopUiStateStore(directory.Path).Load();

        Assert.Equal(new DesktopUiState(), state);
    }

    [Fact]
    public void UiState_CorruptFileFallsBackToDefaults()
    {
        using var directory = new TempArtifactDirectory("ui-state-corrupt");
        File.WriteAllText(Path.Combine(directory.Path, "ui-state.json"), "{ not json");

        var state = new DesktopUiStateStore(directory.Path).Load();

        Assert.Equal(new DesktopUiState(), state);
    }

    [Fact]
    public void Placement_ClampsMinimumSizeAndRecentersOffscreenWindows()
    {
        var screen = new PixelRect(0, 0, 1920, 1080);
        PixelRect[] screens = [screen];

        var inside = WindowPlacementService.Clamp(
            new WindowPlacement(100, 100, 1200, 800), screens, 860, 660);
        Assert.Equal(new WindowPlacement(100, 100, 1200, 800), inside);

        var tooSmall = WindowPlacementService.Clamp(
            new WindowPlacement(100, 100, 320, 200), screens, 860, 660);
        Assert.Equal(860, tooSmall.Width);
        Assert.Equal(660, tooSmall.Height);

        var offscreen = WindowPlacementService.Clamp(
            new WindowPlacement(5000, 5000, 1200, 800, IsMaximized: true), screens, 860, 660);
        Assert.Equal(360, offscreen.X);
        Assert.Equal(140, offscreen.Y);
        Assert.False(offscreen.IsMaximized);
    }

    [Fact]
    public void Placement_WithNoScreensKeepsTheSavedSize()
    {
        var clamped = WindowPlacementService.Clamp(
            new WindowPlacement(50, 60, 1000, 700), [], 860, 660);

        Assert.Equal(new WindowPlacement(50, 60, 1000, 700), clamped);
    }

    [Fact]
    public void Shortcuts_AreUniqueOnBothPlatforms()
    {
        foreach (var isMac in new[] { false, true })
        {
            var shortcuts = ShellShortcutRegistry.Build(isMac);
            Assert.Equal(shortcuts.Count, shortcuts.Select(shortcut => shortcut.Id).Distinct().Count());
            Assert.Equal(
                shortcuts.Count,
                shortcuts.Select(shortcut => (shortcut.Gesture.Key, shortcut.Gesture.KeyModifiers)).Distinct().Count());
            Assert.Contains(shortcuts, shortcut => shortcut.Id == ShellShortcutRegistry.Quit);
            Assert.Contains(shortcuts, shortcut => shortcut.Id == ShellShortcutRegistry.Settings);
            var modifier = isMac ? KeyModifiers.Meta : KeyModifiers.Control;
            Assert.All(
                shortcuts.Where(shortcut => shortcut.Id.StartsWith("workspace.", StringComparison.Ordinal)),
                shortcut => Assert.Equal(modifier, shortcut.Gesture.KeyModifiers & modifier));
        }
    }

    [Fact]
    public void NativeMenu_CanBeAttachedThroughTheNativeDockApi()
    {
        // Spike for the macOS application menu: Avalonia 12 exposes NativeDock.SetMenu rather than
        // NativeMenu.SetMenu. This asserts the API shape without requiring a macOS host.
        var menu = new NativeMenu();
        menu.Items.Add(new NativeMenuItem { Header = "设置…" });
        var target = new Border();

        NativeDock.SetMenu(target, menu);

        Assert.Same(menu, NativeDock.GetMenu(target));
        Assert.Single(menu.Items);
    }

    [Fact]
    public void NavigationHub_ForwardsEveryRequest()
    {
        var hub = new ShellNavigationHub();
        WorkspaceKind? workspace = null;
        SettingsCategory? settings = null;
        var diagnostics = 0;
        var shortcuts = 0;
        var quit = 0;
        hub.WorkspaceRequested += kind => workspace = kind;
        hub.SettingsRequested += category => settings = category;
        hub.DiagnosticsRequested += () => diagnostics++;
        hub.ShortcutsRequested += () => shortcuts++;
        hub.QuitRequested += () => quit++;

        hub.RequestWorkspace(WorkspaceKind.Reports);
        hub.RequestSettings(SettingsCategory.Model);
        hub.RequestDiagnostics();
        hub.RequestShortcuts();
        hub.RequestQuit();

        Assert.Equal(WorkspaceKind.Reports, workspace);
        Assert.Equal(SettingsCategory.Model, settings);
        Assert.Equal(1, diagnostics);
        Assert.Equal(1, shortcuts);
        Assert.Equal(1, quit);
    }
}
