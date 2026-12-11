using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Models;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Host;

/// <summary>Local CalDAV password store. Values are write-only from the UI's perspective.</summary>
internal sealed class CalendarCredentialAdmin(ProtectedFileSecretStore store) : ICalendarCredentialAdmin
{
    private const string PasswordName = "caldav-password";

    public async Task<bool> HasPasswordAsync(CancellationToken ct = default) =>
        await store.GetAsync(PasswordName, ct) is not null;

    public Task<string?> GetPasswordAsync(CancellationToken ct = default) =>
        store.GetAsync(PasswordName, ct);

    public Task SetPasswordAsync(string password, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        return store.SetAsync(PasswordName, password, ct);
    }

    public Task<bool> DeletePasswordAsync(CancellationToken ct = default) =>
        store.DeleteAsync(PasswordName, ct);
}

/// <summary>
/// Manual pull of the configured read-only calendar. It fetches a fixed local window (two weeks
/// back, one month ahead), replaces the source's rows atomically, and never runs during report
/// generation. Failures log only the exception type, never event titles or credentials.
/// </summary>
internal sealed class CalendarSyncService(
    IUserPreferencesAdmin preferences,
    ICalendarRepository repository,
    ICalendarCredentialAdmin credentials,
    IcsFileCalendarSource icsSource,
    CalDavCalendarSource calDavSource,
    IClock clock,
    ILogger<CalendarSyncService> logger) : ICalendarSyncService
{
    private const int DaysBack = 14;
    private const int DaysAhead = 30;

    public async Task<CalendarSyncResult> SyncAsync(CancellationToken ct = default)
    {
        var settings = preferences.Current;
        if (settings.CalendarSource is not { } source)
        {
            return new CalendarSyncResult(false, "尚未启用日历来源。", 0, 0, null);
        }

        var today = DateOnly.FromDateTime(clock.LocalNow.DateTime);
        var range = new CalendarSyncRange(today.AddDays(-DaysBack), today.AddDays(DaysAhead));
        try
        {
            CalendarFetchResult fetched;
            if (source == CalendarSourceKind.IcsFile)
            {
                if (string.IsNullOrWhiteSpace(settings.CalendarIcsPath))
                {
                    return new CalendarSyncResult(false, "请选择 .ics 日历文件。", 0, 0, null);
                }

                fetched = await icsSource.FetchAsync(settings.CalendarIcsPath, range, ct);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(settings.CalendarCalDavUrl))
                {
                    return new CalendarSyncResult(false, "请填写 CalDAV 日历地址。", 0, 0, null);
                }

                var password = await credentials.GetPasswordAsync(ct);
                fetched = await calDavSource.FetchAsync(
                    settings.CalendarCalDavUrl,
                    settings.CalendarCalDavUserName,
                    password,
                    range,
                    ct);
            }

            await repository.ReplaceSourceAsync(source, fetched.Events, ct);
            var message = fetched.UnsupportedRecurrenceCount == 0
                ? $"已同步 {fetched.Events.Count} 个日程。"
                : $"已同步 {fetched.Events.Count} 个日程；{fetched.UnsupportedRecurrenceCount} 条重复规则超出支持范围，未展开。";
            return new CalendarSyncResult(
                true,
                message,
                fetched.Events.Count,
                fetched.UnsupportedRecurrenceCount,
                clock.UtcNow);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   HttpRequestException or OperationCanceledException or
                                   InvalidOperationException or ArgumentException or
                                   System.Xml.XmlException)
        {
            logger.LogWarning("Calendar sync failed with {ExceptionType}.", ex.GetType().Name);
            return new CalendarSyncResult(
                false,
                "同步失败：请检查日历文件、网络、HTTPS 地址或凭据。",
                0,
                0,
                null);
        }
    }

    public async Task<CalendarSyncStatus> GetStatusAsync(CancellationToken ct = default) =>
        new(
            preferences.Current.CalendarSource,
            await repository.CountAsync(ct),
            await repository.GetLastSyncedAtUtcAsync(ct));

    public Task ClearAsync(CancellationToken ct = default) => repository.ClearAsync(ct);
}
