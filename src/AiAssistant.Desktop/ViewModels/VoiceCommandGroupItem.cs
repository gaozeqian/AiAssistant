namespace AiAssistant.Desktop.ViewModels;

/// <summary>One row of the voice-page command guide; phrases are pre-joined so the XAML stays dumb.</summary>
public sealed record VoiceCommandGroupItem(string Title, string Commands);
