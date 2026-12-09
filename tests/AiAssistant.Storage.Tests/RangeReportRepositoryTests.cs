using System.Security.Cryptography;
using AiAssistant.Core.Domain;
using AiAssistant.Storage.KeyStores;
using AiAssistant.Storage.Media;
using AiAssistant.Storage.Sqlite;
using AiAssistant.Testing.Common;

namespace AiAssistant.Storage.Tests;

[Trait("Category", "Unit")]
public sealed class RangeReportRepositoryTests : IDisposable
{
    private readonly string _tempRoot;

    public RangeReportRepositoryTests()
    {
        _tempRoot = TempArtifactDirectory.CreatePath("range-reports");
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
            // Ignore transient OS cleanup locks in temp dir.
        }
    }

    [Fact]
    public async Task Append_AllocatesVersionsPerExactRange_AndLatestWins()
    {
        var fixture = await CreateFixtureAsync("versions");
        var from = new DateOnly(2026, 12, 1);
        var to = new DateOnly(2026, 12, 7);

        var first = await fixture.Reports.AppendAsync(
            from, to, "# v1", "{}", "fake", ReportTriggerSource.Manual, DateTimeOffset.UtcNow, CancellationToken.None);
        var second = await fixture.Reports.AppendAsync(
            from, to, "# v2", "{}", "fake", ReportTriggerSource.Manual, DateTimeOffset.UtcNow, CancellationToken.None);
        await fixture.Reports.AppendAsync(
            new DateOnly(2026, 12, 8),
            new DateOnly(2026, 12, 14),
            "# other",
            "{}",
            "fake",
            ReportTriggerSource.Manual,
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.Equal(1, first.Version);
        Assert.Equal(2, second.Version);
        var latest = await fixture.Reports.GetLatestAsync(from, to, CancellationToken.None);
        Assert.Equal(second.Id, latest?.Id);
        var versions = await fixture.Reports.ListVersionsAsync(from, to, CancellationToken.None);
        Assert.Equal([2, 1], versions.Select(item => item.Version));
    }

    [Fact]
    public async Task PurgeDate_RemovesOnlyOverlappingRangeReports()
    {
        var fixture = await CreateFixtureAsync("purge");
        await fixture.Reports.AppendAsync(
            new DateOnly(2026, 12, 1),
            new DateOnly(2026, 12, 7),
            "# overlapping",
            "{}",
            "fake",
            ReportTriggerSource.Manual,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        await fixture.Reports.AppendAsync(
            new DateOnly(2026, 12, 8),
            new DateOnly(2026, 12, 14),
            "# separate",
            "{}",
            "fake",
            ReportTriggerSource.Manual,
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        var deletion = new DataDeletionService(fixture.Factory, fixture.Events);
        var result = await deletion.PurgeDateAsync(new DateOnly(2026, 12, 3), CancellationToken.None);

        Assert.True(result.ReportsDeleted >= 1);
        Assert.Null(await fixture.Reports.GetLatestAsync(
            new DateOnly(2026, 12, 1),
            new DateOnly(2026, 12, 7),
            CancellationToken.None));
        Assert.NotNull(await fixture.Reports.GetLatestAsync(
            new DateOnly(2026, 12, 8),
            new DateOnly(2026, 12, 14),
            CancellationToken.None));
    }

    private async Task<Fixture> CreateFixtureAsync(string folder)
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, folder) };
        var keyStore = new StaticKeyStore(RandomNumberGenerator.GetBytes(32));
        var factory = new EncryptedSqliteConnectionFactory(options, keyStore);
        var maintenance = new SqliteDatabaseMaintenanceService(factory);
        await maintenance.InitializeAsync(CancellationToken.None);
        var media = new AesGcmMediaStore(factory, keyStore);
        var events = new SqliteEventRepository(factory, media);
        return new Fixture(factory, events, new SqliteRangeReportRepository(factory));
    }

    private sealed record Fixture(
        EncryptedSqliteConnectionFactory Factory,
        SqliteEventRepository Events,
        SqliteRangeReportRepository Reports);
}
