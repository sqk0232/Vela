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

/// <summary>仅在端点固定的 IPv4 回环上验证网络准入、单向测量和发现, 不借用真实网络.</summary>
/// <param name="log">只记录摘要.</param>
public sealed partial class NetworkTests(ITestOutputHelper log)
{
    private static readonly RoutePolicy Fast = new(
        MinSamples: 2,
        MaxAgeSeconds: 1,
        IntervalMs: 200
    );
    private static readonly PeerPath A = new(
        "A",
        "B",
        "primary",
        "127.0.0.1:53001",
        "127.0.0.1:53002"
    );
    private static readonly PeerPath B = Reverse(A);

    /// <summary>对方的名字与本地别名无关.</summary>
    private static PeerPath Reverse(PeerPath path) =>
        new(path.Remote, path.Local, "other-" + path.Path, path.Peer, path.Bind);

    /// <summary>向系统申请相互独立的临时回环地址, 不访问非回环网络.</summary>
    internal static PeerPath[] Pairs(int count)
    {
        var sockets = Enumerable
            .Range(0, count * 2)
            .Select(_ => new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            .ToArray();
        try
        {
            return Enumerable
                .Range(0, count)
                .Select(i => new PeerPath(
                    "local",
                    "node" + i,
                    "line" + i,
                    sockets[2 * i].Client.LocalEndPoint!.ToString()!,
                    sockets[2 * i + 1].Client.LocalEndPoint!.ToString()!
                ))
                .ToArray();
        }
        finally
        {
            foreach (var socket in sockets)
            {
                socket.Dispose();
            }
        }
    }

    /// <summary>有界等待回环状态, 不触发主动重试.</summary>
    internal static async Task UntilAsync(Func<bool> predicate)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!predicate())
        {
            await Task.Delay(40, stop.Token);
        }
    }

    /// <summary>固定报文编码, 使用实际发送长度.</summary>
    private static byte[] Write(ProbeSession sender, long now, int maxAge = 1)
    {
        var frame = new byte[ProbeSession.FrameSize];
        return frame[..sender.Write(frame, now, maxAge)];
    }

    /// <summary>以真实认证报文预热一对会话, 不依赖墙钟或 UDP 调度.</summary>
    /// <param name="a">本端会话.</param>
    /// <param name="b">对端会话.</param>
    /// <returns>最后一次双向进展的微秒时刻.</returns>
    private static long Warm(ProbeSession a, ProbeSession b)
    {
        for (long now = 200_000; now <= 6_000_000; now += 200_000)
        {
            b.Accept(Write(a, now, 10), now, 10);
            a.Accept(Write(b, now, 10), now, 10);
        }
        return 6_000_000;
    }

    /// <summary>容忍短抖动, 重放和乱序补洞不续期. 失效立即换路, 同会话恢复重新挑战且不重复发布发现.</summary>
    [Fact]
    public void SilenceSwitchesToBackupAndRequiresFreshEvidence()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var a = new ProbeSession(A, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var b = new ProbeSession(B, key, 0, Guid.NewGuid(), Guid.NewGuid());
        a.Discovery.Update(true, []);
        b.Discovery.Update(true, []);
        var now = Warm(a, b);
        var hole = Write(b, now + 200_000, 10);
        now += 400_000;
        b.Accept(Write(a, now, 10), now, 10);
        var last = Write(b, now, 10);
        Assert.True(a.Accept(last, now, 10));
        var selector = new RouteSelector("out", new(Confirmations: 3));
        var primary = a.Sample("primary", true, now, 10, 20);
        var backup = primary with { Path = "backup", DelayMs = 50 };
        Assert.Equal(
            "primary",
            LivePreview.Compare(selector, ProbeSession.Instant(now), [primary, backup]).SelectedPath
        );
        Assert.True(a.Accept(hole, now + 900_000, 10));
        Assert.False(a.Accept(last, now + 1_100_000, 10));
        var damaged = last.ToArray();
        damaged[^1] ^= 1;
        Assert.False(a.Accept(damaged, now + 1_200_000, 10));
        Assert.Equal(primary, a.Sample("primary", true, now + 1_200_000, 10, 20));
        Assert.True(a.Sample("primary", false, now + 1_200_000, 10).Samples >= 20);
        Assert.True(a.Sample("primary", true, now + 1_000_001, 1).Expired);
        now += 1_200_001;
        var expired = a.Sample("primary", true, now, 10, 20);
        Assert.True(expired.Expired);
        Assert.True(a.Sample("primary", false, now, 10).Expired);
        Assert.True(a.Neighbor(now, 10).Consent);
        Assert.Equal(
            "backup",
            LivePreview.Compare(selector, ProbeSession.Instant(now), [expired, backup]).SelectedPath
        );
        Assert.False(a.Accept(last, now, 10));
        Assert.False(a.Accept(Write(b, now, 10), now, 10));
        Assert.Equal(0, a.Sample("primary", false, now, 10).Samples);
        for (var i = 1; i <= 23; i++)
        {
            now += 200_000;
            b.Accept(Write(a, now, 10), now, 10);
            a.Accept(Write(b, now, 10), now, 10);
            Assert.False(a.Connected);
            if (i < 20)
            {
                Assert.True(a.Sample("primary", true, now, 10, 20).Samples < 20);
                Assert.True(a.Sample("primary", false, now, 10).Samples < 20);
            }
        }
        Assert.True(a.Sample("primary", true, now, 10, 20).Samples >= 20);
        Assert.True(a.Sample("primary", false, now, 10).Samples >= 20);
    }

    /// <summary>持续收到新序号但确认停滞时仅撤销出向. 迟到的旧探测确认和一次新确认均不足以恢复.</summary>
    [Fact]
    public void StalledAckExpiresOnlyOutgoing()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var a = new ProbeSession(A, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var b = new ProbeSession(B, key, 0, Guid.NewGuid(), Guid.NewGuid());
        var now = Warm(a, b);
        var delayed = Write(a, now + 200_000, 10);
        for (var i = 1; i <= 6; i++)
        {
            now += 200_000;
            Assert.True(a.Accept(Write(b, now, 10), now, 10));
        }
        Assert.True(b.Accept(delayed, now, 10));
        now += 200_000;
        Assert.True(a.Accept(Write(b, now, 10), now, 10));
        Assert.True(a.Sample("out", true, now, 10).Expired);
        var incoming = a.Sample("in", false, now, 10);
        Assert.True(incoming.Samples >= 20);
        Assert.Null(incoming.RttMs);
        for (int i = 1; i <= 20; i++)
        {
            now += 200_000;
            Assert.True(b.Accept(Write(a, now, 10), now, 10));
            Assert.True(a.Accept(Write(b, now, 10), now, 10));
            Assert.Equal(i == 20, a.Sample("out", true, now, 10, 20).Samples >= 20);
            Assert.False(a.Connected);
        }
    }

    /// <summary>确认连续前进时, 长于停报阈值的正常往返时间仍可用.</summary>
    [Fact]
    public void SlowButProgressingReportsRemainLive()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var a = new ProbeSession(A, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var b = new ProbeSession(B, key, 0, Guid.NewGuid(), Guid.NewGuid());
        var delayed = new Queue<byte[]>();
        long now = 0;
        for (int i = 0; i < 60; i++)
        {
            now += 200_000;
            delayed.Enqueue(Write(a, now, 10));
            if (delayed.Count > 8)
            {
                b.Accept(delayed.Dequeue(), now, 10);
            }
            a.Accept(Write(b, now, 10), now, 10);
        }
        var sample = a.Sample("out", true, now, 10, 20);
        Assert.True(sample.Samples >= 20);
        Assert.Equal(1600, sample.RttMs);
    }

    /// <summary>配置失败不启动新链路且保留旧链路. 撤销全部授权后无发送, 可从空状态重新启动.</summary>
    /// <returns>所有本机临时端点已释放.</returns>
    [Fact]
    public async Task SendsOnlyOnCommittedLinks()
    {
        var paths = Pairs(2);
        var key = RandomNumberGenerator.GetBytes(32);
        using var first = new UdpClient(PeerPath.Parse(paths[0].Peer));
        using var second = new UdpClient(PeerPath.Parse(paths[1].Peer));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var monitor = new LivePreview(Guid.NewGuid());
        await monitor.ApplyAsync([paths[0]], key, false, Fast, () => { });
        await first.ReceiveAsync(timeout.Token);
        await Assert.ThrowsAsync<IOException>(() =>
            monitor.ApplyAsync(paths, key, false, Fast, () => throw new IOException())
        );
        await first.ReceiveAsync(timeout.Token);
        Assert.Equal(0, second.Available);
        Assert.Equal(2, monitor.Next(Fast).Directions.Length);
        await monitor.ApplyAsync(paths, key, false, Fast, () => { });
        var added = await second.ReceiveAsync(timeout.Token);
        Assert.Equal(PeerPath.Parse(paths[1].Bind), added.RemoteEndPoint);
        await monitor.ApplyAsync([], null, true, Fast, () => { });
        Assert.Empty(monitor.Next(Fast).Directions);
        var pending = second.Available;
        await Task.Delay(450, timeout.Token);
        Assert.Equal(pending, second.Available);
        using var unbound = new UdpClient(PeerPath.Parse(paths[0].Bind));
        await monitor.ApplyAsync([paths[1]], key, false, Fast, () => { });
        Assert.Equal(
            PeerPath.Parse(paths[1].Bind),
            (await second.ReceiveAsync(timeout.Token)).RemoteEndPoint
        );
        Assert.Equal(0, monitor.Publications);
    }

    /// <summary>禁用通配、特殊用途、组播、非规范输入、特权端口和不允许的本地地址.</summary>
    /// <param name="value">必须拒绝的完整端点.</param>
    [Theory]
    [InlineData("0.0.0.0:2000")]
    [InlineData("127.0.0.1:0")]
    [InlineData("192.168.1.255:2100")]
    [InlineData("10.0.0.1:80")]
    [InlineData("224.0.0.1:2100")]
    [InlineData("0.1.2.3:2100")]
    [InlineData("169.254.15.1:2100")]
    [InlineData("192.0.0.9:2100")]
    [InlineData("192.0.2.12:2100")]
    [InlineData("192.31.196.10:2100")]
    [InlineData("192.52.193.4:2100")]
    [InlineData("192.88.99.2:2100")]
    [InlineData("192.175.48.8:2100")]
    [InlineData("198.18.0.1:2100")]
    [InlineData("198.19.255.3:2100")]
    [InlineData("198.51.100.3:2100")]
    [InlineData("203.0.113.9:2100")]
    [InlineData("239.255.255.1:2100")]
    [InlineData("240.0.0.1:2100")]
    [InlineData("255.255.255.255:2100")]
    [InlineData("8.8.8.0:2100")]
    [InlineData("8.8.8.255:2100")]
    [InlineData("8.8.8.8:1023")]
    [InlineData("8.8.8.8:65536")]
    [InlineData("8.8.8.8:02100")]
    [InlineData("008.8.8.8:2100")]
    [InlineData("[::ffff:8.8.8.8]:2100")]
    [InlineData("127.1:2100")]
    [InlineData("example.test:2100")]
    public void RejectsUnsafeBindings(string value)
    {
        Assert.Throws<InvalidDataException>(() => PeerPath.Parse(value));
    }

    /// <summary>公网和固定映射均只在内存交换认证帧. 真实绑定不同, 对外端点须严格反向匹配.</summary>
    /// <param name="mapped">双方是否采用不同于绑定的固定映射.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AuthenticatesOnlyMatchingPublicEndpoints(bool mapped)
    {
        const string first = "8.8.8.8:41001";
        const string second = "1.1.1.1:41002";
        var pathA = A with
        {
            Bind = mapped ? "10.0.0.1:31001" : first,
            Peer = second,
            Advertise = mapped ? first : null,
        };
        var pathB = B with
        {
            Bind = mapped ? "172.16.0.2:31002" : second,
            Peer = first,
            Advertise = mapped ? second : null,
        };
        var key = RandomNumberGenerator.GetBytes(32);
        using var a = new ProbeSession(pathA, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var b = new ProbeSession(pathB, key, 0, Guid.NewGuid(), Guid.NewGuid());
        var now = Warm(a, b);
        Assert.True(a.Sample("out", true, now, 10).Samples >= 20);
        Assert.True(b.Sample("in", false, now, 10).Samples >= 20);
        var frame = new byte[ProbeSession.ConfirmSize];
        Assert.True(a.WriteConfirm(frame, now + 20_000, 10));
        Assert.Equal(now + 20_000, b.AcceptConfirm(frame, now + 20_000, 10));
        foreach (
            var invalid in new[]
            {
                pathB with
                {
                    Advertise = "1.1.1.1:41003",
                },
                pathB with
                {
                    Peer = "8.8.4.4:41001",
                },
            }
        )
        {
            using var wrong = new ProbeSession(invalid, key, 0, Guid.NewGuid(), Guid.NewGuid());
            for (var i = 0; i < 5; i++)
            {
                now += 200_000;
                Assert.False(wrong.Accept(Write(a, now, 10), now, 10));
            }
            Assert.Empty(Write(wrong, now, 10));
            Assert.NotEmpty(Write(wrong, now + 60_000_000, 10));
        }
    }

    /// <summary>三节点仅在内存中认证. 介绍者只转交已同意的原始端点, 映射方保留真实绑定并使用新公网端口.</summary>
    /// <param name="target">另一侧可达的公网或私网地址.</param>
    [Theory]
    [InlineData("1.1.1.1:41003")]
    [InlineData("192.168.50.8:41003")]
    public void MixedDiscoveryPreservesMappedIdentityAndPinnedPeer(string target)
    {
        var self = Guid.NewGuid();
        var bridge = Guid.NewGuid();
        var other = Guid.NewGuid();
        var key = RandomNumberGenerator.GetBytes(32);
        var ab = new PeerPath("A", "B", "ab", "10.0.0.1:31001", "9.9.9.9:41002")
        {
            Advertise = "8.8.8.8:41001",
        };
        var ba = new PeerPath("B", "A", "ba", ab.Peer, ab.LocalEndpoint);
        var cb = new PeerPath("C", "B", "cb", target, "172.16.0.9:41004");
        var bc = Reverse(cb);
        using var a = new ProbeSession(ab, key, 0, Guid.NewGuid(), self);
        using var b1 = new ProbeSession(ba, key, 0, Guid.NewGuid(), bridge);
        using var b2 = new ProbeSession(bc, key, 0, Guid.NewGuid(), bridge);
        using var c = new ProbeSession(cb, key, 0, Guid.NewGuid(), other);
        foreach (var session in new[] { a, b1, b2, c })
        {
            session.Discovery.Update(true, []);
            Assert.False(session.Neighbor(0, 10).Consent);
        }
        Warm(a, b1);
        var now = Warm(c, b2);
        var first = b1.Neighbor(now, 10);
        var second = b2.Neighbor(now, 10);
        Assert.True(first.Consent && second.Consent);
        Assert.Equal(self, first.Direct);
        Assert.Equal(other, second.Direct);
        b1.Discovery.Update(true, [new(second.Direct, bc.Peer)]);
        b2.Discovery.Update(true, [new(first.Direct, ba.Peer)]);
        now += 200_000;
        Assert.True(b1.Accept(Write(a, now, 10), now, 10));
        Assert.True(b2.Accept(Write(c, now, 10), now, 10));
        var toA = Write(b1, now, 10);
        using var isolated = new ProbeSession(
            ab,
            RandomNumberGenerator.GetBytes(32),
            0,
            Guid.NewGuid(),
            self
        );
        isolated.Discovery.Update(true, []);
        Assert.False(isolated.Accept(toA, now, 10));
        Assert.Empty(isolated.Neighbor(now, 10).Offers);
        Assert.True(a.Accept(toA, now, 10));
        Assert.True(c.Accept(Write(b2, now, 10), now, 10));
        var offerA = Assert.Single(a.Neighbor(now, 10).Offers);
        var offerC = Assert.Single(c.Neighbor(now, 10).Offers);
        Assert.Equal(ab.Advertise, offerC.Endpoint);
        Assert.Equal(cb.Bind, offerA.Endpoint);
        var context = RandomNumberGenerator.GetBytes(32);
        var choice = Discovery.Suggest(ab, offerA, self, context);
        Assert.NotEqual(
            choice.Id,
            Discovery.Suggest(ab with { Advertise = "8.8.4.4:41001" }, offerA, self, context).Id
        );
        var ac = choice.ToPath("A");
        var ca = Discovery.Suggest(cb, offerC, other, context).ToPath("C");
        Assert.StartsWith("10.0.0.1:", ac.Bind);
        Assert.StartsWith("8.8.8.8:", ac.Advertise);
        Assert.Equal(ac.LocalEndpoint, ca.Peer);
        Assert.Equal(ca.LocalEndpoint, ac.Peer);
        Assert.Equal(other, ac.ExpectedId);
        Assert.Equal(self, ca.ExpectedId);
        var changed = choice.ToPath("A", "8.8.4.4:41005");
        Assert.Equal(ac with { Advertise = "8.8.4.4:41005" }, changed);
        using var directA = new ProbeSession(ac, key, 0, Guid.NewGuid(), self);
        using var directC = new ProbeSession(ca, key, 0, Guid.NewGuid(), other);
        now = Warm(directA, directC);
        Assert.True(directA.Sample("ac", true, now, 10).Samples >= 20);
        Assert.True(directC.Sample("ca", true, now, 10).Samples >= 20);
        using var pinned = new ProbeSession(ac, key, 0, Guid.NewGuid(), self);
        using var different = new ProbeSession(ca, key, 0, Guid.NewGuid(), Guid.NewGuid());
        now = Warm(pinned, different);
        Assert.Equal(0, pinned.Sample("ac", true, now, 10).Samples);
        a.Discovery.Update(false, []);
        Assert.Empty(a.Neighbor(now, 10).Offers);
    }

    /// <summary>未授权发现不会接受内容. 即使来自已认证链路也须按相同单播和端口规则过滤每个候选.</summary>
    [Fact]
    public void DiscoveryDropsUnsafeOffersBeforeStoringThem()
    {
        var discovery = new Discovery();
        var frame = new byte[46];
        frame[0] = 1;
        frame[1] = 2;
        Guid.NewGuid().TryWriteBytes(frame.AsSpan(2));
        IPAddress.Parse("224.0.0.1").TryWriteBytes(frame.AsSpan(18), out _);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(22), 41002);
        var id = Guid.NewGuid();
        id.TryWriteBytes(frame.AsSpan(24));
        IPAddress.Parse("8.8.8.8").TryWriteBytes(frame.AsSpan(40), out _);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(44), 41003);
        discovery.Read(frame);
        Assert.Empty(discovery.Snapshot(id).Offers);
        discovery.Update(true, []);
        discovery.Read(frame);
        Assert.Equal(
            new Discovery.Neighbor(id, "8.8.8.8:41003"),
            Assert.Single(discovery.Snapshot(id).Offers)
        );
        discovery.Clear();
        frame[45] = 0;
        discovery.Read(frame);
        Assert.Empty(discovery.Snapshot(id).Offers);
    }

    /// <summary>错误密钥、错误网络、重放、截断、反射、其他路径和重启后旧会话不参与选路.</summary>
    [Fact]
    public void RejectsMispairedAndReplayedFrames()
    {
        var name = Guid.NewGuid().ToString("N");
        var password = Guid.NewGuid().ToString("N");
        Assert.Throws<ArgumentException>(() => NetworkCredential.Derive("", password));
        Assert.Throws<ArgumentException>(() => NetworkCredential.Derive(name, ""));
        Assert.Throws<ArgumentException>(() => NetworkCredential.Derive(name, new string('x', 18)));
        var key = NetworkCredential.Derive(name, password);
        using var a = new ProbeSession(A, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var b = new ProbeSession(
            B,
            NetworkCredential.Derive(name, password),
            0,
            Guid.NewGuid(),
            Guid.NewGuid()
        );
        using var wrong = new ProbeSession(
            B,
            NetworkCredential.Derive(name, password + "x"),
            0,
            Guid.NewGuid(),
            Guid.NewGuid()
        );
        using var other = new ProbeSession(
            B,
            NetworkCredential.Derive(name + "x", password),
            0,
            Guid.NewGuid(),
            Guid.NewGuid()
        );
        using var path = new ProbeSession(
            B with
            {
                Peer = "127.0.0.1:53444",
            },
            key,
            0,
            Guid.NewGuid(),
            Guid.NewGuid()
        );
        byte[] packet = [];
        for (int i = 1; i <= 12; i++)
        {
            long now = i * 200000;
            packet = Write(a, now);
            Assert.Equal(ProbeSession.BaseSize, packet.Length);
            Assert.False(wrong.Accept(packet, now, 1));
            Assert.False(other.Accept(packet, now, 1));
            Assert.False(path.Accept(packet, now, 1));
            Assert.False(a.Accept(packet, now, 1));
            Assert.False(b.Accept(packet[..^1], now, 1));
            Assert.False(b.Accept([.. packet, 0], now, 1));
            var tampered = packet.ToArray();
            tampered[^1] ^= 1;
            Assert.False(b.Accept(tampered, now, 1));
            b.Accept(packet, now + 7000, 1);
            Assert.False(b.Accept(packet, now + 7500, 1));
            a.Accept(Write(b, now + 10000), now + 18000, 1);
        }
        var sample = b.Sample("path", false, 2500000, 1);
        Assert.True(sample.Samples >= 8);
        Assert.Equal(15, sample.RttMs);
        Assert.Equal(0, sample.Lost);
        using var restarted = new ProbeSession(A, key, 2500000, Guid.NewGuid(), Guid.NewGuid());
        Assert.False(b.Accept(Write(restarted, 2500000), 2500010, 1));
        Assert.Equal(sample, b.Sample("path", false, 2500020, 1));
        Assert.True(b.Sample("path", false, 3500000, 1).Expired);
        Assert.False(b.Accept(packet, 3500001, 1));
        Assert.False(b.Accept(Write(a, 3500002), 3500003, 1));
        Assert.Equal(0, b.Sample("path", false, 3500004, 1).Samples);
        for (int i = 0; i < 10; i++)
        {
            long now = 3700000 + i * 200000;
            b.Accept(Write(restarted, now), now + 1000, 1);
            restarted.Accept(Write(b, now + 2000), now + 3000, 1);
        }
        Assert.True(b.Sample("path", false, 5600000, 1).Samples >= 5);
        Assert.False(b.Accept(packet, 5600001, 1));
    }

    /// <summary>核对乱序补洞和独立方向相对基线, 不以往返时间替代单向质量.</summary>
    [Fact]
    public void OrdersAndComparesOnlyMatchingClocks()
    {
        var window = new ReceiveWindow();
        Assert.True(window.Add(1, -1_000_000));
        Assert.True(window.Add(3, -997_000));
        Assert.Equal(1, window.Measure().Lost);
        Assert.True(window.Add(2, -998_000));
        Assert.False(window.Add(2, -100));
        Assert.Equal(0, window.Measure().Lost);
        Assert.Equal(1.5, window.Measure().JitterMs);
        var at = DateTimeOffset.UnixEpoch;
        var clock = Guid.NewGuid();
        var slow = new PathSample("slow", at, 50, 0, 0, 0, Relative: true, RttMs: 40)
        {
            Clock = clock,
            MinimumUs = 55000,
        };
        var fast = slow with { Path = "fast", MinimumUs = 5000, RttMs = 110 };
        Assert.Equal("fast", LivePreview.Compare(new("out", Fast), at, [slow, fast]).SelectedPath);
        Assert.Equal(
            "slow",
            LivePreview.Compare(new("in", Fast), at, [slow, fast with { Lost = 35 }]).SelectedPath
        );
        Assert.Null(
            LivePreview
                .Compare(new("out", Fast), at, [slow, fast with { Clock = Guid.NewGuid() }])
                .SelectedPath
        );
    }

    /// <summary>在真实 UDP 回环上检查错配停发、轮换恢复及三阶段各九帧不携带输入、静态网络名摘要或派生凭据.</summary>
    /// <returns>已检查实际收发与路径状态.</returns>
    [Fact]
    public async Task InspectsOnlyLoopbackWireBytes()
    {
        var path = Pairs(1)[0];
        var name = Guid.NewGuid().ToString("N");
        var password = Guid.NewGuid().ToString("N");
        var key = NetworkCredential.Derive(name, password);
        var forbidden = new List<byte[]>
        {
            SHA256.HashData(Encoding.UTF8.GetBytes(name))[..8],
            key,
        };
        foreach (var text in new[] { name, password })
        {
            var raw = Encoding.UTF8.GetBytes(text);
            forbidden.Add(raw);
            forbidden.Add(Encoding.Unicode.GetBytes(text));
            forbidden.Add(Convert.FromHexString(text));
            forbidden.Add(Encoding.ASCII.GetBytes(Convert.ToBase64String(raw)));
            forbidden.Add(Encoding.ASCII.GetBytes(Convert.ToHexString(raw)));
            forbidden.Add(Encoding.ASCII.GetBytes(Convert.ToHexStringLower(raw)));
        }
        using var peer = new UdpClient(PeerPath.Parse(path.Peer));
        using var outsider = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = PeerPath.Parse(path.Bind);
        await using var link = new LivePreview(Guid.NewGuid());
        await link.ApplyAsync([path], key, false, Fast, () => { });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var headers = new HashSet<string>();
        // 错配第五帧触发暂停, 轮换后继续核对余下四帧, 保留三阶段共 27 帧的线上内容检查.
        foreach (var (stage, count) in new[] { (0, 5), (0, 4), (1, 9), (2, 9) })
        {
            var current = stage == 0 ? RandomNumberGenerator.GetBytes(32) : key;
            if (headers.Count != 0)
            {
                await link.ApplyAsync([path], key, true, Fast, () => { });
            }
            using var receiver = new ProbeSession(
                Reverse(path),
                current,
                PeerLink.Now,
                Guid.NewGuid(),
                Guid.NewGuid()
            );
            for (int i = 0; i < count; i++)
            {
                var message = await peer.ReceiveAsync(stop.Token);
                Assert.Equal(endpoint, message.RemoteEndPoint);
                var frame = message.Buffer;
                Assert.Equal(ProbeSession.BaseSize, frame.Length);
                Assert.True(headers.Add(Convert.ToHexString(frame.AsSpan(0, 20))));
                Assert.All(
                    forbidden,
                    item => Assert.Equal(-1, frame.AsSpan().IndexOf(item.AsSpan()))
                );
                byte[] reply;
                if (stage == 0)
                {
                    // 模拟双方各自独立发送第五帧, 收到对端错配帧后两端均应停发.
                    reply = Write(receiver, PeerLink.Now);
                    Assert.False(receiver.Accept(frame, PeerLink.Now, 1));
                }
                else
                {
                    receiver.Accept(frame, PeerLink.Now, 1);
                    reply = Write(receiver, PeerLink.Now);
                }
                Assert.Equal(ProbeSession.BaseSize, reply.Length);
                await outsider.SendAsync(reply, endpoint, stop.Token);
                await peer.SendAsync(reply, endpoint, stop.Token);
            }
            await Task.Delay(50, stop.Token);
            var sample = link.Next(Fast);
            Assert.Equal(2, sample.Directions.Length);
            if (headers.Count == 5)
            {
                Assert.Empty(Write(receiver, PeerLink.Now));
                Assert.All(
                    sample.Directions,
                    direction =>
                    {
                        Assert.Null(direction.SelectedPath);
                        var candidate = Assert.Single(direction.Candidates);
                        Assert.Equal("failed", candidate.State);
                        Assert.Equal(0, candidate.Samples);
                        Assert.Null(candidate.Score);
                        Assert.Null(candidate.LossPercent);
                        Assert.Null(candidate.RttMs);
                    }
                );
                await Task.Delay(450, stop.Token);
                Assert.Equal(0, peer.Available);
            }
            Assert.All(
                sample.Directions,
                d => Assert.Equal(stage > 0, Assert.Single(d.Candidates).Samples >= 3)
            );
        }
        Assert.Equal(27, headers.Count);
        log.WriteLine(
            $"回环帧 {headers.Count}, 错配/认证/换会话各 9, 每帧 {ProbeSession.BaseSize} 字节."
        );
    }

    /// <summary>单跳只在首次或重连后发布, 用户确认后 A 和 C 建立独立的双向真实链路.</summary>
    [Fact]
    public async Task DiscoversOnceAfterConsentAndConfirmsDirectly()
    {
        var paths = Pairs(2);
        var ab = paths[0];
        var ba = Reverse(ab) with { Local = "local", Remote = "A" };
        var bc = paths[1];
        var cb = Reverse(bc);
        var key = RandomNumberGenerator.GetBytes(32);
        await using var a = new LivePreview(Guid.NewGuid());
        await using var b = new LivePreview(Guid.NewGuid());
        await using var c = new LivePreview(Guid.NewGuid());
        await a.ApplyAsync([ab], key, false, Fast, () => { });
        await b.ApplyAsync([ba, bc], key, false, Fast, () => { });
        await c.ApplyAsync([cb], key, false, Fast, () => { });
        await UntilAsync(() => b.Next(Fast).Directions.All(d => d.SelectedPath != null));
        Assert.Empty(a.Discover());
        Assert.Equal(0, b.Publications);
        a.SetDiscovery(true);
        b.SetDiscovery(true);
        c.SetDiscovery(true);
        await Task.Delay(700);
        Assert.Equal(0, b.Publications);
        await c.ApplyAsync([cb], RandomNumberGenerator.GetBytes(32), true, Fast, () => { });
        await Task.Delay(1250);
        Assert.Empty(a.Discover());
        Assert.Empty(c.Discover());
        Assert.Equal(0, b.Publications);
        await c.ApplyAsync([cb], key, true, Fast, () => { });
        await UntilAsync(() => a.Discover().Length == 1 && c.Discover().Length == 1);
        var first = Assert.Single(a.Discover());
        Assert.Equal(1, b.Publications);
        using (var untouched = new UdpClient(PeerPath.Parse(first.Peer)))
        {
            await Task.Delay(800);
            Assert.Equal(0, untouched.Available);
        }
        Assert.Equal(1, b.Publications);
        a.Ignore(first.Id);
        Assert.Empty(a.Discover());
        a.SetDiscovery(false);
        a.SetDiscovery(true);
        await Task.Delay(500);
        Assert.Empty(a.Discover());
        await c.ApplyAsync([], null, true, Fast, () => { });
        await Task.Delay(1300);
        await c.ApplyAsync([cb], key, true, Fast, () => { });
        await UntilAsync(() => a.Discover().Length == 1 && c.Discover().Length == 1);
        Assert.Equal(2, b.Publications);
        var ac = a.SuggestedPath(Assert.Single(a.Discover()));
        var ca = c.SuggestedPath(Assert.Single(c.Discover()));
        Assert.Equal(ca.Peer, ac.Bind);
        Assert.Equal(ca.Bind, ac.Peer);
        await a.ApplyAsync([ab, ac], key, false, Fast, () => { });
        await c.ApplyAsync([cb, ca], key, false, Fast, () => { });
        await UntilAsync(() =>
            a.Next(Fast).Directions.Count(d => d.SelectedPath == ac.Path) == 2
            && c.Next(Fast).Directions.Count(d => d.SelectedPath == ca.Path) == 2
        );
        Assert.Empty(a.Discover());
        a.SetDiscovery(false);
        Assert.Contains(a.Next(Fast).Directions, d => d.SelectedPath == ac.Path);
    }

    /// <summary>多来源到达顺序不影响 GUID 去重, 同一设备在另一网络使用独立的端口选择上下文.</summary>
    [Fact]
    public void MergesByGuidWithoutChangingConfirmedAddresses()
    {
        var self = Guid.NewGuid();
        var target = Guid.NewGuid();
        var secret = RandomNumberGenerator.GetBytes(32);
        var one = Discovery.Suggest(A, new(target, "127.0.0.1:51311"), self, secret);
        var two = Discovery.Suggest(
            A with
            {
                Path = "backup",
            },
            new(target, "127.0.0.2:51313"),
            self,
            secret
        );
        var extra = Discovery.Suggest(A, new(Guid.NewGuid(), "127.0.0.3:51311"), self, secret);
        Assert.NotEqual(one.Id, two.Id);
        var visible = LivePreview.Merge([one, two, extra, one]);
        Assert.Equal(2, visible.Length);
        var merged = Assert.Single(visible, item => item.Id == two.Id);
        Assert.Equal(one, Assert.Single(merged.Alternatives!));
        Assert.Equal(
            visible.Select(item => item.Id),
            LivePreview.Merge([extra, two, one]).Select(item => item.Id)
        );
    }
}
