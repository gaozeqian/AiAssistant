using System.Collections.ObjectModel;
using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>
/// 周报链路：以选中日期所在周为锚点，维护版本列表、正文、每日柱状图与生成/导出命令。
/// 周报的读取、生成、导出全部收敛在这里，宿主只负责视图切换与共享状态。
/// </summary>
internal sealed class WeeklyReportPanel : ObservableObject
{
    private static readonly SaveFileType[] ExportTypes =
    [
        new("Markdown", "md"),
        new("SVG 图表", "svg"),
        new("PNG 图片", "png"),
        new("PDF 文档", "pdf"),
        new("JSON", "json")
    ];

    private readonly WeeklyReportUseCase? _weekly;
    private readonly RangeReportUseCase? _range;
    private readonly IReportHost _host;
    private WeeklyVersionItem? _selectedVersion;
    private string _markdown = string.Empty;
    private string _summaryHealthText = string.Empty;
    private int _readRevision;
    private bool _isRefreshing;
    private CancellationTokenSource? _generationCancellation;

    public WeeklyReportPanel(WeeklyReportUseCase? weekly, RangeReportUseCase? range, IReportHost host)
    {
        _weekly = weekly;
        _range = range;
        _host = host ?? throw new ArgumentNullException(nameof(host));
        WeeklyReportCommand = new AsyncRelayCommand(() => GenerateAsync(force: false), () => _weekly is not null);
        WeeklyRegenerateCommand = new AsyncRelayCommand(() => GenerateAsync(force: true), () => _weekly is not null);
        WeeklyRefreshCommand = new AsyncRelayCommand(() => RefreshAsync(), () => _weekly is not null);
        ExportCommand = new AsyncRelayCommand(ExportAsync, () => HasReport);
        Versions.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasVersions));
    }

    public ObservableCollection<WeeklyVersionItem> Versions { get; } = [];

    public bool HasVersions => Versions.Count > 0;

    /// <summary>生成周报：本周已有版本时直接复用，不重复调用模型。</summary>
    public IAsyncRelayCommand WeeklyReportCommand { get; }

    /// <summary>强制重新生成周报：总是新增一个版本。</summary>
    public IAsyncRelayCommand WeeklyRegenerateCommand { get; }

    /// <summary>刷新周报版本列表（重新读库）。</summary>
    public IAsyncRelayCommand WeeklyRefreshCommand { get; }

    public IAsyncRelayCommand ExportCommand { get; }

    public bool IsRefreshing => _isRefreshing;

    public bool IsGenerating => _generationCancellation is not null;

    /// <summary>周报版本选择：和日报版本列表行为一致，选中即切换正文。</summary>
    public WeeklyVersionItem? SelectedVersion
    {
        get => _selectedVersion;
        set
        {
            if (value is not null && (_host.IsPurging || !Versions.Contains(value)))
            {
                return;
            }

            if (SetProperty(ref _selectedVersion, value))
            {
                Markdown = value?.Report.Markdown ?? string.Empty;
                Bars.Clear();
                RangeReport? payload = null;
                if (value is not null)
                {
                    payload = WeeklyReportUseCase.ToRangeReport(value.Report);
                    if (payload is not null)
                    {
                        // 旧版本或损坏的 payload 可能缺 DailyStats：柱状图退化为空，不影响正文。
                        foreach (var day in payload.DailyStats ?? [])
                        {
                            Bars.Add(new DailyBarItem(day, payload.MaxDailyEvents));
                        }
                    }
                }

                SummaryHealthText = ReportPanelText.DescribeSummaryHealth(payload?.SummaryStatus);
                OnPropertyChanged(nameof(HasReport));
                OnPropertyChanged(nameof(VersionText));
                ExportCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool HasReport => SelectedVersion is not null;

    public ObservableCollection<DailyBarItem> Bars { get; } = [];

    public string Markdown
    {
        get => _markdown;
        private set
        {
            if (SetProperty(ref _markdown, value))
            {
                OnPropertyChanged(nameof(HasMarkdown));
            }
        }
    }

    public bool HasMarkdown => !string.IsNullOrEmpty(Markdown);

    /// <summary>周报版本的模型摘要健康度，口径与日报一致。</summary>
    public string SummaryHealthText
    {
        get => _summaryHealthText;
        private set
        {
            if (SetProperty(ref _summaryHealthText, value))
            {
                OnPropertyChanged(nameof(HasSummaryHealthWarning));
            }
        }
    }

    /// <summary>True only for a weekly version whose model summary is missing or still waiting to be retried.</summary>
    public bool HasSummaryHealthWarning => !string.IsNullOrEmpty(SummaryHealthText);

    public string VersionText => SelectedVersion?.Report is { } report
        ? $"v{report.Version}{(SelectedVersion == Versions.FirstOrDefault() ? "" : "（非最新）")} · {ReportPanelText.DescribePeriod(WeeklyReportUseCase.ToRangeReport(report)?.Evidence)} · {report.WeekStart:MM-dd}~{report.WeekEnd:MM-dd} · {report.ModelId} · {report.GeneratedAtUtc.ToLocalTime():MM-dd HH:mm}"
        : string.Empty;

    public void Reset()
    {
        _isRefreshing = false;
        SelectedVersion = null;
        Versions.Clear();
        _host.ReportWeeklyStatus("尚未生成周报");
        _host.NotifyBusyChanged();
    }

    public void CancelGeneration() => _generationCancellation?.Cancel();

    public async Task RefreshAsync(WeeklyReport? generated = null, bool created = false)
    {
        if (_weekly is null || _host.IsPurging || _host.ReportDate is not { } date)
        {
            return;
        }

        var viewRevision = _host.ViewRevision;
        var readRevision = ++_readRevision;
        _isRefreshing = true;
        _host.NotifyBusyChanged();
        _host.ClearError();
        try
        {
            var versions = await _weekly.ListVersionsAsync(date);
            if (viewRevision != _host.ViewRevision || readRevision != _readRevision)
            {
                return;
            }

            ApplyWeeklyVersions(versions, generated?.Id ?? SelectedVersion?.Report.Id);
            var status = Versions.Count == 0
                ? "本周还没有周报"
                : $"本周 {Versions.Count} 个周报版本";
            if (generated is not null && generated.Id == SelectedVersion?.Report.Id)
            {
                status = created ? $"周报 v{generated.Version} 已生成" : $"已复用周报 v{generated.Version}";
            }

            _host.ReportWeeklyStatus(status);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            if (viewRevision == _host.ViewRevision && readRevision == _readRevision)
            {
                _host.ReportError("读取周报失败，请检查加密数据库状态。");
            }
        }
        finally
        {
            if (viewRevision == _host.ViewRevision && readRevision == _readRevision)
            {
                _isRefreshing = false;
                _host.NotifyBusyChanged();
            }
        }
    }

    private void ApplyWeeklyVersions(IReadOnlyList<WeeklyReport> versions, string? wantedId)
    {
        SelectedVersion = null;
        Versions.Clear();
        foreach (var report in versions)
        {
            Versions.Add(new WeeklyVersionItem(report));
        }

        SelectedVersion = Versions.FirstOrDefault(item => item.Report.Id == wantedId)
            ?? Versions.FirstOrDefault();
    }

    /// <summary>
    /// force=false 时仅复用数据和周期状态都未改变的版本。
    /// </summary>
    private async Task GenerateAsync(bool force)
    {
        if (_weekly is null || _host.IsBusy || _host.ReportDate is not { } date)
        {
            return;
        }

        var viewRevision = _host.ViewRevision;
        using var cancellation = new CancellationTokenSource();
        _generationCancellation = cancellation;
        _host.NotifyBusyChanged();
        _host.ClearError();
        _host.ReportWeeklyStatus(force ? "正在强制重新生成周报…" : "正在生成周报…");
        try
        {
            var (report, created) = await _weekly.GenerateWithOutcomeAsync(date, force, ReportTriggerSource.Manual, cancellation.Token);
            if (viewRevision == _host.ViewRevision)
            {
                _host.RequestWeeklyView();
                await RefreshAsync(report, created);
            }
        }
        catch (Exception ex)
        {
            if (viewRevision == _host.ViewRevision)
            {
                _host.ReportWeeklyStatus("周报生成失败");
                _host.ReportError($"周报生成失败：{ex.Message}（原始活动数据未被修改）");
            }
        }
        finally
        {
            _generationCancellation = null;
            _host.NotifyBusyChanged();
        }
    }

    private async Task ExportAsync()
    {
        if (_range is null || _weekly is null || SelectedVersion?.Report is not { } selected || _host.IsPurging)
        {
            return;
        }

        var viewRevision = _host.ViewRevision;
        try
        {
            SaveFileSelection? picked = null;
            if (_host.SaveFilePicker is { } picker)
            {
                picked = await picker.PickSaveFileAsync(
                    $"AiAssistant-周报-{selected.WeekStart:yyyyMMdd}-{selected.WeekEnd:yyyyMMdd}.md", ExportTypes);
                if (picked is null || viewRevision != _host.ViewRevision)
                {
                    return;
                }
            }

            var readRevision = _readRevision;
            var versions = await _weekly.ListVersionsAsync(selected.WeekStart);
            if (viewRevision != _host.ViewRevision)
            {
                return;
            }

            var stored = versions.FirstOrDefault(item => item.Id == selected.Id);
            if (stored is null)
            {
                if (readRevision == _readRevision)
                {
                    ApplyWeeklyVersions(versions, SelectedVersion?.Report.Id);
                }

                _host.ReportError("该周报版本已不存在，未导出。");
                return;
            }

            if (WeeklyReportUseCase.ToRangeReport(stored) is not { } report)
            {
                _host.ReportError("周报内容无法解析，无法导出。");
                return;
            }

            string successMessage;
            if (picked is not null)
            {
                var path = await _range.ExportSingleAsync(
                    report, ReportExportFormatExtensions.FromExtension(picked.Extension), picked.Path);
                successMessage = $"已导出周报：{path}";
            }
            else
            {
                var export = await _range.ExportAsync(report, _host.ExportDirectory);
                successMessage = export.PngPath is null
                    ? $"已导出周报（Markdown / SVG / JSON）：{export.MarkdownPath}"
                    : $"已导出周报（Markdown / SVG / PNG / PDF / JSON）：{export.MarkdownPath}";
            }

            if (viewRevision == _host.ViewRevision)
            {
                _host.ReportWeeklyStatus(successMessage);
                _host.ClearError();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            if (viewRevision == _host.ViewRevision)
            {
                _host.ReportError("周报导出失败，请检查数据库和目标目录。");
            }
        }
    }
}
