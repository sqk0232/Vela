using System.Diagnostics;
using System.Globalization;

namespace Vela.Core;

/// <summary>只移除安装脚本创建的用户单元和默认目标链接. 保留命令链接、配置及账号 Linger 设置.</summary>
internal static class SystemdServiceRemoval
{
    private const string UnitName = "vela.service";

    /// <summary>在当前账号的管理器中确认单元来源和状态, 停止后重新检查再移除.</summary>
    /// <param name="directory">当前 CLI 的目录.</param>
    /// <param name="home">当前账号的主目录.</param>
    /// <param name="config">安装脚本使用的 XDG 配置目录.</param>
    /// <param name="pid">确认时的主进程号, 已停止时为空.</param>
    /// <param name="run">仅执行固定的用户单元命令.</param>
    /// <param name="token">卸载时限.</param>
    /// <returns>单元文件已移除且用户管理器重新加载完成.</returns>
    internal static async Task RemoveAsync(
        string directory,
        string home,
        string config,
        int? pid,
        Func<string, CancellationToken, Task<string>> run,
        CancellationToken token
    )
    {
        var units = Path.Combine(config, "systemd", "user");
        var unit = Path.Combine(units, UnitName);
        var wants = Path.Combine(units, "default.target.wants", UnitName);
        var bin = Path.Combine(home, ".local", "bin");
        var command = Path.Combine(bin, "vela");
        using var template =
            typeof(SystemdServiceRemoval).Assembly.GetManifestResourceStream(
                "Vela.Core.vela.service"
            ) ?? throw new IOException("无法读取服务模板.");
        var expected = new byte[template.Length];
        template.ReadExactly(expected);

        // 拒绝未重载的变更、覆盖配置、其他主进程以及来自其他路径的同名单元.
        var state = await run("show", token).ConfigureAwait(false);
        var failed = CheckManager(state, unit, pid);
        CheckFiles();
        if (pid.HasValue || failed)
        {
            token.ThrowIfCancellationRequested();
            await run("stop", token).ConfigureAwait(false);
            state = await run("show", token).ConfigureAwait(false);
            if (CheckManager(state, unit, null))
                throw new IOException("服务未正常停止, 保留用户单元.");
        }
        if (DaemonClient.IsActive())
            throw new IOException("后台仍在运行, 保留用户单元.");
        var enabled = CheckFiles();
        token.ThrowIfCancellationRequested();
        // systemctl disable 会连带清理手工创建的其他链接. 只迁出已验证的两项, 重载失败时无覆盖地还原.
        var suffix = "." + Path.GetRandomFileName();
        var saved = Path.Combine(units, suffix);
        var savedLink = Path.Combine(units, "default.target.wants", suffix);
        File.Move(unit, saved);
        var movedLink = false;
        try
        {
            CheckTemplate(saved, expected);
            if (enabled)
            {
                File.Move(wants, savedLink);
                movedLink = true;
                CheckLink(savedLink, unit);
            }
            await run("daemon-reload", token).ConfigureAwait(false);
        }
        catch
        {
            File.Move(saved, unit);
            if (movedLink)
                File.Move(savedLink, wants);
            throw;
        }
        ServiceRemoval.CheckDirectory(units);
        CheckTemplate(saved, expected);
        if (movedLink)
        {
            ServiceRemoval.CheckDirectory(Path.GetDirectoryName(savedLink)!);
            CheckLink(savedLink, unit);
            File.Delete(savedLink);
        }
        File.Delete(saved);
        if (HasEntry(unit) || HasEntry(wants))
            throw new IOException("服务文件发生变化, 请重新核对用户单元.");

        bool CheckFiles()
        {
            ServiceRemoval.CheckDirectory(units);
            ServiceRemoval.CheckDirectory(bin);
            var cli = ServiceRemoval.CheckInstallation(directory);
            if (new FileInfo(command).LinkTarget != cli)
                throw new InvalidOperationException("用户命令未指向当前安装.");
            CheckTemplate(unit, expected);
            var wantsDir = Path.GetDirectoryName(wants)!;
            if (!HasEntry(wantsDir))
                return false;
            ServiceRemoval.CheckDirectory(wantsDir);
            if (!HasEntry(wants))
                return false;
            CheckLink(wants, unit);
            return true;
        }
    }

    /// <summary>只将明确的缺失视为不存在, 权限不足或读取失败时中止卸载.</summary>
    /// <param name="path">待核对的路径.</param>
    /// <returns>是否存在文件、目录或链接.</returns>
    private static bool HasEntry(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (IOException error)
            when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    /// <summary>按固定属性核对单元, 停止时允许在清理前重置失败状态.</summary>
    /// <param name="output">用户管理器报告的原始属性.</param>
    /// <param name="unit">期望的单元绝对路径.</param>
    /// <param name="pid">期望的主进程号, 已停止时为空.</param>
    /// <returns>已停止的单元是否仍处于失败状态.</returns>
    internal static bool CheckManager(string output, string unit, int? pid)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var failed = lines.Contains("ActiveState=failed");
        if (
            lines.Length != 7
            || !lines.Contains("Id=" + UnitName)
            || !lines.Contains("LoadState=loaded")
            || !lines.Contains("FragmentPath=" + unit)
            || !lines.Contains("DropInPaths=")
            || !lines.Contains("NeedDaemonReload=no")
            || !lines.Contains("MainPID=" + (pid ?? 0).ToString(CultureInfo.InvariantCulture))
            || (
                pid.HasValue
                    ? !lines.Contains("ActiveState=active")
                    : !failed && !lines.Contains("ActiveState=inactive")
            )
        )
            throw new InvalidOperationException("用户单元或主进程与当前安装不一致.");
        return failed;
    }

    /// <summary>只允许直接指向该用户单元的默认目标链接, 拒绝普通文件、目录和间接链接.</summary>
    /// <param name="link">待核实的自启链接.</param>
    /// <param name="unit">已核实的单元路径.</param>
    private static void CheckLink(string link, string unit)
    {
        var target = new FileInfo(link).LinkTarget;
        if (target != unit && target != "../vela.service")
            throw new InvalidOperationException("自启链接不属于当前服务.");
    }

    /// <summary>比对构建时嵌入的原始模板, 不信任外部同名模板.</summary>
    /// <param name="unit">实际注册的单元文件.</param>
    /// <param name="expected">程序自带的原始字节.</param>
    private static void CheckTemplate(string unit, byte[] expected)
    {
        ServiceRemoval.CheckFile(unit);
        if (
            new FileInfo(unit).Length != expected.Length
            || !File.ReadAllBytes(unit).AsSpan().SequenceEqual(expected)
        )
            throw new InvalidOperationException("用户单元已被修改, 保留现有文件.");
    }

    /// <summary>在固定用户范围执行 systemctl, 不经 shell, 不请求提权, 超时只结束本次命令.</summary>
    /// <param name="command">查询、停止或重载.</param>
    /// <param name="token">操作时限.</param>
    /// <returns>标准输出, 非零退出码视为失败.</returns>
    internal static async Task<string> RunAsync(string command, CancellationToken token)
    {
        var start = new ProcessStartInfo("/usr/bin/systemctl")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "--user", "--no-ask-password", command },
        };
        if (command is "show" or "stop")
            start.ArgumentList.Add(UnitName);
        else if (command != "daemon-reload")
            throw new ArgumentException("不支持的服务命令.", nameof(command));
        if (command == "show")
        {
            start.ArgumentList.Add("--all");
            start.ArgumentList.Add(
                "--property=Id,LoadState,ActiveState,FragmentPath,DropInPaths,NeedDaemonReload,MainPID"
            );
        }
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("无法启动 systemctl.");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(token);
            var errors = process.StandardError.ReadToEndAsync(token);
            await Task.WhenAll(output, errors, process.WaitForExitAsync(token))
                .ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new IOException(
                    $"systemctl --user {command} 失败, 退出码 {process.ExitCode}."
                );
            return await output.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill();
            throw;
        }
    }
}
