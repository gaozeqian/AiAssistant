using System.Reflection;

namespace AiAssistant.Desktop;

/// <summary>
/// Product version shown in the shell. The single source is <c>VersionPrefix</c> in
/// Directory.Build.props, which the SDK stamps into the assembly's informational version.
/// </summary>
internal static class AppVersion
{
    /// <summary>e.g. <c>v0.1.11</c>; never empty so the header always has something to show.</summary>
    public static string Display { get; } = Resolve();

    private static string Resolve()
    {
        var assembly = typeof(AppVersion).Assembly;
        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        // Source-linked CI builds append "+<commit>"; the header shows the semantic version only.
        var version = informational?.Split('+', 2)[0].Trim();
        if (!string.IsNullOrEmpty(version))
        {
            return "v" + version;
        }

        return "v" + (assembly.GetName().Version?.ToString() ?? "0.0.0");
    }
}
