using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vela.Cli;
using Vela.Core;
using Xunit;

namespace Vela.Tests;

/// <summary>只用回环建立三台独立后台和实际认证连接, 由其中一端明确发起推荐验证.</summary>
public sealed partial class InvitationTests
{
    /// <summary>创建独立手动路径, 不依赖简易邀请的默认端口.</summary>
    /// <param name="a">发起端.</param>
    /// <param name="b">两个网络的介绍端.</param>
    /// <param name="c">被介绍端.</param>
    /// <returns>双方已收到带实际用户设备名称的推荐.</returns>
    private static async Task IntroduceAsync(Node a, Node b, Node c)
    {
        var ab = Simple(A, B, "peer-B") with { Path = "lan" };
        var bc = Simple(B, C, "peer-C") with { Local = "Server", Path = "direct" };
        a.Store.Save([ab]);
        b.Store.Save([new("Server", "peer-A", "lan", ab.Peer, ab.Bind), bc]);
        c.Store.Save([new("HK", "peer-B", "direct", bc.Peer, bc.Bind)]);
        await a.StartAsync();
        await b.StartAsync();
        await c.StartAsync();
        await a.ChangeAsync((byte)'M', Encoding.UTF8.GetBytes("|测试机"));
        await PumpAsync(
            () =>
                a.Main.Status.DeviceNames?.GetValueOrDefault("lan") == "Server"
                && a.Main.Status.Suggestions?.SingleOrDefault()?.DeviceName == "HK"
                && c.Main.Status.Suggestions?.SingleOrDefault()?.DeviceName == "测试机"
                && b.Main.Status.DeviceNames?.GetValueOrDefault("lan") == "测试机",
            a,
            b,
            c
        );
    }

    /// <summary>只有一端确认或开启主动添加, 对端不操作也可认证并保存. 变更别名不改变已保存的路径.</summary>
    /// <param name="automatic">更多主动添加许可仅在发起方启用.</param>
    /// <param name="swap">交换发起与被动两端.</param>
    /// <returns>三端的独立套接字均已回收.</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SingleRequesterCompletesBothDirectionsAndRefreshesNames(
        bool automatic,
        bool swap
    )
    {
        var key = RandomNumberGenerator.GetBytes(32);
        await using var a = new Node(A, key);
        await using var b = new Node(B, key, RandomNumberGenerator.GetBytes(32));
        await using var c = new Node(C, key);
        await IntroduceAsync(a, b, c);
        var sender = swap ? c : a;
        var receiver = swap ? a : c;
        var offer = Assert.Single(sender.Main.Status.Suggestions!);
        var until = PeerLink.Now + 1_200_000;
        await PumpAsync(() => PeerLink.Now >= until, a, b, c);
        Assert.Equal(0, a.Inbox.PendingCount + c.Inbox.PendingCount);
        Assert.Single(a.Store.Load());
        Assert.Single(c.Store.Load());
        Assert.Null(b.Slots[1].Status.DeviceNames);
        Assert.Empty(b.Slots[1].Status.Suggestions!);
        Assert.Null(
            receiver.Main.BeginInvitation(
                Assert
                    .Single(receiver.Main.Status.Suggestions!)
                    .ToPath(receiver.Main.Paths[0].Local),
                sender.Id,
                Assert.Single(receiver.Main.Status.Suggestions!).Id,
                true
            )
        );
        if (automatic)
            await sender.AutoAddAsync(true);
        else
            await sender.ChangeAsync((byte)'A', Encoding.ASCII.GetBytes(offer.Id));
        Assert.False(receiver.Main.Status.AutoAddEnabled);
        Assert.Single(receiver.Store.Load());
        await PumpAsync(
            () =>
                a.Main.Paths.Length == 2 && c.Main.Paths.Length == 2 && a.Connected && c.Connected,
            a,
            b,
            c
        );
        var ac = Assert.Single(a.Store.Load(), path => path.ExpectedId == c.Id);
        var ca = Assert.Single(c.Store.Load(), path => path.ExpectedId == a.Id);
        Assert.Equal(ac.Bind, ca.Peer);
        Assert.Equal(ac.Peer, ca.Bind);
        Assert.Equal(2, a.Main.Status.Preview!.Directions.Count(d => d.SelectedPath == ac.Path));
        Assert.Equal(2, c.Main.Status.Preview!.Directions.Count(d => d.SelectedPath == ca.Path));
        await PumpAsync(
            () =>
                a.Main.Status.DeviceNames?.GetValueOrDefault(ac.Path) == "HK"
                && c.Main.Status.DeviceNames?.GetValueOrDefault(ca.Path) == "测试机",
            a,
            b,
            c
        );
        await c.ChangeAsync((byte)'M', Encoding.UTF8.GetBytes("|香港新设备"));
        await PumpAsync(
            () => a.Main.Status.DeviceNames?.GetValueOrDefault(ac.Path) == "香港新设备",
            a,
            b,
            c
        );
        var json = JsonSerializer.SerializeToUtf8Bytes(
            a.Main.Status,
            VelaJson.Default.DaemonStatus
        );
        Assert.Equal(
            "香港新设备",
            JsonSerializer.Deserialize(json, VelaJson.Default.DaemonStatus)!.DeviceNames![ac.Path]
        );
        Assert.Contains(ac, a.Store.Load());
        await c.DiscoveryAsync(false);
        Assert.Null(c.Main.Status.DeviceNames);
        Assert.Null(c.Main.Status.SharedDeviceName);
        Assert.Contains(ca, c.Store.Load());
        Assert.True(c.Connected);
    }

    /// <summary>发起方保留上一版确认记录, 在对端上线前已经关闭并重启. 新介绍不必从界面再次接收.</summary>
    /// <returns>同一绑定和标识恢复双向, 对端删除后不再加回.</returns>
    [Fact]
    public async Task SavedPathRecoversWithoutReselectionAndHonorsRemoval()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        await using var a = new Node(A, key);
        await using var b = new Node(B, key);
        await using var c = new Node(C, key);
        await IntroduceAsync(a, b, c);
        var item = Assert.Single(a.Main.Status.Suggestions!);
        await c.DiscoveryAsync(false);
        await a.ChangeAsync((byte)'A', Encoding.ASCII.GetBytes(item.Id));
        var saved = Assert.Single(a.Store.Load(), path => path.ExpectedId == c.Id);
        Assert.Equal("HK", a.Main.Status.DeviceNames![saved.Path]);
        await a.RestartAsync();
        await PumpAsync(() => b.Connected && c.Connected, a, b, c);
        Assert.Single(c.Store.Load());
        Assert.Empty(a.Main.Status.Suggestions!);
        await c.DiscoveryAsync(true);
        await c.RestartAsync();
        await PumpAsync(() => c.Main.Paths.Length == 2 && a.Connected && c.Connected, a, b, c);
        Assert.Contains(saved, a.Store.Load());
        var incoming = Assert.Single(c.Store.Load(), path => path.ExpectedId == a.Id);
        await c.EditAsync(c.Main.Paths.Except([incoming]).ToArray());
        await c.RestartAsync();
        var until = PeerLink.Now + 4_000_000;
        await PumpAsync(() => PeerLink.Now >= until, a, b, c);
        Assert.Single(c.Store.Load());
        Assert.Contains(a.Id.ToString("N"), c.Store.Read().Removed);
        Assert.Equal(0, c.Inbox.PendingCount);
    }

    /// <summary>忽略和关闭发现均会取消已到达但尚未完成的对端邀请, 不会保存半条记录.</summary>
    /// <param name="ignore">忽略该目标或关闭发现.</param>
    /// <returns>被动端释放验证套接字.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecipientCanRevokePendingRequest(bool ignore)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        await using var a = new Node(A, key);
        await using var b = new Node(B, key);
        await using var c = new Node(C, key);
        await IntroduceAsync(a, b, c);
        var item = Assert.Single(c.Main.Status.Suggestions!);
        await a.ChangeAsync(
            (byte)'A',
            Encoding.ASCII.GetBytes(Assert.Single(a.Main.Status.Suggestions!).Id)
        );
        await PumpAsync(() => c.Inbox.PendingCount == 1, a, b, c);
        if (ignore)
            await c.ChangeAsync((byte)'I', Encoding.ASCII.GetBytes(item.Id));
        else
            await c.DiscoveryAsync(false);
        Assert.Equal(0, c.Inbox.PendingCount);
        Assert.Single(c.Store.Load());
        using var released = new UdpClient(PeerPath.Parse(item.Bind));
    }
}
