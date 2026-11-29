namespace AiAssistant.Core.Configuration;

/// <summary>
/// Operating-system environment variables the product reads. They are deliberately separate from
/// <see cref="EnvironmentNames"/>: that type is the closed set of <c>AIASSISTANT_*</c> product
/// variables the audit can prove against the docs. Mixing XDG/DISPLAY/TMPDIR into it would blur that
/// invariant, but leaving them as bare literals makes the audit unable to distinguish "product
/// variable" from "OS convention".
/// </summary>
public static class SystemEnvironmentNames
{
    public const string Display = "DISPLAY";
    public const string WaylandDisplay = "WAYLAND_DISPLAY";
    public const string XdgConfigHome = "XDG_CONFIG_HOME";
    public const string XdgCurrentDesktop = "XDG_CURRENT_DESKTOP";
    public const string XdgRuntimeDir = "XDG_RUNTIME_DIR";
    public const string XdgSessionType = "XDG_SESSION_TYPE";
    public const string TmpDir = "TMPDIR";
}
