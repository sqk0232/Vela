using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Vela.Cli;
using Vela.Core;
using Xunit;
using Xunit.Abstractions;

namespace Vela.Tests;

/// <summary>独立回环端点、私有合成凭据和真实 TCP 流, 不启动系统后台或修改网络.</summary>
public sealed class TcpBackupTests : IDisposable
{
    private readonly ITestOutputHelper _log;
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory,
        "tcp-" + Guid.NewGuid().ToString("N")
    );
    private readonly Guid _a = Guid.NewGuid(),
        _b = Guid.NewGuid();
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly PeerPath _ab,
        _ba;
    private readonly RoamingStore _left,
        _right;
    private readonly IPAddress _gateway = IPAddress.Parse("127.71.1.3");
    private readonly RoutePolicy _policy = new(MinSamples: 2, MaxAgeSeconds: 1, IntervalMs: 200);

    /// <summary>每次使用新设备与独立签名密钥, 端口为本组预留的独立回环端口.</summary>
    /// <param name="log">仅写协议状态、相对时间和测量结果.</param>
    public TcpBackupTests(ITestOutputHelper log)
    {
        _log = log;
        _ab = new(
            "A",
            "B",
            "auto-" + _b.ToString("N")[..16],
            "127.71.1.1:35271",
            "127.71.1.2:35272",
            _b
        );
        _ba = new("B", "A", "auto-" + _a.ToString("N")[..16], _ab.Peer, _ab.Bind, _a);
        _left = new(_root, 1, _a, _key, [_ab]);
        _right = new(_root, 2, _b, _key, [_ba]);
    }

    /// <summary>构造两端已经完成既有 UDP 登记的历史路径.</summary>
    private void Pin()
    {
        Assert.True(_left.Pin(_ab, _b, _right.PublicKey));
        Assert.True(_right.Pin(_ba, _a, _left.PublicKey));
    }

    /// <summary>无 UDP 报告和名称缓存时, 双方必须显式同意后才显示本网络别名. 改名和关闭任一端均即时生效.</summary>
    /// <returns>验证重新授权、撤销和不产生 UDP 推荐.</returns>
    [Fact]
    public async Task TcpOnlyNamesRequireConsentAndFollowTheLiveConnection()
    {
        Pin();
        await using var left = new LivePreview(_a, _gateway);
        await using var right = new LivePreview(_b, _gateway);
        left.SetDiscovery(true);
        left.SetName("办公机");
        right.SetName("HK");
        await left.ApplyAsync([_ab], _key, false, _policy, () => { }, roaming: _left);
        await right.ApplyAsync([_ba], _key, false, _policy, () => { }, roaming: _right);
        await NetworkTests.UntilAsync(() =>
            left.Transports()[0].Selected == "TCP" && right.Transports()[0].Selected == "TCP"
        );
        await Task.Delay(1200);
        Assert.Null(left.DeviceNames());
        Assert.Null(right.DeviceNames());
        right.SetDiscovery(true);
        await NetworkTests.UntilAsync(() =>
            left.DeviceNames()?[_ab.Path] == "HK" && right.DeviceNames()?[_ba.Path] == "办公机"
        );
        Assert.False(left.Transports()[0].UdpAvailable);
        Assert.Empty(left.Discover());
        Assert.Null(left.Next(_policy).RemoteLinks);
        right.SetName("香港设备");
        await NetworkTests.UntilAsync(() => left.DeviceNames()?[_ab.Path] == "香港设备");
        right.SetName(null);
        await NetworkTests.UntilAsync(() => left.DeviceNames() is null);
        await NetworkTests.UntilAsync(() => right.DeviceNames()?[_ba.Path] == "办公机");
        right.SetName("HK");
        await NetworkTests.UntilAsync(() => left.DeviceNames()?[_ab.Path] == "HK");
        left.SetDiscovery(false);
        Assert.Null(left.DeviceNames());
        await NetworkTests.UntilAsync(() => right.DeviceNames() is null);
        left.SetDiscovery(true);
        Assert.Null(left.DeviceNames());
        await NetworkTests.UntilAsync(() => left.DeviceNames()?[_ab.Path] == "HK");
        await right.ApplyAsync([], null, true, _policy, () => { });
        await NetworkTests.UntilAsync(() => left.Transports()[0].Selected is null);
        Assert.Null(left.DeviceNames());
        Assert.Null(right.DeviceNames());
    }

    /// <summary>从隔离的网络槽启动, 未设别名时通过 TCP 分享手工本机名, 改名优先且清名后回退.</summary>
    /// <returns>全程没有 UDP 报告, 名称仅来自对方当前网络.</returns>
    [Fact]
    public async Task NetworkSlotSharesManualLocalUntilAnAliasOverridesIt()
    {
        var path = _ba with { Local = "HK" };
        var folder = Path.Combine(_root, "Config");
        Vela.Core.NetworkCredential.Save(
            Vela.Core.NetworkCredential.FilePath(_root, 1),
            _key,
            false
        );
        var saved = new PeerStore(folder);
        saved.SaveDiscovery(true);
        saved.Save([path]);
        using (var identity = new RoamingStore(folder, 1, _b, _key, [path]))
        {
            Assert.True(identity.Pin(path, _a, _left.PublicKey));
            Assert.True(_left.Pin(_ab, _b, identity.PublicKey));
        }
        await using var right = new NetworkSlot(1, _b, () => [], _root, _gateway);
        await right.StartAsync(new(true), _policy);
        await using var left = new LivePreview(_a, _gateway);
        left.SetDiscovery(true);
        await left.ApplyAsync([_ab], _key, false, _policy, () => { }, roaming: _left);
        await NetworkTests.UntilAsync(() => left.Transports()[0].Selected == "TCP");
        Assert.Null(right.Status.SharedDeviceName);
        await NetworkTests.UntilAsync(() => left.DeviceNames()?[_ab.Path] == "HK");
        foreach (var alias in new[] { "测试机", "" })
        {
            var command = $"M{right.Status.NetworkRevision:N}|{alias}";
            Assert.Null(
                await right.UpdateNetworkAsync(System.Text.Encoding.UTF8.GetBytes(command))
            );
            await NetworkTests.UntilAsync(() =>
                left.DeviceNames()?[_ab.Path] == (alias == "" ? "HK" : alias)
            );
        }
        Assert.False(left.Transports()[0].UdpAvailable);
        Assert.Null(right.Status.DeviceNames);
    }

    /// <summary>验证旧版双向兼容, 单次首轮断流后新版仍可在新连接重新协商名称.</summary>
    /// <param name="oldListener">旧程序是否监听.</param>
    /// <param name="upgraded">首次断流后是否由新版接收后续连接.</param>
    /// <returns>双方可继续测量, 仅两个新版可以交换名称.</returns>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task VersionRetryPreservesLegacyMeasurements(bool oldListener, bool upgraded)
    {
        Pin();
        var local = PeerPath.Parse(_ab.Bind);
        var remote = PeerPath.Parse(_ab.Peer);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = stop.Token;
        using var listener = new TcpListener(remote);
        if (oldListener)
            listener.Start();
        await using var probe = new TcpBackup(_ab, _key, _a, _left, local, oldListener, true);
        probe.SetName("办公机");
        probe.Pulse(1, false, _left.Find(_ab));
        probe.Pulse(3_000_001, false, _left.Find(_ab));
        using var send = new AesGcm(
            HMACSHA256.HashData(
                _key,
                System.Text.Encoding.ASCII.GetBytes($"Vela1|tcp|{_ba.Bind}|{_ba.Peer}")
            ),
            16
        );
        using var receive = new AesGcm(
            HMACSHA256.HashData(
                _key,
                System.Text.Encoding.ASCII.GetBytes($"Vela1|tcp|{_ab.Bind}|{_ab.Peer}")
            ),
            16
        );
        for (int i = 0; oldListener && i < (upgraded ? 1 : 2); i++)
        {
            using var first = await listener.AcceptTcpClientAsync(token);
            var original = new TcpProof(send, receive, _right, _b, _right.Find(_ba)!);
            await Assert.ThrowsAsync<AuthenticationTagMismatchException>(() =>
                original.MeasureAsync(first.GetStream(), false, token, legacy: true)
            );
            Assert.Null(probe.Status(false).Selected);
        }
        using var client = oldListener
            ? await listener.AcceptTcpClientAsync(token)
            : new TcpClient(new IPEndPoint(remote.Address, 0));
        if (!oldListener)
        {
            await Task.Delay(250, token);
            await client.ConnectAsync(local, token);
        }
        var other = new TcpProof(send, receive, _right, _b, _right.Find(_ba)!);
        var sent = 0;
        for (int i = 0; i < (upgraded ? 6 : 2); i++)
        {
            if (i == 4)
            {
                Assert.Equal("HK", probe.RemoteName);
                probe.SetName(null);
                probe.SetName("办公机");
                Assert.Null(probe.RemoteName);
            }
            Assert.NotNull(
                await other.MeasureAsync(
                    client.GetStream(),
                    !oldListener,
                    token,
                    permission: i < 2 ? (byte)2 : (byte)1,
                    legacy: !upgraded,
                    localName: () =>
                    {
                        sent++;
                        return i < 4 ? "HK" : "新名称";
                    }
                )
            );
            await NetworkTests.UntilAsync(() => probe.Status(false).Selected == "TCP");
            if (i == 4)
            {
                Assert.Equal(2, other.Permission);
                await NetworkTests.UntilAsync(() => probe.RemoteName is not null);
                Assert.Equal("", probe.RemoteName);
            }
            if (!upgraded)
            {
                Assert.Null(probe.RemoteName);
                Assert.Equal(0, other.Permission);
            }
        }
        Assert.Equal(upgraded ? 2 : 0, sent);
        if (upgraded)
        {
            await NetworkTests.UntilAsync(() => probe.RemoteName == "新名称");
            Assert.Equal("办公机", other.RemoteName);
        }
    }

    /// <summary>用每次固定写延迟模拟长距离连接, 不改变真实网络环境.</summary>
    /// <param name="socket">测试独占的回环连接.</param>
    private sealed class DelayedStream(Socket socket) : NetworkStream(socket)
    {
        /// <summary>为一个方向的每帧增加 375 毫秒.</summary>
        /// <param name="buffer">原始帧.</param>
        /// <param name="cancellationToken">当前轮次的两秒期限.</param>
        /// <returns>完整写入.</returns>
        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            await Task.Delay(375, cancellationToken);
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    /// <summary>每方向 375 毫秒时, 认证、双向许可、名称和撤销仍只需原来四帧.</summary>
    /// <returns>每轮在两秒期限内成功, 名称只在双方许可后同步一次.</returns>
    [Fact]
    public async Task NameExchangeDoesNotAddRoundTrips()
    {
        Pin();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var dial = new TcpClient(AddressFamily.InterNetwork);
        await dial.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        using var accepted = await listener.AcceptTcpClientAsync();
        using var client = new DelayedStream(dial.Client);
        using var server = new DelayedStream(accepted.Client);
        using var send = new AesGcm(RandomNumberGenerator.GetBytes(32), 16);
        using var receive = new AesGcm(RandomNumberGenerator.GetBytes(32), 16);
        var a = new TcpProof(send, receive, _left, _a, _left.Find(_ab)!);
        var b = new TcpProof(receive, send, _right, _b, _right.Find(_ba)!);
        int sent = 0;
        string Name()
        {
            sent++;
            return "HK";
        }
        for (var i = 0; i < 4; i++)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            byte permission = i < 2 ? (byte)2 : (byte)1;
            var readings = await Task.WhenAll(
                a.MeasureAsync(
                    client,
                    true,
                    stop.Token,
                    i == 3 ? (byte)0 : permission,
                    localName: Name
                ),
                b.MeasureAsync(server, false, stop.Token, permission, localName: Name)
            );
            Assert.All(readings, reading => Assert.InRange(reading!.Value, 700_000L, 1_500_000L));
            Assert.Equal(i < 2 ? 0 : 2, sent);
            if (i == 2)
                Assert.Equal("HK", a.RemoteName);
        }
        Assert.Equal("", b.RemoteName);
    }

    /// <summary>仅一侧具备共享能力时保持旧名称和探测帧格式. 两侧均已协商时才发送扩展.</summary>
    /// <param name="dialer">主动端具备共享能力.</param>
    /// <param name="server">被动端具备共享能力.</param>
    /// <returns>含撤销和重新同意的完整测量循环.</returns>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TransportSharingNegotiatesBothDirections(bool dialer, bool server)
    {
        Pin();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var dial = new TcpClient(AddressFamily.InterNetwork);
        await dial.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        using var accepted = await listener.AcceptTcpClientAsync();
        using var send = new AesGcm(RandomNumberGenerator.GetBytes(32), 16);
        using var receive = new AesGcm(RandomNumberGenerator.GetBytes(32), 16);
        var a = new TcpProof(send, receive, _left, _a, _left.Find(_ab)!)
        {
            Clock = dialer ? Guid.NewGuid() : default,
        };
        var b = new TcpProof(receive, send, _right, _b, _right.Find(_ba)!)
        {
            Clock = server ? Guid.NewGuid() : default,
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var permission in new byte[] { 2, 2, 1, 1, 0, 2, 1, 1 })
        {
            var results = await Task.WhenAll(
                a.MeasureAsync(
                    dial.GetStream(),
                    true,
                    stop.Token,
                    permission,
                    localName: () => "Desk"
                ),
                b.MeasureAsync(
                    accepted.GetStream(),
                    false,
                    stop.Token,
                    permission,
                    localName: () => "HK"
                )
            );
            Assert.All(results, result => Assert.NotNull(result));
            Assert.Equal(dialer && server && permission == 1, a.Sharing);
            Assert.Equal(a.Sharing, b.Sharing);
            if (permission == 1)
            {
                Assert.Equal("HK", a.RemoteName);
                Assert.Equal("Desk", b.RemoteName);
            }
            if (a.Sharing)
            {
                Assert.NotEqual(default, a.Segment);
                Assert.Equal(a.Segment, b.Segment);
                Assert.Equal(a.Clock, b.PeerClock);
                Assert.Equal(b.Clock, a.PeerClock);
            }
        }
    }

    /// <summary>同网凭据和有效设备签名也不能替代推荐指定的设备. 临时验证无权直接登记.</summary>
    /// <param name="wrong">主动端的推荐目标是否有误.</param>
    /// <returns>两端的临时回程均释放, 没有正式登记.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TransportProvisionalIdentityRequiresTheExpectedDevice(bool wrong)
    {
        var path = wrong ? _ab with { ExpectedId = Guid.NewGuid() } : _ab;
        await using var a = new TcpBackup(
            path,
            _key,
            _a,
            _left,
            PeerPath.Parse(path.Bind),
            true,
            false
        );
        await using var b = new TcpBackup(
            _ba,
            _key,
            _b,
            _right,
            PeerPath.Parse(_ba.Bind),
            false,
            false
        );
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var results = await Task.WhenAll(
            b.VerifyAsync(_ => true, stop.Token),
            a.VerifyAsync(_ => true, stop.Token)
        );
        if (wrong)
            Assert.All(results, Assert.Null);
        else
        {
            Assert.Equal(_a, results[0]?.Device);
            Assert.Equal(_b, results[1]?.Device);
        }
        Assert.Null(_left.Find(_ab));
        Assert.Null(_right.Find(_ba));
    }

    /// <summary>异址首配同时要求介绍公钥和本人直接签名. 网络口令、设备编号或单端许可均不能替代另一端的核验.</summary>
    /// <param name="scenario">正确介绍、旧协议、任一方冒名或许可撤销.</param>
    /// <returns>每次拒绝都不得留下新登记.</returns>
    [Theory]
    [InlineData("valid")]
    [InlineData("legacy")]
    [InlineData("initiator")]
    [InlineData("receiver")]
    [InlineData("revoked")]
    public async Task DifferentOriginRequiresBothIntroducedKeys(string scenario)
    {
        var path = _ba with { Peer = $"{_gateway}:35271" };
        using var impostor = new RoamingStore(_root, 3, _a, _key, []);
        var other = scenario == "legacy";
        await using var a = new TcpBackup(
            _ab,
            _key,
            _a,
            _left,
            PeerPath.Parse(_ab.Bind),
            true,
            false,
            introducedKey: other ? null
                : scenario == "receiver" ? impostor.PublicKey
                : _right.PublicKey
        );
        await using var b = new TcpBackup(
            path,
            _key,
            _b,
            _right,
            PeerPath.Parse(path.Bind),
            false,
            false,
            introducedKey: other ? null
                : scenario == "initiator" ? impostor.PublicKey
                : _left.PublicKey
        );
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var checks = 0;
        var verified = await Task.WhenAll(
            b.VerifyAsync(
                _ => scenario != "revoked" || Interlocked.Increment(ref checks) == 1,
                stop.Token
            ),
            a.VerifyAsync(_ => true, stop.Token)
        );
        if (scenario == "valid")
        {
            Assert.Equal(_left.PublicKey, verified[0]?.PublicKey);
            Assert.Equal(_right.PublicKey, verified[1]?.PublicKey);
            Assert.All(verified, peer => Assert.Null(peer!.Endpoint));
        }
        else
            Assert.All(verified, Assert.Null);
        if (scenario == "revoked")
            Assert.True(checks >= 2);
        Assert.Null(_left.Find(_ab));
        Assert.Null(_right.Find(path));
    }

    /// <summary>已保存推荐的 UDP 登记必须与同一设备的签名介绍一致, 不能用相同编号的另一把真实密钥抢注.</summary>
    /// <param name="shared">是否独立验证共享口的会话.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavedIntroductionRejectsUdpEnrollmentUsingAnotherKey(bool shared)
    {
        using var impostor = new RoamingStore(_root, 3, _a, _key, []);
        Assert.True(_right.ExpectKey(_ba, _left.PublicKey));
        Assert.False(_right.ExpectKey(_ba, impostor.PublicKey));
        Assert.False(_right.RegisterTcp(new(_ba, _a, impostor.PublicKey, null), true));
        ProbeSession Receiver() =>
            new(_ba, _key, 0, Guid.NewGuid(), _b, _right, sharedPort: shared);
        bool Enroll(RoamingStore sender, ProbeSession b)
        {
            using var a = new ProbeSession(
                _ab,
                _key,
                0,
                Guid.NewGuid(),
                _a,
                sender,
                sharedPort: shared
            );
            var frame = new byte[ProbeSession.FrameSize];
            a.Discovery.Update(true, []);
            b.Discovery.Update(true, []);
            for (long now = 200_000; now <= 2_000_000; now += 200_000)
            {
                b.Accept(frame.AsSpan(0, a.Write(frame, now, 10)), now, 10);
                a.Accept(frame.AsSpan(0, b.Write(frame, now, 10)), now, 10);
            }
            Assert.True(b.HasReports(2_100_000, 10));
            Assert.False(b.CanConfirm(2_100_000, 10));
            Assert.True(a.WriteEnrollment(frame, 2_100_000, 10));
            var verified = b.ReadEnrollment(
                frame.AsSpan(0, ProbeSession.EnrollmentSize),
                2_110_000,
                10
            );
            Assert.Equal(verified, b.CanConfirm(2_120_000, 10));
            Assert.Equal(verified ? _a : Guid.Empty, b.Neighbor(2_120_000, 10).Direct);
            if (!verified)
            {
                Assert.False(b.Connected);
                Assert.Equal(0, b.Sample(_ba.Path, true, 2_120_000, 10).Samples);
                Assert.Equal(0, b.Sample(_ba.Path, false, 2_120_000, 10).Samples);
            }
            return verified;
        }
        using var stale = Receiver();
        Assert.False(Enroll(impostor, stale));
        Assert.Null(_right.Find(_ba));
        using var valid = Receiver();
        Assert.True(Enroll(_left, valid));
        Assert.Equal(_left.PublicKey, _right.Find(_ba)!.PublicKey);

        // 模拟另一入口完成登记. 只有新会话可按已登记规则重连, 不提升本入口的错钥旧报告.
        _right.Flush(true);
        Assert.True(_right.Persisted(_ba, _left.PublicKey));
        stale.KeepUnverifiedPeer();
        _right.FinishIntroduction(_ba);
        Assert.False(_right.RequiresProof(_ba));
        stale.RefreshPin();
        Assert.False(stale.CanConfirm(2_130_000, 10));
        Assert.Equal(Guid.Empty, stale.Neighbor(2_130_000, 10).Direct);
        Assert.Equal(0, stale.Sample(_ba.Path, true, 2_130_000, 10).Samples);
        Assert.Equal(0, stale.Sample(_ba.Path, false, 2_130_000, 10).Samples);
    }

    /// <summary>签名介绍不能把同一公钥转给另一编号, 也不能替换另一条直连已经固定的设备公钥.</summary>
    /// <param name="sameDevice">另一条路径有同号异钥登记, 否则为异号同钥.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PendingIntroductionHonorsPinnedIdentityOnParallelPath(bool sameDevice)
    {
        using var other = new RoamingStore(_root, 3, Guid.NewGuid(), _key, []);
        var existing = _ba with { Path = "other", ExpectedId = null };
        Assert.True(
            _right.Pin(
                existing,
                sameDevice ? _a : Guid.NewGuid(),
                sameDevice ? other.PublicKey : _left.PublicKey
            )
        );
        Assert.True(_right.ExpectKey(_ba, _left.PublicKey));
        Assert.False(_right.Pin(_ba, _a, _left.PublicKey));
        Assert.False(_right.RegisterTcp(new(_ba, _a, _left.PublicKey, null), true));
        Assert.Null(_right.Find(_ba));
    }

    /// <summary>原配置跨子网或虚拟专网目标无需重新推断子网. 被动、同端点和跨回环边界均拒绝, 本例不发包.</summary>
    [Fact]
    public void ExplicitTargetsKeepTheirOriginalAuthorization()
    {
        var local = PeerPath.Parse("10.40.1.10:35271");
        var remote = PeerPath.Parse("10.50.1.11:35272");
        Assert.True(TcpBackup.CanDial(local, local, remote, true));
        Assert.False(TcpBackup.CanDial(local, local, remote, false));
        Assert.False(TcpBackup.CanDial(local, local, local, true));
        Assert.False(TcpBackup.CanDial(local, local, PeerPath.Parse(_ab.Bind), true));
        Assert.False(TcpBackup.CanDial(local, PeerPath.Parse(_ab.Bind), remote, false));
    }

    /// <summary>在同一对活动路径中先双向转发 UDP, 再只放行单向, 最后恢复. 双方 TCP 必须独立获得新鲜回程.</summary>
    /// <returns>不更换配置或重启会话完成回切, 释放同号监听.</returns>
    [Fact]
    public async Task LivePairFallsBackOnOneWayUdpAndSwitchesBackAfterStableRecovery()
    {
        Pin();
        var a = PeerPath.Parse(_ab.Bind);
        var b = PeerPath.Parse(_ba.Bind);
        using var gatewayA = new UdpClient(new IPEndPoint(_gateway, a.Port));
        using var gatewayB = new UdpClient(new IPEndPoint(_gateway, b.Port));
        await using var left = new LivePreview(_a, _gateway);
        await using var right = new LivePreview(_b, _gateway);
        await left.ApplyAsync([_ab], _key, false, _policy, () => { }, roaming: _left);
        await right.ApplyAsync([_ba], _key, false, _policy, () => { }, roaming: _right);
        var clock = Stopwatch.StartNew();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(38));
        var token = timeout.Token;
        TransportStatus A() => Assert.Single(left.Transports());
        TransportStatus B() => Assert.Single(right.Transports());
        async Task PumpAsync(bool twoWay, Func<bool> done, bool dropBoth = false)
        {
            while (!done())
            {
                while (gatewayA.Available > 0)
                {
                    var packet = await gatewayA.ReceiveAsync(token);
                    if (twoWay)
                        await gatewayB.SendAsync(packet.Buffer, a, token);
                }
                while (gatewayB.Available > 0)
                {
                    var packet = await gatewayB.ReceiveAsync(token);
                    if (!dropBoth)
                        await gatewayA.SendAsync(packet.Buffer, b, token);
                }
                left.Tick(_policy);
                right.Tick(_policy);
                await Task.Delay(15, token);
            }
            _log.WriteLine(
                $"t={clock.ElapsedMilliseconds} ms A {Program.FormatTransport(A())} | B {Program.FormatTransport(B())}"
            );
        }
        await PumpAsync(
            true,
            () =>
                A().Selected == "UDP" && B().Selected == "UDP" && clock.ElapsedMilliseconds >= 3400
        );
        Assert.Equal("standby", A().TcpState);
        Assert.Null(B().TcpRttMs);
        using (var idle = new TcpListener(a))
            idle.Start();
        var lost = clock.ElapsedMilliseconds;
        await PumpAsync(false, () => A().Selected == "TCP" && B().Selected == "TCP");
        Assert.True(clock.ElapsedMilliseconds - lost >= 3000);
        foreach (var side in new[] { left, right })
        {
            var transport = Assert.Single(side.Transports());
            Assert.False(transport.UdpAvailable);
            Assert.True(transport.TcpRttMs is >= 0 and < 2000);
            var snapshot = side.Next(_policy);
            Assert.Null(
                Assert.Single(snapshot.Directions, d => d.Direction == "B->A").SelectedPath
            );
            Assert.Null(snapshot.RemoteLinks);
            Assert.Null(snapshot.RouteSuggestions);
        }
        Assert.Null(_left.Find(_ab)!.Endpoint);
        Assert.Null(_right.Find(_ba)!.Endpoint);
        var stable = clock.ElapsedMilliseconds;
        // 单向阶段保留 B 真实收到的 A->B 报告. 全断后两个方向都必须失效, TCP 不得填充任何 UDP 样本.
        Assert.NotNull(
            Assert.Single(right.Next(_policy).Directions, d => d.Direction == "A->B").SelectedPath
        );
        await PumpAsync(false, () => clock.ElapsedMilliseconds - stable > 2300, dropBoth: true);
        foreach (var side in new[] { left, right })
            Assert.All(
                side.Next(_policy).Directions,
                d =>
                {
                    Assert.Null(d.SelectedPath);
                    Assert.Null(Assert.Single(d.Candidates).RttMs);
                }
            );
        Assert.Equal("TCP", A().Selected);
        Assert.Equal("TCP", B().Selected);
        await PumpAsync(true, () => A().UdpAvailable && B().UdpAvailable);
        Assert.Equal("TCP", A().Selected);
        await CheckRecoveryAsync();
        await PumpAsync(
            false,
            () => A().Selected == "TCP" && B().Selected == "TCP",
            dropBoth: true
        );
        await CheckRecoveryAsync();

        async Task CheckRecoveryAsync()
        {
            await PumpAsync(
                true,
                () =>
                    A() is { Selected: "UDP", TcpState: "standby" }
                    && B() is { Selected: "UDP", TcpState: "standby" }
            );
            Assert.Null(A().TcpRttMs);
            Assert.Null(B().TcpRttMs);
            using var afterA = new TcpListener(a) { ExclusiveAddressUse = true };
            using var afterB = new TcpListener(b) { ExclusiveAddressUse = true };
            afterA.Start();
            afterB.Start();
        }
    }

    /// <summary>换源后的内网侧主动连接原目标, 对侧保留旧的逻辑地址和已验证的不同实际来源, 不允许反拨.</summary>
    /// <returns>一条连接提供两端 RTT, 删除路径后及时撤销.</returns>
    [Fact]
    public async Task ReboundInitiatorAndPassivePeerShareOneConnectionAndRevokeIt()
    {
        Pin();
        var moved = IPAddress.Parse("127.71.1.4");
        var remembered = new IPEndPoint(IPAddress.Parse("127.71.1.5"), 35273);
        _right.Remember(_ba, _a, remembered);
        _left.Flush();
        _right.Flush();
        using var savedA = new RoamingStore(_root, 1, _a, _key, [_ab]);
        using var savedB = new RoamingStore(_root, 2, _b, _key, [_ba]);
        await using var left = new LivePreview(_a, _gateway);
        await using var right = new LivePreview(_b, _gateway);
        using var noDial = new TcpListener(remembered);
        noDial.Start();
        await right.ApplyAsync(
            [_ba],
            _key,
            false,
            _policy,
            () => { },
            roaming: savedB,
            allowed: (_ba, false, true)
        );
        await left.ApplyAsync(
            [_ab],
            _key,
            false,
            _policy,
            () => { },
            bindings: new() { [_ab] = moved },
            roaming: savedA
        );
        var clock = Stopwatch.StartNew();
        await NetworkTests.UntilAsync(() =>
            left.Transports()[0].Selected == "TCP" && right.Transports()[0].Selected == "TCP"
        );
        _log.WriteLine(
            $"rebound+passive t={clock.ElapsedMilliseconds} ms {Program.FormatTransport(left.Transports()[0])} | {Program.FormatTransport(right.Transports()[0])}"
        );
        Assert.False(noDial.Pending());
        Assert.Equal(remembered.ToString(), savedB.Find(_ba)!.Endpoint);
        Assert.Empty(right.Discover());
        var cut = clock.ElapsedMilliseconds;
        await right.ApplyAsync([], null, true, _policy, () => { });
        Assert.Empty(right.Transports());
        await NetworkTests.UntilAsync(() => left.Transports()[0].Selected is null);
        Assert.Null(left.Transports()[0].TcpRttMs);
        _log.WriteLine($"disconnect invalidated after {clock.ElapsedMilliseconds - cut} ms");
        using var after = new TcpListener(PeerPath.Parse(_ba.Bind));
        after.Start();
    }

    /// <summary>未登记时从不建连, 扩展读数按路径位置输出, 不携带身份、地址或密钥.</summary>
    /// <returns>旧状态省略新增字段.</returns>
    [Fact]
    public async Task RequiresAnExistingPinAndKeepsLegacyStatusUnchanged()
    {
        await using var preview = new LivePreview(_a, _gateway);
        using var other = new TcpListener(PeerPath.Parse(_ab.Peer));
        other.Start();
        await preview.ApplyAsync([_ab], _key, false, _policy, () => { }, roaming: _left);
        await Task.Delay(5000);
        var status = Assert.Single(preview.Transports());
        Assert.False(other.Pending());
        Assert.Null(status.Selected);
        Assert.Contains("未验证对端身份", Program.FormatTransport(status));
        foreach (var command in new[] { "watch", "status" })
        {
            Assert.False(Program.UseExtendedStatus([command, "--json"]));
            Assert.True(Program.UseExtendedStatus([command, "--json", "--transport"]));
            Assert.True(Program.UseExtendedStatus([command]));
        }
        var legacy = new DaemonStatus(true);
        Assert.DoesNotContain(
            "transports",
            JsonSerializer.Serialize(legacy, VelaJson.Default.DaemonStatus)
        );
        var extended = legacy with { Transports = [status, new("TCP", false, "ready", 1.5)] };
        var json = JsonSerializer.Serialize(extended, VelaJson.Default.DaemonStatus);
        Assert.DoesNotContain(_a.ToString("N"), json);
        Assert.DoesNotContain(_ab.Peer, json);
        Assert.DoesNotContain(Convert.ToBase64String(_key), json);
        Assert.Equal(
            extended.Transports,
            JsonSerializer.Deserialize(json, VelaJson.Default.DaemonStatus)!.Transports
        );
    }

    /// <summary>验证方向和阶段绑定. 拒绝冒名签名、身份替换、错密钥、旧应答以及被篡改或重放的名称.</summary>
    /// <returns>只有本轮已登记设备的完整响应通过.</returns>
    [Fact]
    public async Task RejectsWrongKeyDevicePhaseAndReplayedProof()
    {
        Pin();
        using var send = new AesGcm(RandomNumberGenerator.GetBytes(32), 16);
        using var receive = new AesGcm(RandomNumberGenerator.GetBytes(32), 16);
        using var fake = new RoamingStore(_root, 3, _a, _key, []);
        var a = new TcpProof(send, receive, _left, _a, _left.Find(_ab)!);
        var b = new TcpProof(receive, send, _right, _b, _right.Find(_ba)!);
        var impostor = new TcpProof(send, receive, fake, _a, _left.Find(_ab)!);
        var swapped = new TcpProof(send, receive, _left, _b, _left.Find(_ab)!);
        var wrongKey = new TcpProof(receive, send, _left, _a, _left.Find(_ab)!);
        static async Task<bool> Read(TcpProof receiver, ReadOnlyMemory<byte> data, byte phase)
        {
            using var stream = new MemoryStream(data.ToArray());
            return await receiver.ReadAsync(stream, phase, default);
        }
        var hello = b.Write(TcpProof.Hello);
        await Assert.ThrowsAsync<AuthenticationTagMismatchException>(() =>
            Read(wrongKey, hello, TcpProof.Hello)
        );
        foreach (var probe in new[] { impostor, swapped, a })
            Assert.True(await Read(probe, hello, TcpProof.Hello));
        Assert.False(await Read(b, impostor.Write(TcpProof.Request), TcpProof.Request));
        Assert.False(await Read(b, swapped.Write(TcpProof.Request), TcpProof.Request));
        var request = a.Write(TcpProof.Request);
        await Assert.ThrowsAsync<AuthenticationTagMismatchException>(() =>
            Read(b, request, TcpProof.Ack)
        );
        Assert.True(await Read(b, request, TcpProof.Request));
        var reply = b.Write(TcpProof.Reply).ToArray();
        Assert.True(await Read(a, reply, TcpProof.Reply));
        var label = a.Write(TcpProof.NamedReport, 2, "名称").ToArray();
        var altered = label.ToArray();
        altered[^1] ^= 1;
        Assert.False(await Read(b, altered, TcpProof.NamedReport));
        Assert.Null(b.RemoteName);
        Assert.True(await Read(b, label, TcpProof.NamedReport));
        Assert.Equal("名称", b.RemoteName);
        b.Write(TcpProof.Reply);
        Assert.False(await Read(b, label, TcpProof.NamedReport));
        a.Write(TcpProof.Request);
        Assert.False(await Read(a, reply, TcpProof.Reply));
    }

    /// <summary>真实无关服务占用本地专口及远端同号端口, 拨入后不发送数据, 认证超时后退避并释放.</summary>
    /// <returns>裸 TCP 连接从未变为已验证测量.</returns>
    [Fact]
    public async Task BareConnectAndOccupiedListenerDoNotCountOrSendProof()
    {
        Pin();
        var local = PeerPath.Parse(_ab.Bind);
        using var occupied = new TcpListener(local);
        using var unrelated = new TcpListener(PeerPath.Parse(_ab.Peer));
        occupied.Start();
        unrelated.Start();
        await using var probe = new TcpBackup(_ab, _key, _a, _left, local, true, true);
        probe.Pulse(1, false, _left.Find(_ab));
        probe.Pulse(3_000_001, false, _left.Find(_ab));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var accepted = await unrelated.AcceptTcpClientAsync(timeout.Token);
        var clock = Stopwatch.StartNew();
        Assert.Null(probe.Status(false).Selected);
        Assert.Equal(0, await accepted.GetStream().ReadAsync(new byte[1], timeout.Token));
        Assert.InRange(clock.ElapsedMilliseconds, 1400, 3500);
        Assert.False(unrelated.Pending());
        Assert.Equal("unavailable", probe.Status(false).TcpState);
        Assert.Null(probe.Status(false).TcpRttMs);
        _log.WriteLine(
            $"silent service disconnected after {clock.ElapsedMilliseconds} ms, no data sent"
        );
    }

    /// <summary>非移动路径必须在发送前导前拒绝错误来源. 随即停止后原端口可再次独占.</summary>
    /// <returns>没有错误的认证状态或泄漏的监听.</returns>
    [Fact]
    public async Task WrongSourceOnFixedPathReleasesExclusivePort()
    {
        var fixedPath = _ba with { Path = "fixed", ExpectedId = null };
        Assert.True(_right.Pin(fixedPath, _a, _left.PublicKey));
        var bind = PeerPath.Parse(fixedPath.Bind);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var token = timeout.Token;
        await using (var probe = new TcpBackup(fixedPath, _key, _b, _right, bind, false, false))
        {
            probe.Pulse(1, false, _right.Find(fixedPath));
            probe.Pulse(3_000_001, false, _right.Find(fixedPath));
            await Task.Delay(250, token);
            using var client = new TcpClient(new IPEndPoint(_gateway, 0));
            await client.ConnectAsync(bind, token);
            await AssertClosedAsync(client, token);
            Assert.Null(probe.Status(false).Selected);
        }
        using var released = new TcpListener(bind) { ExclusiveAddressUse = true };
        released.Start();
    }

    /// <summary>未认证连接不允许并发持有多个读写任务. 半帧不会延长期限, 取消时立即释放.</summary>
    /// <returns>第二条连接仅在前一条超时并经过节流后才收到认证前导.</returns>
    [Fact]
    public async Task BoundsUnauthenticatedReadsAndReleasesPortOnCancellation()
    {
        Pin();
        var bind = PeerPath.Parse(_ba.Bind);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var token = timeout.Token;
        using var first = new TcpClient(AddressFamily.InterNetwork);
        using var second = new TcpClient(AddressFamily.InterNetwork);
        var buffer = new byte[TcpProof.HelloSize];
        await using (var probe = new TcpBackup(_ba, _key, _b, _right, bind, false, true))
        {
            probe.Pulse(1, false, _right.Find(_ba));
            probe.Pulse(3_000_001, false, _right.Find(_ba));
            await Task.Delay(250, token);
            await first.ConnectAsync(bind, token);
            await first.GetStream().ReadExactlyAsync(buffer, token);
            var clock = Stopwatch.StartNew();
            await second.ConnectAsync(bind, token);
            await Task.Delay(1250, token);
            await first.GetStream().WriteAsync(new byte[1], token);
            Assert.Equal(0, second.Available);
            await second.GetStream().ReadExactlyAsync(buffer, token);
            Assert.InRange(clock.ElapsedMilliseconds, 2500, 4100);
            Assert.Null(probe.Status(false).Selected);
            _log.WriteLine($"next inbound admitted after {clock.ElapsedMilliseconds} ms");
        }
        await AssertClosedAsync(second, token);
        using var released = new TcpListener(bind) { ExclusiveAddressUse = true };
        released.Start();
    }

    /// <summary>对端没有继续发送任何字节, 必须确认收到流结束或复位.</summary>
    /// <param name="client">测试客户端.</param>
    /// <param name="token">总期限.</param>
    /// <returns>已观察到断开.</returns>
    private static async Task AssertClosedAsync(TcpClient client, CancellationToken token)
    {
        try
        {
            Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1], token));
        }
        catch (IOException error)
            when (error.InnerException
                    is SocketException { SocketErrorCode: SocketError.ConnectionReset }
            )
        {
            // 接收方撤销未完成探测, 连接被立即复位.
        }
    }

    /// <summary>仅回收本例创建的隔离身份和临时目录.</summary>
    public void Dispose()
    {
        _left.Dispose();
        _right.Dispose();
        CryptographicOperations.ZeroMemory(_key);
        Directory.Delete(_root, true);
    }
}
