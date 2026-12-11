using System.Text.Json;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;

namespace AiAssistant.Application.UseCases;

public sealed record ReportEvidenceClaim(
    string Section,
    string Claim,
    IReadOnlyList<int> EvidenceNumbers);

public sealed record ReportEvidenceItem(
    int Number,
    string EventId,
    string LocalDate,
    string LocalTime,
    string AppName,
    string Title,
    string? Summary);

public sealed record ReportEvidencePayload(
    DateOnly Date,
    int Version,
    string ModelId,
    IReadOnlyList<ReportEvidenceClaim> Claims,
    IReadOnlyList<ReportEvidenceItem> Evidence);

/// <summary>
/// Reads the claim/evidence sidecar written by the report runner. It returns only redacted
/// structured evidence and never touches media blobs.
/// </summary>
public sealed class ReportEvidenceReader(IReportRepository reports)
{
    public async Task<ReportEvidencePayload?> GetAsync(
        DateOnly date,
        int? version,
        CancellationToken ct = default)
    {
        var versions = await reports.ListVersionsAsync(date, ct);
        var report = version is > 0
            ? versions.FirstOrDefault(item => item.Version == version)
            : versions.OrderByDescending(item => item.Version).FirstOrDefault();
        if (report is null)
        {
            return null;
        }

        var claims = new List<ReportEvidenceClaim>();
        var evidence = new List<ReportEvidenceItem>();
        try
        {
            using var document = JsonDocument.Parse(report.StatsJson);
            var root = document.RootElement;
            if (TryGet(root, "Evidence", out var evidenceArray) &&
                evidenceArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in evidenceArray.EnumerateArray())
                {
                    var number = ReadInt(item, "Number");
                    var eventId = ReadString(item, "EventId");
                    if (number <= 0 || eventId.Length == 0)
                    {
                        continue;
                    }

                    evidence.Add(new ReportEvidenceItem(
                        number,
                        eventId,
                        ReadString(item, "LocalDate"),
                        ReadString(item, "LocalTime"),
                        ReadString(item, "AppName"),
                        ReadString(item, "Title"),
                        NullIfEmpty(ReadString(item, "Summary"))));
                }
            }

            if (TryGet(root, "Citations", out var citations) &&
                citations.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in citations.EnumerateArray())
                {
                    var claim = ReadString(item, "Claim");
                    if (claim.Length == 0)
                    {
                        continue;
                    }

                    var numbers = new List<int>();
                    if (TryGet(item, "EvidenceNumbers", out var numberArray) &&
                        numberArray.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var number in numberArray.EnumerateArray())
                        {
                            if (number.TryGetInt32(out var value) && value > 0)
                            {
                                numbers.Add(value);
                            }
                        }
                    }

                    claims.Add(new ReportEvidenceClaim(
                        ReadString(item, "Section"),
                        claim,
                        numbers));
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return new ReportEvidencePayload(date, report.Version, report.ModelId, claims, evidence);
    }

    private static bool TryGet(JsonElement element, string name, out JsonElement value)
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

    private static string ReadString(JsonElement element, string name) =>
        TryGet(element, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static int ReadInt(JsonElement element, string name) =>
        TryGet(element, name, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var result)
            ? result
            : 0;

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;
}
