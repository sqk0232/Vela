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
    private static readonly IPAddress Drop = IPAddress.Parse("127.51.1.90");

    /// <summary>占用本测试私有的共享端口. 所有用户端点、丢包地址与签名存储均限于本组实例.</summary>
    /// <param name="address">本机回环地址.</param>
    private sealed class Busy(IPAddress address) : IDisposable
    {
        private readonly UdpClient _udp = new(new IPEndPoint(address, 0));

        /// <summary>操作系统动态分配的端口.</summary>
        internal int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

        /// <summary>释放本次冲突模拟.</summary>
        public void Dispose() => _udp.Dispose();
    }

    /// <summary>模拟已从其他入口保存的推荐 A-B 与手工 B-C, 所有专口仅发往独立的回环地址.</summary>
    /// <param name="a">只连接中间设备的工作站.</param>
    /// <param name="b">同时连接两端的介绍者.</param>
    /// <param name="c">尚未获准直接连接工作站的设备.</param>
    /// <param name="key">本测试的网络凭据.</param>
    /// <param name="translated">为回环地址转换准备可独立换源的固定身份.</param>
    private static void SeedBridge(Node a, Node b, Node c, byte[] key, bool translated = false)
    {
        var ab = new PeerPath(
            "Desk",
            "HK",
            "auto-" + b.Id.ToString("N")[..16],
            $"{A}:35191",
            $"{B}:35192",
            b.Id
        );
        var ba = new PeerPath(
            "HK",
            "Desk",
            "auto-" + a.Id.ToString("N")[..16],
            ab.Peer,
            ab.Bind,
            a.Id
        );
        var bc = translated
            ? new PeerPath(
                "HK",
                "LOS",
                "auto-" + c.Id.ToString("N")[..16],
                "127.51.1.85:35193",
                $"{C}:35194",
                c.Id
            )
            : new PeerPath("HK", "LOS", "west", $"{B}:35193", $"{C}:35194");
        var cb = translated
            ? new PeerPath("LOS", "HK", "auto-" + b.Id.ToString("N")[..16], bc.Peer, bc.Bind, b.Id)
            : new PeerPath("LOS", "HK", "east", bc.Peer, bc.Bind);
        a.Store.Save([ab]);
        b.Store.Save([ba, bc]);
        c.Store.Save([cb]);
        using var left = new RoamingStore(Path.GetDirectoryName(a.PeerFile)!, 1, a.Id, key, [ab]);
        using var center = new RoamingStore(
            Path.GetDirectoryName(b.PeerFile)!,
            1,
            b.Id,
            key,
            [ba, bc]
        );
        Assert.True(left.Pin(ab, b.Id, center.PublicKey));
        Assert.True(center.Pin(ba, a.Id, left.PublicKey));
        if (translated)
        {
            using var right = new RoamingStore(
                Path.GetDirectoryName(c.PeerFile)!,
                1,
                c.Id,
                key,
                [cb]
            );
            Assert.True(center.Pin(bc, c.Id, right.PublicKey));
            Assert.True(right.Pin(cb, b.Id, center.PublicKey));
        }
    }

    /// <summary>实际网络槽、端口和管理调度. 超时输出只含合成设备的协议状态.</summary>
    /// <param name="done">真实数据检查.</param>
    /// <param name="nodes">本次测试节点.</param>
    private static async Task AwaitBridgeAsync(Func<bool> done, params Node[] nodes)
    {
        var until = PeerLink.Now + 24_000_000;
        while (!done())
        {
            foreach (var node in nodes)
            {
                if (node.Inbox.Ready?.IsCompleted == true)
                    await node.Inbox.ProcessAsync();
                node.Main.Tick();
            }
            if (PeerLink.Now > until)
                Assert.Fail(
                    string.Join(
                        " | ",
                        nodes.Select(n =>
                            string.Join(
                                "/",
                                n.Main.Measurements.Transports()
                                    .Select(t => t.Selected ?? t.TcpState)
                            )
                            + $" pins={n.Main.Status.RoamingPeers?.Length} offers={string.Join(',', n.Main.ReadStatus(true).Suggestions!.Select(s => s.DeviceName + "/" + s.SourceReading?.Protocol))} pending={n.Inbox.PendingCount} edges={n.Main.Status.Preview?.RemoteLinks?.Length}"
                        )
                    )
                );
            await Task.Delay(40);
        }
    }

    /// <summary>验证同网双方均未开启自动添加时只展示. 单侧发起后从签名、落盘、重新加载到实际拓扑互证.</summary>
    /// <param name="ab">工作站到中间节点是否仅 TCP.</param>
    /// <param name="bc">中间节点到目标是否仅 TCP.</param>
    /// <param name="manual">是否手动确认, 另一端始终不开自动添加.</param>
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    public async Task DiscoveryAcrossTransports(bool ab, bool bc, bool manual)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var pa = new Busy(A);
        using var pb = new Busy(B);
        using var pc = new Busy(C);
        await using var a = new Node(A, key, RandomNumberGenerator.GetBytes(32));
        await using var b = new Node(B, key);
        await using var c = new Node(C, key);
        SeedBridge(a, b, c, key);
        using var forwarding = new CancellationTokenSource();
        var pump =
            ab && bc
                ? Task.CompletedTask
                : ForwardGatewayAsync(ab ? 35193 : 35191, ab ? B : A, ab ? C : B, forwarding.Token);
        await a.StartAsync(Drop, pa.Port);
        await b.StartAsync(Drop, pb.Port);
        await c.StartAsync(Drop, pc.Port);
        try
        {
            Node[] nodes = [a, b, c];
            Assert.All(nodes, n => Assert.NotNull(n.Main.InvitationError));
            var protocol = bc ? "TCP" : "UDP";
            await AwaitBridgeAsync(
                () =>
                    a.Main.ReadStatus(true).Suggestions
                        is [{ DeviceName: "LOS", SourceReading: { RttMs: >= 0 } source }]
                    && source.Protocol == protocol
                    && c.Main.Status.Suggestions is [{ DeviceName: "Desk" }],
                nodes
            );
            Assert.Equal(ab ? "TCP" : "UDP", a.Main.Measurements.Transports()[0].Selected);
            Assert.Equal(protocol, c.Main.Measurements.Transports()[0].Selected);
            Assert.Empty(a.Slots[1].Status.Suggestions!);
            Assert.Null(a.Main.Status.Preview!.RemoteLinks);
            Assert.Equal(0, a.Inbox.PendingCount + c.Inbox.PendingCount);
            var offer = Assert.Single(a.Main.Status.Suggestions!);
            Assert.Null(offer.SourceReading);
            Assert.DoesNotContain(
                "sourceReading",
                JsonSerializer.Serialize(a.Main.Status, VelaJson.Default.DaemonStatus)
            );
            if (manual)
                await a.ChangeAsync((byte)'A', Encoding.ASCII.GetBytes(offer.Id));
            else
                await a.AutoAddAsync(true);
            bool Ready() =>
                nodes.All(n =>
                    n.Main.Paths.Length == 2
                    && n.Main.Status.RoamingPeers?.Length == 2
                    && n.Main.Measurements.Transports().All(t => t.Selected is not null)
                ) && a.Main.Status.Preview?.RemoteLinks is { Length: 1 };
            await AwaitBridgeAsync(Ready, nodes);
            Assert.False(c.Main.Status.AutoAddEnabled);
            Assert.Empty(c.Main.Status.Suggestions!);
            var ac = Assert.Single(a.Store.Load(), p => p.ExpectedId == c.Id);
            var ca = Assert.Single(c.Store.Load(), p => p.ExpectedId == a.Id);
            Assert.Equal(ac.Peer, ca.Bind);
            Assert.Equal(ca.Peer, ac.Bind);
            var edge = Assert.Single(a.Main.Status.Preview!.RemoteLinks!);
            Assert.Equal("HK", edge.From);
            Assert.Equal(ac.Remote, edge.To);
            foreach (var sample in new[] { edge.Forward, edge.Reverse })
            {
                Assert.True(sample.RttMs is >= 0);
                Assert.Equal(bc ? "tcp" : "ready", sample.State);
                if (bc)
                {
                    Assert.Null(sample.LossPercent);
                    Assert.Null(sample.JitterMs);
                    Assert.Null(sample.Score);
                }
            }
            Assert.Null(a.Main.Status.Preview.RouteSuggestions);
            if (ab && bc)
            {
                foreach (var node in nodes)
                {
                    Assert.All(
                        node.Main.Measurements.Transports(),
                        t =>
                        {
                            Assert.False(t.UdpAvailable);
                            Assert.True(t.TcpRttMs is >= 0);
                        }
                    );
                    Assert.All(
                        node.Main.Status.Preview!.Directions,
                        d => Assert.Null(d.SelectedPath)
                    );
                }
                await a.RestartAsync(Drop, pa.Port);
                await c.RestartAsync(Drop, pc.Port);
                await AwaitBridgeAsync(Ready, nodes);
                Assert.Equal(ac, Assert.Single(a.Store.Load(), p => p.ExpectedId == c.Id));
                Assert.Equal(ca, Assert.Single(c.Store.Load(), p => p.ExpectedId == a.Id));
                await c.DiscoveryAsync(false);
                await AwaitBridgeAsync(
                    () => nodes.All(n => n.Main.Status.Preview!.RemoteLinks is null),
                    nodes
                );
                Assert.All(a.Main.Measurements.Transports(), t => Assert.Equal("TCP", t.Selected));
            }
        }
        finally
        {
            forwarding.Cancel();
            await pump;
        }
    }

    /// <summary>只转递本测试的一条真实回环 TCP 连接. 监听地址、转发源地址、工作站绑定互不相同.</summary>
    private sealed class TcpRelay : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _pump;
        private int _responses;

        /// <summary>最后一次成功转递时工作站实际使用的源地址.</summary>
        internal IPAddress? Origin { get; private set; }

        /// <summary>收到服务器新数据的次数, 用来区分活动测量与缓存.</summary>
        internal int Responses => Volatile.Read(ref _responses);

        /// <summary>启动受限的回环转发.</summary>
        /// <param name="external">仅限回环的原授权地址.</param>
        /// <param name="internalAddress">当前实际绑定.</param>
        internal TcpRelay(IPEndPoint external, IPAddress internalAddress)
        {
            Assert.True(
                IPAddress.IsLoopback(external.Address) && IPAddress.IsLoopback(internalAddress)
            );
            _pump = RunAsync(external, new(internalAddress, external.Port), _stop.Token);
        }

        /// <summary>每次转递均从独立的第三个回环 IP 发起连接. 仅转发字节, 不解析协议.</summary>
        /// <param name="external">本回环入口.</param>
        /// <param name="target">本次固定目标.</param>
        /// <param name="token">测试结束信号.</param>
        /// <returns>本次监听已释放.</returns>
        private async Task RunAsync(IPEndPoint external, IPEndPoint target, CancellationToken token)
        {
            using var listener = new TcpListener(external) { ExclusiveAddressUse = true };
            listener.Start();
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var source = await listener.AcceptTcpClientAsync(token);
                    using var sink = new TcpClient(
                        new IPEndPoint(IPAddress.Parse("127.51.1.86"), 0)
                    );
                    await sink.ConnectAsync(target, token);
                    Origin = ((IPEndPoint)source.Client.RemoteEndPoint!).Address;
                    using var connection = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var up = source.GetStream().CopyToAsync(sink.GetStream(), connection.Token);
                    var down = ForwardAsync(sink.GetStream(), source.GetStream(), connection.Token);
                    await Task.WhenAny(up, down);
                    connection.Cancel();
                    await Task.WhenAll(up, down);
                }
                catch (Exception error)
                    when (error is IOException or SocketException or OperationCanceledException)
                {
                    // 临时首配退出和目标重启时回收本次转发, 等待下一条真实连接.
                }
            }
        }

        /// <summary>对实际收到的服务端返回数据计数.</summary>
        /// <param name="input">目标回复.</param>
        /// <param name="output">工作站连接.</param>
        /// <param name="token">当前转递已结束.</param>
        /// <returns>返回通道已断开.</returns>
        private async Task ForwardAsync(
            NetworkStream input,
            NetworkStream output,
            CancellationToken token
        )
        {
            var buffer = new byte[2048];
            while (await input.ReadAsync(buffer, token) is > 0 and var length)
            {
                await output.WriteAsync(buffer.AsMemory(0, length), token);
                Interlocked.Increment(ref _responses);
            }
        }

        /// <summary>关闭本次监听及其独占的转发连接.</summary>
        /// <returns>本测试的转发资源已回收.</returns>
        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await _pump;
            _stop.Dispose();
        }
    }

    /// <summary>工作站换源后只接受新绑定的推荐. 介绍者仍记着旧地址时, 重新取得介绍后双方仍须直接完成签名和实测.</summary>
    /// <param name="translated">同时模拟第三个 NAT 源地址和已有未认证路径重载.</param>
    /// <returns>三台隔离后台均已释放.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReboundSuggestionUsesCurrentBindingAndRejectsOldConfirmation(bool translated)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var moved = IPAddress.Parse("127.51.1.82");
        using var pa = new Busy(A);
        using var pb = new Busy(B);
        using var pc = new Busy(C);
        await using var a = new Node(A, key);
        await using var b = new Node(B, key);
        await using var c = new Node(C, key);
        SeedBridge(a, b, c, key, translated);
        await a.StartAsync(Drop, pa.Port);
        await b.StartAsync(Drop, pb.Port);
        await c.StartAsync(Drop, pc.Port);
        var center = IPAddress.Parse("127.51.1.83");
        var server = IPAddress.Parse("127.51.1.84");
        if (translated)
        {
            Assert.True(await b.Main.RetryBindingsAsync(ip => !ip.Equals(B), _ => center));
            Assert.True(await c.Main.RetryBindingsAsync(ip => !ip.Equals(C), _ => server));
        }
        await using var hk = translated ? new TcpRelay(new(B, 35192), center) : null;
        Node[] nodes = [a, b, c];
        await AwaitBridgeAsync(() => a.Main.Status.Suggestions is [{ DeviceName: "LOS" }], nodes);
        var original = Assert.Single(a.Store.Load());
        var old = Assert.Single(a.Main.Status.Suggestions!);
        Assert.True(await a.Main.RetryBindingsAsync(ip => ip.Equals(moved), _ => moved));
        await AwaitBridgeAsync(() => a.Main.Status.Suggestions is [{ DeviceName: "LOS" }], nodes);
        Assert.Equal(1, a.Main.Status.ReboundPaths);
        Assert.Equal("TCP", Assert.Single(a.Main.Measurements.Transports()).Selected);
        var current = Assert.Single(a.Main.Status.Suggestions!);
        Assert.Equal(moved, PeerPath.Parse(current.Bind).Address);
        Assert.Equal(old.Peer, current.Peer);
        Assert.NotEqual(old.Id, current.Id);
        var stale = await a.Main.UpdateNetworkAsync(
            Encoding.ASCII.GetBytes($"A{a.Main.Status.NetworkRevision:N}{old.Id}")
        );
        Assert.Contains("来源已失效", stale);
        Assert.Equal(original, Assert.Single(a.Store.Load()));
        await a.ChangeAsync((byte)'A', Encoding.ASCII.GetBytes(current.Id));
        var saved = Assert.Single(a.Store.Load(), path => path.ExpectedId == c.Id);
        Assert.Equal(current.Bind, saved.Bind);
        Assert.Equal(original, a.Store.Load()[0]);
        Assert.Empty(a.Main.Status.Suggestions!);
        Assert.Equal(current.Id, Assert.Single(a.Main.Recoverable()).Id);
        Assert.Single(a.Store.Read().PendingKeys!);
        Assert.Single(c.Store.Load());
        Assert.DoesNotContain(saved.Path, a.Main.Status.RoamingPeers!);
        Assert.Null(a.Main.Measurements.Transports()[1].Selected);
        if (translated)
        {
            Assert.Equal(moved, hk!.Origin);
            await a.RestartAsync(Drop, pa.Port);
            Assert.True(await a.Main.RetryBindingsAsync(ip => ip.Equals(moved), _ => moved));
            Assert.Equal(saved, Assert.Single(a.Store.Load(), path => path.ExpectedId == c.Id));
        }
        await using var la = translated ? new TcpRelay(PeerPath.Parse(saved.Peer), server) : null;
        bool Verified() =>
            new[] { a, c }.All(n =>
                n.Main.Paths.Length == 2
                && n.Main.Status.RoamingPeers?.Length == 2
                && n.Main.Measurements.Transports()[1] is { Selected: "TCP", TcpRttMs: >= 0 }
            );
        await AwaitBridgeAsync(Verified, nodes);
        var reverse = Assert.Single(c.Store.Load(), path => path.ExpectedId == a.Id);
        Assert.Equal(A, PeerPath.Parse(reverse.Peer).Address);
        Assert.Null(a.Store.Read().PendingKeys);
        Assert.Equal(saved, Assert.Single(a.Store.Load(), path => path.ExpectedId == c.Id));
        Assert.All(nodes, n => Assert.False(n.Main.Status.AutoAddEnabled));
        Assert.Null(c.Main.Status.VerifiedEndpoints);
        if (translated)
        {
            Assert.Equal(moved, la!.Origin);
            var previous = la.Responses;
            await AwaitBridgeAsync(() => la.Responses >= previous + 8 && Verified(), nodes);
        }
        await b.DiscoveryAsync(false);
        await a.DiscoveryAsync(false);
        await c.DiscoveryAsync(false);
        await c.RestartAsync(Drop, pc.Port);
        await AwaitBridgeAsync(() => a.Main.Measurements.Transports()[1].Selected is null, a, c);
        await a.RestartAsync(Drop, pa.Port);
        await AwaitBridgeAsync(Verified, a, c);
        Assert.Equal(reverse, Assert.Single(c.Store.Load(), path => path.ExpectedId == a.Id));
        Assert.Equal(saved, Assert.Single(a.Store.Load(), path => path.ExpectedId == c.Id));
        Assert.All(new[] { a, c }, n => Assert.False(n.Main.Status.DiscoveryEnabled));
        Assert.Null(c.Main.Status.VerifiedEndpoints);
    }

    /// <summary>旧版只保存了换源后的预期路径, 无公钥限制且尚未登记. 新介绍到达后直接恢复, 全程不再发添加命令.</summary>
    /// <returns>双方各保留一条新路径, 原授权不变并清除临时公钥约束.</returns>
    [Fact]
    public async Task OldUnverifiedPathRecoversFromFreshSignedIntroduction()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var moved = IPAddress.Parse("127.51.1.82");
        using var pa = new Busy(A);
        using var pb = new Busy(B);
        using var pc = new Busy(C);
        await using var a = new Node(A, key);
        await using var b = new Node(B, key);
        await using var c = new Node(C, key);
        SeedBridge(a, b, c, key);
        var original = Assert.Single(a.Store.Load());
        var saved = Discovery
            .Suggest(
                original with
                {
                    Bind = $"{moved}:35191",
                },
                new(c.Id, $"{C}:35194"),
                a.Id,
                HMACSHA256.HashData(key, "Vela/direct/1"u8)
            )
            .ToPath(original.Local);
        a.Store.Save([original, saved]);
        Assert.StartsWith("[", File.ReadAllText(a.PeerFile));
        Assert.Null(a.Store.Read().PendingKeys);
        await a.StartAsync(Drop, pa.Port);
        Assert.True(await a.Main.RetryBindingsAsync(ip => ip.Equals(moved), _ => moved));
        Assert.DoesNotContain(saved.Path, a.Main.Status.RoamingPeers!);
        Assert.Single(c.Store.Load());
        await b.StartAsync(Drop, pb.Port);
        await c.StartAsync(Drop, pc.Port);
        Node[] nodes = [a, b, c];
        await AwaitBridgeAsync(() => a.Inbox.PendingCount > 0, nodes);
        Assert.Single(a.Store.Read().PendingKeys!);
        await AwaitBridgeAsync(
            () =>
                new[] { a, c }.All(n =>
                    n.Main.Status.RoamingPeers?.Length == 2
                    && n.Main.Measurements.Transports()[1] is { Selected: "TCP", TcpRttMs: >= 0 }
                ),
            nodes
        );
        Assert.Equal(new[] { original, saved }, a.Store.Load());
        Assert.Null(a.Store.Read().PendingKeys);
        Assert.Single(c.Store.Load(), path => path.ExpectedId == a.Id);
        Assert.All(nodes, node => Assert.False(node.Main.Status.AutoAddEnabled));
    }

    /// <summary>同一目标第二条签名直连后发的推荐应经该链路投递, 第一条同设备路径不能截获或吞掉请求.</summary>
    /// <returns>单端确认完成后两端各只保存一条新授权.</returns>
    [Fact]
    public async Task SignedRequestFindsMatchingParallelEndpoint()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var pa = new Busy(A);
        using var pb = new Busy(B);
        using var pc = new Busy(C);
        await using var a = new Node(A, key);
        await using var b = new Node(B, key);
        await using var c = new Node(C, key);
        SeedBridge(a, b, c, key);
        await a.StartAsync(Drop, pa.Port);
        await b.StartAsync(Drop, pb.Port);
        await c.StartAsync(Drop, pc.Port);
        Node[] nodes = [a, b, c];
        await AwaitBridgeAsync(() => a.Main.Status.Suggestions?.Length == 1, nodes);
        var original = Assert.Single(a.Main.Status.Suggestions!);
        var parallel = b.Main.Paths[1] with
        {
            Path = "west-two",
            Bind = $"{B}:35195",
            Peer = $"{C}:35196",
        };
        var reverse = c.Main.Paths[0] with
        {
            Path = "east-two",
            Bind = parallel.Peer,
            Peer = parallel.Bind,
        };
        await b.EditAsync([.. b.Main.Paths, parallel]);
        await c.EditAsync([.. c.Main.Paths, reverse]);
        await AwaitBridgeAsync(
            () => a.Main.Status.Suggestions?.SingleOrDefault()?.Endpoint == parallel.Peer,
            nodes
        );
        var selected = Assert.Single(a.Main.Status.Suggestions!);
        Assert.NotEqual(original.Id, selected.Id);
        Assert.NotNull(a.Main.Measurements.SourceCheck(selected, false, out var expected));
        Assert.NotNull(expected);
        await a.ChangeAsync((byte)'A', Encoding.ASCII.GetBytes(selected.Id));
        await AwaitBridgeAsync(
            () =>
                a.Main.Status.RoamingPeers?.Length == 2
                && c.Main.Status.RoamingPeers?.Length == 3
                && a.Main.Measurements.Transports()[1].Selected == "TCP"
                && c.Main.Measurements.Transports()[2].Selected == "TCP",
            nodes
        );
        Assert.Single(a.Store.Load(), path => path.ExpectedId == c.Id);
        Assert.Single(c.Store.Load(), path => path.ExpectedId == a.Id);
    }

    /// <summary>重载后的签名限制对两种 UDP 入口均有效. 同设备号、同网络、不同签名密钥不能产生任何业务读数.</summary>
    /// <param name="shared">阻断原口并仅允许共享入口.</param>
    /// <returns>原授权未改变, 显式移除后清除限制.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WrongKeyAfterReloadNeverPublishesUdp(bool shared)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var pa = new Busy(A);
        using var pb = new Busy(B);
        await using var a = new Node(A, key);
        await using var b = new Node(B, key);
        var original = new PeerPath(
            "Desk",
            "other",
            "auto-" + b.Id.ToString("N")[..16],
            $"{A}:35197",
            $"{B}:35198",
            b.Id
        );
        var reverse = new PeerPath(
            "other",
            "Desk",
            "auto-" + a.Id.ToString("N")[..16],
            original.Peer,
            original.Bind,
            a.Id
        );
        using var expected = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKey = expected.ExportSubjectPublicKeyInfo();
        a.Store.Update([], [original], _ => default, pendingKey: publicKey);
        b.Store.Save([reverse]);
        await a.StartAsync(shared ? Drop : null, shared ? null : pa.Port);
        await b.StartAsync(shared ? Drop : null, shared ? null : pb.Port);
        await AwaitBridgeAsync(() => b.Main.Status.RoamingPeers?.Length == 1, a, b);
        var until = PeerLink.Now + 3_300_000;
        await AwaitBridgeAsync(
            () =>
            {
                Assert.Null(a.Main.Status.RoamingPeers);
                Assert.Null(Assert.Single(a.Main.Measurements.Transports()).Selected);
                Assert.All(
                    a.Main.Status.Preview!.Directions,
                    direction => Assert.Null(direction.SelectedPath)
                );
                Assert.Equal(Guid.Empty, a.Main.Measurements.Direct(original));
                Assert.Empty(a.Main.Status.Suggestions!);
                return PeerLink.Now >= until;
            },
            a,
            b
        );
        Assert.Equal(publicKey, a.Store.Read().PendingKeys![original.Path]);
        await a.EditAsync([]);
        Assert.Null(a.Store.Read().PendingKeys);
    }

    /// <summary>介绍双方只用签名 TCP, 新专口完全阻断 TCP 时仍可在原约定地址走 UDP 签名首配.</summary>
    /// <returns>双方完成 UDP 实测及身份登记, 关闭发现并仅重启接收端后仍能双向恢复.</returns>
    [Fact]
    public async Task SignedIntroductionAllowsOnlyUdpDirect()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var pa = new Busy(A);
        using var pb = new Busy(B);
        using var pc = new Busy(C);
        await using var a = new Node(A, key);
        await using var b = new Node(B, key);
        await using var c = new Node(C, key);
        SeedBridge(a, b, c, key);
        await a.StartAsync(Drop, pa.Port);
        await b.StartAsync(Drop, pb.Port);
        await c.StartAsync(Drop, pc.Port);
        Node[] nodes = [a, b, c];
        await AwaitBridgeAsync(() => a.Main.Status.Suggestions is [{ DeviceName: "LOS" }], nodes);
        var offer = Assert.Single(a.Main.Status.Suggestions!);
        var active = a.Main.Measurements.SourceCheck(offer, false, out var expected);
        Assert.True(active!());
        Assert.NotNull(expected);
        var local = PeerPath.Parse(offer.Bind);
        var remote = PeerPath.Parse(offer.Peer);
        using var blockedA = new TcpListener(local) { ExclusiveAddressUse = true };
        using var blockedC = new TcpListener(remote) { ExclusiveAddressUse = true };
        blockedA.Start();
        blockedC.Start();
        using var relay = new CancellationTokenSource();
        var pump =
            local.Port < remote.Port
                ? ForwardGatewayAsync(local.Port, A, C, relay.Token)
                : ForwardGatewayAsync(remote.Port, C, A, relay.Token);
        try
        {
            await a.ChangeAsync((byte)'A', Encoding.ASCII.GetBytes(offer.Id));
            await AwaitBridgeAsync(
                () =>
                    new[] { a, c }.All(n =>
                        n.Main.Status.RoamingPeers?.Length == 2
                        && n.Main.Measurements.Transports()[1].Selected == "UDP"
                    ),
                nodes
            );
            Assert.All(nodes, node => Assert.False(node.Main.Status.AutoAddEnabled));
            Assert.Equal(c.Id, a.Main.Measurements.Direct(a.Main.Paths[1]));
            Assert.Equal(a.Id, c.Main.Measurements.Direct(c.Main.Paths[1]));
            Assert.Null(a.Store.Read().PendingKeys);
            await b.DiscoveryAsync(false);
            await a.DiscoveryAsync(false);
            await c.DiscoveryAsync(false);
            await c.RestartAsync(Drop, pc.Port);
            var fresh = PeerLink.Now + 2_500_000;
            await AwaitBridgeAsync(
                () =>
                    PeerLink.Now >= fresh
                    && new[] { a, c }.All(n =>
                        !n.Main.Status.DiscoveryEnabled
                        && n.Main.Status.RoamingPeers?.Length == 2
                        && n.Main.Measurements.Transports()[1].Selected == "UDP"
                    )
                    && a.Main.Measurements.Direct(a.Main.Paths[1]) == c.Id
                    && c.Main.Measurements.Direct(c.Main.Paths[1]) == a.Id,
                a,
                c
            );
        }
        finally
        {
            relay.Cancel();
            await pump;
        }
    }

    /// <summary>原 UDP 尚未超过长期有效期时改走 TCP, 再切回 UDP. 改名不更新授权, 切换后原许可不再有效.</summary>
    [Fact]
    public async Task TransportSwitchRenewsOnlyTheActiveSource()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var pa = new Busy(A);
        using var pb = new Busy(B);
        using var pc = new Busy(C);
        await using var a = new Node(A, key);
        await using var b = new Node(B, key);
        await using var c = new Node(C, key);
        SeedBridge(a, b, c, key);
        await a.StartAsync(Drop, pa.Port);
        await b.StartAsync(Drop, pb.Port);
        foreach (var node in new[] { a, b })
            node.Main.Reset(new(MinSamples: 2, MaxAgeSeconds: 30, IntervalMs: 200));
        async Task WithUdp(Func<Task> run)
        {
            using var relay = new CancellationTokenSource();
            var pumping = ForwardGatewayAsync(35191, A, B, relay.Token);
            try
            {
                await run();
            }
            finally
            {
                relay.Cancel();
                await pumping;
            }
        }
        bool On(string protocol) =>
            new[] { a, b }.All(n => n.Main.Measurements.Transports()[0].Selected == protocol);
        await WithUdp(() => AwaitBridgeAsync(() => On("UDP"), a, b));
        await AwaitBridgeAsync(
            () => On("TCP") && a.Main.Measurements.Direct(a.Main.Paths[0]) == b.Id,
            a,
            b
        );
        await c.StartAsync(Drop, pc.Port);
        await AwaitBridgeAsync(() => a.Main.Status.Suggestions is [{ DeviceName: "LOS" }], a, b, c);
        var offer = Assert.Single(a.Main.Status.Suggestions!);
        var active = a.Main.Measurements.SourceCheck(offer, false, out _)!;
        var count = b.Main.Measurements.Publications;
        Assert.True(active());
        await c.ChangeAsync((byte)'M', Encoding.UTF8.GetBytes("|Los Angeles"));
        await AwaitBridgeAsync(
            () => a.Main.Status.Suggestions is [{ DeviceName: "Los Angeles" }],
            a,
            b,
            c
        );
        Assert.Equal(count, b.Main.Measurements.Publications);
        Assert.True(active());
        await WithUdp(async () =>
        {
            await AwaitBridgeAsync(
                () => On("UDP") && a.Main.Status.Suggestions is [{ DeviceName: "Los Angeles" }],
                a,
                b,
                c
            );
            Assert.False(active());
            Assert.Equal(offer.Id, Assert.Single(a.Main.Status.Suggestions!).Id);
            var udp = a.Main.Measurements.SourceCheck(offer, false, out _)!;
            Assert.True(udp());
            await a.DiscoveryAsync(false);
            await a.DiscoveryAsync(true);
            await AwaitBridgeAsync(() => a.Main.Status.Suggestions?.Length == 1, a, b, c);
            Assert.False(udp());
            await a.AutoAddAsync(true);
            var path = offer.ToPath(a.Main.Paths[0].Local);
            await a.Main.AcceptAsync(path, c.Id, new(PeerLink.Now, Source: udp), offer.Id);
            Assert.Single(a.Store.Load());
        });
    }

    /// <summary>无专口签名回程时即使已收到并发起推荐, 也不保存或合成拓扑. 两侧明确确认后可恢复.</summary>
    [Fact]
    public async Task TransportUnreachableAndSimultaneousManualConfirmation()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var pa = new Busy(A);
        using var pb = new Busy(B);
        using var pc = new Busy(C);
        await using var a = new Node(A, key);
        await using var b = new Node(B, key);
        await using var c = new Node(C, key);
        SeedBridge(a, b, c, key);
        await a.StartAsync(Drop, pa.Port);
        await b.StartAsync(Drop, pb.Port);
        await c.StartAsync(Drop, pc.Port);
        Node[] nodes = [a, b, c];
        await AwaitBridgeAsync(
            () => a.Main.Status.Suggestions?.Length == 1 && c.Main.Status.Suggestions?.Length == 1,
            nodes
        );
        var left = Assert.Single(a.Main.Status.Suggestions!);
        var right = Assert.Single(c.Main.Status.Suggestions!);
        using (
            var blocked = new TcpListener(PeerPath.Parse(left.Peer)) { ExclusiveAddressUse = true }
        )
        {
            blocked.Start();
            await a.AutoAddAsync(true);
            await AwaitBridgeAsync(() => blocked.Pending() && a.Inbox.PendingCount == 1, nodes);
            await AwaitBridgeAsync(
                () => a.Inbox.PendingCount == 0 && c.Inbox.PendingCount == 0,
                nodes
            );
            await a.AutoAddAsync(false);
            foreach (var node in new[] { a, c })
            {
                Assert.Single(node.Store.Load());
                Assert.Single(node.Main.Status.RoamingPeers!);
                Assert.Null(node.Main.Status.Preview!.RemoteLinks);
            }
        }
        await a.ChangeAsync((byte)'A', Encoding.ASCII.GetBytes(left.Id));
        await c.ChangeAsync((byte)'A', Encoding.ASCII.GetBytes(right.Id));
        await AwaitBridgeAsync(
            () =>
                new[] { a, c }.All(n =>
                    n.Main.Status.RoamingPeers?.Length == 2
                    && n.Main.Measurements.Transports()[1].Selected == "TCP"
                ),
            nodes
        );
        Assert.Single(a.Store.Load(), p => p.ExpectedId == c.Id);
        Assert.Single(c.Store.Load(), p => p.ExpectedId == a.Id);
    }

    /// <summary>只转递指定的一对回环 UDP 专口. 其他端口不监听, 不影响 TCP.</summary>
    /// <param name="port">左端口, 右端口为其后一位.</param>
    /// <param name="left">左回环设备.</param>
    /// <param name="right">右回环设备.</param>
    /// <param name="token">测试结束.</param>
    private static async Task ForwardGatewayAsync(
        int port,
        IPAddress left,
        IPAddress right,
        CancellationToken token
    )
    {
        using var x = new UdpClient(new IPEndPoint(Drop, port));
        using var y = new UdpClient(new IPEndPoint(Drop, port + 1));
        await Task.WhenAll(Forward(x, y, new(left, port)), Forward(y, x, new(right, port + 1)));
        async Task Forward(UdpClient source, UdpClient sink, IPEndPoint target)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        var packet = await source.ReceiveAsync(token);
                        await sink.SendAsync(packet.Buffer, target, token);
                    }
                    catch (SocketException error)
                        when (error.SocketErrorCode == SocketError.ConnectionReset)
                    {
                        // 另一端尚未完成回环绑定时, Windows 会送达上一份 UDP 的端口不可达.
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }
}
