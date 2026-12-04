namespace AiAssistant.Platform.Windows.Accessibility;

/// <summary>
/// Classic Win32 fast path: every child control is asked for its text with a 40 ms hang guard, and
/// password edits are skipped. Cheap and accurate for dialogs/doc windows, but a composited renderer
/// answers nothing here, which is why the composite reader routes those windows straight to UI Automation.
/// </summary>
internal sealed class Win32ChildWindowTextReader : IAccessibilityTextReader
{
    private const int PerControlCharacters = 512;
    private const uint TimeoutMilliseconds = 40;

    public Task<string?> ReadAsync(nint windowHandle, int maxCharacters, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || windowHandle == 0 || maxCharacters <= 0)
        {
            return Task.FromResult<string?>(null);
        }

        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Read(windowHandle, maxCharacters));
    }

    private static string? Read(nint rootHwnd, int maxCharacters)
    {
        var builder = new AccessibilityTextBuilder(maxCharacters, PerControlCharacters);
        _ = Win32Native.EnumChildWindows(
            rootHwnd,
            (childHwnd, _) =>
            {
                if (builder.IsFull)
                {
                    return false;
                }

                var style = Win32Native.GetWindowLongW(childHwnd, Win32Native.GwlStyle);
                if ((style & Win32Native.EsPassword) != 0)
                {
                    // Privacy boundary: never read password controls.
                    return true;
                }

                if (Win32Native.SendMessageTimeoutW(
                        childHwnd,
                        Win32Native.WmGetTextLength,
                        0,
                        null,
                        Win32Native.SmtoAbortIfHung,
                        TimeoutMilliseconds,
                        out var lengthResult) == 0)
                {
                    return true;
                }

                var length = (int)Math.Min((ulong)lengthResult, PerControlCharacters);
                if (length <= 1)
                {
                    return true;
                }

                var buffer = new char[length + 2];
                if (Win32Native.SendMessageTimeoutW(
                        childHwnd,
                        Win32Native.WmGetText,
                        (nuint)buffer.Length,
                        buffer,
                        Win32Native.SmtoAbortIfHung,
                        TimeoutMilliseconds,
                        out var copiedCharacters) != 0)
                {
                    var actualLength = (int)Math.Min((ulong)copiedCharacters, (ulong)buffer.Length);
                    builder.Add(new string(buffer, 0, actualLength).TrimEnd('\0'));
                }

                return true;
            },
            0);

        return builder.Build();
    }
}
