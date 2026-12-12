using System.Globalization;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.Exceptions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

public sealed record CalendarSourceOption(CalendarSourceKind? Kind, string Label);

/// <summary>
/// Read-only calendar configuration: an .ics file or a CalDAV collection. The password is write-only
/// and stored in the encrypted credential store; it is never read back into the form.
/// </summary>
public sealed class CalendarSettingsViewModel(
    IUserPreferencesAdmin? preferences,
    ICalendarSyncService? sync,
    ICalendarCredentialAdmin? credentials) : ObservableObject
{
    private CalendarSourceOption _selectedSource = SourceOptions[0];
    private string _icsPath = string.Empty;
    private string _calDavUrl = string.Empty;
    private string _calDavUserName = string.Empty;
    private string _statusMessage = string.Empty;
    private string _syncStatusText = "尚未同步日历。";
    private bool _hasStoredPassword;
    private bool _isBusy;
    private CalendarSourceKind? _savedSourceKind;
    private string _savedIcsPath = string.Empty;
    private string _savedCalDavUrl = string.Empty;
    private string _savedCalDavUserName = string.Empty;

    public static IReadOnlyList<CalendarSourceOption> SourceOptions { get; } =
    [
        new(null, "关闭日历"),
        new(CalendarSourceKind.IcsFile, "本地 .ics 文件"),
        new(CalendarSourceKind.CalDav, "CalDAV（HTTPS 只读）")
    ];

    public IOpenFilePicker? FilePicker { get; set; }

    public IAsyncRelayCommand BrowseIcsCommand => field ??= new AsyncRelayCommand(BrowseIcsAsync);

    public IAsyncRelayCommand SaveCommand => field ??= new AsyncRelayCommand(SaveAsync);

    public IAsyncRelayCommand SyncCommand => field ??= new AsyncRelayCommand(SyncAsync);

    public IAsyncRelayCommand ClearPasswordCommand => field ??= new AsyncRelayCommand(ClearPasswordAsync);

    public CalendarSourceOption SelectedSource
    {
        get => _selectedSource;
        set
        {
            if (SetProperty(ref _selectedSource, value))
            {
                OnPropertyChanged(nameof(IsIcsSource));
                OnPropertyChanged(nameof(IsCalDavSource));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public bool IsIcsSource => SelectedSource.Kind == CalendarSourceKind.IcsFile;

    public bool IsCalDavSource => SelectedSource.Kind == CalendarSourceKind.CalDav;

    public bool IsCalendarEnabled => SelectedSource.Kind is not null;

    public string IcsPath
    {
        get => _icsPath;
        set
        {
            if (SetProperty(ref _icsPath, value))
            {
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public string CalDavUrl
    {
        get => _calDavUrl;
        set
        {
            if (SetProperty(ref _calDavUrl, value))
            {
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public string CalDavUserName
    {
        get => _calDavUserName;
        set
        {
            if (SetProperty(ref _calDavUserName, value))
            {
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    /// <summary>True when the selected source or its identity fields differ from the saved values.</summary>
    public bool HasUnsavedChanges =>
        SelectedSource.Kind != _savedSourceKind || CalendarIdentityChanged(SelectedSource.Kind);

    /// <summary>Write-only: the saved password is never populated back into this field.</summary>
    public string CalDavPassword { get; set; } = string.Empty;

    public bool HasStoredPassword
    {
        get => _hasStoredPassword;
        private set
        {
            if (SetProperty(ref _hasStoredPassword, value))
            {
                OnPropertyChanged(nameof(PasswordStatusText));
                ClearPasswordCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string PasswordStatusText => HasStoredPassword ? "已保存 CalDAV 密码（不会回显）" : "尚未保存 CalDAV 密码";

    public string StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (SetProperty(ref _statusMessage, value))
            {
                OnPropertyChanged(nameof(HasStatus));
            }
        }
    }

    public bool HasStatus => !string.IsNullOrEmpty(StatusMessage);

    public string SyncStatusText
    {
        get => _syncStatusText;
        private set => SetProperty(ref _syncStatusText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                SaveCommand.NotifyCanExecuteChanged();
                SyncCommand.NotifyCanExecuteChanged();
                ClearPasswordCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public async Task InitializeAsync()
    {
        if (preferences is not null)
        {
            var current = preferences.Current;
            SelectedSource = SourceOptions.FirstOrDefault(option => option.Kind == current.CalendarSource)
                             ?? SourceOptions[0];
            IcsPath = current.CalendarIcsPath ?? string.Empty;
            CalDavUrl = current.CalendarCalDavUrl ?? string.Empty;
            CalDavUserName = current.CalendarCalDavUserName ?? string.Empty;
            RememberSavedIdentity(current.CalendarSource, IcsPath, CalDavUrl, CalDavUserName);
        }

        if (credentials is not null)
        {
            try
            {
                HasStoredPassword = await credentials.HasPasswordAsync();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                    "Desktop.CalendarSettingsViewModel.LoadCredentialStatus",
                    ex);
                HasStoredPassword = false;
            }
        }

        await RefreshStatusAsync();
    }

    private async Task BrowseIcsAsync()
    {
        if (FilePicker is null)
        {
            return;
        }

        try
        {
            var path = await FilePicker.PickOpenFileAsync(
                "选择 .ics 日历文件",
                [new SaveFileType("iCalendar", "ics")]);
            if (!string.IsNullOrWhiteSpace(path))
            {
                IcsPath = path;
                SelectedSource = SourceOptions.First(option => option.Kind == CalendarSourceKind.IcsFile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            StatusMessage = "无法打开文件选择器，请手动填写 .ics 路径。";
        }
    }

    private async Task SaveAsync()
    {
        if (preferences is null || IsBusy)
        {
            return;
        }

        if (!TryValidate(out var error))
        {
            StatusMessage = error;
            return;
        }

        IsBusy = true;
        try
        {
            var kind = SelectedSource.Kind;
            var identityChanged = CalendarIdentityChanged(kind);
            // A password belongs to one CalDAV identity. Delete it before saving a new URL or user
            // so it can never be sent to a different host.
            if (identityChanged && credentials is not null)
            {
                await credentials.DeletePasswordAsync(CancellationToken.None);
                HasStoredPassword = false;
            }

            await preferences.SetCalendarSettingsAsync(
                kind,
                IcsPath,
                CalDavUrl,
                CalDavUserName,
                CancellationToken.None);
            if (kind == CalendarSourceKind.CalDav &&
                !string.IsNullOrEmpty(CalDavPassword) &&
                credentials is not null)
            {
                await credentials.SetPasswordAsync(CalDavPassword, CancellationToken.None);
                CalDavPassword = string.Empty;
                HasStoredPassword = true;
            }

            if (sync is not null && (kind != _savedSourceKind || identityChanged))
            {
                await sync.ClearAsync(CancellationToken.None);
            }

            RememberSavedIdentity(kind, IcsPath, CalDavUrl, CalDavUserName);
            StatusMessage = kind is null
                ? "已关闭日历；报告不再包含日历上下文。"
                : identityChanged && !HasStoredPassword
                    ? "已保存日历来源；请重新输入 CalDAV 密码后再同步。"
                    : "已保存日历设置，点击“立即同步”载入日程。";
            await RefreshStatusAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   InvalidOperationException or AiAssistantDomainException or ArgumentException)
        {
            StatusMessage = "保存失败，请检查数据目录权限或地址格式。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SyncAsync()
    {
        if (sync is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var result = await sync.SyncAsync(CancellationToken.None);
            StatusMessage = result.Message;
            if (result.Success)
            {
                await RefreshStatusAsync();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   InvalidOperationException or AiAssistantDomainException)
        {
            StatusMessage = "同步失败，请检查日历来源与凭据。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ClearPasswordAsync()
    {
        if (credentials is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await credentials.DeletePasswordAsync(CancellationToken.None);
            HasStoredPassword = false;
            StatusMessage = "已删除保存的 CalDAV 密码。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            StatusMessage = "删除密码失败，请检查数据目录权限。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool TryValidate(out string error)
    {
        error = string.Empty;
        switch (SelectedSource.Kind)
        {
            case CalendarSourceKind.IcsFile:
                if (string.IsNullOrWhiteSpace(IcsPath))
                {
                    error = "请选择 .ics 日历文件。";
                    return false;
                }

                if (!File.Exists(IcsPath.Trim()))
                {
                    error = "所选 .ics 文件不存在。";
                    return false;
                }

                return true;
            case CalendarSourceKind.CalDav:
                if (!Uri.TryCreate(CalDavUrl.Trim(), UriKind.Absolute, out var uri) ||
                    !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                    !string.IsNullOrEmpty(uri.UserInfo))
                {
                    error = "CalDAV 地址必须是 HTTPS URL，且不要把用户名或密码写进地址。";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(CalDavUserName))
                {
                    error = "请填写 CalDAV 用户名。";
                    return false;
                }

                if (!HasStoredPassword &&
                    string.IsNullOrEmpty(CalDavPassword) &&
                    !CalendarIdentityChanged(CalendarSourceKind.CalDav))
                {
                    error = "请填写 CalDAV 密码（保存后不会回显）。";
                    return false;
                }

                return true;
            default:
                return true;
        }
    }

    private bool CalendarIdentityChanged(CalendarSourceKind? kind) => kind switch
    {
        CalendarSourceKind.IcsFile =>
            !string.Equals(IcsPath.Trim(), _savedIcsPath, StringComparison.OrdinalIgnoreCase),
        CalendarSourceKind.CalDav =>
            !string.Equals(CalDavUrl.Trim(), _savedCalDavUrl, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(CalDavUserName.Trim(), _savedCalDavUserName, StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private void RememberSavedIdentity(
        CalendarSourceKind? kind,
        string icsPath,
        string calDavUrl,
        string calDavUserName)
    {
        _savedSourceKind = kind;
        _savedIcsPath = icsPath.Trim();
        _savedCalDavUrl = calDavUrl.Trim();
        _savedCalDavUserName = calDavUserName.Trim();
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    /// <summary>Restores the persisted calendar identity, dropping unsaved edits.</summary>
    public void DiscardChanges()
    {
        SelectedSource = SourceOptions.FirstOrDefault(option => option.Kind == _savedSourceKind)
                         ?? SourceOptions[0];
        IcsPath = _savedIcsPath;
        CalDavUrl = _savedCalDavUrl;
        CalDavUserName = _savedCalDavUserName;
        CalDavPassword = string.Empty;
        StatusMessage = "已放弃未保存的修改";
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    private async Task RefreshStatusAsync()
    {
        if (sync is null)
        {
            SyncStatusText = "日历同步未接入。";
            return;
        }

        try
        {
            var status = await sync.GetStatusAsync(CancellationToken.None);
            var last = status.LastSyncedAtUtc is { } at
                ? TimeZoneInfo.ConvertTime(at, TimeZoneInfo.Local)
                    .ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
                : "从未同步";
            SyncStatusText = status.Source is null
                ? $"日历已关闭 · 本地保留 {status.EventCount} 个日程"
                : $"本地 {status.EventCount} 个日程 · 最近同步：{last}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Desktop.CalendarSettingsViewModel.RefreshStatus",
                ex);
            SyncStatusText = "读取日历状态失败；不影响报告生成。";
        }
    }
}
