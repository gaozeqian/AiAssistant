using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>One rail entry in the settings window; owns the view model the category view binds to.</summary>
public sealed record SettingsCategoryItem(
    SettingsCategory Key,
    string Title,
    string Description,
    object ViewModel,
    Func<bool>? IsDirty = null,
    Func<CancellationToken, Task>? SaveAsync = null,
    Func<CancellationToken, Task>? DiscardAsync = null,
    bool RestartRequired = false,
    Func<bool>? NeedsRestartAfterSave = null) : ISettingsCategory
{
    public bool HasUnsavedChanges =>
        IsDirty?.Invoke() ?? (ViewModel as IUnsavedChangesSource)?.HasUnsavedChanges == true;

    Task ISettingsCategory.SaveAsync(CancellationToken ct) =>
        SaveAsync?.Invoke(ct) ?? Task.CompletedTask;

    Task ISettingsCategory.DiscardAsync(CancellationToken ct) =>
        DiscardAsync?.Invoke(ct) ?? Task.CompletedTask;
}

/// <summary>One search hit; navigation lands on the category that owns the setting.</summary>
public sealed record SettingsSearchResult(
    SettingsCategory Category,
    string CategoryTitle,
    string Title,
    string Keywords,
    string? AnchorAutomationName = null);

/// <summary>
/// Hosts the settings categories, the category search index and the dirty/restart prompts.
/// Categories share the same view-model instances as the rest of the app; nothing is copied.
/// </summary>
public sealed class SettingsWindowViewModel : ObservableObject, IDisposable
{
    private readonly IReadOnlyList<SettingsSearchResult> _searchIndex;
    private int _selectedCategoryIndex;
    private string _searchText = string.Empty;
    private SettingsSearchResult? _selectedSearchResult;

    public SettingsWindowViewModel(
        SettingsViewModel settings,
        CaptureControlViewModel capture,
        VoiceControlViewModel? voice = null,
        DataManagementViewModel? data = null,
        ReportsViewModel? reports = null,
        GeneralSettingsViewModel? general = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(capture);

        var categories = new List<SettingsCategoryItem>();

        if (general is not null)
        {
            categories.Add(new SettingsCategoryItem(
                SettingsCategory.General,
                "常规与外观",
                "主题、启动与窗口行为、键盘快捷键与首启向导。",
                general));
        }

        categories.Add(new SettingsCategoryItem(
            SettingsCategory.Capture,
            "采集",
            "采集状态、立即快照、文件采集范围与采集节奏。",
            capture,
            IsDirty: () => capture.HasCapturePageChanges,
            SaveAsync: async _ => await capture.SaveCaptureSettingsCommand.ExecuteAsync(null),
            DiscardAsync: _ =>
            {
                capture.DiscardCapturePageChanges();
                return Task.CompletedTask;
            },
            RestartRequired: true,
            NeedsRestartAfterSave: () => capture.LastCaptureSaveRequiresRestart));

        categories.Add(new SettingsCategoryItem(
            SettingsCategory.Privacy,
            "隐私与证据",
            "敏感截图遮罩、今日采集透明度、证据通道与应用/窗口黑名单。",
            capture,
            IsDirty: () => capture.HasPrivacyChanges,
            SaveAsync: async _ => await capture.SaveBlacklistCommand.ExecuteAsync(null),
            DiscardAsync: _ =>
            {
                capture.DiscardPrivacyChanges();
                return Task.CompletedTask;
            }));

        if (voice is not null)
        {
            categories.Add(new SettingsCategoryItem(
                SettingsCategory.Voice,
                "语音",
                "唤醒、识别引擎、命令音频与最近命令记录。",
                voice,
                SaveAsync: async _ => await voice.SaveVoiceEngineCommand.ExecuteAsync(null),
                DiscardAsync: _ =>
                {
                    voice.DiscardChanges();
                    return Task.CompletedTask;
                },
                RestartRequired: true));
        }

        if (reports is not null)
        {
            categories.Add(new SettingsCategoryItem(
                SettingsCategory.Reports,
                "日报与模板",
                "自动日报/周报、默认模板与章节。",
                reports,
                IsDirty: () => reports.HasUnsavedChanges,
                SaveAsync: async _ =>
                {
                    if (reports.HasScheduleSettings)
                    {
                        await reports.SaveScheduleCommand.ExecuteAsync(null);
                        await reports.SaveWeeklyScheduleCommand.ExecuteAsync(null);
                    }
                },
                DiscardAsync: _ =>
                {
                    reports.DiscardChanges();
                    return Task.CompletedTask;
                }));
        }

        categories.Add(new SettingsCategoryItem(
            SettingsCategory.Model,
            "模型与端点",
            "对话/向量模型、本机运行时、数据边界与公网授权。",
            settings,
            IsDirty: () => settings.HasUnsavedModelChanges,
            SaveAsync: async _ => await settings.ModelConfig.SaveModelConfigurationCommand.ExecuteAsync(null),
            DiscardAsync: _ =>
            {
                settings.ModelConfig.DiscardChanges();
                return Task.CompletedTask;
            },
            RestartRequired: true));

        categories.Add(new SettingsCategoryItem(
            SettingsCategory.Projects,
            "项目、归因与分类",
            "项目、规则与应用分类覆盖把窗口标题、应用名、浏览器路径或文件名映射到项目与报告分类。",
            settings.Projects,
            IsDirty: () => settings.Projects.HasUnsavedChanges,
            SaveAsync: async _ => await settings.Projects.SaveChangesAsync(),
            DiscardAsync: _ =>
            {
                settings.Projects.DiscardChanges();
                return Task.CompletedTask;
            }));

        categories.Add(new SettingsCategoryItem(
            SettingsCategory.Calendar,
            "日历",
            "只读的本地 .ics 或 HTTPS CalDAV，只作为日报/周报的背景。",
            settings.Calendar,
            IsDirty: () => settings.Calendar.HasUnsavedChanges,
            SaveAsync: async _ => await settings.Calendar.SaveCommand.ExecuteAsync(null),
            DiscardAsync: _ =>
            {
                settings.Calendar.DiscardChanges();
                return Task.CompletedTask;
            }));

        categories.Add(new SettingsCategoryItem(
            SettingsCategory.Mcp,
            "本地 MCP",
            "只读本地 MCP 的开关、端口与访问令牌。",
            settings,
            IsDirty: () => settings.HasUnsavedMcpChanges,
            SaveAsync: async _ => await settings.SaveMcpPortCommand.ExecuteAsync(null),
            DiscardAsync: _ =>
            {
                settings.DiscardMcpPort();
                return Task.CompletedTask;
            },
            RestartRequired: true));

        if (data is not null)
        {
            categories.Add(new SettingsCategoryItem(
                SettingsCategory.Data,
                "数据与存储",
                "数据位置、保留期、加密备份与恢复、按日或全量删除。",
                data,
                SaveAsync: async _ =>
                {
                    if (data.HasRetentionSettings)
                    {
                        await data.SaveRetentionCommand.ExecuteAsync(null);
                    }
                },
                DiscardAsync: _ =>
                {
                    data.DiscardRetentionChanges();
                    return Task.CompletedTask;
                }));
        }

        Categories = categories;
        _searchIndex = BuildSearchIndex(categories);
    }

    public IReadOnlyList<SettingsCategoryItem> Categories { get; }

    /// <summary>Raised after a save that needs a restart; the window shows 立即重启 / 稍后.</summary>
    public event Action? RestartRequested;

    /// <summary>Raised when a search hit names a control to scroll to and focus.</summary>
    public event Action<string>? SearchAnchorRequested;

    public int SelectedCategoryIndex
    {
        get => _selectedCategoryIndex;
        set
        {
            var clamped = Math.Clamp(value, 0, Math.Max(0, Categories.Count - 1));
            if (clamped == _selectedCategoryIndex)
            {
                return;
            }

            _selectedCategoryIndex = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedCategory));
            OnPropertyChanged(nameof(CurrentCategoryViewModel));
            OnPropertyChanged(nameof(CurrentCategoryTitle));
            OnPropertyChanged(nameof(CurrentCategoryDescription));
        }
    }

    public SettingsCategoryItem? SelectedCategory =>
        Categories.Count == 0 ? null : Categories[Math.Clamp(SelectedCategoryIndex, 0, Categories.Count - 1)];

    public object? CurrentCategoryViewModel => SelectedCategory?.ViewModel;

    public string CurrentCategoryTitle => SelectedCategory?.Title ?? string.Empty;

    public string CurrentCategoryDescription => SelectedCategory?.Description ?? string.Empty;

    /// <summary>True when any category would lose edits on close; the window prompts before closing.</summary>
    public bool HasUnsavedChanges => Categories.Any(category => category.HasUnsavedChanges);

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value))
            {
                return;
            }

            SearchResults.Clear();
            if (!string.IsNullOrWhiteSpace(value))
            {
                foreach (var result in _searchIndex
                             .Where(entry => Matches(entry, value))
                             .Take(20))
                {
                    SearchResults.Add(result);
                }
            }

            OnPropertyChanged(nameof(IsSearching));
        }
    }

    public bool IsSearching => !string.IsNullOrWhiteSpace(SearchText);

    public ObservableCollection<SettingsSearchResult> SearchResults { get; } = [];

    public SettingsSearchResult? SelectedSearchResult
    {
        get => _selectedSearchResult;
        set
        {
            if (!SetProperty(ref _selectedSearchResult, value) || value is null)
            {
                return;
            }

            SelectCategory(value.Category);
            SearchText = string.Empty;
            _selectedSearchResult = null;
            OnPropertyChanged(nameof(SelectedSearchResult));
            if (value.AnchorAutomationName is { Length: > 0 } anchor)
            {
                SearchAnchorRequested?.Invoke(anchor);
            }
        }
    }

    /// <summary>Programmatic navigation (status bar / deep link); falls back to the first category.</summary>
    public void SelectCategory(SettingsCategory category)
    {
        var index = -1;
        for (var i = 0; i < Categories.Count; i++)
        {
            if (Categories[i].Key == category)
            {
                index = i;
                break;
            }
        }

        SelectedCategoryIndex = index >= 0 ? index : 0;
    }

    /// <summary>Called by the window after the user confirms the restart prompt.</summary>
    public void RequestRestart() => RestartRequested?.Invoke();

    public void Dispose()
    {
        // Categories are owned by the composition root (shared with the shell); nothing to dispose.
    }

    private static List<SettingsSearchResult> BuildSearchIndex(
        IReadOnlyList<SettingsCategoryItem> categories)
    {
        var index = new List<SettingsSearchResult>();
        foreach (var category in categories)
        {
            index.Add(new SettingsSearchResult(
                category.Key,
                category.Title,
                category.Title,
                $"{category.Title} {category.Description}"));
        }

        void Add(SettingsCategory category, string title, string keywords, string? anchor = null)
        {
            var categoryTitle = categories.FirstOrDefault(item => item.Key == category)?.Title ?? string.Empty;
            if (categoryTitle.Length > 0)
            {
                index.Add(new SettingsSearchResult(category, categoryTitle, title, keywords, anchor));
            }
        }

        Add(SettingsCategory.General, "主题", "外观 深色 浅色 跟随系统", "主题跟随系统");
        Add(SettingsCategory.General, "启动时显示主窗口", "启动 窗口 托盘", "启动时显示主窗口");
        Add(SettingsCategory.General, "开机自启", "随系统启动 登录 启动", "开机自启");
        Add(SettingsCategory.General, "键盘快捷键", "F1 Ctrl", "查看键盘快捷键");
        Add(SettingsCategory.General, "首启向导", "重新打开 权限 模型 隐私", "重新打开首启向导");
        Add(SettingsCategory.Capture, "立即快照", "截图 手动 采集状态", "立即快照");
        Add(SettingsCategory.Capture, "文件采集白名单", "目录 采集范围", "文件采集白名单目录");
        Add(SettingsCategory.Capture, "采集节奏", "空闲 补帧 秒", "采集空闲秒数");
        Add(SettingsCategory.Privacy, "敏感截图遮罩", "密码 密钥 银行卡 隐私", "自动隐藏敏感截图");
        Add(SettingsCategory.Privacy, "今日采集了什么", "透明度 应用 来源 排除", "刷新今日采集面板");
        Add(SettingsCategory.Privacy, "证据通道", "会议转录 浏览器标签页", "会议转录");
        Add(SettingsCategory.Privacy, "应用与窗口黑名单", "排除 隐私 浏览器", "应用与窗口黑名单关键字");
        Add(SettingsCategory.Voice, "唤醒提示音", "语音 唤醒词", "唤醒提示音");
        Add(SettingsCategory.Voice, "命令音频", "留存 重听 清理", "记录命令音频");
        Add(SettingsCategory.Voice, "识别引擎", "sherpa whisper ASR", "识别引擎");
        Add(SettingsCategory.Voice, "命令记录", "历史 重听 清理", "刷新命令记录");
        Add(SettingsCategory.Reports, "自动日报", "定时 每天 报告", "自动日报设置");
        Add(SettingsCategory.Reports, "自动周报", "定时 每周 报告", "自动周报设置");
        Add(SettingsCategory.Reports, "报告模板", "章节 站会 输出对象", "报告模板设置");
        Add(SettingsCategory.Model, "对话模型", "端点 模型名 接口地址 密钥", "对话模型名");
        Add(SettingsCategory.Model, "向量模型", "embedding 语义检索", "向量模型名");
        Add(SettingsCategory.Model, "本机运行时", "Ollama LM Studio vLLM", "检测本机模型运行时");
        Add(SettingsCategory.Model, "数据边界", "数据地图 外发 模型请求 本地 MCP", "数据边界");
        Add(SettingsCategory.Model, "公网授权", "PublicCloud 数据边界", "确认公网模型数据边界");
        Add(SettingsCategory.Projects, "项目", "归因 规则", "新项目名");
        Add(SettingsCategory.Projects, "应用分类覆盖", "类别 应用名 报告分类", "应用分类覆盖");
        Add(SettingsCategory.Calendar, "日历", "ics CalDAV 同步", "日历来源");
        Add(SettingsCategory.Mcp, "本地 MCP", "端口 令牌 loopback", "本地 MCP 访问令牌");
        Add(SettingsCategory.Data, "数据目录", "路径 打开 存储位置", "数据目录");
        Add(SettingsCategory.Data, "保留与清理", "媒体 命令音频 存储上限", "保存保留设置");
        Add(SettingsCategory.Data, "加密备份", "恢复 导出 ZIP", "导出加密备份");
        Add(SettingsCategory.Data, "删除数据", "按日 清空 隐私", "删除该日数据");

        return index;
    }

    private static bool Matches(SettingsSearchResult entry, string query) =>
        entry.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        entry.CategoryTitle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        entry.Keywords.Contains(query, StringComparison.OrdinalIgnoreCase);
}
