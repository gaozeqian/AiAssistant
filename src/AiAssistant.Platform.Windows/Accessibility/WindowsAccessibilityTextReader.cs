namespace AiAssistant.Platform.Windows.Accessibility;

/// <summary>
/// Per-window routing between the two accessibility transports. Composited renderers (Chromium, Electron,
/// Firefox, WinUI frames) go straight to UI Automation because their child HWNDs publish nothing; every
/// other window keeps the cheaper Win32 child-control read and only falls back to UIA when that returns
/// no text. No host check lives here — both leaves guard themselves — so the routing rule stays testable
/// on any build agent.
/// </summary>
internal sealed class WindowsAccessibilityTextReader(
    Func<nint, string?>? classNameProvider = null,
    IAccessibilityTextReader? legacyReader = null,
    IAccessibilityTextReader? uiaReader = null) : IAccessibilityTextReader
{
    private readonly Func<nint, string?> _className = classNameProvider ?? WindowsWindowClasses.GetClassName;
    private readonly IAccessibilityTextReader _legacy = legacyReader ?? new Win32ChildWindowTextReader();
    private readonly IAccessibilityTextReader _uia = uiaReader ?? new UiaAccessibilityTextReader();

    public async Task<string?> ReadAsync(nint windowHandle, int maxCharacters, CancellationToken ct)
    {
        if (windowHandle == 0 || maxCharacters <= 0)
        {
            return null;
        }

        if (WindowsWindowClasses.IsCompositedRenderer(_className(windowHandle)))
        {
            return await _uia.ReadAsync(windowHandle, maxCharacters, ct).ConfigureAwait(false);
        }

        var legacyText = await _legacy.ReadAsync(windowHandle, maxCharacters, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(legacyText))
        {
            return legacyText;
        }

        // Custom-drawn Win32 surfaces publish nothing through WM_GETTEXT but still expose a UIA provider.
        return await _uia.ReadAsync(windowHandle, maxCharacters, ct).ConfigureAwait(false);
    }
}
