using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Vela.Core;

/// <summary>只允许经 Windows 授权启动本发布版桌面入口. 不接收程序路径、命令行或指定账号.</summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsSetup
{
    internal const int WrongUser = 20001,
        Incomplete = 20002;
    internal const string Install = "_install-service",
        Maintain = "_maintain-service",
        Remove = "_remove-service";

    /// <summary>当前窗口是否为管理员的过滤令牌. 服务模式下只能由同账号管理员窗口维护.</summary>
    internal static bool RequiresElevation
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return GetTokenInformation(identity.AccessToken, 18, out var kind, sizeof(int), out _)
                    != 0
                && kind == 3;
        }
    }

    /// <summary>请求安装并从原进程再次核对服务配置和 PID.</summary>
    /// <param name="directory">当前 CLI 目录.</param>
    /// <param name="token">提交前取消.</param>
    /// <returns>主进程号.</returns>
    internal static async Task<int> InstallAsync(string directory, CancellationToken token)
    {
        var pid = await LaunchAsync(Install, directory, 0, token).ConfigureAwait(false);
        if (pid <= 0)
            throw new InstallationException("安装进程未返回有效的服务状态。");
        WindowsServiceControl.VerifyInstalled(directory, pid);
        return pid;
    }

    /// <summary>仅在用户主动要求维护时弹出 UAC, 保持原窗口可用.</summary>
    /// <param name="directory">当前窗口配套目录.</param>
    /// <param name="token">提交前取消.</param>
    /// <returns>管理员维护窗口启动请求已提交.</returns>
    internal static Task MaintainAsync(string directory, CancellationToken token) =>
        Task.Run(() => LaunchAsync(Maintain, directory, 0, token), token);

    /// <summary>普通用户已确认卸载后由管理员打开同一个服务句柄, 原用户复核服务身份.</summary>
    /// <param name="directory">当前窗口配套目录.</param>
    /// <param name="pid">已确认的服务 PID.</param>
    /// <param name="token">提交前取消.</param>
    /// <returns>删除请求已提交, 窗口另行回读.</returns>
    internal static Task RemoveAsync(string directory, int? pid, CancellationToken token) =>
        LaunchAsync(Remove, directory, pid ?? 0, token);

    /// <summary>始终通过系统 Shell 请求授权, 只传固定操作、调用进程及其创建时间和目标 PID.</summary>
    private static async Task<int> LaunchAsync(
        string operation,
        string directory,
        int target,
        CancellationToken token
    )
    {
        var path = Environment.ProcessPath ?? throw new IOException("无法识别当前应用.");
        using var image = File.OpenRead(path);
        WindowsPackage.Verify(directory, false);
        using var current = Process.GetCurrentProcess();
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList =
            {
                operation,
                current.Id.ToString(CultureInfo.InvariantCulture),
                current.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture),
                target.ToString(CultureInfo.InvariantCulture),
            },
        };
        token.ThrowIfCancellationRequested();
        using var child = Process.Start(start) ?? throw new IOException("未能启动系统授权窗口.");
        if (operation == Maintain)
            return 0;
        await child.WaitForExitAsync().ConfigureAwait(false);
        var code = child.ExitCode;
        if (code < 0)
            throw new InstallationException(Explain(-code));
        return code;
    }

    /// <summary>只允许已由系统提升的进程接收固定操作. 校验父窗口的完整路径、启动时刻、会话和令牌.</summary>
    /// <param name="args">内部固定参数, 不接受路径或账号.</param>
    /// <returns>安装返回主进程号, 维护或卸载成功返回零, 失败返回负错误码.</returns>
    internal static async Task<int> RunAsync(string[] args)
    {
        try
        {
            using var admin = WindowsIdentity.GetCurrent();
            if (
                !new WindowsPrincipal(admin).IsInRole(WindowsBuiltInRole.Administrator)
                || args is not [Install or Maintain or Remove, var origin, var ticks, var target]
                || !int.TryParse(
                    origin,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var pid
                )
                || !long.TryParse(
                    ticks,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var time
                )
                || !int.TryParse(
                    target,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var servicePid
                )
                || (args[0] != Remove && servicePid != 0)
            )
                return -5;
            using var process = Process.GetProcessById(pid);
            using var self = Process.GetCurrentProcess();
            if (
                process.StartTime.ToUniversalTime().Ticks != time
                || process.SessionId != self.SessionId
                || !string.Equals(
                    process.MainModule?.FileName,
                    Environment.ProcessPath,
                    StringComparison.OrdinalIgnoreCase
                )
                || process.HasExited
            )
                return -5;
            using var caller = Caller(pid);
            var directory = Path.Combine(AppContext.BaseDirectory, "cli");
            WindowsIdentity.RunImpersonated(
                caller.AccessToken,
                () => WindowsPackage.Verify(directory, false)
            );
            if (args[0] == Maintain)
            {
                if (
                    admin.User != caller.User
                    || !WindowsIdentity.RunImpersonated(caller.AccessToken, () => RequiresElevation)
                )
                    return -WrongUser;
                return
                    await DesktopSession.QueryServiceAsync(default).ConfigureAwait(false)
                        is VelaService.Running
                            or VelaService.Stopped
                    ? 0
                    : -1060;
            }
            if (args[0] == Remove)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await WindowsServiceControl
                    .RemoveAsync(
                        directory,
                        servicePid > 0 ? servicePid : null,
                        timeout.Token,
                        caller
                    )
                    .ConfigureAwait(false);
                return 0;
            }
            if (
                await DesktopSession.QueryServiceAsync(default).ConfigureAwait(false)
                != VelaService.Missing
            )
                return -1073;
            return await WindowsServiceControl
                .InstallAsync(directory, caller)
                .ConfigureAwait(false);
        }
        catch (Win32Exception error)
        {
            return error.NativeErrorCode > 0 ? -error.NativeErrorCode : -1;
        }
        catch (Exception error) when (ServiceInstallation.IsExpected(error))
        {
            return -1;
        }
    }

    /// <summary>从已校验的调用窗口读取真实用户, 不信任传入的用户名.</summary>
    private static WindowsIdentity Caller(int pid)
    {
        using var process = OpenProcess(0x1000, 0, pid);
        if (process.IsInvalid || OpenProcessToken(process, 0xA, out var token) == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        using (token)
            return new WindowsIdentity(token.DangerousGetHandle());
    }

    /// <summary>仅向界面传回固定说明, 不回显系统凭据、路径、服务输出或内部异常.</summary>
    internal static string Explain(int error) =>
        error switch
        {
            1223 => "已取消安装。",
            5 => "管理员授权或程序目录权限不足。",
            1326 or 1069 or 1385 => "Windows 无法启动专用服务账号，请检查系统服务策略。",
            WrongUser => "请使用原窗口所属账号维护已有服务。",
            1072 or 1073 or 1078 => "服务已存在或正在删除，请刷新后核对。",
            Incomplete => "安装未完成，无法确认回退，请先检查系统服务状态。",
            _ => "安装未完成，请核对服务状态和目录权限。",
        };

    /// <summary>仅请求查询进程信息的权限.</summary>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint rights, int inherit, int pid);

    /// <summary>只读取及复制调用窗口的令牌.</summary>
    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial int OpenProcessToken(
        SafeProcessHandle process,
        uint rights,
        out SafeAccessTokenHandle token
    );

    /// <summary>查询令牌提升类型.</summary>
    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial int GetTokenInformation(
        SafeAccessTokenHandle token,
        int informationClass,
        out int value,
        int length,
        out int written
    );
}
