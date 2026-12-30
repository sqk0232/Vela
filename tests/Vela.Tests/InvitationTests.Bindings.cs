using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vela.Cli;
using Vela.Core;
using Xunit;

namespace Vela.Tests;

public sealed partial class InvitationTests
{
    /// <summary>仅按所选网络读取路径计数, 不泄露路径名或地址. 普通状态不改变, 挂起后保留空位.</summary>
    /// <returns>隔离测试目录和回环监听已释放.</returns>
    [Fact]
    public async Task RecoveryStatusIsLocalAndScopedToRequestedNetwork()
    {
        await using var node = new Node(
            A,
            RandomNumberGenerator.GetBytes(32),
            RandomNumberGenerator.GetBytes(32)
        );
        var path = Simple(A, B, "privatePeer");
        node.Store.Save([path]);
        await node.StartAsync();
        var first = node.Main.RecoveryStatus;
        var second = node.Slots[1].RecoveryStatus;
        Assert.Equal(1, first.NetworkId);
        Assert.Equal(2, second.NetworkId);
        Assert.Empty(second.Recovery!);
        Assert.NotNull(Assert.Single(first.Recovery!));
        string json = JsonSerializer.Serialize(first, VelaJson.Default.DaemonStatus);
        Assert.DoesNotContain(path.Bind, json);
        Assert.DoesNotContain(path.Peer, json);
        Assert.DoesNotContain(path.Remote, json);
        Assert.DoesNotContain(
            "recovery",
            JsonSerializer.Serialize(node.Main.Status, VelaJson.Default.DaemonStatus)
        );
        Assert.True(await node.Main.RetryBindingsAsync(_ => false));
        var waiting = node.Main.RecoveryStatus;
        var encoded = JsonSerializer.Serialize(
            waiting.Recovery,
            typeof(RecoveryCounts[]),
            VelaJson.Default
        );
        Assert.Equal("[null]", encoded);
    }

    /// <summary>失去本机固定地址时仍加载已保存路径, 其余回环测量继续, 新增错误绑定仍须失败.</summary>
    /// <param name="mixed">是否还存在可用回环路径.</param>
    /// <returns>隔离目录及回环链路已回收.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingBindDoesNotPreventStartup(bool mixed)
    {
        await using var node = new Node(A, RandomNumberGenerator.GetBytes(32));
        var stale = new PeerPath(
            "local",
            "stale",
            "fixed",
            "10.254.253.245:47545",
            "10.254.253.246:47546"
        );
        if (
            System
                .Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Any(nic =>
                    nic.GetIPProperties()
                        .UnicastAddresses.Any(ip =>
                            ip.Address.Equals(PeerPath.Parse(stale.Bind).Address)
                        )
                )
        )
            throw new InvalidOperationException("合成地址在本机存在, 不可用于隔离测试.");
        PeerPath[] saved = mixed ? [stale, Simple(A, B, "active")] : [stale];
        node.Store.Save(saved);
        var bytes = File.ReadAllBytes(node.PeerFile);
        await node.StartAsync();
        Assert.True(node.Main.Status.Running);
        Assert.Equal(saved, node.Main.Paths);
        Assert.Equal(mixed, node.Main.IsLive);
        Assert.Equal(1, node.Main.Status.WaitingPaths);
        Assert.False(await node.Main.RetryBindingsAsync(IPAddress.IsLoopback));
        await node.DiscoveryAsync(false);
        Assert.NotNull(node.Inbox.Ready);
        Assert.False(node.Inbox.Ready!.IsCompleted);
        Assert.True(node.Main.NeedsBindingCheck);
        Assert.Equal(bytes, File.ReadAllBytes(node.PeerFile));
        await node.EditAsync([]);
        Assert.Empty(node.Main.Paths);
        Assert.False(node.Main.NeedsBindingCheck);
        var update = JsonSerializer.SerializeToUtf8Bytes(
            new PathUpdate([], [stale]),
            VelaJson.Default.PathUpdate
        );
        var error = await node.Main.UpdateNetworkAsync([
            .. Encoding.ASCII.GetBytes($"P{node.Main.Status.NetworkRevision:N}"),
            .. update,
        ]);
        Assert.Contains("无法绑定", error);
        Assert.Empty(node.Main.Paths);
    }

    /// <summary>用回环和合成网卡快照模拟断网、端口被占用与恢复. 恢复前不消耗定向邀请.</summary>
    /// <returns>原路径已按原网络版本恢复, 不写配置.</returns>
    [Fact]
    public async Task RestoresSavedBindAfterPortBecomesAvailable()
    {
        await using var node = new Node(A, RandomNumberGenerator.GetBytes(32));
        var path = Simple(A, B, "active");
        node.Store.Save([path]);
        var bytes = File.ReadAllBytes(node.PeerFile);
        await node.StartAsync();
        var original = node.Main.Status.NetworkRevision;
        Assert.True(await node.Main.RetryBindingsAsync(_ => false));
        await node.Inbox.RefreshAsync();
        Assert.False(node.Main.IsLive);
        Assert.False(node.Main.CanInvite(path));
        Assert.False(node.Inbox.Ready!.IsCompleted);
        using (var occupied = new UdpClient(PeerPath.Parse(path.Bind)))
        {
            Assert.False(await node.Main.RetryBindingsAsync(IPAddress.IsLoopback));
            Assert.Equal(1, node.Main.Status.WaitingPaths);
        }
        Assert.True(await node.Main.RetryBindingsAsync(IPAddress.IsLoopback));
        await node.Inbox.RefreshAsync();
        Assert.True(node.Main.IsLive);
        Assert.True(node.Main.CanInvite(path));
        Assert.True(node.Inbox.Ready!.IsCompleted);
        Assert.Equal(original, node.Main.Status.NetworkRevision);
        Assert.Equal(0, node.Main.Status.WaitingPaths);
        Assert.Equal(bytes, File.ReadAllBytes(node.PeerFile));
    }

    /// <summary>两次换源只接受正式路径允许拨号的原公网推荐. 缺签名、改端口、改目标、映射和私网均拒绝.</summary>
    /// <returns>不创建公网链路, 不收发报文.</returns>
    [Fact]
    public async Task ReselectionRequiresOriginalPublicRecommendation()
    {
        var local = Guid.NewGuid();
        var remote = Guid.NewGuid();
        var key = RandomNumberGenerator.GetBytes(32);
        await using var monitor = new LivePreview(local);
        await monitor.ApplyAsync([], key, false, new(), () => { });
        var context = HMACSHA256.HashData(key, "Vela/direct/1"u8);
        var via = new PeerPath("local", "via", "udp", "10.1.1.1:32000", "10.1.1.2:32000");
        var saved = Discovery
            .Suggest(via, new(remote, "8.8.8.8:32000"), local, context)
            .ToPath(via.Local);
        Assert.True(monitor.CanReselect(saved));
        var original = via with { Bind = "10.1.1.9:32000" };
        var current = via with { Bind = "10.1.1.8:32000" };
        var first = Discovery.Suggest(original, new(remote, "8.8.8.8:32000"), local, context);
        var second = Discovery.Suggest(current, new(remote, "8.8.8.8:32000"), local, context);
        Assert.NotEqual(first.Bind, saved.Bind);
        Assert.NotEqual(second.Bind, saved.Bind);
        Assert.NotEqual(first.Bind, second.Bind);
        var restored = monitor.ReboundOffer(saved, second, second.Bind, true);
        Assert.Equal(saved, restored!.ToPath(via.Local));
        Assert.Equal(second.Id, restored.Id);
        Assert.Null(monitor.ReboundOffer(saved, second, null, true));
        Assert.Null(monitor.ReboundOffer(saved, second, first.Bind, true));
        Assert.Null(monitor.ReboundOffer(saved, second, second.Bind, false));
        Assert.Null(
            monitor.ReboundOffer(saved, second with { Peer = "8.8.4.4:32000" }, second.Bind, true)
        );
        Assert.Null(
            monitor.ReboundOffer(saved with { Bind = "10.1.1.1:56000" }, second, second.Bind, true)
        );
        Assert.Null(
            monitor.ReboundOffer(saved with { Peer = "10.1.1.3:32000" }, second, second.Bind, true)
        );
        Assert.False(monitor.CanReselect(saved with { Advertise = "8.8.4.4:32000" }));
        Assert.False(monitor.CanReselect(saved with { Path = "manual" }));
        Assert.False(monitor.CanReselect(saved with { ExpectedId = null }));
        Assert.False(monitor.CanReselect(saved with { ExpectedId = Guid.NewGuid() }));
        Assert.False(monitor.CanReselect(saved with { Bind = "10.1.1.1:56000" }));
        Assert.False(
            monitor.CanReselect(
                Discovery.Suggest(via, new(remote, via.Peer), local, context).ToPath(via.Local)
            )
        );
    }
}
