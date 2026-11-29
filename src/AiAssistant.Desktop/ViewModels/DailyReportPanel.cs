using System.Collections.ObjectModel;
using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>
/// 日报链路：版本列表、正文、站会摘要、生成/导出命令与读写竞态控制。
/// 只依赖 <see cref="ReportUseCase"/> 与宿主提供的共享设施，不持有周报或视图切换状态。
/// </summary>
internal sealed class DailyReportPanel : ObservableObject
{
    private static readonly SaveFileType[] ExportTypes =
    [
        new("Markdown", "md"),
        new("SVG 图表", "svg"),
        new("PNG 图片", "png"),
        new("PDF 文档", "pdf"),
        new("JSON", "json")
    ];

    private readonly ReportUseCase _reports;
    private readonly IReportHost _host;
    private ReportVersionItem? _selectedVersion;
    private string _markdown = string.Empty;
    private string _standupText = "尚无站会数据";
    private string _summaryHealthText = string.Empty;
    private int _readRevision;
    private bool _isRefreshing;
    private CancellationTokenSource? _generationCancellation;

    public DailyReportPanel(ReportUseCase reports, IReportHost host)
    {
        _reports = reports ?? throw new ArgumentNullException(nameof(reports));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        RefreshCommand = new AsyncRelayCommand(() => RefreshAsync());
        GenerateCommand = new AsyncRelayCommand(() => GenerateAsync(forceOverwrite: false));
        RegenerateCommand = new AsyncRelayCommand(() => GenerateAsync(forceOverwrite: true));
        ExportCommand = new AsyncRelayCommand(ExportAsync);
        Versions.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasVersions));
    }

    public ObservableCollection<ReportVersionItem> Versions { get; } = [];

    /// <summary>True when the selected date already has at least one report version.</summary>
    public bool HasVersions => Versions.Count > 0;

    public IAsyncRelayCommand RefreshCommand { get; }

    public IAsyncRelayCommand GenerateCommand { get; }

    public IAsyncRelayCommand RegenerateCommand { get; }

    public IAsyncRelayCommand ExportCommand { get; }

    /// <summary>宿主聚合 IsBusy 时读取；面板内部只维护自己的那一份。</summary>
    public bool IsRefreshing => _isRefreshing;

    public bool IsGenerating => _generationCancellation is not null;

    public ReportVersionItem? SelectedVersion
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
                StandupText = value is null ? "尚无站会数据" : ReportStatsPresenter.Format(value.Report.StatsJson);
                SummaryHealthText = ReportPanelText.DescribeSummaryHealth(value);
                OnPropertyChanged(nameof(HasReport));
                OnPropertyChanged(nameof(VersionText));
            }
        }
    }

    public bool HasReport => SelectedVersion is not null;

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

    /// <summary>True when the body has text; the empty-state overlay keys off the body, not the selection.</summary>
    public bool HasMarkdown => !string.IsNullOrEmpty(Markdown);

    public string StandupText
    {
        get => _standupText;
        private set => SetProperty(ref _standupText, value);
    }

    /// <summary>
    /// 模型摘要健康度。降级版本必须显式提示，否则"纯统计 + 时间索引"的正文会被当成模型日报。
    /// </summary>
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

    /// <summary>True only for a daily version whose model summary is missing or still waiting to be retried.</summary>
    public bool HasSummaryHealthWarning => !string.IsNullOrEmpty(SummaryHealthText);

    public string VersionText => SelectedVersion is null
        ? string.Empty
        : $"v{SelectedVersion.Report.Version}{(SelectedVersion == Versions.FirstOrDefault() ? "" : "（非最新）")} · {ReportPanelText.DescribePeriod(ReportEvidenceStamp.FromDailyStats(SelectedVersion.Report.StatsJson))} · {SelectedVersion.Report.ModelId} · {SelectedVersion.Report.GeneratedAtUtc.ToLocalTime():MM-dd HH:mm}";

    /// <summary>换日/删除时清空界面。读取结果由宿主的 ViewRevision 判定作废，这里只复位可见状态。</summary>
    public void Reset()
    {
        _isRefreshing = false;
        SelectedVersion = null;
        Versions.Clear();
        _host.ReportDailyStatus("选择日期后可生成或查看日报");
        _host.NotifyBusyChanged();
    }

    public void CancelGeneration() => _generationCancellation?.Cancel();

    public async Task RefreshAsync(DailyReport? generated = null)
    {
        if (_host.IsPurging || _host.ReportDate is not { } date)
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
            var versions = await _reports.ListVersionsAsync(date);
            if (viewRevision != _host.ViewRevision || readRevision != _readRevision)
            {
                return;
            }

            ApplyDailyVersions(versions, generated?.Id ?? SelectedVersion?.Report.Id);
            _host.ReportDailyStatus(Versions.Count == 0
                ? $"{date:yyyy-MM-dd} 还没有日报"
                : generated is not null && generated.Id == SelectedVersion?.Report.Id
                    ? $"日报 v{generated.Version} 已生成"
                    : $"已加载 {Versions.Count} 个日报版本");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            if (viewRevision == _host.ViewRevision && readRevision == _readRevision)
            {
                _host.ReportError("读取日报失败，请检查加密数据库状态。");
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

    private void ApplyDailyVersions(IReadOnlyList<DailyReport> versions, string? wantedId)
    {
        SelectedVersion = null;
        Versions.Clear();
        foreach (var report in versions)
        {
            Versions.Add(new ReportVersionItem(report));
        }

        SelectedVersion = Versions.FirstOrDefault(item => item.Report.Id == wantedId) ?? Versions.FirstOrDefault();
    }

    private async Task GenerateAsync(bool forceOverwrite)
    {
        if (_host.IsBusy || _host.ReportDate is not { } date)
        {
            return;
        }

        var viewRevision = _host.ViewRevision;
        using var cancellation = new CancellationTokenSource();
        _generationCancellation = cancellation;
        _host.NotifyBusyChanged();
        _host.ClearError();
        _host.ReportDailyStatus(forceOverwrite ? "正在强制重新生成日报…" : "正在生成日报…");
        try
        {
            var report = await _reports.RequestAndWaitAsync(date, forceOverwrite, cancellation.Token);
            if (viewRevision != _host.ViewRevision)
            {
                return;
            }

            if (report is not null)
            {
                await RefreshAsync(report);
            }
            else
            {
                _host.ReportDailyStatus("任务已排队，稍后刷新查看结果");
            }
        }
        catch (TimeoutException) when (viewRevision == _host.ViewRevision)
        {
            _host.ReportError("日报任务仍在运行，请稍后刷新。");
        }
        catch (Exception ex)
        {
            if (viewRevision == _host.ViewRevision)
            {
                _host.ReportError($"日报生成失败：{ex.Message}（原始活动数据未被修改）");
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
        if (SelectedVersion?.Report is not { } selected || _host.IsPurging)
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
                    $"AiAssistant-日报-{selected.LocalDate:yyyyMMdd}-v{selected.Version}.md", ExportTypes);
                if (picked is null || viewRevision != _host.ViewRevision)
                {
                    return;
                }
            }

            // 保存对话框打开期间版本可能已删除，不能用旧的列表项写文件。
            var readRevision = _readRevision;
            var versions = await _reports.ListVersionsAsync(selected.LocalDate);
            if (viewRevision != _host.ViewRevision)
            {
                return;
            }

            var report = versions.FirstOrDefault(item => item.Id == selected.Id);
            if (report is null)
            {
                if (readRevision == _readRevision)
                {
                    ApplyDailyVersions(versions, SelectedVersion?.Report.Id);
                }

                _host.ReportError("该日报版本已不存在，未导出。");
                return;
            }

            string successMessage;
            if (picked is not null)
            {
                var path = await _reports.ExportSingleAsync(
                    report, ReportExportFormatExtensions.FromExtension(picked.Extension), picked.Path);
                successMessage = $"已导出：{path}";
            }
            else
            {
                var export = await _reports.ExportAsync(report, _host.ExportDirectory);
                successMessage = export.PngPath is null
                    ? $"已导出日报（Markdown / SVG / JSON）：{export.MarkdownPath}"
                    : $"已导出日报（Markdown / SVG / PNG / PDF / JSON）：{export.MarkdownPath}";
            }

            if (viewRevision == _host.ViewRevision)
            {
                _host.ReportDailyStatus(successMessage);
                _host.ClearError();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            if (viewRevision == _host.ViewRevision)
            {
                _host.ReportError("日报导出失败，请检查数据库和目标目录。");
            }
        }
    }
}
