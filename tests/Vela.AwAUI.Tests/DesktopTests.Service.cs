using Vela.AwAUI.ViewModels;
using Vela.Core;
using Xunit;

namespace Vela.AwAUI.Tests;

public sealed partial class DesktopTests
{
    /// <summary>模拟服务接管并移除. 只在隔离测试目录中按正常管道启动, 回读原网络并由第二个窗口复用.</summary>
    /// <returns>临时窗口后台、目录和管道已释放.</returns>
    [LiveBackendFact]
    public Task ServiceRemovalReopensOneWindowBackend() =>
        WithTestCliAsync(
            async (directory, lifetime) =>
            {
                var token = lifetime.Token;
                await using var owner = new MainViewModel(directory);
                await using var second = new MainViewModel(directory);
                await using var maintenance = new MainViewModel(directory, maintenance: true);
                Assert.Null(await maintenance.EnsureWindowSessionAsync(VelaService.Missing, token));
                var previous = await owner.EnsureWindowSessionAsync(VelaService.Missing, token);
                Assert.True(previous!.OwnsProcess);
                var initial = await DaemonClient.GetStatusAsync(directory, token);
                await DaemonClient.SetNetworkAsync(
                    directory,
                    "isolated".AsMemory(),
                    Guid.NewGuid().ToString("N").AsMemory(),
                    initial.NetworkRevision,
                    token
                );
                await previous.DisposeAsync();
                var service = new DesktopSwitch(
                    VelaService.Running,
                    true,
                    true,
                    88,
                    DateTimeOffset.UnixEpoch
                );
                owner.ApplyBackground(service);
                second.ApplyBackground(service);
                foreach (
                    var state in new[]
                    {
                        VelaService.Unknown,
                        VelaService.Stopped,
                        VelaService.Unavailable,
                        VelaService.Running,
                        VelaService.Missing,
                    }
                )
                    Assert.Null(await owner.EnsureWindowSessionAsync(state, token));
                Assert.False((await DaemonClient.GetStatusAsync(directory, token)).Running);
                var missing = new DesktopSwitch(VelaService.Missing, false, false, null, null);
                owner.ApplyBackground(missing, removed: true);
                second.ApplyBackground(missing);
                var resumed = await owner.EnsureWindowSessionAsync(VelaService.Missing, token);
                Assert.NotSame(previous, resumed);
                Assert.True(resumed!.OwnsProcess);
                var live = await DaemonClient.GetStatusAsync(directory, token);
                Assert.True(live.NetworkConfigured);
                Assert.Equal("desktop", live.Mode);
                var borrowed = await second.EnsureWindowSessionAsync(VelaService.Missing, token);
                Assert.False(borrowed!.OwnsProcess);
                Assert.Equal(live.Pid, (await DaemonClient.GetStatusAsync(directory, token)).Pid);
                owner.StopForTrayExit();
                second.StopForTrayExit();
                await resumed.DisposeAsync();
                Assert.Null(await owner.EnsureWindowSessionAsync(VelaService.Missing, token));
                Assert.Null(await second.EnsureWindowSessionAsync(VelaService.Missing, token));
                Assert.False((await DaemonClient.GetStatusAsync(directory, token)).Running);
            }
        );

    /// <summary>多个窗口同时监听同一退出通知, 其他目录不受影响, 再次打开不继承退出请求.</summary>
    /// <returns>模拟窗口和 IPC 句柄均已释放.</returns>
    [Fact]
    public async Task TrayExitIsScopedAndDoesNotSurviveReopen()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var directory = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var other = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var independent = new Vela.Cli.WindowsTray.ExitListener(
            directory + "-other",
            () => other.TrySetResult()
        );
        for (int round = 0; round < 2; round++)
        {
            var a = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var b = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var first = new Vela.Cli.WindowsTray.ExitListener(
                directory,
                () => a.TrySetResult()
            );
            using var second = new Vela.Cli.WindowsTray.ExitListener(
                directory,
                () => b.TrySetResult()
            );
            await Task.Delay(50);
            Assert.False(a.Task.IsCompleted || b.Task.IsCompleted);
            Vela.Cli.WindowsTray.SignalDesktop(
                directory + Path.DirectorySeparatorChar,
                Environment.ProcessId
            );
            await Task.WhenAll(a.Task, b.Task).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(other.Task.IsCompleted);
        }
    }

    /// <summary>已显示和已隐藏的窗口都响应显式退出, 后续恢复通知不再生效.</summary>
    /// <param name="hidden">是否先隐藏窗口.</param>
    /// <returns>无头窗口及托盘已释放.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExitNotificationClosesWindow(bool hidden)
    {
        await using var model = new MainViewModel();
        var service = new DesktopSwitch(
            VelaService.Running,
            true,
            false,
            44,
            DateTimeOffset.UnixEpoch
        );
        model.ApplyBackground(service);
        WithForm(
            model,
            (_, host, platform) =>
            {
                var window = global::AwAUI.UI.Application.Current!.WindowManager!.MainWindow!;
                Action? restore = null;
                using var tray = new ServiceTray(
                    window,
                    model,
                    () => { },
                    (ready, open, _, _) =>
                    {
                        ready();
                        restore = open;
                        return new CancellationTokenSource();
                    }
                );
                if (hidden)
                    Assert.False(host.Window.Events!.OnCloseRequested());
                Assert.Equal(!hidden, window.IsVisible);
                tray.ExitWindow();
                platform.RunFrame();
                restore!();
                Assert.True(window.IsClosed);
                Assert.Equal(service, model.Background);
            }
        );
    }

    /// <summary>真实离屏点击安装和取消. 拒绝或安装成功由模拟管理器返回, 不调用系统授权.</summary>
    /// <param name="outcome">模拟安装返回结果.</param>
    [Theory]
    [InlineData("success")]
    [InlineData("denied")]
    [InlineData("cancel")]
    public async Task ServiceInstallButtonUsesOnlyPlatformRequiredConfirmation(string outcome)
    {
        var status = EmptyStatus() with { Mode = "resident-linked" };
        var expected = new DesktopSwitch(
            VelaService.Missing,
            true,
            true,
            status.Pid,
            status.StartedAtUtc
        );
        var service = status with
        {
            Mode = OperatingSystem.IsWindows() ? "windows" : "systemd",
            Pid = 88,
        };
        var attached = DesktopSwitch.Inspect(
            VelaService.Running,
            service,
            null,
            AppContext.BaseDirectory
        );
        var calls = 0;
        await using var model = new MainViewModel
        {
            InstallOperation = (target, ct) =>
            {
                Assert.Equal(expected, target);
                calls++;
                return outcome switch
                {
                    "denied" => throw new UnauthorizedAccessException(),
                    "cancel" => throw new OperationCanceledException(),
                    _ => Task.FromResult((attached, service)),
                };
            },
        };
        model.ApplyStatus(status, model.Generation);
        model.ApplyBackground(expected);
        WithForm(
            model,
            (ui, host, platform) =>
            {
                ui.Click("nav-4");
                Assert.Contains("开机自动启动", ui.Content);
                Assert.False(ui.Find("install-service").IsDisabled);
                ui.Click("install-service");
                if (OperatingSystem.IsWindows())
                {
                    Assert.DoesNotContain("确认安装服务", ui.Content);
                    Assert.DoesNotContain("保护目录并安装", ui.Content);
                    Assert.DoesNotContain("Windows 密码", ui.Content);
                    Assert.DoesNotContain("作为服务登录", ui.Content);
                }
                else
                {
                    Assert.Contains("确认安装服务", ui.Content);
                    Assert.Contains("保留所有配置", ui.Content);
                    Assert.Equal(0, calls);
                    ui.Click("cancel-install");
                    Assert.False(model.ConfirmInstall);
                    Assert.Equal(0, calls);
                    ui.Click("install-service");
                    ui.Click("nav-0");
                    ui.Click("nav-4");
                    Assert.False(model.ConfirmInstall);
                    ui.Click("install-service");
                    ui.Click("confirm-install");
                }
                platform.RunFrame();
                host.RunFrame();
                Assert.Equal(1, calls);
                Assert.False(model.Switching);
                if (outcome == "success")
                {
                    Assert.Contains("已安装 · 运行中", ui.Content);
                    Assert.Contains("已安装并启动", ui.Content);
                    Assert.Throws<InvalidOperationException>(() => ui.Find("install-service"));
                    ui.Click("background-switch");
                    Assert.True(model.ConfirmStop);
                    ui.Click("cancel-stop");
                    Assert.False(model.ConfirmStop);
                }
                else
                    Assert.Contains(outcome == "cancel" ? "已取消" : "权限不足", ui.Content);
            }
        );
    }

    /// <summary>外来进程及未知状态不可安装, 过期确认无法用于新的进程.</summary>
    [Fact]
    public async Task ServiceButtonBlocksOtherOwnersAndDiscardsStaleConfirmation()
    {
        await using var model = new MainViewModel
        {
            InstallOperation = (_, _) => throw new Xunit.Sdk.XunitException("不应调用安装器"),
        };
        var status = EmptyStatus() with { Mode = "manual" };
        model.ApplyStatus(status, model.Generation);
        var manual = DesktopSwitch.Inspect(
            VelaService.Missing,
            status,
            null,
            AppContext.BaseDirectory
        );
        model.ApplyBackground(manual);
        WithForm(
            model,
            (ui, host, _) =>
            {
                ui.Click("nav-4");
                Assert.True(ui.Find("install-service").IsDisabled);
                ui.Click("install-service");
                Assert.False(model.ConfirmInstall);
                var idle = DesktopSwitch.Inspect(
                    VelaService.Missing,
                    new(false),
                    null,
                    AppContext.BaseDirectory
                );
                model.ApplyStatus(new(false), model.Generation);
                model.ApplyBackground(idle);
                ui.Click("labels");
                if (!OperatingSystem.IsWindows())
                {
                    ui.Click("install-service");
                    Assert.True(model.ConfirmInstall);
                }
                model.ApplyBackground(new(VelaService.Unknown, null, false, null, null));
                model.InstallService(idle, false, host.Root.Host!.Dispatcher!, () => { });
                Assert.False(model.ConfirmInstall);
                Assert.False(model.Switching);
                ui.Click("labels");
                Assert.DoesNotContain("确认安装服务", ui.Content);
                Assert.Throws<InvalidOperationException>(() => ui.Find("install-service"));
            }
        );
    }
}
