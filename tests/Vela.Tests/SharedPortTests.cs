using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Vela.Cli;
using Vela.Core;
using Xunit;
using Xunit.Abstractions;

namespace Vela.Tests;

/// <summary>独立真实回环地址模拟失效的专用端口、共享回程和多路径.</summary>
/// <param name="output">只记录合成测量的耗时和计数.</param>
public sealed partial class InvitationTests(ITestOutputHelper output)
{
    private static readonly IPAddress Sink = IPAddress.Parse("127.51.1.99");

    /// <summary>Windows 服务只允许四个槽的精确共享端点文件名, 不扩大到相似文件.</summary>
    [Fact]
    public void SharedPortCacheHasExactWindowsServiceNames()
    {
        if (!OperatingSystem.IsWindows())
            return;
        for (var slot = 1; slot <= 4; slot++)
            Assert.True(WindowsServiceFiles.Shared($"shared-{slot}.json"));
        foreach (
            var other in new[]
            {
                "shared-0.json",
                "shared-5.json",
                "shared-2.json.desktop",
                "shared-3.json.tmp",
            }
        )
            Assert.False(WindowsServiceFiles.Shared(other));
    }

    /// <summary>同一对实际端点上的不同网络独立认证. 普通编辑和退出不重启另一个网络的会话.</summary>
    /// <returns>退网清空旧缓存, 另一网络仍连续测量.</returns>
    [Fact]
    public async Task SharedPortSeparatesNetworksAndRevokesOnlyTheEditedSlot()
    {
        var first = RandomNumberGenerator.GetBytes(32);
        var second = RandomNumberGenerator.GetBytes(32);
        await using var a = new Node(A, first, second);
        await using var b = new Node(B, first, second);
        var ab = new PeerPath("A", "B", "line", $"{A}:49091", $"{B}:49092");
        var other = ab with { Bind = $"{A}:49093", Peer = $"{B}:49094" };
        a.Store.Save([ab]);
        b.Store.Save([ReversePath(ab)]);
        var folder = Path.GetDirectoryName(a.PeerFile)!;
        new PeerStore(folder, 2).Save([other]);
        new PeerStore(Path.GetDirectoryName(b.PeerFile)!, 2).Save([ReversePath(other)]);
        await a.StartAsync(Sink);
        await b.StartAsync();
        var cache = Path.Combine(folder, "shared-1.json");
        await PumpAsync(
            () =>
                File.Exists(cache)
                && a.Connected
                && b.Connected
                && a.Slots[1].Status.Preview!.Directions.All(d => d.SelectedPath == other.Path),
            a,
            b
        );
        var before = a.Slots[1].RecoveryStatus.Recovery![0]!;
        await a.EditAsync([
            ab,
            ab with
            {
                Path = "pending",
                Bind = $"{A}:49095",
                Peer = $"{B}:49096",
            },
        ]);
        await a.ChangeAsync((byte)'L', []);
        Assert.Empty(
            JsonSerializer
                .Deserialize(
                    PrivateFileStore.ReadPrivate(cache, 16384),
                    RoamingJson.Default.SharedCache
                )!
                .Peers
        );
        Assert.Null(a.Main.Status.RoamingPeers);
        await PumpAsync(
            () => a.Slots[1].RecoveryStatus.Recovery![0]!.Received > before.Received + 4,
            a,
            b
        );
        Assert.Equal(before.Promotions, a.Slots[1].RecoveryStatus.Recovery![0]!.Promotions);
        Assert.All(
            a.Slots[1].Status.Preview!.Directions,
            d => Assert.Equal(other.Path, d.SelectedPath)
        );
    }

    /// <summary>后加显式手工授权可优先使用 48971. 删除后管理循环立即收回监听.</summary>
    /// <returns>监听按编辑顺序恢复.</returns>
    [Fact]
    public async Task SharedPortYieldsToExplicitManualBinding()
    {
        await using var a = new Node(A, RandomNumberGenerator.GetBytes(32));
        await a.StartAsync();
        var path = new PeerPath("A", "B", "manual", $"{A}:{PeerInvitation.Port}", $"{B}:49102");
        await a.EditAsync([path]);
        Assert.NotNull(a.Main.InvitationError);
        Assert.True(a.Main.IsLive);
        Assert.Equal(path, Assert.Single(a.Store.Load()));
        await a.EditAsync([]);
        Assert.Null(a.Main.InvitationError);
        Assert.NotNull(a.Inbox.Ready);
    }

    /// <summary>模拟两端从磁盘重启后本机地址变化, 原私网地址无路由, 只能按已验证共享目标找回对方.</summary>
    /// <param name="borrow">需从同一公钥的另一个已授权路径取得候选.</param>
    /// <returns>两端已用新源地址重新完成签名挑战和真实双向测量.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedPortRecoversWhenOnlyTheAlternateIsRoutable(bool borrow)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var movedA = IPAddress.Parse("127.51.2.11");
        var movedB = IPAddress.Parse("127.51.2.12");
        var ab = Simple(A, B, "B");
        var ba = Simple(B, A, "A");
        var extraA = new PeerPath("local", "B", "extra", $"{A}:49071", $"{movedB}:49072");
        var extraB = new PeerPath("local", "A", "extra", $"{B}:49073", $"{movedA}:49074");
        await using var a = new Node(movedA, key);
        await using var b = new Node(movedB, key);
        a.Store.Save(borrow ? [ab, extraA] : [ab]);
        b.Store.Save(borrow ? [ba, extraB] : [ba]);
        using (
            var left = new RoamingStore(
                Path.GetDirectoryName(a.PeerFile)!,
                1,
                a.Id,
                key,
                a.Store.Load()
            )
        )
        using (
            var right = new RoamingStore(
                Path.GetDirectoryName(b.PeerFile)!,
                1,
                b.Id,
                key,
                b.Store.Load()
            )
        )
        {
            foreach (var path in a.Store.Load())
                Assert.True(left.Pin(path, b.Id, right.PublicKey));
            foreach (var path in b.Store.Load())
                Assert.True(right.Pin(path, a.Id, left.PublicKey));
            if (!borrow)
            {
                var endpointA = new IPEndPoint(movedA, PeerInvitation.Port);
                var endpointB = new IPEndPoint(movedB, PeerInvitation.Port);
                left.RememberShared(left.Find(ab)!, endpointB, endpointB);
                right.RememberShared(right.Find(ba)!, endpointA, endpointA);
            }
        }
        await StartMovedAsync(a, movedA, movedB);
        await StartMovedAsync(b, movedB, movedA);
        await PumpAsync(() => a.Connected && b.Connected, a, b);
        foreach (var node in new[] { a, b })
        {
            Assert.Equal(1, node.Main.Status.ReboundPaths);
            Assert.True(node.Main.RecoveryStatus.Recovery![0]!.SignedReceived > 0);
            Assert.True(node.Main.RecoveryStatus.Recovery![0]!.Promotions > 0);
            Assert.False(node.Main.Status.AutoAddEnabled);
            Assert.Equal(0, node.Inbox.PendingCount);
        }

        static async Task StartMovedAsync(Node node, IPAddress current, IPAddress peer)
        {
            await node.StartAsync();
            Assert.True(
                await node.Main.RetryBindingsAsync(
                    ip => ip.Equals(current),
                    target =>
                        target.Address.Equals(peer) && target.Port == PeerInvitation.Port
                            ? current
                            : null
                )
            );
            await node.Inbox.RefreshAsync();
        }
    }

    /// <summary>固定路径不保存从其他路径借来的异址. 删除或重启后均不能复用已经撤销的临时授权.</summary>
    /// <returns>已验证不同公钥、路径删除以及缓存损坏均不能影响原登记.</returns>
    [Fact]
    public async Task SharedPortDoesNotRetainBorrowedOrCorruptHints()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        await using var a = new Node(A, key);
        await using var b = new Node(B, key);
        var ab = new PeerPath("A", "B", "fixed", $"{A}:49081", $"{B}:49082");
        var other = new PeerPath("A", "B", "other", $"{A}:49083", $"{C}:49084");
        string folder = Path.GetDirectoryName(a.PeerFile)!;
        using var right = new RoamingStore(Path.GetDirectoryName(b.PeerFile)!, 1, b.Id, key, []);
        using (var left = new RoamingStore(folder, 1, a.Id, key, [ab, other]))
        {
            Assert.True(left.Pin(ab, b.Id, right.PublicKey));
            Assert.True(left.Pin(other, b.Id, left.PublicKey));
            var pin = left.Find(ab)!;
            Assert.Empty(left.Alternates(pin));
            left.Retain([ab]);
            Assert.True(left.Pin(other, b.Id, right.PublicKey));
            var borrowed = Assert.Single(left.Alternates(pin));
            left.RememberShared(pin, borrowed, borrowed);
            Assert.Null(left.Shared(ab));
            left.Retain([ab]);
            Assert.Empty(left.Alternates(pin));
        }
        PrivateFileStore.Write(
            Path.Combine(folder, "shared-1.json"),
            true,
            s => s.Write("invalid"u8)
        );
        using var restored = new RoamingStore(folder, 1, a.Id, key, [ab]);
        var saved = restored.Find(ab)!;
        Assert.Equal(right.PublicKey, saved.PublicKey);
        Assert.Empty(restored.Alternates(saved));
        Assert.Null(restored.Shared(ab));
    }

    /// <summary>模拟对端出口端口变化, 不可将接收来源直接用于发送. 重启后只有原共享目标可以收件.</summary>
    /// <returns>已证明新端口的签名回程、独立的出站目标和持久缓存可用.</returns>
    [Fact]
    public async Task SharedPortLearnsDistinctSourceAndTargetAndRecoversAfterRestart()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var ab = new PeerPath("A", "B", "manual", $"{A}:49051", $"{B}:49052");
        await using var a = new Node(A, key);
        await using var b = new Node(B, key);
        a.Store.Save([ab]);
        await a.StartAsync();
        var ba = ReversePath(ab);
        var folder = Path.GetDirectoryName(b.PeerFile)!;
        using var store = new RoamingStore(folder, 1, b.Id, key, [ba]);
        using var session = new ProbeSession(
            ba,
            key,
            PeerLink.Now,
            Guid.NewGuid(),
            b.Id,
            store,
            false,
            true
        );
        session.Discovery.Update(true, []);
        using var incoming = new UdpClient(new IPEndPoint(B, PeerInvitation.Port));
        using var first = new UdpClient(new IPEndPoint(B, 0));
        using var second = new UdpClient(new IPEndPoint(B, 0));
        var target = new IPEndPoint(A, PeerInvitation.Port);
        string cache = Path.Combine(Path.GetDirectoryName(a.PeerFile)!, "shared-1.json");
        await RunPeerAsync(
            a,
            session,
            incoming,
            first,
            target,
            () => a.Connected && File.Exists(cache) && store.Find(ba) != null
        );
        AssertCache(first);
        await RunPeerAsync(
            a,
            session,
            incoming,
            second,
            target,
            () => a.Connected && CachedSource() == second.Client.LocalEndPoint!.ToString()
        );
        AssertCache(second);
        Assert.True(a.Main.RecoveryStatus.Recovery![0]!.SignedReceived > 0);
        await a.RestartAsync();
        Assert.False(a.Connected);
        await RunPeerAsync(a, session, incoming, second, target, () => a.Connected);
        AssertCache(second);
        Assert.True(a.Main.RecoveryStatus.Recovery![0]!.SignedReceived > 0);
        Assert.Equal(ab, Assert.Single(a.Store.Load()));
        await a.EditAsync([]);
        Assert.Empty(ReadCache().Peers);
        // 观测来源允许收到限次回程挑战, 未通过它返回报告时不可把质量流发过去.
        foreach (var egress in new[] { first, second })
            while (egress.Available > 0)
                Assert.True(
                    (await egress.ReceiveAsync()).Buffer.Length
                        is ProbeSession.ProofSize
                            or ProbeSession.SignedProofSize
                );

        SharedCache ReadCache() =>
            JsonSerializer.Deserialize(
                PrivateFileStore.ReadPrivate(cache, 16384),
                RoamingJson.Default.SharedCache
            )!;
        string CachedSource() => Assert.Single(ReadCache().Peers).Source;
        void AssertCache(UdpClient sender)
        {
            var saved = Assert.Single(ReadCache().Peers);
            Assert.Equal(incoming.Client.LocalEndPoint!.ToString(), saved.Target);
            Assert.Equal(sender.Client.LocalEndPoint!.ToString(), saved.Source);
            Assert.NotEqual(saved.Target, saved.Source);
        }
    }

    /// <summary>使用实际的通配套接字和仅限回环的已保存授权, 实测内核发件源与路径一致.</summary>
    /// <returns>通配入口关闭并释放.</returns>
    [Fact]
    public async Task SharedPortWildcardSendsOnlyOnTheExpectedLocalRoute()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var peer = new UdpClient(new IPEndPoint(B, 0));
        var local = RoamingRoute.SourceFor((IPEndPoint)peer.Client.LocalEndPoint!)!;
        Assert.True(IPAddress.IsLoopback(local));
        Assert.NotEqual(B, local);
        await using var a = new Node(local, key);
        var path = new PeerPath("A", "B", "right", $"{local}:49061", $"{B}:49062");
        var other = new PeerPath("A", "C", "wrong", $"{C}:49063", $"{B}:49064");
        a.Store.Save([path, other]);
        a.Store.SaveDiscovery(false);
        await a.StartAsync();
        a.Inbox.ReleaseListener();
        await using var wildcard = new InvitationInbox(a.Slots);
        await wildcard.RefreshAsync();
        Assert.Null(a.Main.Status.InvitationError);
        using var session = new ProbeSession(
            ReversePath(path),
            key,
            PeerLink.Now,
            Guid.NewGuid(),
            Guid.NewGuid(),
            sharedPort: true
        );
        var target = new IPEndPoint(local, PeerInvitation.Port);
        await RunPeerAsync(
            a,
            session,
            peer,
            peer,
            target,
            () => a.Main.Status.Preview!.Directions.Count(d => d.SelectedPath == path.Path) == 2
        );
        Assert.Equal(2, a.Main.Status.Preview!.Directions.Count(d => d.SelectedPath == null));
        Assert.Equal(0, a.Main.RecoveryStatus.Recovery![1]!.Promotions);
        Assert.True(a.Main.RecoveryStatus.Recovery![0]!.Promotions > 0);
    }

    /// <summary>在授权的回环对端处理真实挑战和质量消息, 收发可分离为两个端口.</summary>
    /// <param name="node">本机后台.</param>
    /// <param name="session">使用反向授权的对端会话.</param>
    /// <param name="incoming">唯一可接收请求的对端端口.</param>
    /// <param name="sender">实际出口.</param>
    /// <param name="target">被测试的共享监听端点.</param>
    /// <param name="done">本轮达到的条件.</param>
    /// <returns>已观察到满足条件的真实回环通信.</returns>
    private static async Task RunPeerAsync(
        Node node,
        ProbeSession session,
        UdpClient incoming,
        UdpClient sender,
        IPEndPoint target,
        Func<bool> done
    )
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var frame = new byte[ProbeSession.FrameSize];
        long due = 0;
        while (!done())
        {
            while (incoming.Available > 0)
            {
                var packet = await incoming.ReceiveAsync(timeout.Token);
                Assert.Equal(target, packet.RemoteEndPoint);
                var now = PeerLink.Now;
                if (packet.Buffer.Length is ProbeSession.ProofSize or ProbeSession.SignedProofSize)
                {
                    var action = session.CheckPort(
                        packet.Buffer,
                        target.Port,
                        false,
                        now,
                        10,
                        frame,
                        target.Address
                    );
                    if (action.Send)
                        await sender.SendAsync(
                            frame.AsMemory(0, packet.Buffer.Length),
                            target,
                            timeout.Token
                        );
                }
                else if (packet.Buffer.Length == ProbeSession.EnrollmentSize)
                    session.ReadEnrollment(packet.Buffer, now, 10);
                else
                    session.Accept(packet.Buffer, now, 10);
            }
            if (PeerLink.Now >= due)
            {
                var now = PeerLink.Now;
                int length = session.WriteEnrollment(frame, now, 10)
                    ? ProbeSession.EnrollmentSize
                    : session.Write(frame, now, 10);
                if (length > 0)
                    await sender.SendAsync(frame.AsMemory(0, length), target, timeout.Token);
                due = now + 200_000;
            }
            node.Main.Tick();
            await Task.Delay(20, timeout.Token);
        }
    }

    /// <summary>两个后台冷却超过 30 秒, 错开约七个发送节拍, 只恢复共享口仍可相互唤醒.</summary>
    /// <returns>真实回环测试结束且所有监听关闭.</returns>
    [Fact]
    public async Task SharedPortWakesColdPeersWithDisjointBursts()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var ab = new PeerPath("A", "B", "fixed", $"{A}:49031", $"{B}:49032");
        await using var a = new Node(A, key);
        await using var b = new Node(B, key);
        a.Store.Save([ab]);
        b.Store.Save([ReversePath(ab)]);
        a.Store.SaveDiscovery(false);
        b.Store.SaveDiscovery(false);
        await a.StartAsync(Sink);
        a.Inbox.ReleaseListener();
        await b.StartAsync(Sink);
        b.Inbox.ReleaseListener();
        await Task.Delay(31_000);
        Assert.False(a.Connected);
        Assert.False(b.Connected);
        var now = PeerLink.Now;
        await a.Inbox.RefreshAsync();
        await Task.Delay(1400);
        await b.Inbox.RefreshAsync();
        await PumpAsync(() => a.Connected && b.Connected, a, b);
        Assert.Null(a.Main.Status.RoamingPeers);
        Assert.Null(b.Main.Status.RoamingPeers);
        Assert.True(a.Main.RecoveryStatus.Recovery![0]!.Promotions > 0);
        Assert.True(b.Main.RecoveryStatus.Recovery![0]!.Promotions > 0);
        output.WriteLine(
            $"Shared port only, discovery disabled, 31s cold start, 1.4s skew, resumed {(PeerLink.Now - now) / 1000} ms."
        );
    }

    /// <summary>启动冲突不影响已有专用端口. 释放共享口后由管理循环自动恢复, 不重新编辑.</summary>
    /// <returns>端口已释放.</returns>
    [Fact]
    public async Task SharedPortRetriesAfterTemporaryConflict()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var ab = new PeerPath("A", "B", "fixed", $"{A}:49041", $"{B}:49042");
        await using var a = new Node(A, key);
        await using var b = new Node(B, key);
        a.Store.Save([ab]);
        b.Store.Save([ReversePath(ab)]);
        a.Store.SaveDiscovery(false);
        b.Store.SaveDiscovery(false);
        using (var occupied = new UdpClient(new IPEndPoint(A, PeerInvitation.Port)))
        {
            await a.StartAsync(Sink);
            Assert.NotNull(a.Main.Status.InvitationError);
            Assert.NotNull(a.Inbox.Ready);
        }
        await b.StartAsync(Sink);
        await a.Inbox.Ready!.WaitAsync(TimeSpan.FromSeconds(14));
        await a.Inbox.ProcessAsync();
        Assert.Null(a.Main.Status.InvitationError);
        await PumpAsync(() => a.Connected && b.Connected, a, b);
        Assert.Equal(ab, Assert.Single(a.Store.Load()));
    }

    /// <summary>无需预先固定设备. 三个后台、两台对端、同 IP 两条路径均从原始授权在共享口持续测量.</summary>
    /// <returns>链路、测试目录和全部端口已释放.</returns>
    [Fact]
    public async Task SharedPortMeasuresMultipleSavedPeersWithoutDedicatedReturn()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        await using var a = new Node(A, key);
        await using var b = new Node(B, key);
        await using var c = new Node(C, key);
        var ab = new PeerPath("A", "B", "ab", $"{A}:49011", $"{B}:49012");
        var ab2 = new PeerPath("A", "B", "ab2", $"{A}:49013", $"{B}:49014");
        var ac = new PeerPath("A", "C", "ac", $"{A}:49015", $"{C}:49016");
        a.Store.Save([ab, ab2, ac]);
        b.Store.Save([ReversePath(ab), ReversePath(ab2)]);
        c.Store.Save([ReversePath(ac)]);
        using var noReturn = new UdpClient(new IPEndPoint(Sink, 49012));
        long started = PeerLink.Now;
        await a.StartAsync(Sink);
        await b.StartAsync();
        await c.StartAsync();
        Node[] nodes = [a, b, c];
        await PumpAsync(
            () =>
                nodes.All(n =>
                    n.Connected && n.Main.Status.RoamingPeers?.Length == n.Main.Paths.Length
                ),
            nodes
        );
        Assert.True(noReturn.Available > 0);
        foreach (var node in nodes)
        {
            Assert.All(
                node.Main.RecoveryStatus.Recovery!,
                item =>
                {
                    Assert.True(item?.Challenges > 0);
                    Assert.True(item?.Replies > 0);
                    Assert.True(item?.Promotions > 0);
                }
            );
            Assert.Equal(0, node.Inbox.PendingCount);
        }
        var before = Samples();
        Assert.Equal(12, before.Length);
        await PumpAsync(
            () => Samples().Zip(before).All(pair => pair.First >= pair.Second + 4),
            nodes
        );
        output.WriteLine(
            $"UDP {PeerInvitation.Port}, 3 nodes, 3 paths, 12 local directions, {(PeerLink.Now - started) / 1000} ms. Confirmed samples {string.Join(",", before)} -> {string.Join(",", Samples())}"
        );
        Assert.Equal([ab, ab2, ac], a.Store.Load());
        await a.EditAsync([ab2, ac]);
        await PumpAsync(
            () =>
                a.Connected
                && b.Main.Status.Preview!.Directions.All(d => d.SelectedPath == ab2.Path),
            nodes
        );
        await a.EditAsync([ab, ab2, ac]);
        await PumpAsync(
            () => a.Main.Status.RoamingPeers?.Length == 3 && Samples().All(count => count >= 2),
            nodes
        );
        Assert.True(a.Main.RecoveryStatus.Recovery![0]!.Promotions > 0);

        int[] Samples() =>
            nodes
                .SelectMany(n => n.Main.Status.Preview!.Directions)
                .SelectMany(d => d.Candidates)
                .Select(c => c.Samples - (int)Math.Round(c.Samples * (c.LossPercent ?? 100) / 100))
                .ToArray();
    }

    /// <summary>回环地址上的反向手工路径使用完全相同的端点和方向凭据.</summary>
    /// <param name="path">当前手工路径.</param>
    /// <returns>对端授权.</returns>
    private static PeerPath ReversePath(PeerPath path) =>
        new(path.Remote, path.Local, path.Path, path.Peer, path.Bind);

    /// <summary>关闭发现时仅处理现存授权. 错网、错误地址和仅收到质量包不能通过共享回程验证.</summary>
    /// <returns>手工路径撤销后可立即重新独占共享端口.</returns>
    [Fact]
    public async Task SharedPortRejectsWrongNetworkUnknownSourceAndOneWayTraffic()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var path = new PeerPath("A", "B", "fixed", $"{A}:49021", $"{B}:49022");
        await using var a = new Node(A, key);
        a.Store.Save([path]);
        a.Store.SaveDiscovery(false);
        await a.StartAsync();
        using var peer = new UdpClient(new IPEndPoint(B, PeerInvitation.Port));
        using var stranger = new UdpClient(new IPEndPoint(C, PeerInvitation.Port));
        using var wrong = new ProbeSession(
            ReversePath(path),
            RandomNumberGenerator.GetBytes(32),
            PeerLink.Now,
            Guid.NewGuid(),
            Guid.NewGuid(),
            sharedPort: true
        );
        using var valid = new ProbeSession(
            ReversePath(path),
            key,
            PeerLink.Now,
            Guid.NewGuid(),
            Guid.NewGuid(),
            sharedPort: true
        );
        var target = new IPEndPoint(A, PeerInvitation.Port);
        var frame = new byte[ProbeSession.FrameSize];
        for (var i = 0; i < 4; i++)
        {
            await peer.SendAsync(frame.AsMemory(0, wrong.Write(frame, PeerLink.Now, 10)), target);
            var size = valid.Write(frame, PeerLink.Now, 10);
            await stranger.SendAsync(frame.AsMemory(0, size), target);
            frame[size - 1] ^= 1;
            await peer.SendAsync(frame.AsMemory(0, size), target);
            await Task.Delay(100);
        }
        Assert.Equal(0, a.Main.RecoveryStatus.Recovery![0]!.Challenges);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var initial = await peer.ReceiveAsync(timeout.Token);
        Assert.Equal(target, initial.RemoteEndPoint);
        Assert.Equal(ProbeSession.BaseSize, initial.Buffer.Length);
        for (int i = 0; i < 8; i++)
        {
            await peer.SendAsync(frame.AsMemory(0, valid.Write(frame, PeerLink.Now, 10)), target);
            await Task.Delay(200);
            a.Main.Tick();
        }
        var recovery = Assert.Single(a.Main.RecoveryStatus.Recovery!)!;
        Assert.True(recovery.Challenges > 0);
        Assert.Equal(0, recovery.Promotions);
        Assert.False(a.Connected);
        Assert.Null(a.Main.Status.RoamingPeers);
        Assert.Null(a.Main.Status.VerifiedEndpoints);
        Assert.Null(a.Main.InvitationError);
        Assert.Equal(0, a.Inbox.PendingCount);
        await a.EditAsync([]);
        using var released = new UdpClient(target);
    }
}
