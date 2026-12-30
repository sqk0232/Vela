using System.Diagnostics;
using System.Runtime.Versioning;
using System.ServiceProcess;
using Vela.Core;

namespace Vela.Cli;

/// <summary>分派给已安装的系统服务. 失败或状态未知时禁止回退到新进程.</summary>
internal static class SystemdControl
{
    /// <summary>根据操作系统和安装状态选择用户单元或者 Windows 服务.</summary>
    /// <param name="command">用户请求的启停操作.</param>
    /// <returns>是否由已安装的单元完成.</returns>
    internal static async Task<bool> TryExecuteAsync(string command)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var installed = await DesktopSession.IsInstalledAsync(timeout.Token);
        return await DispatchAsync(
            command,
            installed,
            OperatingSystem.IsWindows() ? ExecuteWindowsAsync : ExecuteAsync,
            timeout.Token
        );
    }

    /// <summary>仅在明确未安装时交还手动模式, 供无注册环境测试.</summary>
    /// <param name="command">启停操作.</param>
    /// <param name="installed">服务安装状态.</param>
    /// <param name="execute">执行用户单元操作.</param>
    /// <param name="token">取消信号.</param>
    /// <returns>是否已由服务管理器处理.</returns>
    internal static async Task<bool> DispatchAsync(
        string command,
        bool? installed,
        Func<string, CancellationToken, Task> execute,
        CancellationToken token
    )
    {
        if (installed is null)
        {
            throw new InvalidOperationException(
                "无法确定 Vela 服务状态, 未执行操作. 请检查服务管理器和当前账号权限."
            );
        }
        if (installed.Value)
        {
            await execute(command, token);
        }
        return installed.Value;
    }

    /// <summary>由 SCM 启停已安装的 Windows 服务, 不停止依赖服务或接管手动实例.</summary>
    /// <param name="command">操作名称.</param>
    /// <param name="token">操作时限.</param>
    /// <returns>服务状态及本地 IPC 已确认.</returns>
    [SupportedOSPlatform("windows")]
    private static async Task ExecuteWindowsAsync(string command, CancellationToken token)
    {
        using var service = new ServiceController("Vela");
        if (command is "stop" or "restart")
        {
            if (service.Status == ServiceControllerStatus.Running)
            {
                service.Stop(false);
            }
            while (service.Status != ServiceControllerStatus.Stopped)
            {
                await Task.Delay(100, token);
                service.Refresh();
            }
        }
        if (command != "stop")
        {
            if (service.Status == ServiceControllerStatus.Stopped)
            {
                service.Start();
            }
            while (service.Status != ServiceControllerStatus.Running)
            {
                await Task.Delay(100, token);
                service.Refresh();
            }
        }
        await VerifyAsync(command, "windows", token);
    }

    /// <summary>固定命令路径、单元及用户范围, 不调用 shell. 等待实际 IPC 就绪或退出.</summary>
    /// <param name="command">启停操作.</param>
    /// <param name="token">超时停止等待.</param>
    /// <returns>已核验后台响应.</returns>
    private static async Task ExecuteAsync(string command, CancellationToken token)
    {
        var start = new ProcessStartInfo("/usr/bin/systemctl")
        {
            UseShellExecute = false,
            ArgumentList = { "--user", command, "vela.service" },
        };
        using var process = Process.Start(start) ?? throw new IOException("无法启动 systemctl.");
        await process.WaitForExitAsync(token);
        if (process.ExitCode != 0)
        {
            throw new IOException(
                $"systemctl --user {command} vela.service 失败, 退出码 {process.ExitCode}."
            );
        }

        await VerifyAsync(command, "systemd", token);
    }

    /// <summary>服务管理器报告成功后, 继续确认相同账号的服务实例实际可用.</summary>
    /// <param name="command">操作名称.</param>
    /// <param name="mode">对应的后台托管模式.</param>
    /// <param name="token">操作时限.</param>
    /// <returns>已确认稳定状态.</returns>
    private static async Task VerifyAsync(string command, string mode, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            while (true)
            {
                var status = await DaemonClient.GetStatusAsync(
                    AppContext.BaseDirectory,
                    deadline.Token
                );
                if (command == "stop" ? !status.Running : status.Mode == mode)
                {
                    Console.WriteLine(
                        command == "stop" ? "用户服务已停止." : $"用户服务已运行, PID {status.Pid}."
                    );
                    return;
                }
                await Task.Delay(100, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException(
                "服务管理器已返回, 但后台状态未能确认. 请检查服务管理器和服务账号."
            );
        }
    }
}
