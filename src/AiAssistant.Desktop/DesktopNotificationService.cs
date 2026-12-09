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
        var clickHandler = BuildWindowsClickHandler(notification.ActivationArguments);
        var script = $"""
            Add-Type -AssemblyName System.Windows.Forms
            $title = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{titleBase64}'))
            $message = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{messageBase64}'))
            $n = New-Object System.Windows.Forms.NotifyIcon
            $n.Icon = [System.Drawing.SystemIcons]::Information
            $n.Visible = $true
            {clickHandler.Script}
            $n.ShowBalloonTip(5000, $title, $message, [System.Windows.Forms.ToolTipIcon]::Info)
            {clickHandler.Wait}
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

    private static async Task NotifyLinuxAsync(DesktopNotification notification, CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo("notify-send")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var hasAction = !string.IsNullOrWhiteSpace(notification.ActivationArguments);
        startInfo.ArgumentList.Add("--app-name=AiAssistant");
        startInfo.ArgumentList.Add("--urgency=normal");
        if (hasAction)
        {
            // --wait makes notify-send print the activated action key (or nothing on dismissal).
            startInfo.ArgumentList.Add("--expire-time=8000");
            startInfo.ArgumentList.Add("--wait");
            startInfo.ArgumentList.Add("--action=default=打开日报");
        }

        startInfo.ArgumentList.Add(Truncate(notification.Title, MaxTitleLength));
        startInfo.ArgumentList.Add(Truncate(notification.Message, MaxMessageLength));
        var output = await RunCaptureAsync(startInfo, ct);
        if (hasAction && (string.Equals(output, "default", StringComparison.Ordinal) ||
                          string.Equals(output, "0", StringComparison.Ordinal)))
        {
            TryLaunchActivation(notification.ActivationArguments!);
        }
    }

    private static WindowsClickHandler BuildWindowsClickHandler(string? activationArguments)
    {
        if (string.IsNullOrWhiteSpace(activationArguments) ||
            !TryBuildLaunchCommand(activationArguments, out var executableBase64, out var argumentsBase64))
        {
            return new WindowsClickHandler(string.Empty, "Start-Sleep -Milliseconds 1500");
        }

        // Pump WinForms messages for the balloon's lifetime so BalloonTipClicked can fire. A
        // bounded DoEvents loop exits even when the user ignores or dismisses the notification.
        return new WindowsClickHandler(
            $$"""
            $exe = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{{executableBase64}}'))
            $launchArgs = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{{argumentsBase64}}'))
            $n.add_BalloonTipClicked({
                try { Start-Process -FilePath $exe -ArgumentList $launchArgs } catch {}
            })
            """,
            """
            $deadline = (Get-Date).AddSeconds(8)
            while ((Get-Date) -lt $deadline) {
                [System.Windows.Forms.Application]::DoEvents()
                Start-Sleep -Milliseconds 100
            }
            """);
    }

    private static bool TryBuildLaunchCommand(
        string activationArguments,
        out string executableBase64,
        out string argumentsBase64)
    {
        executableBase64 = string.Empty;
        argumentsBase64 = string.Empty;
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
        {
            return false;
        }

        var arguments = activationArguments;
        if (string.Equals(
                Path.GetFileNameWithoutExtension(executable),
                "dotnet",
                StringComparison.OrdinalIgnoreCase))
        {
            var entry = Environment.GetCommandLineArgs().FirstOrDefault();
            if (string.IsNullOrWhiteSpace(entry))
            {
                return false;
            }

            arguments = $"\"{entry}\" {arguments}";
        }

        executableBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(executable));
        argumentsBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(arguments));
        return true;
    }

    private static void TryLaunchActivation(string arguments)
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
        {
            return;
        }

        var launchArguments = arguments;
        if (string.Equals(
                Path.GetFileNameWithoutExtension(executable),
                "dotnet",
                StringComparison.OrdinalIgnoreCase))
        {
            var entry = Environment.GetCommandLineArgs().FirstOrDefault();
            if (string.IsNullOrWhiteSpace(entry))
            {
                return;
            }

            launchArguments = $"\"{entry}\" {arguments}";
        }

        try
        {
            Process.Start(new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                Arguments = launchArguments
            });
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            SuppressedExceptionLog.Trace("Desktop.DesktopNotificationService.TryLaunchActivation", ex);
        }
    }

    private static async Task RunAsync(ProcessStartInfo startInfo, CancellationToken ct)
    {
        _ = await RunCaptureAsync(startInfo, ct);
    }

    private static async Task<string> RunCaptureAsync(ProcessStartInfo startInfo, CancellationToken ct)
    {
        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return string.Empty;
        }

        // Drain both pipes before waiting so a chatty shell cannot block on a full buffer.
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        await Task.WhenAll(stdout, stderr);
        return (await stdout).Trim();
    }

    private sealed record WindowsClickHandler(string Script, string Wait);

    private static string EscapeAppleScript(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
