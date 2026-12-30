using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Vela.Cli;
using Vela.Core;
using Xunit;

namespace Vela.Tests;

/// <summary>服务状态分派及界面临时后台的进程级测试. 不安装或控制真实系统服务.</summary>
public sealed partial class LifecycleTests
{
    /// <summary>在仅含本次二进制的临时目录启动真实后台, 验证两网同进程独立测量、版本冲突、重启保留和全空闲后恢复.</summary>
    /// <returns>测试会话和目录均已释放.</returns>
    [Fact]
    public async Task IsolatesTwoLiveNetworksAndRestarts()
    {
        var directory =
            Path.Combine(AppContext.BaseDirectory, "isolated-" + Guid.NewGuid().ToString("N"))
            + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(directory);
        try
        {
            foreach (
                var file in new[]
                {
                    OperatingSystem.IsWindows() ? "vela.exe" : "vela",
                    "vela.deps.json",
                    "vela.runtimeconfig.json",
                    "vela.dll",
                    "Vela.Core.dll",
                    "System.ServiceProcess.ServiceController.dll",
                    "System.Diagnostics.EventLog.dll",
                }
            )
            {
                File.Copy(
                    Path.Combine(AppContext.BaseDirectory, file),
                    Path.Combine(directory, file)
                );
            }
            var config = Path.Combine(directory, "Config");
            if (OperatingSystem.IsWindows())
            {
                var runtime = Path.Combine("runtimes", "win", "lib", "net11.0");
                Directory.CreateDirectory(Path.Combine(directory, runtime));
                foreach (
                    var file in Directory.GetFiles(
                        Path.Combine(AppContext.BaseDirectory, runtime),
                        "System.*.dll"
                    )
                )
                {
                    File.Copy(file, Path.Combine(directory, runtime, Path.GetFileName(file)));
                }
            }
            var names = new[] { Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N") };
            var passwords = new[] { Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N") };
            var pairs = NetworkTests.Pairs(2);
            var remote = Guid.NewGuid();
            var peers = new List<LivePreview>();
            var peerPolicy = new RoutePolicy(MinSamples: 2, MaxAgeSeconds: 1, IntervalMs: 200);
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    var pair = pairs[i];
                    var key = NetworkCredential.Derive(names[i], passwords[i]);
                    var link = new LivePreview(remote);
                    peers.Add(link);
                    try
                    {
                        await link.ApplyAsync(
                            [new("R", "L", "p", pair.Peer, pair.Bind)],
                            key,
                            false,
                            peerPolicy,
                            () => { }
                        );
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(key);
                    }
                }
                Guid device;
                await using (
                    var owner = await DesktopSession.OpenAsync(
                        directory,
                        _ => Task.FromResult<bool?>(false),
                        default
                    )
                )
                {
                    Assert.True(owner.OwnsProcess);
                    var initial = await DaemonClient.GetStatusAsync(directory);
                    Assert.Equal("idle", initial.Preview!.Phase);
                    Assert.False(initial.Preview.Synthetic);
                    Assert.Empty(initial.Preview.Directions);
                    Assert.Equal(4, initial.Networks!.Length);
                    Assert.All(
                        initial.Networks,
                        n => Assert.False(n.DiscoveryEnabled || n.Configured)
                    );
                    // 同槽短命令共用编码, 跨槽必须按所选网络重新生成. 逐字节核对换行边界及反馈.
                    await VerifyStatusFrameAsync("1S", initial);
                    await VerifyStatusFrameAsync("S", initial);
                    var fourth = await DaemonClient.GetStatusAsync(directory, 4);
                    Assert.Equal(4, fourth.NetworkId);
                    await VerifyStatusFrameAsync("4S", fourth);
                    await VerifyStatusFrameAsync("S", initial);
                    device = new PeerStore(config).Device();
                    await DaemonClient.UpdatePolicyAsync(
                        directory,
                        new RoutePolicy(MinSamples: 2, MaxAgeSeconds: 1, IntervalMs: 200),
                        initial.Policy!
                    );
                    for (int i = 0; i < 2; i++)
                    {
                        var id = i + 1;
                        var status = await DaemonClient.GetStatusAsync(directory, id);
                        Assert.Equal(initial.Pid, status.Pid);
                        var joined = await DaemonClient.SetNetworkAsync(
                            status.CliDirectory!,
                            names[i].AsMemory(),
                            passwords[i].AsMemory(),
                            status.NetworkRevision,
                            networkId: id
                        );
                        Assert.True(joined.NetworkConfigured);
                        // 第四槽自身仍空闲, 但其余网络的摘要必须立即反映管理操作.
                        var updated = await DaemonClient.GetStatusAsync(directory, 4);
                        Assert.True(updated.Networks![i].Configured);
                        await VerifyStatusFrameAsync("4S", updated);
                        Assert.Equal(id, joined.NetworkId);
                        if (i == 1)
                        {
                            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                                DaemonClient.UpdatePathsAsync(
                                    directory,
                                    [pairs[0]],
                                    [],
                                    networkId: id,
                                    revision: joined.NetworkRevision
                                )
                            );
                        }
                        var live = await DaemonClient.UpdatePathsAsync(
                            directory,
                            [pairs[i]],
                            [],
                            networkId: id,
                            revision: joined.NetworkRevision
                        );
                        Assert.Equal("live", live.Preview!.Phase);
                        await Assert.ThrowsAsync<InvalidOperationException>(() =>
                            DaemonClient.UpdatePathsAsync(
                                directory,
                                [],
                                [],
                                networkId: id,
                                revision: joined.NetworkRevision
                            )
                        );
                        await DaemonClient.SetDiscoveryAsync(
                            directory,
                            true,
                            false,
                            networkId: id,
                            revision: joined.NetworkRevision
                        );
                    }
                    for (int id = 1; id <= 2; id++)
                    {
                        var live = await WaitForMeasurementsAsync(directory, id);
                        Assert.Empty(live.Suggestions!);
                        var json = JsonSerializer.Serialize(live, VelaJson.Default.DaemonStatus);
                        foreach (var sentinel in names.Concat(passwords))
                        {
                            Assert.DoesNotContain(sentinel, json);
                            foreach (var file in Directory.EnumerateFiles(config))
                            {
                                var content = await File.ReadAllBytesAsync(file);
                                Assert.Equal(
                                    -1,
                                    content
                                        .AsSpan()
                                        .IndexOf(Encoding.UTF8.GetBytes(sentinel).AsSpan())
                                );
                            }
                        }
                    }
                    Assert.Empty(Directory.GetFiles(config, "*.pending"));
                    Assert.Contains(
                        "自动添加推荐设备关",
                        await AutoAddCommandAsync(directory, "status")
                    );
                    Assert.Contains(
                        "自动添加推荐设备开",
                        await AutoAddCommandAsync(directory, "on")
                    );
                    Assert.True((await DaemonClient.GetStatusAsync(directory, 2)).AutoAddEnabled);
                    Assert.False((await DaemonClient.GetStatusAsync(directory, 1)).AutoAddEnabled);
                }
                await using (
                    var restarted = await DesktopSession.OpenAsync(
                        directory,
                        _ => Task.FromResult<bool?>(false),
                        default
                    )
                )
                {
                    Assert.True(restarted.OwnsProcess);
                    Assert.Equal(device, new PeerStore(config).Device());
                    var one = await WaitForMeasurementsAsync(directory, 1);
                    var two = await WaitForMeasurementsAsync(directory, 2);
                    Assert.True(one.DiscoveryEnabled && two.DiscoveryEnabled);
                    Assert.False(one.AutoAddEnabled);
                    Assert.True(two.AutoAddEnabled);
                    Assert.True(one.Networks![1].AutoAddEnabled);
                    Assert.Contains(
                        "自动添加推荐设备开",
                        await AutoAddCommandAsync(directory, "status")
                    );
                    Assert.Contains(
                        "自动添加推荐设备关",
                        await AutoAddCommandAsync(directory, "off")
                    );
                    Assert.False((await DaemonClient.GetStatusAsync(directory, 2)).AutoAddEnabled);
                    two = await DaemonClient.GetStatusAsync(directory, 2);
                    await VerifyNetworkWaitAsync(directory, one, two);
                    var changed = await DaemonClient.SetNetworkAsync(
                        one.CliDirectory!,
                        names[0].AsMemory(),
                        Guid.NewGuid().ToString("N").AsMemory(),
                        one.NetworkRevision
                    );
                    Assert.True(changed.NetworkConfigured);
                    Assert.Empty(changed.Paths!);
                    Assert.False(changed.DiscoveryEnabled);
                    Assert.Equal("idle", changed.Preview!.Phase);
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        DaemonClient.UpdatePathsAsync(
                            directory,
                            [pairs[0]],
                            [],
                            revision: one.NetworkRevision
                        )
                    );
                    var left = await DaemonClient.LeaveNetworkAsync(
                        directory,
                        changed.NetworkRevision
                    );
                    Assert.False(left.NetworkConfigured);
                    Assert.False(File.Exists(NetworkCredential.FilePath(directory, 1)));
                    var unchanged = await WaitForMeasurementsAsync(directory, 2);
                    Assert.Equal(two.NetworkRevision, unchanged.NetworkRevision);
                    Assert.True(unchanged.DiscoveryEnabled);
                    Assert.Equal(two.Pid, unchanged.Pid);
                    await DaemonClient.UpdatePathsAsync(
                        directory,
                        [],
                        two.Paths!,
                        networkId: 2,
                        revision: two.NetworkRevision
                    );
                    await Task.Delay(1400);
                    var incoming = Assert.Single(
                        peers[1].Next(peerPolicy).Directions,
                        d => d.Direction == "L->R"
                    );
                    Assert.Equal("stale", Assert.Single(incoming.Candidates).State);
                    Assert.Null(incoming.SelectedPath);

                    // 末路移除后全网空闲. 非首槽重新加入路径时, 须恢复同一后台的周期判定.
                    var idle = await DaemonClient.GetStatusAsync(directory, 2);
                    Assert.Equal("idle", idle.Preview!.Phase);
                    var resumed = await DaemonClient.UpdatePathsAsync(
                        directory,
                        [pairs[1]],
                        [],
                        networkId: 2,
                        revision: idle.NetworkRevision
                    );
                    var ready = await WaitForMeasurementsAsync(directory, 2);
                    Assert.Equal(two.Pid, ready.Pid);
                    Assert.True(ready.Preview!.Round > resumed.Preview!.Round);
                }
            }
            finally
            {
                await Task.WhenAll(peers.Select(peer => peer.DisposeAsync().AsTask()));
            }
        }
        finally
        {
            if (
                Path.GetFullPath(directory)
                    .StartsWith(
                        Path.Combine(AppContext.BaseDirectory, "isolated-"),
                        StringComparison.Ordinal
                    )
            )
            {
                Directory.Delete(directory, true);
            }
        }
    }

    /// <summary>用测试实例的配套 CLI 操作第二网络, 验证实际命令解析、返回码及状态回读.</summary>
    /// <param name="directory">本次测试独占的程序目录.</param>
    /// <param name="action">查看、开启或关闭.</param>
    /// <returns>命令的非秘密标准输出.</returns>
    private static async Task<string> AutoAddCommandAsync(string directory, string action)
    {
        var start = new ProcessStartInfo(
            Path.Combine(directory, OperatingSystem.IsWindows() ? "vela.exe" : "vela")
        )
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
            ArgumentList = { "--network", "2", "discovery", "auto-add", action },
        };
        using var process = Process.Start(start)!;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var output = await process.StandardOutput.ReadToEndAsync(stop.Token);
        await process.WaitForExitAsync(stop.Token);
        Assert.Equal(0, process.ExitCode);
        Assert.Contains("网络 2", output);
        return output;
    }

    /// <summary>通过真实本机管道读取完整状态行, 与独立编码的预期快照逐字节比较.</summary>
    /// <param name="command">带槽号或默认状态命令.</param>
    /// <param name="expected">判定未变化的空闲网络状态.</param>
    /// <returns>后台已收到读取确认.</returns>
    private static async Task VerifyStatusFrameAsync(string command, DaemonStatus expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = timeout.Token;
        using var client = new NamedPipeClientStream(
            ".",
            DaemonClient.PipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
        );
        await client.ConnectAsync(500, token);
        var request = Encoding.ASCII.GetBytes(command);
        await client.WriteAsync(BitConverter.GetBytes(request.Length), token);
        await client.WriteAsync(request, token);
        var frame = Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(expected, VelaJson.Default.DaemonStatus) + "\n"
        );
        var response = new byte[frame.Length];
        await client.ReadExactlyAsync(response, token);
        await client.WriteAsync("A"u8.ToArray(), token);
        Assert.Equal(frame, response);
    }

    /// <summary>有界等待两个方向都达到最小样本条件.</summary>
    /// <param name="directory">临时程序目录.</param>
    /// <param name="id">本机网络编号.</param>
    /// <returns>已就绪的真实状态.</returns>
    private static async Task<DaemonStatus> WaitForMeasurementsAsync(string directory, int id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var status = await DaemonClient.GetStatusAsync(directory, id, timeout.Token);
            if (
                status.Preview is { Synthetic: false, Directions.Length: 2 } live
                && live.Directions.All(d => d.SelectedPath != null)
            )
            {
                Assert.All(
                    live.Directions,
                    d =>
                    {
                        var item = Assert.Single(d.Candidates);
                        Assert.Null(item.DelayMs);
                        Assert.NotNull(item.RttMs);
                        Assert.NotNull(item.RelativeDelayMs);
                    }
                );
                return status;
            }
            await Task.Delay(100, timeout.Token);
        }
    }

    /// <summary>已安装时只发用户单元命令, 未知或命令失败时禁止回退.</summary>
    /// <param name="command">被测试的命令.</param>
    [Theory]
    [InlineData("start")]
    [InlineData("stop")]
    [InlineData("restart")]
    public async Task DispatchesOnlyInstalledServices(string command)
    {
        var calls = new List<string>();
        Func<string, CancellationToken, Task> execute = (value, _) =>
        {
            calls.Add(value);
            return Task.CompletedTask;
        };
        Assert.True(await SystemdControl.DispatchAsync(command, true, execute, default));
        Assert.False(await SystemdControl.DispatchAsync(command, false, execute, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SystemdControl.DispatchAsync(command, null, execute, default)
        );
        await Assert.ThrowsAsync<IOException>(() =>
            SystemdControl.DispatchAsync(command, true, (_, _) => throw new IOException(), default)
        );
        Assert.Equal([command], calls);
    }

    /// <summary>模拟已安装停机或服务未知, 不允许创建临时进程.</summary>
    /// <param name="installed">注入的安装状态.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task RejectsInstalledOrUnknownService(bool? installed)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DesktopSession.OpenAsync(
                AppContext.BaseDirectory,
                _ => Task.FromResult(installed),
                default
            )
        );
    }

    /// <summary>首次查询后另一实例先占标记且未开管道. 启动等待保留子进程错误和用户取消, 普通查询仍按单次连接超时返回.</summary>
    /// <param name="cancel">是否在连接管道期间取消.</param>
    /// <returns>子进程和实例标记均已释放.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlesPipeTimeoutOnlyWhileStartingOwnChild(bool cancel)
    {
        Assert.False(DaemonClient.IsActive());
        var directory = AppContext.BaseDirectory;
        using var cancellation = new CancellationTokenSource();
        Mutex? gate = null;
        try
        {
            var opening = DesktopSession.OpenAsync(
                directory,
                _ =>
                {
                    gate = new Mutex(false, DaemonClient.GateName, out var created);
                    Assert.True(created);
                    if (cancel)
                    {
                        cancellation.CancelAfter(100);
                    }
                    return Task.FromResult<bool?>(false);
                },
                cancellation.Token
            );
            if (cancel)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
                Assert.True(cancellation.IsCancellationRequested);
            }
            else
            {
                var error = await Assert.ThrowsAsync<IOException>(() => opening);
                Assert.Contains("临时后台启动失败", error.Message);
                await Assert.ThrowsAsync<TimeoutException>(() =>
                    DaemonClient.GetStatusAsync(directory)
                );
            }
        }
        finally
        {
            gate?.Dispose();
        }
        Assert.False(DaemonClient.IsActive());
    }

    /// <summary>父管道关闭只结束本次子进程. 借用者退出和无效配置不影响现有后台.</summary>
    [Fact]
    public async Task OwnsOnlyTheChildItStarts()
    {
        var dir = AppContext.BaseDirectory;
        Assert.False((await DaemonClient.GetStatusAsync(dir)).Running);
        await using (
            var owner = await DesktopSession.OpenAsync(
                dir,
                _ => Task.FromResult<bool?>(false),
                default
            )
        )
        {
            Assert.True(owner.OwnsProcess);
            if (OperatingSystem.IsWindows())
            {
                await VerifyPipeAclAsync();
            }
            var status = await DaemonClient.GetStatusAsync(dir);
            Assert.Equal("desktop", status.Mode);
            await using (
                var borrowed = await DesktopSession.OpenAsync(
                    dir,
                    _ => throw new InvalidOperationException(),
                    default
                )
            )
            {
                Assert.False(borrowed.OwnsProcess);
            }
            var second = (await DaemonClient.GetStatusAsync(dir)).Policy!;
            var changed = status.Policy! with { IntervalMs = second.IntervalMs == 400 ? 500 : 400 };
            var result = await DaemonClient.UpdatePolicyAsync(dir, changed, status.Policy!);
            Assert.Equal(status.Pid, result.Pid);
            Assert.Equal(changed, result.Policy);
            var persisted = await File.ReadAllBytesAsync(Configuration.FilePath);
            var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DaemonClient.UpdatePolicyAsync(dir, second with { MinSamples = 55 }, second)
            );
            Assert.Contains("刷新", conflict.Message);
            Assert.Equal(persisted, await File.ReadAllBytesAsync(Configuration.FilePath));
            Assert.Equal(changed, Configuration.Load());
            var baseline = JsonSerializer.Serialize(changed, VelaJson.Default.RoutePolicy);
            foreach (
                var invalid in new[]
                {
                    "U{}",
                    "Unull",
                    $"U{{\"expected\":{baseline}}}",
                    $"U{{\"policy\":{baseline}}}",
                    $"U{{\"expected\":{baseline},\"policy\":null}}",
                    $"U{{\"expected\":{baseline},\"policy\":{{}}}}",
                    $"U{{\"expected\":{baseline},\"policy\":{{\"intervalMs\":200}}}}",
                    $"U{{\"expected\":{baseline},\"policy\":{baseline},\"policy\":{baseline}}}",
                    "U{",
                }
            )
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    DaemonClient.RequestAsync(dir, invalid, default)
                );
            }
            Assert.Equal(persisted, await File.ReadAllBytesAsync(Configuration.FilePath));
            Assert.Equal(status.Pid, (await DaemonClient.GetStatusAsync(dir)).Pid);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DaemonClient.RequestAsync(dir, "U{\"intervalMs\":1}", default)
            );
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DaemonClient.RequestAsync(dir, "Q", default)
            );
            Assert.Equal(changed, (await DaemonClient.GetStatusAsync(dir)).Policy);
        }
        Assert.False((await DaemonClient.GetStatusAsync(dir)).Running);
    }

    /// <summary>从运行中的 Windows 服务器读取实际 ACL, 校验仅授权当前 SID 且明确拒绝网络登录. 断开不完整请求后后台仍应服务.</summary>
    /// <returns>已核对服务端权限并关闭本次连接.</returns>
    [SupportedOSPlatform("windows")]
    private static async Task VerifyPipeAclAsync()
    {
        using var client = new NamedPipeClientStream(
            ".",
            DaemonClient.PipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
        );
        await client.ConnectAsync(2000);
        using var identity = WindowsIdentity.GetCurrent();
        var security = client.GetAccessControl();
        Assert.Equal(identity.User, security.GetOwner(typeof(SecurityIdentifier)));
        var rules = security
            .GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToArray();
        var allow = Assert.Single(rules, rule => rule.AccessControlType == AccessControlType.Allow);
        Assert.Equal(identity.User, allow.IdentityReference);
        var deny = Assert.Single(rules, rule => rule.AccessControlType == AccessControlType.Deny);
        Assert.Equal(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            deny.IdentityReference
        );
        Assert.True(deny.PipeAccessRights.HasFlag(PipeAccessRights.FullControl));
        await client.WriteAsync(BitConverter.GetBytes(8));
        await client.WriteAsync("U{"u8.ToArray());
    }
}
