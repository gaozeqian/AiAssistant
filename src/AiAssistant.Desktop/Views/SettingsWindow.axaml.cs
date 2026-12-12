using System.ComponentModel;
using AiAssistant.Desktop.Dialogs;
using AiAssistant.Desktop.ViewModels;
using AiAssistant.Desktop.Views.Settings;
using AiAssistant.Desktop.Views.Workspaces;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AiAssistant.Desktop.Views;

/// <summary>
/// Independent settings window. It owns the category view factory, search navigation, the dirty
/// prompt (save / discard / cancel) and the restart prompt; category view models remain shared.
/// </summary>
public sealed partial class SettingsWindow : Window
{
    private readonly DialogService _dialogs = new();
    private readonly List<INotifyPropertyChanged> _dirtySources = [];
    private SettingsWindowViewModel? _viewModel;
    private bool _suppressSelection;
    private bool _closeConfirmed;

    /// <summary>Tests substitute a fake so the dirty/restart prompt can be answered deterministically.</summary>
    internal IDialogService? DialogOverride { get; set; }

    private IDialogService Dialogs => DialogOverride ?? _dialogs;

    public SettingsWindow()
    {
        InitializeComponent();
        _dialogs.Attach(this);
        KeyDown += OnKeyDown;
        Opened += (_, _) => CategoryList.Focus();
        Closed += (_, _) =>
        {
            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
                _viewModel.SearchAnchorRequested -= OnSearchAnchorRequested;
                _viewModel = null;
            }

            UnsubscribeDirtySources();
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.SearchAnchorRequested -= OnSearchAnchorRequested;
        }

        UnsubscribeDirtySources();
        _viewModel = DataContext as SettingsWindowViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.SearchAnchorRequested += OnSearchAnchorRequested;
            foreach (var source in _viewModel.Categories
                         .Select(category => category.ViewModel)
                         .OfType<INotifyPropertyChanged>()
                         .Distinct())
            {
                source.PropertyChanged += OnDirtySourcePropertyChanged;
                _dirtySources.Add(source);
            }
        }

        UpdateCategoryView();
        UpdateTitle();
    }

    private void UnsubscribeDirtySources()
    {
        foreach (var source in _dirtySources)
        {
            source.PropertyChanged -= OnDirtySourcePropertyChanged;
        }

        _dirtySources.Clear();
    }

    private void OnDirtySourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is "HasUnsavedChanges" or "HasUnsavedModelChanges" or "HasUnsavedMcpChanges")
        {
            UpdateTitle();
        }
    }

    /// <summary>Scrolls a search hit's control into view and focuses it once the category view exists.</summary>
    private void OnSearchAnchorRequested(string anchor) =>
        Dispatcher.UIThread.Post(
            () =>
            {
                var target = CategoryHost.GetVisualDescendants()
                    .OfType<Control>()
                    .FirstOrDefault(control =>
                        AutomationProperties.GetName(control) == anchor && control.IsEffectivelyVisible);
                if (target is null)
                {
                    return;
                }

                target.BringIntoView();
                if (target is Expander expander)
                {
                    expander.IsExpanded = true;
                    Dispatcher.UIThread.Post(
                        () =>
                        {
                            expander.GetVisualDescendants()
                                .OfType<Control>()
                                .FirstOrDefault(control => control.Focusable && control.IsEffectivelyVisible)
                                ?.Focus();
                        },
                        DispatcherPriority.Background);
                    return;
                }

                if (target.Focusable)
                {
                    target.Focus();
                }
            },
            DispatcherPriority.Background);

    private void UpdateTitle() =>
        Title = _viewModel?.HasUnsavedChanges == true ? "设置 • — 时光" : "设置 — 时光";

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsWindowViewModel.SelectedCategoryIndex)
            or nameof(SettingsWindowViewModel.SelectedCategory))
        {
            UpdateCategoryView();
            UpdateTitle();
        }
    }

    private void UpdateCategoryView()
    {
        if (_viewModel?.SelectedCategory is not { } category)
        {
            CategoryHost.Content = null;
            return;
        }

        Control? view = category.Key switch
        {
            SettingsCategory.General => new GeneralSettingsView(),
            SettingsCategory.Capture => new CaptureSettingsView(),
            SettingsCategory.Privacy => new PrivacySettingsView(),
            SettingsCategory.Voice => new VoiceSettingsView(),
            SettingsCategory.Reports => new ReportSettingsView(),
            SettingsCategory.Model => new ModelSettingsView(),
            SettingsCategory.Projects => new ProjectSettingsView(),
            SettingsCategory.Calendar => new CalendarSettingsView(),
            SettingsCategory.Mcp => new McpSettingsView(),
            SettingsCategory.Data => new DataSettingsView(),
            _ => null,
        };

        if (view is not null)
        {
            view.DataContext = category.ViewModel;
        }

        CategoryHost.Content = view;
    }

    private async void OnCategorySelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection || _viewModel is null || CategoryList.SelectedIndex < 0)
        {
            return;
        }

        var requested = CategoryList.SelectedIndex;
        if (requested == _viewModel.SelectedCategoryIndex)
        {
            return;
        }

        var previous = _viewModel.SelectedCategory;
        if (previous?.HasUnsavedChanges == true)
        {
            _suppressSelection = true;
            try
            {
                var choice = await PromptDirtyAsync(previous);
                if (choice == DirtyChoice.Cancel)
                {
                    Dispatcher.UIThread.Post(() => CategoryList.SelectedIndex = _viewModel.SelectedCategoryIndex);
                    return;
                }

                if (choice == DirtyChoice.Save && (!await TrySaveAsync(previous) || previous.HasUnsavedChanges))
                {
                    Dispatcher.UIThread.Post(() => CategoryList.SelectedIndex = _viewModel.SelectedCategoryIndex);
                    return;
                }

                if (choice == DirtyChoice.Discard)
                {
                    await DiscardAsync(previous);
                    if (previous.HasUnsavedChanges)
                    {
                        Dispatcher.UIThread.Post(() => CategoryList.SelectedIndex = _viewModel.SelectedCategoryIndex);
                        return;
                    }
                }
            }
            finally
            {
                _suppressSelection = false;
            }
        }

        _viewModel.SelectedCategoryIndex = requested;
    }

    /// <summary>
    /// Closes as part of application shutdown; the quit confirmation already covered unsaved edits,
    /// so this must not open a second prompt while the process is tearing down.
    /// </summary>
    internal void CloseWithoutPrompt()
    {
        _closeConfirmed = true;
        Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_closeConfirmed)
        {
            base.OnClosing(e);
            return;
        }

        if (_viewModel?.HasUnsavedChanges != true)
        {
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;
        _ = ConfirmCloseAsync();
    }

    private async Task ConfirmCloseAsync()
    {
        while (_viewModel is not null)
        {
            var category = _viewModel.Categories.FirstOrDefault(item => item.HasUnsavedChanges);
            if (category is null)
            {
                _closeConfirmed = true;
                Dispatcher.UIThread.Post(Close);
                return;
            }

            // Show the category that owns the edits so the prompt is about something visible.
            if (!ReferenceEquals(category, _viewModel.SelectedCategory))
            {
                _viewModel.SelectCategory(category.Key);
            }

            var choice = await PromptDirtyAsync(category);
            if (choice == DirtyChoice.Cancel)
            {
                return;
            }

            if (choice == DirtyChoice.Save)
            {
                if (!await TrySaveAsync(category) || category.HasUnsavedChanges)
                {
                    return;
                }

                continue;
            }

            await DiscardAsync(category);
            if (category.HasUnsavedChanges)
            {
                return;
            }
        }
    }

    private async Task<DirtyChoice> PromptDirtyAsync(SettingsCategoryItem category)
    {
        var save = await Dialogs.ConfirmAsync(
            new DialogConfirmRequest(
                "未保存的修改",
                $"「{category.Title}」有未保存的修改。是否保存？",
                ConfirmText: "保存",
                CancelText: "不保存",
                Destructive: false,
                DefaultConfirm: true),
            CancellationToken.None);
        if (save)
        {
            return DirtyChoice.Save;
        }

        var discard = await Dialogs.ConfirmAsync(
            new DialogConfirmRequest(
                "放弃修改",
                $"放弃「{category.Title}」中的未保存修改？",
                ConfirmText: "放弃修改",
                CancelText: "取消",
                Destructive: true,
                DefaultConfirm: false),
            CancellationToken.None);
        return discard ? DirtyChoice.Discard : DirtyChoice.Cancel;
    }

    private async Task<bool> TrySaveAsync(SettingsCategoryItem category)
    {
        if (category.SaveAsync is null)
        {
            return true;
        }

        try
        {
            await category.SaveAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Desktop.SettingsWindow.TrySaveAsync",
                ex);
            return false;
        }

        UpdateTitle();
        // Some save commands report failure through the view model instead of throwing; do not
        // offer a restart for changes that were not persisted.
        if (category.HasUnsavedChanges)
        {
            return false;
        }

        // The category-level restart flag is only a badge hint; the prompt follows what the save
        // actually changed (capture only needs a restart when its file whitelist changed).
        var needsRestart = category.NeedsRestartAfterSave?.Invoke() ?? category.RestartRequired;
        if (needsRestart)
        {
            var restart = await Dialogs.ConfirmAsync(
                new DialogConfirmRequest(
                    "需要重启",
                    "部分设置需要重启应用后才会生效。",
                    ConfirmText: "立即重启",
                    CancelText: "稍后",
                    Destructive: false,
                    DefaultConfirm: false),
                CancellationToken.None);
            if (restart)
            {
                _viewModel?.RequestRestart();
            }
        }

        return true;
    }

    private static async Task DiscardAsync(SettingsCategoryItem category)
    {
        if (category.DiscardAsync is null)
        {
            return;
        }

        try
        {
            await category.DiscardAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Desktop.SettingsWindow.DiscardAsync",
                ex);
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        e.Handled = true;
        Close();
    }

    private enum DirtyChoice
    {
        Save,
        Discard,
        Cancel,
    }
}
