namespace AiAssistant.Application.Ports;

/// <summary>Decouples voice commands from Desktop views without Voice referencing Avalonia.</summary>
public sealed class VoiceNavigationHub : IVoiceViewNavigator
{
    public event EventHandler<VoiceNavigationTarget>? NavigationRequested;
    public event EventHandler? ExitRequested;

    public void Show(VoiceNavigationTarget target) => NavigationRequested?.Invoke(this, target);
    public void RequestExit() => ExitRequested?.Invoke(this, EventArgs.Empty);
}
