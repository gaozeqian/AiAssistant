using AiAssistant.Application.Ports;

namespace AiAssistant.Application.Policies;

/// <summary>
/// Evaluates whether an app or window title matches built-in privacy exclusions (password managers, private browsing)
/// or user-configured blacklist patterns (design.md §12, implementation.md §2.5).
/// </summary>
public sealed class PrivacyBlacklistPolicy
{
    private static readonly string[] DefaultPatterns =
    [
        "1password",
        "keepass",
        "bitwarden",
        "lastpass",
        "enpass",
        "credential manager",
        "inprivate",
        "incognito",
        "无痕",
        "隐私窗口",
        "密码管理"
    ];

    private string[] _customPatterns = [];
    private string[] _sessionPausedApps = [];
    private readonly Lock _sessionPauseSync = new();

    public IReadOnlyList<string> GetSessionPausedApps()
    {
        lock (_sessionPauseSync)
        {
            return _sessionPausedApps;
        }
    }

    /// <summary>
    /// Session-only exclusions. They are deliberately not persisted: a restart must return the app to
    /// normal capture, while the persistent blacklist remains the explicit "exclude" action.
    /// </summary>
    public void UpdateSessionPausedApps(IEnumerable<string> appNames)
    {
        var normalized = appNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        lock (_sessionPauseSync)
        {
            _sessionPausedApps = normalized;
        }
    }

    public bool IsSessionPaused(string? appName)
    {
        if (string.IsNullOrWhiteSpace(appName))
        {
            return false;
        }

        string[] paused;
        lock (_sessionPauseSync)
        {
            paused = _sessionPausedApps;
        }

        return paused.Any(name => string.Equals(name, appName.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<string> GetEffectivePatterns() =>
        DefaultPatterns.Concat(_customPatterns)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public void UpdateCustomPatterns(IEnumerable<string> patterns)
    {
        _customPatterns = patterns
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public bool IsExcluded(string? appName, string? windowTitle)
    {
        var patterns = GetEffectivePatterns();
        foreach (var pattern in patterns)
        {
            if ((!string.IsNullOrEmpty(appName) && appName.Contains(pattern, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(windowTitle) && windowTitle.Contains(pattern, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Sample-level session pause. A composite frame attributed to one app may still contain a
    /// paused window, so the visible-window list is checked exactly like the persistent blacklist.
    /// </summary>
    public bool IsSessionPaused(CapturedSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        if (IsSessionPaused(sample.AppName))
        {
            return true;
        }

        return sample.VisibleWindows is { Count: > 0 } windows &&
               windows.Any(window => IsSessionPaused(window.AppName));
    }

    /// <summary>
    /// Sample-level decision. Besides the sample's own app/title it inspects every window the media
    /// contains: a composite capture (Wayland portal stream) cannot name one owner, and storing its
    /// pixels would otherwise leak a blacklisted application shown on another output.
    /// </summary>
    public bool IsExcluded(CapturedSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        if (IsExcluded(sample.AppName, sample.WindowTitle))
        {
            return true;
        }

        if (sample.VisibleWindows is not { Count: > 0 } windows)
        {
            return false;
        }

        foreach (var window in windows)
        {
            if (IsExcluded(window.AppName, window.WindowTitle))
            {
                return true;
            }
        }

        return false;
    }
}
