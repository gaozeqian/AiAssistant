namespace AiAssistant.Application.Ports;

/// <summary>Stable category identifiers used by report aggregation and user overrides.</summary>
public enum ActivityCategory
{
    Development,
    Communication,
    Documentation,
    Meetings,
    Browsing,
    Design,
    Media,
    Files,
    Productivity,
    Uncategorized
}

/// <summary>Chinese labels and parsing for the persisted category identifiers.</summary>
public static class ActivityCategoryText
{
    public static string Label(ActivityCategory category) => category switch
    {
        ActivityCategory.Development => "开发",
        ActivityCategory.Communication => "沟通",
        ActivityCategory.Documentation => "文档",
        ActivityCategory.Meetings => "会议",
        ActivityCategory.Browsing => "浏览",
        ActivityCategory.Design => "设计",
        ActivityCategory.Media => "媒体",
        ActivityCategory.Files => "文件",
        ActivityCategory.Productivity => "效率",
        _ => "未分类"
    };

    public static bool TryParse(string? value, out ActivityCategory category)
    {
        category = ActivityCategory.Uncategorized;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (Enum.TryParse<ActivityCategory>(trimmed, ignoreCase: true, out category) &&
            Enum.IsDefined(category))
        {
            return true;
        }

        foreach (var candidate in Enum.GetValues<ActivityCategory>())
        {
            if (string.Equals(Label(candidate), trimmed, StringComparison.Ordinal))
            {
                category = candidate;
                return true;
            }
        }

        return false;
    }

    public static string ToStorageValue(ActivityCategory category) => category.ToString();
}
