using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AiAssistant.Application.Diagnostics;
using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using AiAssistant.Desktop.Services;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

public sealed class ReportsViewModel : ObservableObject, IDisposable
{
    /// <summary>Set by the shell after construction so deep links use one shared hub.</summary>
    public ShellNavigationHub? Navigation { get; set; }
    private static readonly (DayOfWeek Day, string Label)[] WeekdayOrder =
    [
        (DayOfWeek.Monday, "周一"),
        (DayOfWeek.Tuesday, "周二"),
        (DayOfWeek.Wednesday, "周三"),
        (DayOfWeek.Thursday, "周四"),
        (DayOfWeek.Friday, "周五"),
        (DayOfWeek.Saturday, "周六"),
        (DayOfWeek.Sunday, "周日")
    ];

    private readonly ReportUseCase _reports;
    private readonly RangeReportUseCase? _range;
    private readonly WeeklyReportUseCase? _weekly;
    private readonly ReportScheduleSettingsUseCase? _scheduleSettings;
    private readonly IUserPreferencesAdmin? _preferences;
    private readonly IReportProgressSource? _progressSource;
    private readonly IDesktopNotificationService? _notifications;
    private readonly HashSet<string> _notifiedJobs = [];
    private readonly string _exportDirectory;
    private readonly IClock _clock;
    private DateTimeOffset? _selectedDate;
    private ReportVersionItem? _selectedVersion;
    private string _markdown = string.Empty;
    private string _standupText = "尚无站会数据";
    private string _reportEvidenceSummary = string.Empty;
    private bool _isDiffVisible;
    private ReportVersionItem? _diffLeftVersion;
    private ReportVersionItem? _diffRightVersion;
    private string _diffSummary = "选择两个版本查看差异";
    private string _weeklyRhythmSummary = string.Empty;
    private string _statusMessage = "选择日期后可生成或查看日报";
    private string _errorMessage = string.Empty;
    private TimeSpan? _scheduleTime;
    private bool _scheduleEnabled = true;
    private string _scheduleStatusMessage = string.Empty;
    private bool _isScheduleSaving;
    private bool _isBusy;
    private bool _isWeeklyView;
    private bool _isRangeView;
    private WeeklyReport? _selectedWeekly;
    private WeeklyVersionItem? _selectedWeeklyVersion;
    private string _weeklyStatus = "尚未生成周报";
    private string _weeklyMarkdown = string.Empty;
    private string _dailyCanonicalMarkdown = string.Empty;
    private string _weeklyCanonicalMarkdown = string.Empty;
    private string _rangeCanonicalMarkdown = string.Empty;
    private IReadOnlyList<DailyActivityStat>? _weeklyStats;
    private IReadOnlyList<DailyActivityStat>? _rangeStats;
    private bool _isRangeReportDegraded;
    private DateTimeOffset? _rangeFromDate;
    private DateTimeOffset? _rangeToDate;
    private RangeReportVersionItem? _selectedRangeVersion;
    private string _rangeMarkdown = string.Empty;
    private string _rangeStatus = "尚未生成区间报告";
    private string _copyStatusMessage = string.Empty;
    private string _templateStatusMessage = string.Empty;
    private string _categoryOverridesText = string.Empty;
    private string _categoryOverridesStatusMessage = string.Empty;
    private ReportTemplateOption _selectedTemplate;
    private ReportAudienceOption _selectedAudience;
    private bool _includeSummary = true;
    private bool _includeTimeline = true;
    private bool _includeStats = true;
    private bool _includeStandup = true;
    private bool _suppressPresentationUpdates;
    private bool _isDailyScheduleExpanded;
    private bool _isWeeklyScheduleExpanded;
    private bool _weeklyScheduleEnabled = true;
    private WeekdayOption _weeklyScheduleDay = WeekdayOption.All[4];
    private TimeSpan? _weeklyScheduleTime;
    private string _weeklyScheduleStatus = string.Empty;
    private TimeSpan? _savedScheduleTime;
    private bool _savedScheduleEnabled = true;
    private bool _savedWeeklyScheduleEnabled = true;
    private DayOfWeek _savedWeeklyScheduleDay = DayOfWeek.Friday;
    private TimeSpan? _savedWeeklyScheduleTime;
    private double _progressPulseValue;
    private bool _isGenerating;
    private string _reviewNote = string.Empty;
    private string _reviewStatusMessage = string.Empty;
    private bool _isReviewSaving;

    public ReportsViewModel(
        ReportUseCase reports,
        string exportDirectory,
        IClock? clock = null,
        ReportScheduleSettingsUseCase? scheduleSettings = null,
        RangeReportUseCase? range = null,
        WeeklyReportUseCase? weekly = null,
        IReportProgressSource? progressSource = null,
        IDesktopNotificationService? notifications = null,
        IUserPreferencesAdmin? preferences = null,
        ShellNavigationHub? navigation = null)
    {
        Navigation = navigation;
        _reports = reports ?? throw new ArgumentNullException(nameof(reports));
        _range = range;
        _weekly = weekly;
        _progressSource = progressSource;
        _notifications = notifications;
        _preferences = preferences;
        _exportDirectory = exportDirectory ?? throw new ArgumentNullException(nameof(exportDirectory));
        _clock = clock ?? new SystemClock();
        _scheduleSettings = scheduleSettings;
        _selectedDate = _clock.LocalNow.Date;
        var today = _clock.LocalNow.Date;
        _rangeFromDate = new DateTimeOffset(today.AddDays(-6));
        _rangeToDate = new DateTimeOffset(today);
        var saved = preferences?.Current;
        _selectedTemplate = TemplateOptions.FirstOrDefault(option =>
                                option.Kind == (saved?.ReportTemplate ?? ReportTemplateKind.Daily))
                            ?? TemplateOptions[0];
        _selectedAudience = AudienceOptions.FirstOrDefault(option =>
                                option.Kind == (saved?.ReportAudience ?? ReportAudience.PersonalReview))
                            ?? AudienceOptions[0];
        _includeSummary = saved?.ReportIncludeSummary ?? true;
        _includeTimeline = saved?.ReportIncludeTimeline ?? true;
        _includeStats = saved?.ReportIncludeStats ?? true;
        _includeStandup = saved?.ReportIncludeStandup ?? true;
        _categoryOverridesText = FormatCategoryOverrides(saved?.AppCategoryOverrides);
        if (_progressSource is not null)
        {
            _progressSource.ProgressChanged += OnReportProgress;
        }
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        ConfigureModelCommand = new RelayCommand(() => Navigation?.RequestSettings(SettingsCategory.Model));
        GenerateCommand = new AsyncRelayCommand(() => GenerateAsync(forceOverwrite: false));
        RegenerateCommand = new AsyncRelayCommand(() => GenerateAsync(forceOverwrite: true));
        ExportCommand = new AsyncRelayCommand(ExportAsync);
        SaveScheduleCommand = new AsyncRelayCommand(SaveScheduleAsync);
        WeeklyReportCommand = new AsyncRelayCommand(() => GenerateWeeklyAsync(force: false), () => _weekly is not null);
        WeeklyRegenerateCommand = new AsyncRelayCommand(() => GenerateWeeklyAsync(force: true), () => _weekly is not null);
        WeeklyRefreshCommand = new AsyncRelayCommand(RefreshWeeklyAsync, () => _weekly is not null);
        ExportWeeklyCommand = new AsyncRelayCommand(ExportWeeklyAsync, () => _selectedWeekly is not null);
        SaveWeeklyScheduleCommand = new AsyncRelayCommand(SaveWeeklyScheduleAsync);
        RangeGenerateCommand = new AsyncRelayCommand(GenerateRangeAsync, () => _range?.HasHistory == true);
        RangeRefreshCommand = new AsyncRelayCommand(RefreshRangeAsync, () => _range?.HasHistory == true);
        RangeExportCommand = new AsyncRelayCommand(ExportRangeAsync, () => _selectedRangeVersion is not null);
        RangeLast7DaysCommand = new RelayCommand(() => SetRangeDays(7));
        RangeLast30DaysCommand = new RelayCommand(() => SetRangeDays(30));
        CopyMarkdownCommand = new AsyncRelayCommand(CopyMarkdownAsync, () => HasCurrentMarkdown);
        ToggleDiffCommand = new RelayCommand(ToggleDiff, () => CanCompareVersions);
        SaveCategoryOverridesCommand = new AsyncRelayCommand(SaveCategoryOverridesAsync);
        ConfirmReportCommand = new AsyncRelayCommand(ConfirmReportAsync, () => CanConfirm);
        ReopenReportCommand = new AsyncRelayCommand(ReopenReportAsync, () => CanReopen);
        SaveReviewNoteCommand = new AsyncRelayCommand(SaveReviewNoteAsync, () => CanEditReviewNote);
        OpenInsightTimelineCommand = new RelayCommand<WeeklyInsightItem?>(item =>
        {
            if (item is not null)
            {
                InsightNavigationRequested?.Invoke(
                    this,
                    new InsightTimelineRequest(
                        item.Insight.EvidenceDate,
                        item.Insight.AppName,
                        item.Insight.Source));
            }
        });
        // 左栏只放一行「生成 / 强制重生成 / 刷新 / 导出」，由当前视图决定落到日报、周报还是区间报告。
        ActiveGenerateCommand = new AsyncRelayCommand(async () => await (
            IsRangeView ? RangeGenerateCommand :
            IsWeeklyView ? WeeklyReportCommand : GenerateCommand).ExecuteAsync(null));
        ActiveRegenerateCommand = new AsyncRelayCommand(async () => await (
            IsRangeView ? RangeGenerateCommand :
            IsWeeklyView ? WeeklyRegenerateCommand : RegenerateCommand).ExecuteAsync(null));
        ActiveRefreshCommand = new AsyncRelayCommand(async () => await (
            IsRangeView ? RangeRefreshCommand :
            IsWeeklyView ? WeeklyRefreshCommand : RefreshCommand).ExecuteAsync(null));
        ActiveExportCommand = new AsyncRelayCommand(async () => await (
            IsRangeView ? RangeExportCommand :
            IsWeeklyView ? ExportWeeklyCommand : ExportCommand).ExecuteAsync(null));
        ShowDailyCommand = new RelayCommand(() =>
        {
            IsWeeklyView = false;
            IsRangeView = false;
            CollapseScheduleEditors();
        });
        ShowWeeklyCommand = new RelayCommand(() =>
        {
            CloseDiff();
            IsWeeklyView = true;
            IsRangeView = false;
            CollapseScheduleEditors();
        });
        ShowRangeCommand = new RelayCommand(() =>
        {
            CloseDiff();
            IsWeeklyView = false;
            IsRangeView = true;
            CollapseScheduleEditors();
            _ = RefreshRangeAsync();
        });
        Versions.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasVersions));
            OnPropertyChanged(nameof(ShowDailyStatus));
            OnPropertyChanged(nameof(CanCompareVersions));
            ToggleDiffCommand.NotifyCanExecuteChanged();
            if (_isDiffVisible)
            {
                SelectDefaultDiffVersions();
                RefreshDiff();
            }
        };
        WeeklyVersions.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasWeeklyVersions));
            OnPropertyChanged(nameof(ShowWeeklyStatus));
        };
        RangeVersions.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasRangeVersions));
            OnPropertyChanged(nameof(ShowRangeStatus));
        };
    }

    public ObservableCollection<ReportVersionItem> Versions { get; } = [];

    /// <summary>Claim-level evidence rows parsed from the selected report's stats sidecar.</summary>
    public ObservableCollection<ReportClaimItem> ReportClaims { get; } = [];

    public bool HasReportClaims => ReportClaims.Count > 0;

    public string ReportEvidenceSummary => _reportEvidenceSummary;

    /// <summary>Line-level diff of the current daily versions, rendered instead of the Markdown body.</summary>
    public ObservableCollection<DiffLineItem> DiffLines { get; } = [];

    public bool CanCompareVersions => Versions.Count > 1;

    public bool IsDiffVisible => _isDiffVisible;

    public string DiffButtonText => _isDiffVisible ? "关闭对比" : "版本对比";

    public ReportVersionItem? DiffLeftVersion
    {
        get => _diffLeftVersion;
        set
        {
            if (SetProperty(ref _diffLeftVersion, value))
            {
                RefreshDiff();
            }
        }
    }

    public ReportVersionItem? DiffRightVersion
    {
        get => _diffRightVersion;
        set
        {
            if (SetProperty(ref _diffRightVersion, value))
            {
                RefreshDiff();
            }
        }
    }

    public string DiffSummary => _diffSummary;

    /// <summary>True when the selected date already has at least one report version.</summary>
    public bool HasVersions => Versions.Count > 0;

    /// <summary>底部状态行：当前模式匹配且已有版本或正在生成；空列表空态已单独说明。</summary>
    public bool ShowDailyStatus => ShowDailyView && (HasVersions || IsGenerating);

    public bool ShowWeeklyStatus => IsWeeklyView && (HasWeeklyVersions || IsGenerating);

    public IAsyncRelayCommand RefreshCommand { get; }

    /// <summary>Opens the settings window on the model category when a report is running in stats-only mode.</summary>
    public IRelayCommand ConfigureModelCommand { get; }
    public IAsyncRelayCommand GenerateCommand { get; }
    public IAsyncRelayCommand RegenerateCommand { get; }
    public IAsyncRelayCommand ExportCommand { get; }
    public IAsyncRelayCommand SaveScheduleCommand { get; }

    /// <summary>生成周报：本周已有版本时直接复用，不重复调用模型。</summary>
    public IAsyncRelayCommand WeeklyReportCommand { get; }

    /// <summary>强制重新生成周报：总是新增一个版本。</summary>
    public IAsyncRelayCommand WeeklyRegenerateCommand { get; }

    /// <summary>刷新周报版本列表（重新读库）。</summary>
    public IAsyncRelayCommand WeeklyRefreshCommand { get; }

    public IAsyncRelayCommand ExportWeeklyCommand { get; }

    public IAsyncRelayCommand SaveWeeklyScheduleCommand { get; }

    public IAsyncRelayCommand RangeGenerateCommand { get; }

    public IAsyncRelayCommand RangeRefreshCommand { get; }

    public IAsyncRelayCommand RangeExportCommand { get; }

    public IRelayCommand RangeLast7DaysCommand { get; }

    public IRelayCommand RangeLast30DaysCommand { get; }

    /// <summary>Copies the currently displayed (template-applied) Markdown.</summary>
    public IAsyncRelayCommand CopyMarkdownCommand { get; }

    /// <summary>Opens or closes the version comparison panel for the daily report.</summary>
    public IRelayCommand ToggleDiffCommand { get; }

    public IAsyncRelayCommand SaveCategoryOverridesCommand { get; }

    public IAsyncRelayCommand ConfirmReportCommand { get; }

    public IAsyncRelayCommand ReopenReportCommand { get; }

    public IAsyncRelayCommand SaveReviewNoteCommand { get; }

    public IRelayCommand<WeeklyInsightItem?> OpenInsightTimelineCommand { get; }

    /// <summary>Raised when an insight asks to drill into the timeline.</summary>
    public event EventHandler<InsightTimelineRequest>? InsightNavigationRequested;

    /// <summary>Wired by the shell to Avalonia's clipboard; null in headless tests.</summary>
    public Func<string, Task>? ClipboardWriter { get; set; }

    public ObservableCollection<WeeklyInsightItem> WeeklyInsights { get; } = [];

    /// <summary>当前视图对应的四个操作：日报/周报共用同一组按钮。</summary>
    public IAsyncRelayCommand ActiveGenerateCommand { get; }

    public IAsyncRelayCommand ActiveRegenerateCommand { get; }

    public IAsyncRelayCommand ActiveRefreshCommand { get; }

    public IAsyncRelayCommand ActiveExportCommand { get; }

    public IRelayCommand ShowDailyCommand { get; }

    public IRelayCommand ShowWeeklyCommand { get; }

    public IRelayCommand ShowRangeCommand { get; }

    public ObservableCollection<DailyBarItem> WeeklyBars { get; } = [];

    public ObservableCollection<DailyBarItem> RangeBars { get; } = [];

    public ObservableCollection<WeeklyVersionItem> WeeklyVersions { get; } = [];

    public ObservableCollection<RangeReportVersionItem> RangeVersions { get; } = [];

    public bool HasWeeklyVersions => WeeklyVersions.Count > 0;

    public bool HasWeeklyInsights => WeeklyInsights.Count > 0;

    /// <summary>Weekday × hour heatmap rows (Monday first); cells without activity stay empty.</summary>
    public ObservableCollection<HeatmapRowItem> WeeklyHeatmapRows { get; } = [];

    /// <summary>Top directed application switches for the selected week.</summary>
    public ObservableCollection<AppTransitionItem> WeeklyTransitions { get; } = [];

    public bool HasWeeklyRhythm =>
        WeeklyHeatmapRows.Any(row => row.Cells.Any(cell => cell.Count > 0)) ||
        WeeklyTransitions.Count > 0;

    public bool HasWeeklyTransitions => WeeklyTransitions.Count > 0;

    public string WeeklyRhythmSummary => _weeklyRhythmSummary;

    public string CategoryOverridesText
    {
        get => _categoryOverridesText;
        set => SetProperty(ref _categoryOverridesText, value);
    }

    public string CategoryOverridesStatusMessage
    {
        get => _categoryOverridesStatusMessage;
        private set => SetProperty(ref _categoryOverridesStatusMessage, value);
    }

    /// <summary>周报版本选择：和日报版本列表行为一致，选中即切换正文。</summary>
    public WeeklyVersionItem? SelectedWeeklyVersion
    {
        get => _selectedWeeklyVersion;
        set
        {
            if (SetProperty(ref _selectedWeeklyVersion, value))
            {
                _selectedWeekly = value?.Report;
                _weeklyCanonicalMarkdown = value?.Report.Markdown ?? string.Empty;
                _weeklyStats = null;
                WeeklyBars.Clear();
                WeeklyInsights.Clear();
                WeeklyHeatmapRows.Clear();
                WeeklyTransitions.Clear();
                _weeklyRhythmSummary = "本周没有足够的活动数据。";
                if (value is not null &&
                    WeeklyReportUseCase.ToRangeReport(value.Report) is { } payload)
                {
                    // 旧版本或损坏的 payload 可能缺 DailyStats：柱状图退化为空，不影响正文。
                    _weeklyStats = payload.DailyStats;
                    foreach (var day in payload.DailyStats ?? [])
                    {
                        WeeklyBars.Add(new DailyBarItem(day, payload.MaxDailyEvents));
                    }

                    foreach (var insight in payload.Insights ?? [])
                    {
                        WeeklyInsights.Add(new WeeklyInsightItem(insight, OpenInsightTimelineCommand));
                    }

                    PopulateWeeklyRhythm(payload);
                }

                OnPropertyChanged(nameof(HasWeeklyInsights));
                OnPropertyChanged(nameof(HasWeeklyRhythm));
                OnPropertyChanged(nameof(HasWeeklyTransitions));
                OnPropertyChanged(nameof(WeeklyRhythmSummary));
                WeeklyMarkdown = RenderPresentation(_weeklyCanonicalMarkdown, _weeklyStats);
                OnPropertyChanged(nameof(HasWeeklyReport));
                OnPropertyChanged(nameof(WeeklyVersionText));
                OnPropertyChanged(nameof(CanExport));
                ExportWeeklyCommand.NotifyCanExecuteChanged();
            }
        }
    }

    /// <summary>日报/周报/区间共用右侧阅读区，用分段按钮切换。</summary>
    public bool IsWeeklyView
    {
        get => _isWeeklyView;
        private set
        {
            if (SetProperty(ref _isWeeklyView, value))
            {
                OnPropertyChanged(nameof(ShowDailyView));
                OnPropertyChanged(nameof(ContentTitle));
                OnPropertyChanged(nameof(CanExport));
                OnPropertyChanged(nameof(ShowDailyStatus));
                OnPropertyChanged(nameof(ShowWeeklyStatus));
                OnPropertyChanged(nameof(ShowRangeStatus));
                NotifyCopyCommand();
            }
        }
    }

    public bool IsRangeView
    {
        get => _isRangeView;
        private set
        {
            if (SetProperty(ref _isRangeView, value))
            {
                OnPropertyChanged(nameof(ShowDailyView));
                OnPropertyChanged(nameof(ContentTitle));
                OnPropertyChanged(nameof(CanExport));
                OnPropertyChanged(nameof(ShowDailyStatus));
                OnPropertyChanged(nameof(ShowWeeklyStatus));
                OnPropertyChanged(nameof(ShowRangeStatus));
                NotifyCopyCommand();
            }
        }
    }

    public bool ShowDailyView => !IsWeeklyView && !IsRangeView;

    public string ContentTitle => IsRangeView ? "区间报告正文" : IsWeeklyView ? "周报正文" : "日报正文";

    public DateTimeOffset? RangeFromDate
    {
        get => _rangeFromDate;
        set => SetProperty(ref _rangeFromDate, value);
    }

    public DateTimeOffset? RangeToDate
    {
        get => _rangeToDate;
        set => SetProperty(ref _rangeToDate, value);
    }

    public string RangeStatus
    {
        get => _rangeStatus;
        private set => SetProperty(ref _rangeStatus, value);
    }

    public string RangeMarkdown
    {
        get => _rangeMarkdown;
        private set
        {
            if (SetProperty(ref _rangeMarkdown, value))
            {
                OnPropertyChanged(nameof(HasRangeMarkdown));
                NotifyCopyCommand();
            }
        }
    }

    public bool HasRangeMarkdown => !string.IsNullOrEmpty(RangeMarkdown);

    public bool HasRangeVersions => RangeVersions.Count > 0;

    public bool ShowRangeStatus => IsRangeView && (HasRangeVersions || IsGenerating);

    public RangeReportVersionItem? SelectedRangeVersion
    {
        get => _selectedRangeVersion;
        set
        {
            if (!SetProperty(ref _selectedRangeVersion, value))
            {
                return;
            }

            _rangeCanonicalMarkdown = value?.Record.Markdown ?? string.Empty;
            _rangeStats = null;
            var degraded = false;
            RangeBars.Clear();
            if (value is not null &&
                RangeReportUseCase.ToRangeReport(value.Record) is { } payload)
            {
                _rangeStats = payload.DailyStats;
                degraded = payload.Degraded;
                foreach (var day in payload.DailyStats ?? [])
                {
                    RangeBars.Add(new DailyBarItem(day, payload.MaxDailyEvents));
                }
            }

            if (_isRangeReportDegraded != degraded)
            {
                _isRangeReportDegraded = degraded;
                OnPropertyChanged(nameof(IsRangeReportDegraded));
            }

            RangeMarkdown = RenderPresentation(_rangeCanonicalMarkdown, _rangeStats);
            OnPropertyChanged(nameof(HasRangeReport));
            OnPropertyChanged(nameof(RangeVersionText));
            OnPropertyChanged(nameof(CanExport));
            RangeExportCommand.NotifyCanExecuteChanged();
        }
    }

    public bool HasRangeReport => _selectedRangeVersion is not null;

    /// <summary>True when the selected range report used deterministic stats instead of a model overview.</summary>
    public bool IsRangeReportDegraded => _isRangeReportDegraded;

    public string RangeVersionText => _selectedRangeVersion is null
        ? string.Empty
        : $"v{_selectedRangeVersion.Record.Version} · {_selectedRangeVersion.Record.FromDate:MM-dd}~{_selectedRangeVersion.Record.ToDate:MM-dd} · {_selectedRangeVersion.Record.ModelId} · {_selectedRangeVersion.Record.GeneratedAtUtc.ToLocalTime():MM-dd HH:mm}";

    public string CopyStatusMessage
    {
        get => _copyStatusMessage;
        private set
        {
            if (SetProperty(ref _copyStatusMessage, value))
            {
                OnPropertyChanged(nameof(HasCopyStatus));
            }
        }
    }

    public bool HasCopyStatus => !string.IsNullOrEmpty(CopyStatusMessage);

    /// <summary>Built-in presets; selecting one applies its default section toggles.</summary>
    public IReadOnlyList<ReportTemplateOption> TemplateOptions { get; } =
    [
        new(ReportTemplateKind.Daily, "日报"),
        new(ReportTemplateKind.Weekly, "周报"),
        new(ReportTemplateKind.Standup, "站会")
    ];

    /// <summary>三种输出对象只改变呈现层，不重写已存 Markdown。</summary>
    public IReadOnlyList<ReportAudienceOption> AudienceOptions { get; } =
    [
        new(ReportAudience.PersonalReview, "个人复盘"),
        new(ReportAudience.TeamUpdate, "团队同步"),
        new(ReportAudience.ClientProgress, "客户进展")
    ];

    public ReportAudienceOption SelectedAudience
    {
        get => _selectedAudience;
        set
        {
            if (value is null || !SetProperty(ref _selectedAudience, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsClientProgressAudience));
            RefreshPresentation();
            PersistAudience();
        }
    }

    public bool IsClientProgressAudience => SelectedAudience.Kind == ReportAudience.ClientProgress;

    public ReportTemplateOption SelectedTemplate
    {
        get => _selectedTemplate;
        set
        {
            if (value is null || !SetProperty(ref _selectedTemplate, value))
            {
                return;
            }

            ApplyTemplateDefaults(value.Kind);
            OnPropertyChanged(nameof(IsStandupTemplate));
            RefreshPresentation();
            PersistPresentation();
        }
    }

    public bool IsStandupTemplate => SelectedTemplate.Kind == ReportTemplateKind.Standup;

    public string TemplateStatusMessage
    {
        get => _templateStatusMessage;
        private set => SetProperty(ref _templateStatusMessage, value);
    }

    public bool IncludeSummary
    {
        get => _includeSummary;
        set => SetPresentationToggle(ref _includeSummary, value, nameof(IncludeSummary));
    }

    public bool IncludeTimeline
    {
        get => _includeTimeline;
        set => SetPresentationToggle(ref _includeTimeline, value, nameof(IncludeTimeline));
    }

    public bool IncludeStats
    {
        get => _includeStats;
        set => SetPresentationToggle(ref _includeStats, value, nameof(IncludeStats));
    }

    public bool IncludeStandup
    {
        get => _includeStandup;
        set => SetPresentationToggle(ref _includeStandup, value, nameof(IncludeStandup));
    }

    public bool HasCurrentMarkdown => IsRangeView ? HasRangeMarkdown : IsWeeklyView ? HasWeeklyMarkdown : HasMarkdown;

    public string WeeklyStatus
    {
        get => _weeklyStatus;
        private set => SetProperty(ref _weeklyStatus, value);
    }

    public string WeeklyMarkdown
    {
        get => _weeklyMarkdown;
        private set
        {
            if (SetProperty(ref _weeklyMarkdown, value))
            {
                OnPropertyChanged(nameof(HasWeeklyMarkdown));
                NotifyCopyCommand();
            }
        }
    }

    public bool HasWeeklyMarkdown => !string.IsNullOrEmpty(WeeklyMarkdown);

    public bool HasWeeklyReport => _selectedWeekly is not null;

    public string WeeklyVersionText => _selectedWeekly is null
        ? string.Empty
        : $"v{_selectedWeekly.Version} · {_selectedWeekly.WeekStart:MM-dd}~{_selectedWeekly.WeekEnd:MM-dd} · {_selectedWeekly.ModelId} · {_selectedWeekly.GeneratedAtUtc.ToLocalTime():MM-dd HH:mm}";

    /// <summary>自动周报：周几 + 时间，与自动日报共用同一个设置文件。</summary>
    /// <summary>自动日报设置块的展开状态：双向绑定到 Expander；保存或切换模式后收起。</summary>
    public bool IsDailyScheduleExpanded
    {
        get => _isDailyScheduleExpanded;
        set => SetProperty(ref _isDailyScheduleExpanded, value);
    }

    public bool IsWeeklyScheduleExpanded
    {
        get => _isWeeklyScheduleExpanded;
        set => SetProperty(ref _isWeeklyScheduleExpanded, value);
    }

    /// <summary>True when the auto-report schedule differs from what is persisted.</summary>
    public bool HasUnsavedChanges =>
        _scheduleSettings is not null &&
        (_savedScheduleTime != ScheduleTime ||
         _savedScheduleEnabled != ScheduleEnabled ||
         _savedWeeklyScheduleEnabled != WeeklyScheduleEnabled ||
         _savedWeeklyScheduleDay != WeeklyScheduleDay.Day ||
         _savedWeeklyScheduleTime != WeeklyScheduleTime);

    public bool WeeklyScheduleEnabled
    {
        get => _weeklyScheduleEnabled;
        set
        {
            if (SetProperty(ref _weeklyScheduleEnabled, value))
            {
                OnPropertyChanged(nameof(WeeklyScheduleSummary));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public WeekdayOption WeeklyScheduleDay
    {
        get => _weeklyScheduleDay;
        set
        {
            if (SetProperty(ref _weeklyScheduleDay, value))
            {
                OnPropertyChanged(nameof(WeeklyScheduleSummary));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public TimeSpan? WeeklyScheduleTime
    {
        get => _weeklyScheduleTime;
        set
        {
            if (SetProperty(ref _weeklyScheduleTime, value))
            {
                OnPropertyChanged(nameof(WeeklyScheduleSummary));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public string WeeklyScheduleStatus
    {
        get => _weeklyScheduleStatus;
        private set
        {
            if (SetProperty(ref _weeklyScheduleStatus, value))
            {
                OnPropertyChanged(nameof(WeeklyScheduleSummary));
            }
        }
    }

    public string WeeklyScheduleSummary => WeeklyScheduleEnabled
        ? $"已启用 · 每周{WeeklyScheduleDay.Label} {WeeklyScheduleTime?.ToString(@"hh\:mm", CultureInfo.InvariantCulture) ?? "--:--"}"
        : "已关闭";

    public IReadOnlyList<WeekdayOption> WeekdayOptions { get; } = WeekdayOption.All;

    public bool HasScheduleSettings => _scheduleSettings is not null;

    /// <summary>Local wall-clock time for the automatic same-day report.</summary>
    public TimeSpan? ScheduleTime
    {
        get => _scheduleTime;
        set
        {
            if (SetProperty(ref _scheduleTime, value))
            {
                OnPropertyChanged(nameof(ScheduleSummary));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public bool ScheduleEnabled
    {
        get => _scheduleEnabled;
        set
        {
            if (SetProperty(ref _scheduleEnabled, value))
            {
                OnPropertyChanged(nameof(ScheduleSummary));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public bool IsScheduleSaving
    {
        get => _isScheduleSaving;
        private set => SetProperty(ref _isScheduleSaving, value);
    }

    public string ScheduleStatusMessage
    {
        get => _scheduleStatusMessage;
        private set
        {
            if (SetProperty(ref _scheduleStatusMessage, value))
            {
                OnPropertyChanged(nameof(ScheduleSummary));
            }
        }
    }

    /// <summary>折叠状态下的摘要：一眼看出自动日报是否开启、几点执行。</summary>
    public string ScheduleSummary => ScheduleEnabled
        ? $"已启用 · 每天 {ScheduleTime?.ToString(@"hh\:mm", CultureInfo.InvariantCulture) ?? "--:--"}"
        : "已关闭";

    public DateTimeOffset? SelectedDate
    {
        get => _selectedDate;
        set
        {
            if (SetProperty(ref _selectedDate, value))
            {
                CloseDiff();
                _ = RefreshAsync();
                _ = RefreshWeeklyAsync();
            }
        }
    }

    public ReportVersionItem? SelectedVersion
    {
        get => _selectedVersion;
        set
        {
            if (SetProperty(ref _selectedVersion, value))
            {
                _dailyCanonicalMarkdown = value?.Report.Markdown ?? string.Empty;
                Markdown = RenderPresentation(_dailyCanonicalMarkdown);
                StandupText = value is null ? "尚无站会数据" : FormatStandup(value.Report.StatsJson);
                LoadReportEvidence(value?.Report);
                ReviewNote = value?.Report.ReviewNote ?? string.Empty;
                if (_isDiffVisible && value is not null)
                {
                    DiffRightVersion = value;
                }

                OnPropertyChanged(nameof(HasReport));
                OnPropertyChanged(nameof(VersionText));
                OnPropertyChanged(nameof(CanExport));
                NotifyReviewStateChanged();
            }
        }
    }

    public string ReviewNote
    {
        get => _reviewNote;
        set
        {
            if (SetProperty(ref _reviewNote, value))
            {
                OnPropertyChanged(nameof(HasReviewNote));
            }
        }
    }

    public bool HasReviewNote => !string.IsNullOrWhiteSpace(ReviewNote);

    public string ReviewStateText => SelectedVersion?.Report.ReviewState switch
    {
        ReportReviewState.Confirmed => "已确认",
        ReportReviewState.Draft => "草稿",
        _ => "未标记"
    };

    public bool IsConfirmed => SelectedVersion?.Report.ReviewState == ReportReviewState.Confirmed;

    public bool HasSelectedReport => SelectedVersion is not null;

    public bool CanConfirm => SelectedVersion is not null &&
                              SelectedVersion.Report.ReviewState != ReportReviewState.Confirmed &&
                              !IsReviewSaving;

    public bool CanReopen => SelectedVersion is not null &&
                             SelectedVersion.Report.ReviewState == ReportReviewState.Confirmed &&
                             !IsReviewSaving;

    public bool CanEditReviewNote => SelectedVersion is not null && !IsReviewSaving;

    public bool IsReviewSaving
    {
        get => _isReviewSaving;
        private set
        {
            if (SetProperty(ref _isReviewSaving, value))
            {
                NotifyReviewStateChanged();
            }
        }
    }

    public string ReviewStatusMessage
    {
        get => _reviewStatusMessage;
        private set
        {
            if (SetProperty(ref _reviewStatusMessage, value))
            {
                OnPropertyChanged(nameof(HasReviewStatus));
            }
        }
    }

    public bool HasReviewStatus => !string.IsNullOrEmpty(ReviewStatusMessage);

    public string Markdown
    {
        get => _markdown;
        private set
        {
            if (SetProperty(ref _markdown, value))
            {
                OnPropertyChanged(nameof(HasMarkdown));
                NotifyCopyCommand();
            }
        }
    }

    /// <summary>True when the body has text; the empty-state overlay keys off the body, not the selection.</summary>
    public bool HasMarkdown => !string.IsNullOrEmpty(Markdown);

    public string StandupText
    {
        get => _standupText;
        private set => SetProperty(ref _standupText, value);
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

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    /// <summary>True while the current daily/weekly report job is running, including scheduled jobs.</summary>
    public bool IsGenerating
    {
        get => _isGenerating;
        private set
        {
            if (SetProperty(ref _isGenerating, value))
            {
                OnPropertyChanged(nameof(ShowDailyStatus));
                OnPropertyChanged(nameof(ShowWeeklyStatus));
                OnPropertyChanged(nameof(ShowRangeStatus));
            }
        }
    }

    /// <summary>Real 0..100 stage progress reported by the scheduler; no simulated pulse.</summary>
    public double ProgressPulse
    {
        get => _progressPulseValue;
        private set => SetProperty(ref _progressPulseValue, value);
    }

    /// <summary>Raised on report completion/failure so the shell can refresh the failure badge.</summary>
    public event EventHandler? ReportJobsChanged;

    /// <summary>Raised when a claim evidence chip asks the shell to open the exact timeline event.</summary>
    public event EventHandler<EvidenceNavigationRequest>? EvidenceNavigationRequested;

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    public bool HasReport => SelectedVersion is not null;

    /// <summary>当前视图是否有可导出的版本；没有时「导出」应禁用而不是静默无响应。</summary>
    public bool CanExport => IsRangeView
        ? _selectedRangeVersion is not null
        : IsWeeklyView
            ? _selectedWeekly is not null
            : SelectedVersion is not null;

    /// <summary>Save-file dialog, wired by the shell after the window exists; null falls back to the export directory.</summary>
    public ISaveFilePicker? SaveFilePicker { get; set; }

    public string VersionText => SelectedVersion is null
        ? string.Empty
        : $"v{SelectedVersion.Report.Version} · {SelectedVersion.Report.ModelId} · {SelectedVersion.Report.GeneratedAtUtc.ToLocalTime():MM-dd HH:mm}";

    public async Task InitializeAsync()
    {
        LoadScheduleSettings();
        LoadWeeklyScheduleSettings();
        await RefreshAsync();
        await RefreshWeeklyAsync();
    }

    /// <summary>Restores the persisted auto-report schedule, dropping unsaved edits.</summary>
    public void DiscardChanges()
    {
        LoadScheduleSettings();
        LoadWeeklyScheduleSettings();
        ScheduleStatusMessage = string.Empty;
        WeeklyScheduleStatus = string.Empty;
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    private void LoadScheduleSettings()
    {
        if (_scheduleSettings is null)
        {
            return;
        }

        try
        {
            var settings = _scheduleSettings.Get();
            ScheduleTime = settings.DailyLocalTime.ToTimeSpan();
            ScheduleEnabled = settings.Enabled;
            _savedScheduleTime = ScheduleTime;
            _savedScheduleEnabled = ScheduleEnabled;
            OnPropertyChanged(nameof(HasUnsavedChanges));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ScheduleStatusMessage = "读取自动日报设置失败。";
        }
    }

    private async Task SaveScheduleAsync()
    {
        if (_scheduleSettings is null || IsScheduleSaving)
        {
            return;
        }

        if (ScheduleTime is null)
        {
            ScheduleStatusMessage = "请选择自动检查时间。";
            return;
        }

        IsScheduleSaving = true;
        try
        {
            var time = TimeOnly.FromTimeSpan(ScheduleTime.Value);
            await _scheduleSettings.SaveAsync(time, ScheduleEnabled);
            _savedScheduleTime = ScheduleTime;
            _savedScheduleEnabled = ScheduleEnabled;
            OnPropertyChanged(nameof(HasUnsavedChanges));
            ScheduleStatusMessage = "已保存";
            IsDailyScheduleExpanded = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            ScheduleStatusMessage = "保存自动日报设置失败，请检查数据目录权限。";
        }
        finally
        {
            IsScheduleSaving = false;
        }
    }

    /// <summary>切换 日报/周报 时两块都收起，避免下次进入时仍是展开态。</summary>
    private void CollapseScheduleEditors()
    {
        IsDailyScheduleExpanded = false;
        IsWeeklyScheduleExpanded = false;
    }

    private async Task RefreshAsync()
    {
        if (IsBusy || SelectedDate is null)
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        try
        {
            var date = DateOnly.FromDateTime(SelectedDate.Value.Date);
            await LoadVersionsAsync(date);
            StatusMessage = Versions.Count == 0
                ? $"{date:yyyy-MM-dd} 还没有日报"
                : $"已加载 {Versions.Count} 个日报版本";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Desktop.ReportsViewModel.Refresh",
                ex);
            ErrorMessage = "读取日报失败，请检查加密数据库状态。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadVersionsAsync(DateOnly date)
    {
        var versions = await _reports.ListVersionsAsync(date);
        Versions.Clear();
        foreach (var report in versions)
        {
            Versions.Add(new ReportVersionItem(report));
        }

        SelectedVersion = Versions.FirstOrDefault();
    }

    private async Task GenerateAsync(bool forceOverwrite)
    {
        if (IsBusy || SelectedDate is null)
        {
            return;
        }

        IsBusy = true;
        IsGenerating = true;
        ProgressPulse = 0;
        ErrorMessage = string.Empty;
        StatusMessage = forceOverwrite ? "正在强制重新生成日报…" : "正在生成日报…";
        try
        {
            var date = DateOnly.FromDateTime(SelectedDate.Value.Date);
            var report = await _reports.RequestAndWaitAsync(date, forceOverwrite);
            if (report is not null)
            {
                await LoadVersionsAsync(date);
                SelectedVersion = Versions.FirstOrDefault(item => item.Report.Id == report.Id) ?? Versions.FirstOrDefault();
                StatusMessage = $"日报 v{report.Version} 已生成";
            }
            else
            {
                StatusMessage = "任务已排队，稍后刷新查看结果";
            }
        }
        catch (TimeoutException)
        {
            ErrorMessage = "日报任务仍在运行，请稍后刷新。";
        }
        catch (Exception ex)
        {
            // Show the underlying reason (model endpoint, structured-output rejection, policy, ...).
            ErrorMessage = $"日报生成失败：{ex.Message}（原始活动数据未被修改）";
        }
        finally
        {
            IsBusy = false;
            IsGenerating = false;
        }
    }

    private async Task ExportAsync()
    {
        if (SelectedVersion is null || IsBusy)
        {
            return;
        }

        try
        {
            var exportMarkdown = string.IsNullOrWhiteSpace(Markdown)
                ? SelectedVersion.Report.Markdown
                : Markdown;
            var audience = SelectedAudience.Kind;
            // The review note is internal. It must not ride along on a team/client export.
            if (SelectedVersion.Report.ReviewState == ReportReviewState.Confirmed &&
                audience == ReportAudience.PersonalReview)
            {
                var confirmedAt = SelectedVersion.Report.ConfirmedAtUtc?
                                      .ToLocalTime()
                                      .ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
                                  ?? "未知时间";
                var note = string.IsNullOrWhiteSpace(SelectedVersion.Report.ReviewNote)
                    ? string.Empty
                    : $" · 备注：{SelectedVersion.Report.ReviewNote}";
                exportMarkdown = exportMarkdown.TrimEnd() +
                                 $"\n\n---\n\n**审阅状态**：已确认 · {confirmedAt}{note}\n";
            }

            var report = SelectedVersion.Report with
            {
                Markdown = exportMarkdown,
                StatsJson = audience == ReportAudience.PersonalReview
                    ? SelectedVersion.Report.StatsJson
                    : SanitizeStatsForAudience(SelectedVersion.Report.StatsJson)
            };
            string path;
            string successMessage;
            if (SaveFilePicker is not null)
            {
                var types = new List<SaveFileType>
                {
                    new("Markdown", "md"),
                    new("SVG 图表", "svg"),
                    new("PNG 图片", "png"),
                    new("PDF 文档", "pdf"),
                    new("JSON", "json")
                };
                var picked = await SaveFilePicker.PickSaveFileAsync(
                    $"AiAssistant-日报-{report.LocalDate:yyyyMMdd}-v{report.Version}.md",
                    types);
                if (picked is null)
                {
                    return;
                }

                path = await _reports.ExportSingleAsync(
                    report,
                    ReportExportFormatExtensions.FromExtension(picked.Extension),
                    picked.Path);
                successMessage = $"已导出：{path}";
            }
            else
            {
                var export = await _reports.ExportAsync(report, _exportDirectory);
                path = export.MarkdownPath;
                successMessage = export.PngPath is null
                    ? $"已导出日报（Markdown / SVG / JSON）：{path}"
                    : $"已导出日报（Markdown / SVG / PNG / PDF / JSON）：{path}";
            }

            StatusMessage = successMessage;
            ErrorMessage = string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ErrorMessage = "导出失败，请检查目标目录权限。";
        }
    }

    /// <summary>
    /// 周报以"选中日期所在周"为锚点：和日报共用同一个日期选择器，避免再引入一个日期输入。
    /// force=false 时若本周已有版本则直接复用，与日报"生成 / 强制重生成"的语义一致。
    /// </summary>
    /// <summary>
    /// Audience exports keep the report body but drop internal evidence links and raw app names
    /// from the JSON sidecar. Unknown/unparseable stats fail closed to an empty object.
    /// </summary>
    private static string SanitizeStatsForAudience(string statsJson)
    {
        if (string.IsNullOrWhiteSpace(statsJson))
        {
            return "{}";
        }

        try
        {
            using var document = JsonDocument.Parse(statsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return "{}";
            }

            var filtered = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.NameEquals("Evidence") ||
                    property.NameEquals("Citations") ||
                    property.NameEquals("AppCounts"))
                {
                    continue;
                }

                filtered[property.Name] = property.Value.Clone();
            }

            return JsonSerializer.Serialize(filtered);
        }
        catch (JsonException ex)
        {
            SuppressedExceptionLog.Trace("Desktop.ReportsViewModel.SanitizeStatsForAudience", ex);
            return "{}";
        }
    }

    private async Task GenerateWeeklyAsync(bool force)
    {
        if (_weekly is null || IsBusy || SelectedDate is null)
        {
            return;
        }

        IsBusy = true;
        IsGenerating = true;
        ProgressPulse = 0;
        ErrorMessage = string.Empty;
        WeeklyStatus = force ? "正在强制重新生成周报…" : "正在生成周报…";
        try
        {
            var anchor = DateOnly.FromDateTime(SelectedDate.Value.Date);
            var before = WeeklyVersions.Count;
            var report = await _weekly.GenerateAsync(anchor, force, ReportTriggerSource.Manual, CancellationToken.None);
            await RefreshWeeklyAsync();
            SelectedWeeklyVersion = WeeklyVersions.FirstOrDefault(item => item.Report.Id == report.Id)
                ?? WeeklyVersions.FirstOrDefault();
            WeeklyStatus = WeeklyVersions.Count == before && !force
                ? $"本周已有周报 v{report.Version}，未重新生成"
                : $"周报 v{report.Version} 已生成";
            IsWeeklyView = true;
        }
        catch (Exception ex)
        {
            WeeklyStatus = "周报生成失败";
            ErrorMessage = $"周报生成失败：{ex.Message}（原始活动数据未被修改）";
        }
        finally
        {
            IsBusy = false;
            IsGenerating = false;
        }
    }

    private async Task RefreshWeeklyAsync()
    {
        if (_weekly is null || SelectedDate is null)
        {
            return;
        }

        try
        {
            var versions = await _weekly.ListVersionsAsync(
                DateOnly.FromDateTime(SelectedDate.Value.Date),
                CancellationToken.None);
            var previous = SelectedWeeklyVersion?.Report.Id;
            WeeklyVersions.Clear();
            foreach (var report in versions)
            {
                WeeklyVersions.Add(new WeeklyVersionItem(report));
            }

            SelectedWeeklyVersion = WeeklyVersions.FirstOrDefault(item => item.Report.Id == previous)
                ?? WeeklyVersions.FirstOrDefault();
            WeeklyStatus = WeeklyVersions.Count == 0
                ? "本周还没有周报"
                : $"本周 {WeeklyVersions.Count} 个周报版本";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Desktop.ReportsViewModel.RefreshWeekly",
                ex);
            ErrorMessage = "读取周报失败，请检查加密数据库状态。";
        }
    }

    private async Task ExportWeeklyAsync()
    {
        if (_range is null || _selectedWeekly is null || IsBusy)
        {
            return;
        }

        var report = WeeklyReportUseCase.ToRangeReport(_selectedWeekly);
        if (report is null)
        {
            ErrorMessage = "周报内容无法解析，无法导出。";
            return;
        }

        report = report with
        {
            Markdown = string.IsNullOrWhiteSpace(WeeklyMarkdown) ? report.Markdown : WeeklyMarkdown
        };

        try
        {
            string path;
            string successMessage;
            if (SaveFilePicker is not null)
            {
                var types = new List<SaveFileType>
                {
                    new("Markdown", "md"),
                    new("SVG 图表", "svg"),
                    new("PNG 图片", "png"),
                    new("PDF 文档", "pdf"),
                    new("JSON", "json")
                };
                var picked = await SaveFilePicker.PickSaveFileAsync(
                    $"AiAssistant-周报-{report.FromDate:yyyyMMdd}-{report.ToDate:yyyyMMdd}.md",
                    types);
                if (picked is null)
                {
                    return;
                }

                path = await _range.ExportSingleAsync(
                    report,
                    ReportExportFormatExtensions.FromExtension(picked.Extension),
                    picked.Path,
                    CancellationToken.None);
                successMessage = $"已导出周报：{path}";
            }
            else
            {
                var export = await _range.ExportAsync(report, _exportDirectory, CancellationToken.None);
                path = export.MarkdownPath;
                successMessage = export.PngPath is null
                    ? $"已导出周报（Markdown / SVG / JSON）：{path}"
                    : $"已导出周报（Markdown / SVG / PNG / PDF / JSON）：{path}";
            }

            WeeklyStatus = successMessage;
            ErrorMessage = string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ErrorMessage = "周报导出失败，请检查目标目录权限。";
        }
    }

    private void SetPresentationToggle(ref bool field, bool value, string propertyName)
    {
        if (field == value)
        {
            return;
        }

        field = value;
        OnPropertyChanged(propertyName);
        if (_suppressPresentationUpdates)
        {
            return;
        }

        RefreshPresentation();
        PersistPresentation();
    }

    private void ApplyTemplateDefaults(ReportTemplateKind template)
    {
        _suppressPresentationUpdates = true;
        try
        {
            var (summary, timeline, stats, standup) = template switch
            {
                ReportTemplateKind.Weekly => (true, true, true, false),
                ReportTemplateKind.Standup => (false, false, false, true),
                _ => (true, true, true, true)
            };
            IncludeSummary = summary;
            IncludeTimeline = timeline;
            IncludeStats = stats;
            IncludeStandup = standup;
        }
        finally
        {
            _suppressPresentationUpdates = false;
        }
    }

    private void RefreshPresentation()
    {
        Markdown = RenderPresentation(_dailyCanonicalMarkdown);
        WeeklyMarkdown = RenderPresentation(_weeklyCanonicalMarkdown, _weeklyStats);
        RangeMarkdown = RenderPresentation(_rangeCanonicalMarkdown, _rangeStats);
        NotifyCopyCommand();
    }

    private string RenderPresentation(
        string markdown,
        IReadOnlyList<DailyActivityStat>? dailyStats = null) =>
        ReportPresentationRenderer.Render(
            markdown,
            SelectedTemplate.Kind,
            IncludeSummary,
            IncludeTimeline,
            IncludeStats,
            IncludeStandup,
            dailyStats,
            SelectedAudience.Kind);

    private static string FormatCategoryOverrides(IReadOnlyDictionary<string, string>? overrides)
    {
        if (overrides is null || overrides.Count == 0)
        {
            return string.Empty;
        }

        return string.Join(
            '\n',
            overrides
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => ActivityCategoryText.TryParse(pair.Value, out var category)
                    ? $"{pair.Key}={ActivityCategoryText.Label(category)}"
                    : $"{pair.Key}={pair.Value}"));
    }

    private async Task SaveCategoryOverridesAsync()
    {
        if (_preferences is null)
        {
            CategoryOverridesStatusMessage = "当前环境不支持修改分类覆盖。";
            return;
        }

        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var invalid = 0;
        foreach (var rawLine in CategoryOverridesText.Replace('＝', '=').Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var separator = line.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0 || separator == line.Length - 1)
            {
                invalid++;
                continue;
            }

            var appName = line[..separator].Trim();
            if (appName.Length == 0 ||
                !ActivityCategoryText.TryParse(line[(separator + 1)..], out var category))
            {
                invalid++;
                continue;
            }

            overrides[appName] = ActivityCategoryText.ToStorageValue(category);
        }

        try
        {
            await _preferences.SetAppCategoryOverridesAsync(overrides, CancellationToken.None);
            CategoryOverridesText = FormatCategoryOverrides(overrides);
            CategoryOverridesStatusMessage = invalid == 0
                ? $"已保存 {overrides.Count} 条应用分类覆盖；新报告生效。"
                : $"已保存 {overrides.Count} 条，忽略 {invalid} 行格式错误。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            CategoryOverridesStatusMessage = "分类覆盖保存失败，请检查本地存储权限。";
        }
    }

    private void NotifyReviewStateChanged()
    {
        OnPropertyChanged(nameof(ReviewStateText));
        OnPropertyChanged(nameof(IsConfirmed));
        OnPropertyChanged(nameof(HasSelectedReport));
        OnPropertyChanged(nameof(CanConfirm));
        OnPropertyChanged(nameof(CanReopen));
        OnPropertyChanged(nameof(CanEditReviewNote));
        ConfirmReportCommand.NotifyCanExecuteChanged();
        ReopenReportCommand.NotifyCanExecuteChanged();
        SaveReviewNoteCommand.NotifyCanExecuteChanged();
    }

    private async Task ConfirmReportAsync()
    {
        if (SelectedVersion is null || IsReviewSaving)
        {
            return;
        }

        var reportId = SelectedVersion.Report.Id;
        IsReviewSaving = true;
        ReviewStatusMessage = "正在确认…";
        try
        {
            if (!await _reports.ConfirmAsync(reportId, ReviewNote, CancellationToken.None))
            {
                ReviewStatusMessage = "确认未保存：该版本可能已被清理，请刷新后重试。";
                return;
            }

            await ReloadVersionsAndSelectAsync(reportId);
            ReviewStatusMessage = "已确认定稿；后续生成的新版本仍从草稿开始。";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            ReviewStatusMessage = "确认失败，请检查本地存储权限。";
        }
        finally
        {
            IsReviewSaving = false;
        }
    }

    private async Task ReopenReportAsync()
    {
        if (SelectedVersion is null || IsReviewSaving)
        {
            return;
        }

        var reportId = SelectedVersion.Report.Id;
        IsReviewSaving = true;
        ReviewStatusMessage = "正在退回草稿…";
        try
        {
            if (!await _reports.ReopenAsync(reportId, ReviewNote, CancellationToken.None))
            {
                ReviewStatusMessage = "退回未保存：该版本可能已被清理，请刷新后重试。";
                return;
            }

            await ReloadVersionsAndSelectAsync(reportId);
            ReviewStatusMessage = "已退回草稿；原始正文与证据保持不变。";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            ReviewStatusMessage = "退回失败，请检查本地存储权限。";
        }
        finally
        {
            IsReviewSaving = false;
        }
    }

    private async Task SaveReviewNoteAsync()
    {
        if (SelectedVersion is null || IsReviewSaving)
        {
            return;
        }

        var reportId = SelectedVersion.Report.Id;
        IsReviewSaving = true;
        ReviewStatusMessage = "正在保存备注…";
        try
        {
            if (!await _reports.SetReviewNoteAsync(reportId, ReviewNote, CancellationToken.None))
            {
                ReviewStatusMessage = "备注未保存：该版本可能已被清理，请刷新后重试。";
                return;
            }

            await ReloadVersionsAndSelectAsync(reportId);
            ReviewStatusMessage = "人工备注已保存。";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            ReviewStatusMessage = "备注保存失败，请检查本地存储权限。";
        }
        finally
        {
            IsReviewSaving = false;
        }
    }

    private async Task ReloadVersionsAndSelectAsync(string reportId)
    {
        if (SelectedDate is null)
        {
            return;
        }

        var date = DateOnly.FromDateTime(SelectedDate.Value.Date);
        await LoadVersionsAsync(date);
        SelectedVersion = Versions.FirstOrDefault(item => item.Report.Id == reportId) ?? Versions.FirstOrDefault();
    }

    private void PersistAudience()
    {
        if (_preferences is null)
        {
            return;
        }

        _ = PersistAudienceAsync();
    }

    private async Task PersistAudienceAsync()
    {
        try
        {
            await _preferences!.SetReportAudienceAsync(SelectedAudience.Kind, CancellationToken.None);
            TemplateStatusMessage = "输出对象已保存";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            TemplateStatusMessage = "输出对象保存失败；本次运行仍会生效。";
        }
    }

    private void PersistPresentation()
    {
        if (_preferences is null)
        {
            return;
        }

        _ = PersistPresentationAsync();
    }

    private async Task PersistPresentationAsync()
    {
        try
        {
            await _preferences!.SetReportPresentationAsync(
                SelectedTemplate.Kind,
                IncludeSummary,
                IncludeTimeline,
                IncludeStats,
                IncludeStandup);
            TemplateStatusMessage = "模板设置已保存";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            TemplateStatusMessage = "模板设置保存失败；本次运行仍会生效。";
        }
    }

    private void NotifyCopyCommand()
    {
        CopyMarkdownCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasCurrentMarkdown));
    }

    private async Task CopyMarkdownAsync()
    {
        var markdown = IsRangeView ? RangeMarkdown : IsWeeklyView ? WeeklyMarkdown : Markdown;
        if (string.IsNullOrWhiteSpace(markdown))
        {
            CopyStatusMessage = "当前视图还没有可复制的正文。";
            return;
        }

        if (ClipboardWriter is null)
        {
            CopyStatusMessage = "当前环境不支持剪贴板，请使用「导出…」。";
            return;
        }

        try
        {
            await ClipboardWriter(markdown);
            CopyStatusMessage = $"已复制 Markdown（{markdown.Length} 字符）。";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            CopyStatusMessage = "复制失败，请使用「导出…」。";
        }
    }

    private void SetRangeDays(int days)
    {
        var today = _clock.LocalNow.Date;
        RangeFromDate = new DateTimeOffset(today.AddDays(-(Math.Max(1, days) - 1)));
        RangeToDate = new DateTimeOffset(today);
    }

    private (DateOnly From, DateOnly To) NormalizeRange()
    {
        var today = _clock.LocalNow;
        var from = DateOnly.FromDateTime((RangeFromDate ?? today).Date);
        var to = DateOnly.FromDateTime((RangeToDate ?? today).Date);
        if (to < from)
        {
            (from, to) = (to, from);
            RangeFromDate = new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue));
            RangeToDate = new DateTimeOffset(to.ToDateTime(TimeOnly.MinValue));
        }

        return (from, to);
    }

    private async Task GenerateRangeAsync()
    {
        if (_range is null || !_range.HasHistory || IsBusy)
        {
            ErrorMessage = "区间报告历史未配置，无法生成。";
            return;
        }

        var (from, to) = NormalizeRange();
        if (to.DayNumber - from.DayNumber + 1 > 366)
        {
            ErrorMessage = "区间报告最多支持 366 天，请缩小范围。";
            return;
        }

        IsBusy = true;
        IsGenerating = true;
        ProgressPulse = 0;
        ErrorMessage = string.Empty;
        RangeStatus = "正在生成区间报告…";
        try
        {
            var record = await _range.GenerateAndStoreAsync(
                from,
                to,
                ReportTriggerSource.Manual,
                CancellationToken.None);
            await RefreshRangeAsync();
            SelectedRangeVersion = RangeVersions.FirstOrDefault(item => item.Record.Id == record.Id)
                ?? RangeVersions.FirstOrDefault();
            RangeStatus = $"区间报告 v{record.Version} 已生成";
            IsRangeView = true;
        }
        catch (Exception ex)
        {
            RangeStatus = "区间报告生成失败";
            ErrorMessage = $"区间报告生成失败：{ex.Message}（原始活动数据未被修改）";
        }
        finally
        {
            IsBusy = false;
            IsGenerating = false;
        }
    }

    private async Task RefreshRangeAsync()
    {
        if (_range is null || !_range.HasHistory)
        {
            return;
        }

        var (from, to) = NormalizeRange();
        try
        {
            var versions = await _range.ListVersionsAsync(from, to, CancellationToken.None);
            var previous = SelectedRangeVersion?.Record.Id;
            RangeVersions.Clear();
            foreach (var record in versions)
            {
                RangeVersions.Add(new RangeReportVersionItem(record));
            }

            SelectedRangeVersion = RangeVersions.FirstOrDefault(item => item.Record.Id == previous)
                ?? RangeVersions.FirstOrDefault();
            RangeStatus = RangeVersions.Count == 0
                ? "该区间还没有报告"
                : $"该区间 {RangeVersions.Count} 个报告版本";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            ErrorMessage = "读取区间报告失败，请检查加密数据库状态。";
        }
    }

    private async Task ExportRangeAsync()
    {
        if (_range is null || _selectedRangeVersion is null || IsBusy)
        {
            return;
        }

        var report = RangeReportUseCase.ToRangeReport(_selectedRangeVersion.Record);
        if (report is null)
        {
            ErrorMessage = "区间报告内容无法解析，无法导出。";
            return;
        }

        var exportReport = report with
        {
            Markdown = string.IsNullOrWhiteSpace(RangeMarkdown) ? report.Markdown : RangeMarkdown
        };

        try
        {
            string path;
            string successMessage;
            if (SaveFilePicker is not null)
            {
                var types = new List<SaveFileType>
                {
                    new("Markdown", "md"),
                    new("SVG 图表", "svg"),
                    new("PNG 图片", "png"),
                    new("PDF 文档", "pdf"),
                    new("JSON", "json")
                };
                var picked = await SaveFilePicker.PickSaveFileAsync(
                    $"AiAssistant-区间报告-{exportReport.FromDate:yyyyMMdd}-{exportReport.ToDate:yyyyMMdd}.md",
                    types);
                if (picked is null)
                {
                    return;
                }

                path = await _range.ExportSingleAsync(
                    exportReport,
                    ReportExportFormatExtensions.FromExtension(picked.Extension),
                    picked.Path,
                    CancellationToken.None);
                successMessage = $"已导出区间报告：{path}";
            }
            else
            {
                var export = await _range.ExportAsync(exportReport, _exportDirectory, CancellationToken.None);
                path = export.MarkdownPath;
                successMessage = export.PngPath is null
                    ? $"已导出区间报告（Markdown / SVG / JSON）：{path}"
                    : $"已导出区间报告（Markdown / SVG / PNG / PDF / JSON）：{path}";
            }

            RangeStatus = successMessage;
            ErrorMessage = string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ErrorMessage = "区间报告导出失败，请检查目标目录权限。";
        }
    }

    private void LoadWeeklyScheduleSettings()
    {
        if (_scheduleSettings is null)
        {
            return;
        }

        try
        {
            var settings = _scheduleSettings.Get();
            WeeklyScheduleEnabled = settings.WeeklyEnabled;
            WeeklyScheduleDay = WeekdayOption.From(settings.WeeklyDay);
            WeeklyScheduleTime = settings.WeeklyLocalTime.ToTimeSpan();
            _savedWeeklyScheduleEnabled = WeeklyScheduleEnabled;
            _savedWeeklyScheduleDay = WeeklyScheduleDay.Day;
            _savedWeeklyScheduleTime = WeeklyScheduleTime;
            OnPropertyChanged(nameof(HasUnsavedChanges));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            WeeklyScheduleStatus = "读取自动周报设置失败。";
        }
    }

    private async Task SaveWeeklyScheduleAsync()
    {
        if (_scheduleSettings is null || IsScheduleSaving)
        {
            return;
        }

        if (WeeklyScheduleTime is null)
        {
            WeeklyScheduleStatus = "请选择自动周报时间。";
            return;
        }

        IsScheduleSaving = true;
        try
        {
            var time = TimeOnly.FromTimeSpan(WeeklyScheduleTime.Value);
            await _scheduleSettings.SaveWeeklyAsync(WeeklyScheduleEnabled, WeeklyScheduleDay.Day, time);
            _savedWeeklyScheduleEnabled = WeeklyScheduleEnabled;
            _savedWeeklyScheduleDay = WeeklyScheduleDay.Day;
            _savedWeeklyScheduleTime = WeeklyScheduleTime;
            OnPropertyChanged(nameof(HasUnsavedChanges));
            WeeklyScheduleStatus = "已保存";
            IsWeeklyScheduleExpanded = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            WeeklyScheduleStatus = "保存自动周报设置失败，请检查数据目录权限。";
        }
        finally
        {
            IsScheduleSaving = false;
        }
    }

    private void PopulateWeeklyRhythm(RangeReport payload)
    {
        var hourly = payload.HourlyActivity ?? [];
        var max = hourly.Count == 0 ? 0 : hourly.Max(item => item.EventCount);
        var buckets = new Dictionary<(DayOfWeek Weekday, int Hour), HourlyActivityStat>();
        foreach (var item in hourly)
        {
            // Defensive: old or hand-edited payloads may repeat a bucket; the last row wins.
            buckets[(item.Weekday, item.Hour)] = item;
        }
        foreach (var (day, label) in WeekdayOrder)
        {
            var cells = new List<HeatmapCellItem>(24);
            for (var hour = 0; hour < 24; hour++)
            {
                var stat = buckets.GetValueOrDefault((day, hour));
                var count = stat?.EventCount ?? 0;
                var intensity = count == 0 || max == 0
                    ? 0
                    : Math.Clamp(0.18 + (0.82 * count / max), 0, 1);
                cells.Add(new HeatmapCellItem(
                    label,
                    hour,
                    count,
                    intensity,
                    stat?.EvidenceDate,
                    NavigateToHeatmap));
            }

            WeeklyHeatmapRows.Add(new HeatmapRowItem(day, label, cells));
        }

        var transitions = payload.AppTransitions ?? [];
        // The transition list is capped for payload size; use the true switch count for the
        // summary and percentage denominator when the payload carries it.
        var total = payload.ContextSwitchCount > 0
            ? payload.ContextSwitchCount
            : transitions.Sum(item => item.Count);
        foreach (var item in transitions.Take(5))
        {
            WeeklyTransitions.Add(new AppTransitionItem(
                item.FromApp,
                item.ToApp,
                item.Count,
                total,
                item.EvidenceDate,
                NavigateToTransition));
        }

        _weeklyRhythmSummary = BuildWeeklyRhythmSummary(hourly, total);
    }

    private static string BuildWeeklyRhythmSummary(
        IReadOnlyList<HourlyActivityStat> hourly,
        int totalTransitions)
    {
        var peak = hourly
            .OrderByDescending(item => item.EventCount)
            .ThenBy(item => item.Weekday)
            .ThenBy(item => item.Hour)
            .FirstOrDefault();
        var peakText = peak is null
            ? "本周没有足够的活动数据"
            : $"最活跃时段 {WeekdayLabel(peak.Weekday)} {peak.Hour:00}:00（{peak.EventCount} 条）";
        return totalTransitions == 0
            ? $"{peakText}。"
            : $"{peakText} · 应用切换 {totalTransitions} 次。";
    }

    private static string WeekdayLabel(DayOfWeek day) =>
        WeekdayOrder.First(item => item.Day == day).Label;

    private void NavigateToHeatmap(HeatmapCellItem cell)
    {
        if (cell.EvidenceDate is { } date)
        {
            InsightNavigationRequested?.Invoke(this, new InsightTimelineRequest(date, null, null));
        }
    }

    private void NavigateToTransition(AppTransitionItem item)
    {
        if (item.EvidenceDate is { } date)
        {
            InsightNavigationRequested?.Invoke(this, new InsightTimelineRequest(date, item.ToApp, null));
        }
    }

    private void ToggleDiff()
    {
        if (_isDiffVisible)
        {
            CloseDiff();
            return;
        }

        if (!CanCompareVersions)
        {
            return;
        }

        SelectDefaultDiffVersions();
        SetDiffVisible(true);
        RefreshDiff();
    }

    private void CloseDiff()
    {
        SetDiffVisible(false);
        DiffLines.Clear();
        _diffSummary = "选择两个版本查看差异";
        OnPropertyChanged(nameof(DiffSummary));
    }

    private void SelectDefaultDiffVersions()
    {
        var right = SelectedVersion ?? Versions.FirstOrDefault();
        var left = right is null
            ? Versions.Skip(1).FirstOrDefault()
            : Versions.FirstOrDefault(item => item.Report.Version < right.Report.Version)
              ?? Versions.FirstOrDefault(item => !ReferenceEquals(item, right));

        _diffRightVersion = right;
        _diffLeftVersion = left;
        OnPropertyChanged(nameof(DiffRightVersion));
        OnPropertyChanged(nameof(DiffLeftVersion));
    }

    private void SetDiffVisible(bool value)
    {
        if (_isDiffVisible == value)
        {
            return;
        }

        _isDiffVisible = value;
        OnPropertyChanged(nameof(IsDiffVisible));
        OnPropertyChanged(nameof(DiffButtonText));
    }

    private void RefreshDiff()
    {
        DiffLines.Clear();
        if (!_isDiffVisible || _diffLeftVersion is null || _diffRightVersion is null)
        {
            _diffSummary = "选择两个版本查看差异";
            OnPropertyChanged(nameof(DiffSummary));
            return;
        }

        var lines = MarkdownDiff.Compute(
            _diffLeftVersion.Report.Markdown,
            _diffRightVersion.Report.Markdown);
        foreach (var line in lines)
        {
            DiffLines.Add(new DiffLineItem(line.Kind, line.Text));
        }

        var added = lines.Count(line => line.Kind == DiffLineKind.Added);
        var removed = lines.Count(line => line.Kind == DiffLineKind.Removed);
        _diffSummary = added == 0 && removed == 0
            ? $"v{_diffLeftVersion.Report.Version} 与 v{_diffRightVersion.Report.Version} 正文一致。"
            : $"v{_diffLeftVersion.Report.Version} → v{_diffRightVersion.Report.Version} · +{added} 行 · −{removed} 行";
        OnPropertyChanged(nameof(DiffSummary));
    }

    /// <summary>
    /// Parses the evidence catalog and claim citations written by the report runner. Old versions
    /// have no such fields; they simply show an explanatory summary instead of stale rows.
    /// </summary>
    private void LoadReportEvidence(DailyReport? report)
    {
        ReportClaims.Clear();
        _reportEvidenceSummary = string.Empty;
        if (report is null)
        {
            OnPropertyChanged(nameof(ReportEvidenceSummary));
            OnPropertyChanged(nameof(HasReportClaims));
            return;
        }

        var isExtractive = string.Equals(report.ModelId, "extractive", StringComparison.OrdinalIgnoreCase);
        try
        {
            using var document = JsonDocument.Parse(report.StatsJson);
            var root = document.RootElement;
            var links = new Dictionary<int, ReportEvidenceLinkItem>();
            if (TryGetProperty(root, "Evidence", out var evidence) &&
                evidence.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in evidence.EnumerateArray())
                {
                    var number = ReadJsonInt32(item, "Number");
                    var eventId = ReadJsonString(item, "EventId");
                    if (number <= 0 || eventId.Length == 0)
                    {
                        continue;
                    }

                    links[number] = new ReportEvidenceLinkItem(
                        number,
                        eventId,
                        ReadJsonString(item, "LocalDate"),
                        ReadJsonString(item, "LocalTime"),
                        ReadJsonString(item, "AppName"),
                        ReadJsonString(item, "Title"),
                        NavigateToReportEvidence);
                }
            }

            var cited = 0;
            var uncited = 0;
            if (TryGetProperty(root, "Citations", out var citations) &&
                citations.ValueKind == JsonValueKind.Array)
            {
                foreach (var claim in citations.EnumerateArray())
                {
                    var text = ReadJsonString(claim, "Claim");
                    if (text.Length == 0)
                    {
                        continue;
                    }

                    var claimLinks = new List<ReportEvidenceLinkItem>();
                    if (TryGetProperty(claim, "EvidenceNumbers", out var numbers) &&
                        numbers.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var numberElement in numbers.EnumerateArray())
                        {
                            if (numberElement.TryGetInt32(out var number) &&
                                links.TryGetValue(number, out var link) &&
                                !claimLinks.Contains(link))
                            {
                                claimLinks.Add(link);
                            }
                        }
                    }

                    if (claimLinks.Count > 0)
                    {
                        cited++;
                    }
                    else
                    {
                        uncited++;
                    }

                    ReportClaims.Add(new ReportClaimItem(
                        DescribeEvidenceSection(ReadJsonString(claim, "Section")),
                        text,
                        claimLinks,
                        showUncitedWarning: !isExtractive));
                }
            }

            _reportEvidenceSummary = ReportClaims.Count == 0
                ? "该版本没有证据回链信息。"
                : isExtractive
                    ? "统计模式：本版本未调用模型，结论来自确定性统计。"
                    : uncited == 0
                        ? $"{cited} 条结论已回链到时间线证据。"
                        : $"{cited} 条结论已回链 · {uncited} 条未引用证据。";
        }
        catch (JsonException)
        {
            _reportEvidenceSummary = "证据数据格式不可用。";
        }

        OnPropertyChanged(nameof(ReportEvidenceSummary));
        OnPropertyChanged(nameof(HasReportClaims));
    }

    private void NavigateToReportEvidence(ReportEvidenceLinkItem item)
    {
        if (DateOnly.TryParseExact(
                item.LocalDate,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date))
        {
            EvidenceNavigationRequested?.Invoke(this, new EvidenceNavigationRequest(date, item.EventId));
        }
    }

    private static string DescribeEvidenceSection(string section) => section switch
    {
        "overview" => "概览",
        "highlights" => "关键成果",
        "projects" => "项目进展",
        "actions" => "行动项",
        _ => "结论"
    };

    private static string ReadJsonString(JsonElement element, string property) =>
        TryGetProperty(element, property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static int ReadJsonInt32(JsonElement element, string property) =>
        TryGetProperty(element, property, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var result)
            ? result
            : 0;

    /// <summary>
    /// Reads the standup block out of the persisted stats JSON. The model-facing schema uses
    /// lowercase field names (yesterday/today/blockers) while older hand-written fixtures use
    /// PascalCase, so every lookup is case-insensitive.
    /// </summary>
    private static string FormatStandup(string statsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(statsJson);
            if (!TryGetProperty(document.RootElement, "Standup", out var standup))
            {
                return "该版本没有站会内容";
            }

            static string ReadString(JsonElement element, string property) =>
                TryGetProperty(element, property, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? string.Empty
                    : string.Empty;

            var yesterday = ReadString(standup, "Yesterday");
            var today = ReadString(standup, "Today");
            var blockers = TryGetProperty(standup, "Blockers", out var blockerArray) &&
                           blockerArray.ValueKind == JsonValueKind.Array
                ? string.Join(
                    "；",
                    blockerArray.EnumerateArray()
                        .Where(item => item.ValueKind == JsonValueKind.String)
                        .Select(item => item.GetString())
                        .Where(item => !string.IsNullOrWhiteSpace(item)))
                : string.Empty;

            if (string.IsNullOrWhiteSpace(yesterday) &&
                string.IsNullOrWhiteSpace(today) &&
                string.IsNullOrWhiteSpace(blockers))
            {
                return "该版本没有站会内容";
            }

            var builder = new StringBuilder();
            builder.AppendLine(CultureInfo.InvariantCulture, $"昨天：{(string.IsNullOrWhiteSpace(yesterday) ? "未记录" : yesterday)}");
            builder.AppendLine(CultureInfo.InvariantCulture, $"今天：{(string.IsNullOrWhiteSpace(today) ? "未记录" : today)}");
            builder.Append(CultureInfo.InvariantCulture, $"阻塞：{(string.IsNullOrWhiteSpace(blockers) ? "无" : blockers)}");
            return builder.ToString();
        }
        catch (JsonException)
        {
            return "站会数据格式不可用";
        }
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    public void Dispose()
    {
        if (_progressSource is not null)
        {
            _progressSource.ProgressChanged -= OnReportProgress;
        }
    }

    private void OnReportProgress(object? sender, ReportProgress progress)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyReportProgress(progress);
        }
        else
        {
            Dispatcher.UIThread.Post(() => ApplyReportProgress(progress));
        }
    }

    private void ApplyReportProgress(ReportProgress progress)
    {
        var terminal = progress.Stage is ReportProgressStage.Completed
            or ReportProgressStage.Skipped
            or ReportProgressStage.Failed;
        if (terminal)
        {
            NotifyIfNeeded(progress);
            ReportJobsChanged?.Invoke(this, EventArgs.Empty);
        }

        var isWeekly = progress.Kind == ReportJobKind.Weekly;
        if (SelectedDate is null)
        {
            return;
        }

        var selectedDate = DateOnly.FromDateTime(SelectedDate.Value.Date);
        var matchesView = isWeekly
            ? RangeReportUseCase.WeekContaining(selectedDate).From == progress.TargetDate
            : selectedDate == progress.TargetDate;
        if (!matchesView)
        {
            return;
        }

        if (isWeekly)
        {
            WeeklyStatus = progress.Message;
        }
        else
        {
            StatusMessage = progress.Message;
        }

        if (progress.Percent is int percent)
        {
            ProgressPulse = percent;
        }

        if (!terminal)
        {
            IsGenerating = true;
            return;
        }

        IsGenerating = false;
        if (progress.Stage == ReportProgressStage.Failed)
        {
            var reason = progress.Error ?? progress.Message;
            ErrorMessage = isWeekly
                ? $"周报生成失败：{reason}"
                : $"日报生成失败：{reason}";
            return;
        }

        // Failure does not change the version list; refreshing here would clear ErrorMessage.
        _ = RefreshAfterProgressAsync(isWeekly);
    }

    private async Task RefreshAfterProgressAsync(bool weekly)
    {
        try
        {
            if (weekly)
            {
                await RefreshWeeklyAsync();
            }
            else
            {
                await RefreshAsync();
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            SuppressedExceptionLog.Trace("Desktop.ReportsViewModel.RefreshAfterProgressAsync", ex);
        }
    }

    private void NotifyIfNeeded(ReportProgress progress)
    {
        if (_notifications is null ||
            progress.TriggerSource == ReportTriggerSource.Manual ||
            progress.Stage is not (ReportProgressStage.Completed or ReportProgressStage.Failed) ||
            !_notifiedJobs.Add(progress.JobId))
        {
            return;
        }

        var reportName = progress.Kind == ReportJobKind.Weekly ? "周报" : "日报";
        var title = progress.Stage == ReportProgressStage.Failed
            ? $"时光 · {reportName}生成失败"
            : $"时光 · {reportName}已生成";
        var message = progress.Stage == ReportProgressStage.Failed
            ? progress.Error ?? progress.Message
            : progress.Message;
        // Clicking the notification relaunches with this flag; the running instance picks it up
        // through the single-instance listener and opens the reports page.
        _ = NotifySafelyAsync(new DesktopNotification(title, message, "--show-reports"));
    }

    private async Task NotifySafelyAsync(DesktopNotification notification)
    {
        try
        {
            await _notifications!.NotifyAsync(notification, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // The report status is already visible in the page; notifications are best-effort.
            SuppressedExceptionLog.Trace("Desktop.ReportsViewModel.NotifySafelyAsync", ex);
        }
    }
}

public sealed class ReportVersionItem
{
    public ReportVersionItem(DailyReport report)
    {
        Report = report;
    }

    public DailyReport Report { get; }

    public string ReviewStateText => Report.ReviewState switch
    {
        ReportReviewState.Confirmed => "已确认",
        ReportReviewState.Draft => "草稿",
        _ => "未标记"
    };

    public string DisplayText => $"v{Report.Version} · {ReviewStateText} · {Report.GeneratedAtUtc.ToLocalTime():MM-dd HH:mm} · {Report.TriggerSource switch
    {
        ReportTriggerSource.Manual => "手动",
        ReportTriggerSource.StartupCatchUp => "启动补偿",
        ReportTriggerSource.ScheduledDaily => "定时",
        ReportTriggerSource.VoiceCommand => "语音",
        _ => "其他"
    }}";
}

/// <summary>周报版本列表项：与日报版本项同构，便于两个视图保持一致的交互。</summary>
public sealed class WeeklyVersionItem(WeeklyReport report)
{
    public WeeklyReport Report { get; } = report;

    public string DisplayText { get; } = string.Create(
        CultureInfo.InvariantCulture,
        $"v{report.Version} · {report.WeekStart:MM-dd}~{report.WeekEnd:MM-dd} · {DescribeTrigger(report.TriggerSource)} · {report.GeneratedAtUtc.ToLocalTime():MM-dd HH:mm}");

    private static string DescribeTrigger(ReportTriggerSource source) => source switch
    {
        ReportTriggerSource.Manual => "手动",
        ReportTriggerSource.StartupCatchUp => "启动补偿",
        ReportTriggerSource.ScheduledDaily => "定时",
        ReportTriggerSource.ScheduledWeekly => "自动周报",
        ReportTriggerSource.VoiceCommand => "语音",
        _ => "其他"
    };
}

/// <summary>Timeline drill-down request emitted by a weekly insight.</summary>
public sealed record InsightTimelineRequest(DateOnly Date, string? AppName, SourceKind? Source);

/// <summary>Weekly insight display row with its drill-down command.</summary>
public sealed class WeeklyInsightItem(WeeklyInsight insight, IRelayCommand? openCommand)
{
    public WeeklyInsight Insight { get; } = insight;

    public string Title { get; } = insight.Title;

    public string Detail { get; } = insight.Detail;

    public IRelayCommand? OpenCommand { get; } = openCommand;
}

/// <summary>区间报告版本列表项。</summary>
public sealed class RangeReportVersionItem(RangeReportRecord record)
{
    public RangeReportRecord Record { get; } = record;

    public string DisplayText { get; } = string.Create(
        CultureInfo.InvariantCulture,
        $"v{record.Version} · {record.FromDate:MM-dd}~{record.ToDate:MM-dd} · {record.GeneratedAtUtc.ToLocalTime():MM-dd HH:mm}");
}

/// <summary>One weekday/hour heatmap cell. Clicking opens the most recent day with activity there.</summary>
public sealed class HeatmapCellItem
{
    public HeatmapCellItem(
        string dayLabel,
        int hour,
        int count,
        double intensity,
        DateOnly? evidenceDate,
        Action<HeatmapCellItem> open)
    {
        DayLabel = dayLabel;
        Hour = hour;
        Count = count;
        Intensity = intensity;
        EvidenceDate = evidenceDate;
        Tooltip = $"{dayLabel} {hour:00}:00 · {count} 条活动";
        OpenCommand = new RelayCommand(() => open(this), () => EvidenceDate.HasValue);
    }

    public string DayLabel { get; }

    public int Hour { get; }

    public int Count { get; }

    /// <summary>0..1 opacity over the accent fill; zero keeps the cell's neutral background.</summary>
    public double Intensity { get; }

    public DateOnly? EvidenceDate { get; }

    public string Tooltip { get; }

    public IRelayCommand OpenCommand { get; }
}

/// <summary>One heatmap row (a weekday) with 24 hour cells.</summary>
public sealed class HeatmapRowItem(
    DayOfWeek day,
    string dayLabel,
    IReadOnlyList<HeatmapCellItem> cells)
{
    public DayOfWeek Day { get; } = day;

    public string DayLabel { get; } = dayLabel;

    public IReadOnlyList<HeatmapCellItem> Cells { get; } = cells;
}

/// <summary>One directed app switch, e.g. Rider → Chrome; clicking filters the timeline by target app.</summary>
public sealed class AppTransitionItem
{
    public AppTransitionItem(
        string fromApp,
        string toApp,
        int count,
        int total,
        DateOnly? evidenceDate,
        Action<AppTransitionItem> open)
    {
        FromApp = fromApp;
        ToApp = toApp;
        Count = count;
        EvidenceDate = evidenceDate;
        Percent = total <= 0 ? 0 : (int)Math.Round(count * 100.0 / total);
        DisplayText = $"{fromApp} → {toApp}";
        DetailText = $"{count} 次 · {Percent}%";
        OpenCommand = new RelayCommand(() => open(this), () => EvidenceDate.HasValue);
    }

    public string FromApp { get; }

    public string ToApp { get; }

    public int Count { get; }

    public int Percent { get; }

    public DateOnly? EvidenceDate { get; }

    public string DisplayText { get; }

    public string DetailText { get; }

    public IRelayCommand OpenCommand { get; }
}

/// <summary>One rendered diff row; the marker and classes keep changed lines scannable.</summary>
public sealed class DiffLineItem
{
    internal DiffLineItem(DiffLineKind kind, string text)
    {
        IsAdded = kind == DiffLineKind.Added;
        IsRemoved = kind == DiffLineKind.Removed;
        var marker = IsAdded ? "+" : IsRemoved ? "-" : " ";
        DisplayText = $"{marker} {text}";
    }

    public string DisplayText { get; }

    public bool IsAdded { get; }

    public bool IsRemoved { get; }
}

/// <summary>One claim with its clickable evidence chips; empty evidence is shown as a warning.</summary>
public sealed class ReportClaimItem
{
    public ReportClaimItem(
        string sectionLabel,
        string claim,
        IReadOnlyList<ReportEvidenceLinkItem> evidence,
        bool showUncitedWarning)
    {
        SectionLabel = sectionLabel;
        Claim = claim;
        Evidence = evidence;
        IsUncited = showUncitedWarning && evidence.Count == 0;
    }

    public string SectionLabel { get; }

    public string Claim { get; }

    public IReadOnlyList<ReportEvidenceLinkItem> Evidence { get; }

    public bool HasEvidence => Evidence.Count > 0;

    public bool IsUncited { get; }
}

/// <summary>One evidence chip; clicking opens the exact event in the timeline.</summary>
public sealed class ReportEvidenceLinkItem
{
    public ReportEvidenceLinkItem(
        int number,
        string eventId,
        string localDate,
        string localTime,
        string appName,
        string title,
        Action<ReportEvidenceLinkItem> open)
    {
        Number = number;
        EventId = eventId;
        LocalDate = localDate;
        LocalTime = localTime;
        AppName = appName;
        Title = title;
        OpenCommand = new RelayCommand(() => open(this));
    }

    public int Number { get; }

    public string EventId { get; }

    public string LocalDate { get; }

    public string LocalTime { get; }

    public string AppName { get; }

    public string Title { get; }

    public string DisplayText => string.IsNullOrWhiteSpace(Title)
        ? $"[E{Number}] {LocalTime} {AppName}"
        : $"[E{Number}] {LocalTime} {AppName} · {Title}";

    public IRelayCommand OpenCommand { get; }
}

/// <summary>内置报告模板选项（日报 / 周报 / 站会）。</summary>
public sealed record ReportTemplateOption(ReportTemplateKind Kind, string Label);

/// <summary>输出对象选项；只影响呈现，不改变已存正文。</summary>
public sealed record ReportAudienceOption(ReportAudience Kind, string Label);

/// <summary>星期选项：自动周报的"周几"下拉框。</summary>
public sealed record WeekdayOption(DayOfWeek Day, string Label)
{
    public static readonly IReadOnlyList<WeekdayOption> All =
    [
        new(DayOfWeek.Monday, "一"),
        new(DayOfWeek.Tuesday, "二"),
        new(DayOfWeek.Wednesday, "三"),
        new(DayOfWeek.Thursday, "四"),
        new(DayOfWeek.Friday, "五"),
        new(DayOfWeek.Saturday, "六"),
        new(DayOfWeek.Sunday, "日")
    ];

    public static WeekdayOption From(DayOfWeek day) => All.First(option => option.Day == day);
}
