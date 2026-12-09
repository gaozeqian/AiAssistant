namespace AiAssistant.Application.Ports;

/// <summary>
/// Rule-first application classifier. User overrides win over the built-in substring rules;
/// unknown applications stay in <see cref="ActivityCategory.Uncategorized"/> rather than guessing.
/// The catalog reads preferences on every call so a saved override applies without a restart.
/// </summary>
public sealed class AppCategoryCatalog(IUserPreferencesAdmin? preferences = null)
{
    private static readonly (string Pattern, ActivityCategory Category)[] Rules =
    [
        ("腾讯会议", ActivityCategory.Meetings),
        ("飞书会议", ActivityCategory.Meetings),
        ("zoom", ActivityCategory.Meetings),
        ("teams", ActivityCategory.Meetings),
        ("webex", ActivityCategory.Meetings),
        ("google meet", ActivityCategory.Meetings),
        ("rider", ActivityCategory.Development),
        ("visual studio", ActivityCategory.Development),
        ("vscode", ActivityCategory.Development),
        ("vs code", ActivityCategory.Development),
        ("intellij", ActivityCategory.Development),
        ("pycharm", ActivityCategory.Development),
        ("webstorm", ActivityCategory.Development),
        ("goland", ActivityCategory.Development),
        ("clion", ActivityCategory.Development),
        ("jetbrains", ActivityCategory.Development),
        ("xcode", ActivityCategory.Development),
        ("neovim", ActivityCategory.Development),
        ("vim", ActivityCategory.Development),
        ("terminal", ActivityCategory.Development),
        ("powershell", ActivityCategory.Development),
        ("command prompt", ActivityCategory.Development),
        ("iterm", ActivityCategory.Development),
        ("git", ActivityCategory.Development),
        ("docker", ActivityCategory.Development),
        ("postman", ActivityCategory.Development),
        ("sublime", ActivityCategory.Development),
        ("代码", ActivityCategory.Development),
        ("slack", ActivityCategory.Communication),
        ("discord", ActivityCategory.Communication),
        ("telegram", ActivityCategory.Communication),
        ("whatsapp", ActivityCategory.Communication),
        ("wechat", ActivityCategory.Communication),
        ("微信", ActivityCategory.Communication),
        ("feishu", ActivityCategory.Communication),
        ("lark", ActivityCategory.Communication),
        ("飞书", ActivityCategory.Communication),
        ("outlook", ActivityCategory.Communication),
        ("mail", ActivityCategory.Communication),
        ("thunderbird", ActivityCategory.Communication),
        ("word", ActivityCategory.Documentation),
        ("excel", ActivityCategory.Documentation),
        ("powerpoint", ActivityCategory.Documentation),
        ("notion", ActivityCategory.Documentation),
        ("obsidian", ActivityCategory.Documentation),
        ("typora", ActivityCategory.Documentation),
        ("confluence", ActivityCategory.Documentation),
        ("pages", ActivityCategory.Documentation),
        ("numbers", ActivityCategory.Documentation),
        ("keynote", ActivityCategory.Documentation),
        ("acrobat", ActivityCategory.Documentation),
        ("chrome", ActivityCategory.Browsing),
        ("edge", ActivityCategory.Browsing),
        ("firefox", ActivityCategory.Browsing),
        ("safari", ActivityCategory.Browsing),
        ("brave", ActivityCategory.Browsing),
        ("arc", ActivityCategory.Browsing),
        ("opera", ActivityCategory.Browsing),
        ("browser", ActivityCategory.Browsing),
        ("figma", ActivityCategory.Design),
        ("photoshop", ActivityCategory.Design),
        ("illustrator", ActivityCategory.Design),
        ("sketch", ActivityCategory.Design),
        ("blender", ActivityCategory.Design),
        ("canva", ActivityCategory.Design),
        ("spotify", ActivityCategory.Media),
        ("vlc", ActivityCategory.Media),
        ("youtube", ActivityCategory.Media),
        ("music", ActivityCategory.Media),
        ("netflix", ActivityCategory.Media),
        ("finder", ActivityCategory.Files),
        ("explorer", ActivityCategory.Files),
        ("total commander", ActivityCategory.Files),
        ("files", ActivityCategory.Files),
        ("calendar", ActivityCategory.Productivity),
        ("todoist", ActivityCategory.Productivity),
        ("ticktick", ActivityCategory.Productivity)
    ];

    public ActivityCategory Resolve(string appName)
    {
        if (string.IsNullOrWhiteSpace(appName))
        {
            return ActivityCategory.Uncategorized;
        }

        var overrides = preferences?.Current.AppCategoryOverrides;
        if (overrides is not null)
        {
            var trimmed = appName.Trim();
            var match = overrides.FirstOrDefault(pair =>
                string.Equals(pair.Key, trimmed, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(match.Key) &&
                ActivityCategoryText.TryParse(match.Value, out var overridden))
            {
                return overridden;
            }
        }

        foreach (var (pattern, category) in Rules)
        {
            if (appName.Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                return category;
            }
        }

        return ActivityCategory.Uncategorized;
    }

    /// <summary>True when the category counts as focused work for the deep-work insight.</summary>
    public static bool IsDeepWork(ActivityCategory category) =>
        category is ActivityCategory.Development
            or ActivityCategory.Documentation
            or ActivityCategory.Design;
}
