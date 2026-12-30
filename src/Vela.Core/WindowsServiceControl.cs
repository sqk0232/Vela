using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32.SafeHandles;

namespace Vela.Core;

/// <summary>只使用同一个 SCM 服务句柄安装、检查、停止和删除, 避免按名称重新打开时误删替换后的服务.</summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsServiceControl
{
    /// <summary>在停止之前一次申请最小权限. 删除只标记服务, 返回时释放句柄供外层核实已移除.</summary>
    /// <param name="directory">本窗口的 CLI 目录.</param>
    /// <param name="pid">确认时的服务进程号, 已停止时为空.</param>
    /// <param name="token">操作时限.</param>
    /// <returns>已经提交删除并释放本次持有的句柄.</returns>
    /// <param name="caller">若通过 UAC 受托打开句柄, 使用原桌面用户核实服务账号和管道.</param>
    internal static async Task RemoveAsync(
        string directory,
        int? pid,
        CancellationToken token,
        WindowsIdentity? caller = null
    )
    {
        const uint connect = 1;
        const uint queryConfig = 1,
            queryStatus = 4,
            stop = 0x20,
            delete = 0x10000;
        using var manager = OpenSCManagerW(0, 0, connect);
        if (manager.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        using var service = OpenServiceW(
            manager,
            "Vela",
            queryConfig | queryStatus | delete | (pid.HasValue ? stop : 0)
        );
        if (service.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        using var current = WindowsIdentity.GetCurrent();
        var user = caller ?? current;
        var package = new WindowsServicePackage(
            directory,
            user.User ?? throw new UnauthorizedAccessException()
        );
        var dedicated = WindowsIdentity.RunImpersonated(
            user.AccessToken,
            () => CheckRegistration(service, directory, pid)
        );
        if (dedicated)
            package.Verify();
        await WindowsIdentity
            .RunImpersonatedAsync(
                user.AccessToken,
                () => StopAndDeleteAsync(service, directory, pid, token, dedicated ? package : null)
            )
            .ConfigureAwait(false);
        if (dedicated)
            package.Remove();
    }

    /// <summary>只操作已打开的同一个注册对象, 同时用于安装未完成时的回退.</summary>
    /// <param name="service">已核实的服务句柄.</param>
    /// <param name="directory">配套程序目录.</param>
    /// <param name="pid">已确认的进程号, 停止时为空.</param>
    /// <param name="token">操作时限.</param>
    /// <param name="package">专用服务需要收回授权, 旧版服务为空.</param>
    /// <param name="automatic">仅安装失败回退时限定启动类型.</param>
    private static async Task StopAndDeleteAsync(
        ServiceHandle service,
        string directory,
        int? pid,
        CancellationToken token,
        WindowsServicePackage? package,
        bool? automatic = null
    )
    {
        if (pid is not null)
        {
            if (CheckRegistration(service, directory, pid, automatic) != (package is not null))
                throw new InvalidOperationException("服务身份已变化.");
            using var process = package is null
                ? null
                : WindowsIdentity.RunImpersonated(
                    SafeAccessTokenHandle.InvalidHandle,
                    () => OpenForWait(pid.Value)
                );
            if (process is not null)
                CheckRegistration(service, directory, pid, automatic);
            token.ThrowIfCancellationRequested();
            const uint requestStop = 1;
            if (ControlService(service, requestStop, out _) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            while (true)
            {
                var observed = ReadStatus(service);
                var state = (ServiceControllerStatus)observed.Status.State;
                if (state == ServiceControllerStatus.Stopped)
                    break;
                if (
                    state != ServiceControllerStatus.StopPending
                    && (state != ServiceControllerStatus.Running || observed.Pid != pid)
                )
                    throw new InvalidOperationException("服务实例已变化, 保留注册.");
                await Task.Delay(100, token).ConfigureAwait(false);
            }
            if (process is not null)
            {
                while (WaitForSingleObject(process, 0) is var result && result != 0)
                {
                    if (result != 258)
                        throw new Win32Exception(Marshal.GetLastPInvokeError());
                    await Task.Delay(50, token).ConfigureAwait(false);
                }
            }
        }
        DeleteStopped(service, directory, false, token, package, automatic);
    }

    /// <summary>只对已核对的专用服务 PID 打开同步权限. 先持有句柄, 防止停止时复用 PID.</summary>
    private static SafeProcessHandle OpenForWait(int pid)
    {
        var process = OpenProcess(0x100000, 0, pid);
        if (process.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return process;
    }

    /// <summary>仅为等待退出打开已核实的服务进程.</summary>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint rights, int inherit, int pid);

    /// <summary>查询已持有进程句柄的退出状态.</summary>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    /// <summary>仅撤销新建且从未请求启动的注册时允许有无关后台. 常规卸载仍要求后台完全退出.</summary>
    private static void DeleteStopped(
        ServiceHandle service,
        string directory,
        bool neverStarted,
        CancellationToken token,
        WindowsServicePackage? package,
        bool? automatic,
        bool granted = true
    )
    {
        if (CheckRegistration(service, directory, null, automatic) != (package is not null))
            throw new InvalidOperationException("服务身份已变化.");
        if (!neverStarted && DaemonClient.IsActive())
            throw new IOException("后台仍在运行, 未删除服务.");
        token.ThrowIfCancellationRequested();
        try
        {
            if (package is not null && granted)
                WindowsServiceFiles.Change(package, false);
            if (CheckRegistration(service, directory, null, automatic) != (package is not null))
                throw new InvalidOperationException("服务身份已变化.");
            if (DeleteService(service) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        catch
        {
            // 常规卸载失败时原注册仍在, 恢复其配置访问. 新服务未完成时不得扩大授权.
            if (package is not null && automatic is null)
                WindowsServiceFiles.Change(package, true);
            throw;
        }
    }

    /// <summary>核对独立服务、完整命令、运行账号和实际 PID. 不解析任意参数或环境变量.</summary>
    /// <param name="service">同一个待操作句柄.</param>
    /// <param name="directory">配套 CLI 目录.</param>
    /// <param name="pid">期望的服务进程号, 停止后为空.</param>
    /// <param name="automatic">安装时必须核实开机自启, 卸载仍兼容以前的服务.</param>
    /// <returns>是否为专用虚拟账号服务.</returns>
    private static unsafe bool CheckRegistration(
        ServiceHandle service,
        string directory,
        int? pid,
        bool? automatic = null
    )
    {
        var cli = ServiceRemoval.CheckInstallation(directory);
        const int maxConfigBytes = 8192; // QueryServiceConfigW 的最大缓冲区.
        byte* bytes = stackalloc byte[maxConfigBytes];
        if (QueryServiceConfigW(service, bytes, maxConfigBytes, out _) == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        var config = (ServiceConfig*)bytes;
        using var identity = WindowsIdentity.GetCurrent();
        var command = Marshal.PtrToStringUni(config->Command);
        var account = Marshal.PtrToStringUni(config->Account);
        var package = new WindowsServicePackage(
            directory,
            identity.User ?? throw new UnauthorizedAccessException()
        );
        var dedicated = MatchesDedicated(package, command, account);
        if (
            config->Type != (uint)ServiceType.Win32OwnProcess
            || (automatic.HasValue && (!dedicated || config->Start != (automatic.Value ? 2u : 4u)))
            || (!dedicated && !MatchesInstallation(cli, command, account, identity.Name))
        )
            throw new InvalidOperationException("服务所属的程序或账号与当前安装不一致.");
        var status = ReadStatus(service);
        if (
            status.Status.Type != (uint)ServiceType.Win32OwnProcess
            || (
                pid is null
                    ? status.Status.State != (uint)ServiceControllerStatus.Stopped
                    : status.Status.State != (uint)ServiceControllerStatus.Running
                        || status.Pid != pid
            )
        )
            throw new InvalidOperationException("服务实例已变化, 请刷新后重试.");
        return dedicated;
    }

    /// <summary>只接受当前安装目录、启动用户 SID 和同盘受保护副本组成的固定命令.</summary>
    internal static bool MatchesDedicated(
        WindowsServicePackage package,
        string? command,
        string? account
    ) =>
        string.Equals(account, WindowsServicePackage.Account, StringComparison.OrdinalIgnoreCase)
        && string.Equals(command, package.Command, StringComparison.OrdinalIgnoreCase);

    /// <summary>发送首字节前验证管道所有者. 服务另核对 SCM 命令、账号及实际服务端 PID.</summary>
    /// <param name="client">已建立的本机连接.</param>
    /// <param name="directory">调用方配套程序目录.</param>
    internal static void VerifyPipe(NamedPipeClientStream client, string directory)
    {
        var owner = client.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        using var identity = WindowsIdentity.GetCurrent();
        if (owner is null || (owner != identity.User && owner != WindowsServicePackage.Sid))
            throw new UnauthorizedAccessException("后台管道不属于当前用户或服务.");
        using var manager = OpenSCManagerW(0, 0, 1);
        if (manager.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        using var service = OpenServiceW(manager, "Vela", 1 | 4);
        if (service.IsInvalid)
        {
            var code = Marshal.GetLastPInvokeError();
            if (code == 1060 && owner == identity.User)
                return;
            throw new Win32Exception(code);
        }
        if (
            GetNamedPipeServerProcessId(client.SafePipeHandle, out var pid) == 0
            || pid <= 0
            || CheckRegistration(service, directory, pid) != (owner == WindowsServicePackage.Sid)
        )
            throw new UnauthorizedAccessException("管道与本机服务身份不匹配.");
    }

    /// <summary>从当前连接读取真实服务端 PID, 不使用对端返回的声明.</summary>
    [LibraryImport("kernel32.dll")]
    private static partial int GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);

    /// <summary>只接受安装说明中的完整命令和当前账号. 本机账号允许使用点号限定.</summary>
    /// <param name="cli">已核实的配套程序.</param>
    /// <param name="command">SCM 中的原始二进制路径及参数.</param>
    /// <param name="account">SCM 中的服务账号.</param>
    /// <param name="current">当前令牌的完整账号名称.</param>
    /// <returns>是否为本安装的服务.</returns>
    internal static bool MatchesInstallation(
        string cli,
        string? command,
        string? account,
        string current
    )
    {
        if (account?.StartsWith(@".\", StringComparison.Ordinal) == true)
            account = Environment.MachineName + account[1..];
        return string.Equals(account, current, StringComparison.OrdinalIgnoreCase)
            && string.Equals(command, $"\"{cli}\" service", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>从持有的服务句柄读取状态和主进程号.</summary>
    /// <param name="service">服务句柄.</param>
    /// <returns>SCM 的状态快照.</returns>
    private static unsafe ProcessStatus ReadStatus(ServiceHandle service)
    {
        if (
            QueryServiceStatusEx(service, 0, out var status, (uint)sizeof(ProcessStatus), out _)
            == 0
        )
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return status;
    }

    /// <summary>SCM 管理器和服务的句柄都由 CloseServiceHandle 释放.</summary>
    private sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        /// <summary>供 LibraryImport 在返回原生句柄时构造拥有所有权的包装.</summary>
        public ServiceHandle()
            : base(true) { }

        /// <summary>释放本次打开的原生句柄.</summary>
        /// <returns>释放是否成功.</returns>
        protected override bool ReleaseHandle() => CloseServiceHandle(handle) != 0;
    }

    /// <summary>对应 winsvc.h 中的 QUERY_SERVICE_CONFIGW, 字符串指针只在查询缓冲区有效时读取.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceConfig
    {
        internal uint Type,
            Start,
            ErrorControl;
        internal nint Command,
            Group;
        internal uint Tag;
        internal nint Dependencies,
            Account,
            Display;
    }

    /// <summary>对应 winsvc.h 中的 SERVICE_STATUS.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        internal uint Type;
        internal uint State;
        internal uint Controls,
            ExitCode,
            ServiceExitCode,
            Checkpoint,
            WaitHint;
    }

    /// <summary>对应 winsvc.h 中的 SERVICE_STATUS_PROCESS.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessStatus
    {
        internal ServiceStatus Status;
        internal uint Pid,
            Flags;
    }

    /// <summary>连接本机活动服务数据库.</summary>
    /// <param name="machine">零表示本机.</param>
    /// <param name="database">零表示活动数据库.</param>
    /// <param name="access">所需连接权限.</param>
    /// <returns>管理器句柄, 失败时无效.</returns>
    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial ServiceHandle OpenSCManagerW(nint machine, nint database, uint access);

    /// <summary>按精确服务名及所需权限打开服务.</summary>
    /// <param name="manager">本机管理器句柄.</param>
    /// <param name="name">服务名.</param>
    /// <param name="access">所需服务权限.</param>
    /// <returns>服务句柄, 失败时无效.</returns>
    [LibraryImport(
        "advapi32.dll",
        SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16
    )]
    private static partial ServiceHandle OpenServiceW(
        ServiceHandle manager,
        string name,
        uint access
    );

    /// <summary>读取服务的注册配置.</summary>
    /// <param name="service">服务句柄.</param>
    /// <param name="buffer">接收配置和字符串的缓冲区.</param>
    /// <param name="size">缓冲区字节数.</param>
    /// <param name="needed">空间不足时所需字节数.</param>
    /// <returns>非零表示成功.</returns>
    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int QueryServiceConfigW(
        ServiceHandle service,
        byte* buffer,
        uint size,
        out uint needed
    );

    /// <summary>查询服务状态及主进程号.</summary>
    /// <param name="service">服务句柄.</param>
    /// <param name="level">零表示查询进程状态.</param>
    /// <param name="status">返回的主进程状态.</param>
    /// <param name="size">状态结构字节数.</param>
    /// <param name="needed">空间不足时所需字节数.</param>
    /// <returns>非零表示成功.</returns>
    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial int QueryServiceStatusEx(
        ServiceHandle service,
        int level,
        out ProcessStatus status,
        uint size,
        out uint needed
    );

    /// <summary>发送停止请求, 不连带操作依赖服务.</summary>
    /// <param name="service">服务句柄.</param>
    /// <param name="control">控制码.</param>
    /// <param name="status">返回的服务状态.</param>
    /// <returns>非零表示成功.</returns>
    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial int ControlService(
        ServiceHandle service,
        uint control,
        out ServiceStatus status
    );

    /// <summary>将已停止的服务标记为删除.</summary>
    /// <param name="service">已核对的服务句柄.</param>
    /// <returns>非零表示成功.</returns>
    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial int DeleteService(ServiceHandle service);

    /// <summary>释放 SCM 对象句柄.</summary>
    /// <param name="handle">待释放的管理器或服务句柄.</param>
    /// <returns>非零表示成功.</returns>
    [LibraryImport("advapi32.dll")]
    private static partial int CloseServiceHandle(nint handle);
}
