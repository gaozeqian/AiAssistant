using System.Collections.ObjectModel;
using System.Globalization;
using AiAssistant.Application.Ports;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>
/// Shared first-run/settings advisor. Detection is read-only and explicit; it fills the form but
/// never saves, so the existing test-connection and save flow remains the source of truth.
/// </summary>
public sealed class LocalModelAdvisorViewModel : ObservableObject
{
    private readonly ILocalModelAdvisor? _advisor;
    private readonly ModelConfigurationEditorViewModel _modelConfig;
    private bool _isDetecting;
    private string _statusMessage = "尚未检测本机运行时。";
    private string _hardwareText = string.Empty;
    private string _adviceText = string.Empty;
    private bool _hasAdvice;

    public LocalModelAdvisorViewModel(
        ILocalModelAdvisor? advisor,
        ModelConfigurationEditorViewModel modelConfig)
    {
        _advisor = advisor;
        _modelConfig = modelConfig ?? throw new ArgumentNullException(nameof(modelConfig));
        DetectRuntimeCommand = new AsyncRelayCommand(DetectRuntimeAsync, () => !IsDetecting);
        UseRecommendedCommand = new RelayCommand(UseRecommended, () => CanUseRecommended);
    }

    public ObservableCollection<LocalRuntimeRow> Runtimes { get; } = [];

    public IAsyncRelayCommand DetectRuntimeCommand { get; }

    public IRelayCommand UseRecommendedCommand { get; }

    public bool IsDetecting
    {
        get => _isDetecting;
        private set
        {
            if (SetProperty(ref _isDetecting, value))
            {
                DetectRuntimeCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string HardwareText
    {
        get => _hardwareText;
        private set => SetProperty(ref _hardwareText, value);
    }

    public string AdviceText
    {
        get => _adviceText;
        private set => SetProperty(ref _adviceText, value);
    }

    public bool HasAdvice
    {
        get => _hasAdvice;
        private set => SetProperty(ref _hasAdvice, value);
    }

    public bool CanUseRecommended => Runtimes.Any(row => row.Models.Count > 0);

    public string RecommendedButtonText => CanUseRecommended ? "用第一个已装模型填入" : "选择已装模型后填入";

    private async Task DetectRuntimeAsync()
    {
        if (_advisor is null)
        {
            StatusMessage = "当前环境没有接入本机运行时检测。";
            return;
        }

        IsDetecting = true;
        StatusMessage = "正在检测 Ollama / LM Studio / vLLM 与本机硬件…";
        try
        {
            var advice = await _advisor.AdviseAsync(CancellationToken.None);
            HardwareText = FormatHardware(advice);
            AdviceText = advice.Rationale;
            HasAdvice = true;
            Runtimes.Clear();
            foreach (var runtime in advice.Runtimes)
            {
                Runtimes.Add(new LocalRuntimeRow(runtime.Name, runtime.BaseUrl, runtime.Models));
            }

            StatusMessage = advice.Runtimes.Count == 0
                ? "未发现本机运行时。可安装 Ollama / LM Studio，或稍后在设置页填写云端/内网端点。"
                : $"发现 {advice.Runtimes.Count} 个本机运行时；建议 {advice.RecommendedModelHint}";
            UseRecommendedCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(CanUseRecommended));
            OnPropertyChanged(nameof(RecommendedButtonText));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or HttpRequestException)
        {
            StatusMessage = "检测未完成；这不影响手动填写模型配置。";
        }
        finally
        {
            IsDetecting = false;
        }
    }

    private void UseRecommended()
    {
        var runtime = Runtimes.FirstOrDefault(row => row.Models.Count > 0);
        if (runtime is null)
        {
            StatusMessage = "没有可填入的已装模型；请先在运行时中安装模型。";
            return;
        }

        _modelConfig.ChatTier = _modelConfig.TierOptions.First(option => option.Value == "LocalOffline");
        _modelConfig.ChatBaseUrl = runtime.BaseUrl;
        _modelConfig.ChatModel = runtime.Models[0];
        StatusMessage = $"已填入 {runtime.Name} / {runtime.Models[0]}；请点「测试连接」确认后再保存。";
    }

    private static string FormatHardware(LocalModelAdvice advice)
    {
        var memory = advice.AvailableMemoryBytes <= 0
            ? "内存未知"
            : $"{advice.AvailableMemoryBytes / (1024d * 1024d * 1024d):F0} GB 可用内存";
        var disk = advice.DataDiskFreeBytes <= 0
            ? "磁盘未知"
            : $"数据盘剩余 {advice.DataDiskFreeBytes / (1024d * 1024d * 1024d):F1} GB";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{memory} · {advice.LogicalCores} 核 · {disk}");
    }
}

/// <summary>Display row for one discovered loopback runtime.</summary>
public sealed record LocalRuntimeRow(string Name, string BaseUrl, IReadOnlyList<string> Models)
{
    public string ModelSummary => Models.Count == 0
        ? "未发现模型"
        : string.Join("、", Models.Take(4));
}
