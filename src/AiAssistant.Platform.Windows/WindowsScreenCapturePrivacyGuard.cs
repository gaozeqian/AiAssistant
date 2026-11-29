using System.Runtime.InteropServices;
using AiAssistant.Application.Policies;

namespace AiAssistant.Platform.Windows;

internal sealed class WindowsScreenCapturePrivacyGuard(
    PrivacyBlacklistPolicy policy,
    Func<Func<string?, string?, bool>, bool> enumerateVisibleWindows)
{
    internal enum CopyResult
    {
        Blocked,
        Failed,
        Copied
    }

    internal CopyResult TryCopyPixels(Func<bool> copyPixels, CancellationToken ct)
    {
        if (!CanCapture(ct))
        {
            return CopyResult.Blocked;
        }

        var copied = copyPixels();
        if (!CanCapture(ct))
        {
            return CopyResult.Blocked;
        }

        return copied ? CopyResult.Copied : CopyResult.Failed;
    }

    private bool CanCapture(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var safe = enumerateVisibleWindows((appName, title) =>
            !ct.IsCancellationRequested &&
            !string.IsNullOrWhiteSpace(appName) &&
            title is not null &&
            !policy.IsExcluded(appName, title));
        ct.ThrowIfCancellationRequested();
        return safe;
    }

    internal static bool EnumerateVisibleWindows(Func<string?, string?, bool> inspectWindow)
    {
        // 只读顶层窗口身份和标题，不读控件，也不根据遮挡、主副屏或窗口边界放行。
        var titleBuffer = new char[4096];
        return Win32Native.EnumWindows((hwnd, _) =>
        {
            if (!Win32Native.IsWindowVisible(hwnd))
            {
                return true;
            }

            var threadId = Win32Native.GetWindowThreadProcessId(hwnd, out var pid);
            var appName = WindowsWindowActivitySource.TryResolveProcessName(pid);
            // 进程名或线程归属无法解析时，窗口内容无法归属给任何应用，按失败关闭处理：
            // 返回 false 会终止 EnumWindows，本轮采集被整轮阻止。
            if (threadId == 0 || appName is null)
            {
                return false;
            }

            var title = ReadTitle(hwnd, pid, titleBuffer);
            // ApplicationFrameHost 是 UWP 应用的代理宿主，进程名不代表显示内容所属的应用，
            // 但窗口标题仍可参与黑名单判定。此处绝不能返回 false —— 那会中止整个枚举，
            // 使 Windows 10/11 上只要存在任一 UWP 窗口就永久阻断截屏。
            return Win32Native.GetWindowThreadProcessId(hwnd, out var currentPid) == threadId &&
                   currentPid == pid && inspectWindow(appName, title);
        }, 0);
    }

    private static string? ReadTitle(nint hwnd, uint pid, char[] buffer)
    {
        int copied;
        try
        {
            // GetWindowTextW 对同进程窗口会同步发送消息；改读系统缓存的标题，避免等待 UI 线程。
            copied = pid == (uint)Environment.ProcessId
                ? Win32Native.InternalGetWindowText(hwnd, buffer, buffer.Length)
                : Win32Native.GetWindowTextW(hwnd, buffer, buffer.Length);
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }

        if ((copied == 0 && Marshal.GetLastPInvokeError() != 0) || copied >= buffer.Length - 1)
        {
            return null;
        }

        return copied > 0 ? new string(buffer, 0, copied).Trim() : string.Empty;
    }
}
