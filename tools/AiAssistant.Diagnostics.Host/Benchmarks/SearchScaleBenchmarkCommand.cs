using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Configuration;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Storage;
using AiAssistant.Storage.KeyStores;
using AiAssistant.Storage.Media;
using AiAssistant.Storage.Sqlite;
using ActivityEvent = AiAssistant.Core.Domain.ActivityEvent;

namespace AiAssistant.Host.Benchmarks;

/// <summary>
/// Seeds an isolated encrypted database with synthetic events and measures keyword-search latency,
/// with emphasis on the two-character Chinese fallback that cannot use the trigram FTS index.
/// No user data directory is read or written; the temporary database is deleted afterwards.
/// </summary>
public sealed class SearchScaleBenchmarkCommand
{
    public const int DefaultEventCount = 100_000;
    private const int SeedBatchSize = 1_000;
    private const int SearchLimit = 60;
    private const int Iterations = 5;

    private static readonly string[] Apps =
        ["Rider", "Chrome", "Code", "Terminal", "Slack", "Excel", "Finder", "Notes"];

    public static async Task<int> RunAsync(string outputPath, int eventCount, CancellationToken ct)
    {
        if (eventCount <= 0)
        {
            Console.Error.WriteLine("Event count must be positive.");
            return 2;
        }

        var root = ArtifactPaths.Resolve(["tmp", "search-scale-benchmark", Guid.NewGuid().ToString("N")]);
        Directory.CreateDirectory(root);
        try
        {
            var options = new StorageOptions { DataDirectory = root };
            var keyStore = new StaticKeyStore(RandomNumberGenerator.GetBytes(32));
            var factory = new EncryptedSqliteConnectionFactory(options, keyStore);
            var maintenance = new SqliteDatabaseMaintenanceService(factory);
            await maintenance.InitializeAsync(ct);
            var mediaStore = new AesGcmMediaStore(factory, keyStore);
            var repository = new SqliteEventRepository(factory, mediaStore);

            var seedWatch = Stopwatch.StartNew();
            await SeedAsync(repository, eventCount, ct);
            seedWatch.Stop();

            // Warm the page cache once; measured runs repeat the same query.
            await CountAsync(repository, "项目", ct);
            var twoCharAll = await MeasureAsync(repository, "项目", DateOnly.MinValue, DateOnly.MaxValue, ct);
            var twoCharWindow = await MeasureAsync(
                repository,
                "项目",
                new DateOnly(2026, 11, 1),
                new DateOnly(2026, 11, 30),
                ct);
            var threeChar = await MeasureAsync(
                repository,
                "项目管理",
                DateOnly.MinValue,
                DateOnly.MaxValue,
                ct);
            var ascii = await MeasureAsync(repository, "Rider", DateOnly.MinValue, DateOnly.MaxValue, ct);

            var markdown = BuildMarkdown(
                eventCount,
                seedWatch.Elapsed,
                twoCharAll,
                twoCharWindow,
                threeChar,
                ascii);
            var directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(outputPath, markdown, ct);
            Console.WriteLine(
                $"Search scale benchmark: events={eventCount} " +
                $"2char-all p50={twoCharAll.MedianMs:F1}ms p95={twoCharAll.P95Ms:F1}ms " +
                $"2char-30d p50={twoCharWindow.MedianMs:F1}ms p95={twoCharWindow.P95Ms:F1}ms");
            Console.WriteLine($"report={Path.GetFullPath(outputPath)}");
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"Search scale benchmark failed ({ex.GetType().Name}): {ex.Message}");
            return 2;
        }
        finally
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                    "Diagnostics.SearchScaleBenchmark.Cleanup",
                    ex);
            }
        }
    }

    private static async Task SeedAsync(SqliteEventRepository repository, int eventCount, CancellationToken ct)
    {
        var start = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        for (var offset = 0; offset < eventCount; offset += SeedBatchSize)
        {
            var count = Math.Min(SeedBatchSize, eventCount - offset);
            var batch = new ActivityEvent[count];
            for (var index = 0; index < count; index++)
            {
                var number = offset + index;
                // Spread events over ~30 days at a 30-second cadence.
                var at = start.AddSeconds(number * 30L);
                var app = Apps[number % Apps.Length];
                var text = number % 10 == 0
                    ? "项目管理 数据库 索引 迁移方案"
                    : number % 5 == 0
                        ? "项目 周会 记录"
                        : $"例行开发记录 {number}";
                batch[index] = new ActivityEvent(
                    $"evt_{number:D6}",
                    OccurredTimestamp.FromInstant(at, TimeZoneInfo.Utc),
                    number % 17 == 0 ? SourceKind.FileActivity : SourceKind.WindowActivity,
                    app,
                    $"工作记录 {number}",
                    extractedText: text,
                    summary: text);
            }

            await repository.AppendBatchAsync(batch, ct);
        }
    }

    private static async Task<Latency> MeasureAsync(
        SqliteEventRepository repository,
        string keyword,
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct)
    {
        var samples = new List<double>(Iterations);
        var resultCount = 0;
        var allTime = fromDate == DateOnly.MinValue && toDate == DateOnly.MaxValue;
        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            ct.ThrowIfCancellationRequested();
            var watch = Stopwatch.StartNew();
            var count = 0;
            await foreach (var _ in repository.QueryAsync(
                               new EventQuery(
                                   FromLocalDate: allTime ? null : fromDate,
                                   ToLocalDate: allTime ? null : toDate,
                                   SearchKeyword: keyword,
                                   Limit: SearchLimit),
                               ct))
            {
                count++;
            }

            watch.Stop();
            resultCount = count;
            samples.Add(watch.Elapsed.TotalMilliseconds);
        }

        samples.Sort();
        return new Latency(
            keyword,
            allTime ? "全部日期" : $"{fromDate:yyyy-MM-dd} 至 {toDate:yyyy-MM-dd}",
            resultCount,
            samples[samples.Count / 2],
            samples[Math.Min(samples.Count - 1, (int)Math.Ceiling(samples.Count * 0.95) - 1)]);
    }

    private static async Task<int> CountAsync(
        SqliteEventRepository repository,
        string keyword,
        CancellationToken ct)
    {
        var count = 0;
        await foreach (var _ in repository.QueryAsync(
                           new EventQuery(SearchKeyword: keyword, Limit: SearchLimit),
                           ct))
        {
            count++;
        }

        return count;
    }

    private static string BuildMarkdown(
        int eventCount,
        TimeSpan seedDuration,
        Latency twoCharAll,
        Latency twoCharWindow,
        Latency threeChar,
        Latency ascii)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# 10 万事件关键词检索延迟基准");
        builder.AppendLine();
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"- 合成事件：{eventCount} 条（加密 SQLite，FTS5 trigram + 触发器）");
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"- 种子写入：{seedDuration.TotalSeconds:F1} 秒");
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"- 每次查询上限：{SearchLimit} 条 · 迭代 {Iterations} 次 · 时间为本机墙钟");
        builder.AppendLine("- 说明：语料为合成文本，不含个人数据；临时数据库在报告写出后删除。");
        builder.AppendLine();
        builder.AppendLine("| 查询 | 日期范围 | 命中上限内条数 | p50 (ms) | p95 (ms) |");
        builder.AppendLine("|---|---|---:|---:|---:|");
        AppendRow(builder, twoCharAll);
        AppendRow(builder, twoCharWindow);
        AppendRow(builder, threeChar);
        AppendRow(builder, ascii);
        builder.AppendLine();
        builder.AppendLine(threeChar.P95Ms <= 300
            ? "结论：3 字中文走 FTS5，p95 在 300ms 预算内。"
            : "结论：3 字中文 FTS5 已超出 300ms 预算，需要检查索引或磁盘状态。");
        builder.AppendLine(twoCharAll.P95Ms <= 300
            ? "结论：2 字中文 LIKE 回退在 10 万事件下仍处于 300ms 预算内。"
            : "结论：2 字中文 LIKE 回退超出 300ms 预算；这是 trigram 限制下的已知成本，可考虑二元组索引或限制时间范围。");
        return builder.ToString();
    }

    private static void AppendRow(StringBuilder builder, Latency latency) =>
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"| `{latency.Keyword}` | {latency.Range} | {latency.ResultCount} | {latency.MedianMs:F1} | {latency.P95Ms:F1} |");

    private sealed record Latency(
        string Keyword,
        string Range,
        int ResultCount,
        double MedianMs,
        double P95Ms);
}
