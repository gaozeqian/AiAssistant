using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Desktop.ViewModels;

namespace AiAssistant.Desktop.Tests;

[Trait("Category", "UI")]
public sealed partial class DesktopViewModelTests
{
    [Fact]
    public async Task CalendarSettings_SavesSourceAndWriteOnlyPassword_AndSyncs()
    {
        var preferences = new FakeUserPreferencesAdmin();
        var credentials = new FakeCalendarCredentials();
        var sync = new FakeCalendarSyncService();
        var viewModel = new CalendarSettingsViewModel(preferences, sync, credentials);
        await viewModel.InitializeAsync();

        viewModel.SelectedSource = CalendarSettingsViewModel.SourceOptions
            .First(option => option.Kind == CalendarSourceKind.CalDav);
        viewModel.CalDavUrl = "https://cal.example.test/calendars/alice/";
        viewModel.CalDavUserName = "alice";
        viewModel.CalDavPassword = "secret";
        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.Equal(CalendarSourceKind.CalDav, preferences.Current.CalendarSource);
        Assert.Equal("https://cal.example.test/calendars/alice/", preferences.Current.CalendarCalDavUrl);
        Assert.Equal("alice", preferences.Current.CalendarCalDavUserName);
        Assert.Equal("secret", credentials.Password);
        Assert.True(viewModel.HasStoredPassword);
        Assert.Equal(string.Empty, viewModel.CalDavPassword);
        Assert.Contains("已保存", viewModel.StatusMessage, StringComparison.Ordinal);

        await viewModel.SyncCommand.ExecuteAsync(null);
        Assert.Equal(1, sync.SyncCount);
        Assert.Contains("3 个日程", viewModel.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("3 个日程", viewModel.SyncStatusText, StringComparison.Ordinal);

        await viewModel.ClearPasswordCommand.ExecuteAsync(null);
        Assert.Null(credentials.Password);
        Assert.False(viewModel.HasStoredPassword);
    }

    [Fact]
    public async Task CalendarSettings_ClearsStoredPasswordWhenCalDavIdentityChanges()
    {
        var preferences = new FakeUserPreferencesAdmin();
        var credentials = new FakeCalendarCredentials();
        var sync = new FakeCalendarSyncService();
        var viewModel = new CalendarSettingsViewModel(preferences, sync, credentials);
        await viewModel.InitializeAsync();

        viewModel.SelectedSource = CalendarSettingsViewModel.SourceOptions
            .First(option => option.Kind == CalendarSourceKind.CalDav);
        viewModel.CalDavUrl = "https://provider-a.example/calendar/";
        viewModel.CalDavUserName = "alice";
        viewModel.CalDavPassword = "secret-a";
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.Equal("secret-a", credentials.Password);

        viewModel.CalDavUrl = "https://provider-b.example/calendar/";
        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.Null(credentials.Password);
        Assert.False(viewModel.HasStoredPassword);
        Assert.Equal("https://provider-b.example/calendar/", preferences.Current.CalendarCalDavUrl);
        Assert.Contains("重新输入", viewModel.StatusMessage, StringComparison.Ordinal);
        Assert.True(sync.ClearCount >= 2);
    }

    [Fact]
    public async Task CalendarSettings_RejectsInsecureUrlWithoutPersisting()
    {
        var preferences = new FakeUserPreferencesAdmin();
        var credentials = new FakeCalendarCredentials();
        var viewModel = new CalendarSettingsViewModel(preferences, new FakeCalendarSyncService(), credentials);
        await viewModel.InitializeAsync();
        viewModel.SelectedSource = CalendarSettingsViewModel.SourceOptions
            .First(option => option.Kind == CalendarSourceKind.CalDav);
        viewModel.CalDavUrl = "http://cal.example.test/";
        viewModel.CalDavUserName = "alice";
        viewModel.CalDavPassword = "secret";

        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.Null(preferences.Current.CalendarSource);
        Assert.Null(credentials.Password);
        Assert.Contains("HTTPS", viewModel.StatusMessage, StringComparison.Ordinal);
    }

    private sealed class FakeCalendarCredentials : ICalendarCredentialAdmin
    {
        public string? Password { get; private set; }

        public Task<bool> HasPasswordAsync(CancellationToken ct = default) =>
            Task.FromResult(Password is not null);

        public Task<string?> GetPasswordAsync(CancellationToken ct = default) =>
            Task.FromResult(Password);

        public Task SetPasswordAsync(string password, CancellationToken ct = default)
        {
            Password = password;
            return Task.CompletedTask;
        }

        public Task<bool> DeletePasswordAsync(CancellationToken ct = default)
        {
            var existed = Password is not null;
            Password = null;
            return Task.FromResult(existed);
        }
    }

    private sealed class FakeCalendarSyncService : ICalendarSyncService
    {
        public int SyncCount { get; private set; }

        public int ClearCount { get; private set; }

        public Task ClearAsync(CancellationToken ct = default)
        {
            ClearCount++;
            return Task.CompletedTask;
        }

        public Task<CalendarSyncResult> SyncAsync(CancellationToken ct = default)
        {
            SyncCount++;
            return Task.FromResult(new CalendarSyncResult(
                true,
                "已同步 3 个日程。",
                3,
                0,
                new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.Zero)));
        }

        public Task<CalendarSyncStatus> GetStatusAsync(CancellationToken ct = default) =>
            Task.FromResult(new CalendarSyncStatus(
                CalendarSourceKind.CalDav,
                3,
                new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.Zero)));
    }
}
