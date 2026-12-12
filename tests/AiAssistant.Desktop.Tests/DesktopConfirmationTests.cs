using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Desktop.Dialogs;
using AiAssistant.Desktop.ViewModels;
using AiAssistant.Testing.Common;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AiAssistant.Desktop.Tests;

/// <summary>Confirmation and prompt dialogs for destructive data and timeline actions.</summary>
[Trait("Category", "UI")]
public sealed partial class DesktopViewModelTests
{
    [Fact]
    public void PromptDialog_RequiresTheExactAcknowledgementText()
    {
        var viewModel = new PromptDialogViewModel(
            new DialogPromptRequest(
                "清空",
                "不可恢复",
                "输入「删除全部」确认",
                RequiredText: "删除全部",
                RequireInput: true));

        Assert.False(viewModel.CanConfirm);
        viewModel.Input = "删除";
        Assert.False(viewModel.CanConfirm);
        Assert.True(viewModel.ShowValidation);
        Assert.Contains("删除全部", viewModel.ValidationText, StringComparison.Ordinal);

        viewModel.Input = "删除全部";
        Assert.True(viewModel.CanConfirm);
        Assert.False(viewModel.ShowValidation);
    }

    [Fact]
    public Task PromptDialog_ConfirmStaysDisabledUntilTheTextMatches() => RunInHeadlessSession(async () =>
    {
        var viewModel = new PromptDialogViewModel(
            new DialogPromptRequest(
                "清空",
                "不可恢复",
                "输入「删除全部」确认",
                RequiredText: "删除全部",
                RequireInput: true));
        var window = new PromptDialogWindow { DataContext = viewModel };
        window.Show();
        await WaitUntilAsync(() => window.GetVisualDescendants().OfType<Button>()
            .Any(button => button.Name == "ConfirmButton"));

        var confirm = window.GetVisualDescendants().OfType<Button>()
            .Single(button => button.Name == "ConfirmButton");
        Assert.False(confirm.IsEnabled);

        viewModel.Input = "删除全部";
        Dispatcher.UIThread.RunJobs();
        Assert.True(confirm.IsEnabled);
        window.Close();
    });

    [Fact]
    public async Task DataManagement_DeleteDateUsesOneConfirmationDialog()
    {
        var deletion = new FakeDataDeletionService();
        var dialogs = new FakeDialogService(confirm: true);
        var data = new DataManagementViewModel(deletion) { DialogService = dialogs };

        await data.DeleteDateCommand.ExecuteAsync(null);

        Assert.Equal(1, deletion.Calls);
        Assert.False(data.HasPending);
        var request = Assert.Single(dialogs.Requests);
        Assert.True(request.Destructive);
        Assert.False(request.DefaultConfirm);
    }

    [Fact]
    public async Task DataManagement_DeleteAllRequiresTypedConfirmation()
    {
        var deletion = new FakeDataDeletionService();
        var dialogs = new FakeDialogService(confirm: true);
        dialogs.PromptAnswers.Enqueue("删除全部");
        var data = new DataManagementViewModel(deletion) { DialogService = dialogs };

        await data.DeleteAllCommand.ExecuteAsync(null);

        Assert.Equal(1, deletion.Calls);
        var prompt = Assert.Single(dialogs.PromptRequests);
        Assert.Equal("删除全部", prompt.RequiredText);
        Assert.True(prompt.RequireInput);

        // A cancelled prompt never reaches the deletion service.
        dialogs.PromptAnswers.Enqueue(null);
        await data.DeleteAllCommand.ExecuteAsync(null);
        Assert.Equal(1, deletion.Calls);
    }

    [Fact]
    public async Task DataManagement_BackupKeyAndRestoreUseDialogs()
    {
        var maintenance = new RecordingMaintenanceService();
        var dialogs = new FakeDialogService(confirm: true);
        dialogs.PromptHandler = request => request.IsReadOnly ? request.InitialValue : "backup-key";
        var data = new DataManagementViewModel(
            new FakeDataDeletionService(),
            maintenance: maintenance)
        {
            SaveFilePicker = new FakeSaveFilePicker(Path.Combine(
                TempArtifactDirectory.CreatePath("backup-dialogs"),
                "aiassistant-backup.zip")),
            OpenFilePicker = new FakeOpenFilePicker(Path.Combine(
                TempArtifactDirectory.CreatePath("restore-dialogs"),
                "aiassistant-restore.zip")),
            DialogService = dialogs,
        };

        await data.BackupCommand.ExecuteAsync(null);
        Assert.NotNull(maintenance.BackupPath);
        Assert.False(data.IsAwaitingBackupKey);
        Assert.Single(dialogs.PromptRequests);
        Assert.True(dialogs.PromptRequests[0].IsReadOnly);
        Assert.True(dialogs.PromptRequests[0].AcknowledgementText is { Length: > 0 });

        var restarted = 0;
        data.RestartRequested += (_, _) => restarted++;
        await data.RestoreCommand.ExecuteAsync(null);
        Assert.True(maintenance.Committed);
        Assert.True(data.RestartAvailable);
        Assert.Equal(1, restarted);

        var restorePrompt = dialogs.PromptRequests[^1];
        Assert.Equal("输入备份密钥", restorePrompt.Title);
        Assert.True(restorePrompt.RequireInput);
    }

    [Fact]
    public async Task Timeline_DeleteRequestsOneConfirmationAndCanBeCancelled()
    {
        var clock = new SystemClock();
        var repository = new InMemoryEventRepository();
        repository.Events.Add(new ActivityEvent(
            "rider", OccurredTimestamp.FromInstant(new DateTimeOffset(DateTime.Today.AddHours(12)), TimeZoneInfo.Local),
            SourceKind.WindowActivity, "Rider", "迁移方案", extractedText: "迁移方案"));
        using var viewModel = new TimelineViewModel(
            new TimelineUseCase(repository, new FakeMediaStore(), clock));
        await viewModel.InitializeAsync();
        viewModel.SelectedEvent = viewModel.Events[0];

        var cancelled = new FakeDialogService(confirm: false);
        viewModel.DialogService = cancelled;
        await viewModel.DeleteSelectedEventCommand.ExecuteAsync(null);
        Assert.Single(viewModel.Events);
        Assert.Single(cancelled.Requests);

        var confirmed = new FakeDialogService(confirm: true);
        viewModel.DialogService = confirmed;
        await viewModel.DeleteSelectedEventCommand.ExecuteAsync(null);
        Assert.Empty(viewModel.Events);
        Assert.True(viewModel.CanUndoDelete);
        Assert.Single(confirmed.Requests);
    }
}
