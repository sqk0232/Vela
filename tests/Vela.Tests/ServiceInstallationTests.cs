using System.Security.Principal;
using Vela.Core;
using Xunit;

namespace Vela.Tests;

public sealed partial class LifecycleTests
{
    /// <summary>确认后只移交本窗口后台或已释放的同目录驻留. 不更改配置, 不操作真实系统服务.</summary>
    /// <param name="mode">窗口拥有、带托盘驻留或已解除绑定的驻留.</param>
    /// <returns>原实例已正常释放且只执行一次模拟注册.</returns>
    [Theory]
    [InlineData("desktop")]
    [InlineData("resident-linked")]
    [InlineData("resident")]
    public async Task InstallationHandsOffOnlyConfirmedOwner(string mode)
    {
        var directory = AppContext.BaseDirectory;
        Assert.False(DaemonClient.IsActive());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var token = timeout.Token;
        Task<DesktopSession> Open() =>
            DesktopSession.OpenAsync(directory, _ => Task.FromResult<bool?>(false), token);
        await using var owner = await Open();
        var current = await DaemonClient.GetStatusAsync(directory, token);
        if (mode != "desktop")
            current = await owner.SetResidentAsync(directory, current, true, token);
        await using var borrowed = await Open();
        if (mode == "resident")
        {
            await owner.DisposeAsync();
            do
            {
                await Task.Delay(30, token);
                current = await DaemonClient.GetStatusAsync(directory, token);
            } while (current.Mode == "resident-linked");
        }
        Assert.Equal(mode, current.Mode);
        var session = mode == "resident" ? borrowed : owner;
        var expected = DesktopSwitch.Inspect(VelaService.Missing, current, session, directory);
        Assert.True(expected.CanInstall);
        if (mode != "resident")
            Assert.False(
                DesktopSwitch.Inspect(VelaService.Missing, current, borrowed, directory).CanInstall
            );
        var file = Path.Combine(directory, "Config", "vela.json");
        var original = File.ReadAllBytes(file);
        var registered = false;
        var service = current with
        {
            Mode = OperatingSystem.IsWindows() ? "windows" : "systemd",
            Pid = 12345,
        };
        var calls = 0;
        var result = await ServiceInstallation.InstallAsync(
            expected,
            directory,
            session,
            async ct =>
                registered
                    ? (VelaService.Running, service)
                    : (VelaService.Missing, await DaemonClient.GetStatusAsync(directory, ct)),
            () => { },
            ct =>
            {
                Assert.False(DaemonClient.IsActive());
                Assert.False(session.OwnsProcess);
                calls++;
                registered = true;
                return Task.FromResult(service.Pid!.Value);
            },
            token
        );
        Assert.Equal(1, calls);
        Assert.True(result.Switch.IsService);
        Assert.Equal(service, result.Status);
        Assert.Equal(original, File.ReadAllBytes(file));
    }

    /// <summary>取消和权限失败均恢复被本次安装中断的临时实例, 不触碰配置.</summary>
    /// <param name="cancel">模拟取消或拒绝.</param>
    /// <returns>恢复后的进程仍由原会话独占.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InstallationFailureRestoresOnlyReleasedSession(bool cancel)
    {
        var dir = AppContext.BaseDirectory;
        Assert.False(DaemonClient.IsActive());
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var session = await DesktopSession.OpenAsync(
            dir,
            _ => Task.FromResult<bool?>(false),
            limit.Token
        );
        var before = await DaemonClient.GetStatusAsync(dir, limit.Token);
        var expected = DesktopSwitch.Inspect(VelaService.Missing, before, session, dir);
        var file = Path.Combine(dir, "Config", "vela.json");
        var original = File.ReadAllBytes(file);
        var error = await Assert.ThrowsAsync<InstallationException>(() =>
            ServiceInstallation.InstallAsync(
                expected,
                dir,
                session,
                async ct => (VelaService.Missing, await DaemonClient.GetStatusAsync(dir, ct)),
                () => { },
                ct =>
                    cancel
                        ? throw new System.ComponentModel.Win32Exception(1223)
                        : throw new UnauthorizedAccessException(),
                limit.Token
            )
        );
        Assert.Contains(cancel ? "已取消" : "权限不足", error.Message);
        Assert.Contains("已恢复临时后台", error.Message);
        var after = await DaemonClient.GetStatusAsync(dir, limit.Token);
        Assert.NotEqual(before.Pid, after.Pid);
        Assert.True(session.CanManage(dir, after));
        Assert.Equal(original, File.ReadAllBytes(file));
    }

    /// <summary>服务已存在、权限未知、手动后台或外来目录均不可安装.</summary>
    [Fact]
    public async Task InstallationRejectsCompetingServiceOrProcess()
    {
        var dir = AppContext.BaseDirectory;
        var idle = new DaemonStatus(false);
        var expected = DesktopSwitch.Inspect(VelaService.Missing, idle, null, dir);
        Assert.True(expected.CanInstall);
        var manual = new DaemonStatus(
            true,
            11,
            DateTimeOffset.UtcNow,
            Mode: "manual",
            CliDirectory: dir
        );
        var attempts = 0;
        foreach (var state in Enum.GetValues<VelaService>())
        {
            var status = state == VelaService.Missing ? manual : idle;
            Assert.False(DesktopSwitch.Inspect(state, status, null, dir).CanInstall);
            await Assert.ThrowsAsync<InstallationException>(() =>
                ServiceInstallation.InstallAsync(
                    expected,
                    dir,
                    null,
                    _ => Task.FromResult((state, status)),
                    () => { },
                    _ => Task.FromResult(++attempts),
                    default
                )
            );
        }
        Assert.Equal(0, attempts);
    }

    /// <summary>命令已返回但管理器、路径、模式或进程号不匹配时绝不报成功.</summary>
    [Theory]
    [InlineData("pid")]
    [InlineData("service")]
    [InlineData("path")]
    [InlineData("manual")]
    public async Task InstallationRejectsUnverifiedReadback(string mismatch)
    {
        var dir = AppContext.BaseDirectory;
        var idle = new DaemonStatus(false);
        var expected = DesktopSwitch.Inspect(VelaService.Missing, idle, null, dir);
        var service = new DaemonStatus(
            true,
            11,
            DateTimeOffset.UtcNow,
            Mode: mismatch == "manual" ? "manual"
                : OperatingSystem.IsWindows() ? "windows"
                : "systemd",
            CliDirectory: mismatch == "path" ? Path.Combine(dir, "other") : dir
        );
        var reads = 0;
        await Assert.ThrowsAsync<InstallationException>(() =>
            ServiceInstallation.InstallAsync(
                expected,
                dir,
                null,
                _ =>
                    Task.FromResult(
                        ++reads == 1
                            ? (VelaService.Missing, idle)
                            : (
                                mismatch == "service" ? VelaService.Stopped : VelaService.Running,
                                service
                            )
                    ),
                () => { },
                _ => Task.FromResult(mismatch == "pid" ? 12 : 11),
                default
            )
        );
        Assert.Equal(2, reads);
    }

    /// <summary>非授权调用被拒绝, 登录失败不提示用户输入密码或更改账号权限.</summary>
    [Fact]
    public async Task WindowsInstallationRejectsSubstitutionAndDoesNotCollectCredentials()
    {
        if (!OperatingSystem.IsWindows())
            return;
        foreach (var code in new[] { 1069, 1326, 1385 })
        {
            Assert.DoesNotContain("密码", WindowsSetup.Explain(code));
            Assert.DoesNotContain("作为服务登录", WindowsSetup.Explain(code));
        }
        Assert.Contains("取消", WindowsSetup.Explain(1223));
        Assert.Contains("回退", WindowsSetup.Explain(WindowsSetup.Incomplete));
        Assert.Equal(
            -5,
            await WindowsSetup.RunAsync([WindowsSetup.Install, "not-a-pid", "1", "0"])
        );
        Assert.Equal(
            -5,
            await WindowsSetup.RunAsync([WindowsSetup.Install, "1", "1", "0", "arbitrary"])
        );
        using var caller = WindowsIdentity.GetCurrent();
        Assert.NotNull(caller.User);
    }
}
