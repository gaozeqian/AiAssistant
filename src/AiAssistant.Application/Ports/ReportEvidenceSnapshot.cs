using System.Security.Cryptography;
using AiAssistant.Core.Domain;

namespace AiAssistant.Application.Ports;

public sealed record ReportEvidenceSnapshot(IReadOnlyList<ActivityEvent> Events, string Fingerprint)
{
    /// <summary>仓库在读取证据时取得的删除代际；范围为本地日期闭区间。</summary>
    public (DateOnly FromDate, DateOnly ToDate, long Generation)? DeletionStamp { get; init; }

    /// <summary>按 UTC 时间和事件 ID 升序排列，并为报告相关字段生成带版本的指纹。</summary>
    public static ReportEvidenceSnapshot Create(IEnumerable<ActivityEvent> events, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var orderedEvents = events.OrderBy(item => item.Timestamp.OccurredAtUtc)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToList().AsReadOnly();

        using var sha256 = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, sha256, CryptoStreamMode.Write);
        using var writer = new BinaryWriter(stream);
        writer.Write(orderedEvents.Count);
        foreach (var item in orderedEvents)
        {
            ct.ThrowIfCancellationRequested();
            writer.Write(item.Id);
            writer.Write((int)item.Source);
            writer.Write(item.Timestamp.OccurredAtUtc.UtcTicks);
            writer.Write(item.Timestamp.LocalDate.DayNumber);
            writer.Write(item.Timestamp.TimeZoneId);
            writer.Write(item.Timestamp.UtcOffsetMinutes);
            writer.Write(item.EndedAtUtc?.UtcTicks ?? -1L);
            writer.Write((int)item.Privacy);
            writer.Write(item.AppName);
            writer.Write(item.WindowTitle);
            WriteOptionalText(writer, item.ExtractedText);
            WriteOptionalText(writer, item.Summary);
            // 采集缺口的 reason/count 只存在于元数据里，必须纳入指纹，否则同 ID 的缺口更新不会触发新版本。
            writer.Write(item.Metadata.Count);
            foreach (var pair in item.Metadata.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                writer.Write(pair.Key);
                writer.Write(pair.Value);
            }
        }

        stream.FlushFinalBlock();
        return new ReportEvidenceSnapshot(orderedEvents, $"v2:{Convert.ToHexStringLower(sha256.Hash!)}");
    }

    private static void WriteOptionalText(BinaryWriter writer, string? text)
    {
        writer.Write(text is not null);
        if (text is not null)
        {
            writer.Write(text);
        }
    }
}
