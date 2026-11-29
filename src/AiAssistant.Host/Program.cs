using System.Reflection;
using System.Text;
using AiAssistant.Application.Diagnostics;
using AiAssistant.Capture;
using AiAssistant.Core.Configuration;
using AiAssistant.Host.Commands;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;

namespace AiAssistant.Host;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch (IOException ex)
        {
            // No console attached (service/tray mode); keep default encoding.
            SuppressedExceptionLog.Trace("Host.Program.Main", ex);
        }

        if (args.Contains("--smoke-check", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine("AiAssistant.Host smoke-check OK");
            return 0;
        }

        if (args.Contains("--help", StringComparer.OrdinalIgnoreCase) ||
            args.Contains("-h", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine(CliSupport.HelpText);
            return 0;
        }

        if (args.Contains("--version", StringComparer.OrdinalIgnoreCase))
        {
            var version = typeof(Program).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? typeof(Program).Assembly.GetName().Version?.ToString()
                ?? "unknown";
            Console.WriteLine($"AiAssistant {version}");
            return 0;
        }

        try
        {
            // 必须在创建运行时之前应用：AppRuntime.CreateAsync 会读取该变量解析数据目录，
            // 之后再设置只会影响惰性读取点，命令行参数等于无效。
            if (CliSupport.TryGetOption(args, "--data-directory", out var dataDirectory))
            {
                Environment.SetEnvironmentVariable(EnvironmentNames.DataDirectory, dataDirectory);
            }

            // Blocking is intentional: it keeps the main thread free to own the AppKit/Avalonia loop.
            var runtime = AppRuntime.CreateAsync().GetAwaiter().GetResult();
            try
            {
                // Closing the window hides it (capture keeps running); launching again should
                // surface the existing window instead of starting a second recorder.
                if (CliSupport.IsGuiInvocation(args))
                {
                    // 所有平台统一：先用原子判据抢占实例名，再尝试唤醒已存在的实例。
                    // 只探测激活端点会漏掉「首实例仍在初始化、尚未监听」的窗口，
                    // 从而启动第二个采集器并争用同一个加密数据库（见 E-01）。
                    if (!Desktop.SingleInstance.TryBecomePrimary(runtime.InstanceSocketPath))
                    {
                        Desktop.SingleInstance.TryActivateExisting(runtime.InstanceSocketPath);
                        Console.WriteLine("AiAssistant 已在运行，已请求显示主窗口。");
                        return 0;
                    }
                }

                var result = CliCommandRouter
                    .ExecuteAsync(runtime, args, CancellationToken.None)
                    .GetAwaiter().GetResult();
                if (!result.StartDesktop)
                {
                    return result.ExitCode;
                }

                // 外部 AX 驱动测试可请求显示窗口；内置 UI 自驱动在 Diagnostics.Host。
                if (CliSupport.HasOption(args, "--show-window"))
                {
                    Environment.SetEnvironmentVariable(EnvironmentNames.UiE2EShow, "1");
                }

                var launchContext = new Desktop.DesktopLaunchContext(
                    runtime.CreateShellViewModel,
                    runtime.InstanceSocketPath,
                    runtime.IsSystemTraySupported);
                return OperatingSystem.IsLinux() && runtime.LinuxBackendState is { } linuxBackend
                    ? CliSupport.StartLinuxDesktop(linuxBackend, args, launchContext)
                    : BuildAvaloniaApp(launchContext).StartWithClassicDesktopLifetime(args);
            }
            finally
            {
                // 为已接受的采集样本保留排空预算，并给其余服务留出清理时间。
                // 把调用本身也放进时限内，避免原生适配器在返回任务前阻塞主线程。
                try
                {
                    var timeout = BoundedCaptureCoordinator.MaximumShutdownDuration + TimeSpan.FromSeconds(5);
                    Task.Run(async () => await runtime.DisposeAsync()).WaitAsync(timeout).GetAwaiter().GetResult();
                }
                catch (TimeoutException ex)
                {
                    // Bounded shutdown: the OS reclaims remaining resources when the process exits.
                    SuppressedExceptionLog.Trace("Host.Program.Main", ex);
                }
            }
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"AiAssistant usage error: {ex.Message}");
            return 3;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"AiAssistant startup failed ({ex.GetType().Name}): {ex.Message}");
            return 2;
        }
    }

    public static AppBuilder BuildAvaloniaApp(Desktop.DesktopLaunchContext context) =>
        CliSupport.BuildAvaloniaApp(context, null);
}
