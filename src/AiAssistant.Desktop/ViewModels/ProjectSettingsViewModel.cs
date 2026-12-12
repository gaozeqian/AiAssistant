using System.Collections.ObjectModel;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>
/// Small project/rule editor used by the settings page. Rules are intentionally explicit strings;
/// P0 does not infer projects from the model, and a bad regex is rejected before it is stored.
/// </summary>
public sealed class ProjectSettingsViewModel : ObservableObject
{
    private readonly IProjectRepository? _repository;
    private readonly IUserPreferencesAdmin? _preferences;
    private IReadOnlyList<ProjectRule> _allRules = [];
    private string _categoryOverridesText = string.Empty;
    private string _savedCategoryOverridesText = string.Empty;
    private string _categoryOverridesStatusMessage = string.Empty;
    private ProjectRow? _selectedProject;
    private ProjectRuleRow? _selectedRule;
    private string _newProjectName = string.Empty;
    private string _newProjectDescription = string.Empty;
    private string _projectName = string.Empty;
    private string _projectDescription = string.Empty;
    private bool _projectArchived;
    private string _rulePattern = string.Empty;
    private int _rulePriority = 100;
    private bool _ruleEnabled = true;
    private ProjectRuleFieldOption _ruleField;
    private ProjectRuleMatchOption _ruleMatch;
    private string _statusMessage = "项目规则只影响报告归因，不改写原始活动。";
    private string _savedProjectName = string.Empty;
    private string _savedProjectDescription = string.Empty;
    private bool _savedProjectArchived;
    private string _savedRulePattern = string.Empty;
    private int _savedRulePriority = 100;
    private bool _savedRuleEnabled = true;
    private ProjectRuleField _savedRuleField = ProjectRuleField.AppName;
    private ProjectRuleMatch _savedRuleMatch = ProjectRuleMatch.Contains;
    private bool _isBusy;

    public ProjectSettingsViewModel(
        IProjectRepository? repository = null,
        IUserPreferencesAdmin? preferences = null)
    {
        _repository = repository;
        _preferences = preferences;
        _categoryOverridesText = FormatCategoryOverrides(preferences?.Current.AppCategoryOverrides);
        _savedCategoryOverridesText = _categoryOverridesText;
        _ruleField = FieldOptions[0];
        _ruleMatch = MatchOptions[0];
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => HasRepository && !IsBusy);
        AddProjectCommand = new AsyncRelayCommand(AddProjectAsync, () => HasRepository && !IsBusy);
        SaveProjectCommand = new AsyncRelayCommand(SaveProjectAsync, () => HasRepository && SelectedProject is not null && !IsBusy);
        DeleteProjectCommand = new AsyncRelayCommand(DeleteProjectAsync, () => HasRepository && SelectedProject is not null && !IsBusy);
        AddRuleCommand = new AsyncRelayCommand(AddRuleAsync, () => HasRepository && SelectedProject is not null && !IsBusy);
        SaveRuleCommand = new AsyncRelayCommand(SaveRuleAsync, () => HasRepository && SelectedRule is not null && !IsBusy);
        DeleteRuleCommand = new AsyncRelayCommand(DeleteRuleAsync, () => HasRepository && SelectedRule is not null && !IsBusy);
        SaveCategoryOverridesCommand = new AsyncRelayCommand(SaveCategoryOverridesAsync);
    }

    public ObservableCollection<ProjectRow> Projects { get; } = [];

    public ObservableCollection<ProjectRuleRow> Rules { get; } = [];

    public IReadOnlyList<ProjectRuleFieldOption> FieldOptions { get; } =
    [
        new(ProjectRuleField.AppName, "应用名"),
        new(ProjectRuleField.WindowTitle, "窗口标题"),
        new(ProjectRuleField.BrowserHost, "浏览器 Host"),
        new(ProjectRuleField.BrowserPath, "浏览器路径"),
        new(ProjectRuleField.FileName, "文件名"),
        new(ProjectRuleField.Extension, "扩展名")
    ];

    public IReadOnlyList<ProjectRuleMatchOption> MatchOptions { get; } =
    [
        new(ProjectRuleMatch.Contains, "包含"),
        new(ProjectRuleMatch.Regex, "正则"),
        new(ProjectRuleMatch.Glob, "通配符")
    ];

    /// <summary>
    /// Raised after a project is created, updated or deleted. The timeline's assignment dropdown
    /// lives in another view model and must follow the repository without an app restart.
    /// </summary>
    public event EventHandler? ProjectsChanged;

    public IAsyncRelayCommand RefreshCommand { get; }

    public IAsyncRelayCommand AddProjectCommand { get; }

    public IAsyncRelayCommand SaveProjectCommand { get; }

    public IAsyncRelayCommand DeleteProjectCommand { get; }

    public IAsyncRelayCommand AddRuleCommand { get; }

    public IAsyncRelayCommand SaveRuleCommand { get; }

    public IAsyncRelayCommand DeleteRuleCommand { get; }

    public IAsyncRelayCommand SaveCategoryOverridesCommand { get; }

    public bool HasRepository => _repository is not null;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value))
            {
                return;
            }

            RefreshCommand.NotifyCanExecuteChanged();
            AddProjectCommand.NotifyCanExecuteChanged();
            SaveProjectCommand.NotifyCanExecuteChanged();
            DeleteProjectCommand.NotifyCanExecuteChanged();
            AddRuleCommand.NotifyCanExecuteChanged();
            SaveRuleCommand.NotifyCanExecuteChanged();
            DeleteRuleCommand.NotifyCanExecuteChanged();
        }
    }

    public ProjectRow? SelectedProject
    {
        get => _selectedProject;
        set
        {
            if (!SetProperty(ref _selectedProject, value))
            {
                return;
            }

            ProjectName = value?.Name ?? string.Empty;
            ProjectDescription = value?.Description ?? string.Empty;
            ProjectArchived = value?.Archived ?? false;
            CaptureProjectBaseline();
            OnPropertyChanged(nameof(HasSelectedProject));
            RebuildRules();
            NotifyCommandStates();
        }
    }

    public bool HasSelectedProject => SelectedProject is not null;

    /// <summary>True when the selected project's draft differs from its saved row.</summary>
    public bool HasProjectChanges => SelectedProject is not null &&
        (ProjectName != _savedProjectName ||
         ProjectDescription != _savedProjectDescription ||
         ProjectArchived != _savedProjectArchived);

    /// <summary>True when the selected rule's draft differs from its saved row.</summary>
    public bool HasRuleChanges => SelectedRule is not null &&
        (RulePattern != _savedRulePattern ||
         RulePriority != _savedRulePriority ||
         RuleEnabled != _savedRuleEnabled ||
         RuleField.Kind != _savedRuleField ||
         RuleMatch.Kind != _savedRuleMatch);

    /// <summary>A typed name means the user has an unsaved new project draft.</summary>
    public bool HasNewProjectChanges => !string.IsNullOrWhiteSpace(NewProjectName);

    /// <summary>每行一条「应用名=类别」，把应用名映射到日报/周报的统计类别。</summary>
    public string CategoryOverridesText
    {
        get => _categoryOverridesText;
        set
        {
            if (SetProperty(ref _categoryOverridesText, value))
            {
                OnPropertyChanged(nameof(HasCategoryOverrideChanges));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public string CategoryOverridesStatusMessage
    {
        get => _categoryOverridesStatusMessage;
        private set => SetProperty(ref _categoryOverridesStatusMessage, value);
    }

    public bool HasCategoryOverrideChanges =>
        !string.Equals(CategoryOverridesText, _savedCategoryOverridesText, StringComparison.Ordinal);

    public bool HasUnsavedChanges =>
        HasProjectChanges || HasRuleChanges || HasNewProjectChanges || HasCategoryOverrideChanges;

    /// <summary>Drops project/rule drafts; the settings window uses this for 放弃修改.</summary>
    public void DiscardChanges()
    {
        if (SelectedProject is { } project)
        {
            ProjectName = project.Name;
            ProjectDescription = project.Description ?? string.Empty;
            ProjectArchived = project.Archived;
        }

        if (SelectedRule is { } rule)
        {
            RulePattern = rule.Pattern;
            RulePriority = rule.Priority;
            RuleEnabled = rule.Enabled;
            RuleField = FieldOptions.First(option => option.Kind == rule.Field);
            RuleMatch = MatchOptions.First(option => option.Kind == rule.Match);
        }

        CategoryOverridesText = _preferences is null
            ? _savedCategoryOverridesText
            : FormatCategoryOverrides(_preferences.Current.AppCategoryOverrides);
        _savedCategoryOverridesText = CategoryOverridesText;
        NewProjectName = string.Empty;
        NewProjectDescription = string.Empty;
        CaptureProjectBaseline();
        CaptureRuleBaseline();
        OnPropertyChanged(nameof(HasCategoryOverrideChanges));
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    private void CaptureProjectBaseline()
    {
        _savedProjectName = ProjectName;
        _savedProjectDescription = ProjectDescription;
        _savedProjectArchived = ProjectArchived;
        OnPropertyChanged(nameof(HasProjectChanges));
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    private void CaptureRuleBaseline()
    {
        _savedRulePattern = RulePattern;
        _savedRulePriority = RulePriority;
        _savedRuleEnabled = RuleEnabled;
        _savedRuleField = RuleField.Kind;
        _savedRuleMatch = RuleMatch.Kind;
        OnPropertyChanged(nameof(HasRuleChanges));
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    public ProjectRuleRow? SelectedRule
    {
        get => _selectedRule;
        set
        {
            if (!SetProperty(ref _selectedRule, value))
            {
                return;
            }

            RulePattern = value?.Pattern ?? string.Empty;
            RulePriority = value?.Priority ?? 100;
            RuleEnabled = value?.Enabled ?? true;
            if (value is not null)
            {
                RuleField = FieldOptions.First(option => option.Kind == value.Field);
                RuleMatch = MatchOptions.First(option => option.Kind == value.Match);
            }

            CaptureRuleBaseline();
            NotifyCommandStates();
        }
    }

    public string NewProjectName
    {
        get => _newProjectName;
        set
        {
            if (SetProperty(ref _newProjectName, value))
            {
                OnPropertyChanged(nameof(HasNewProjectChanges));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public string NewProjectDescription
    {
        get => _newProjectDescription;
        set
        {
            if (SetProperty(ref _newProjectDescription, value))
            {
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public string ProjectName
    {
        get => _projectName;
        set
        {
            if (SetProperty(ref _projectName, value))
            {
                OnPropertyChanged(nameof(HasProjectChanges));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public string ProjectDescription
    {
        get => _projectDescription;
        set
        {
            if (SetProperty(ref _projectDescription, value))
            {
                OnPropertyChanged(nameof(HasProjectChanges));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public bool ProjectArchived
    {
        get => _projectArchived;
        set
        {
            if (SetProperty(ref _projectArchived, value))
            {
                OnPropertyChanged(nameof(HasProjectChanges));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public string RulePattern
    {
        get => _rulePattern;
        set
        {
            if (SetProperty(ref _rulePattern, value))
            {
                OnPropertyChanged(nameof(HasRuleChanges));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public int RulePriority
    {
        get => _rulePriority;
        set
        {
            if (SetProperty(ref _rulePriority, value))
            {
                OnPropertyChanged(nameof(HasRuleChanges));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public bool RuleEnabled
    {
        get => _ruleEnabled;
        set
        {
            if (SetProperty(ref _ruleEnabled, value))
            {
                OnPropertyChanged(nameof(HasRuleChanges));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public ProjectRuleFieldOption RuleField
    {
        get => _ruleField;
        set
        {
            if (SetProperty(ref _ruleField, value))
            {
                OnPropertyChanged(nameof(HasRuleChanges));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

    public ProjectRuleMatchOption RuleMatch
    {
        get => _ruleMatch;
        set
        {
            if (SetProperty(ref _ruleMatch, value))
            {
                OnPropertyChanged(nameof(HasRuleChanges));
                OnPropertyChanged(nameof(HasUnsavedChanges));
            }
        }
    }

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

    public async Task InitializeAsync()
    {
        if (!HasRepository)
        {
            StatusMessage = "当前环境没有接入项目规则存储。";
            return;
        }

        await RefreshAsync();
    }

    /// <summary>Persists projects, rules and app-category overrides; used by the settings save prompt.</summary>
    public async Task SaveChangesAsync()
    {
        if (IsBusy || !HasUnsavedChanges || (_repository is null && !HasCategoryOverrideChanges))
        {
            return;
        }

        IsBusy = true;
        try
        {
            if (HasCategoryOverrideChanges)
            {
                await SaveCategoryOverridesAsync();
            }

            if (_repository is not null)
            {
                if (HasNewProjectChanges)
                {
                    await _repository.CreateProjectAsync(
                        NewProjectName.Trim(),
                        NewProjectDescription,
                        CancellationToken.None);
                    NewProjectName = string.Empty;
                    NewProjectDescription = string.Empty;
                }

                if (HasProjectChanges && SelectedProject is { } project)
                {
                    await _repository.UpdateProjectAsync(
                        project.Id,
                        ProjectName,
                        ProjectDescription,
                        ProjectArchived,
                        CancellationToken.None);
                }

                if (HasRuleChanges && SelectedRule is { } rule)
                {
                    await _repository.UpdateRuleAsync(
                        rule.Id,
                        RuleField.Kind,
                        RuleMatch.Kind,
                        RulePattern,
                        RulePriority,
                        RuleEnabled,
                        CancellationToken.None);
                }

                await RefreshAfterActionAsync("项目、规则与分类覆盖已保存。");
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RefreshAsync()
    {
        if (_repository is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await RefreshCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Reloads data without the busy guard; callers that already own IsBusy use this.</summary>
    private async Task RefreshCoreAsync()
    {
        if (_repository is null)
        {
            return;
        }

        try
        {
            var projectId = SelectedProject?.Id;
            var projects = await _repository.ListProjectsAsync(CancellationToken.None);
            _allRules = await _repository.ListRulesAsync(CancellationToken.None);
            Projects.Clear();
            foreach (var project in projects)
            {
                Projects.Add(new ProjectRow(project));
            }

            SelectedProject = Projects.FirstOrDefault(item => item.Id == projectId) ?? Projects.FirstOrDefault();
            StatusMessage = Projects.Count == 0
                ? "还没有项目。先创建一个项目，再添加应用/标题/URL 规则。"
                : $"已加载 {Projects.Count} 个项目、{_allRules.Count} 条规则。";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Fire-and-forget during settings construction: a missing/locked projects table must
            // surface as page status, never as an unobserved task exception.
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Desktop.ProjectSettingsViewModel.RefreshCore",
                ex);
            StatusMessage = "读取项目规则失败；请检查本地存储或数据库迁移状态。";
        }
    }

    private async Task AddProjectAsync()
    {
        if (_repository is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var createdName = NewProjectName.Trim();
            await _repository.CreateProjectAsync(createdName, NewProjectDescription, CancellationToken.None);
            NewProjectName = string.Empty;
            NewProjectDescription = string.Empty;
            await RefreshAfterActionAsync("项目已创建。");
            SelectedProject = Projects.FirstOrDefault(item =>
                string.Equals(item.Name, createdName, StringComparison.OrdinalIgnoreCase)) ?? SelectedProject;
            ProjectsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SaveProjectAsync()
    {
        if (_repository is null || SelectedProject is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var updated = await _repository.UpdateProjectAsync(
                SelectedProject.Id,
                ProjectName,
                ProjectDescription,
                ProjectArchived,
                CancellationToken.None);
            await RefreshAfterActionAsync(updated ? "项目已保存。" : "项目不存在，未保存。");
            if (updated)
            {
                ProjectsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task DeleteProjectAsync()
    {
        if (_repository is null || SelectedProject is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var deleted = await _repository.DeleteProjectAsync(SelectedProject.Id, CancellationToken.None);
            SelectedProject = null;
            await RefreshAfterActionAsync(deleted ? "项目及其规则已删除。" : "项目不存在。");
            if (deleted)
            {
                ProjectsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            StatusMessage = "删除项目失败；请检查本地存储。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task AddRuleAsync()
    {
        if (_repository is null || SelectedProject is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _repository.CreateRuleAsync(
                SelectedProject.Id,
                RuleField.Kind,
                RuleMatch.Kind,
                RulePattern,
                RulePriority,
                CancellationToken.None);
            RulePattern = string.Empty;
            await RefreshAfterActionAsync("规则已创建；重新生成日报后生效。");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SaveRuleAsync()
    {
        if (_repository is null || SelectedRule is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var updated = await _repository.UpdateRuleAsync(
                SelectedRule.Id,
                RuleField.Kind,
                RuleMatch.Kind,
                RulePattern,
                RulePriority,
                RuleEnabled,
                CancellationToken.None);
            await RefreshAfterActionAsync(updated ? "规则已保存；重新生成日报后生效。" : "规则不存在。");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task DeleteRuleAsync()
    {
        if (_repository is null || SelectedRule is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var deleted = await _repository.DeleteRuleAsync(SelectedRule.Id, CancellationToken.None);
            SelectedRule = null;
            await RefreshAfterActionAsync(deleted ? "规则已删除。" : "规则不存在。");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            StatusMessage = "删除规则失败；请检查本地存储。";
        }
        finally
        {
            IsBusy = false;
        }
    }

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
            _savedCategoryOverridesText = CategoryOverridesText;
            OnPropertyChanged(nameof(HasCategoryOverrideChanges));
            OnPropertyChanged(nameof(HasUnsavedChanges));
            CategoryOverridesStatusMessage = invalid == 0
                ? $"已保存 {overrides.Count} 条应用分类覆盖；新报告生效。"
                : $"已保存 {overrides.Count} 条，忽略 {invalid} 行格式错误。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Core.Exceptions.AiAssistantDomainException)
        {
            CategoryOverridesStatusMessage = "分类覆盖保存失败，请检查本地存储权限。";
        }
    }

    private async Task RefreshAfterActionAsync(string message)
    {
        var projectId = SelectedProject?.Id;
        await RefreshCoreAsync();
        if (projectId is not null)
        {
            SelectedProject = Projects.FirstOrDefault(item => item.Id == projectId) ?? SelectedProject;
        }

        StatusMessage = message;
    }

    private void RebuildRules()
    {
        Rules.Clear();
        if (SelectedProject is null)
        {
            SelectedRule = null;
            return;
        }

        foreach (var rule in _allRules
                     .Where(rule => rule.ProjectId == SelectedProject.Id)
                     .OrderBy(rule => rule.Priority)
                     .ThenBy(rule => rule.Pattern, StringComparer.OrdinalIgnoreCase))
        {
            Rules.Add(new ProjectRuleRow(rule));
        }

        SelectedRule = Rules.FirstOrDefault();
    }

    private void NotifyCommandStates()
    {
        SaveProjectCommand.NotifyCanExecuteChanged();
        DeleteProjectCommand.NotifyCanExecuteChanged();
        AddRuleCommand.NotifyCanExecuteChanged();
        SaveRuleCommand.NotifyCanExecuteChanged();
        DeleteRuleCommand.NotifyCanExecuteChanged();
    }
}

public sealed record ProjectRow(ProjectDefinition Definition)
{
    public string Id => Definition.Id;

    public string Name => Definition.Name;

    public string? Description => Definition.Description;

    public bool Archived => Definition.Archived;

    public string DisplayText => Archived ? $"{Name}（已归档）" : Name;
}

public sealed record ProjectRuleRow(ProjectRule Rule)
{
    public string Id => Rule.Id;

    public ProjectRuleField Field => Rule.Field;

    public ProjectRuleMatch Match => Rule.Match;

    public string Pattern => Rule.Pattern;

    public int Priority => Rule.Priority;

    public bool Enabled => Rule.Enabled;

    public string DisplayText =>
        $"{FieldLabel(Field)} {(Match == ProjectRuleMatch.Contains ? "包含" : Match == ProjectRuleMatch.Regex ? "正则" : "通配符")} “{Pattern}” · P{Priority}" +
        (Enabled ? string.Empty : " · 已停用");

    private static string FieldLabel(ProjectRuleField field) => field switch
    {
        ProjectRuleField.AppName => "应用",
        ProjectRuleField.WindowTitle => "标题",
        ProjectRuleField.BrowserHost => "Host",
        ProjectRuleField.BrowserPath => "路径",
        ProjectRuleField.FileName => "文件名",
        ProjectRuleField.Extension => "扩展名",
        _ => "字段"
    };
}

public sealed record ProjectRuleFieldOption(ProjectRuleField Kind, string Label);

public sealed record ProjectRuleMatchOption(ProjectRuleMatch Kind, string Label);
