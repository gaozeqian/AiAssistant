using Avalonia.Input;

namespace AiAssistant.Desktop.Services;

/// <summary>One user-visible command shortcut; the same record drives keys, menus and the F1 sheet.</summary>
/// <param name="Id">Stable command id used by tests and menu wiring.</param>
/// <param name="Display">Platform-appropriate label, e.g. <c>Ctrl+1</c> or <c>⌘1</c>.</param>
/// <param name="Gesture">Gesture bound by the shell.</param>
/// <param name="Description">Short human description shown in the help sheet.</param>
public sealed record ShellShortcut(string Id, string Display, KeyGesture Gesture, string Description);

/// <summary>
/// Single source of truth for shell shortcuts. macOS uses the Meta/Command modifier; every other
/// platform uses Control. Keeping this in one place removes the duplicate tab lists that previously
/// lived in MainWindow.axaml and ShellViewModel.SectionNames.
/// </summary>
public static class ShellShortcutRegistry
{
    public const string Timeline = "workspace.timeline";
    public const string SearchWorkspace = "workspace.search";
    public const string Reports = "workspace.reports";
    public const string Meetings = "workspace.meetings";
    public const string SearchFocus = "search.focus";
    public const string Settings = "shell.settings";
    public const string Diagnostics = "shell.diagnostics";
    public const string Refresh = "shell.refresh";
    public const string Sidebar = "shell.sidebar";
    public const string Help = "shell.help";
    public const string Hide = "shell.hide";
    public const string Quit = "shell.quit";

    public static IReadOnlyList<ShellShortcut> Build(bool isMacOS)
    {
        var modifier = isMacOS ? KeyModifiers.Meta : KeyModifiers.Control;
        var prefix = isMacOS ? "⌘" : "Ctrl+";

        ShellShortcut WithModifier(string id, Key key, string display, string description) =>
            new(id, display, new KeyGesture(key, modifier), description);

        return
        [
            WithModifier(Timeline, Key.D1, $"{prefix}1", "时间线"),
            WithModifier(SearchWorkspace, Key.D2, $"{prefix}2", "检索与问答"),
            WithModifier(Reports, Key.D3, $"{prefix}3", "日报与周报"),
            WithModifier(Meetings, Key.D4, $"{prefix}4", "会议"),
            WithModifier(SearchFocus, Key.F, $"{prefix}F", "跳到检索并聚焦输入框"),
            WithModifier(Settings, Key.OemComma, $"{prefix},", "打开设置"),
            WithModifier(Sidebar, Key.B, $"{prefix}B", "收起 / 展开侧栏"),
            WithModifier(Hide, Key.W, $"{prefix}W", "隐藏窗口"),
            WithModifier(Quit, Key.Q, $"{prefix}Q", "退出应用"),
            new(Refresh, "F5", new KeyGesture(Key.F5), "刷新当前工作区"),
            new(Help, "F1", new KeyGesture(Key.F1), "显示 / 关闭快捷键帮助"),
            new(Diagnostics, "Shift+F1", new KeyGesture(Key.F1, KeyModifiers.Shift), "打开诊断"),
        ];
    }
}
