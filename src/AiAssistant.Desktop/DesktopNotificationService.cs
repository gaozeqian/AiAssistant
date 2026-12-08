using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using AiAssistant.Application.Diagnostics;
using AiAssistant.Application.Ports;

namespace AiAssistant.Desktop;

/// <summary>
/// Best-effort system notification through the desktop shell:
/// Windows PowerShell tray balloon, macOS <c>osascript</c>, Linux <c>notify-send</c>.
/// Missing tools or denied permission degrade silently; the reports page remains the source of truth.
/// </summary>
public sealed class DesktopNotificationService : IDesktopNotificationService
{
    private const int MaxTitleLength = 63;
    private const int MaxMessageLength = 255;

    public async Task NotifyAsync(DesktopNotification notification, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                await NotifyWindowsAsync(notification, ct);
            }
            else if (OperatingSystem.IsMacOS())
            {
                await NotifyAppleScriptAsync(notification, ct);
            }
            else if (OperatingSystem.IsLinux())
            {
                await NotifyLinuxAsync(notification, ct);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException)
        {
            // Notifications are optional; report completion stays visible in the page.
            SuppressedExceptionLog.Trace("Desktop.DesktopNotificationService.NotifyAsync", ex);
        }
    }

    private static async Task NotifyWindowsAsync(DesktopNotification notification, CancellationToken ct)
    {
        // WinForms balloon works for unpackaged apps without registering an AUMID. The title and
        // message are base64 literals, never interpolated as PowerShell code.
        var titleBase64 = Convert.ToBase64String(
            Encoding.UTF8.GetBytes(Truncate(notification.Title, MaxTitleLength)));
        var messageBase64 = Convert.ToBase64String(
            Encoding.UTF8.GetBytes(Truncate(notification.Message, MaxMessageLength)));
        var script = $"""
            Add-Type -AssemblyName System.Windows.Forms
            $title = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{titleBase64}'))
            $message = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{messageBase64}'))
            $n = New-Object System.Windows.Forms.NotifyIcon
            $n.Icon = [System.Drawing.SystemIcons]::Information
            $n.Visible = $true
            $n.ShowBalloonTip(5000, $title, $message, [System.Windows.Forms.ToolTipIcon]::Info)
            Start-Sleep -Milliseconds 1500
            $n.Dispose()
            """;
        var startInfo = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-EncodedCommand");
        startInfo.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        await RunAsync(startInfo, ct);
    }

    private static Task NotifyAppleScriptAsync(DesktopNotification notification, CancellationToken ct)
    {
        var script = string.Create(
            CultureInfo.InvariantCulture,
            $"display notification \"{EscapeAppleScript(notification.Message)}\" with title \"{EscapeAppleScript(notification.Title)}\"");
        var startInfo = new ProcessStartInfo("osascript")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-e");
        startInfo.ArgumentList.Add(script);
        return RunAsync(startInfo, ct);
    }

    private static Task NotifyLinuxAsync(DesktopNotification notification, CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo("notify-send")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("--app-name=AiAssistant");
        startInfo.ArgumentList.Add("--urgency=normal");
        startInfo.ArgumentList.Add(Truncate(notification.Title, MaxTitleLength));
        startInfo.ArgumentList.Add(Truncate(notification.Message, MaxMessageLength));
        return RunAsync(startInfo, ct);
    }

    private static async Task RunAsync(ProcessStartInfo startInfo, CancellationToken ct)
    {
        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return;
        }

        // Drain both pipes before waiting so a chatty shell cannot block on a full buffer.
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        await Task.WhenAll(stdout, stderr);
    }

    private static string EscapeAppleScript(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
