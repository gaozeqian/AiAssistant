namespace AiAssistant.Application.Ports;

/// <summary>Chat and embedding endpoints, configured independently.</summary>
public sealed record ModelConfigurationView(
    ModelEndpointView Chat,
    ModelEndpointView Embedding)
{
    /// <summary>
    /// True when the values shown were resolved from <c>AIASSISTANT_MODEL_*</c> because no
    /// <c>models.json</c> exists yet. Saving from the UI persists them and the file then wins.
    /// </summary>
    public bool FromEnvironment { get; init; }

    /// <summary>True when a <c>models.json</c> was loaded, i.e. the values are file-backed.</summary>
    public bool FromFile { get; init; }

    /// <summary>
    /// False for a fresh installation: no file and no model variables, so the endpoints shown are
    /// empty placeholders and the page must ask the user to choose a runtime instead of pre-filling one.
    /// </summary>
    public bool IsConfigured { get; init; } = true;
}
