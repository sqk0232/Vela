using System.Diagnostics;
using System.Globalization;

namespace Vela.Core;

/// <summary>复用同包安装脚本. 只请求当前 Linux 用户单元, 不修改 Linger.</summary>
internal static class SystemdInstallation
{
    /// <summary>固定使用 cli 内的脚本和模板, 拒绝链接及其他版本.</summary>
    /// <param name="directory">配套 CLI 目录.</param>
    internal static void CheckPackage(string directory)
    {
        ServiceRemoval.CheckInstallation(directory);
        foreach (var name in new[] { "install.sh", "vela.service" })
        {
            var file = Path.Combine(directory, name);
            ServiceRemoval.CheckFile(file);
            using var source =
                typeof(SystemdInstallation).Assembly.GetManifestResourceStream("Vela.Core." + name)
                ?? throw new IOException("缺少内置安装文件.");
            var template = new byte[source.Length];
            source.ReadExactly(template);
            if (
                new FileInfo(file).Length != template.Length
                || !File.ReadAllBytes(file).AsSpan().SequenceEqual(template)
            )
                throw new InstallationException("安装脚本或服务模板与当前程序不匹配。");
        }
    }

    /// <summary>让安装脚本完整执行自身的核验和回退, 完成后再独立核对单元路径和主进程.</summary>
    /// <param name="directory">当前 CLI 绝对目录.</param>
    /// <param name="token">提交前取消.</param>
    /// <returns>已核实的单元主进程号.</returns>
    internal static async Task<int> InstallAsync(string directory, CancellationToken token)
    {
        CheckPackage(directory);
        var start = new ProcessStartInfo("/bin/sh")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            ArgumentList = { "./install.sh", "--service" },
        };
        start.Environment.Remove("ENV");
        start.Environment.Remove("BASH_ENV");
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("无法启动安装脚本.");
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(), output, errors)
                .WaitAsync(TimeSpan.FromSeconds(90))
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            throw new InstallationException("系统服务安装超时，请检查 systemd 单元及后台状态。");
        }
        if (process.ExitCode != 0)
            throw new InstallationException(
                (await errors.ConfigureAwait(false)).Contains(
                    "Linger=yes",
                    StringComparison.Ordinal
                )
                    ? "开机自启需要当前账号启用 Linger，请联系管理员核对账号策略。"
                    : "安装未完成，请检查 systemd 用户会话、同名命令和服务状态。"
            );
        var state = await SystemdServiceRemoval.RunAsync("show", token).ConfigureAwait(false);
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrEmpty(config))
            config = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".config"
            );
        var pidLine = state
            .Split('\n')
            .FirstOrDefault(line => line.StartsWith("MainPID=", StringComparison.Ordinal));
        if (
            pidLine is null
            || !int.TryParse(
                pidLine.AsSpan(8),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var pid
            )
            || pid <= 0
        )
            throw new InstallationException("无法确认 systemd 服务主进程。");
        var unit = Path.Combine(config, "systemd", "user", "vela.service");
        SystemdServiceRemoval.CheckManager(state, unit, pid);
        return pid;
    }
}
