using System.Collections.ObjectModel;
using System.Globalization;
using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using AiAssistant.Core.Exceptions;
using AiAssistant.Desktop.Dialogs;
using AiAssistant.Desktop.Services;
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
    private readonly ProjectCorrectionUseCase? _projectCorrection;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly ProgressPulseController _progressPulse;
    private CancellationTokenSource? _queryCts;
    private CancellationTokenSource? _loadMoreCts;
    private CancellationTokenSource? _mediaCts;
    private CancellationTokenSource? _searchFilterCts;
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
    private bool _suppressSearchReload;
    private bool _isMutating;
    private bool _isDeleteArmed;
    private bool _isExcludeArmed;
    private bool _isMergeArmed;
    private string? _undoEventId;
    private string? _undoEventLabel;
    private string? _undoMergeEventId;
    private string? _undoMergeEventLabel;
    private string? _undoMergeSourceId;
    private TimelineMergePlan? _mergePlan;
    private AppFilterOption _selectedAppFilter = AppFilterOption.All;
    private SourceFilterOption _selectedSourceFilter = SourceFilterOption.All;
    private ProjectDefinition? _selectedProject;
    private string _projectCorrectionStatus = string.Empty;
    private bool _disposed;
    private double _progressPulseValue;
    private bool _needsModelSetup;

    /// <summary>Set by the shell after construction so deep links use one shared hub.</summary>
    public ShellNavigationHub? Navigation { get; set; }

    /// <summary>Confirmations for delete/merge/exclude; null in unit tests keeps the two-click fallback.</summary>
    public IDialogService? DialogService { get; set; }

    public TimelineViewModel(
        TimelineUseCase timeline,
        IUserPreferencesAdmin? preferences = null,
        CaptureControlUseCase? capture = null,
        ProjectCorrectionUseCase? projectCorrection = null,
        ShellNavigationHub? navigation = null)
    {
        _timeline = timeline ?? throw new ArgumentNullException(nameof(timeline));
        _preferences = preferences;
        _capture = capture;
        _projectCorrection = projectCorrection;
        Navigation = navigation;
        _previewLoader = new TimelinePreviewLoader(_timeline);
        _progressPulse = new ProgressPulseController(value => ProgressPulse = value);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        LoadMoreCommand = new AsyncRelayCommand(LoadEarlierAsync);
        DeleteSelectedEventCommand = new AsyncRelayCommand(DeleteSelectedEventAsync, CanMutateSelectedEvent);
        UndoDeleteCommand = new AsyncRelayCommand(UndoDeleteAsync, () => CanUndoDelete && !IsMutating);
        MergeSelectedEventCommand = new AsyncRelayCommand(MergeSelectedEventAsync, CanMergeSelectedEvent);
        UndoMergeCommand = new AsyncRelayCommand(UndoMergeAsync, () => CanUndoMerge && !IsMutating);
        ExcludeSelectedAppCommand = new AsyncRelayCommand(ExcludeSelectedAppAsync, CanMutateSelectedEvent);
        ToggleMeetingMarkerCommand = new AsyncRelayCommand(ToggleMeetingMarkerAsync, () => CanToggleMeetingMarker);
        OpenReportsCommand = new RelayCommand(() => ReportRefreshRequested?.Invoke(this, EventArgs.Empty));
        ConfigureModelCommand = new RelayCommand(
            () => Navigation?.RequestSettings(SettingsCategory.Model),
            () => NeedsModelSetup);
        AssignProjectCommand = new AsyncRelayCommand(AssignProjectAsync, CanAssignProject);
        ClearProjectCommand = new AsyncRelayCommand(ClearProjectAsync, () => HasSelectedEvent && _projectCorrection is not null && !IsMutating);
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
        _ = LoadProjectOptionsAsync();
    }

    public ObservableCollection<TimelineDateItem> ActiveDates { get; } = [];

    public ObservableCollection<TimelineEventItem> Events { get; } = [];

    public ObservableCollection<AppFilterOption> AppFilterOptions { get; } = [];

    public ObservableCollection<SourceFilterOption> SourceFilterOptions { get; } = [];

    public ObservableCollection<ProjectDefinition> ProjectOptions { get; } = [];

    public IAsyncRelayCommand AssignProjectCommand { get; }

    public IAsyncRelayCommand ClearProjectCommand { get; }

    public bool HasProjectCorrection => _projectCorrection is not null;

    public ProjectDefinition? SelectedProject
    {
        get => _selectedProject;
        set
        {
            if (SetProperty(ref _selectedProject, value))
            {
                AssignProjectCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string ProjectCorrectionStatus
    {
        get => _projectCorrectionStatus;
        private set
        {
            if (SetProperty(ref _projectCorrectionStatus, value))
            {
                OnPropertyChanged(nameof(HasProjectCorrectionStatus));
            }
        }
    }

    public bool HasProjectCorrectionStatus => !string.IsNullOrEmpty(ProjectCorrectionStatus);

    public IAsyncRelayCommand RefreshCommand { get; }

    public IAsyncRelayCommand DeleteSelectedEventCommand { get; }

    public IAsyncRelayCommand UndoDeleteCommand { get; }

    public IAsyncRelayCommand MergeSelectedEventCommand { get; }

    public IAsyncRelayCommand UndoMergeCommand { get; }

    public IAsyncRelayCommand ExcludeSelectedAppCommand { get; }

    public IAsyncRelayCommand ToggleMeetingMarkerCommand { get; }

    public IRelayCommand OpenReportsCommand { get; }

    /// <summary>Opens the settings window on the model category; visible only in the missing-model state.</summary>
    public IRelayCommand ConfigureModelCommand { get; }

    /// <summary>True when no model endpoint is configured, so the empty state leads to setup.</summary>
    public bool NeedsModelSetup
    {
        get => _needsModelSetup;
        private set
        {
            if (SetProperty(ref _needsModelSetup, value))
            {
                OnPropertyChanged(nameof(IsModelConfigured));
                ConfigureModelCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsModelConfigured => !NeedsModelSetup;

    /// <summary>Pushed by the shell when the shared model configuration changes.</summary>
    public void SetModelSetupState(bool needsSetup) => NeedsModelSetup = needsSetup;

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

    /// <summary>Two-click confirmation for merging the selected event with its neighbors.</summary>
    public bool IsMergeArmed
    {
        get => _isMergeArmed;
        private set
        {
            if (SetProperty(ref _isMergeArmed, value))
            {
                OnPropertyChanged(nameof(MergeButtonText));
            }
        }
    }

    public string DeleteButtonText => IsDeleteArmed ? "确认删除此记录" : "删除此记录";

    public string ExcludeButtonText => IsExcludeArmed ? "确认排除此应用" : "排除此应用";

    public string MergeButtonText => IsMergeArmed ? "确认合并相邻记录" : "合并相邻记录";

    public bool ShowMeetingMarkerButton => SelectedEvent is { CanBeMeetingAnchor: true };

    public bool CanToggleMeetingMarker => ShowMeetingMarkerButton && !IsMutating;

    public string MeetingMarkerButtonText => SelectedEvent?.IsMeetingMarked == true
        ? "取消会议标记"
        : "标记为会议";

    public bool CanUndoDelete => _undoEventId is not null;

    public string UndoDeleteText => _undoEventLabel is null
        ? "撤销删除"
        : $"撤销删除（{_undoEventLabel}）";

    public bool CanUndoMerge => _undoMergeEventId is not null;

    public string UndoMergeText => _undoMergeEventLabel is null
        ? "撤销合并"
        : $"撤销合并（{_undoMergeEventLabel}）";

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
                IsMergeArmed = false;
                RefreshMergePlan();
                OnPropertyChanged(nameof(HasSelectedEvent));
                OnPropertyChanged(nameof(ShowSelectionHint));
                OnPropertyChanged(nameof(HasNoMedia));
                OnPropertyChanged(nameof(ShowMeetingMarkerButton));
                OnPropertyChanged(nameof(CanToggleMeetingMarker));
                OnPropertyChanged(nameof(MeetingMarkerButtonText));
                NotifyMutationCommands();
                _ = LoadPreviewSafelyAsync(value);
                _ = RefreshSelectedProjectAsync(value);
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
        set
        {
            if (!SetProperty(ref _searchText, value) || _suppressSearchReload || _disposed)
            {
                return;
            }

            // The box is labelled as a search field, so typing must filter the list. A short
            // debounce turns a burst of keystrokes into one query instead of one query each.
            ResetCancellation(ref _searchFilterCts);
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            _searchFilterCts = cts;
            _ = ApplySearchDebouncedAsync(cts.Token);
        }
    }

    private async Task ApplySearchDebouncedAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300), ct);
            ct.ThrowIfCancellationRequested();
            await LoadEventsAsync();
        }
        catch (OperationCanceledException)
        {
            // A newer keystroke or navigation superseded this query.
        }
        catch (Exception ex) when (ex is AiAssistantDomainException or IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "搜索失败，请稍后重试。";
            StatusMessage = "读取失败";
        }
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

    public bool HasNoMedia => SelectedEvent is { HasMedia: false, IsMediaSuppressed: false };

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
        ResetSearchText();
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

    /// <summary>
    /// Jumps to a date with optional app/source filters, used by report insight drill-downs.
    /// The date is inserted into the selector when it is not already present.
    /// </summary>
    public async Task NavigateToDateAsync(
        DateOnly date,
        string? appName = null,
        SourceKind? source = null)
    {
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
        ResetSearchText();
        _suppressFilterReload = true;
        try
        {
            var appOption = AppFilterOption.All;
            if (!string.IsNullOrWhiteSpace(appName))
            {
                appOption = AppFilterOptions.FirstOrDefault(option =>
                                string.Equals(option.Value, appName, StringComparison.OrdinalIgnoreCase))
                            ?? new AppFilterOption(appName, appName);
                if (!AppFilterOptions.Contains(appOption))
                {
                    AppFilterOptions.Add(appOption);
                }
            }

            SelectedAppFilter = appOption;
            SelectedSourceFilter = source is null
                ? SourceFilterOption.All
                : SourceFilterOptions.FirstOrDefault(option => option.Value == source)
                  ?? SourceFilterOption.All;
        }
        finally
        {
            _suppressFilterReload = false;
        }

        try
        {
            await LoadEventsAsync();
            StatusMessage = appName is null && source is null
                ? "已定位到洞察对应日期。"
                : $"已按洞察筛选：{appName ?? "全部应用"} · {(source is null ? "全部来源" : SourceLabel(source.Value))}";
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is AiAssistantDomainException or IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "无法加载洞察对应日期，请稍后重试。";
            StatusMessage = "定位失败";
        }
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
        ResetCancellation(ref _searchFilterCts);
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
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Desktop.TimelineViewModel.LoadSelectedDateSafelyAsync",
                ex);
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
            RefreshMergePlan();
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

    /// <summary>
    /// Reloads the assignment options after the project editor changes the repository. Without
    /// this, a project created in settings stayed invisible here until the next app restart.
    /// </summary>
    public Task RefreshProjectsAsync() => LoadProjectOptionsAsync();

    private async Task LoadProjectOptionsAsync()
    {
        if (_projectCorrection is null)
        {
            return;
        }

        try
        {
            var selectedId = SelectedProject?.Id;
            var projects = await _projectCorrection.ListProjectsAsync(_disposeCts.Token);
            ProjectOptions.Clear();
            foreach (var project in projects.Where(project => !project.Archived))
            {
                ProjectOptions.Add(project);
            }

            SelectedProject = selectedId is null
                ? null
                : ProjectOptions.FirstOrDefault(project => project.Id == selectedId);
            if (SelectedEvent is not null)
            {
                await RefreshSelectedProjectAsync(SelectedEvent);
            }

            if (ProjectOptions.Count == 0)
            {
                ProjectCorrectionStatus = "尚未创建项目；可在「设置 → 项目、归因与分类」中添加。";
            }
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
        {
            // ViewModel disposed while loading; no UI update needed.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // This load is fire-and-forget from the constructor; an unavailable projects table
            // must surface as page status instead of an unobserved task exception.
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Desktop.TimelineViewModel.LoadProjectOptions",
                ex);
            ProjectCorrectionStatus = "读取项目列表失败；不影响时间线浏览。";
        }
    }

    private async Task RefreshSelectedProjectAsync(TimelineEventItem? item)
    {
        if (_projectCorrection is null || item is null)
        {
            SelectedProject = null;
            ProjectCorrectionStatus = string.Empty;
            return;
        }

        try
        {
            var current = await _projectCorrection.GetAsync(item.Event.Id, _disposeCts.Token);
            if (!ReferenceEquals(SelectedEvent, item))
            {
                return;
            }

            SelectedProject = current is null
                ? null
                : ProjectOptions.FirstOrDefault(project => project.Id == current.ProjectId);
            ProjectCorrectionStatus = current is null
                ? "当前未归属项目。"
                : $"当前归属：{SelectedProject?.Name ?? current.ProjectId}（{MethodLabel(current.Method)}）。";
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
        {
            // ViewModel disposed while loading; no UI update needed.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Desktop.TimelineViewModel.RefreshSelectedProject",
                ex);
            ProjectCorrectionStatus = "读取项目归属失败；不影响时间线浏览。";
        }
    }

    private async Task AssignProjectAsync()
    {
        if (_projectCorrection is null ||
            SelectedEvent is null ||
            SelectedProject is null ||
            IsMutating)
        {
            return;
        }

        IsMutating = true;
        try
        {
            var eventId = SelectedEvent.Event.Id;
            var projectName = SelectedProject.Name;
            if (!await _projectCorrection.AssignAsync(eventId, SelectedProject.Id, _disposeCts.Token))
            {
                ProjectCorrectionStatus = "项目归属未保存。";
                return;
            }

            ProjectCorrectionStatus = $"已保存用户归属：{projectName}；重新生成日报后生效。";
            await RefreshSelectedProjectAsync(SelectedEvent);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            ProjectCorrectionStatus = "保存项目归属失败；请检查本地存储。";
        }
        finally
        {
            IsMutating = false;
        }
    }

    private async Task ClearProjectAsync()
    {
        if (_projectCorrection is null || SelectedEvent is null || IsMutating)
        {
            return;
        }

        IsMutating = true;
        try
        {
            var eventId = SelectedEvent.Event.Id;
            await _projectCorrection.ClearAsync(eventId, _disposeCts.Token);
            ProjectCorrectionStatus = "已清除项目归属；重新生成日报后生效。";
            await RefreshSelectedProjectAsync(SelectedEvent);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            ProjectCorrectionStatus = "清除项目归属失败；请检查本地存储。";
        }
        finally
        {
            IsMutating = false;
        }
    }

    private static string MethodLabel(ProjectAttributionMethod method) => method switch
    {
        ProjectAttributionMethod.User => "用户更正",
        ProjectAttributionMethod.Rule => "规则",
        _ => "模型建议"
    };

    private bool CanAssignProject() =>
        HasSelectedEvent && SelectedProject is not null && _projectCorrection is not null && !IsMutating;

    private bool CanMutateSelectedEvent() => SelectedEvent is not null && !IsMutating;

    private bool CanMergeSelectedEvent() => _mergePlan is not null && !IsMutating;

    private TimelineMergePlan? RefreshMergePlan()
    {
        _mergePlan = SelectedEvent is null
            ? null
            : _timeline.PlanAdjacentMerge(
                Events.Select(item => item.Event).ToArray(),
                SelectedEvent.Event.Id);
        MergeSelectedEventCommand.NotifyCanExecuteChanged();
        return _mergePlan;
    }

    private void NotifyMutationCommands()
    {
        DeleteSelectedEventCommand.NotifyCanExecuteChanged();
        ExcludeSelectedAppCommand.NotifyCanExecuteChanged();
        UndoDeleteCommand.NotifyCanExecuteChanged();
        UndoMergeCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanUndoDelete));
        OnPropertyChanged(nameof(UndoDeleteText));
        OnPropertyChanged(nameof(CanUndoMerge));
        OnPropertyChanged(nameof(UndoMergeText));
        ToggleMeetingMarkerCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowMeetingMarkerButton));
        OnPropertyChanged(nameof(CanToggleMeetingMarker));
        OnPropertyChanged(nameof(MeetingMarkerButtonText));
        MergeSelectedEventCommand.NotifyCanExecuteChanged();
        AssignProjectCommand.NotifyCanExecuteChanged();
        ClearProjectCommand.NotifyCanExecuteChanged();
    }

    private async Task ToggleMeetingMarkerAsync()
    {
        if (SelectedEvent is not { CanBeMeetingAnchor: true } item || IsMutating)
        {
            return;
        }

        var marked = !item.IsMeetingMarked;
        IsMutating = true;
        try
        {
            if (!await _timeline.SetMeetingMarkerAsync(item.Event.Id, marked, _disposeCts.Token))
            {
                StatusMessage = "该记录已不存在，无法修改会议标记。";
                return;
            }

            item.SetMeetingMarked(marked);
            StatusMessage = marked
                ? "已标记为会议；到「会议」页刷新即可查看片段并生成摘要。"
                : "已取消会议标记；自动识别仍可能根据窗口规则保留该片段。";
            OnPropertyChanged(nameof(MeetingMarkerButtonText));
        }
        catch (Exception ex) when (ex is AiAssistantDomainException or IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "会议标记保存失败，请检查本地存储权限。";
            StatusMessage = "会议标记失败";
        }
        finally
        {
            IsMutating = false;
        }
    }

    private async Task DeleteSelectedEventAsync()
    {
        if (SelectedEvent is null || IsMutating)
        {
            return;
        }

        var item = SelectedEvent;
        if (DialogService is { } dialogs)
        {
            var confirmed = await dialogs.ConfirmAsync(
                new DialogConfirmRequest(
                    "删除活动记录",
                    $"将删除「{item.AppName} · {item.TimeText}」这条记录；删除只在本地生效，可在本页撤销。",
                    ConfirmText: "删除",
                    CancelText: "取消",
                    Destructive: true,
                    DefaultConfirm: false),
                CancellationToken.None);
            if (!confirmed)
            {
                return;
            }

            IsDeleteArmed = false;
        }
        else if (!IsDeleteArmed)
        {
            IsMergeArmed = false;
            IsDeleteArmed = true;
            StatusMessage = "再次点击「确认删除此记录」才会删除；删除后可撤销。";
            return;
        }

        IsMutating = true;
        try
        {
            if (!await _timeline.DeleteEventAsync(item.Event.Id, _disposeCts.Token))
            {
                StatusMessage = "该记录已不存在，可能已被其他操作删除。";
                return;
            }

            // One-level undo: a newer correction replaces the previous undo target instead of
            // leaving two competing "undo" buttons that can restore inconsistent states.
            _undoEventId = item.Event.Id;
            _undoEventLabel = $"{item.AppName} · {item.TimeText}";
            _undoMergeEventId = null;
            _undoMergeEventLabel = null;
            _undoMergeSourceId = null;
            Events.Remove(item);
            SelectedEvent = Events.FirstOrDefault();
            IsDeleteArmed = false;
            IsMergeArmed = false;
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

    private async Task MergeSelectedEventAsync()
    {
        if (SelectedEvent is null || IsMutating)
        {
            return;
        }

        var plan = RefreshMergePlan();
        if (plan is null)
        {
            IsMergeArmed = false;
            StatusMessage = "没有可合并的相邻记录：需要同一应用与来源，且间隔不超过 5 分钟。";
            return;
        }

        if (DialogService is { } dialogs)
        {
            var confirmed = await dialogs.ConfirmAsync(
                new DialogConfirmRequest(
                    "合并相邻记录",
                    $"将把 {plan.Sources.Count} 条相邻的「{plan.MergedEvent.AppName}」记录合并为一条；原记录与媒体不删除，合并后可撤销。",
                    ConfirmText: "合并",
                    CancelText: "取消",
                    Destructive: false,
                    DefaultConfirm: true),
                CancellationToken.None);
            if (!confirmed)
            {
                return;
            }

            IsMergeArmed = false;
        }
        else if (!IsMergeArmed)
        {
            IsDeleteArmed = false;
            IsExcludeArmed = false;
            IsMergeArmed = true;
            StatusMessage = $"将合并 {plan.Sources.Count} 条相邻的 {plan.MergedEvent.AppName} 记录；再次点击确认，合并后可撤销。";
            return;
        }

        IsMutating = true;
        try
        {
            // Re-plan against the rows currently loaded; the first click may be stale if a
            // background refresh changed the page in between.
            var result = await _timeline.MergeAdjacentAsync(
                Events.Select(item => item.Event).ToArray(),
                SelectedEvent.Event.Id,
                _disposeCts.Token);
            if (result is null)
            {
                IsMergeArmed = false;
                StatusMessage = "记录已变化，无法合并；请刷新后重试。";
                return;
            }

            _undoMergeEventId = result.MergedEvent.Id;
            _undoMergeEventLabel = $"{result.MergedEvent.AppName} · {result.Sources.Count} 条";
            _undoMergeSourceId = result.Sources[0].Id;
            _undoEventId = null;
            _undoEventLabel = null;
            IsMergeArmed = false;
            await LoadEventsAsync();
            SelectedEvent = Events.FirstOrDefault(item => item.Event.Id == result.MergedEvent.Id) ?? SelectedEvent;
            StatusMessage = $"已合并 {result.Sources.Count} 条记录（可撤销）。媒体与原文保留在原记录中，如需反映到日报请重新生成。";
        }
        catch (Exception ex) when (ex is AiAssistantDomainException or IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "合并失败，请检查本地存储权限。";
            StatusMessage = "合并失败";
        }
        finally
        {
            IsMutating = false;
            OnPropertyChanged(nameof(CanUndoDelete));
            OnPropertyChanged(nameof(UndoDeleteText));
            OnPropertyChanged(nameof(CanUndoMerge));
            OnPropertyChanged(nameof(UndoMergeText));
        }
    }

    private async Task UndoMergeAsync()
    {
        if (_undoMergeEventId is null || IsMutating)
        {
            return;
        }

        var mergedId = _undoMergeEventId;
        var sourceId = _undoMergeSourceId;
        IsMutating = true;
        try
        {
            if (!await _timeline.UndoMergeAsync(mergedId, _disposeCts.Token))
            {
                StatusMessage = "撤销失败：合并记录已过期或被清理。";
                return;
            }

            _undoMergeEventId = null;
            _undoMergeEventLabel = null;
            _undoMergeSourceId = null;
            IsMergeArmed = false;
            await LoadEventsAsync();
            SelectedEvent = sourceId is null
                ? Events.FirstOrDefault()
                : Events.FirstOrDefault(item => item.Event.Id == sourceId) ?? Events.FirstOrDefault();
            StatusMessage = "已撤销合并，原始记录已恢复。";
        }
        catch (Exception ex) when (ex is AiAssistantDomainException or IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "撤销合并失败，请检查本地存储权限。";
            StatusMessage = "撤销合并失败";
        }
        finally
        {
            IsMutating = false;
            OnPropertyChanged(nameof(CanUndoDelete));
            OnPropertyChanged(nameof(UndoDeleteText));
            OnPropertyChanged(nameof(CanUndoMerge));
            OnPropertyChanged(nameof(UndoMergeText));
        }
    }

    private async Task ExcludeSelectedAppAsync()
    {
        if (SelectedEvent is null || IsMutating)
        {
            return;
        }

        var app = SelectedEvent.AppName;
        if (DialogService is { } dialogs)
        {
            var confirmed = await dialogs.ConfirmAsync(
                new DialogConfirmRequest(
                    "排除此应用",
                    $"排除「{app}」后，后续采集会跳过该应用；可在「设置 → 隐私与证据」中撤销。",
                    ConfirmText: "排除应用",
                    CancelText: "取消",
                    Destructive: true,
                    DefaultConfirm: false),
                CancellationToken.None);
            if (!confirmed)
            {
                return;
            }

            IsExcludeArmed = false;
        }
        else if (!IsExcludeArmed)
        {
            IsMergeArmed = false;
            IsExcludeArmed = true;
            StatusMessage = $"再次点击「确认排除此应用」后，{SelectedEvent.AppName} 将不再被采集。";
            return;
        }

        if (_preferences is null || _capture is null)
        {
            StatusMessage = "当前环境不支持修改排除名单。";
            return;
        }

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
            StatusMessage = $"已排除 {app}：后续采集会跳过该应用；可在「设置 → 隐私与证据」中撤销。";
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

    /// <summary>Clears the box for date/event navigation without scheduling a redundant query.</summary>
    private void ResetSearchText()
    {
        _suppressSearchReload = true;
        try
        {
            SearchText = string.Empty;
        }
        finally
        {
            _suppressSearchReload = false;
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
