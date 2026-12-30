using System.Diagnostics;
using Vela.Core;
using Xunit;

namespace Vela.Tests;

/// <summary>与已有进程级用例共用串行测试组. 服务状态为模拟值, 不启停系统服务.</summary>
public sealed partial class LifecycleTests
{
    /// <summary>测试目录没有配套桌面图标入口. 默认托盘请求应退回窗口联动, 复用窗口不得改变它.</summary>
    /// <returns>两个会话都已释放, 后台正常退出.</returns>
    [Fact]
    public async Task TrayWithoutPairedDesktopFallsBackToWindowOwnership()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var directory = AppContext.BaseDirectory;
        Assert.False(DaemonClient.IsActive());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        await using var owner = await DesktopSession.OpenAsync(
            directory,
            _ => Task.FromResult<bool?>(false),
            token,
            requestTray: true
        );
        var status = await DaemonClient.GetStatusAsync(directory, token);
        Assert.True(owner.OwnsProcess);
        Assert.Equal("desktop", status.Mode);
        using var process = Process.GetProcessById(status.Pid!.Value);
        await using (var borrower = await DesktopSession.OpenWindowAsync(directory, token))
        {
            Assert.False(borrower.OwnsProcess);
        }
        Assert.Equal(status.Pid, (await DaemonClient.GetStatusAsync(directory, token)).Pid);
        await owner.DisposeAsync();
        Assert.True(process.HasExited);
        Assert.False(DaemonClient.IsActive());
    }

    /// <summary>窗口释放后原进程继续运行, 错误目录、并发重连和过期实例无法取得所有权.</summary>
    /// <returns>已退出临时后台并核对原配置.</returns>
    [Fact]
    public async Task ResidentReattachesWithoutRestartOrConfigChanges()
    {
        var directory = AppContext.BaseDirectory;
        Assert.False(DaemonClient.IsActive());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var token = timeout.Token;
        Task<DesktopSession> Open() =>
            DesktopSession.OpenAsync(directory, _ => Task.FromResult<bool?>(false), token);
        var file = Path.Combine(directory, "Config", "vela.json");
        await using var first = await Open();
        Assert.True(first.OwnsProcess);
        var original = await DaemonClient.GetStatusAsync(directory, token);
        var bytes = await File.ReadAllBytesAsync(file, token);
        using var process = Process.GetProcessById(original.Pid!.Value);
        Assert.True(first.CanManage(directory, original));
        try
        {
            await using (var borrower = await Open())
            {
                Assert.False(borrower.CanManage(directory, original));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    borrower.SetResidentAsync(directory, original, true, token)
                );
                var linked = await first.SetResidentAsync(directory, original, true, token);
                Assert.Equal("resident-linked", linked.Mode);
                Assert.False(borrower.CanManage(directory, linked));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    DaemonClient.RequestAsync(directory, "Q", token)
                );
                var temporary = await first.SetResidentAsync(directory, linked, false, token);
                Assert.Equal("desktop", temporary.Mode);
                await first.SetResidentAsync(directory, temporary, true, token);
            }
            await first.DisposeAsync();
            DaemonStatus free;
            do
            {
                await Task.Delay(25, token);
                free = await DaemonClient.GetStatusAsync(directory, token);
            } while (free.Mode == "resident-linked");
            Assert.Equal("resident", free.Mode);
            Assert.Equal(original.Pid, free.Pid);
            await using var second = await Open();
            await using var competing = await Open();
            Assert.False(second.CanManage(Path.Combine(directory, "other"), free));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                competing.SetResidentAsync(
                    directory,
                    free with
                    {
                        StartedAtUtc = free.StartedAtUtc!.Value.AddTicks(1),
                    },
                    false,
                    token
                )
            );
            var restored = await second.SetResidentAsync(directory, free, false, token);
            Assert.Equal("desktop", restored.Mode);
            Assert.Equal(original.StartedAtUtc, restored.StartedAtUtc);
            Assert.Equal(original.Pid, restored.Pid);
            Assert.True(second.OwnsProcess);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                competing.SetResidentAsync(directory, free, false, token)
            );
            var watchers = new List<Task<DaemonStatus>>();
            for (int i = 0; i < 4; i++)
                watchers.Add(await RegisterAsync(directory, restored, token));
            Assert.Equal(original.Pid, (await DaemonClient.GetStatusAsync(directory, token)).Pid);
            await Task.WhenAll(watchers);
            await second.DisposeAsync();
            Assert.True(process.HasExited);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(file, token));
        }
        finally
        {
            await first.DisposeAsync();
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync();
            }
        }
    }

    /// <summary>管理窗口关闭后允许独立的 CLI 正常请求退出, 不需要重开桌面.</summary>
    /// <returns>同一进程完成正常停机.</returns>
    [Fact]
    public async Task ReleasedResidentAcceptsExplicitStop()
    {
        var directory = AppContext.BaseDirectory;
        Assert.False(DaemonClient.IsActive());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        // Linux 上按 PID 重新打开的 Process 不能读取退出码. 保留直接启动的句柄,
        // 交出初始管道后由真实窗口会话接回同一个驻留进程.
        var start = new ProcessStartInfo(
            Path.Combine(directory, OperatingSystem.IsWindows() ? "vela.exe" : "vela")
        )
        {
            WorkingDirectory = directory,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            ArgumentList = { "_desktop", "managed" },
        };
        using var process = Process.Start(start) ?? throw new IOException("临时后台未启动.");
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(new byte[] { 1 }, token);
            process.StandardInput.Close();
            DaemonStatus status;
            do
            {
                await Task.Delay(25, token);
                Assert.False(process.HasExited);
                status = await DaemonClient.GetStatusAsync(directory, token);
                if (status.Running)
                    Assert.Equal(process.Id, status.Pid);
            } while (status.Mode != "resident");
            await using var owner = await DesktopSession.OpenAsync(
                directory,
                _ => throw new InvalidOperationException("不应另起进程."),
                token
            );
            Assert.True(owner.CanManage(directory, status));
            status = await owner.SetResidentAsync(directory, status, false, token);
            Assert.True(owner.OwnsProcess);
            Assert.Equal(process.Id, status.Pid);
            await owner.SetResidentAsync(directory, status, true, token);
            await owner.DisposeAsync();
            do
            {
                await Task.Delay(25, token);
                status = await DaemonClient.GetStatusAsync(directory, token);
            } while (status.Mode == "resident-linked");
            Assert.Equal("resident", status.Mode);
            Assert.Equal(process.Id, status.Pid);
            Assert.False((await DaemonClient.RequestAsync(directory, "Q", token)).Running);
            await process.WaitForExitAsync(token);
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync();
            }
        }
    }

    /// <summary>已安装时只允许匹配的服务状态, 手动实例和未知状态都不可控.</summary>
    [Fact]
    public void ServiceSwitchRequiresMatchingManagerAndPipe()
    {
        var directory = AppContext.BaseDirectory;
        Assert.Equal(
            Path.Combine(directory, "cli"),
            DaemonClient.FindCliDirectory(
                directory,
                Path.Combine(directory, OperatingSystem.IsWindows() ? "Vela.exe" : "Vela")
            )
        );
        var service = new DaemonStatus(
            true,
            42,
            DateTimeOffset.UtcNow,
            Mode: OperatingSystem.IsWindows() ? "windows" : "systemd",
            CliDirectory: directory
        );
        var manual = service with { Mode = "manual" };
        var stopped = new DaemonStatus(false);
        var runningSwitch = DesktopSwitch.Inspect(VelaService.Running, service, null, directory);
        var stoppedSwitch = DesktopSwitch.Inspect(VelaService.Stopped, stopped, null, directory);
        Assert.True(runningSwitch.CanChange && runningSwitch.Enabled == true);
        Assert.True(stoppedSwitch.CanChange && stoppedSwitch.Enabled == true);
        Assert.False(
            DesktopSwitch
                .Inspect(VelaService.Running, service, null, Path.Combine(directory, "other"))
                .CanChange
        );
        Assert.False(
            DesktopSwitch.Inspect(VelaService.Stopped, service, null, directory).CanChange
        );
        Assert.False(
            DesktopSwitch.Inspect(VelaService.Running, stopped, null, directory).CanChange
        );
        Assert.False(
            DesktopSwitch.Inspect(VelaService.Unknown, service, null, directory).CanChange
        );
        Assert.False(
            DesktopSwitch.Inspect(VelaService.Unavailable, stopped, null, directory).CanChange
        );
        foreach (var state in Enum.GetValues<VelaService>())
            Assert.False(DesktopSwitch.Inspect(state, manual, null, directory).CanChange);
    }
}
