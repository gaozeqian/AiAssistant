namespace AiAssistant.Application.Ports;

/// <summary>
/// UI surface a voice command may drive. Implementations must be safe to call from the background
/// audio thread and marshal to the UI thread themselves, exactly like the previous per-page methods.
/// </summary>
public interface IVoiceViewNavigator
{
    void Show(VoiceNavigationTarget target);
    void RequestExit();
}
