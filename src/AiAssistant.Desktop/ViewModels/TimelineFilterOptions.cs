using AiAssistant.Core.Domain;

namespace AiAssistant.Desktop.ViewModels;

public sealed record AppFilterOption(string? Value, string Label)
{
    public static readonly AppFilterOption All = new(null, "全部应用");
}

public sealed record SourceFilterOption(SourceKind? Value, string Label)
{
    public static readonly SourceFilterOption All = new(null, "全部来源");
}
