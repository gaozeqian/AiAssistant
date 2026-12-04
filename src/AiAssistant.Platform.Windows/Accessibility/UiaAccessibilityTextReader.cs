using AiAssistant.Application.Diagnostics;

namespace AiAssistant.Platform.Windows.Accessibility;

/// <summary>
/// UI Automation text channel. UIA calls cross into the target process and cannot be cancelled, so each
/// read owns a dedicated thread with a hard deadline: on timeout the sample degrades to OCR (the caller
/// sees an empty result) instead of stalling the capture loop. A thread that never returns keeps the
/// channel closed rather than stacking one wedged thread per tick.
/// </summary>
internal sealed class UiaAccessibilityTextReader(
    Func<nint, int, string?>? textWalker = null,
    TimeSpan? timeout = null,
    Func<nint, bool>? primer = null,
    TimeSpan? primeSettleDelay = null) : IAccessibilityTextReader
{
    /// <summary>Prime (up to 300 ms of settle) plus the walk itself; a page read measures ~0.1 s warm.</summary>
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(900);

    private static readonly TimeSpan DefaultPrimeSettleDelay = TimeSpan.FromMilliseconds(300);

    private readonly Func<nint, int, string?> _textWalker = textWalker ?? UiaTextWalker.Read;
    private readonly TimeSpan _timeout = timeout ?? DefaultTimeout;
    private readonly Func<nint, bool> _primer = primer ?? CompositedWindowPrimer.Shared.Prime;
    private readonly TimeSpan _primeSettleDelay = primeSettleDelay ?? DefaultPrimeSettleDelay;
    private int _busy;

    public async Task<string?> ReadAsync(nint windowHandle, int maxCharacters, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || windowHandle == 0 || maxCharacters <= 0)
        {
            return null;
        }

        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            return null;
        }

        var work = Task.Factory.StartNew(
            () => ReadOnOwnThread(windowHandle, maxCharacters),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        try
        {
            return await work.WaitAsync(_timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The worker keeps running; `_busy` stays set until it returns, so the next sample skips UIA
            // and the capture loop keeps its OCR fallback instead of blocking.
            return null;
        }
    }

    private string? ReadOnOwnThread(nint windowHandle, int maxCharacters)
    {
        // This thread is brand new and owns no window, so it opts into a multi-threaded apartment. A
        // negative result means the apartment was already established (RPC_E_CHANGED_MODE) and is not
        // ours to tear down.
        var initialized = false;
        try
        {
            initialized = Win32Native.CoInitializeEx(nint.Zero, UiaCom.CoInitMultithreaded) >= 0;

            // Chromium publishes the page only after an assistive client attaches; the first request for
            // a window asks, waits for the renderer, and every later request reads the warm tree.
            if (_primer(windowHandle) && _primeSettleDelay > TimeSpan.Zero)
            {
                Thread.Sleep(_primeSettleDelay);
            }

            return _textWalker(windowHandle, maxCharacters);
        }
        catch (Exception ex)
        {
            SuppressedExceptionLog.Trace("Platform.Windows.UiaAccessibilityTextReader", ex);
            return null;
        }
        finally
        {
            if (initialized)
            {
                Win32Native.CoUninitialize();
            }

            Volatile.Write(ref _busy, 0);
        }
    }
}
