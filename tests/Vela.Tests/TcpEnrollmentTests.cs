using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Vela.Cli;
using Vela.Core;
using Xunit;
using Xunit.Abstractions;
using NetworkCredential = Vela.Core.NetworkCredential;

namespace Vela.Tests;

/// <summary>隔离私有目录和合成身份. 专口 UDP 发到未转发的回环网关, 不创建共享入口.</summary>
/// <param name="log">仅记录状态和耗时.</param>
public sealed class TcpEnrollmentTests(ITestOutputHelper log) : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "first-" + Guid.NewGuid().ToString("N")
    );
    private readonly Guid _a = Guid.NewGuid(),
        _b = Guid.NewGuid();
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly PeerPath _ab = new(
        "Office",
        "Other",
        "office",
        "127.72.1.1:35281",
        "127.72.1.2:35282"
    );
    private readonly PeerPath _ba = new(
        "HK",
        "Office",
        "home",
        "127.72.1.2:35282",
        "127.72.1.1:35281"
    );
    private readonly RoutePolicy _policy = new(MinSamples: 2, MaxAgeSeconds: 1, IntervalMs: 200);
    private static readonly IPAddress Sink = IPAddress.Parse("127.72.1.3");

    /// <summary>使用与后台相同的凭据和原路径文件, 不生成对端公钥.</summary>
    /// <param name="slot">隔离网络槽.</param>
    /// <param name="path">手工保存的原路径.</param>
    /// <returns>本次试验私有配置.</returns>
    private PeerStore Save(int slot, PeerPath path)
    {
        NetworkCredential.Save(NetworkCredential.FilePath(_root, slot), _key, false);
        var store = new PeerStore(Path.Combine(_root, "Config"), slot);
        store.SaveDiscovery(true);
        store.Save([path]);
        return store;
    }

    /// <summary>全新手工路径只有一端可以连入时首配. 读数持续超过有效期, 还原 UDP 后回切, 关发现重启仍能测量.</summary>
    /// <returns>持久登记仅含双方真实签名公钥, 不能生成 UDP 样本或设备推荐.</returns>
    [Fact]
    public async Task TcpAlonePinsBothDevicesAndRestoresTheOriginalUdpPath()
    {
        var leftConfig = Save(1, _ab);
        var rightConfig = Save(2, _ba);
        var folder = Path.Combine(_root, "Config");
        Assert.Empty(Directory.GetFiles(folder, "roaming-*.json"));
        var local = PeerPath.Parse(_ab.Bind);
        var remote = PeerPath.Parse(_ba.Bind);
        using var occupied = new TcpListener(local) { ExclusiveAddressUse = true };
        occupied.Start();
        for (int run = 0; run < 2; run++)
        {
            await using var left = new NetworkSlot(1, _a, () => [], _root, Sink);
            await using var right = new NetworkSlot(2, _b, () => [], _root, Sink);
            var clock = Stopwatch.StartNew();
            await left.StartAsync(new(true), _policy);
            await right.StartAsync(new(true), _policy);
            if (run == 0)
            {
                Assert.Null(left.Status.RoamingPeers);
                Assert.Null(right.Status.RoamingPeers);
            }
            else
            {
                Assert.Equal([_ab.Path], left.Status.RoamingPeers ?? []);
                Assert.Equal([_ba.Path], right.Status.RoamingPeers ?? []);
            }
            TransportStatus A() => Assert.Single(left.Measurements.Transports());
            TransportStatus B() => Assert.Single(right.Measurements.Transports());
            await NetworkTests.UntilAsync(() => A().Selected == "TCP" && B().Selected == "TCP");
            log.WriteLine($"run={run} first TCP={clock.ElapsedMilliseconds}ms");
            Assert.True(clock.ElapsedMilliseconds >= 3000);
            for (int sample = 0; sample < (run == 0 ? 4 : 1); sample++)
            {
                if (sample > 0)
                    await Task.Delay(1100);
                left.Tick();
                right.Tick();
                foreach (var slot in new[] { left, right })
                {
                    var status = Assert.Single(slot.Measurements.Transports());
                    Assert.Equal("TCP", status.Selected);
                    Assert.False(status.UdpAvailable);
                    Assert.True(status.TcpRttMs is >= 0 and < 2000);
                    Assert.Empty(slot.Measurements.Discover());
                    Assert.Null(slot.Status.VerifiedEndpoints);
                    var preview = slot.Measurements.Next(_policy);
                    Assert.Null(preview.RemoteLinks);
                    Assert.Null(preview.RouteSuggestions);
                    Assert.All(
                        preview.Directions,
                        d =>
                        {
                            Assert.Null(d.SelectedPath);
                            Assert.Null(Assert.Single(d.Candidates).RttMs);
                        }
                    );
                }
                log.WriteLine(
                    $"sample={sample} t={clock.ElapsedMilliseconds}ms A={A().TcpRttMs}ms B={B().TcpRttMs}ms UDP=false"
                );
            }
            using (var savedA = new RoamingStore(folder, 1, _a, _key, [_ab]))
            using (var savedB = new RoamingStore(folder, 2, _b, _key, [_ba]))
            {
                Assert.Equal(_b, savedA.Find(_ab)!.Device);
                Assert.Equal(_a, savedB.Find(_ba)!.Device);
                Assert.Equal(savedB.PublicKey, savedA.Find(_ab)!.PublicKey);
                Assert.Equal(savedA.PublicKey, savedB.Find(_ba)!.PublicKey);
            }
            if (run != 0)
            {
                Assert.Null(left.Status.DeviceNames);
                Assert.Null(right.Status.DeviceNames);
                break;
            }
            Assert.Equal("HK", left.Status.DeviceNames?[_ab.Path]);
            Assert.Equal("Office", right.Status.DeviceNames?[_ba.Path]);
            log.WriteLine("mutual pins verified on disk, live name=HK");
            using var gatewayA = new UdpClient(new IPEndPoint(Sink, local.Port));
            using var gatewayB = new UdpClient(new IPEndPoint(Sink, remote.Port));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var token = timeout.Token;
            while (
                A() is not { Selected: "UDP", TcpState: "standby" }
                || B() is not { Selected: "UDP", TcpState: "standby" }
            )
            {
                while (gatewayA.Available > 0)
                    await gatewayB.SendAsync(
                        (await gatewayA.ReceiveAsync(token)).Buffer,
                        local,
                        token
                    );
                while (gatewayB.Available > 0)
                    await gatewayA.SendAsync(
                        (await gatewayB.ReceiveAsync(token)).Buffer,
                        remote,
                        token
                    );
                left.Tick();
                right.Tick();
                await Task.Delay(15, token);
            }
            Assert.Null(A().TcpRttMs);
            Assert.Null(B().TcpRttMs);
            log.WriteLine($"UDP recovered t={clock.ElapsedMilliseconds}ms both TCP standby");
            leftConfig.SaveDiscovery(false);
            rightConfig.SaveDiscovery(false);
        }
        using var released = new TcpListener(remote) { ExclusiveAddressUse = true };
        released.Start();
    }

    /// <summary>单侧先前已经登记, 只能由指定一端拨号, 新连接必须恢复另一侧登记.</summary>
    /// <param name="pinnedDialer">是否仅拨号方已有登记.</param>
    /// <returns>双方进入普通测量并且未替换原有公钥.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EitherPartialRegistrationConvergesWithOneDialer(bool pinnedDialer)
    {
        using var a = new RoamingStore(_root, 1, _a, _key, [_ab]);
        using var b = new RoamingStore(_root, 2, _b, _key, [_ba]);
        if (pinnedDialer)
            Assert.True(a.Pin(_ab, _b, b.PublicKey));
        else
            Assert.True(b.Pin(_ba, _a, a.PublicKey));
        a.Flush();
        b.Flush();
        await using var left = new LivePreview(_a, Sink);
        await using var right = new LivePreview(_b, Sink);
        left.SetDiscovery(true);
        right.SetDiscovery(true);
        await right.ApplyAsync(
            [_ba],
            _key,
            false,
            _policy,
            () => { },
            roaming: b,
            allowed: (_ba, false, true)
        );
        await left.ApplyAsync([_ab], _key, false, _policy, () => { }, roaming: a);
        await NetworkTests.UntilAsync(() =>
            left.Transports()[0].Selected == "TCP" && right.Transports()[0].Selected == "TCP"
        );
        Assert.Equal(b.PublicKey, a.Find(_ab)!.PublicKey);
        Assert.Equal(a.PublicKey, b.Find(_ba)!.PublicKey);
        Assert.Null(b.Find(_ba)!.Endpoint);
    }

    /// <summary>拨号方在运行中遇到磁盘变更或已有其他路径身份冲突, 必须在回复监听方前终止.</summary>
    /// <param name="reason">失效的授权项或冲突类型.</param>
    /// <returns>两端均无新增登记和读数. 恢复文件中的其他路径保持原有身份.</returns>
    [Theory]
    [InlineData("discovery")]
    [InlineData("credential")]
    [InlineData("path")]
    [InlineData("other-key")]
    [InlineData("restored")]
    public async Task RefusesStaleGrantBeforeEitherSideRegisters(string reason)
    {
        var config = Save(1, _ab);
        Save(2, _ba);
        var folder = Path.Combine(_root, "Config");
        var other = _ab with
        {
            Path = "other",
            Bind = "127.72.1.1:35283",
            Peer = "127.72.1.4:35284",
        };
        config.Save([_ab, other]);
        using var alternate = new RoamingStore(folder, 3, Guid.NewGuid(), _key, []);
        if (reason == "other-key")
        {
            using var initial = new RoamingStore(folder, 1, _a, _key, [_ab, other]);
            Assert.True(initial.Pin(other, _b, alternate.PublicKey));
        }
        using var occupied = new TcpListener(PeerPath.Parse(_ab.Bind))
        {
            ExclusiveAddressUse = true,
        };
        occupied.Start();
        await using (var left = new NetworkSlot(1, _a, () => [], _root, Sink))
        await using (var right = new NetworkSlot(2, _b, () => [], _root, Sink))
        {
            await right.StartAsync(new(true), _policy);
            await left.StartAsync(new(true), _policy);
            switch (reason)
            {
                case "discovery":
                    config.SaveDiscovery(false);
                    break;
                case "credential":
                    NetworkCredential.Save(
                        NetworkCredential.FilePath(_root, 1),
                        RandomNumberGenerator.GetBytes(32),
                        true
                    );
                    break;
                case "path":
                    config.Save([other]);
                    break;
                case "restored":
                    using (var restored = new RoamingStore(folder, 1, _a, _key, [_ab, other]))
                        Assert.True(restored.Pin(other, Guid.NewGuid(), alternate.PublicKey));
                    break;
            }
            await NetworkTests.UntilAsync(occupied.Pending);
            await Task.Delay(250);
            left.Tick();
            right.Tick();
            Assert.Null(left.Measurements.Transports()[0].Selected);
            Assert.Null(right.Measurements.Transports()[0].Selected);
            Assert.DoesNotContain(_ab.Path, left.Status.RoamingPeers ?? []);
            Assert.Null(right.Status.RoamingPeers);
            if (reason is "discovery" or "path" or "credential")
            {
                config.SaveDiscovery(true);
                config.Save([_ab, other]);
                NetworkCredential.Save(NetworkCredential.FilePath(_root, 1), _key, true);
                await NetworkTests.UntilAsync(() =>
                    left.Measurements.Transports()[0].Selected == "TCP"
                    && right.Measurements.Transports()[0].Selected == "TCP"
                );
            }
        }
        if (reason is "other-key" or "restored")
        {
            using var saved = new RoamingStore(folder, 1, _a, _key, [_ab, other]);
            Assert.Equal(alternate.PublicKey, saved.Find(other)!.PublicKey);
            Assert.Null(saved.Find(_ab));
        }
    }

    /// <summary>无登记且未开启发现、属于推荐、或受入站邀请约束时, 均不能自动通过 TCP 首配.</summary>
    /// <returns>超过启动期限也没有拨号或监听.</returns>
    [Fact]
    public async Task NoFirstContactForDisabledDiscoveryRecommendationsOrInvitations()
    {
        var recommended = _ab with
        {
            ExpectedId = _b,
            Path = "auto-" + _b.ToString("N")[..16],
            Bind = "127.72.1.1:35283",
            Peer = "127.72.1.2:35285",
        };
        var accepted = _ab with { Path = "saved", Bind = "127.72.1.1:35284" };
        using var a = new RoamingStore(_root, 1, _a, _key, [_ab, recommended, accepted]);
        using var other = new TcpListener(PeerPath.Parse(_ab.Peer));
        using var otherRecommendation = new TcpListener(PeerPath.Parse(recommended.Peer));
        other.Start();
        otherRecommendation.Start();
        await using var disabled = new LivePreview(_a, Sink);
        await using var restricted = new LivePreview(_a, Sink);
        restricted.SetDiscovery(true);
        await disabled.ApplyAsync([_ab], _key, false, _policy, () => { }, roaming: a);
        await restricted.ApplyAsync(
            [recommended, accepted],
            _key,
            false,
            _policy,
            () => { },
            accepted: new Dictionary<string, Guid> { [accepted.Peer] = _b },
            roaming: a
        );
        await Task.Delay(5000);
        Assert.False(other.Pending());
        Assert.False(otherRecommendation.Pending());
        foreach (var path in new[] { _ab, recommended, accepted })
        {
            Assert.Null(a.Find(path));
            using var unused = new TcpListener(PeerPath.Parse(path.Bind))
            {
                ExclusiveAddressUse = true,
            };
            unused.Start();
        }
    }

    /// <summary>仅在指定的帧写出时模拟断流、变更许可或损坏报文.</summary>
    /// <param name="socket">本例独占的回环连接.</param>
    /// <param name="change">按发送次序选择实际写出的内容.</param>
    private sealed class Intercept(Socket socket, Func<int, byte[], byte[]> change)
        : NetworkStream(socket)
    {
        private int _index;

        /// <summary>让被测接收方看见真实的流边界和中断.</summary>
        /// <param name="buffer">原始协议帧.</param>
        /// <param name="cancellationToken">本次真实连接的总期限.</param>
        /// <returns>本次写入任务.</returns>
        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            var data = change(++_index, buffer.ToArray());
            return data.Length == 0
                ? ValueTask.CompletedTask
                : base.WriteAsync(data, cancellationToken);
        }
    }

    /// <summary>沿用原有方向密钥, 逻辑地址仅作标签. 所有实际套接字均为回环.</summary>
    /// <param name="path">发送方手工路径.</param>
    /// <returns>供本次合成身份独占的密码器.</returns>
    private AesGcm Cipher(PeerPath path) =>
        new(
            HMACSHA256.HashData(
                _key,
                Encoding.ASCII.GetBytes($"Vela1|tcp|{path.LocalEndpoint}|{path.Peer}")
            ),
            16
        );

    /// <summary>验证无旧登记时的精确来源、方向、签名、回程、许可和不可替换的已有登记.</summary>
    /// <param name="fault">独立失败场景.</param>
    /// <returns>回环连接失败且没有新增登记、名称或读数, 停止后端口可重用.</returns>
    [Theory]
    [InlineData("source")]
    [InlineData("credential")]
    [InlineData("self")]
    [InlineData("identity")]
    [InlineData("signature")]
    [InlineData("truncated")]
    [InlineData("replay")]
    [InlineData("consent")]
    [InlineData("confirm")]
    [InlineData("concurrent")]
    [InlineData("cancel")]
    public async Task NoRegistrationOnIncompleteOrInvalidProof(string fault)
    {
        using var a = new RoamingStore(_root, 1, _a, _key, [_ab]);
        using var b = new RoamingStore(_root, 2, _b, _key, [_ba]);
        using var former = new RoamingStore(_root, 3, _a, _key, []);
        if (fault == "identity")
            Assert.True(b.Pin(_ba, _a, former.PublicKey));
        var target = PeerPath.Parse(_ba.Bind);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        await using (
            var listener = new TcpBackup(_ba, _key, _b, b, target, false, true, b.RegisterTcp)
        )
        {
            listener.SetName("HK");
            listener.Pulse(1, false, b.Find(_ba));
            listener.Pulse(3_000_001, false, b.Find(_ba));
            await Task.Delay(250, token);
            using var send = Cipher(_ab);
            using var receive =
                fault == "credential"
                    ? new AesGcm(RandomNumberGenerator.GetBytes(32), 16)
                    : Cipher(_ba);
            var dial = new TcpProof(send, receive, a, fault == "self" ? _b : _a, null);
            var stale = Array.Empty<byte>();
            if (fault == "replay")
            {
                var previous = new TcpProof(receive, send, b, _b, null);
                using var challenge = new MemoryStream(
                    previous.Write(TcpProof.NeedIdentity).ToArray()
                );
                Assert.True(await dial.ReadAsync(challenge, TcpProof.NeedIdentity, token));
                stale = dial.Write(TcpProof.Enroll).ToArray();
            }
            int seen = 0;
            byte[] Change(int n, byte[] data)
            {
                seen = n;
                if (n == 1 && fault == "replay")
                    return stale;
                if (n == 1 && fault == "signature" || n == 2 && fault == "confirm")
                    data[^1] ^= 1;
                if (n == 2 && fault == "truncated")
                    return data[..^1];
                if (n == 2 && fault == "consent")
                {
                    listener.SetName(null);
                    listener.SetName("HK");
                }
                if (n == 2 && fault == "concurrent")
                    Assert.True(b.Pin(_ba, _a, former.PublicKey));
                if (n == 2 && fault == "cancel")
                    listener.Pulse(3_000_002, false, null, blocked: true);
                return data;
            }
            using var client = new TcpClient(
                new IPEndPoint(fault == "source" ? Sink : PeerPath.Parse(_ab.Bind).Address, 0)
            );
            await client.ConnectAsync(target, token);
            using var stream = new Intercept(client.Client, Change);
            try
            {
                Assert.Null(
                    await dial.StartAsync(stream, true, _ab, () => true, a.RegisterTcp, token)
                );
            }
            catch (IOException)
            {
                // 认证失败由监听方关闭连接.
            }
            catch (AuthenticationTagMismatchException) when (fault == "credential")
            {
                // 错误网络凭据不能识别前导.
            }
            Assert.Equal(
                fault switch
                {
                    "source" or "credential" => 0,
                    "confirm" or "consent" or "truncated" or "concurrent" or "cancel" => 2,
                    _ => 1,
                },
                seen
            );
            Assert.Null(listener.Status(false).Selected);
            Assert.Null(listener.RemoteName);
            Assert.Null(a.Find(_ab));
            if (fault is "identity" or "concurrent")
                Assert.Equal(former.PublicKey, b.Find(_ba)!.PublicKey);
            else
                Assert.Null(b.Find(_ba));
        }
        using var released = new TcpListener(target) { ExclusiveAddressUse = true };
        released.Start();
    }

    /// <summary>逻辑上两端均配置映射, 实际只在回环交换. 截断监听方最终回执, 重新连接补齐登记.</summary>
    /// <returns>同一逻辑端点与密钥在下一条连接恢复, 再按原版阶段测量.</returns>
    [Fact]
    public async Task MappedEndpointsRecoverAfterLostReceiptAndStillAcceptOldMeasurements()
    {
        // 这四个逻辑地址仅参与密钥派生. 不创建非回环套接字.
        var ab = new PeerPath("Office", "Other", "office", "10.20.30.1:35281", "81.12.13.14:45282")
        {
            Advertise = "82.12.13.14:45281",
        };
        var ba = new PeerPath("HK", "Office", "home", "10.20.30.2:35282", ab.Advertise)
        {
            Advertise = ab.Peer,
        };
        PeerStore.Validate([ab]);
        PeerStore.Validate([ba]);
        using var a = new RoamingStore(_root, 1, _a, _key, [ab]);
        using var b = new RoamingStore(_root, 2, _b, _key, [ba]);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
            using var server = await listener.AcceptTcpClientAsync(token);
            using var sendA = Cipher(ab);
            using var readA = Cipher(ba);
            using var sendB = Cipher(ba);
            using var readB = Cipher(ab);
            var first = new TcpProof(sendA, readA, a, _a, a.Find(ab));
            var second = new TcpProof(sendB, readB, b, _b, b.Find(ba));
            using var upstream = client.GetStream();
            using var downstream = new Intercept(
                server.Client,
                (n, data) =>
                {
                    if (attempt == 0 && n == 3)
                    {
                        server.Client.Shutdown(SocketShutdown.Send);
                        return [];
                    }
                    return data;
                }
            );
            if (attempt == 0)
            {
                var pending = first.StartAsync(
                    upstream,
                    true,
                    ab,
                    () => true,
                    a.RegisterTcp,
                    token
                );
                Assert.NotNull(
                    await second.StartAsync(downstream, false, ba, () => true, b.RegisterTcp, token)
                );
                await Assert.ThrowsAsync<EndOfStreamException>(() => pending);
                Assert.Null(a.Find(ab));
                Assert.Equal(a.PublicKey, b.Find(ba)!.PublicKey);
                continue;
            }
            var legacy = attempt == 2;
            var begin = second.StartAsync(downstream, false, ba, () => true, b.RegisterTcp, token);
            if (!legacy)
                Assert.NotNull(
                    await first.StartAsync(upstream, true, ab, () => true, a.RegisterTcp, token)
                );
            var reading = first.MeasureAsync(upstream, true, token, legacy: legacy);
            Assert.NotNull(await begin);
            Assert.NotNull(await second.MeasureAsync(downstream, false, token));
            Assert.NotNull(await reading);
            Assert.Equal(b.PublicKey, a.Find(ab)!.PublicKey);
            Assert.Equal(a.PublicKey, b.Find(ba)!.PublicKey);
        }
    }

    /// <summary>只清除本次合成凭据和隔离目录.</summary>
    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_key);
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}
