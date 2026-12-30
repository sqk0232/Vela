using Vela.Core;
using Xunit;

namespace Vela.Tests;

/// <summary>隔离服务管理器和管道, 所有卸载操作均为模拟或限定到测试临时目录.</summary>
public sealed partial class LifecycleTests
{
    /// <summary>已停止和正在运行的服务都能明确关闭, 删除后没有会话也能确认关闭.</summary>
    /// <param name="running">原服务是否运行.</param>
    /// <returns>核实管理器操作和最终回读.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServiceRemovalVerifiesMissingWithoutOpeningSession(bool running)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "Vela test", "cli");
        var service = running ? VelaService.Running : VelaService.Stopped;
        var status = running
            ? new DaemonStatus(
                true,
                42,
                DateTimeOffset.UtcNow,
                Mode: OperatingSystem.IsWindows() ? "windows" : "systemd",
                CliDirectory: directory
            )
            : new DaemonStatus(false);
        var control = DesktopSwitch.Inspect(service, status, null, directory);
        var reads = 0;
        var result = await control.ChangeAsync(
            directory,
            null,
            _ =>
                Task.FromResult(
                    ++reads == 1
                        ? (service, status)
                        : (VelaService.Missing, new DaemonStatus(false))
                ),
            (path, pid, _) =>
            {
                Assert.Equal(directory, path);
                Assert.Equal(status.Pid, pid);
                Assert.Equal(1, reads);
                return Task.CompletedTask;
            },
            default
        );
        Assert.Equal(2, reads);
        Assert.Equal(VelaService.Missing, result.Switch.Service);
        Assert.False(result.Switch.Enabled);
        Assert.False(result.Switch.CanChange);
        Assert.False(result.Status.Running);
    }

    /// <summary>未确认已删除或仍有后台时均拒绝报成功.</summary>
    /// <param name="after">操作后管理器结果.</param>
    /// <param name="running">操作后管道是否仍有响应.</param>
    /// <returns>确认必须再次查询且不能回退为操作普通进程.</returns>
    [Theory]
    [InlineData(VelaService.Stopped, false)]
    [InlineData(VelaService.Unknown, false)]
    [InlineData(VelaService.Missing, true)]
    [InlineData(VelaService.Running, true)]
    public async Task ServiceRemovalRejectsIncompleteReadback(VelaService after, bool running)
    {
        var path = AppContext.BaseDirectory;
        var control = DesktopSwitch.Inspect(VelaService.Stopped, new(false), null, path);
        var calls = 0;
        await Assert.ThrowsAsync<IOException>(() =>
            control.ChangeAsync(
                path,
                null,
                _ =>
                    Task.FromResult(
                        calls == 0
                            ? (VelaService.Stopped, new DaemonStatus(false))
                            : (after, new DaemonStatus(running))
                    ),
                (_, _, _) =>
                {
                    calls++;
                    return Task.CompletedTask;
                },
                default
            )
        );
        Assert.Equal(1, calls);
    }

    /// <summary>实例变化时不调用卸载, 权限不足时回读并保留失败结果.</summary>
    /// <returns>无误删, 无自动重试.</returns>
    [Fact]
    public async Task ServiceRemovalRejectsStaleClicksAndDeniedAccess()
    {
        var path = AppContext.BaseDirectory;
        var status = new DaemonStatus(
            true,
            42,
            DateTimeOffset.UtcNow,
            Mode: OperatingSystem.IsWindows() ? "windows" : "systemd",
            CliDirectory: path
        );
        var control = DesktopSwitch.Inspect(VelaService.Running, status, null, path);
        var calls = 0;
        var reads = 0;
        Task Deny(string _, int? pid, CancellationToken token)
        {
            calls++;
            throw new UnauthorizedAccessException();
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            control.ChangeAsync(
                path,
                null,
                _ =>
                    Task.FromResult(
                        (
                            VelaService.Running,
                            status with
                            {
                                StartedAtUtc = status.StartedAtUtc!.Value.AddTicks(1),
                            }
                        )
                    ),
                Deny,
                default
            )
        );
        Assert.Equal(0, calls);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            control.ChangeAsync(
                path,
                null,
                _ =>
                    Task.FromResult(
                        ++reads == 1
                            ? (VelaService.Running, status)
                            : (VelaService.Stopped, new DaemonStatus(false))
                    ),
                Deny,
                default
            )
        );
        Assert.Equal(1, calls);
        Assert.Equal(2, reads);
    }

    /// <summary>使用静态注册样例核实 Windows 完整命令行和账号, 不访问真实 SCM.</summary>
    [Fact]
    public void ServiceRemovalWindowsRequiresExactRegistration()
    {
        if (!OperatingSystem.IsWindows())
            return;
        const string cli = @"D:\测试 目录\cli\vela.exe";
        var command = $"\"{cli}\" service";
        var current = Environment.MachineName + @"\user";
        Assert.True(WindowsServiceControl.MatchesInstallation(cli, command, @".\user", current));
        Assert.False(WindowsServiceControl.MatchesInstallation(cli, command, @".\other", current));
        Assert.False(
            WindowsServiceControl.MatchesInstallation(
                cli,
                command.Replace("测试", "其他"),
                current,
                current
            )
        );
        Assert.False(
            WindowsServiceControl.MatchesInstallation(
                cli,
                command + " --config other",
                current,
                current
            )
        );
        Assert.False(
            WindowsServiceControl.MatchesInstallation(cli, cli + " service", current, current)
        );
    }

    /// <summary>只接受用户管理器当前加载的无覆盖、同路径、同主进程单元.</summary>
    [Fact]
    public void ServiceRemovalSystemdRequiresMatchingCurrentUnit()
    {
        const string unit = "/home/test user/.config/systemd/user/vela.service";
        var original = Show(unit, 42);
        Assert.False(SystemdServiceRemoval.CheckManager(original, unit, 42));
        foreach (
            var changed in new[]
            {
                original.Replace("test user", "other"),
                original.Replace("MainPID=42", "MainPID=99"),
                original.Replace("DropInPaths=", "DropInPaths=/override.conf"),
                original.Replace("NeedDaemonReload=no", "NeedDaemonReload=yes"),
                original.Replace("Id=vela", "Id=alias"),
                original.Replace("ActiveState=active", "ActiveState=activating"),
            }
        )
            Assert.Throws<InvalidOperationException>(() =>
                SystemdServiceRemoval.CheckManager(changed, unit, 42)
            );
    }

    /// <summary>构造模拟的 systemctl 用户单元属性.</summary>
    /// <param name="unit">临时单元路径.</param>
    /// <param name="pid">模拟的主进程号.</param>
    /// <returns>仅包含卸载所需属性的文本.</returns>
    private static string Show(string unit, int? pid) =>
        $"""
            Id=vela.service
            LoadState=loaded
            ActiveState={(pid.HasValue ? "active" : "inactive")}
            FragmentPath={unit}
            MainPID={pid ?? 0}
            DropInPaths=
            NeedDaemonReload=no
            """;

    /// <summary>在 Linux 临时目录使用真实文件及链接和模拟管理器, 验证重载失败恢复、重试、停止及文件保护.</summary>
    /// <param name="running">是否从运行状态开始.</param>
    /// <returns>已核对服务之外的文件均保留.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServiceRemovalLinuxPreservesFilesAndSupportsRetry(bool running)
    {
        if (!OperatingSystem.IsLinux())
            return;
        var temp = Directory.CreateTempSubdirectory("vela service ");
        try
        {
            var home = temp.FullName;
            var config = Path.Combine(home, "custom config");
            var units = Directory.CreateDirectory(Path.Combine(config, "systemd", "user")).FullName;
            var unit = Path.Combine(units, "vela.service");
            var wants = Path.Combine(
                Directory.CreateDirectory(Path.Combine(units, "default.target.wants")).FullName,
                "vela.service"
            );
            var bin = Directory.CreateDirectory(Path.Combine(home, ".local", "bin")).FullName;
            var command = Path.Combine(bin, "vela");
            var directory = Directory
                .CreateDirectory(Path.Combine(home, "桌面 包", "cli"))
                .FullName;
            var cli = Path.Combine(directory, "vela");
            var policy = Path.Combine(directory, "Config", "vela.json");
            PrivateFileStore.Write(policy, false, stream => stream.Write("{}"u8));
            File.WriteAllText(cli, "test");
            File.CreateSymbolicLink(command, cli);
            using var source = typeof(DesktopSwitch).Assembly.GetManifestResourceStream(
                "Vela.Core.vela.service"
            )!;
            using (var output = File.Create(unit))
                await source.CopyToAsync(output);
            var template = File.ReadAllBytes(unit);
            var calls = new List<string>();
            int? pid = running ? 42 : null;
            var failReload = true;

            Task<string> Run(string action, CancellationToken token)
            {
                calls.Add(action);
                if (action == "show")
                    return Task.FromResult(Show(unit, pid));
                if (action == "stop")
                    pid = null;
                else
                {
                    Assert.Equal("daemon-reload", action);
                    Assert.False(Path.Exists(wants));
                    Assert.False(Path.Exists(unit));
                    if (failReload)
                        throw new IOException("模拟重载失败");
                }
                return Task.FromResult("");
            }
            Task Remove() =>
                SystemdServiceRemoval.RemoveAsync(directory, home, config, pid, Run, default);

            File.CreateSymbolicLink(wants, cli);
            await Assert.ThrowsAsync<InvalidOperationException>(Remove);
            Assert.Equal(cli, new FileInfo(wants).LinkTarget);
            File.Delete(wants);
            var target = running ? "../vela.service" : unit;
            File.CreateSymbolicLink(wants, target);
            File.WriteAllText(unit, "other unit");
            await Assert.ThrowsAsync<InvalidOperationException>(Remove);
            Assert.Equal("other unit", File.ReadAllText(unit));
            File.Delete(unit);
            File.CreateSymbolicLink(unit, cli);
            await Assert.ThrowsAsync<IOException>(Remove);
            Assert.Equal(cli, new FileInfo(unit).LinkTarget);
            File.Delete(unit);
            File.WriteAllBytes(unit, template);
            File.Delete(command);
            File.CreateSymbolicLink(command, "/other/vela");
            await Assert.ThrowsAsync<InvalidOperationException>(Remove);
            Assert.Equal("/other/vela", new FileInfo(command).LinkTarget);
            File.Delete(command);
            File.CreateSymbolicLink(command, cli);
            Assert.All(calls, action => Assert.Equal("show", action));
            calls.Clear();

            await Assert.ThrowsAsync<IOException>(Remove);
            Assert.Equal(template, File.ReadAllBytes(unit));
            Assert.Equal(target, new FileInfo(wants).LinkTarget);
            Assert.Equal(
                running ? ["show", "stop", "show", "daemon-reload"] : ["show", "daemon-reload"],
                calls
            );
            failReload = false;
            calls.Clear();
            await Remove();
            Assert.Equal(["show", "daemon-reload"], calls);
            Assert.False(Path.Exists(unit));
            Assert.False(Path.Exists(wants));
            Assert.Equal(cli, new FileInfo(command).LinkTarget);
            Assert.Equal("test", File.ReadAllText(cli));
            Assert.Equal("{}", File.ReadAllText(policy));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
