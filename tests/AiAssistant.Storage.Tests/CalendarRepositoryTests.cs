using System.Security.Cryptography;
using AiAssistant.Core.Domain;
using AiAssistant.Storage.KeyStores;
using AiAssistant.Storage.Sqlite;
using AiAssistant.Testing.Common;

namespace AiAssistant.Storage.Tests;

[Trait("Category", "Unit")]
public sealed class CalendarRepositoryTests : IDisposable
{
    private readonly string _tempRoot = TempArtifactDirectory.CreatePath("calendar");

    public CalendarRepositoryTests() => Directory.CreateDirectory(_tempRoot);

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
            // Best-effort test cleanup.
        }
    }

    [Fact]
    public async Task ReplaceSource_ReplacesTheActiveSource_AndRangeQueriesWork()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "repo") };
        var factory = new EncryptedSqliteConnectionFactory(
            options,
            new StaticKeyStore(RandomNumberGenerator.GetBytes(32)));
        await new SqliteDatabaseMaintenanceService(factory).InitializeAsync(CancellationToken.None);
        var repository = new SqliteCalendarRepository(factory);
        var syncedAt = new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.Zero);

        await repository.ReplaceSourceAsync(
            CalendarSourceKind.IcsFile,
            [
                Event("ics-1", CalendarSourceKind.IcsFile, new DateOnly(2026, 12, 11), syncedAt, "评审"),
                Event("ics-2", CalendarSourceKind.IcsFile, new DateOnly(2026, 12, 12), syncedAt, "周会")
            ],
            CancellationToken.None);
        var listed = await repository.ListAsync(
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 12),
            CancellationToken.None);
        Assert.Equal(2, listed.Count);
        Assert.Equal(2, await repository.CountAsync(CancellationToken.None));
        Assert.Equal(syncedAt, await repository.GetLastSyncedAtUtcAsync(CancellationToken.None));

        // One source is active at a time: a new sync replaces the whole table (including rows from
        // a previously configured source) and drops moved/deleted events.
        await repository.ReplaceSourceAsync(
            CalendarSourceKind.CalDav,
            [Event("dav-1", CalendarSourceKind.CalDav, new DateOnly(2026, 12, 12), syncedAt, "客户电话")],
            CancellationToken.None);
        var afterSourceSwitch = await repository.ListAsync(
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 12),
            CancellationToken.None);
        var onlyDav = Assert.Single(afterSourceSwitch);
        Assert.Equal(CalendarSourceKind.CalDav, onlyDav.Source);
        Assert.Equal("客户电话", onlyDav.Summary);
        await repository.ReplaceSourceAsync(
            CalendarSourceKind.IcsFile,
            [Event("ics-3", CalendarSourceKind.IcsFile, new DateOnly(2026, 12, 11), syncedAt.AddHours(1), "改名")],
            CancellationToken.None);
        var afterReplace = await repository.ListAsync(
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 12),
            CancellationToken.None);
        Assert.Single(afterReplace);
        Assert.Equal("改名", afterReplace[0].Summary);
        Assert.DoesNotContain(afterReplace, item => item.Uid == "ics-1");

        await repository.ReplaceSourceAsync(
            CalendarSourceKind.CalDav,
            [Event("dav-2", CalendarSourceKind.CalDav, new DateOnly(2026, 12, 12), syncedAt.AddHours(2), "新日历")],
            CancellationToken.None);
        var afterSwitch = await repository.ListAsync(
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 12),
            CancellationToken.None);
        Assert.Single(afterSwitch);
        Assert.Equal(CalendarSourceKind.CalDav, afterSwitch[0].Source);

        await repository.ClearAsync(CancellationToken.None);
        Assert.Equal(0, await repository.CountAsync(CancellationToken.None));
    }

    private static CalendarEvent Event(
        string uid,
        CalendarSourceKind source,
        DateOnly date,
        DateTimeOffset syncedAt,
        string summary)
    {
        var start = new DateTimeOffset(date.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero);
        return new CalendarEvent(
            uid,
            source,
            start,
            start.AddMinutes(30),
            date,
            TimeZoneId: null,
            summary,
            Location: null,
            AllDay: false,
            RecurrenceId: null,
            syncedAt);
    }
}
