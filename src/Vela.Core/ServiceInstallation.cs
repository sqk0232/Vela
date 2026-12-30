using System.ComponentModel;

namespace Vela.Core;

/// <summary>可安全显示的安装失败原因. 不将账户、配置、子进程输出或原始异常发往界面.</summary>
/// <param name="message">面向用户的固定说明.</param>
internal sealed class InstallationException(string message) : IOException(message);

/// <summary>只有明确确认的同一快照可交接窗口进程. 平台安装器负责核实服务归属、自启和主进程.</summary>
internal static class ServiceInstallation
{
    /// <summary>从用户确认的窗口执行安装. 不接受外部命令或指定服务名.</summary>
    /// <param name="expected">确认绑定的实例.</param>
    /// <param name="directory">本窗口配套的 CLI 目录.</param>
    /// <param name="session">本窗口唯一的会话.</param>
    /// <param name="network">回读网络编号.</param>
    /// <param name="token">窗口生命周期.</param>
    /// <returns>核实后的系统状态和后台响应.</returns>
    internal static Task<(DesktopSwitch Switch, DaemonStatus Status)> InstallAsync(
        DesktopSwitch expected,
        string directory,
        DesktopSession? session,
        int network,
        CancellationToken token
    ) =>
        Task.Run(
            () =>
                InstallAsync(
                    expected,
                    directory,
                    session,
                    async ct =>
                        (
                            await DesktopSession.QueryServiceAsync(ct).ConfigureAwait(false),
                            await DaemonClient
                                .GetStatusAsync(directory, network, ct)
                                .ConfigureAwait(false)
                        ),
                    () =>
                    {
                        if (OperatingSystem.IsWindows())
                            WindowsPackage.Verify(directory, true);
                        else if (OperatingSystem.IsLinux())
                            SystemdInstallation.CheckPackage(directory);
                        else
                            throw new InstallationException("此平台不支持安装系统服务。");
                    },
                    async ct =>
                    {
                        if (OperatingSystem.IsWindows())
                            return await WindowsSetup
                                .InstallAsync(directory, ct)
                                .ConfigureAwait(false);
                        return await SystemdInstallation
                            .InstallAsync(directory, ct)
                            .ConfigureAwait(false);
                    },
                    token
                ),
            token
        );

    /// <summary>交接前后重复核验, 失败时只恢复自己刚释放的临时后台. 不按名称清理未知服务.</summary>
    /// <param name="expected">被确认的状态和进程.</param>
    /// <param name="directory">配套 CLI 目录.</param>
    /// <param name="session">原会话.</param>
    /// <param name="read">独立查询注册状态及管道.</param>
    /// <param name="prepare">释放原会话前校验安装包及目录.</param>
    /// <param name="install">返回已校验的服务 PID.</param>
    /// <param name="token">窗口生命周期.</param>
    /// <returns>已经回读的结果.</returns>
    internal static async Task<(DesktopSwitch Switch, DaemonStatus Status)> InstallAsync(
        DesktopSwitch expected,
        string directory,
        DesktopSession? session,
        Func<CancellationToken, Task<(VelaService Service, DaemonStatus Status)>> read,
        Action prepare,
        Func<CancellationToken, Task<int>> install,
        CancellationToken token
    )
    {
        var released = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!expected.CanInstall)
                throw new InstallationException("当前后台无法移交，请检查其他窗口或手动进程。");
            var (service, current) = await read(token).ConfigureAwait(false);
            if (
                expected != DesktopSwitch.Inspect(service, current, session, directory)
                || (current.Running && session?.CanManage(directory, current) != true)
            )
                throw new InstallationException("后台状态已变化，请刷新后重新确认。");
            prepare();
            token.ThrowIfCancellationRequested();
            if (current.Running)
            {
                released = true;
                if (current.Mode is "resident" or "resident-linked")
                    await session!
                        .SetResidentAsync(directory, current, false, token)
                        .ConfigureAwait(false);
                await session!.DisposeAsync().ConfigureAwait(false);
                (service, current) = await read(token).ConfigureAwait(false);
            }
            if (service != VelaService.Missing || current.Running || DaemonClient.IsActive())
                throw new InstallationException("已有服务或其他后台，已中止安装。");
            token.ThrowIfCancellationRequested();
            // 一旦交给系统授权窗口或安装脚本, 等待实际结果, 避免与恢复逻辑竞争.
            var pid = await install(token).ConfigureAwait(false);
            (service, current) = await read(token).ConfigureAwait(false);
            var result = DesktopSwitch.Inspect(service, current, session, directory);
            if (
                service != VelaService.Running
                || pid <= 0
                || current.Pid != pid
                || !result.CanChange
            )
                throw new InstallationException("未能核实服务进程，请检查服务状态和运行账号。");
            return (result, current);
        }
        catch (Exception error) when (IsExpected(error))
        {
            if (!released || expected.Enabled != true)
                token.ThrowIfCancellationRequested();
            var message = error switch
            {
                InstallationException known => known.Message,
                Win32Exception { NativeErrorCode: 1223 } or OperationCanceledException =>
                    "已取消安装。",
                UnauthorizedAccessException or Win32Exception { NativeErrorCode: 5 } =>
                    "安装权限不足，请检查管理员授权和目录权限。",
                _ => "安装未完成，请核对服务、程序目录和账号权限。",
            };
            if (released)
            {
                var restored = false;
                // 原驻留应跨越关窗. 普通临时后台则随窗口生命周期取消, 不在关窗后遗留进程.
                using var timeout =
                    expected.Enabled == true
                        ? new CancellationTokenSource()
                        : CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                try
                {
                    var (service, status) = await read(timeout.Token).ConfigureAwait(false);
                    if (
                        service == VelaService.Missing
                        && (
                            (!status.Running && !DaemonClient.IsActive())
                            || (
                                session!.CanManage(directory, status)
                                && status.Pid == expected.Pid
                                && status.StartedAtUtc == expected.Started
                            )
                        )
                    )
                        restored = await session!
                            .RestoreAsync(directory, expected.Enabled == true, timeout.Token)
                            .ConfigureAwait(false);
                }
                catch (Exception recovery) when (IsExpected(recovery))
                {
                    // 无法确认原实例或管理器状态时不再发起恢复.
                }
                message += restored ? "已恢复临时后台。" : "未确认恢复，请检查当前后台状态。";
            }
            token.ThrowIfCancellationRequested();
            throw new InstallationException(message);
        }
    }

    /// <summary>仅处理可预期的本机服务、权限、进程和通信错误.</summary>
    /// <param name="error">操作错误.</param>
    /// <returns>是否可按未确认处理.</returns>
    internal static bool IsExpected(Exception error) =>
        error
            is IOException
                or InvalidOperationException
                or ArgumentException
                or UnauthorizedAccessException
                or OperationCanceledException
                or Win32Exception
                or TimeoutException
                or InvalidDataException
                or System.Security.SecurityException
                or System.Text.Json.JsonException
                or System.Security.Cryptography.CryptographicException;
}
