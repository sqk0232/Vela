using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32.SafeHandles;

namespace Vela.Core;

internal static partial class WindowsServiceControl
{
    /// <summary>使用新查询句柄再次核对服务名、命令、账号、启动方式和进程号.</summary>
    /// <param name="directory">当前 CLI 绝对目录.</param>
    /// <param name="pid">安装器核实的服务进程号.</param>
    internal static void VerifyInstalled(string directory, int pid)
    {
        using var manager = OpenSCManagerW(0, 0, 1);
        if (manager.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        using var service = OpenServiceW(manager, "Vela", 1 | 4);
        if (service.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        CheckRegistration(service, directory, pid, automatic: true);
    }

    /// <summary>先部署隔离程序, 再独占创建禁用的服务. 权限就绪后才允许自动启动.</summary>
    /// <param name="directory">由本进程位置推导的 CLI 目录.</param>
    /// <param name="caller">启动安装的桌面用户, 不取 UAC 代为授权的账号.</param>
    /// <returns>经过系统和管道共同验证的主进程号.</returns>
    internal static async Task<int> InstallAsync(string directory, WindowsIdentity caller)
    {
        using var manager = OpenSCManagerW(0, 0, 1 | 2);
        if (manager.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        var package = new WindowsServicePackage(
            directory,
            caller.User ?? throw new UnauthorizedAccessException()
        );
        var hashes = WindowsIdentity.RunImpersonated(
            caller.AccessToken,
            () =>
            {
                if (DaemonClient.IsActive())
                    throw new Win32Exception(1073);
                var manifest = WindowsPackage.Verify(directory, false);
                WindowsServiceFiles.Preflight(package);
                return manifest;
            }
        );
        package.Create(caller, hashes);
        bool keep = false;
        try
        {
            const uint queryConfig = 1,
                changeConfig = 2,
                queryStatus = 4,
                start = 0x10,
                stop = 0x20,
                delete = 0x10000;
            using var service = CreateServiceW(
                manager,
                "Vela",
                "Vela",
                queryConfig | changeConfig | queryStatus | start | stop | delete,
                (uint)ServiceType.Win32OwnProcess,
                4,
                1,
                package.Command,
                0,
                0,
                0,
                WindowsServicePackage.Account,
                0
            );
            if (service.IsInvalid)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            keep = true;
            int? started = null;
            bool requested = false,
                automatic = false,
                granted = false;
            try
            {
                WindowsServicePackage.VerifyAccount();
                LimitPrivileges(service);
                return await WindowsIdentity
                    .RunImpersonatedAsync(
                        caller.AccessToken,
                        async () =>
                        {
                            CheckRegistration(service, directory, null, automatic: false);
                            if (DaemonClient.IsActive())
                                throw new Win32Exception(1073);
                            WindowsServiceFiles.Change(package, true);
                            granted = true;
                            if (
                                ChangeServiceConfigW(
                                    service,
                                    uint.MaxValue,
                                    2,
                                    uint.MaxValue,
                                    0,
                                    0,
                                    0,
                                    0,
                                    0,
                                    0,
                                    0
                                ) == 0
                            )
                                throw new Win32Exception(Marshal.GetLastPInvokeError());
                            automatic = true;
                            CheckRegistration(service, directory, null, automatic: true);
                            if (DaemonClient.IsActive())
                                throw new Win32Exception(1073);
                            if (StartServiceW(service, 0, 0) == 0)
                                throw new Win32Exception(Marshal.GetLastPInvokeError());
                            requested = true;
                            using var deadline = new CancellationTokenSource(
                                TimeSpan.FromSeconds(20)
                            );
                            var token = deadline.Token;
                            while (true)
                            {
                                token.ThrowIfCancellationRequested();
                                var state = ReadStatus(service);
                                if (state.Status.State == (uint)ServiceControllerStatus.Stopped)
                                    throw new Win32Exception(
                                        (int)(
                                            state.Status.ExitCode == 0
                                                ? 1067
                                                : state.Status.ExitCode
                                        )
                                    );
                                if (
                                    state.Status.State == (uint)ServiceControllerStatus.Running
                                    && state.Pid > 0
                                )
                                {
                                    started ??= checked((int)state.Pid);
                                    CheckRegistration(service, directory, started, automatic: true);
                                    try
                                    {
                                        var status = await DaemonClient
                                            .GetStatusAsync(directory, token)
                                            .ConfigureAwait(false);
                                        if (status.Running)
                                        {
                                            if (
                                                status.Pid != started
                                                || !DesktopSwitch
                                                    .Inspect(
                                                        VelaService.Running,
                                                        status,
                                                        null,
                                                        directory
                                                    )
                                                    .CanChange
                                            )
                                                throw new InvalidOperationException(
                                                    "服务管道身份不匹配."
                                                );
                                            CheckRegistration(
                                                service,
                                                directory,
                                                started,
                                                automatic: true
                                            );
                                            return started.Value;
                                        }
                                    }
                                    catch (System.TimeoutException)
                                        when (!token.IsCancellationRequested) { }
                                }
                                await Task.Delay(100, token).ConfigureAwait(false);
                            }
                        }
                    )
                    .ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    await WindowsIdentity
                        .RunImpersonatedAsync(
                            caller.AccessToken,
                            async () =>
                            {
                                using var timeout = new CancellationTokenSource(
                                    TimeSpan.FromSeconds(10)
                                );
                                var observed = ReadStatus(service);
                                while (
                                    observed.Status.State
                                        is (uint)ServiceControllerStatus.StartPending
                                            or (uint)ServiceControllerStatus.StopPending
                                )
                                {
                                    await Task.Delay(100, timeout.Token).ConfigureAwait(false);
                                    observed = ReadStatus(service);
                                }
                                int? pid =
                                    observed.Status.State == (uint)ServiceControllerStatus.Stopped
                                        ? null
                                        : started;
                                CheckRegistration(service, directory, pid, automatic);
                                if (!requested && pid is null)
                                    DeleteStopped(
                                        service,
                                        directory,
                                        true,
                                        timeout.Token,
                                        package,
                                        automatic,
                                        granted
                                    );
                                else
                                    await StopAndDeleteAsync(
                                            service,
                                            directory,
                                            pid,
                                            timeout.Token,
                                            package,
                                            automatic
                                        )
                                        .ConfigureAwait(false);
                            }
                        )
                        .ConfigureAwait(false);
                    keep = false;
                }
                catch (Exception rollback) when (ServiceInstallation.IsExpected(rollback))
                {
                    throw new Win32Exception(WindowsSetup.Incomplete);
                }
                throw;
            }
        }
        finally
        {
            if (!keep)
                package.Remove();
        }
    }

    /// <summary>只保留 Windows 路径遍历权限. 管道身份识别使用 Identification, 不申请冒充特权.</summary>
    /// <param name="service">本次创建的独占服务句柄.</param>
    private static unsafe void LimitPrivileges(ServiceHandle service)
    {
        const uint requiredPrivileges = 6;
        fixed (char* privileges = "SeChangeNotifyPrivilege\0\0")
        {
            var list = privileges;
            if (ChangeServiceConfig2W(service, requiredPrivileges, &list) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    /// <summary>仅切换已持有注册对象的启动方式.</summary>
    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial int ChangeServiceConfigW(
        ServiceHandle service,
        uint type,
        uint start,
        uint error,
        nint image,
        nint group,
        nint tag,
        nint dependencies,
        nint account,
        nint password,
        nint display
    );

    /// <summary>设置本次创建服务的最小特权集.</summary>
    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int ChangeServiceConfig2W(
        ServiceHandle service,
        uint level,
        char** data
    );

    /// <summary>创建本机固定名称服务, 只为新句柄请求更改启动方式和特权的权限.</summary>
    [LibraryImport(
        "advapi32.dll",
        SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16
    )]
    private static partial ServiceHandle CreateServiceW(
        ServiceHandle manager,
        string name,
        string display,
        uint rights,
        uint type,
        uint start,
        uint errors,
        string image,
        nint group,
        nint tag,
        nint dependencies,
        string account,
        nint password
    );

    /// <summary>只启动已持有句柄的服务, 不追加命令行.</summary>
    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial int StartServiceW(ServiceHandle service, uint count, nint arguments);
}
