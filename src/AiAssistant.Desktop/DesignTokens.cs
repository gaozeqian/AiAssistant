using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AiAssistant.Desktop;

/// <summary>
/// UI design tokens: type scale, spacing, corner radius and motion duration. <see cref="ShellTheme"/>
/// injects them into application resources so XAML can use <c>{DynamicResource FontSizeBody}</c>;
/// code uses the constants directly. One edit changes every screen.
/// </summary>
public static class DesignTokens
{
    /// <summary>
    /// Six-step type scale. 12 is the body size the whole shell is built around; 18 is reserved for
    /// the brand mark in the header, 20 for screen titles, 24 for Markdown H1 only.
    /// </summary>
    public static class FontSize
    {
        public const double Caption = 11;
        public const double Body = 12;
        public const double Label = 13;
        public const double Title = 15;
        public const double Brand = 18;
        public const double Page = 20;
        public const double Document = 24;
    }

    /// <summary>4/8 spacing scale. Cards use Lg (compact) or Xl (standard); nested blocks use Md.</summary>
    public static class Space
    {
        public const double Xs = 4;
        public const double Sm = 8;
        public const double Md = 12;
        public const double Lg = 16;
        public const double Xl = 24;

        /// <summary>
        /// 覆盖式滚动条宽度（Fluent ScrollBarSize=16）加 2px 安全间隙。诊断页与数据页的根 Grid
        /// 用这个值给滚动条让位；headless 用例断言按钮右缘不得被滚动条压住。
        /// </summary>
        public const double ScrollGutter = 18;
    }

    /// <summary>Three tiers for surfaces plus Xs for sub-20px elements (spinner arrows, bars).</summary>
    public static class Radius
    {
        public const double Xs = 3;
        public const double Sm = 6;
        public const double Md = 10;
        public const double Lg = 14;
    }

    /// <summary>
    /// Body font stack. Inter covers Latin only, so without an explicit CJK family every Chinese
    /// glyph falls back per character: mixed baselines, mixed weight, and macOS/Linux picking a
    /// different face than Windows. Listing the CJK families first makes the fallback deterministic.
    /// </summary>
    public const string FontStack = "Inter, Microsoft YaHei UI, PingFang SC, Noto Sans CJK SC, Segoe UI, sans-serif";

    /// <summary>
    /// Monospace stack for timestamps, log columns, tokens and diff lines. Cascadia Mono ships with
    /// Windows Terminal and falls back to Consolas, then to the platform monospace face.
    /// </summary>
    public const string MonospaceFontStack = "Cascadia Mono, Consolas, monospace";

    /// <summary>Motion durations; zeroed when the OS asks for reduced motion.</summary>
    public static class Motion
    {
        public const int FastMs = 120;
        public const int BaseMs = 160;
        public const int SlowMs = 200;
    }

    /// <summary>Registers every token as an application resource. Called once from <see cref="ShellTheme.Apply"/>.</summary>
    /// <param name="resources">Target dictionary (the application's resource dictionary).</param>
    /// <param name="reducedMotion">When true every motion duration becomes zero.</param>
    public static void AddTo(IResourceDictionary resources, bool reducedMotion = false)
    {
        ArgumentNullException.ThrowIfNull(resources);

        resources["FontSizeCaption"] = FontSize.Caption;
        resources["FontSizeBody"] = FontSize.Body;
        resources["FontSizeLabel"] = FontSize.Label;
        resources["FontSizeTitle"] = FontSize.Title;
        resources["FontSizeBrand"] = FontSize.Brand;
        resources["FontSizePage"] = FontSize.Page;
        resources["FontSizeDocument"] = FontSize.Document;

        // Spacing 属性是 double，Padding/Margin 是 Thickness，两套键分开。
        resources["SpacingXs"] = Space.Xs;
        resources["SpacingSm"] = Space.Sm;
        resources["SpacingMd"] = Space.Md;
        resources["SpacingLg"] = Space.Lg;
        resources["SpacingXl"] = Space.Xl;

        resources["SpaceXs"] = new Thickness(Space.Xs);
        resources["SpaceSm"] = new Thickness(Space.Sm);
        resources["SpaceMd"] = new Thickness(Space.Md);
        resources["SpaceLg"] = new Thickness(Space.Lg);
        resources["SpaceXl"] = new Thickness(Space.Xl);
        resources["ScrollGutterMargin"] = new Thickness(0, 0, Space.ScrollGutter, 0);

        // 按钮内边距按用途命名：主按钮、次按钮、密集表格行内的压缩按钮、顶栏胶囊、深色遮罩上的胶囊。
        // 此前是 16,9 / 14,8 / 6,6 / 10,4 / 12,6 五组魔法值散在样式表和视图里。
        resources["ButtonPadding"] = new Thickness(16, 9);
        resources["ButtonPaddingSecondary"] = new Thickness(14, 8);
        resources["ButtonPaddingCompact"] = new Thickness(6, 6);
        resources["ButtonPaddingChip"] = new Thickness(10, 4);
        resources["ButtonPaddingSegment"] = new Thickness(12, 6);
        resources["ButtonPaddingOverlay"] = new Thickness(12, 6);

        resources["RadiusXs"] = new CornerRadius(Radius.Xs);
        resources["RadiusSm"] = new CornerRadius(Radius.Sm);
        resources["RadiusMd"] = new CornerRadius(Radius.Md);
        resources["RadiusLg"] = new CornerRadius(Radius.Lg);

        resources["FontFamilyBody"] = new FontFamily(FontStack);
        resources["FontFamilyMono"] = new FontFamily(MonospaceFontStack);

        resources["DurationFast"] = TimeSpan.FromMilliseconds(reducedMotion ? 0 : Motion.FastMs);
        resources["DurationBase"] = TimeSpan.FromMilliseconds(reducedMotion ? 0 : Motion.BaseMs);
        resources["DurationSlow"] = TimeSpan.FromMilliseconds(reducedMotion ? 0 : Motion.SlowMs);
    }
}
