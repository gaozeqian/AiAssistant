namespace AiAssistant.Application.Ports;

/// <summary>Built-in report presentation presets. They only filter/organize the stored Markdown.</summary>
public enum ReportTemplateKind
{
    Daily = 0,
    Weekly = 1,
    Standup = 2
}
