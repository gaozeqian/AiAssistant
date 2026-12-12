using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace AiAssistant.Desktop;

/// <summary>
/// Single source of truth for the shell's visual theme. Shared by the production
/// <see cref="ShellApp"/> and the headless UI tests so both render with the same Fluent
/// control themes and semantic brushes; without it the test window has no templates and
/// its visual tree never materializes.
/// </summary>
public static class ShellTheme
{
    public static void Apply(Avalonia.Application application)
    {
        ArgumentNullException.ThrowIfNull(application);
        application.Styles.Add(new FluentTheme());
        // 默认字号跟随正文令牌。排在 FluentTheme 之后才能覆盖它的默认值；放在应用级而不是窗口级，
        // 是为了同时覆盖下拉列表、菜单等不在窗口视觉树里的弹出层。
        var typography = new Uri("avares://AiAssistant.Desktop/Styles/DefaultTypography.axaml");
        application.Styles.Add(new StyleInclude(typography) { Source = typography });
        // ShellStyles is application-level so the main, settings and diagnostics windows share the
        // same control themes; it used to be included by MainWindow and never reached child windows.
        var shellStyles = new Uri("avares://AiAssistant.Desktop/Styles/ShellStyles.axaml");
        application.Styles.Add(new StyleInclude(shellStyles) { Source = shellStyles });
        var components = new Uri("avares://AiAssistant.Desktop/Styles/Components.axaml");
        application.Styles.Add(new StyleInclude(components) { Source = components });
        var icons = new Uri("avares://AiAssistant.Desktop/Styles/Icons.axaml");
        application.Resources.MergedDictionaries.Add(new ResourceInclude(icons) { Source = icons });
        ApplyPalette(application, IsHighContrast(application.PlatformSettings));
        // 令牌与主题无关，放在应用级资源里，XAML 通过 {DynamicResource FontSizeBody} 等引用。
        // 系统开启"减少动效"时时长令牌归零，Transition/Animation 立即完成。
        DesignTokens.AddTo(application.Resources, ReducedMotion.IsEnabled());

        // 系统对比度偏好在会话中可被切换（Windows 辅助功能设置），跟着重算即可，
        // 不需要重启应用。
        if (application.PlatformSettings is { } settings)
        {
            settings.ColorValuesChanged += (_, values) =>
                ApplyPalette(application, values.ContrastPreference == ColorContrastPreference.High);
        }
    }

    /// <summary>
    /// Swaps both theme dictionaries. High contrast replaces the VS Code palette with a maximum
    /// contrast one instead of layering on top: Avalonia 12 no longer exposes <c>SystemColors</c>
    /// (it was removed together with <c>ThemeVariant.HighContrast</c>), so the app cannot read the
    /// user's own high-contrast colours. Collapsing to pure foreground/background keeps the light or
    /// dark direction the user picked and guarantees contrast without guessing their palette.
    /// </summary>
    /// <param name="application">Target application.</param>
    /// <param name="highContrast">True when the OS reports a high contrast preference.</param>
    public static void ApplyPalette(Avalonia.Application application, bool highContrast)
    {
        ArgumentNullException.ThrowIfNull(application);

        if (highContrast)
        {
            // 高对比度下明暗跟系统 HC 主题，而不是用户之前保存的应用主题：选了「高对比度黑色」
            // 却因为偏好里存着 light 而得到白底黑字，等于无视了这次设置。
            var hcIsDark = application.PlatformSettings?.GetColorValues().ThemeVariant == PlatformThemeVariant.Dark;
            // 每个键都要独立的字典实例：同一个 ResourceDictionary 挂两个键会抛 "already has a parent"。
            application.Resources.ThemeDictionaries[ThemeVariant.Light] = BuildHighContrastDictionary(hcIsDark);
            application.Resources.ThemeDictionaries[ThemeVariant.Dark] = BuildHighContrastDictionary(hcIsDark);
            return;
        }

        application.Resources.ThemeDictionaries[ThemeVariant.Light] = BuildThemeDictionary(isDark: false);
        application.Resources.ThemeDictionaries[ThemeVariant.Dark] = BuildThemeDictionary(isDark: true);
    }

    /// <summary>True when the platform asks for high contrast; false when no platform settings exist.</summary>
    public static bool IsHighContrast(IPlatformSettings? settings) =>
        settings?.GetColorValues().ContrastPreference == ColorContrastPreference.High;

    /// <summary>
    /// Maximum-contrast palette: one foreground, one background, and an inverted accent. Semantic
    /// colours collapse to the foreground (high contrast users get contrast, not hue); every pairing
    /// here is 21:1 or 19:1, far above the 4.5:1 the normal palette aims for.
    /// </summary>
    /// <param name="isDark">Keeps the user's chosen light/dark direction.</param>
    public static ResourceDictionary BuildHighContrastDictionary(bool isDark)
    {
        var background = isDark ? "#000000" : "#FFFFFF";
        var foreground = isDark ? "#FFFFFF" : "#000000";
        // 卡片比页面深/浅一档，保留面板分组；文字对卡片的对比度仍有 15:1 以上（AAA）。
        var surface = isDark ? "#262626" : "#F0F0F0";
        // Accent fill uses the foreground colour so on-accent text can use the background colour.
        var accentHover = isDark ? "#E6E6E6" : "#1A1A1A";
        var accentPressed = isDark ? "#CCCCCC" : "#333333";
        // 选中态要比卡片本身再深/浅一档，否则在 surface 上几乎看不出来；卡片提亮后选中态同步上移。
        var selection = isDark ? "#404040" : "#D0D0D0";
        var disabledFill = isDark ? "#4D4D4D" : "#B3B3B3";

        var d = new ResourceDictionary();
        void Add(string key, string hex) => d[key] = new SolidColorBrush(Color.Parse(hex));

        Add("PageBackgroundBrush", background);
        Add("CardBackgroundBrush", surface);
        Add("HeaderBackgroundBrush", background);
        Add("HeaderBorderBrush", foreground);
        Add("HeaderTextBrush", foreground);
        Add("HeaderTextSecondaryBrush", foreground);
        Add("HeaderBadgeBackgroundBrush", surface);
        Add("HeaderBadgeForegroundBrush", foreground);
        Add("AccentBrush", foreground);
        Add("AccentTextBrush", foreground);
        Add("BadgeForegroundBrush", foreground);
        Add("AccentSoftBackgroundBrush", background);
        Add("ListSelectionBackgroundBrush", selection);
        Add("TextPrimaryBrush", foreground);
        Add("InputBackgroundBrush", background);
        Add("InputBorderBrush", foreground);
        // Fluent 的占位色是中间灰，落在纯黑输入框上几乎看不见；高对比度下直接给前景色。
        Add("TextControlPlaceholderForeground", foreground);
        Add("OnAccentBrush", background);
        Add("AccentHoverBrush", accentHover);
        Add("AccentPressedBrush", accentPressed);
        Add("AccentDisabledBrush", disabledFill);
        // 禁用态靠控件的不透明度表达，文字仍用前景色，避免出现"灰底黑字"这种低对比组合。
        Add("OnAccentDisabledBrush", foreground);
        Add("ExpanderHeaderBackground", background);
        Add("ExpanderHeaderBackgroundPointerOver", selection);
        Add("ExpanderHeaderBackgroundPressed", selection);
        Add("TextControlBackgroundFocused", background);
        Add("TextControlBackgroundPointerOver", background);
        Add("ComboBoxBackgroundFocused", background);
        Add("ComboBoxBackgroundPointerOver", background);
        Add("DatePickerFlyoutPresenterBackground", surface);
        Add("DatePickerFlyoutPresenterBorderBrush", foreground);
        Add("MutedBrush", foreground);
        Add("SubtleCardBrush", background);
        Add("PlaceholderBrush", background);
        Add("DividerBrush", foreground);
        Add("FocusRingBrush", foreground);
        Add("InfoForegroundBrush", foreground);
        Add("InfoBackgroundBrush", background);
        Add("StatusBarBackgroundBrush", background);
        Add("StatusBarBorderBrush", foreground);
        Add("SuccessForegroundBrush", foreground);
        Add("SuccessBackgroundBrush", background);
        Add("DangerForegroundBrush", foreground);
        Add("DangerBackgroundBrush", background);
        Add("WarningForegroundBrush", foreground);
        Add("WarningBackgroundBrush", background);

        // 覆盖整窗的模态层（快捷键帮助、首启向导）共用同一个半透明遮罩。
        Add("ModalOverlayBrush", "#B3000000");
        // 放大预览层始终是深色画布，保持共用值。
        Add("PreviewOverlayBrush", "#F2000000");
        Add("OverlayTextBrush", "#FFFFFF");
        Add("OverlayMutedBrush", "#C8C8C8");

        return d;
    }

    /// <summary>
    /// Semantic brushes keyed by theme variant, referencing the VS Code Dark Modern / Light Modern
    /// palettes (neutral grays + #0078D4 accent). Controls reference them with {DynamicResource} so
    /// the whole window restyles when the theme toggles.
    /// </summary>
    public static ResourceDictionary BuildThemeDictionary(bool isDark)
    {
        var d = new ResourceDictionary();
        void Add(string key, string hex) => d[key] = new SolidColorBrush(Color.Parse(hex));

        // 放大预览层自带深色画布：两套主题共用同一组值，浅色主题下也是近黑底 + 白字，
        // 否则白色底图会与卡片背景糊成一片。整窗模态层同样与主题无关，二者共用一组资源。
        void AddOverlay()
        {
            Add("ModalOverlayBrush", "#B3000000");
            Add("PreviewOverlayBrush", "#F2000000");
            Add("OverlayTextBrush", "#FFFFFF");
            Add("OverlayMutedBrush", "#C8C8C8");
        }

        if (!isDark)
        {
            // Light Modern
            Add("PageBackgroundBrush", "#F3F3F3");
            Add("CardBackgroundBrush", "#FFFFFF");
            Add("HeaderBackgroundBrush", "#EEEEEE");
            Add("HeaderBorderBrush", "#D4D4D4");
            Add("HeaderTextBrush", "#1F1F1F");
            Add("HeaderTextSecondaryBrush", "#616161");
            Add("HeaderBadgeBackgroundBrush", "#E5E5E5");
            Add("HeaderBadgeForegroundBrush", "#242424");
            Add("AccentBrush", "#0078D4");
            Add("AccentTextBrush", "#005A9E");
            Add("BadgeForegroundBrush", "#005A9E");
            Add("AccentSoftBackgroundBrush", "#D6EBFF");
            Add("ListSelectionBackgroundBrush", "#CCE4FF");
            Add("TextPrimaryBrush", "#1F1F1F");
            Add("InputBackgroundBrush", "#FFFFFF");
            Add("InputBorderBrush", "#D4D4D4");
            // 主按钮三态：Fluent 模板在 hover/pressed 时改的是模板内 ContentPresenter，
            // 只设 Button.Background 会被覆盖成 10% 黑/纯黑，白字直接看不见。
            Add("OnAccentBrush", "#FFFFFF");
            Add("AccentHoverBrush", "#0A6CBF");
            Add("AccentPressedBrush", "#095A9E");
            Add("AccentDisabledBrush", "#C7E0F4");
            Add("OnAccentDisabledBrush", "#6E6E6E");
            // 输入框聚焦/悬停默认吃 Fluent 的 #000000（暗色）与纯白（亮色），与卡片底色不一致。
            Add("ExpanderHeaderBackground", "#F7F7F7");
            Add("ExpanderHeaderBackgroundPointerOver", "#EFEFEF");
            Add("ExpanderHeaderBackgroundPressed", "#EFEFEF");
            Add("TextControlBackgroundFocused", "#FFFFFF");
            Add("TextControlBackgroundPointerOver", "#FFFFFF");
            Add("ComboBoxBackgroundFocused", "#FFFFFF");
            Add("ComboBoxBackgroundPointerOver", "#FFFFFF");
            Add("DatePickerFlyoutPresenterBackground", "#FFFFFF");
            Add("DatePickerFlyoutPresenterBorderBrush", "#C8C8C8");
            Add("MutedBrush", "#616161");
            Add("SubtleCardBrush", "#F3F3F3");
            Add("PlaceholderBrush", "#E5E5E5");
            Add("DividerBrush", "#D4D4D4");
            Add("FocusRingBrush", "#005A9E");
            Add("InfoForegroundBrush", "#005A9E");
            Add("InfoBackgroundBrush", "#D6EBFF");
            Add("StatusBarBackgroundBrush", "#EEEEEE");
            Add("StatusBarBorderBrush", "#D4D4D4");
            // #22863A on #E6F4EA is 4.07:1, below AA for the long assurance paragraphs this colors.
            Add("SuccessForegroundBrush", "#1B6E2E");
            Add("SuccessBackgroundBrush", "#E6F4EA");
            Add("DangerForegroundBrush", "#A1260D");
            Add("DangerBackgroundBrush", "#FBE9E7");
            Add("WarningForegroundBrush", "#895503");
            Add("WarningBackgroundBrush", "#FFF4CE");
            AddOverlay();
        }
        else
        {
            // Dark Modern
            Add("PageBackgroundBrush", "#181818");
            Add("CardBackgroundBrush", "#1F1F1F");
            Add("HeaderBackgroundBrush", "#181818");
            Add("HeaderBorderBrush", "#2D2D2D");
            Add("HeaderTextBrush", "#D4D4D4");
            Add("HeaderTextSecondaryBrush", "#9D9D9D");
            Add("HeaderBadgeBackgroundBrush", "#2D2D2D");
            Add("HeaderBadgeForegroundBrush", "#E0E0E0");
            Add("AccentBrush", "#0078D4");
            Add("AccentTextBrush", "#4CA6E8");
            Add("BadgeForegroundBrush", "#7CC4F5");
            Add("AccentSoftBackgroundBrush", "#123B63");
            Add("ListSelectionBackgroundBrush", "#04395E");
            Add("TextPrimaryBrush", "#D4D4D4");
            Add("InputBackgroundBrush", "#252526");
            Add("InputBorderBrush", "#3C3C3C");
            Add("OnAccentBrush", "#FFFFFF");
            Add("AccentHoverBrush", "#0A6CBF");
            Add("AccentPressedBrush", "#095A9E");
            Add("AccentDisabledBrush", "#1E3A54");
            Add("OnAccentDisabledBrush", "#8C8C8C");
            Add("ExpanderHeaderBackground", "#252526");
            Add("ExpanderHeaderBackgroundPointerOver", "#2D2D2D");
            Add("ExpanderHeaderBackgroundPressed", "#2D2D2D");
            Add("TextControlBackgroundFocused", "#252526");
            Add("TextControlBackgroundPointerOver", "#252526");
            Add("ComboBoxBackgroundFocused", "#252526");
            Add("ComboBoxBackgroundPointerOver", "#252526");
            Add("DatePickerFlyoutPresenterBackground", "#252526");
            Add("DatePickerFlyoutPresenterBorderBrush", "#3F3F3F");
            Add("MutedBrush", "#A8A8A8");
            Add("SubtleCardBrush", "#252526");
            Add("PlaceholderBrush", "#2D2D2D");
            Add("DividerBrush", "#3C3C3C");
            Add("FocusRingBrush", "#4CA6E8");
            Add("InfoForegroundBrush", "#7CC4F5");
            Add("InfoBackgroundBrush", "#123B63");
            Add("StatusBarBackgroundBrush", "#1F1F1F");
            Add("StatusBarBorderBrush", "#2D2D2D");
            Add("SuccessForegroundBrush", "#89D185");
            Add("SuccessBackgroundBrush", "#1E3B2A");
            Add("DangerForegroundBrush", "#F48771");
            Add("DangerBackgroundBrush", "#3B1E1E");
            Add("WarningForegroundBrush", "#CCA700");
            Add("WarningBackgroundBrush", "#3B3410");
            AddOverlay();
        }

        return d;
    }
}
