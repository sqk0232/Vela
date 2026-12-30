namespace Vela.Core;

/// <summary>全局开关绑定的实际实例. 切换时重读并比对, 禁止把过期点击应用到别的后台.</summary>
/// <param name="Service">服务管理器状态.</param>
/// <param name="Enabled">服务模式表示已安装, 普通模式表示驻留, 无法确认时为空.</param>
/// <param name="CanChange">是否具备操作条件.</param>
/// <param name="Pid">当前后台进程号.</param>
/// <param name="Started">当前后台启动时刻.</param>
public sealed record DesktopSwitch(
    VelaService Service,
    bool? Enabled,
    bool CanChange,
    int? Pid,
    DateTimeOffset? Started
)
{
    /// <summary>服务已安装时仅控制服务, 过渡态也不降级.</summary>
    public bool IsService => Service is not (VelaService.Missing or VelaService.Unknown);

    /// <summary>仅接受已核实可移交的窗口后台或明确空闲的未安装状态.</summary>
    public bool CanInstall =>
        Service == VelaService.Missing
        && (CanChange || (Enabled == false && Pid is null && Started is null));

    /// <summary>按服务管理器、管道状态及窗口所有权共同决定显示值和权限.</summary>
    /// <param name="service">只读查询结果.</param>
    /// <param name="status">当前后台快照.</param>
    /// <param name="session">本窗口会话.</param>
    /// <param name="directory">CLI 所在目录.</param>
    /// <returns>此刻可供界面显示的状态.</returns>
    public static DesktopSwitch Inspect(
        VelaService service,
        DaemonStatus status,
        DesktopSession? session,
        string directory
    )
    {
        bool? enabled = service switch
        {
            VelaService.Running or VelaService.Stopped => true,
            VelaService.Missing when !status.Running => false,
            VelaService.Missing when status.Mode is "resident" or "resident-linked" => true,
            VelaService.Missing when status.Mode == "desktop" => false,
            _ => null,
        };
        var available = service switch
        {
            VelaService.Missing => session?.CanManage(directory, status) == true,
            VelaService.Stopped => status is { Running: false, Pid: null, StartedAtUtc: null },
            VelaService.Running => status is { Running: true, Pid: > 0, StartedAtUtc: not null }
                && status.Mode == (OperatingSystem.IsWindows() ? "windows" : "systemd")
                && status.CliDirectory is not null
                && string.Equals(
                    Path.TrimEndingDirectorySeparator(directory),
                    Path.TrimEndingDirectorySeparator(status.CliDirectory),
                    OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal
                ),
            _ => false,
        };
        return new(service, enabled, available, status.Pid, status.StartedAtUtc);
    }

    /// <summary>复核点击时的目标. 服务模式只允许经界面二次确认后停止并卸载, 普通模式只切换驻留.</summary>
    /// <param name="directory">CLI 所在目录.</param>
    /// <param name="session">本窗口会话.</param>
    /// <param name="networkId">当前展示的网络编号.</param>
    /// <param name="token">取消请求.</param>
    /// <returns>经核实的状态及当前网络快照.</returns>
    public Task<(DesktopSwitch Switch, DaemonStatus Status)> ChangeAsync(
        string directory,
        DesktopSession? session,
        int networkId,
        CancellationToken token
    ) =>
        ChangeAsync(
            directory,
            session,
            async ct =>
            {
                var status = await DaemonClient
                    .GetStatusAsync(directory, networkId, ct)
                    .ConfigureAwait(false);
                return (await DesktopSession.QueryServiceAsync(ct).ConfigureAwait(false), status);
            },
            ServiceRemoval.UninstallAsync,
            token
        );

    /// <summary>仅处理已确认的同一实例. 即使管理器部分失败也回读, 绝不自动切换到普通模式执行.</summary>
    /// <param name="directory">本窗口配套 CLI 所在目录.</param>
    /// <param name="session">本窗口会话, 已安装服务时可为空.</param>
    /// <param name="read">独立查询服务状态和后台管道.</param>
    /// <param name="uninstall">卸载已核实的本目录服务, 停止时不传进程号.</param>
    /// <param name="token">取消操作.</param>
    /// <returns>独立回读确认的新状态.</returns>
    internal async Task<(DesktopSwitch Switch, DaemonStatus Status)> ChangeAsync(
        string directory,
        DesktopSession? session,
        Func<CancellationToken, Task<(VelaService Service, DaemonStatus Status)>> read,
        Func<string, int?, CancellationToken, Task> uninstall,
        CancellationToken token
    )
    {
        var (service, current) = await read(token).ConfigureAwait(false);
        if (!CanChange || Enabled is null || this != Inspect(service, current, session, directory))
            throw new InvalidOperationException("后台状态已变化, 请刷新后重试.");
        var target = !Enabled.Value;
        if (IsService)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                token.ThrowIfCancellationRequested();
                await Task.Run(() => uninstall(directory, Pid, timeout.Token), timeout.Token)
                    .ConfigureAwait(false);
            }
            finally
            {
                (service, current) = await read(token).ConfigureAwait(false);
            }
            if (service != VelaService.Missing || current.Running)
                throw new IOException("未能确认服务已卸载且后台已停止.");
            return (Inspect(service, current, session, directory), current);
        }
        current = await session!
            .SetResidentAsync(directory, current, target, token)
            .ConfigureAwait(false);
        var result = Inspect(service, current, session, directory);
        if (!result.CanChange || result.Enabled != target || result.IsService != IsService)
            throw new IOException("无法确认切换结果.");
        return (result, current);
    }
}
