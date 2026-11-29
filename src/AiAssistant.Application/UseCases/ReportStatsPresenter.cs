using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AiAssistant.Application.UseCases;

/// <summary>Standup section of a persisted daily report, decoded from <c>stats_json</c>.</summary>
public sealed record ReportStandupView(string Yesterday, string Today, IReadOnlyList<string> Blockers)
{
    public bool HasContent =>
        !string.IsNullOrWhiteSpace(Yesterday) ||
        !string.IsNullOrWhiteSpace(Today) ||
        Blockers.Count > 0;
}

/// <summary>
/// Reads and renders the standup block of <c>stats_json</c>. This lives next to the other stats
/// readers (<see cref="ReportSummaryStatus"/>) instead of in the desktop ViewModel: the JSON shape is
/// a persistence contract, and parsing it in the UI layer meant the same field names were maintained
/// in two places with no compiler help.
/// </summary>
public static class ReportStatsPresenter
{
    public static ReportStandupView ReadStandup(string? statsJson)
    {
        if (string.IsNullOrWhiteSpace(statsJson))
        {
            return new ReportStandupView(string.Empty, string.Empty, []);
        }

        using var document = JsonDocument.Parse(statsJson);
        if (!TryGetProperty(document.RootElement, "Standup", out var standup))
        {
            return new ReportStandupView(string.Empty, string.Empty, []);
        }

        var yesterday = ReadString(standup, "Yesterday");
        var today = ReadString(standup, "Today");
        var blockers = TryGetProperty(standup, "Blockers", out var array) &&
                       array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString())
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item!)
                .ToArray()
            : [];

        return new ReportStandupView(yesterday, today, blockers);
    }

    /// <summary>Display text for the standup panel; empty reports render as "no standup content".</summary>
    public static string Format(string? statsJson)
    {
        ReportStandupView standup;
        try
        {
            standup = ReadStandup(statsJson);
        }
        catch (JsonException)
        {
            return "站会数据格式不可用";
        }

        if (!standup.HasContent)
        {
            return "该版本没有站会内容";
        }

        var blockers = standup.Blockers.Count == 0 ? string.Empty : string.Join("；", standup.Blockers);
        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture, $"昨天：{(string.IsNullOrWhiteSpace(standup.Yesterday) ? "未记录" : standup.Yesterday)}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"今天：{(string.IsNullOrWhiteSpace(standup.Today) ? "未记录" : standup.Today)}");
        builder.Append(CultureInfo.InvariantCulture, $"阻塞：{(string.IsNullOrWhiteSpace(blockers) ? "未从记录确认" : blockers)}");
        return builder.ToString();
    }

    private static string ReadString(JsonElement element, string property) =>
        TryGetProperty(element, property, out var value) && value.ValueKind == JsonValueKind.String
        ? value.GetString() ?? string.Empty
        : string.Empty;

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }
}
