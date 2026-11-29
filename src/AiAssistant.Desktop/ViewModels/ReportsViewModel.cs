using System.Globalization;
using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>
/// 报告页的宿主：只负责日期选择、日报/周报视图切换、四个「当前视图」命令的分发，
/// 以及两个面板共享的状态（忙碌聚合、错误行、进度条）。
/// 日报与周报各自的版本列表、正文、生成与导出分别落在 <see cref="DailyReportPanel"/> 与
/// <see cref="WeeklyReportPanel"/>；这里保留同名转发属性，使 XAML 与既有用例无需改动。
/// </summary>
public sealed class ReportsViewModel : ObservableObject, IDisposable, IReportHost
{
    private readonly string _exportDirectory;
    private readonly IClock _clock;
    private DateTimeOffset? _selectedDate;
    private string _statusMessage = "选择日期后可生成或查看日报";
    private string _weeklyStatus = "尚未生成周报";
    private string _errorMessage = string.Empty;
    private bool _isBusy;
    private bool _isWeeklyView;
    private double _progressPulseValue;
    private readonly ProgressPulseController _progressPulse;
    private int _viewRevision;
    private bool _isPurging;

    public ReportsViewModel(
        ReportUseCase reports,
        string exportDirectory,
        IClock? clock = null,
        ReportScheduleSettingsUseCase? scheduleSettings = null,
        RangeReportUseCase? range = null,
        WeeklyReportUseCase? weekly = null)
    {
        ArgumentNullException.ThrowIfNull(reports);
        _exportDirectory = exportDirectory ?? throw new ArgumentNullException(nameof(exportDirectory));
        _clock = clock ?? new SystemClock();
        _progressPulse = new ProgressPulseController(value => ProgressPulse = value);
        _selectedDate = _clock.LocalNow.Date;

        Daily = new DailyReportPanel(reports, this);
        Weekly = new WeeklyReportPanel(weekly, range, this);
        Schedule = new ReportScheduleEditor(scheduleSettings);

        // 左栏只放一行「生成 / 强制重生成 / 刷新 / 导出」，由当前视图决定落到日报还是周报。
        ActiveGenerateCommand = new AsyncRelayCommand(
            async () => await (IsWeeklyView ? Weekly.WeeklyReportCommand : Daily.GenerateCommand).ExecuteAsync(null));
        ActiveRegenerateCommand = new AsyncRelayCommand(
            async () => await (IsWeeklyView ? Weekly.WeeklyRegenerateCommand : Daily.RegenerateCommand).ExecuteAsync(null));
        ActiveRefreshCommand = new AsyncRelayCommand(
            async () => await (IsWeeklyView ? Weekly.WeeklyRefreshCommand : Daily.RefreshCommand).ExecuteAsync(null));
        ActiveExportCommand = new AsyncRelayCommand(
            async () => await (IsWeeklyView ? Weekly.ExportCommand : Daily.ExportCommand).ExecuteAsync(null));

        ShowDailyCommand = new RelayCommand(() =>
        {
            IsWeeklyView = false;
            Schedule.Collapse();
        });
        ShowWeeklyCommand = new RelayCommand(() =>
        {
            IsWeeklyView = true;
            Schedule.Collapse();
        });

        Daily.PropertyChanged += OnDailyPropertyChanged;
        Weekly.PropertyChanged += OnWeeklyPropertyChanged;
    }

    /// <summary>日报面板；XAML 仍通过下面的转发属性绑定。</summary>
    internal DailyReportPanel Daily { get; }

    /// <summary>周报面板；XAML 仍通过下面的转发属性绑定。</summary>
    internal WeeklyReportPanel Weekly { get; }

    /// <summary>自动日报 / 自动周报的设置块，见 <see cref="ReportScheduleEditor"/>。</summary>
    public ReportScheduleEditor Schedule { get; }

    // ---- 日报（转发） ----

    public IReadOnlyList<ReportVersionItem> Versions => Daily.Versions;

    /// <summary>True when the selected date already has at least one report version.</summary>
    public bool HasVersions => Daily.HasVersions;

    public ReportVersionItem? SelectedVersion
    {
        get => Daily.SelectedVersion;
        set => Daily.SelectedVersion = value;
    }

    public string Markdown => Daily.Markdown;

    /// <summary>True when the body has text; the empty-state overlay keys off the body, not the selection.</summary>
    public bool HasMarkdown => Daily.HasMarkdown;

    public string StandupText => Daily.StandupText;

    /// <summary>
    /// 模型摘要健康度。降级版本必须显式提示，否则"纯统计 + 时间索引"的正文会被当成模型日报。
    /// </summary>
    public string SummaryHealthText => Daily.SummaryHealthText;

    /// <summary>True only for a daily version whose model summary is missing or still waiting to be retried.</summary>
    public bool HasSummaryHealthWarning => Daily.HasSummaryHealthWarning;

    public bool HasReport => Daily.HasReport;

    public string VersionText => Daily.VersionText;

    public IAsyncRelayCommand RefreshCommand => Daily.RefreshCommand;

    public IAsyncRelayCommand GenerateCommand => Daily.GenerateCommand;

    public IAsyncRelayCommand RegenerateCommand => Daily.RegenerateCommand;

    public IAsyncRelayCommand ExportCommand => Daily.ExportCommand;

    // ---- 周报（转发） ----

    public IReadOnlyList<WeeklyVersionItem> WeeklyVersions => Weekly.Versions;

    public bool HasWeeklyVersions => Weekly.HasVersions;

    /// <summary>周报版本选择：和日报版本列表行为一致，选中即切换正文。</summary>
    public WeeklyVersionItem? SelectedWeeklyVersion
    {
        get => Weekly.SelectedVersion;
        set => Weekly.SelectedVersion = value;
    }

    public string WeeklyMarkdown => Weekly.Markdown;

    public bool HasWeeklyMarkdown => Weekly.HasMarkdown;

    public bool HasWeeklyReport => Weekly.HasReport;

    public IReadOnlyList<DailyBarItem> WeeklyBars => Weekly.Bars;

    /// <summary>周报版本的模型摘要健康度，口径与日报一致。</summary>
    public string WeeklySummaryHealthText => Weekly.SummaryHealthText;

    /// <summary>True only for a weekly version whose model summary is missing or still waiting to be retried.</summary>
    public bool HasWeeklySummaryHealthWarning => Weekly.HasSummaryHealthWarning;

    public string WeeklyVersionText => Weekly.VersionText;

    /// <summary>生成周报：本周已有版本时直接复用，不重复调用模型。</summary>
    public IAsyncRelayCommand WeeklyReportCommand => Weekly.WeeklyReportCommand;

    /// <summary>强制重新生成周报：总是新增一个版本。</summary>
    public IAsyncRelayCommand WeeklyRegenerateCommand => Weekly.WeeklyRegenerateCommand;

    /// <summary>刷新周报版本列表（重新读库）。</summary>
    public IAsyncRelayCommand WeeklyRefreshCommand => Weekly.WeeklyRefreshCommand;

    public IAsyncRelayCommand ExportWeeklyCommand => Weekly.ExportCommand;

    // ---- 共享状态 ----

    /// <summary>底部状态行：既要当前模式匹配，也要确实有版本，避免与空态重复。</summary>
    public bool ShowDailyStatus => ShowDailyView && HasVersions;

    public bool ShowWeeklyStatus => IsWeeklyView && HasWeeklyVersions;

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string WeeklyStatus
    {
        get => _weeklyStatus;
        private set => SetProperty(ref _weeklyStatus, value);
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

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                _progressPulse.SetBusy(value);
            }
        }
    }

    /// <summary>Determinate 0..100 progress driven while busy, so it keeps advancing across tab switches.</summary>
    public double ProgressPulse
    {
        get => _progressPulseValue;
        private set => SetProperty(ref _progressPulseValue, value);
    }

    /// <summary>当前视图是否有可导出的版本；没有时「导出」应禁用而不是静默无响应。</summary>
    public bool CanExport => IsWeeklyView ? Weekly.HasReport : Daily.HasReport;

    /// <summary>Save-file dialog, wired by the shell after the window exists; null falls back to the export directory.</summary>
    public ISaveFilePicker? SaveFilePicker { get; set; }

    /// <summary>当前视图对应的四个操作：日报/周报共用同一组按钮。</summary>
    public IAsyncRelayCommand ActiveGenerateCommand { get; }

    public IAsyncRelayCommand ActiveRegenerateCommand { get; }

    public IAsyncRelayCommand ActiveRefreshCommand { get; }

    public IAsyncRelayCommand ActiveExportCommand { get; }

    public IRelayCommand ShowDailyCommand { get; }

    public IRelayCommand ShowWeeklyCommand { get; }

    /// <summary>日报/周报共用右侧阅读区，用分段按钮切换。</summary>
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
            }
        }
    }

    public bool ShowDailyView => !IsWeeklyView;

    public string ContentTitle => IsWeeklyView ? "周报正文" : "日报正文";

    public DateTimeOffset? SelectedDate
    {
        get => _selectedDate;
        set
        {
            var previous = ReportDate;
            if (SetProperty(ref _selectedDate, value) && ReportDate != previous)
            {
                ResetReportView();
                _ = Daily.RefreshAsync();
                _ = Weekly.RefreshAsync();
            }
        }
    }

    public async Task InitializeAsync()
    {
        Schedule.Load();
        Schedule.LoadWeekly();
        await Task.WhenAll(Daily.RefreshAsync(), Weekly.RefreshAsync());
    }

    internal void SetPurgeInProgress(bool isPurging)
    {
        _isPurging = isPurging;
        if (isPurging)
        {
            ResetReportView();
            Daily.CancelGeneration();
            Weekly.CancelGeneration();
            return;
        }

        UpdateBusyState();
        _ = Daily.RefreshAsync();
        _ = Weekly.RefreshAsync();
    }

    public void Dispose()
    {
        Daily.PropertyChanged -= OnDailyPropertyChanged;
        Weekly.PropertyChanged -= OnWeeklyPropertyChanged;
        _progressPulse.Dispose();
    }

    private DateOnly? ReportDate => SelectedDate is { } date ? DateOnly.FromDateTime(date.Date) : null;

    // 先清空界面，再读库；删除或换日之前发出的读取、生成及导出结果都不得覆盖新界面。
    private void ResetReportView()
    {
        _viewRevision++;
        Daily.Reset();
        Weekly.Reset();
        ErrorMessage = string.Empty;
        UpdateBusyState();
    }

    private void UpdateBusyState() =>
        IsBusy = _isPurging || Daily.IsRefreshing || Weekly.IsRefreshing || Daily.IsGenerating || Weekly.IsGenerating;

    /// <summary>
    /// 面板只知道自己那条链路；把它的属性变更原样转出去，并补上依赖选中项的派生属性，
    /// 这样 XAML 与用例继续绑定 <see cref="ReportsViewModel"/> 就能看到同样的通知。
    /// </summary>
    private void OnDailyPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        OnPropertyChanged(e.PropertyName);
        OnPropertyChanged(nameof(HasVersions));
        OnPropertyChanged(nameof(HasReport));
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(ShowDailyStatus));
    }

    private void OnWeeklyPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        OnPropertyChanged(e.PropertyName);
        OnPropertyChanged(nameof(HasWeeklyVersions));
        OnPropertyChanged(nameof(HasWeeklyReport));
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(ShowWeeklyStatus));
    }

    // ---- IReportHost：只暴露面板需要的最小面 ----

    IClock IReportHost.Clock => _clock;

    DateOnly? IReportHost.ReportDate => ReportDate;

    string IReportHost.ExportDirectory => _exportDirectory;

    ISaveFilePicker? IReportHost.SaveFilePicker => SaveFilePicker;

    bool IReportHost.IsPurging => _isPurging;

    bool IReportHost.IsBusy => IsBusy;

    int IReportHost.ViewRevision => _viewRevision;

    void IReportHost.ClearError() => ErrorMessage = string.Empty;

    void IReportHost.ReportError(string message) => ErrorMessage = message;

    void IReportHost.ReportDailyStatus(string message) => StatusMessage = message;

    void IReportHost.ReportWeeklyStatus(string message) => WeeklyStatus = message;

    void IReportHost.NotifyBusyChanged() => UpdateBusyState();

    void IReportHost.RequestWeeklyView() => IsWeeklyView = true;
}

public sealed class ReportVersionItem
{
    public ReportVersionItem(DailyReport report)
    {
        Report = report;
    }

    public DailyReport Report { get; }

    public string DisplayText => $"v{Report.Version} · {Report.GeneratedAtUtc.ToLocalTime():MM-dd HH:mm} · {Report.TriggerSource switch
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
