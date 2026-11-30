using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.Exceptions;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Storage.Backup;
using AiAssistant.Storage.KeyStores;
using AiAssistant.Storage.Media;
using AiAssistant.Storage.Sqlite;
using AiAssistant.Storage.Vectors;
using AiAssistant.Testing.Common;

namespace AiAssistant.Storage.Tests;

[Trait("Category", "Unit")]
public sealed class EncryptedStorageTests : IDisposable
{
    private readonly string _tempRoot;

    public EncryptedStorageTests()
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
    public async Task Sqlite3Mc_EncryptsPagesOnDisk_AndRejectsWrongKeyAndCorruptFile()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "case1") };
        var rightKey = RandomNumberGenerator.GetBytes(32);
        var wrongKey = RandomNumberGenerator.GetBytes(32);

        var rightFactory = new EncryptedSqliteConnectionFactory(options, new StaticKeyStore(rightKey));
        var maintenance = new SqliteDatabaseMaintenanceService(rightFactory);
        var mediaStore = new AesGcmMediaStore(rightFactory, new StaticKeyStore(rightKey));
        var repo = new SqliteEventRepository(rightFactory, mediaStore);

        await maintenance.InitializeAsync(CancellationToken.None);

        const string secretMarker = "SUPER_SECRET_PROJECT_CODENAME_AURORA_9941";
        var ts = OccurredTimestamp.FromInstant(DateTimeOffset.UtcNow, TimeZoneInfo.Utc);
        await repo.AppendBatchAsync(
        [
            new ActivityEvent(
                StableId.NewEventId(ts.OccurredAtUtc),
                ts,
                SourceKind.WindowActivity,
                "Code",
                secretMarker,
                extractedText: secretMarker)
        ], CancellationToken.None);

        // Flush WAL into main DB file so raw file inspection covers all pages
        await using (var conn = await rightFactory.OpenConnectionAsync(CancellationToken.None))
        await using (var ckpt = conn.CreateCommand())
        {
            ckpt.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await ckpt.ExecuteNonQueryAsync();
        }

        var rawDbBytes = await File.ReadAllBytesAsync(options.DatabasePath);
        Assert.NotEmpty(rawDbBytes);

        // Unencrypted SQLite starts with "SQLite format 3\0"
        var plainHeader = "SQLite format 3\0"u8.ToArray();
        Assert.False(rawDbBytes.AsSpan(0, Math.Min(16, rawDbBytes.Length)).SequenceEqual(plainHeader));
        Assert.DoesNotContain(secretMarker, Encoding.UTF8.GetString(rawDbBytes), StringComparison.Ordinal);

        // Wrong key must fail with StorageAuthenticationException
        var wrongFactory = new EncryptedSqliteConnectionFactory(options, new StaticKeyStore(wrongKey));
        await Assert.ThrowsAsync<StorageAuthenticationException>(() => wrongFactory.OpenConnectionAsync());

        // Corrupted header must fail with StorageAuthenticationException / StorageIntegrityException
        var corruptOptions = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "case1-corrupt") };
        Directory.CreateDirectory(corruptOptions.DataDirectory);
        await File.WriteAllBytesAsync(corruptOptions.DatabasePath, RandomNumberGenerator.GetBytes(8192));
        var corruptFactory = new EncryptedSqliteConnectionFactory(corruptOptions, new StaticKeyStore(rightKey));
        await Assert.ThrowsAsync<StorageAuthenticationException>(() => corruptFactory.OpenConnectionAsync());
    }

    [Fact]
    public async Task OsKeyStore_SupportsWrapperRotation_AndDiagnosesRevokedPermissions()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "case2") };
        var keyStore = new OsProtectedKeyStore(options);
        var factory = new EncryptedSqliteConnectionFactory(options, keyStore);
        var maintenance = new SqliteDatabaseMaintenanceService(factory);
        var mediaStore = new AesGcmMediaStore(factory, keyStore);

        await maintenance.InitializeAsync(CancellationToken.None);
        var payload = "Encrypted-Screenshot-Bytes-PNG"u8.ToArray();
        var contentRef = await mediaStore.PutAsync(
            new ContentWriteRequest("cnt_rotate_1", ContentKind.ScreenshotPng, payload, DateTimeOffset.UtcNow),
            CancellationToken.None);

        // Rotate wrapper KEK; underlying DEK must remain intact and decrypt existing DB + media
        await keyStore.RotateWrapperKeyAsync(options.MasterKeyId, CancellationToken.None);
        var decrypted = await mediaStore.ReadDecryptedAsync(contentRef.ContentId, CancellationToken.None);
        Assert.Equal(payload, decrypted);

        // Simulate revoked OS keystore access
        keyStore.SimulatePermissionRevoked(true);
        Assert.Equal(CapabilityStatus.PermissionRequired, keyStore.Capability.Status);
        await Assert.ThrowsAsync<PlatformPermissionException>(
            () => keyStore.GetOrCreateMasterKeyAsync(options.MasterKeyId, CancellationToken.None));
    }

    [Fact]
    public async Task AtomicEventWithMedia_RollbackLeavesZeroOrphanedRowsOrMediaFiles_AndDetectsTampering()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "case3") };
        var keyStore = new StaticKeyStore(RandomNumberGenerator.GetBytes(32));
        var factory = new EncryptedSqliteConnectionFactory(options, keyStore);
        var maintenance = new SqliteDatabaseMaintenanceService(factory);
        var mediaStore = new AesGcmMediaStore(factory, keyStore);
        var repo = new SqliteEventRepository(factory, mediaStore);

        await maintenance.InitializeAsync(CancellationToken.None);

        // 1. Inject transaction interruption right before Commit
        options.FaultBeforeEventTransactionCommit = () => throw new InvalidOperationException("Simulated power loss before commit");
        var ts = OccurredTimestamp.FromInstant(DateTimeOffset.UtcNow, TimeZoneInfo.Utc);
        var fakePng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4, 5, 6, 7, 8 };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            repo.AppendWithMediaBatchAsync(
            [
                new EventWithMediaWrite(
                    new ActivityEvent(StableId.NewEventId(ts.OccurredAtUtc), ts, SourceKind.ScreenFrame, "Explorer", "Desktop"),
                    fakePng,
                    ContentKind.ScreenshotPng)
            ], CancellationToken.None));

        var healthAfterRollback = await maintenance.CheckHealthAsync(CancellationToken.None);
        Assert.Equal(0, healthAfterRollback.EventCount);
        Assert.Equal(0, healthAfterRollback.EncryptedBlobCount);
        if (Directory.Exists(options.MediaDirectory))
        {
            Assert.Empty(Directory.EnumerateFiles(options.MediaDirectory, "*.enc", SearchOption.AllDirectories));
        }

        // 2. Remove fault, commit cleanly, verify decryption, tamper detection, and ref-counted deletion
        options.FaultBeforeEventTransactionCommit = null;
        var eventId = StableId.NewEventId(ts.OccurredAtUtc);
        await repo.AppendWithMediaBatchAsync(
        [
            new EventWithMediaWrite(
                new ActivityEvent(eventId, ts, SourceKind.ScreenFrame, "Explorer", "Desktop"),
                fakePng,
                ContentKind.ScreenshotPng)
        ], CancellationToken.None);

        var loaded = await repo.GetByIdAsync(eventId, CancellationToken.None);
        Assert.NotNull(loaded?.MediaRef);

        var encFiles = Directory.GetFiles(options.MediaDirectory, "*.enc", SearchOption.AllDirectories);
        Assert.Single(encFiles);

        // Verify raw file on disk does NOT start with PNG signature
        var diskBytes = await File.ReadAllBytesAsync(encFiles[0]);
        Assert.NotEqual(0x89, diskBytes[0]);

        var roundtrip = await mediaStore.ReadDecryptedAsync(loaded!.MediaRef!.ContentId, CancellationToken.None);
        Assert.Equal(fakePng, roundtrip);

        // Tamper 1 bit in ciphertext -> AES-GCM must throw StorageIntegrityException
        var tampered = diskBytes.ToArray();
        tampered[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(encFiles[0], tampered);
        await Assert.ThrowsAsync<StorageIntegrityException>(
            () => mediaStore.ReadDecryptedAsync(loaded.MediaRef.ContentId, CancellationToken.None));

        // Restore valid ciphertext and delete event -> ref count hits 0 and .enc file is securely erased
        await File.WriteAllBytesAsync(encFiles[0], diskBytes);
        Assert.True(await repo.DeleteEventAsync(eventId, CancellationToken.None));
        Assert.False(File.Exists(encFiles[0]));
    }

    [Fact]
    public async Task EncryptedBackupRestore_AndSchemaDowngradeProtection_WorkAsSpecified()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "case4") };
        var key = RandomNumberGenerator.GetBytes(32);
        var keyStore = new StaticKeyStore(key);
        var factory = new EncryptedSqliteConnectionFactory(options, keyStore);
        var maintenance = new SqliteDatabaseMaintenanceService(factory);
        var mediaStore = new AesGcmMediaStore(factory, keyStore);
        var repo = new SqliteEventRepository(factory, mediaStore);

        await maintenance.InitializeAsync(CancellationToken.None);

        var ts = OccurredTimestamp.FromInstant(DateTimeOffset.UtcNow, TimeZoneInfo.Utc);
        var evId = StableId.NewEventId(ts.OccurredAtUtc);
        await repo.AppendBatchAsync(
        [
            new ActivityEvent(evId, ts, SourceKind.WindowActivity, "Terminal", "git status")
        ], CancellationToken.None);

        var backupKey = maintenance.CreateBackupKey();
        var backupPath = Path.Combine(_tempRoot, "backups", "daily.backup.enc.db");
        await maintenance.BackupEncryptedAsync(backupPath, backupKey, CancellationToken.None);

        // The archive is encrypted under the user key: another key must fail before touching live data.
        await Assert.ThrowsAsync<StorageAuthenticationException>(
            () => maintenance.RestoreEncryptedAsync(
                backupPath,
                maintenance.CreateBackupKey(),
                CancellationToken.None));
        Assert.NotNull(await repo.GetByIdAsync(evId, CancellationToken.None));

        // Purge live DB, then restore from the portable backup
        await repo.PurgeDateAsync(ts.LocalDate, CancellationToken.None);
        Assert.Null(await repo.GetByIdAsync(evId, CancellationToken.None));

        await maintenance.RestoreEncryptedAsync(backupPath, backupKey, CancellationToken.None);
        var restored = await repo.GetByIdAsync(evId, CancellationToken.None);
        Assert.NotNull(restored);
        Assert.Equal("git status", restored!.WindowTitle);

        // Insert future schema version 999 -> InitializeAsync must refuse downgrade write
        await using (var conn = await factory.OpenConnectionAsync(CancellationToken.None))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO schema_migrations(version, name, applied_at_utc) VALUES (999, 'FutureSchema', '2027-01-01T00:00:00Z');";
            await cmd.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<SchemaMigrationException>(() => maintenance.InitializeAsync(CancellationToken.None));
    }

    [Fact]
    public async Task BackupIsSelfContained_AndRestoresIntoColdDirectory()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var dirA = Path.Combine(_tempRoot, "full-src");
        var keyStoreA = new StaticKeyStore(key);
        var factoryA = new EncryptedSqliteConnectionFactory(new StorageOptions { DataDirectory = dirA }, keyStoreA);
        var mediaA = new AesGcmMediaStore(factoryA, keyStoreA);
        var repoA = new SqliteEventRepository(factoryA, mediaA);
        var maintA = new SqliteDatabaseMaintenanceService(factoryA);
        await maintA.InitializeAsync(CancellationToken.None);

        var ts = OccurredTimestamp.FromInstant(DateTimeOffset.UtcNow, TimeZoneInfo.Utc);
        var evId = StableId.NewEventId(ts.OccurredAtUtc);
        await repoA.AppendBatchAsync(
            [new ActivityEvent(evId, ts, SourceKind.WindowActivity, "Terminal", "cross-dir backup")],
            CancellationToken.None);
        await mediaA.PutAsync(
            new ContentWriteRequest("content-1", ContentKind.ScreenshotPng, new byte[] { 0x89, 0x50, 0x4E, 0x47 }.AsMemory(), DateTimeOffset.UtcNow),
            CancellationToken.None);

        // Larger than the 1 MiB chunk size, so the portable container exercises multi-chunk encryption.
        var largeMedia = RandomNumberGenerator.GetBytes(2_500_000);
        await mediaA.PutAsync(
            new ContentWriteRequest("content-large", ContentKind.ScreenshotPng, largeMedia.AsMemory(), DateTimeOffset.UtcNow),
            CancellationToken.None);

        var backupKey = maintA.CreateBackupKey();
        var backupPath = Path.Combine(_tempRoot, "full.aia-backup.zip");
        await maintA.BackupEncryptedAsync(backupPath, backupKey, CancellationToken.None);

        // The outer ZIP exposes only a manifest and the encrypted payload; database, media and the
        // master key stay inside the payload and cannot be read without the backup key.
        using (var zip = ZipFile.OpenRead(backupPath))
        {
            var names = zip.Entries.Select(e => e.FullName).ToArray();
            Assert.Contains("manifest.json", names);
            Assert.Contains("payload.enc", names);
            Assert.DoesNotContain("database/aiassistant.enc.db", names);
            Assert.DoesNotContain(names, n => n.StartsWith("media/", StringComparison.Ordinal));
        }

        // Restore into a cold directory with a fresh, unrelated key store: the portable archive must
        // re-bind the source master key to the target machine.
        var dirB = Path.Combine(_tempRoot, "full-dst");
        var keyStoreB = new StaticKeyStore(RandomNumberGenerator.GetBytes(32));
        var factoryB = new EncryptedSqliteConnectionFactory(new StorageOptions { DataDirectory = dirB }, keyStoreB);
        var mediaB = new AesGcmMediaStore(factoryB, keyStoreB);
        var repoB = new SqliteEventRepository(factoryB, mediaB);
        var maintB = new SqliteDatabaseMaintenanceService(factoryB);
        await maintB.RestoreEncryptedAsync(backupPath, backupKey, CancellationToken.None);

        var restored = await repoB.GetByIdAsync(evId, CancellationToken.None);
        Assert.NotNull(restored);
        Assert.Equal("cross-dir backup", restored!.WindowTitle);

        var restoredLargeMedia = await mediaB.ReadDecryptedAsync("content-large", CancellationToken.None);
        Assert.NotNull(restoredLargeMedia);
        Assert.Equal(largeMedia, restoredLargeMedia);

        var health = await maintB.CheckHealthAsync(CancellationToken.None);
        Assert.Equal(2, health.EncryptedBlobCount);
    }

    [Fact]
    public void BackupKeyCodec_RoundTripsAndAcceptsRelaxedInput()
    {
        var key = BackupKeyCodec.CreateKey();
        Assert.Equal(64, key.Length);

        var parsed = BackupKeyCodec.Parse(key);
        Assert.Equal(32, parsed.Length);
        Assert.Equal(key, BackupKeyCodec.Format(parsed));

        var relaxed = key.Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        Assert.Equal(parsed, BackupKeyCodec.Parse(relaxed));

        Assert.Throws<ArgumentException>(() => BackupKeyCodec.Parse("not-a-backup-key"));
    }

    [Fact]
    public async Task SqliteVecPoc_LoadsAlongsideEncryptedSqlite_SupportsSearchAndModelRebuild()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "case5-vec") };
        var keyStore = new StaticKeyStore(RandomNumberGenerator.GetBytes(32));
        var factory = new EncryptedSqliteConnectionFactory(options, keyStore);
        var maintenance = new SqliteDatabaseMaintenanceService(factory);
        var mediaStore = new AesGcmMediaStore(factory, keyStore);
        var repo = new SqliteEventRepository(factory, mediaStore);
        var vectorIndex = new HybridSqliteVectorIndex(factory);

        await maintenance.InitializeAsync(CancellationToken.None);

        var ts = OccurredTimestamp.FromInstant(DateTimeOffset.UtcNow, TimeZoneInfo.Utc);
        var evCoding = new ActivityEvent("evt_coding", ts, SourceKind.WindowActivity, "Rider", "SqliteEventRepository.cs");
        var evMeeting = new ActivityEvent("evt_meeting", ts, SourceKind.MicrophoneAudio, "TencentMeeting", "Architecture Sync");
        await repo.AppendBatchAsync([evCoding, evMeeting], CancellationToken.None);

        var modelV1 = new VectorModelDescriptor("embeddinggemma-2:740m", "1.0", Dimensions: 4);
        await vectorIndex.UpsertAsync("evt_coding", new float[] { 0.95f, 0.10f, 0.0f, 0.0f }, modelV1, CancellationToken.None);
        await vectorIndex.UpsertAsync("evt_meeting", new float[] { 0.05f, 0.98f, 0.0f, 0.0f }, modelV1, CancellationToken.None);

        var meta = await vectorIndex.GetMetadataAsync(CancellationToken.None);
        Assert.Equal(2, meta.IndexedCount);
        Assert.Equal("embeddinggemma-2:740m", meta.ActiveModel?.ModelId);
        Assert.False(string.IsNullOrWhiteSpace(meta.BackendName));

        var hits = await vectorIndex.SearchAsync(new float[] { 1.0f, 0.0f, 0.0f, 0.0f }, topK: 2, CancellationToken.None);
        Assert.Equal(2, hits.Count);
        Assert.Equal("evt_coding", hits[0].EventId);
        Assert.True(hits[0].Score > hits[1].Score);

        // Changing model or dimensions without RebuildAsync must fail fast
        var modelV2 = new VectorModelDescriptor("bge-m3", "2.0", Dimensions: 6);
        await Assert.ThrowsAsync<StorageIntegrityException>(() =>
            vectorIndex.UpsertAsync("evt_coding", new float[] { 1, 0, 0, 0, 0, 0 }, modelV2, CancellationToken.None));

        // Explicit RebuildAsync switches model & dimensions cleanly
        await vectorIndex.RebuildAsync(modelV2, GenerateV2VectorsAsync, CancellationToken.None);
        var rebuiltHits = await vectorIndex.SearchAsync(new float[] { 0, 1, 0, 0, 0, 0 }, topK: 1, CancellationToken.None);
        Assert.Single(rebuiltHits);
        Assert.Equal("evt_meeting", rebuiltHits[0].EventId);

        static async IAsyncEnumerable<(string EventId, ReadOnlyMemory<float> Embedding)> GenerateV2VectorsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return ("evt_coding", new float[] { 1, 0, 0, 0, 0, 0 });
            yield return ("evt_meeting", new float[] { 0, 1, 0, 0, 0, 0 });
        }
    }

    [Fact]
    public async Task MediaQuotaExceeded_KeepsEventWithoutMedia_WithoutCorruptingDatabase()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "case6-quota") };
        var keyStore = new StaticKeyStore(RandomNumberGenerator.GetBytes(32));
        var factory = new EncryptedSqliteConnectionFactory(options, keyStore);
        var maintenance = new SqliteDatabaseMaintenanceService(factory);
        var mediaStore = new AesGcmMediaStore(factory, keyStore);
        var repo = new SqliteEventRepository(factory, mediaStore);

        await maintenance.InitializeAsync(CancellationToken.None);

        // 媒体上限只有 1 KB：这一帧的 64 KB 截图写不进去，但结构化事件必须照常落库。
        options.MaxStorageQuotaBytes = 1024;
        var ts = OccurredTimestamp.FromInstant(DateTimeOffset.UtcNow, TimeZoneInfo.Utc);
        var largePng = RandomNumberGenerator.GetBytes(64 * 1024);
        var eventId = StableId.NewEventId(ts.OccurredAtUtc);

        await repo.AppendWithMediaBatchAsync(
            [
                new EventWithMediaWrite(
                    new ActivityEvent(eventId, ts, SourceKind.ScreenFrame, "App", "Title"),
                    largePng,
                    ContentKind.ScreenshotPng)
            ], CancellationToken.None);

        var stored = await repo.GetByIdAsync(eventId, CancellationToken.None);
        Assert.NotNull(stored);
        Assert.Null(stored!.MediaRef);
        Assert.Equal(MediaWriteMetadata.SkippedStorageQuota, stored.Metadata[MediaWriteMetadata.SkippedReason]);

        // Lift quota and verify database integrity was preserved
        options.MaxStorageQuotaBytes = null;
        var health = await maintenance.CheckHealthAsync(CancellationToken.None);
        Assert.True(health.IsHealthy);
        Assert.Equal(1, health.EventCount);
    }

    [Fact]
    public async Task AbnormalRestart_RecoversRunningJob_AndPreservesCommittedEventAndMedia()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "case7-restart") };
        var keyStore = new StaticKeyStore(RandomNumberGenerator.GetBytes(32));
        var factory = new EncryptedSqliteConnectionFactory(options, keyStore);
        var clock = new SystemClock();
        var maintenance = new SqliteDatabaseMaintenanceService(factory);
        var mediaStore = new AesGcmMediaStore(factory, keyStore);
        var repository = new SqliteEventRepository(factory, mediaStore);
        var queue = new SqliteReportJobQueue(factory, clock);
        await maintenance.InitializeAsync(CancellationToken.None);

        var timestamp = ((IClock)clock).Now();
        var eventId = StableId.NewEventId(timestamp.OccurredAtUtc);
        var plaintext = Encoding.UTF8.GetBytes("encrypted media surviving restart");
        await repository.AppendWithMediaBatchAsync(
        [
            new EventWithMediaWrite(
                new ActivityEvent(eventId, timestamp, SourceKind.ScreenFrame, "Code", "Before restart"),
                plaintext,
                ContentKind.ScreenshotPng)
        ], CancellationToken.None);
        var enqueued = await queue.EnqueueAsync(
            new ReportJobRequest(timestamp.LocalDate, ReportTriggerSource.Manual),
            CancellationToken.None);
        var running = await queue.ClaimNextPendingAsync(CancellationToken.None);
        Assert.NotNull(running);
        Assert.Equal(ReportJobStatus.Running, running.Status);

        // All operation-scoped connections are closed. Rebuild the object graph as a new process would.
        var restartedFactory = new EncryptedSqliteConnectionFactory(options, keyStore);
        var restartedMaintenance = new SqliteDatabaseMaintenanceService(restartedFactory);
        var restartedMedia = new AesGcmMediaStore(restartedFactory, keyStore);
        var restartedRepository = new SqliteEventRepository(restartedFactory, restartedMedia);
        var restartedQueue = new SqliteReportJobQueue(restartedFactory, clock);
        await restartedMaintenance.InitializeAsync(CancellationToken.None);

        Assert.Equal(1, await restartedQueue.RecoverInterruptedJobsAsync(CancellationToken.None));
        var jobs = await restartedQueue.ListRecentJobsAsync(10, CancellationToken.None);
        Assert.Equal(ReportJobStatus.Pending, Assert.Single(jobs).Status);
        var restoredEvent = await restartedRepository.GetByIdAsync(eventId, CancellationToken.None);
        Assert.NotNull(restoredEvent?.MediaRef);
        var restoredMedia = await restartedMedia.ReadDecryptedAsync(restoredEvent.MediaRef.ContentId, CancellationToken.None);
        Assert.Equal(plaintext, restoredMedia);
        Assert.True((await restartedMaintenance.CheckHealthAsync(CancellationToken.None)).IsHealthy);
        Assert.Equal(enqueued.JobId, running.Id);
    }

    [Fact]
    public async Task SqliteEventRepository_PagesNewestFirst_WithStableOrderAndNoDuplicates()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "paging") };
        var key = RandomNumberGenerator.GetBytes(32);
        var factory = new EncryptedSqliteConnectionFactory(options, new StaticKeyStore(key));
        var maintenance = new SqliteDatabaseMaintenanceService(factory);
        var mediaStore = new AesGcmMediaStore(factory, new StaticKeyStore(key));
        var repository = new SqliteEventRepository(factory, mediaStore);
        await maintenance.InitializeAsync(CancellationToken.None);

        // Half of the rows share a timestamp on purpose: paging must stay a total order,
        // otherwise LIMIT/OFFSET duplicates or skips rows between pages.
        var start = new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.Zero);
        var events = new List<ActivityEvent>();
        for (var i = 0; i < 250; i++)
        {
            var instant = start.AddSeconds(i / 2);
            events.Add(new ActivityEvent(
                $"e{i:D4}",
                OccurredTimestamp.FromInstant(instant, TimeZoneInfo.Utc),
                SourceKind.WindowActivity,
                "App",
                "row " + i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        await repository.AppendBatchAsync(events, CancellationToken.None);

        var localDate = DateOnly.FromDateTime(start.UtcDateTime);
        var firstPage = await ReadPageAsync(repository, localDate, before: null, limit: 100);
        var secondPage = await ReadPageAsync(repository, localDate, CursorFor(events, firstPage[^1]), limit: 100);
        var thirdPage = await ReadPageAsync(repository, localDate, CursorFor(events, secondPage[^1]), limit: 100);

        Assert.Equal(100, firstPage.Count);
        Assert.Equal(100, secondPage.Count);
        Assert.Equal(50, thirdPage.Count);
        Assert.Equal(250, firstPage.Concat(secondPage).Concat(thirdPage).Distinct().Count());
        Assert.Equal("e0249", firstPage[0]);
        Assert.Equal("e0000", thirdPage[^1]);

        // Newest-first query: ids strictly decrease inside a page.
        Assert.True(string.CompareOrdinal(firstPage[0], firstPage[1]) > 0);

        // A row captured after page 1 was read must not shift the next page: the cursor still
        // points at the last row the user actually saw.
        var lateEvent = new ActivityEvent(
            "e9999",
            OccurredTimestamp.FromInstant(start.AddHours(2), TimeZoneInfo.Utc),
            SourceKind.WindowActivity,
            "App",
            "late row");
        await repository.AppendBatchAsync([lateEvent], CancellationToken.None);
        var afterInsert = await ReadPageAsync(repository, localDate, CursorFor(events, firstPage[^1]), limit: 100);
        Assert.Equal(secondPage, afterInsert);
        Assert.DoesNotContain("e9999", afterInsert);
    }

    [Fact]
    public async Task ReportSnapshot_ReadsMoreThanTenThousandEventsInChronologicalOrder()
    {
        var repository = await CreateSnapshotRepositoryAsync();
        var fromDate = new DateOnly(2026, 11, 21);
        var toDate = fromDate.AddDays(1);
        var start = new DateTimeOffset(2026, 11, 20, 23, 0, 0, TimeSpan.Zero);
        var tied = OccurredTimestamp.FromStored(start, fromDate, "Test/Plus02", 120);
        var last = OccurredTimestamp.FromStored(start.AddDays(1), toDate, "Test/Plus02", 120);
        var outsideBefore = OccurredTimestamp.FromInstant(start.AddMinutes(30), TimeZoneInfo.Utc);
        var outsideAfter = OccurredTimestamp.FromStored(start.AddDays(2), toDate.AddDays(1), "Test/Plus02", 120);
        var ids = Enumerable.Range(0, 10_001).Select(i => FormattableString.Invariant($"e{i:D5}")).ToArray();

        const string latestId = "a-latest";
        var events = ids.Reverse().Select(id => new ActivityEvent(id, tied, SourceKind.WindowActivity, "App", "Title"))
            .Concat([
                new ActivityEvent(latestId, last, SourceKind.WindowActivity, "App", "Title"),
                new ActivityEvent("outside-before", outsideBefore, SourceKind.WindowActivity, "App", "Title"),
                new ActivityEvent("outside-after", outsideAfter, SourceKind.WindowActivity, "App", "Title")
            ]).ToArray();
        await repository.AppendBatchAsync(events, CancellationToken.None);

        var snapshot = await repository.ReadReportSnapshotAsync(fromDate, toDate, CancellationToken.None);

        Assert.Equal(ids.Append(latestId), snapshot.Events.Select(item => item.Id));
        Assert.Equal(start, snapshot.Events[0].Timestamp.OccurredAtUtc);
        Assert.Equal(start.AddDays(1), snapshot.Events[^1].Timestamp.OccurredAtUtc);
        var daily = await repository.ReadReportSnapshotAsync(fromDate, fromDate, CancellationToken.None);
        Assert.Equal(ids, daily.Events.Select(item => item.Id));
    }

    [Fact]
    public async Task ReportSnapshot_FingerprintChangesWithLateInsertDeleteAndTextUpdate()
    {
        var repository = await CreateSnapshotRepositoryAsync();
        var start = new DateTimeOffset(2026, 11, 21, 8, 0, 0, TimeSpan.Zero);
        var timestamp = OccurredTimestamp.FromInstant(start, TimeZoneInfo.Utc);
        var date = timestamp.LocalDate;
        var longText = new string('证', 4096);
        var existing = new ActivityEvent("existing", timestamp, SourceKind.WindowActivity, "App", "Title", longText + "A");
        var lateTimestamp = OccurredTimestamp.FromInstant(start.AddHours(-1), TimeZoneInfo.Utc);
        var late = new ActivityEvent("late", lateTimestamp, SourceKind.WindowActivity, "App", "Title");

        await repository.AppendBatchAsync([existing], CancellationToken.None);
        var initial = await repository.ReadReportSnapshotAsync(date, date, CancellationToken.None);
        Assert.Matches("^v2:[0-9a-f]{64}$", initial.Fingerprint);

        await repository.AppendBatchAsync([late], CancellationToken.None);
        var afterInsert = await repository.ReadReportSnapshotAsync(date, date, CancellationToken.None);
        Assert.Equal([late.Id, existing.Id], afterInsert.Events.Select(item => item.Id));
        Assert.NotEqual(initial.Fingerprint, afterInsert.Fingerprint);

        Assert.True(await repository.DeleteEventAsync(late.Id, CancellationToken.None));
        var afterDelete = await repository.ReadReportSnapshotAsync(date, date, CancellationToken.None);
        Assert.Equal(existing.Id, Assert.Single(afterDelete.Events).Id);
        Assert.Equal(initial.Fingerprint, afterDelete.Fingerprint);

        await repository.AppendBatchAsync([existing with { ExtractedText = longText + "B" }], CancellationToken.None);
        var afterUpdate = await repository.ReadReportSnapshotAsync(date, date, CancellationToken.None);
        Assert.Equal(longText + "B", Assert.Single(afterUpdate.Events).ExtractedText);
        Assert.NotEqual(initial.Fingerprint, afterUpdate.Fingerprint);

        // 采集缺口的原因/条数只存在于元数据里，必须参与指纹，否则同 ID 的缺口更新不会触发新版本。
        await repository.AppendBatchAsync(
            [existing with { ExtractedText = longText + "B", Metadata = new Dictionary<string, string> { ["capture.gap.reason"] = "overload" } }],
            CancellationToken.None);
        var afterMetadata = await repository.ReadReportSnapshotAsync(date, date, CancellationToken.None);
        Assert.Equal("overload", Assert.Single(afterMetadata.Events).Metadata["capture.gap.reason"]);
        Assert.NotEqual(afterUpdate.Fingerprint, afterMetadata.Fingerprint);
    }

    [Fact]
    public async Task ChangeToken_IsStableUntilEventsChange()
    {
        var repository = await CreateSnapshotRepositoryAsync();
        var start = new DateTimeOffset(2026, 11, 22, 8, 0, 0, TimeSpan.Zero);
        var timestamp = OccurredTimestamp.FromInstant(start, TimeZoneInfo.Utc);
        var date = timestamp.LocalDate;
        var first = new ActivityEvent("a", timestamp, SourceKind.WindowActivity, "App", "Title");
        var second = new ActivityEvent("b", OccurredTimestamp.FromInstant(start.AddMinutes(5), TimeZoneInfo.Utc),
            SourceKind.WindowActivity, "App", "Title");

        await repository.AppendBatchAsync([first], CancellationToken.None);
        var initial = await repository.ReadChangeTokenAsync(date, date, CancellationToken.None);
        Assert.NotNull(initial);
        Assert.Equal(1, initial!.EventCount);

        // 探针必须廉价且稳定：同样的数据两次读取结果一致，补查才能跳过全量快照。
        Assert.Equal(initial, await repository.ReadChangeTokenAsync(date, date, CancellationToken.None));

        await repository.AppendBatchAsync([second], CancellationToken.None);
        var afterInsert = await repository.ReadChangeTokenAsync(date, date, CancellationToken.None);
        Assert.NotEqual(initial, afterInsert);

        Assert.True(await repository.DeleteEventAsync(second.Id, CancellationToken.None));
        var afterDelete = await repository.ReadChangeTokenAsync(date, date, CancellationToken.None);
        Assert.NotEqual(afterInsert, afterDelete);
        Assert.Equal(initial, afterDelete);
    }

    private async Task<IEventRepository> CreateSnapshotRepositoryAsync()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "report-snapshot") };
        var keyStore = new StaticKeyStore(RandomNumberGenerator.GetBytes(32));
        var factory = new EncryptedSqliteConnectionFactory(options, keyStore);
        var maintenance = new SqliteDatabaseMaintenanceService(factory);
        await maintenance.InitializeAsync(CancellationToken.None);
        return new SqliteEventRepository(factory, new AesGcmMediaStore(factory, keyStore));
    }

    private static EventCursor CursorFor(IReadOnlyList<ActivityEvent> events, string eventId)
    {
        var match = events.First(item => item.Id == eventId);
        return new EventCursor(match.Timestamp.OccurredAtUtc, match.Id);
    }

    /// <summary>
    /// 中文没有词边界，unicode61 会把整段 CJK 当成一个 token，因此索引写入前按字切分、查询用短语匹配。
    /// 这条用例锁住"两字词 / 单字 / 删除后失效"三个行为，避免以后把切分器删掉又退回全表 LIKE。
    /// </summary>
    [Fact]
    public async Task ChineseKeywordSearch_FindsSubstring_AndStopsAfterDelete()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var dir = Path.Combine(_tempRoot, "fts-cjk");
        var keyStore = new StaticKeyStore(key);
        var factory = new EncryptedSqliteConnectionFactory(new StorageOptions { DataDirectory = dir }, keyStore);
        var repo = new SqliteEventRepository(factory, new AesGcmMediaStore(factory, keyStore));
        await new SqliteDatabaseMaintenanceService(factory).InitializeAsync(CancellationToken.None);

        var ts = OccurredTimestamp.FromInstant(
            new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
        var id = StableId.NewEventId(ts.OccurredAtUtc);
        await repo.AppendBatchAsync(
            [new ActivityEvent(id, ts, SourceKind.WindowActivity, "银行客户端", "今天在世界银行开会讨论转账")],
            CancellationToken.None);

        Assert.Contains(id, await SearchAsync(repo, ts.LocalDate, "世界"));
        Assert.Contains(id, await SearchAsync(repo, ts.LocalDate, "世"));
        Assert.Contains(id, await SearchAsync(repo, ts.LocalDate, "转账"));
        Assert.DoesNotContain(id, await SearchAsync(repo, ts.LocalDate, "医院"));

        Assert.True(await repo.DeleteEventAsync(id, CancellationToken.None));
        Assert.DoesNotContain(id, await SearchAsync(repo, ts.LocalDate, "世界"));
    }

    /// <summary>
    /// 孤儿清扫有两个必须守住的性质：只删没有 content_refs 行指向的 .enc；跨平台恢复后
    /// relative_path 可能是反斜杠（Windows 生成），不能因此把每个文件都判成孤儿。
    /// </summary>
    [Fact]
    public async Task PurgeOrphans_DeletesOnlyUnreferenced_AndToleratesBackslashPaths()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var dir = Path.Combine(_tempRoot, "orphans");
        var keyStore = new StaticKeyStore(key);
        var factory = new EncryptedSqliteConnectionFactory(new StorageOptions { DataDirectory = dir }, keyStore);
        var mediaStore = new AesGcmMediaStore(factory, keyStore);
        await new SqliteDatabaseMaintenanceService(factory).InitializeAsync(CancellationToken.None);

        await mediaStore.PutAsync(
            new ContentWriteRequest("cnt_keep", ContentKind.ScreenshotPng, "keep-me"u8.ToArray(), DateTimeOffset.UtcNow),
            CancellationToken.None);

        var mediaDir = factory.Options.MediaDirectory;
        var orphanPath = Path.Combine(mediaDir, "20260101", "cnt_orphan.enc");
        Directory.CreateDirectory(Path.GetDirectoryName(orphanPath)!);
        await File.WriteAllBytesAsync(orphanPath, [1, 2, 3]);

        Assert.Equal(1, await mediaStore.PurgeOrphansAsync(CancellationToken.None));
        Assert.False(File.Exists(orphanPath));

        string relativePath;
        await using (var conn = await factory.OpenConnectionAsync(CancellationToken.None))
        await using (var read = conn.CreateCommand())
        {
            read.CommandText = "SELECT relative_path FROM content_refs WHERE content_id = 'cnt_keep';";
            relativePath = (string)(await read.ExecuteScalarAsync(CancellationToken.None))!;
        }

        // 模拟「Windows 上做的备份在 Linux 上恢复」：库里的分隔符是反斜杠。
        await using (var conn = await factory.OpenConnectionAsync(CancellationToken.None))
        await using (var update = conn.CreateCommand())
        {
            update.CommandText = "UPDATE content_refs SET relative_path = $p WHERE content_id = 'cnt_keep';";
            update.Parameters.AddWithValue("$p", relativePath.Replace('/', '\\'));
            await update.ExecuteNonQueryAsync(CancellationToken.None);
        }

        Assert.Equal(0, await mediaStore.PurgeOrphansAsync(CancellationToken.None));
        Assert.True(File.Exists(Path.Combine(mediaDir, relativePath)));
    }

    private static async Task<List<string>> SearchAsync(SqliteEventRepository repo, DateOnly date, string keyword)
    {
        var ids = new List<string>();
        await foreach (var item in repo.QueryAsync(
                           new EventQuery(LocalDate: date, SearchKeyword: keyword, Limit: 20),
                           CancellationToken.None))
        {
            ids.Add(item.Id);
        }

        return ids;
    }

    /// <summary>
    /// The restore swap must be reversible: a failed copy after the live directory was renamed aside
    /// has to put the original contents back byte-for-byte. The previous implementation deleted the
    /// live directory before copying, so a failure there lost every historical screenshot.
    /// </summary>
    [Fact]
    public void SwapDirectoryContents_RollsBackToOriginalBytes()
    {
        var live = Path.Combine(_tempRoot, "swap-live");
        var staged = Path.Combine(_tempRoot, "swap-staged");
        Directory.CreateDirectory(live);
        Directory.CreateDirectory(Path.Combine(staged, "20260101"));
        File.WriteAllText(Path.Combine(live, "old.enc"), "original-bytes");
        File.WriteAllText(Path.Combine(staged, "20260101", "new.enc"), "staged-bytes");

        var rollback = SqliteDatabaseMaintenanceService.SwapDirectoryContents(staged, live);

        Assert.NotNull(rollback);
        Assert.False(File.Exists(Path.Combine(live, "old.enc")));
        Assert.True(File.Exists(Path.Combine(live, "20260101", "new.enc")));

        SqliteDatabaseMaintenanceService.RollbackDirectory(live, rollback);

        Assert.Equal("original-bytes", File.ReadAllText(Path.Combine(live, "old.enc")));
        Assert.False(Directory.Exists(Path.Combine(live, "20260101")));
        Assert.False(Directory.Exists(rollback));
    }

    /// <summary>A backup without media still has to produce an empty media directory, not keep the old one.</summary>
    [Fact]
    public void SwapDirectoryContents_MissingSource_ClearsDestination()
    {
        var live = Path.Combine(_tempRoot, "swap-live-empty");
        Directory.CreateDirectory(live);
        File.WriteAllText(Path.Combine(live, "old.enc"), "original-bytes");

        var rollback = SqliteDatabaseMaintenanceService.SwapDirectoryContents(null, live);

        Assert.NotNull(rollback);
        Assert.True(Directory.Exists(live));
        Assert.Empty(Directory.EnumerateFileSystemEntries(live));

        SqliteDatabaseMaintenanceService.RollbackDirectory(live, rollback);
        Assert.Equal("original-bytes", File.ReadAllText(Path.Combine(live, "old.enc")));
    }

    private static async Task<List<string>> ReadPageAsync(
        SqliteEventRepository repository,
        DateOnly localDate,
        EventCursor? before,
        int limit)
    {
        var ids = new List<string>();
        await foreach (var item in repository.QueryAsync(
                           new EventQuery(LocalDate: localDate, Limit: limit, Descending: true, Before: before),
                           CancellationToken.None))
        {
            ids.Add(item.Id);
        }

        return ids;
    }
}
