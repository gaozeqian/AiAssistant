using System.Globalization;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using Microsoft.Data.Sqlite;

namespace AiAssistant.Storage.Sqlite;

/// <summary>
/// Shared access to the unified <c>reports</c> table. Daily, weekly and range reports share one
/// version column; the domain records stay separate and are mapped by the three repositories.
/// </summary>
internal static class SqliteReportStore
{
    internal const int DailyKind = 0;
    internal const int WeeklyKind = 1;
    internal const int RangeKind = 2;

    internal const string Columns = """
        id, kind, period_start, period_end, version, markdown, payload_json, model_id,
        endpoint_tier, redaction_applied, trigger_source, generated_at_utc,
        review_state, confirmed_at_utc, review_note
        """;

    internal static string Format(DateOnly date) =>
        date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static async Task<(string Id, int Version)> InsertAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        int kind,
        DateOnly periodStart,
        DateOnly periodEnd,
        string markdown,
        string payloadJson,
        string modelId,
        int? endpointTier,
        bool? redactionApplied,
        ReportTriggerSource triggerSource,
        DateTimeOffset generatedAtUtc,
        ReportReviewState? reviewState,
        CancellationToken ct)
    {
        var start = Format(periodStart);
        var end = Format(periodEnd);

        int nextVersion;
        await using (var versionCmd = conn.CreateCommand())
        {
            versionCmd.Transaction = tx;
            versionCmd.CommandText = """
                SELECT COALESCE(MAX(version), 0) + 1
                FROM reports
                WHERE kind = $kind AND period_start = $start AND period_end = $end;
                """;
            versionCmd.Parameters.AddWithValue("$kind", kind);
            versionCmd.Parameters.AddWithValue("$start", start);
            versionCmd.Parameters.AddWithValue("$end", end);
            nextVersion = Convert.ToInt32(await versionCmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }

        var id = StableId.NewReportId(generatedAtUtc);
        await using (var insertCmd = conn.CreateCommand())
        {
            insertCmd.Transaction = tx;
            insertCmd.CommandText = """
                INSERT INTO reports (
                    id, kind, period_start, period_end, version, markdown, payload_json, model_id,
                    endpoint_tier, redaction_applied, trigger_source, generated_at_utc,
                    review_state, confirmed_at_utc, review_note
                ) VALUES (
                    $id, $kind, $start, $end, $version, $markdown, $payload, $model,
                    $tier, $redaction, $trigger, $generatedAt,
                    $reviewState, NULL, NULL
                );
                """;
            insertCmd.Parameters.AddWithValue("$id", id);
            insertCmd.Parameters.AddWithValue("$kind", kind);
            insertCmd.Parameters.AddWithValue("$start", start);
            insertCmd.Parameters.AddWithValue("$end", end);
            insertCmd.Parameters.AddWithValue("$version", nextVersion);
            insertCmd.Parameters.AddWithValue("$markdown", markdown);
            insertCmd.Parameters.AddWithValue("$payload", payloadJson);
            insertCmd.Parameters.AddWithValue("$model", modelId);
            insertCmd.Parameters.AddWithValue("$tier", (object?)endpointTier ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue(
                "$redaction",
                redactionApplied.HasValue ? (redactionApplied.Value ? 1 : 0) : DBNull.Value);
            insertCmd.Parameters.AddWithValue("$trigger", (int)triggerSource);
            insertCmd.Parameters.AddWithValue("$generatedAt", generatedAtUtc.ToUniversalTime().ToString("O"));
            insertCmd.Parameters.AddWithValue(
                "$reviewState",
                reviewState.HasValue ? (int)reviewState.Value : DBNull.Value);
            await insertCmd.ExecuteNonQueryAsync(ct);
        }

        return (id, nextVersion);
    }

    internal static DailyReport ReadDaily(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            DateOnly.ParseExact(reader.GetString(2), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            reader.GetInt32(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            (ModelEndpointTier)reader.GetInt32(8),
            reader.GetInt32(9) != 0,
            (ReportTriggerSource)reader.GetInt32(10),
            DateTimeOffset.Parse(reader.GetString(11), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind))
        {
            ReviewState = reader.IsDBNull(12) ? null : (ReportReviewState)reader.GetInt32(12),
            ConfirmedAtUtc = reader.IsDBNull(13)
                ? null
                : DateTimeOffset.Parse(reader.GetString(13), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            ReviewNote = reader.IsDBNull(14) ? null : reader.GetString(14)
        };

    internal static WeeklyReport ReadWeekly(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            DateOnly.ParseExact(reader.GetString(2), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateOnly.ParseExact(reader.GetString(3), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            reader.GetInt32(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            (ReportTriggerSource)reader.GetInt32(10),
            DateTimeOffset.Parse(reader.GetString(11), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));

    internal static RangeReportRecord ReadRange(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            DateOnly.ParseExact(reader.GetString(2), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateOnly.ParseExact(reader.GetString(3), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            reader.GetInt32(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            (ReportTriggerSource)reader.GetInt32(10),
            DateTimeOffset.Parse(reader.GetString(11), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
}
