using System.Globalization;
using System.Text.Json;
using AiAssistant.Application.UseCases;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>
/// 自动日报 / 自动周报的设置块：两个 Expander 的展开状态、时间与开关、保存命令。
/// 从 <see cref="ReportsViewModel"/> 拆出——此前日报、周报、区间报告、导出、调度五条链路
/// 共处一个 1165 行的类里，改任一条都要理解其余四条。
/// </summary>
public sealed class ReportScheduleEditor : ObservableObject
{
    private readonly ReportScheduleSettingsUseCase? _scheduleSettings;

    private bool _isDailyExpanded;
    private bool _isWeeklyExpanded;
    private TimeSpan? _dailyTime;
    private bool _dailyEnabled;
    private string _dailyStatus = string.Empty;
    private bool _weeklyEnabled;
    private WeekdayOption _weeklyDay = WeekdayOption.All[6];
    private TimeSpan? _weeklyTime;
    private string _weeklyStatus = string.Empty;
    private bool _isSaving;

    public ReportScheduleEditor(ReportScheduleSettingsUseCase? scheduleSettings)
    {
        _scheduleSettings = scheduleSettings;
        SaveCommand = new AsyncRelayCommand(SaveAsync);
        SaveWeeklyCommand = new AsyncRelayCommand(SaveWeeklyAsync);
    }

    public IAsyncRelayCommand SaveCommand { get; }

    public IAsyncRelayCommand SaveWeeklyCommand { get; }

    public IReadOnlyList<WeekdayOption> WeekdayOptions { get; } = WeekdayOption.All;

    /// <summary>设置存储不可用时整块隐藏，避免给出保存不了的控件。</summary>
    public bool HasSettings => _scheduleSettings is not null;

    /// <summary>自动日报设置块的展开状态：双向绑定到 Expander；保存后收起。</summary>
    public bool IsDailyExpanded
    {
        get => _isDailyExpanded;
        set => SetProperty(ref _isDailyExpanded, value);
    }

    public bool IsWeeklyExpanded
    {
        get => _isWeeklyExpanded;
        set => SetProperty(ref _isWeeklyExpanded, value);
    }

    /// <summary>Local wall-clock time for the automatic previous-day check.</summary>
    public TimeSpan? DailyTime
    {
        get => _dailyTime;
        set
        {
            if (SetProperty(ref _dailyTime, value))
            {
                OnPropertyChanged(nameof(DailySummary));
            }
        }
    }

    public bool DailyEnabled
    {
        get => _dailyEnabled;
        set
        {
            if (SetProperty(ref _dailyEnabled, value))
            {
                OnPropertyChanged(nameof(DailySummary));
            }
        }
    }

    public string DailyStatus
    {
        get => _dailyStatus;
        private set
        {
            if (SetProperty(ref _dailyStatus, value))
            {
                OnPropertyChanged(nameof(DailySummary));
            }
        }
    }

    /// <summary>折叠状态下的摘要：一眼看出自动日报是否开启、几点执行。</summary>
    public string DailySummary => DailyEnabled
        ? $"已启用 · 每天 {DailyTime?.ToString(@"hh\:mm", CultureInfo.InvariantCulture) ?? "--:--"}"
        : "已关闭";

    /// <summary>自动周报：周几 + 时间，与自动日报共用同一个设置文件。</summary>
    public bool WeeklyEnabled
    {
        get => _weeklyEnabled;
        set
        {
            if (SetProperty(ref _weeklyEnabled, value))
            {
                OnPropertyChanged(nameof(WeeklySummary));
            }
        }
    }

    public WeekdayOption WeeklyDay
    {
        get => _weeklyDay;
        set
        {
            if (SetProperty(ref _weeklyDay, value))
            {
                OnPropertyChanged(nameof(WeeklySummary));
            }
        }
    }

    public TimeSpan? WeeklyTime
    {
        get => _weeklyTime;
        set
        {
            if (SetProperty(ref _weeklyTime, value))
            {
                OnPropertyChanged(nameof(WeeklySummary));
            }
        }
    }

    public string WeeklyStatus
    {
        get => _weeklyStatus;
        private set
        {
            if (SetProperty(ref _weeklyStatus, value))
            {
                OnPropertyChanged(nameof(WeeklySummary));
            }
        }
    }

    public string WeeklySummary => !WeeklyEnabled ? "已关闭"
        : WeeklyDay.Day == DayOfWeek.Sunday ? "已启用 · 周日设定顺延至周一 00:00"
        : $"已启用 · 每周{WeeklyDay.Label} {WeeklyTime?.ToString(@"hh\:mm", CultureInfo.InvariantCulture) ?? "--:--"}";

    public bool IsSaving
    {
        get => _isSaving;
        private set => SetProperty(ref _isSaving, value);
    }

    /// <summary>收起两个设置块；切换模式或保存后调用。</summary>
    public void Collapse()
    {
        IsDailyExpanded = false;
        IsWeeklyExpanded = false;
    }

    public void Load()
    {
        if (_scheduleSettings is null)
        {
            return;
        }

        try
        {
            var settings = _scheduleSettings.Get();
            DailyTime = settings.DailyLocalTime.ToTimeSpan();
            DailyEnabled = settings.Enabled;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            DailyStatus = "读取自动日报设置失败。";
        }
    }

    public void LoadWeekly()
    {
        if (_scheduleSettings is null)
        {
            return;
        }

        try
        {
            var settings = _scheduleSettings.Get();
            WeeklyEnabled = settings.WeeklyEnabled;
            WeeklyDay = WeekdayOption.From(settings.WeeklyDay);
            WeeklyTime = settings.WeeklyLocalTime.ToTimeSpan();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            WeeklyStatus = "读取自动周报设置失败。";
        }
    }

    private async Task SaveAsync()
    {
        if (_scheduleSettings is null || IsSaving)
        {
            return;
        }

        if (DailyTime is null)
        {
            DailyStatus = "请选择自动检查时间。";
            return;
        }

        IsSaving = true;
        try
        {
            var time = TimeOnly.FromTimeSpan(DailyTime.Value);
            await _scheduleSettings.SaveAsync(time, DailyEnabled);
            DailyStatus = "已保存";
            IsDailyExpanded = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            DailyStatus = "保存自动日报设置失败，请检查数据目录权限。";
        }
        finally
        {
            IsSaving = false;
        }
    }

    private async Task SaveWeeklyAsync()
    {
        if (_scheduleSettings is null || IsSaving)
        {
            return;
        }

        if (WeeklyTime is null)
        {
            WeeklyStatus = "请选择自动周报时间。";
            return;
        }

        IsSaving = true;
        try
        {
            var time = TimeOnly.FromTimeSpan(WeeklyTime.Value);
            await _scheduleSettings.SaveWeeklyAsync(WeeklyEnabled, WeeklyDay.Day, time);
            WeeklyStatus = "已保存";
            IsWeeklyExpanded = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            WeeklyStatus = "保存自动周报设置失败，请检查数据目录权限。";
        }
        finally
        {
            IsSaving = false;
        }
    }
}
