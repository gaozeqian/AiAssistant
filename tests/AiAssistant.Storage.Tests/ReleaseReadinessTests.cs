using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.Exceptions;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Storage.KeyStores;
using AiAssistant.Storage.Media;
using AiAssistant.Storage.Sqlite;
using AiAssistant.Testing.Common;

namespace AiAssistant.Storage.Tests;

/// <summary>S9 release gates: forward migration, user-initiated deletion and key-loss fault injection.</summary>
[Trait("Category", "Unit")]
public sealed class ReleaseReadinessTests : IDisposable
{
    private readonly string _tempRoot;

    public ReleaseReadinessTests()
    {
        _tempRoot = TempArtifactDirectory.CreatePath("storage");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore transient OS cleanup locks in temp dir
        }
    }

    [Fact]
    public async Task SchemaUpgrade_FromV1ToCurrent_PreservesEventsAndVoiceCommands()
    {
        var storage = await CreateStorageAsync("upgrade");
        var timestamp = OccurredTimestamp.FromInstant(new DateTimeOffset(2026, 11, 20, 1, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
        await storage.Repository.AppendBatchAsync(
        [
            new ActivityEvent("e-upgrade", timestamp, SourceKind.WindowActivity, "Code", "升级前的事件")
        ], CancellationToken.None);

        // Rewind the schema to v1 exactly as an older build would have left it.
        await using (var connection = await storage.Factory.OpenConnectionAsync(CancellationToken.None))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO voice_commands (
                    id, occurred_at_utc, wake_word, transcript, intent, params_json, endpoint_tier, response_ref, audio_content_id, audio_cleared_at_utc
                ) VALUES ('v1-row', '2026-11-20T01:00:00.0000000+00:00', '你好时光', '暂停采集', 'PauseCapture', '{}', 0, NULL, NULL, NULL);
                ALTER TABLE voice_commands DROP COLUMN audio_content_id;
                ALTER TABLE voice_commands DROP COLUMN audio_cleared_at_utc;
                -- 回退后续迁移创建的列和表，才能从 v1 重放迁移。
                DROP TABLE IF EXISTS weekly_reports;
                ALTER TABLE report_jobs DROP COLUMN kind;
                DROP TABLE report_evidence_deletions;
                DELETE FROM schema_migrations WHERE version >= 2;
                """;
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }

        // The Host runs the migration service at startup, not on every connection open.
        await new SqliteDatabaseMaintenanceService(storage.Factory).InitializeAsync(CancellationToken.None);
        await using var upgraded = await storage.Factory.OpenConnectionAsync(CancellationToken.None);
        var version = await SchemaMigrator.GetCurrentVersionAsync(upgraded, CancellationToken.None);
        Assert.Equal(SchemaVersion.Current.Number, version.Number);

        await using (var check = upgraded.CreateCommand())
        {
            check.CommandText = "SELECT audio_content_id, audio_cleared_at_utc FROM voice_commands WHERE id = 'v1-row';";
            await using var reader = await check.ExecuteReaderAsync(CancellationToken.None);
            Assert.True(await reader.ReadAsync(CancellationToken.None));
            Assert.True(reader.IsDBNull(0));
            Assert.True(reader.IsDBNull(1));
        }

        var restored = await storage.Repository.GetByIdAsync("e-upgrade", CancellationToken.None);
        Assert.NotNull(restored);
        Assert.Equal("升级前的事件", restored.WindowTitle);
    }

    [Fact]
    public async Task PurgeDate_RemovesOnlyThatDateIncludingMediaReportsAndJobs()
    {
        var storage = await CreateStorageAsync("purge-date");
        var reports = new SqliteReportRepository(storage.Factory);
        var jobs = new SqliteReportJobQueue(storage.Factory, new SystemClock());
        var deletion = new DataDeletionService(storage.Factory, storage.Repository);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var tomorrow = today.AddDays(1);
        await AppendWithMediaAsync(storage.Repository, today, "purge-media");
        await AppendWithMediaAsync(storage.Repository, tomorrow, "keep-media");
        await AppendReportAsync(reports, today, "# 今天");
        await AppendReportAsync(reports, tomorrow, "# 明天");
        await jobs.EnqueueAsync(new ReportJobRequest(today, ReportTriggerSource.Manual), CancellationToken.None);
        await jobs.EnqueueAsync(new ReportJobRequest(tomorrow, ReportTriggerSource.Manual), CancellationToken.None);

        var result = await deletion.PurgeDateAsync(today, CancellationToken.None);

        Assert.True(result.EventsDeleted >= 1);
        Assert.True(result.ReportsDeleted >= 1);
        Assert.True(result.JobsDeleted >= 1);
        Assert.Null(await reports.GetLatestAsync(today, CancellationToken.None));
        Assert.NotNull(await reports.GetLatestAsync(tomorrow, CancellationToken.None));

        var recentJobs = await jobs.ListRecentJobsAsync(50, CancellationToken.None);
        Assert.DoesNotContain(recentJobs, job => job.TargetDate == today);
        Assert.Contains(recentJobs, job => job.TargetDate == tomorrow);

        var mediaFiles = Directory.EnumerateFiles(storage.Factory.Options.MediaDirectory, "*.enc", SearchOption.AllDirectories).ToArray();
        Assert.Single(mediaFiles);
        var surviving = await storage.Repository.GetByIdAsync("e-keep-media", CancellationToken.None);
        Assert.NotNull(surviving?.MediaRef);
        var mediaStore = new AesGcmMediaStore(storage.Factory, new StaticKeyStore(storage.Key));
        var decrypted = await mediaStore.ReadDecryptedAsync(surviving.MediaRef.ContentId, CancellationToken.None);
        Assert.Equal("encrypted payload for keep-media", Encoding.UTF8.GetString(decrypted!));

        var dates = await storage.Repository.ListActiveDatesAsync(CancellationToken.None);
        Assert.DoesNotContain(today, dates);
        Assert.Contains(tomorrow, dates);
    }

    [Fact]
    public async Task PurgeDate_RunsOffTheCallingThread_SoTheDesktopUiStaysResponsive()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "purge-offload") };
        var recording = new ThreadRecordingKeyStore(new StaticKeyStore(RandomNumberGenerator.GetBytes(32)));
        var factory = new EncryptedSqliteConnectionFactory(options, recording);
        await new SqliteDatabaseMaintenanceService(factory).InitializeAsync(CancellationToken.None);
        var repository = new SqliteEventRepository(factory, new AesGcmMediaStore(factory, recording));
        var deletion = new DataDeletionService(factory, repository);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await AppendWithMediaAsync(repository, today, "offload-media");
        recording.LastReadThreadId = 0;

        // 调用方必须是一条专用线程：xUnit 本身跑在线程池线程上，直接比较 ID 会因为
        // Task.Run 复用同一池线程而偶发相等（CI 三平台都复现过）。
        var callerThread = 0;
        DataDeletionResult? result = null;
        var caller = new Thread(() =>
        {
            callerThread = Environment.CurrentManagedThreadId;
            result = deletion.PurgeDateAsync(today, CancellationToken.None).GetAwaiter().GetResult();
        });
        caller.Start();
        caller.Join();

        // Microsoft.Data.Sqlite's async APIs are synchronous; running the purge inline on the
        // caller (the Avalonia UI thread) froze the window, so the core must be dispatched.
        Assert.NotNull(result);
        Assert.True(result!.EventsDeleted >= 1);
        Assert.NotEqual(0, recording.LastReadThreadId);
        Assert.NotEqual(callerThread, recording.LastReadThreadId);
    }

    [Fact]
    public async Task PurgeAll_RemovesEveryTableAndBlob_AndDatabaseStaysUsable()
    {
        var storage = await CreateStorageAsync("purge-all");
        var reports = new SqliteReportRepository(storage.Factory);
        var jobs = new SqliteReportJobQueue(storage.Factory, new SystemClock());
        var voiceLog = new SqliteVoiceCommandLog(storage.Factory);
        var deletion = new DataDeletionService(storage.Factory, storage.Repository);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await AppendWithMediaAsync(storage.Repository, today, "all-media-1");
        await AppendWithMediaAsync(storage.Repository, today.AddDays(-1), "all-media-2");
        await AppendReportAsync(reports, today, "# 日报");
        await jobs.EnqueueAsync(new ReportJobRequest(today, ReportTriggerSource.Manual), CancellationToken.None);
        await voiceLog.AppendAsync(
            new VoiceCommandLogRecord("voice-1", DateTimeOffset.UtcNow, "你好时光", "暂停采集", "PauseCapture", "{}", ModelEndpointTier.LocalOffline, null, null),
            CancellationToken.None);
        Assert.NotEmpty(Directory.EnumerateFiles(storage.Factory.Options.MediaDirectory, "*.enc", SearchOption.AllDirectories));

        var result = await deletion.PurgeAllAsync(CancellationToken.None);

        Assert.True(result.Total >= 4);
        Assert.Empty(await storage.Repository.ListActiveDatesAsync(CancellationToken.None));
        Assert.Empty(Directory.EnumerateFiles(storage.Factory.Options.MediaDirectory, "*.enc", SearchOption.AllDirectories));
        Assert.Empty(await jobs.ListRecentJobsAsync(50, CancellationToken.None));
        Assert.Equal(0, await ScalarAsync(storage.Factory, "SELECT COUNT(*) FROM daily_reports;"));
        Assert.Equal(0, await ScalarAsync(storage.Factory, "SELECT COUNT(*) FROM voice_commands;"));
        Assert.Equal(0, await ScalarAsync(storage.Factory, "SELECT COUNT(*) FROM content_refs;"));

        // The database must remain fully usable after a purge.
        var timestamp = OccurredTimestamp.FromInstant(DateTimeOffset.UtcNow, TimeZoneInfo.Utc);
        await storage.Repository.AppendBatchAsync(
        [
            new ActivityEvent("after-purge", timestamp, SourceKind.WindowActivity, "Code", "清理后仍可写入")
        ], CancellationToken.None);
        Assert.NotNull(await storage.Repository.GetByIdAsync("after-purge", CancellationToken.None));
    }

    [Theory]
    [InlineData("day")]
    [InlineData("all")]
    [InlineData("event")]
    [InlineData("repository-day")]
    public async Task Deletion_BlocksStaleDailyAndWeeklyAppends(string scope)
    {
        var storage = await CreateStorageAsync($"deletion-{scope}");
        IReportRepository daily = new SqliteReportRepository(storage.Factory);
        IWeeklyReportRepository weekly = new SqliteWeeklyReportRepository(storage.Factory);
        var deletion = new DataDeletionService(storage.Factory, storage.Repository);
        var monday = new DateOnly(2026, 11, 23);
        var wednesday = monday.AddDays(2);
        var sunday = monday.AddDays(6);
        var nextMonday = monday.AddDays(7);
        var nextSunday = monday.AddDays(13);
        var ct = CancellationToken.None;
        var at = new DateTimeOffset(wednesday.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        var evidence = new ActivityEvent("deleted-evidence", OccurredTimestamp.FromInstant(at, TimeZoneInfo.Utc),
            SourceKind.WindowActivity, "Code", "已删除证据");
        await storage.Repository.AppendBatchAsync([evidence], ct);
        var dailySnapshot = await storage.Repository.ReadReportSnapshotAsync(wednesday, wednesday, ct);
        var weeklySnapshot = await storage.Repository.ReadReportSnapshotAsync(monday, sunday, ct);
        var mondaySnapshot = await storage.Repository.ReadReportSnapshotAsync(monday, monday, ct);
        var nextWeekSnapshot = await storage.Repository.ReadReportSnapshotAsync(nextMonday, nextSunday, ct);
        Assert.Single(dailySnapshot.Events);
        Assert.Single(weeklySnapshot.Events);

        await daily.AppendAsync(wednesday, "# 日报", "{}", "fake", ModelEndpointTier.LocalOffline, true,
            ReportTriggerSource.Manual, at, dailySnapshot, ct);
        await weekly.AppendAsync(monday, sunday, "# 周报", "{}", "fake", ReportTriggerSource.Manual, at, weeklySnapshot, ct);
        switch (scope)
        {
            case "day":
                Assert.Equal(1, (await deletion.PurgeDateAsync(wednesday, ct)).EventsDeleted);
                break;
            case "all":
                Assert.Equal(1, (await deletion.PurgeAllAsync(ct)).EventsDeleted);
                break;
            case "event":
                Assert.True(await storage.Repository.DeleteEventAsync(evidence.Id, ct));
                break;
            case "repository-day":
                Assert.Equal(1, await storage.Repository.PurgeDateAsync(wednesday, ct));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scope));
        }

        await Assert.ThrowsAsync<ReportEvidenceDeletedException>(() => daily.AppendAsync(
            wednesday, "# 旧日报", "{}", "fake", ModelEndpointTier.LocalOffline, true, ReportTriggerSource.Manual,
            at, dailySnapshot, ct));
        await Assert.ThrowsAsync<ReportEvidenceDeletedException>(() => weekly.AppendAsync(
            monday, sunday, "# 旧周报", "{}", "fake", ReportTriggerSource.Manual, at, weeklySnapshot, ct));
        Assert.Empty(await daily.ListVersionsAsync(wednesday, ct));
        Assert.Empty(await weekly.ListVersionsAsync(monday, ct));

        var freshDaily = await storage.Repository.ReadReportSnapshotAsync(wednesday, wednesday, ct);
        var freshWeekly = await storage.Repository.ReadReportSnapshotAsync(monday, sunday, ct);
        Assert.Empty(freshDaily.Events);
        Assert.Empty(freshWeekly.Events);
        Assert.Equal(1, (await daily.AppendAsync(wednesday, "# 新日报", "{}", "fake", ModelEndpointTier.LocalOffline,
            true, ReportTriggerSource.Manual, at, freshDaily, ct)).Version);
        Assert.Equal(1, (await weekly.AppendAsync(monday, sunday, "# 新周报", "{}", "fake", ReportTriggerSource.Manual,
            at, freshWeekly, ct)).Version);

        if (scope == "all")
        {
            await Assert.ThrowsAsync<ReportEvidenceDeletedException>(() => daily.AppendAsync(
                monday, "# 周一日报", "{}", "fake", ModelEndpointTier.LocalOffline, true, ReportTriggerSource.Manual,
                at, mondaySnapshot, ct));
            await Assert.ThrowsAsync<ReportEvidenceDeletedException>(() => weekly.AppendAsync(
                nextMonday, nextSunday, "# 下周周报", "{}", "fake", ReportTriggerSource.Manual, at, nextWeekSnapshot, ct));
        }
        else
        {
            Assert.Equal(1, (await daily.AppendAsync(monday, "# 周一日报", "{}", "fake", ModelEndpointTier.LocalOffline,
                true, ReportTriggerSource.Manual, at, mondaySnapshot, ct)).Version);
            Assert.Equal(1, (await weekly.AppendAsync(nextMonday, nextSunday, "# 下周周报", "{}", "fake",
                ReportTriggerSource.Manual, at, nextWeekSnapshot, ct)).Version);
        }
    }

    [Fact]
    public async Task PurgingAnotherDayInTheWeek_InvalidatesSnapshotEvenWhenTheDayIsEmpty()
    {
        var storage = await CreateStorageAsync("two-weekly-deletions");
        var deletion = new DataDeletionService(storage.Factory, storage.Repository);
        var weekly = new SqliteWeeklyReportRepository(storage.Factory);
        var monday = new DateOnly(2026, 11, 23);
        var sunday = monday.AddDays(6);
        var ct = CancellationToken.None;
        await deletion.PurgeDateAsync(monday, ct);
        var snapshot = await storage.Repository.ReadReportSnapshotAsync(monday, sunday, ct);

        var result = await deletion.PurgeDateAsync(sunday, ct);

        Assert.Equal(0, result.EventsDeleted);
        await Assert.ThrowsAsync<ReportEvidenceDeletedException>(() => weekly.AppendAsync(
            monday, sunday, "# 旧周报", "{}", "fake", ReportTriggerSource.Manual, DateTimeOffset.UtcNow, snapshot, ct));
        Assert.Empty(await weekly.ListVersionsAsync(monday, ct));
    }

    [Fact]
    public async Task FailedDatePurge_RollsBackRowsAndKeepsReferencedMedia()
    {
        var storage = await CreateStorageAsync("purge-rollback");
        var date = new DateOnly(2026, 11, 25);
        var ct = CancellationToken.None;
        var daily = new SqliteReportRepository(storage.Factory);
        var jobs = new SqliteReportJobQueue(storage.Factory, new SystemClock());
        await AppendWithMediaAsync(storage.Repository, date, "rollback-media");
        await AppendReportAsync(daily, date, "# 日报");
        await jobs.EnqueueAsync(new ReportJobRequest(date, ReportTriggerSource.Manual), ct);
        var before = await storage.Repository.ReadReportSnapshotAsync(date, date, ct);

        await using (var conn = await storage.Factory.OpenConnectionAsync(ct))
        await using (var command = conn.CreateCommand())
        {
            command.CommandText = """
                CREATE TRIGGER fail_report_job_delete BEFORE DELETE ON report_jobs
                BEGIN SELECT RAISE(ABORT, 'test rollback'); END;
                """;
            await command.ExecuteNonQueryAsync(ct);
        }

        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() =>
            new DataDeletionService(storage.Factory, storage.Repository).PurgeDateAsync(date, ct));

        Assert.Single(await daily.ListVersionsAsync(date, ct));
        Assert.Single(await jobs.ListRecentJobsAsync(10, ct));
        var after = await storage.Repository.ReadReportSnapshotAsync(date, date, ct);
        Assert.Equal(before.DeletionStamp, after.DeletionStamp);
        var contentId = Assert.Single(after.Events).MediaRef!.ContentId;
        var mediaStore = new AesGcmMediaStore(storage.Factory, new StaticKeyStore(storage.Key));
        Assert.Equal("encrypted payload for rollback-media", Encoding.UTF8.GetString((await mediaStore.ReadDecryptedAsync(contentId, ct))!));
    }

    [Fact]
    public async Task MissingKeyMaterial_FailsDiagnosably_WithoutCorruptingDatabase()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "key-loss") };
        var keyStore = new OsProtectedKeyStore(options);
        var factory = new EncryptedSqliteConnectionFactory(options, keyStore);
        var maintenance = new SqliteDatabaseMaintenanceService(factory);
        var mediaStore = new AesGcmMediaStore(factory, keyStore);
        var repository = new SqliteEventRepository(factory, mediaStore);
        await maintenance.InitializeAsync(CancellationToken.None);
        var timestamp = OccurredTimestamp.FromInstant(DateTimeOffset.UtcNow, TimeZoneInfo.Utc);
        await repository.AppendBatchAsync(
        [
            new ActivityEvent("key-loss", timestamp, SourceKind.WindowActivity, "Code", "密钥丢失前的事件")
        ], CancellationToken.None);

        await using (var connection = await factory.OpenConnectionAsync(CancellationToken.None))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }

        var beforeBytes = await File.ReadAllBytesAsync(options.DatabasePath);
        Directory.Delete(options.KeyStoreDirectory, recursive: true);

        await Assert.ThrowsAsync<StorageAuthenticationException>(() =>
            repository.ListActiveDatesAsync(CancellationToken.None));

        var afterBytes = await File.ReadAllBytesAsync(options.DatabasePath);
        Assert.Equal(beforeBytes.Length, afterBytes.Length);
        Assert.True(beforeBytes.AsSpan().SequenceEqual(afterBytes));
    }

    private async Task<StorageFixture> CreateStorageAsync(string name)
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, name) };
        var key = RandomNumberGenerator.GetBytes(32);
        var keyStore = new StaticKeyStore(key);
        var factory = new EncryptedSqliteConnectionFactory(options, keyStore);
        var maintenance = new SqliteDatabaseMaintenanceService(factory);
        await maintenance.InitializeAsync(CancellationToken.None);
        var mediaStore = new AesGcmMediaStore(factory, keyStore);
        return new StorageFixture(factory, new SqliteEventRepository(factory, mediaStore), key);
    }

    private static async Task AppendWithMediaAsync(SqliteEventRepository repository, DateOnly date, string contentId)
    {
        var timestamp = OccurredTimestamp.FromInstant(
            new DateTimeOffset(date.ToDateTime(new TimeOnly(1, 0)), TimeSpan.Zero),
            TimeZoneInfo.Utc);
        await repository.AppendWithMediaBatchAsync(
        [
            new EventWithMediaWrite(
                new ActivityEvent($"e-{contentId}", timestamp, SourceKind.ScreenFrame, "Code", $"媒体 {contentId}"),
                Encoding.UTF8.GetBytes($"encrypted payload for {contentId}"),
                ContentKind.ScreenshotPng,
                TimeSpan.FromDays(7))
        ], CancellationToken.None);
    }

    private static Task<DailyReport> AppendReportAsync(SqliteReportRepository reports, DateOnly date, string markdown) =>
        reports.AppendAsync(
            date,
            markdown,
            "{}",
            "fake",
            ModelEndpointTier.LocalOffline,
            true,
            ReportTriggerSource.Manual,
            DateTimeOffset.UtcNow,
            CancellationToken.None);

    private static async Task<int> ScalarAsync(EncryptedSqliteConnectionFactory factory, string sql)
    {
        await using var connection = await factory.OpenConnectionAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync(CancellationToken.None);
        return Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    private sealed record StorageFixture(
        EncryptedSqliteConnectionFactory Factory,
        SqliteEventRepository Repository,
        byte[] Key);

    private sealed class ThreadRecordingKeyStore(IKeyStore inner) : IKeyStore
    {
        public CapabilityState Capability => inner.Capability;
        public int LastReadThreadId { get; set; }

        public Task<byte[]> GetOrCreateMasterKeyAsync(string keyId, CancellationToken ct)
        {
            LastReadThreadId = Environment.CurrentManagedThreadId;
            return inner.GetOrCreateMasterKeyAsync(keyId, ct);
        }

        public Task RotateWrapperKeyAsync(string keyId, CancellationToken ct) => inner.RotateWrapperKeyAsync(keyId, ct);

        public Task ImportMasterKeyAsync(string keyId, ReadOnlyMemory<byte> masterKey, CancellationToken ct) =>
            inner.ImportMasterKeyAsync(keyId, masterKey, ct);

        public IKeyStore CreateForDirectory(string dataDirectory) => inner.CreateForDirectory(dataDirectory);
    }
}
