using System.Security.Cryptography;
using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using AiAssistant.Core.Exceptions;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Storage.KeyStores;
using AiAssistant.Storage.Media;
using AiAssistant.Storage.Sqlite;
using AiAssistant.Testing.Common;

namespace AiAssistant.Storage.Tests;

[Trait("Category", "Unit")]
public sealed class RetentionAndQuotaTests : IDisposable
{
    private readonly string _tempRoot = TempArtifactDirectory.CreatePath("retention");

    public RetentionAndQuotaTests() => Directory.CreateDirectory(_tempRoot);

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
            // Best-effort test cleanup
        }
    }

    [Fact]
    public async Task RetentionSettingsStore_PersistsClampedPolicy()
    {
        var directory = Path.Combine(_tempRoot, "settings");
        var store = new RetentionSettingsStore(directory);
        var applied = new List<RetentionSettings>();
        var useCase = new RetentionSettingsUseCase(store, new RecordingApplier(applied));

        var initial = useCase.ApplyCurrent();
        Assert.Equal(RetentionSettings.Default, initial);
        Assert.Single(applied);

        var saved = await useCase.SaveAsync(
            mediaRetentionDays: 0,
            commandAudioRetentionDays: 9999,
            maxStorageGigabytes: -3);

        Assert.Equal(RetentionSettings.MinRetentionDays, saved.MediaRetentionDays);
        Assert.Equal(RetentionSettings.MaxRetentionDays, saved.CommandAudioRetentionDays);
        Assert.Equal(0, saved.MaxStorageGigabytes);
        Assert.Null(saved.MaxStorageBytes);
        Assert.Equal(2, applied.Count);

        var reloaded = new RetentionSettingsStore(directory).Load();
        Assert.Equal(saved, reloaded);
        Assert.True(File.Exists(Path.Combine(directory, "retention.json")));
    }

    [Fact]
    public async Task MediaStore_PurgeOverQuota_ErasesOldestBlobsAndUnlinksReferences()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "quota") };
        var key = RandomNumberGenerator.GetBytes(32);
        var keyStore = new StaticKeyStore(key);
        var factory = new EncryptedSqliteConnectionFactory(options, keyStore);
        var maintenance = new SqliteDatabaseMaintenanceService(factory);
        var media = new AesGcmMediaStore(factory, keyStore);
        await maintenance.InitializeAsync(CancellationToken.None);

        var start = new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);
        var payload = new byte[1000];
        Random.Shared.NextBytes(payload);
        var ids = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var created = start.AddHours(i);
            var reference = await media.PutAsync(
                new ContentWriteRequest(
                    $"cnt_quota_{i}",
                    ContentKind.ScreenshotPng,
                    payload,
                    created,
                    created.AddDays(30)),
                CancellationToken.None);
            ids.Add(reference.ContentId);
        }

        // Each blob occupies 32 bytes of header/nonce/tag plus the payload. The cap measures the media
        // directory only — the database is excluded because it cannot be evicted.
        var perBlob = payload.Length + 32;
        var target = DirectorySize(options.MediaDirectory) - (perBlob / 2);
        var purged = await media.PurgeOverQuotaAsync(target, CancellationToken.None);

        Assert.True(purged >= 1, "至少应淘汰一个媒体");
        Assert.True(DirectorySize(options.MediaDirectory) <= target, "清理后应回到上限以内");
        Assert.Null(await media.ReadDecryptedAsync(ids[0], CancellationToken.None));
        Assert.Equal(3 - purged, Directory.GetFiles(options.MediaDirectory, "*.enc", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task MediaStore_PurgeOverQuota_IgnoresDatabaseSize()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "quota-db") };
        var key = RandomNumberGenerator.GetBytes(32);
        var keyStore = new StaticKeyStore(key);
        var factory = new EncryptedSqliteConnectionFactory(options, keyStore);
        var maintenance = new SqliteDatabaseMaintenanceService(factory);
        var media = new AesGcmMediaStore(factory, keyStore);
        await maintenance.InitializeAsync(CancellationToken.None);

        var created = new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);
        var reference = await media.PutAsync(
            new ContentWriteRequest("cnt_db", ContentKind.ScreenshotPng, new byte[512], created, created.AddDays(30)),
            CancellationToken.None);

        // Cap sits above the media bytes but far below the data directory (database + WAL + media):
        // a large database must never be a reason to erase media.
        var mediaBytes = DirectorySize(options.MediaDirectory);
        var dataBytes = DirectorySize(options.DataDirectory);
        Assert.True(dataBytes > mediaBytes, "用例前提：数据目录应大于媒体目录");

        Assert.Equal(0, await media.PurgeOverQuotaAsync(mediaBytes, CancellationToken.None));
        Assert.NotNull(await media.ReadDecryptedAsync(reference.ContentId, CancellationToken.None));

        // 写入门禁同样只看媒体：数据目录远超上限，也不该拒绝一次不带媒体的写入。
        options.MaxStorageQuotaBytes = mediaBytes;
        factory.EnsureQuotaAllowsWrite(0);
        Assert.Throws<StorageCapacityException>(() => factory.EnsureQuotaAllowsWrite(1));
    }

    [Fact]
    public async Task EventRepository_MediaOverQuota_KeepsStructuredEventWithoutMedia()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "quota-event") };
        var key = RandomNumberGenerator.GetBytes(32);
        var keyStore = new StaticKeyStore(key);
        var factory = new EncryptedSqliteConnectionFactory(options, keyStore);
        var maintenance = new SqliteDatabaseMaintenanceService(factory);
        var media = new AesGcmMediaStore(factory, keyStore);
        var events = new SqliteEventRepository(factory, media);
        await maintenance.InitializeAsync(CancellationToken.None);

        // 先把媒体写到上限，后续任何一帧都必然超限。
        var created = new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);
        await media.PutAsync(
            new ContentWriteRequest("cnt_fill", ContentKind.ScreenshotPng, new byte[2048], created, created.AddDays(30)),
            CancellationToken.None);
        options.MaxStorageQuotaBytes = factory.MediaBytesInUse();

        var timestamp = OccurredTimestamp.FromInstant(created, TimeZoneInfo.Utc);
        var activity = new ActivityEvent(
            "evt_quota_media",
            timestamp,
            SourceKind.ScreenFrame,
            "Rider",
            "Main.cs",
            extractedText: "截图里的正文",
            privacy: PrivacyLevel.LocalOnly);

        await events.AppendWithMediaBatchAsync(
            [new EventWithMediaWrite(activity, new byte[4096], ContentKind.ScreenshotPng)],
            CancellationToken.None);

        var stored = await events.GetByIdAsync("evt_quota_media", CancellationToken.None);
        Assert.NotNull(stored);
        Assert.Null(stored!.MediaRef);
        Assert.Equal("截图里的正文", stored.ExtractedText);
        Assert.Equal(MediaWriteMetadata.SkippedStorageQuota, stored.Metadata[MediaWriteMetadata.SkippedReason]);
    }

    [Fact]
    public async Task MediaStore_PurgeOverQuota_IsNoOpWhenUnderLimit()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "quota-under") };
        var key = RandomNumberGenerator.GetBytes(32);
        var keyStore = new StaticKeyStore(key);
        var factory = new EncryptedSqliteConnectionFactory(options, keyStore);
        var maintenance = new SqliteDatabaseMaintenanceService(factory);
        var media = new AesGcmMediaStore(factory, keyStore);
        await maintenance.InitializeAsync(CancellationToken.None);

        var created = new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);
        var reference = await media.PutAsync(
            new ContentWriteRequest("cnt_under", ContentKind.ScreenshotPng, new byte[128], created, created.AddDays(30)),
            CancellationToken.None);

        Assert.Equal(0, await media.PurgeOverQuotaAsync(1024 * 1024, CancellationToken.None));
        Assert.NotNull(await media.ReadDecryptedAsync(reference.ContentId, CancellationToken.None));
    }

    private sealed class RecordingApplier(List<RetentionSettings> applied) : IRetentionPolicyApplier
    {
        public void Apply(RetentionSettings settings) => applied.Add(settings);
    }

    private static long DirectorySize(string directory) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Sum(path => new FileInfo(path).Length);
}
