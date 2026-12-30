using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.ServiceProcess;
using System.Text;

namespace Vela.Core;

/// <summary>界面会话. 借用已有后台, 或经唯一的父管道管理同目录的窗口后台.</summary>
public sealed class DesktopSession : IAsyncDisposable
{
    private Process? _child;
    private NamedPipeClientStream? _link;
    private DateTimeOffset? _started;
    private bool _resident;

    /// <summary>当前会话是否持有窗口后台的独占管道.</summary>
    public bool OwnsProcess => _child is not null;

    /// <summary>已被安装流程释放、借用或进程已经结束的会话不再持有正在运行的窗口后台.</summary>
    internal bool HasRunningChild => _child is { HasExited: false };

    /// <summary>仅允许通过连接与服务检查创建会话.</summary>
    private DesktopSession() { }

    /// <summary>连接现有后台. 仅在明确没有安装服务时启动临时子进程.</summary>
    /// <param name="cliBaseDirectory">CLI 所在绝对目录.</param>
    /// <param name="cancellationToken">取消启动.</param>
    /// <returns>由界面退出时释放的会话.</returns>
    public static Task<DesktopSession> OpenAsync(
        string cliBaseDirectory,
        CancellationToken cancellationToken = default
    ) => OpenAsync(cliBaseDirectory, IsInstalledAsync, cancellationToken);

    /// <summary>桌面入口只对自己新建的 Windows 后台请求默认托盘. 借用时不改变原有运行方式.</summary>
    /// <param name="cliBaseDirectory">配套 CLI 的绝对目录.</param>
    /// <param name="cancellationToken">取消启动.</param>
    /// <returns>按后台实际就绪模式管理退出的会话.</returns>
    public static Task<DesktopSession> OpenWindowAsync(
        string cliBaseDirectory,
        CancellationToken cancellationToken
    ) =>
        OpenAsync(
            cliBaseDirectory,
            IsInstalledAsync,
            cancellationToken,
            requestTray: OperatingSystem.IsWindows()
        );

    /// <summary>先尝试复用后台, 服务状态不确定时拒绝另起实例.</summary>
    /// <param name="directory">CLI 所在绝对目录.</param>
    /// <param name="installed">只读的服务安装状态查询, 空值表示未知.</param>
    /// <param name="token">取消启动.</param>
    /// <param name="requestTray">是否在自己启动的临时进程中尝试注册托盘.</param>
    /// <returns>已就绪的会话.</returns>
    internal static async Task<DesktopSession> OpenAsync(
        string directory,
        Func<CancellationToken, Task<bool?>> installed,
        CancellationToken token,
        bool requestTray = false
    )
    {
        var session = new DesktopSession();
        if ((await DaemonClient.GetStatusAsync(directory, token).ConfigureAwait(false)).Running)
        {
            return session;
        }
        var check = await installed(token).ConfigureAwait(false);
        if (check != false)
        {
            throw new InvalidOperationException(
                check == true
                    ? "Vela 服务已安装但未能连接, 请检查服务状态和运行账号."
                    : "无法确认 Vela 服务是否已安装, 未启动临时后台."
            );
        }
        token.ThrowIfCancellationRequested();
        var executable = Path.Combine(directory, OperatingSystem.IsWindows() ? "vela.exe" : "vela");
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "_desktop", requestTray ? "tray" : "managed" },
        };
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromSeconds(8));
        var child = Process.Start(start) ?? throw new IOException("无法启动临时后台.");
        session._child = child;
        try
        {
            do
            {
                DaemonStatus? result = null;
                try
                {
                    result = await DaemonClient
                        .GetStatusAsync(directory, startup.Token)
                        .ConfigureAwait(false);
                }
                catch (System.TimeoutException)
                {
                    // 启动时单例标记可能先于管道就绪. 仍须检查取消和子进程退出, 不重置总时限.
                    startup.Token.ThrowIfCancellationRequested();
                }
                catch (IOException) when (requestTray)
                {
                    // 托盘可能在首次状态响应前就被用户退出. 在启动时限内区分断管和正常停机.
                    await Task.Delay(25, startup.Token).ConfigureAwait(false);
                }
                if (result?.Running == true)
                {
                    var resident = requestTray && result.Mode == "resident-linked";
                    if (
                        result.Pid != child.Id
                        || child.HasExited
                        || (!resident && result.Mode != "desktop")
                    )
                    {
                        await session.DisposeAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        session._started = result.StartedAtUtc;
                        session._resident = resident;
                    }
                    return session;
                }
                if (child.HasExited)
                {
                    if (requestTray && child.ExitCode == 0)
                    {
                        // 让监视器保留空会话, 不能将明确退出当成启动失败并重新拉起.
                        await session.DisposeAsync().ConfigureAwait(false);
                        return session;
                    }
                    throw new IOException(
                        $"临时后台启动失败. {await child.StandardError.ReadToEndAsync(startup.Token).ConfigureAwait(false)}"
                    );
                }
            } while (true);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>重连请求绑定进程号、启动时刻和实际目录, 防止旧界面操作新实例.</summary>
    /// <param name="status">界面已核对的后台快照.</param>
    /// <returns>原管道协议的操作帧正文.</returns>
    internal static byte[] AttachRequest(DaemonStatus status) =>
        Encoding.UTF8.GetBytes(
            FormattableString.Invariant(
                $"R{status.Pid}/{status.StartedAtUtc?.UtcTicks}/{status.CliDirectory}"
            )
        );

    /// <summary>仅允许控制自身管道或同目录已释放的驻留后台.</summary>
    /// <param name="directory">当前界面对应的 CLI 目录.</param>
    /// <param name="status">已读取的后台实例.</param>
    /// <returns>是否符合窗口控制条件.</returns>
    internal bool CanManage(string directory, DaemonStatus status) =>
        status is { Running: true, Pid: > 0, StartedAtUtc: not null, CliDirectory: not null }
        && string.Equals(
            Path.TrimEndingDirectorySeparator(directory),
            Path.TrimEndingDirectorySeparator(status.CliDirectory),
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal
        )
        && (
            _child is null
                ? status.Mode == "resident"
                : status.Mode is "desktop" or "resident-linked"
                    && !_child.HasExited
                    && _child.Id == status.Pid
                    && _started == status.StartedAtUtc
        );

    /// <summary>在原进程内更改退出条件. 重连时由服务端串行核验并移交唯一管道.</summary>
    /// <param name="directory">本窗口的 CLI 目录.</param>
    /// <param name="status">变更前已核实的实例.</param>
    /// <param name="enabled">是否驻留.</param>
    /// <param name="token">操作时限.</param>
    /// <returns>经独立读取确认的后台状态.</returns>
    internal async Task<DaemonStatus> SetResidentAsync(
        string directory,
        DaemonStatus status,
        bool enabled,
        CancellationToken token
    )
    {
        if (!CanManage(directory, status) || enabled != (status.Mode == "desktop"))
            throw new InvalidOperationException("当前窗口没有此后台的控制权.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var limit = deadline.Token;
        if (_child is null)
        {
            var link = new NamedPipeClientStream(
                ".",
                DaemonClient.PipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
            );
            try
            {
                await link.ConnectAsync(500, limit).ConfigureAwait(false);
                var request = AttachRequest(status);
                await link.WriteAsync(BitConverter.GetBytes(request.Length), limit)
                    .ConfigureAwait(false);
                await link.WriteAsync(request, limit).ConfigureAwait(false);
                var reply = new byte[1];
                await link.ReadExactlyAsync(reply, limit).ConfigureAwait(false);
                if (reply[0] != 'R')
                    throw new InvalidOperationException("驻留后台已变化或已被其他窗口管理.");
                _child = Process.GetProcessById(status.Pid!.Value);
                _link = link;
                _started = status.StartedAtUtc;
                _resident = true;
            }
            catch
            {
                link.Dispose();
                throw;
            }
        }
        Stream owner = _link ?? _child.StandardInput.BaseStream;
        limit.ThrowIfCancellationRequested();
        // 已提交的单字节控制不能因窗口同时关闭而在刷新与记录之间被取消.
        await owner
            .WriteAsync(new byte[] { enabled ? (byte)1 : (byte)0 }, CancellationToken.None)
            .ConfigureAwait(false);
        await owner.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        _resident = enabled;
        while (true)
        {
            var actual = await DaemonClient
                .GetStatusAsync(directory, status.NetworkId, limit)
                .ConfigureAwait(false);
            if (!CanManage(directory, actual))
                throw new InvalidOperationException("窗口后台已变化, 请刷新.");
            if (actual.Mode == (enabled ? "resident-linked" : "desktop"))
                return actual;
            await Task.Delay(25, limit).ConfigureAwait(false);
        }
    }

    /// <summary>仅关闭本窗口持有的管道. 驻留进程继续运行, 借用会话不发送退出指令.</summary>
    /// <returns>等待临时后台完成退出.</returns>
    public async ValueTask DisposeAsync()
    {
        using var child = Interlocked.Exchange(ref _child, null);
        if (child is null)
        {
            return;
        }
        if (Interlocked.Exchange(ref _link, null) is { } link)
            link.Dispose();
        else
            child.StandardInput.Close();
        if (_resident)
            return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await child.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
    }

    /// <summary>安装失败后仅在仍无服务且无后台时恢复原窗口会话. 不接管并发启动的实例.</summary>
    /// <param name="directory">原窗口的配套目录.</param>
    /// <param name="resident">切换前是否驻留.</param>
    /// <param name="token">恢复时限.</param>
    /// <returns>是否已恢复原模式.</returns>
    internal async Task<bool> RestoreAsync(string directory, bool resident, CancellationToken token)
    {
        var interrupted = _child is not null;
        if (!interrupted)
        {
            await using var fresh = await OpenAsync(
                    directory,
                    IsInstalledAsync,
                    token,
                    requestTray: resident && OperatingSystem.IsWindows()
                )
                .ConfigureAwait(false);
            _child = Interlocked.Exchange(ref fresh._child, null);
            _resident = fresh._resident;
            _started = fresh._started;
        }
        var status = await DaemonClient.GetStatusAsync(directory, token).ConfigureAwait(false);
        if (!CanManage(directory, status))
            return false;
        if (resident && !_resident && (!OperatingSystem.IsWindows() || interrupted))
        {
            if (status.Mode == "desktop")
                await SetResidentAsync(directory, status, true, token).ConfigureAwait(false);
            else if (status.Mode == "resident-linked")
                _resident = true;
        }
        return resident == _resident;
    }

    /// <summary>只读查询当前平台的服务管理器. 仅明确的不存在结果可用于启动临时进程.</summary>
    /// <param name="token">取消用户服务查询.</param>
    /// <returns>已安装、未安装或未知.</returns>
    internal static async Task<bool?> IsInstalledAsync(CancellationToken token) =>
        (await QueryServiceAsync(token).ConfigureAwait(false)) switch
        {
            VelaService.Missing => false,
            VelaService.Unknown => null,
            _ => true,
        };

    /// <summary>只读核对服务的安装和运行状态. 用户单元须同时不存在且未活动才认定为缺失.</summary>
    /// <param name="token">取消查询.</param>
    /// <returns>服务管理器报告的状态.</returns>
    public static async Task<VelaService> QueryServiceAsync(CancellationToken token)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return await Task.Run(ReadWindowsService, token).ConfigureAwait(false);
            }
            if (!OperatingSystem.IsLinux())
            {
                return VelaService.Unknown;
            }

            var start = new ProcessStartInfo("/usr/bin/systemctl")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList =
                {
                    "--user",
                    "show",
                    "vela.service",
                    "--property=LoadState,ActiveState",
                },
            };
            using var process = Process.Start(start);
            if (process is null)
            {
                return VelaService.Unknown;
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                var output = await process
                    .StandardOutput.ReadToEndAsync(timeout.Token)
                    .ConfigureAwait(false);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                var lines = output.Split('\n', StringSplitOptions.TrimEntries);
                if (
                    lines.Contains("LoadState=not-found")
                    && lines.Contains("ActiveState=inactive")
                    && process.ExitCode is 0 or 4
                )
                    return VelaService.Missing;
                if (process.ExitCode == 0 && lines.Contains("LoadState=loaded"))
                {
                    if (lines.Contains("ActiveState=active"))
                        return VelaService.Running;
                    if (
                        lines.Contains("ActiveState=inactive")
                        || lines.Contains("ActiveState=failed")
                    )
                        return VelaService.Stopped;
                    return VelaService.Unavailable;
                }
                return lines.Any(line =>
                    line is "LoadState=masked" or "LoadState=error" or "LoadState=bad-setting"
                )
                    ? VelaService.Unavailable
                    : VelaService.Unknown;
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    process.Kill();
                }
                token.ThrowIfCancellationRequested();
                return VelaService.Unknown;
            }
        }
        catch (InvalidOperationException error)
            when (error.InnerException is Win32Exception { NativeErrorCode: 1060 })
        {
            return VelaService.Missing;
        }
        catch (Exception error)
            when (error
                    is InvalidOperationException
                        or Win32Exception
                        or UnauthorizedAccessException
                        or IOException
            )
        {
            return VelaService.Unknown;
        }
    }

    /// <summary>在后台线程按服务名读取 Windows 服务管理器, 不按显示名匹配. 过渡或暂停期间禁止操作.</summary>
    /// <returns>管理器确认的运行状态.</returns>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static VelaService ReadWindowsService()
    {
        using var service = new ServiceController { ServiceName = "Vela" };
        return service.Status switch
        {
            ServiceControllerStatus.Running => VelaService.Running,
            ServiceControllerStatus.Stopped => VelaService.Stopped,
            _ => VelaService.Unavailable,
        };
    }
}
