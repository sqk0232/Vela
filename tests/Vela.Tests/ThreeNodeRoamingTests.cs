using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Vela.Cli;
using Vela.Core;
using Xunit;

namespace Vela.Tests;

public sealed partial class InvitationTests
{
    /// <summary>签名文件损坏时后台与原始授权保持可用, 不换址也不重置身份.</summary>
    [Fact]
    public async Task RoamingCorruptIdentityCannotReplaceAuthorizedPaths()
    {
        await using var node = new Node(A, RandomNumberGenerator.GetBytes(32));
        var path = Simple(A, B, "B");
        node.Store.Save([path]);
        var file = Path.Combine(Path.GetDirectoryName(node.PeerFile)!, "roaming-1.json");
        PrivateFileStore.Write(file, true, stream => stream.Write("invalid"u8));
        await node.StartAsync();
        Assert.True(node.Main.Status.Running);
        Assert.True(node.Main.IsLive);
        Assert.True(await node.Main.RetryBindingsAsync(ip => ip.Equals(C), _ => C));
        Assert.Equal(1, node.Main.Status.WaitingPaths);
        Assert.Null(node.Main.Status.RoamingPeers);
        Assert.Equal(path, Assert.Single(node.Store.Load()));
        Assert.Equal("invalid", File.ReadAllText(file));
    }

    /// <summary>固定手填 B-C 仍能介绍 A. B 到 A 的旧地址已失效, 只能从 C 取到新的线索.</summary>
    [Fact]
    public async Task FixedDirectMayIntroduceRoamingPeersWithoutMovingItsOwnBinding()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var oldB = IPAddress.Parse("127.53.2.22");
        // 模拟 DHCP 将 B 先前的地址租给 A. 只能联系新目标, 不可把本机当作对端.
        var movedA = oldB;
        var ab = Simple(A, oldB, "B");
        var ba = Simple(oldB, A, "A");
        var bc = Simple(B, C, "C") with { Path = "fixed" };
        var cb = Simple(C, B, "B") with { Path = "fixed" };
        await using var a = new Node(A, key);
        await using var b = new Node(B, key);
        await using var c = new Node(C, key);
        a.Store.Save([ab, Simple(A, C, "C")]);
        b.Store.Save([ba, bc]);
        c.Store.Save([Simple(C, A, "A"), cb]);
        await a.StartAsync();
        await b.StartAsync();
        await c.StartAsync();
        Node[] nodes = [a, b, c];
        await PumpAsync(
            () => nodes.All(n => n.Connected && n.Main.Status.RoamingPeers?.Length == 2),
            nodes
        );
        Assert.True(await a.Main.RetryBindingsAsync(_ => false, _ => null));
        Assert.True(await b.Main.RetryBindingsAsync(ip => ip.Equals(B), _ => null));
        Assert.Equal(1, b.Main.Status.WaitingPaths);
        Assert.True(
            await a.Main.RetryBindingsAsync(
                ip => ip.Equals(movedA),
                target => target.Address.Equals(C) ? movedA : null
            )
        );
        var limit = PeerLink.Now + 12_000_000;
        while (
            !a.Connected
            || !b.Connected
            || a.Main.Status.VerifiedEndpoints?.Count != 1
            || b.Main.Status.VerifiedEndpoints?.Count != 1
        )
        {
            foreach (var node in nodes)
                node.Main.Tick();
            if (a.Main.Status.WaitingPaths > 0)
                await a.Main.RetryBindingsAsync(
                    ip => ip.Equals(movedA),
                    target => target.Address.Equals(C) || target.Address.Equals(B) ? movedA : null
                );
            if (b.Main.Status.WaitingPaths > 0)
                await b.Main.RetryBindingsAsync(
                    ip => ip.Equals(B),
                    target => target.Address.Equals(movedA) ? B : null
                );
            Assert.True(PeerLink.Now < limit);
            await Task.Delay(50);
        }
        Assert.Equal(bc, b.Main.Paths[1]);
        Assert.Equal(cb, c.Main.Paths[1]);
        Assert.False(b.Main.Status.VerifiedEndpoints!.ContainsKey("fixed"));
        Assert.False(c.Main.Status.VerifiedEndpoints!.ContainsKey("fixed"));
        Assert.True(await b.Main.RetryBindingsAsync(_ => false, _ => null));
        await b.EditAsync([bc]);
        Assert.Contains(a.Id.ToString("N"), b.Store.Read().Removed);
        Assert.DoesNotContain(ba, b.Store.Load());
    }

    /// <summary>两台已保存的设备同时失去原地址, 只能经未换址的共同邻居取得线索. 邻居离线后仍能直连并独立重启.</summary>
    /// <returns>三台隔离后台及占用旧地址的空套接字均已释放.</returns>
    [Fact]
    public async Task ThreeNodeRoamingRecoversTwoMovedPeersWithoutAutoAdd()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var movedA = IPAddress.Parse("127.52.1.21");
        var movedB = IPAddress.Parse("127.53.1.22");
        var ab = Simple(A, B, "B");
        var ac = Simple(A, C, "C");
        var ba = Simple(B, A, "A");
        var bc = Simple(B, C, "C");
        var ca = Simple(C, A, "A");
        var cb = Simple(C, B, "B");
        await using var a = new Node(A, key);
        await using var b = new Node(B, key);
        a.Store.Save([ab, ac]);
        b.Store.Save([ba, bc]);
        await using (var c = new Node(C, key))
        {
            c.Store.Save([ca, cb]);
            await a.StartAsync();
            await b.StartAsync();
            await c.StartAsync();
            Node[] nodes = [a, b, c];
            await PumpAsync(
                () => nodes.All(n => n.Connected && n.Main.Status.RoamingPeers?.Length == 2),
                nodes
            );
            foreach (var node in nodes)
            {
                Assert.Null(node.Main.Status.VerifiedEndpoints);
                Assert.False(node.Main.Status.AutoAddEnabled);
            }

            await Task.WhenAll(DisconnectAsync(a), DisconnectAsync(b));
            Assert.Null(a.Main.Status.VerifiedEndpoints);
            Assert.Null(b.Main.Status.VerifiedEndpoints);
            await ReconnectAsync(c);
            AssertSaved(c, ca, cb);
        }

        // C 已释放. 新增的有效收发样本排除旧快照和经 C 转发造成的假阳性.
        var before = DirectSamples();
        Assert.Equal(4, before.Length);
        Assert.All(before, count => Assert.True(count >= 2));
        await PumpAsync(
            () =>
                DirectSamples() is { Length: 4 } current
                && current.Zip(before).All(pair => pair.First >= pair.Second + 3),
            a,
            b
        );

        // 回环地址无法真正从操作系统移除. 每台从磁盘重建后立即挂起, 两个旧地址不同时在线.
        await Task.WhenAll(DisconnectAsync(a), DisconnectAsync(b));
        foreach (var node in new[] { a, b })
        {
            await node.RestartAsync();
            await DisconnectAsync(node);
        }
        Assert.True(Verified(a, ab, movedB) && Verified(b, ba, movedA));
        await ReconnectAsync(null);

        // 简易路径双方端口和路径名相同. 扣除窗口中的丢包, 只计实际收到的样本.
        int[] DirectSamples() =>
            new[] { a, b }
                .SelectMany(node => node.Main.Status.Preview!.Directions)
                .Where(d => d.SelectedPath == ab.Path)
                .Select(d => Assert.Single(d.Candidates))
                .Select(p => p.Samples - (int)Math.Round(p.Samples * p.LossPercent!.Value / 100))
                .ToArray();

        async Task ReconnectAsync(Node? introducer)
        {
            // 四个旧端口只收不发, 不存在经旧会话或旧地址完成认证的通路.
            using var oldAB = new UdpClient(PeerPath.Parse(ab.Bind));
            using var oldAC = new UdpClient(PeerPath.Parse(ac.Bind));
            using var oldBA = new UdpClient(PeerPath.Parse(ba.Bind));
            using var oldBC = new UdpClient(PeerPath.Parse(bc.Bind));
            await using var inboxA = new InvitationInbox(a.Slots, movedA);
            await using var inboxB = new InvitationInbox(b.Slots, movedB);
            await Task.WhenAll(
                BindAsync(a, movedA, movedB, inboxA),
                BindAsync(b, movedB, movedA, inboxB)
            );
            Assert.Equal(introducer is null ? 2 : 1, a.Main.Status.ReboundPaths);
            Assert.Equal(introducer is null ? 2 : 1, b.Main.Status.ReboundPaths);
            var until = PeerLink.Now + 12_000_000;
            while (true)
            {
                await AdvanceAsync(a, inboxA);
                await AdvanceAsync(b, inboxB);
                if (introducer is not null)
                {
                    await AdvanceAsync(introducer, introducer.Inbox);
                    if (a.Main.Status.WaitingPaths > 0)
                        await BindAsync(a, movedA, movedB, inboxA);
                    if (b.Main.Status.WaitingPaths > 0)
                        await BindAsync(b, movedB, movedA, inboxB);
                }
                if (
                    Verified(a, ab, movedB)
                    && Verified(b, ba, movedA)
                    && DirectSamples().Length == 4
                    && (
                        introducer is null
                        || a.Connected
                            && b.Connected
                            && introducer.Connected
                            && Verified(introducer, ca, movedA)
                            && Verified(introducer, cb, movedB)
                    )
                )
                    break;
                Assert.True(
                    PeerLink.Now < until,
                    $"A={Describe(a)}, B={Describe(b)}, C={Describe(introducer)}"
                );
                await Task.Delay(25);
            }
            Assert.Equal(0, oldAB.Available);
            Assert.Equal(0, oldBA.Available);
            Assert.Single(a.Main.Status.VerifiedEndpoints!);
            Assert.Single(b.Main.Status.VerifiedEndpoints!);
            AssertSaved(a, ab, ac);
            AssertSaved(b, ba, bc);
        }

        static async Task DisconnectAsync(Node node)
        {
            Assert.True(await node.Main.RetryBindingsAsync(_ => false, _ => null));
            await node.Inbox.RefreshAsync();
            node.Inbox.ReleaseListener();
            Assert.Equal(2, node.Main.Status.WaitingPaths);
            Assert.False(node.Main.IsLive);
        }

        static async Task BindAsync(
            Node node,
            IPAddress local,
            IPAddress movedPeer,
            InvitationInbox inbox
        )
        {
            // 只允许 C 和新直连地址. 旧私网目标没有出站路由, 不能先在新源上绑定再等介绍.
            if (
                await node.Main.RetryBindingsAsync(
                    ip => ip.Equals(local),
                    peer => peer.Address.Equals(movedPeer) || peer.Address.Equals(C) ? local : null
                )
            )
                await inbox.RefreshAsync();
        }

        static async Task AdvanceAsync(Node node, InvitationInbox inbox)
        {
            if (inbox.Ready?.IsCompleted == true)
                await inbox.ProcessAsync();
            node.Main.Tick();
            Assert.Null(node.Main.InvitationError);
            var status = node.Main.Status;
            Assert.False(status.AutoAddEnabled);
            Assert.Empty(status.Suggestions!);
            Assert.Equal(2, node.Main.Paths.Length);
            Assert.Equal(0, inbox.PendingCount);
        }

        static bool Verified(Node node, PeerPath path, IPAddress peer) =>
            node.Main.Status.VerifiedEndpoints?.GetValueOrDefault(path.Path)
            == new IPEndPoint(peer, PeerPath.Parse(path.Peer).Port).ToString();

        static void AssertSaved(Node node, params PeerPath[] saved)
        {
            Assert.Equal(saved, node.Store.Load());
            Assert.Equal(saved, node.Main.Paths);
            Assert.Equal(4, node.Main.Status.Preview!.Directions.Length);
            Assert.Equal(saved.Select(path => path.Path), node.Main.Status.RoamingPeers!);
            Assert.Equal((true, false), node.Store.DiscoverySettings());
        }

        static string Describe(Node? node) =>
            node is null
                ? "离线"
                : $"{node.Connected}, {string.Join(",", node.Main.Status.VerifiedEndpoints?.Values.ToArray() ?? [])}";
    }
}
