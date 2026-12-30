using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Vela.Cli;
using Vela.Core;
using Xunit;

namespace Vela.Tests;

/// <summary>在同一进程级测试组中验证有界的本机变更等待, 避免并行抢占账号唯一的管道.</summary>
public sealed partial class LifecycleTests
{
    /// <summary>区分登记成功和容量不足或客户端仅在本地等候.</summary>
    /// <param name="directory">本机测试实例目录.</param>
    /// <param name="previous">客户端已读状态.</param>
    /// <param name="token">取消本次等待.</param>
    /// <returns>确认登记后的等待任务.</returns>
    private static async Task<Task<DaemonStatus>> RegisterAsync(
        string directory,
        DaemonStatus previous,
        CancellationToken token
    )
    {
        var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = DaemonClient.WaitForChangeAsync(
            directory,
            previous,
            () => ack.TrySetResult(),
            token
        );
        await ack.Task.WaitAsync(TimeSpan.FromSeconds(2), token);
        return result;
    }

    /// <summary>两个已启动网络中只改第一个网络, 另一网络仍在等待. 再用旧轮次登记须立即返回.</summary>
    /// <param name="directory">测试后台目录.</param>
    /// <param name="one">第一网络.</param>
    /// <param name="two">第二网络.</param>
    /// <returns>已还原第一网络的发现设置.</returns>
    private static async Task VerifyNetworkWaitAsync(
        string directory,
        DaemonStatus one,
        DaemonStatus two
    )
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var first = await RegisterAsync(directory, one, stop.Token);
        var second = await RegisterAsync(directory, two, stop.Token);
        await DaemonClient.SetDiscoveryAsync(
            directory,
            false,
            true,
            stop.Token,
            1,
            one.NetworkRevision
        );
        var changed = await first.WaitAsync(TimeSpan.FromMilliseconds(750));
        Assert.False(changed.DiscoveryEnabled);
        Assert.Equal(1, changed.NetworkId);
        await Task.Delay(60, stop.Token);
        Assert.False(second.IsCompleted);
        var late = await DaemonClient
            .WaitForChangeAsync(directory, one, stop.Token)
            .WaitAsync(TimeSpan.FromMilliseconds(750));
        Assert.False(late.DiscoveryEnabled);
        await DaemonClient.SetDiscoveryAsync(
            directory,
            true,
            false,
            stop.Token,
            1,
            one.NetworkRevision
        );
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
    }

    /// <summary>四个等待占满仍可读写, 旧轮次不可漏报, 无轮次和满额不空转, 慢读不影响退出.</summary>
    /// <returns>本次后台已停止.</returns>
    [Fact]
    public async Task WatchersDoNotBlockControlOrShutdown()
    {
        var directory = AppContext.BaseDirectory;
        Assert.False(DaemonClient.IsActive());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        using var slow = new NamedPipeClientStream(
            ".",
            DaemonClient.PipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
        );
        await using (
            var owner = await DesktopSession.OpenAsync(
                directory,
                _ => Task.FromResult<bool?>(false),
                token
            )
        )
        {
            Assert.True(owner.OwnsProcess);
            var status = await DaemonClient.GetStatusAsync(directory, 1, token);
            foreach (
                var command in new[]
                {
                    "W",
                    "1W",
                    $"1W{status.NetworkRevision:N}{0:D19}",
                    $"1W{status.NetworkRevision:N}00000000000000000+1",
                }
            )
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    DaemonClient.RequestAsync(directory, command, token)
                );
            }
            var watchers = new List<Task<DaemonStatus>>();
            for (var i = 0; i < 4; i++)
            {
                watchers.Add(await RegisterAsync(directory, status, token));
            }
            var start = Stopwatch.GetTimestamp();
            var excess = DaemonClient.WaitForChangeAsync(directory, status, token);
            var legacy = DaemonClient.WaitForChangeAsync(
                directory,
                status with
                {
                    Preview = null,
                },
                token
            );
            Assert.Equal(status.Pid, (await DaemonClient.GetStatusAsync(directory, token)).Pid);
            var policy = status.Policy! with
            {
                IntervalMs = status.Policy!.IntervalMs == 400 ? 500 : 400,
            };
            await DaemonClient.UpdatePolicyAsync(directory, policy, status.Policy, token);
            DaemonStatus current;
            try
            {
                var refreshed = await Task.WhenAll(watchers)
                    .WaitAsync(TimeSpan.FromMilliseconds(750));
                Assert.All(refreshed, r => Assert.Equal(policy, r.Policy));
                Assert.False(legacy.IsCompleted);
                Assert.False(excess.IsCompleted);
                Assert.Equal(policy, (await excess).Policy);
                Assert.Equal(policy, (await legacy).Policy);
                Assert.True(Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 900);
            }
            finally
            {
                current = await DaemonClient.UpdatePolicyAsync(directory, status.Policy, policy);
            }
            await slow.ConnectAsync(500, token);
            var request = Encoding.ASCII.GetBytes(
                $"1W{current.NetworkRevision:N}{current.Preview!.Round:D19}"
            );
            await slow.WriteAsync(BitConverter.GetBytes(request.Length), token);
            await slow.WriteAsync(request, token);
            using var reader = new StreamReader(slow, leaveOpen: true);
            Assert.Equal("W", await reader.ReadLineAsync(token));
            Assert.Equal(current.Pid, (await DaemonClient.GetStatusAsync(directory, token)).Pid);
        }
        Assert.False(DaemonClient.IsActive());
    }

    /// <summary>模拟旧版拒绝、等待连接超时和已连接后超时, 仅回退到限速的只读状态请求.</summary>
    /// <param name="failure">由本测试独占的本机管道模拟的失败环节.</param>
    /// <returns>模拟管道及实例标记已释放.</returns>
    [Theory]
    [InlineData("legacy")]
    [InlineData("connect")]
    [InlineData("response")]
    public async Task UnavailableWatchFallsBackToStatus(string failure)
    {
        using var gate = new Mutex(false, DaemonClient.GateName, out var created);
        Assert.True(created);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        var previous = new DaemonStatus(
            true,
            Preview: new Preview(1, "idle", DateTimeOffset.UtcNow, [], false),
            NetworkId: 2
        );
        var start = Stopwatch.GetTimestamp();
        var next = DaemonClient.WaitForChangeAsync(AppContext.BaseDirectory, previous, token);
        if (failure == "connect")
        {
            await Task.Delay(750, token);
        }
        using var server = OperatingSystem.IsWindows()
            ? WindowsPipe.Create()
            : new NamedPipeServerStream(
                DaemonClient.PipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
            );
        if (failure != "connect")
        {
            Assert.StartsWith("2W", await ReadCommandAsync(server, token));
            if (failure == "legacy")
            {
                await server.WriteAsync("!unsupported\n"u8.ToArray(), token);
                await server.ReadExactlyAsync(new byte[1], token);
            }
            else
            {
                await Task.Delay(3300, token);
            }
            server.Disconnect();
        }
        Assert.Equal("2S", await ReadCommandAsync(server, token));
        Assert.True(Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 900);
        var response = JsonSerializer.Serialize(previous, VelaJson.Default.DaemonStatus) + "\n";
        await server.WriteAsync(Encoding.UTF8.GetBytes(response), token);
        await server.ReadExactlyAsync(new byte[1], token);
        Assert.Equal(2, (await next).NetworkId);
    }

    /// <summary>模拟单次管道连接, 沿用生产长度和账号限制.</summary>
    /// <param name="server">测试管道.</param>
    /// <param name="token">总限时.</param>
    /// <returns>已核对来源的请求.</returns>
    private static async Task<string> ReadCommandAsync(
        NamedPipeServerStream server,
        CancellationToken token
    )
    {
        await server.WaitForConnectionAsync(token);
        var header = new byte[4];
        await server.ReadExactlyAsync(header, token);
        var size = BitConverter.ToInt32(header);
        Assert.InRange(size, 1, 8192);
        var command = new byte[size];
        await server.ReadExactlyAsync(command, token);
        if (OperatingSystem.IsWindows())
        {
            Assert.True(WindowsPipe.Accepts(server));
        }
        return Encoding.ASCII.GetString(command);
    }

    /// <summary>启动实际命令行读取第二网络, 验证正常刷新及策略变化时提前刷新.</summary>
    /// <returns>测试自己启动的后台和只读命令行均已结束.</returns>
    [Fact]
    public async Task RealWatchReadsSelectedNetwork()
    {
        var directory = AppContext.BaseDirectory;
        Assert.False(DaemonClient.IsActive());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = stop.Token;
        using var watch = new Process();
        watch.StartInfo = new ProcessStartInfo(
            Path.Combine(directory, OperatingSystem.IsWindows() ? "vela.exe" : "vela"),
            "--network 2 watch --json"
        )
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        int? ownedPid = null;
        try
        {
            await using (
                var owner = await DesktopSession.OpenAsync(
                    directory,
                    _ => Task.FromResult<bool?>(false),
                    token
                )
            )
            {
                Assert.True(owner.OwnsProcess);
                Assert.True(watch.Start());
                ownedPid = watch.Id;
                var initial = JsonSerializer.Deserialize(
                    (await watch.StandardOutput.ReadLineAsync(token))!,
                    VelaJson.Default.DaemonStatus
                )!;
                Assert.Equal(2, initial.NetworkId);
                var policy = initial.Policy! with
                {
                    IntervalMs = initial.Policy!.IntervalMs == 400 ? 500 : 400,
                };
                var next = watch.StandardOutput.ReadLineAsync(token).AsTask();
                await DaemonClient.UpdatePolicyAsync(directory, policy, initial.Policy, token);
                try
                {
                    var refreshed = JsonSerializer.Deserialize(
                        (await next.WaitAsync(TimeSpan.FromMilliseconds(750)))!,
                        VelaJson.Default.DaemonStatus
                    )!;
                    Assert.Equal(2, refreshed.NetworkId);
                    Assert.Equal(policy, refreshed.Policy);
                    var regular = Stopwatch.GetTimestamp();
                    Assert.NotNull(await watch.StandardOutput.ReadLineAsync(token));
                    Assert.True(Stopwatch.GetElapsedTime(regular).TotalMilliseconds >= 900);
                }
                finally
                {
                    await DaemonClient.UpdatePolicyAsync(directory, initial.Policy, policy);
                }
            }
            await watch.WaitForExitAsync(token);
            Assert.Equal(0, watch.ExitCode);
        }
        finally
        {
            if (ownedPid.HasValue && ownedPid == watch.Id && !watch.HasExited)
            {
                watch.Kill();
                await watch.WaitForExitAsync();
            }
        }
    }
}
