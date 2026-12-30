namespace Vela.Core;

/// <summary>只卸载指向当前 CLI 和私有配置的服务. 不执行安装脚本或借助 shell 提权.</summary>
internal static class ServiceRemoval
{
    /// <summary>由明确确认过的桌面开关调用. 服务管理器须独立核对注册信息和进程号.</summary>
    /// <param name="directory">当前窗口配套 CLI 的绝对目录.</param>
    /// <param name="pid">已确认的进程号, 服务已停止时为空.</param>
    /// <param name="token">卸载时限.</param>
    /// <returns>服务管理器已完成删除操作, 由调用方独立回读.</returns>
    internal static async Task UninstallAsync(string directory, int? pid, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(directory))
            throw new ArgumentException("无法确认 CLI 所在目录.", nameof(directory));
        if (OperatingSystem.IsWindows())
        {
            // 只在用户确认卸载以后请求系统授权. 维护窗口已有权限时直接使用原句柄流程.
            using var current = System.Security.Principal.WindowsIdentity.GetCurrent();
            if (
                new System.Security.Principal.WindowsPrincipal(current).IsInRole(
                    System.Security.Principal.WindowsBuiltInRole.Administrator
                )
            )
                await WindowsServiceControl
                    .RemoveAsync(directory, pid, token)
                    .ConfigureAwait(false);
            else
                await WindowsSetup.RemoveAsync(directory, pid, token).ConfigureAwait(false);
            return;
        }
        if (OperatingSystem.IsLinux())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrEmpty(config))
                config = Path.Combine(home, ".config");
            if (!Path.IsPathFullyQualified(home) || !Path.IsPathFullyQualified(config))
                throw new IOException("无法确认当前账号的用户单元目录.");
            await SystemdServiceRemoval
                .RemoveAsync(directory, home, config, pid, SystemdServiceRemoval.RunAsync, token)
                .ConfigureAwait(false);
            return;
        }
        throw new InvalidOperationException("当前平台不支持卸载服务.");
    }

    /// <summary>检查固定程序名及其同目录配置, 拒绝经链接指向其他安装的路径.</summary>
    /// <param name="directory">CLI 所在目录.</param>
    /// <returns>配套程序的绝对路径.</returns>
    internal static string CheckInstallation(string directory)
    {
        CheckDirectory(directory);
        var cli = Path.Combine(directory, OperatingSystem.IsWindows() ? "vela.exe" : "vela");
        var folder = Path.Combine(directory, "Config");
        var file = Path.Combine(folder, "vela.json");
        CheckFile(cli);
        PrivateFileStore.CheckConfig(folder, file);
        CheckFile(file);
        return cli;
    }

    /// <summary>逐级拒绝重解析点, 防止经上级目录链接操作其他位置的文件.</summary>
    /// <param name="path">预期目录.</param>
    internal static void CheckDirectory(string path)
    {
        for (var dir = new DirectoryInfo(path); dir is not null; dir = dir.Parent)
        {
            var attributes = File.GetAttributes(dir.FullName);
            if (
                (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                != FileAttributes.Directory
            )
                throw new IOException("无法确认服务目录归属.");
        }
    }

    /// <summary>禁止将目录或链接当作本安装的文件.</summary>
    /// <param name="path">预期文件.</param>
    internal static void CheckFile(string path)
    {
        if (
            (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint))
            != 0
        )
            throw new IOException("服务文件不能是目录或链接.");
    }
}
