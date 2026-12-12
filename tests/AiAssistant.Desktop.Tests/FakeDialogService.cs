using AiAssistant.Desktop.Dialogs;

namespace AiAssistant.Desktop.Tests;

/// <summary>
/// Records confirmation requests and answers them from a fixed value or a scripted sequence.
/// View-model tests use it instead of opening a real modal window; the dialog window itself has
/// separate focus/escape tests.
/// </summary>
internal sealed class FakeDialogService : IDialogService
{
    private readonly bool _fixedAnswer;
    private readonly Queue<bool> _answers;

    public FakeDialogService(bool confirm = true)
    {
        _fixedAnswer = confirm;
        _answers = [];
    }

    public FakeDialogService(params bool[] answers)
    {
        _answers = new Queue<bool>(answers);
        _fixedAnswer = answers.Length == 0 || answers[^1];
    }

    public List<DialogConfirmRequest> Requests { get; } = [];

    public List<DialogPromptRequest> PromptRequests { get; } = [];

    public Queue<string?> PromptAnswers { get; } = new();

    public Func<DialogPromptRequest, string?>? PromptHandler { get; set; }

    public int ConfirmCount => Requests.Count;

    public DialogConfirmRequest? LastRequest => Requests.Count == 0 ? null : Requests[^1];

    public Task<bool> ConfirmAsync(DialogConfirmRequest request, CancellationToken ct = default)
    {
        Requests.Add(request);
        return Task.FromResult(_answers.Count > 0 ? _answers.Dequeue() : _fixedAnswer);
    }

    public Task<string?> PromptAsync(DialogPromptRequest request, CancellationToken ct = default)
    {
        PromptRequests.Add(request);
        if (PromptHandler is not null)
        {
            return Task.FromResult(PromptHandler(request));
        }

        return Task.FromResult(PromptAnswers.Count > 0 ? PromptAnswers.Dequeue() : null);
    }
}
