using System.Collections.ObjectModel;
using System.Globalization;
using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using AiAssistant.Core.Exceptions;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

public sealed class TimelineViewModel : ObservableObject, IDisposable
{
    private readonly TimelineUseCase _timeline;
    private readonly TimelinePreviewLoader _previewLoader;
    private readonly IUserPreferencesAdmin? _preferences;
    private readonly CaptureControlUseCase? _capture;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly ProgressPulseController _progressPulse;
    private CancellationTokenSource? _queryCts;
    private CancellationTokenSource? _loadMoreCts;
    private CancellationTokenSource? _mediaCts;
    private TimelineDateItem? _selectedDate;
    private TimelineEventItem? _selectedEvent;
    private Bitmap? _previewImage;
    private string _searchText = string.Empty;
    private string _statusMessage = "正在读取本地时间线…";
    private string _errorMessage = string.Empty;
    private string _previewError = string.Empty;
    private bool _isLoading;
    private bool _isLoadingMore;
    private bool _isPreviewLoading;
    private bool _isPreviewZoomed;
    private bool _hasMore;
    private bool _suppressDateSelection;
    private bool _suppressFilterReload;
    private bool _isMutating;
    private bool _isDeleteArmed;
    private bool _isExcludeArmed;
    private string? _undoEventId;
    private string? _undoEventLabel;
    private AppFilterOption _selectedAppFilter = AppFilterOption.All;
    private SourceFilterOption _selectedSourceFilter = SourceFilterOption.All;
    private bool _disposed;
    private double _progressPulseValue;

    public TimelineViewModel(
        TimelineUseCase timeline,
        IUserPreferencesAdmin? preferences = null,
        CaptureControlUseCase? capture = null)
    {
        _timeline = timeline ?? throw new ArgumentNullException(nameof(timeline));
        _preferences = preferences;
        _capture = capture;
        _previewLoader = new TimelinePreviewLoader(_timeline);
        _progressPulse = new ProgressPulseController(value => ProgressPulse = value);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        LoadMoreCommand = new AsyncRelayCommand(LoadEarlierAsync);
        DeleteSelectedEventCommand = new AsyncRelayCommand(DeleteSelectedEventAsync, CanMutateSelectedEvent);
        UndoDeleteCommand = new AsyncRelayCommand(UndoDeleteAsync, () => CanUndoDelete && !IsMutating);
        ExcludeSelectedAppCommand = new AsyncRelayCommand(ExcludeSelectedAppAsync, CanMutateSelectedEvent);
        OpenReportsCommand = new RelayCommand(() => ReportRefreshRequested?.Invoke(this, EventArgs.Empty));
        AppFilterOptions.Add(AppFilterOption.All);
        SourceFilterOptions.Add(SourceFilterOption.All);
        foreach (var source in Enum.GetValues<SourceKind>())
        {
            SourceFilterOptions.Add(new SourceFilterOption(source, SourceLabel(source)));
        }

        // 放大预览只对已解密并解码完成的位图开放：加载中、加载失败、无媒体时都不该弹出黑屏。
        OpenPreviewZoomCommand = new RelayCommand(OpenPreviewZoom, () => HasPreview);
        ClosePreviewZoomCommand = new RelayCommand(ClosePreviewZoom);
        // 空态只跟"有没有数据"走：没有这条通知，界面会在有 120 条记录、只是没选中时
        // 依然显示「暂无可显示的活动」并压在列表上。
        Events.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasEvents));
            OnPropertyChanged(nameof(ShowSelectionHint));
        };
    }

    public ObservableCollection<TimelineDateItem> ActiveDates { get; } = [];

    public ObservableCollection<TimelineEventItem> Events { get; } = [];

    public ObservableCollection<AppFilterOption> AppFilterOptions { get; } = [];

    public ObservableCollection<SourceFilterOption> SourceFilterOptions { get; } = [];

    public IAsyncRelayCommand RefreshCommand { get; }

    public IAsyncRelayCommand DeleteSelectedEventCommand { get; }

    public IAsyncRelayCommand UndoDeleteCommand { get; }

    public IAsyncRelayCommand ExcludeSelectedAppCommand { get; }

    public IRelayCommand OpenReportsCommand { get; }

    /// <summary>Raised after a correction so the shell can jump to the reports page.</summary>
    public event EventHandler? ReportRefreshRequested;

    public AppFilterOption SelectedAppFilter
    {
        get => _selectedAppFilter;
        set
        {
            if (!SetProperty(ref _selectedAppFilter, value) || _suppressFilterReload)
            {
                return;
            }

            _ = LoadSelectedDateSafelyAsync();
        }
    }

    public SourceFilterOption SelectedSourceFilter
    {
        get => _selectedSourceFilter;
        set
        {
            if (!SetProperty(ref _selectedSourceFilter, value) || _suppressFilterReload)
            {
                return;
            }

            _ = LoadSelectedDateSafelyAsync();
        }
    }

    public bool IsMutating
    {
        get => _isMutating;
        private set
        {
            if (SetProperty(ref _isMutating, value))
            {
                NotifyMutationCommands();
            }
        }
    }

    /// <summary>Two-click confirmation for destructive timeline edits.</summary>
    public bool IsDeleteArmed
    {
        get => _isDeleteArmed;
        private set
        {
            if (SetProperty(ref _isDeleteArmed, value))
            {
                OnPropertyChanged(nameof(DeleteButtonText));
            }
        }
    }

    public bool IsExcludeArmed
    {
        get => _isExcludeArmed;
        private set
        {
            if (SetProperty(ref _isExcludeArmed, value))
            {
                OnPropertyChanged(nameof(ExcludeButtonText));
            }
        }
    }

    public string DeleteButtonText => IsDeleteArmed ? "确认删除此记录" : "删除此记录";

    public string ExcludeButtonText => IsExcludeArmed ? "确认排除此应用" : "排除此应用";

    public bool CanUndoDelete => _undoEventId is not null;

    public string UndoDeleteText => _undoEventLabel is null
        ? "撤销删除"
        : $"撤销删除（{_undoEventLabel}）";

    /// <summary>Loads the next (older) page and appends it below the list, keeping the current selection.</summary>
    public IAsyncRelayCommand LoadMoreCommand { get; }

    /// <summary>Opens the enlarged preview. Disabled until the selected event's media is decoded.</summary>
    public IRelayCommand OpenPreviewZoomCommand { get; }

    /// <summary>Closes the enlarged preview; also bound to Esc in the timeline view.</summary>
    public IRelayCommand ClosePreviewZoomCommand { get; }

    public bool HasMore
    {
        get => _hasMore;
        private set => SetProperty(ref _hasMore, value);
    }

    public bool IsLoadingMore
    {
        get => _isLoadingMore;
        private set
        {
            if (SetProperty(ref _isLoadingMore, value))
            {
                SyncProgressPulse();
            }
        }
    }

    public TimelineDateItem? SelectedDate
    {
        get => _selectedDate;
        set
        {
            if (SetProperty(ref _selectedDate, value) && !_suppressDateSelection)
            {
                _suppressFilterReload = true;
                SelectedAppFilter = AppFilterOption.All;
                _suppressFilterReload = false;
                _ = LoadSelectedDateSafelyAsync();
            }
        }
    }

    public TimelineEventItem? SelectedEvent
    {
        get => _selectedEvent;
        set
        {
            if (SetProperty(ref _selectedEvent, value))
            {
                // 大图层属于"当前这张图"，换事件就收起：旧位图随后会被 PreviewImage 释放。
                ClosePreviewZoom();
                IsDeleteArmed = false;
                IsExcludeArmed = false;
                OnPropertyChanged(nameof(HasSelectedEvent));
                OnPropertyChanged(nameof(ShowSelectionHint));
                OnPropertyChanged(nameof(HasNoMedia));
                NotifyMutationCommands();
                _ = LoadPreviewSafelyAsync(value);
            }
        }
    }

    public Bitmap? PreviewImage
    {
        get => _previewImage;
        private set
        {
            if (ReferenceEquals(_previewImage, value))
            {
                return;
            }

            _previewImage?.Dispose();
            _previewImage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasPreview));
            // 位图被清空（换事件、加载失败、释放）时大图层必须跟着收起，否则只剩一层空背景。
            if (value is null)
            {
                ClosePreviewZoom();
            }

            OpenPreviewZoomCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>True while the enlarged preview overlay is on screen.</summary>
    public bool IsPreviewZoomed
    {
        get => _isPreviewZoomed;
        private set => SetProperty(ref _isPreviewZoomed, value);
    }

    public string SearchText
    {
        get => _searchText;
        set => SetProperty(ref _searchText, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public string PreviewError
    {
        get => _previewError;
        private set
        {
            if (SetProperty(ref _previewError, value))
            {
                OnPropertyChanged(nameof(HasPreviewError));
            }
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                SyncProgressPulse();
            }
        }
    }

    public bool IsPreviewLoading
    {
        get => _isPreviewLoading;
        private set
        {
            if (SetProperty(ref _isPreviewLoading, value))
            {
                SyncProgressPulse();
            }
        }
    }

    /// <summary>Determinate 0..100 progress driven while any of the list/preview loads run.</summary>
    public double ProgressPulse
    {
        get => _progressPulseValue;
        private set => SetProperty(ref _progressPulseValue, value);
    }

    /// <summary>Three independent bars share one pulse, so it stops only when every load is done.</summary>
    private void SyncProgressPulse() => _progressPulse.SetBusy(IsLoading || IsLoadingMore || IsPreviewLoading);

    public bool HasSelectedEvent => SelectedEvent is not null;

    /// <summary>True when the current date actually has rows; drives the list's empty state.</summary>
    public bool HasEvents => Events.Count > 0;

    /// <summary>
    /// True only when there is something to select but nothing selected. When the day is empty the
    /// detail pane must not tell the user to "select an event on the left".
    /// </summary>
    public bool ShowSelectionHint => HasEvents && SelectedEvent is null;

    public bool HasNoMedia => SelectedEvent is { HasMedia: false };

    public bool HasPreview => PreviewImage is not null;

    public bool HasPreviewError => !string.IsNullOrEmpty(PreviewError);

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    public async Task InitializeAsync() => await RefreshAsync();

    /// <summary>Jumps from a search/QA evidence citation to the exact timeline row, loading its date on demand.</summary>
    public async Task NavigateToEventAsync(DateOnly date, string eventId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        if (_disposed)
        {
            return;
        }

        var target = ActiveDates.FirstOrDefault(item => item.Date == date);
        if (target is null)
        {
            target = new TimelineDateItem(date);
            var index = 0;
            while (index < ActiveDates.Count && ActiveDates[index].Date > date)
            {
                index++;
            }

            ActiveDates.Insert(index, target);
        }

        _suppressDateSelection = true;
        SelectedDate = target;
        _suppressDateSelection = false;
        SearchText = string.Empty;
        _suppressFilterReload = true;
        SelectedAppFilter = AppFilterOption.All;
        SelectedSourceFilter = SourceFilterOption.All;
        _suppressFilterReload = false;
        try
        {
            await LoadEventsAsync();
            await EnsureEventLoadedAsync(eventId);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is AiAssistantDomainException or IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "无法加载证据所在日期，请稍后重试。";
            StatusMessage = "定位失败";
            return;
        }

        SelectedEvent = Events.FirstOrDefault(item => item.Event.Id == eventId) ?? SelectedEvent;
        StatusMessage = SelectedEvent?.Event.Id == eventId
            ? "已定位到证据对应的活动记录。"
            : "该记录不在当前日期列表中，可能已被保留策略清理。";
    }

    /// <summary>Pages backwards until the cited event is materialized (or the day is exhausted).</summary>
    private async Task EnsureEventLoadedAsync(string eventId)
    {
        while (HasMore &&
               !_disposed &&
               Events.All(item => !string.Equals(item.Event.Id, eventId, StringComparison.Ordinal)))
        {
            await LoadEarlierCoreAsync();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ResetCancellation(ref _queryCts);
        ResetCancellation(ref _loadMoreCts);
        ResetCancellation(ref _mediaCts);
        _progressPulse.Dispose();
        PreviewImage = null;
        _disposeCts.Cancel();
        _disposeCts.Dispose();
    }

    private async Task RefreshAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        IsLoading = true;
        ErrorMessage = string.Empty;
        try
        {
            var dates = await _timeline.ListActiveDatesAsync(_disposeCts.Token);
            var today = _timeline.GetTodayLocalDate();
            var allDates = dates.Contains(today) ? dates : dates.Concat([today]);
            var orderedDates = allDates.Distinct().OrderByDescending(date => date).ToArray();
            var selected = SelectedDate?.Date ?? today;

            _suppressDateSelection = true;
            ActiveDates.Clear();
            foreach (var date in orderedDates)
            {
                ActiveDates.Add(new TimelineDateItem(date));
            }

            SelectedDate = ActiveDates.FirstOrDefault(item => item.Date == selected) ?? ActiveDates.FirstOrDefault();
            _suppressDateSelection = false;
            await LoadEventsAsync();
        }
        catch (OperationCanceledException ex) when (_disposeCts.IsCancellationRequested)
        {
            // 释放时取消属预期，静默返回。
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace("Desktop.TimelineViewModel.RefreshAsync", ex);
        }
        catch (Exception ex) when (ex is AiAssistantDomainException or IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "时间线暂时不可用。请检查本地存储权限或打开诊断页。";
            StatusMessage = "读取失败";
        }
        finally
        {
            _suppressDateSelection = false;
            IsLoading = false;
        }
    }

    private async Task LoadSelectedDateSafelyAsync()
    {
        try
        {
            await LoadEventsAsync();
        }
        catch (OperationCanceledException ex)
        {
            // 切换日期时取消上一次查询属预期，静默降级。
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace("Desktop.TimelineViewModel.LoadSelectedDateSafelyAsync", ex);
        }
        catch (Exception ex) when (ex is AiAssistantDomainException or IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "无法读取所选日期，请稍后重试。";
            StatusMessage = "读取失败";
        }
    }

    private async Task LoadEventsAsync()
    {
        if (SelectedDate is null || _disposed)
        {
            Events.Clear();
            SelectedEvent = null;
            HasMore = false;
            return;
        }

        ResetCancellation(ref _queryCts);
        _queryCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        var ct = _queryCts.Token;
        IsLoading = true;
        ErrorMessage = string.Empty;

        try
        {
            // Page 0 is the most recent slice; the list renders newest-first, so the top row is
            // the latest activity and older pages append below.
            var page = await _timeline.GetEventsForDateAsync(
                SelectedDate.Date,
                SearchText,
                before: null,
                TimelineUseCase.DefaultPageSize,
                appName: SelectedAppFilter.Value,
                source: SelectedSourceFilter.Value,
                ct: ct);
            ct.ThrowIfCancellationRequested();
            await RefreshAppFilterOptionsAsync(SelectedDate.Date, ct);
            Events.Clear();
            foreach (var item in page.Events)
            {
                Events.Add(new TimelineEventItem(item));
            }

            HasMore = page.HasMore;
            SelectedEvent = Events.FirstOrDefault();
            UpdateStatusMessage();
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task LoadEarlierAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await LoadEarlierCoreAsync();
        }
        catch (OperationCanceledException ex)
        {
            // 切换日期或刷新时取消分页属预期，静默降级。
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace("Desktop.TimelineViewModel.LoadEarlierAsync", ex);
        }
        catch (Exception ex) when (ex is AiAssistantDomainException or IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "无法加载更早的记录，请稍后重试。";
            StatusMessage = "读取失败";
        }
    }

    /// <summary>
    /// Appends the next older page below the list. Paging is keyset-based (cursor = last loaded
    /// row), so records captured while the user pages never shift or duplicate the loaded rows.
    /// </summary>
    private async Task LoadEarlierCoreAsync()
    {
        if (SelectedDate is null || _disposed || !HasMore || IsLoadingMore)
        {
            return;
        }

        var lastLoaded = Events.LastOrDefault()?.Event;
        var cursor = lastLoaded is null
            ? null
            : new EventCursor(lastLoaded.Timestamp.OccurredAtUtc, lastLoaded.Id);

        ResetCancellation(ref _loadMoreCts);
        _loadMoreCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        var ct = _loadMoreCts.Token;
        IsLoadingMore = true;
        try
        {
            var page = await _timeline.GetEventsForDateAsync(
                SelectedDate.Date,
                SearchText,
                cursor,
                TimelineUseCase.DefaultPageSize,
                appName: SelectedAppFilter.Value,
                source: SelectedSourceFilter.Value,
                ct: ct);
            ct.ThrowIfCancellationRequested();

            foreach (var item in page.Events)
            {
                Events.Add(new TimelineEventItem(item));
            }

            HasMore = page.HasMore;
            UpdateStatusMessage();
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    private async Task RefreshAppFilterOptionsAsync(DateOnly date, CancellationToken ct)
    {
        var apps = await _timeline.ListAppNamesAsync(date, ct);
        var selected = SelectedAppFilter.Value;
        _suppressFilterReload = true;
        try
        {
            AppFilterOptions.Clear();
            AppFilterOptions.Add(AppFilterOption.All);
            foreach (var app in apps)
            {
                AppFilterOptions.Add(new AppFilterOption(app, app));
            }

            if (selected is not null &&
                apps.All(app => !string.Equals(app, selected, StringComparison.OrdinalIgnoreCase)))
            {
                AppFilterOptions.Add(new AppFilterOption(selected, selected));
            }

            SelectedAppFilter = AppFilterOptions.FirstOrDefault(option =>
                                    string.Equals(option.Value, selected, StringComparison.OrdinalIgnoreCase))
                                ?? AppFilterOption.All;
        }
        finally
        {
            _suppressFilterReload = false;
        }
    }

    private bool CanMutateSelectedEvent() => SelectedEvent is not null && !IsMutating;

    private void NotifyMutationCommands()
    {
        DeleteSelectedEventCommand.NotifyCanExecuteChanged();
        ExcludeSelectedAppCommand.NotifyCanExecuteChanged();
        UndoDeleteCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanUndoDelete));
        OnPropertyChanged(nameof(UndoDeleteText));
    }

    private async Task DeleteSelectedEventAsync()
    {
        if (SelectedEvent is null || IsMutating)
        {
            return;
        }

        if (!IsDeleteArmed)
        {
            IsDeleteArmed = true;
            StatusMessage = "再次点击「确认删除此记录」才会删除；删除后可撤销。";
            return;
        }

        var item = SelectedEvent;
        IsMutating = true;
        try
        {
            if (!await _timeline.DeleteEventAsync(item.Event.Id, _disposeCts.Token))
            {
                StatusMessage = "该记录已不存在，可能已被其他操作删除。";
                return;
            }

            _undoEventId = item.Event.Id;
            _undoEventLabel = $"{item.AppName} · {item.TimeText}";
            Events.Remove(item);
            SelectedEvent = Events.FirstOrDefault();
            IsDeleteArmed = false;
            StatusMessage = "记录已删除（可在本地撤销）。如需反映到日报，请重新生成。";
            OnPropertyChanged(nameof(CanUndoDelete));
            OnPropertyChanged(nameof(UndoDeleteText));
        }
        catch (Exception ex) when (ex is AiAssistantDomainException or IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "删除失败，请检查本地存储权限。";
            StatusMessage = "删除失败";
        }
        finally
        {
            IsMutating = false;
        }
    }

    private async Task UndoDeleteAsync()
    {
        if (_undoEventId is null || IsMutating)
        {
            return;
        }

        var eventId = _undoEventId;
        IsMutating = true;
        try
        {
            if (await _timeline.UndoDeleteEventAsync(eventId, _disposeCts.Token))
            {
                _undoEventId = null;
                _undoEventLabel = null;
                await LoadEventsAsync();
                SelectedEvent = Events.FirstOrDefault(item => item.Event.Id == eventId) ?? SelectedEvent;
                StatusMessage = "已撤销删除，记录已恢复。";
            }
            else
            {
                StatusMessage = "撤销失败：记录已过期或被清理。";
            }
        }
        catch (Exception ex) when (ex is AiAssistantDomainException or IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "撤销失败，请检查本地存储权限。";
            StatusMessage = "撤销失败";
        }
        finally
        {
            IsMutating = false;
            OnPropertyChanged(nameof(CanUndoDelete));
            OnPropertyChanged(nameof(UndoDeleteText));
        }
    }

    private async Task ExcludeSelectedAppAsync()
    {
        if (SelectedEvent is null || IsMutating)
        {
            return;
        }

        if (!IsExcludeArmed)
        {
            IsExcludeArmed = true;
            StatusMessage = $"再次点击「确认排除此应用」后，{SelectedEvent.AppName} 将不再被采集。";
            return;
        }

        if (_preferences is null || _capture is null)
        {
            StatusMessage = "当前环境不支持修改排除名单。";
            return;
        }

        var app = SelectedEvent.AppName;
        IsMutating = true;
        try
        {
            var patterns = _preferences.Current.CaptureBlacklist
                .Append(app)
                .Where(pattern => !string.IsNullOrWhiteSpace(pattern))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            await _preferences.SetCaptureBlacklistAsync(patterns, CancellationToken.None);
            await _capture.UpdateBlacklistAsync(patterns, CancellationToken.None);
            IsExcludeArmed = false;
            StatusMessage = $"已排除 {app}：后续采集会跳过该应用；可在「隐私与控制」页撤销。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or AiAssistantDomainException)
        {
            ErrorMessage = "排除应用失败，请检查本地存储权限。";
            StatusMessage = "排除失败";
        }
        finally
        {
            IsMutating = false;
        }
    }

    private static string SourceLabel(SourceKind source) => source switch
    {
        SourceKind.WindowActivity => "前台窗口",
        SourceKind.ScreenFrame => "屏幕截帧",
        SourceKind.FileActivity => "文件活动",
        SourceKind.MicrophoneAudio => "麦克风",
        SourceKind.BrowserTab => "浏览器标签",
        SourceKind.SystemControl => "系统控制",
        _ => source.ToString()
    };

    private void UpdateStatusMessage()
    {
        if (Events.Count == 0)
        {
            StatusMessage = "这一天还没有符合条件的记录";
            return;
        }

        StatusMessage = HasMore
            ? $"已加载 {Events.Count} 条事件（还有更早的记录）· 点击记录查看加密媒体"
            : $"已加载 {Events.Count} 条事件 · 点击记录查看加密媒体";
    }

    private void OpenPreviewZoom()
    {
        if (HasPreview)
        {
            IsPreviewZoomed = true;
        }
    }

    private void ClosePreviewZoom() => IsPreviewZoomed = false;

    private async Task LoadPreviewSafelyAsync(TimelineEventItem? item)
    {
        ResetCancellation(ref _mediaCts);
        PreviewImage = null;
        PreviewError = string.Empty;
        IsPreviewLoading = false;

        if (item?.Event.MediaRef is null || _disposed)
        {
            return;
        }

        _mediaCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        var ct = _mediaCts.Token;
        var eventId = item.Event.Id;
        IsPreviewLoading = true;
        try
        {
            var result = await _previewLoader.LoadAsync(item.Event, ct);
            if (SelectedEvent?.Event.Id == eventId)
            {
                PreviewImage = result.Image;
                PreviewError = result.Error;
            }
            else
            {
                result.Image?.Dispose();
            }
        }
        catch (OperationCanceledException ex)
        {
            // 切换选中项时取消上一次媒体加载属预期，静默降级。
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace("Desktop.TimelineViewModel.LoadPreviewSafelyAsync", ex);
        }
        catch (Exception ex)
        {
            // Fire-and-forget callers discard this task, so an unexpected failure must be surfaced
            // in the UI instead of vanishing as an unobserved task exception.
            if (SelectedEvent?.Event.Id == eventId)
            {
                PreviewError = "媒体预览加载失败，请稍后重试。";
            }

            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace("Desktop.TimelineViewModel.LoadPreviewSafelyAsync", ex);
        }
        finally
        {
            if (SelectedEvent?.Event.Id == eventId)
            {
                IsPreviewLoading = false;
            }
        }
    }

    /// <summary>
    /// Cancels, disposes and clears a CTS field. Disposing without clearing left a disposed
    /// instance behind; the next Cancel() then threw ObjectDisposedException, which silently
    /// broke media preview after a refresh.
    /// </summary>
    private static void ResetCancellation(ref CancellationTokenSource? field)
    {
        var cts = field;
        field = null;
        cts?.Cancel();
        cts?.Dispose();
    }
}
