using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Vela.Cli;
using Vela.Core;
using Xunit;

namespace Vela.Tests;

/// <summary>两个真实 PeerLink 经过回环网关, 公网地址只参与原有身份验证, 不向外部发包.</summary>
public sealed class PortRecoveryTests
{
    private static readonly IPAddress Gateway = IPAddress.Parse("127.62.8.1");
    private static readonly PeerPath First = new(
        "HK",
        "Server",
        "direct",
        "10.2.0.1:40001",
        "8.8.8.8:40002"
    )
    {
        Advertise = "1.1.1.1:40001",
    };
    private static readonly PeerPath Second = new(
        "Server",
        "HK",
        "direct",
        "10.2.0.2:30002",
        First.LocalEndpoint
    )
    {
        Advertise = First.Peer,
    };

    /// <summary>未授权的路径类型保持内核过滤. 端口不变的本机映射也能验证对端的漂移.</summary>
    [Fact]
    public void OnlyManualPublicMappingsCanCheckPorts()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var mapped = Session(First, key);
        Assert.True(mapped.CanRecoverPort);
        foreach (
            var path in new[]
            {
                First with
                {
                    Advertise = null,
                },
                First with
                {
                    ExpectedId = Guid.NewGuid(),
                },
                First with
                {
                    Peer = "192.168.1.2:41000",
                },
                First with
                {
                    Peer = "100.88.1.2:41000",
                },
                NetworkTests.Pairs(1)[0],
            }
        )
        {
            using var fixedPeer = Session(path, key);
            Assert.False(fixedPeer.CanRecoverPort);
        }
    }

    /// <summary>验证候选, 控制帧和正式质量握手互相隔离, 旧会话和错误网络均不能使用回程证明.</summary>
    [Fact]
    public void RequiresFreshProofAtSamePortBeforeNewQualityHandshake()
    {
        const int port = 45001;
        var key = RandomNumberGenerator.GetBytes(32);
        using var a = Session(First, key);
        using var b = Session(Second, key);
        using var wrong = Session(First, RandomNumberGenerator.GetBytes(32));
        using var restart = Session(First, key);
        using var other = Session(First with { Advertise = "1.1.1.1:40003" }, key);
        var challenge = new byte[ProbeSession.ProofSize];
        var reply = new byte[ProbeSession.ProofSize];
        var unused = new byte[ProbeSession.ProofSize];
        var hello = Write(b, 100_000);
        Assert.Equal(default, a.CheckPort(hello, 80, true, 100_000, 10, challenge));
        Assert.Equal(default, a.CheckPort(hello, port, true, 100_000, 10, challenge));
        Assert.Equal(default, a.CheckPort(hello, port, true, 300_000, 10, challenge));
        var next = Write(b, 500_000);
        Assert.Equal((true, false), a.CheckPort(next, port, true, 500_000, 10, challenge));
        Assert.True(challenge.Length < next.Length);
        Assert.Equal(0, a.ProgressAt);
        Assert.Equal(default, a.CheckPort(Write(b, 700_000), port + 1, true, 700_000, 10, unused));
        Assert.False(b.Accept(challenge, 710_000, 10));
        Assert.Equal(0, b.AcceptConfirm(challenge, 710_000, 10));
        Assert.Equal(default, a.CheckPort(challenge, port, true, 710_000, 10, unused));
        Assert.Equal((true, false), b.CheckPort(challenge, 40001, false, 720_000, 10, reply));
        Assert.Equal(default, b.CheckPort(challenge, 40001, false, 950_000, 10, unused));
        Assert.Equal(default, wrong.CheckPort(reply, port, true, 950_000, 10, unused));
        Assert.Equal(default, restart.CheckPort(reply, port, true, 950_000, 10, unused));
        Assert.Equal(default, other.CheckPort(reply, port, true, 950_000, 10, unused));
        var forged = reply.ToArray();
        forged[^1] ^= 1;
        Assert.Equal(default, a.CheckPort(forged, port, true, 970_000, 10, unused));
        Assert.Equal(default, a.CheckPort(reply, port + 1, true, 990_000, 10, unused));
        Assert.Equal(default, a.CheckPort(reply, 40002, false, 1_000_000, 10, unused));
        Assert.Equal((false, true), a.CheckPort(reply, port, true, 1_050_000, 10, unused));
        Assert.Equal(default, a.CheckPort(reply, port, true, 1_200_000, 10, unused));
        Assert.False(a.Accept(next, 1_200_000, 10));
        Assert.False(a.WriteConfirm(unused, 1_200_000, 10));
        Assert.False(a.Connected);
        Assert.Equal(0, a.Sample("direct", true, 1_200_000, 10).Samples);
        Assert.Equal(0, a.Sample("direct", false, 1_200_000, 10).Samples);
        Assert.Equal(Guid.Empty, a.Neighbor(1_200_000, 10).Direct);
    }

    /// <summary>不因迟到回复换端口. 超时后要有新证据, 受限期间也不能接受新的证明.</summary>
    [Fact]
    public void ExpiredProofAndBlockedSessionCannotPromote()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var a = Session(First, key);
        using var b = Session(Second, key);
        using var wrong = Session(Second, RandomNumberGenerator.GetBytes(32));
        var challenge = new byte[ProbeSession.ProofSize];
        var reply = new byte[ProbeSession.ProofSize];
        Assert.Equal(default, a.CheckPort(Write(b, 200_000), 43000, true, 200_000, 10, challenge));
        var second = Write(b, 400_000);
        Assert.True(a.CheckPort(second, 43000, true, 400_000, 10, challenge).Send);
        Assert.True(b.CheckPort(challenge, 40001, false, 410_000, 10, reply).Send);
        Assert.Equal(default, a.CheckPort(reply, 43000, true, 1_600_001, 10, challenge));
        Assert.Equal(default, a.CheckPort(second, 43000, true, 1_700_000, 10, challenge));
        Assert.Equal(
            default,
            a.CheckPort(Write(b, 1_800_000), 43000, true, 1_800_000, 10, challenge)
        );
        Assert.True(a.CheckPort(Write(b, 2_000_000), 43000, true, 2_000_000, 10, challenge).Send);
        Assert.Equal(default, a.CheckPort(reply, 43000, true, 2_010_000, 10, challenge));
        Assert.True(b.CheckPort(challenge, 40001, false, 2_020_000, 10, reply).Send);
        for (int i = 0; i < 5; i++)
            Assert.False(a.Accept(Write(wrong, 2_030_000), 2_030_000, 10));
        Assert.Empty(Write(a, 2_040_000));
        Assert.Equal(default, a.CheckPort(reply, 43000, true, 2_050_000, 10, challenge));
        Assert.Equal(
            default,
            a.CheckPort(Write(b, 3_900_000), 43000, true, 3_900_000, 10, challenge)
        );
        Assert.Empty(Write(a, 62_029_999));
        Assert.NotEmpty(Write(a, 62_030_000));
    }

    /// <summary>健康质量会话拒绝其他端口, 失效后仍核对已知设备和会话, 不能利用旧帧切换.</summary>
    [Fact]
    public void LivePathAndKnownDeviceStayBound()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var a = Session(First, key);
        using var b = Session(Second, key);
        using var stranger = Session(Second, key);
        a.Discovery.Update(true, []);
        b.Discovery.Update(true, []);
        byte[] old = [];
        for (long now = 200_000; now <= 2_000_000; now += 200_000)
        {
            b.Accept(Write(a, now), now, 10);
            old = Write(b, now);
            a.Accept(old, now, 10);
        }
        var known = a.Neighbor(2_000_000, 10);
        Assert.NotEqual(Guid.Empty, known.Direct);
        var proof = new byte[ProbeSession.ProofSize];
        var reply = new byte[ProbeSession.ProofSize];
        for (long now = 2_200_000; now <= 3_200_000; now += 200_000)
            Assert.Equal(default, a.CheckPort(Write(b, now), 44000, true, now, 10, proof));
        Assert.Equal(known.Direct, a.Neighbor(3_200_000, 10).Direct);
        Assert.Equal(default, a.CheckPort(old, 44000, true, 3_400_000, 10, proof));
        Assert.Equal(
            default,
            a.CheckPort(Write(stranger, 3_600_000), 44000, true, 3_600_000, 10, proof)
        );
        Assert.True(
            a.CheckPort(Write(stranger, 3_800_000), 44000, true, 3_800_000, 10, proof).Send
        );
        Assert.True(stranger.CheckPort(proof, 40001, false, 3_810_000, 10, reply).Send);
        Assert.Equal(default, a.CheckPort(reply, 44000, true, 3_820_000, 10, proof));
        Assert.Equal(2_000_000, a.ProgressAt);
    }

    /// <summary>在内存内创建独立时钟及设备的测试会话.</summary>
    /// <param name="path">合成授权路径.</param>
    /// <param name="key">临时网络凭据.</param>
    /// <returns>待释放的正式会话.</returns>
    private static ProbeSession Session(PeerPath path, byte[] key) =>
        new(path, key, 0, Guid.NewGuid(), Guid.NewGuid());

    /// <summary>按真实长度生成单个已认证质量帧.</summary>
    /// <param name="session">发送方.</param>
    /// <param name="now">单调微秒数.</param>
    /// <returns>完整质量帧.</returns>
    private static byte[] Write(ProbeSession session, long now)
    {
        var frame = new byte[ProbeSession.FrameSize];
        return frame[..session.Write(frame, now, 10)];
    }

    /// <summary>实际套接字拒绝异址的正确报文及同址的错误凭据. 轮换后不接收上个网络的在途回复.</summary>
    /// <returns>整个过程只有一个等长验证回复, 所有定时质量帧仍只到固定地址.</returns>
    [Fact]
    public async Task RejectsOtherAddressBadCredentialsAndReplyAfterRotation()
    {
        using var fixedPort = new UdpClient(new IPEndPoint(Gateway, 0));
        using var candidate = new UdpClient(new IPEndPoint(Gateway, 0));
        using var elsewhere = new UdpClient(new IPEndPoint(IPAddress.Parse("127.62.8.2"), 0));
        var bind = PeerPath.Parse(NetworkTests.Pairs(1)[0].Bind);
        var path = First with
        {
            Bind = $"10.2.0.1:{bind.Port}",
            Peer = $"8.8.8.8:{Port(fixedPort)}",
        };
        var reverse = Second with { Advertise = path.Peer };
        var key = RandomNumberGenerator.GetBytes(32);
        using var peer = Session(reverse, key);
        using var wrong = Session(reverse, RandomNumberGenerator.GetBytes(32));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var token = stop.Token;
        await using var link = Start(path, key, Guid.NewGuid());
        for (int i = 0; i < 6; i++)
        {
            await elsewhere.SendAsync(Write(peer, PeerLink.Now), bind, token);
            await candidate.SendAsync(Write(wrong, PeerLink.Now), bind, token);
            await Task.Delay(120, token);
        }
        Assert.Equal(0, elsewhere.Available);
        Assert.Equal(0, candidate.Available);
        link.Pulse();
        Assert.Equal(bind, (await fixedPort.ReceiveAsync(token)).RemoteEndPoint);
        var initial = Write(peer, PeerLink.Now);
        await candidate.SendAsync(initial, bind, token);
        await candidate.SendAsync(initial, bind, token);
        await Task.Delay(150, token);
        Assert.Equal(0, candidate.Available);
        await candidate.SendAsync(Write(peer, PeerLink.Now), bind, token);
        var challenge = await candidate.ReceiveAsync(token);
        Assert.Equal(bind, challenge.RemoteEndPoint);
        Assert.Equal(ProbeSession.ProofSize, challenge.Buffer.Length);
        var reply = new byte[ProbeSession.ProofSize];
        Assert.True(peer.CheckPort(challenge.Buffer, 40001, false, PeerLink.Now, 10, reply).Send);
        link.Rotate(RandomNumberGenerator.GetBytes(32), Guid.NewGuid());
        await candidate.SendAsync(reply, bind, token);
        await Task.Delay(150, token);
        link.Pulse();
        Assert.Equal(bind, (await fixedPort.ReceiveAsync(token)).RemoteEndPoint);
        Assert.Equal(0, candidate.Available);
        Assert.Equal(0, link.Snapshot(10).Incoming.Samples);
    }

    /// <summary>复现一端和双端出站映射变化. Server 旧端口仍由网关持有但停止转发, 不依赖 ICMP 或重新绑定.</summary>
    /// <returns>原路径, 再次漂移, 回迁及重启后的四个测量方向均有新鲜报告.</returns>
    [Fact]
    public async Task MappedPairRecoversWithoutChangingConfiguration()
    {
        using var hk = new UdpClient(new IPEndPoint(Gateway, 0));
        using var hkChanged = new UdpClient(new IPEndPoint(Gateway, 0));
        var hkPorts = new[] { hk, hkChanged };
        using var original = new UdpClient(new IPEndPoint(Gateway, 0));
        using var changed = new UdpClient(new IPEndPoint(Gateway, 0));
        using var again = new UdpClient(new IPEndPoint(Gateway, 0));
        var ports = new[] { original, changed, again };
        var hkBind = new IPEndPoint(IPAddress.Loopback, Port(hk));
        using var reserved = new UdpClient(hkBind);
        var serverBind = PeerPath.Parse(NetworkTests.Pairs(1)[0].Bind);
        var path = new PeerPath(
            "HK",
            "Server",
            "direct",
            $"10.2.0.1:{hkBind.Port}",
            $"8.8.8.8:{Port(original)}"
        )
        {
            Advertise = $"1.1.1.1:{hkBind.Port}",
        };
        var reverse = new PeerPath(
            "Server",
            "HK",
            "direct",
            $"10.2.0.2:{serverBind.Port}",
            path.LocalEndpoint
        )
        {
            Advertise = path.Peer,
        };
        reserved.Dispose();
        var key = RandomNumberGenerator.GetBytes(32);
        var hkId = Guid.NewGuid();
        var serverId = Guid.NewGuid();
        await using (var first = Start(path, key, hkId))
        await using (var second = Start(reverse, key, serverId))
        {
            await CheckAsync(first, second, original);
            await CheckAsync(first, second, changed);
            await CheckAsync(first, second, again);
            await CheckAsync(first, second, original);
        }
        await using var restarted = Start(path, key, hkId);
        await using var other = Start(reverse, key, serverId);
        await CheckAsync(restarted, other, changed);
        // 两端同时变更. HK 原入站映射仍可达, 出站源端口变为另一个可回程端口.
        await CheckAsync(restarted, other, again, hkChanged);

        // 每阶段必须从当期映射收到连续的真实质量帧. 仅看到一次挑战或旧样本不能通过.
        async Task CheckAsync(
            PeerLink a,
            PeerLink b,
            UdpClient current,
            UdpClient? hkCurrent = null
        )
        {
            hkCurrent ??= hk;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var token = timeout.Token;
            var began = PeerLink.Now;
            long next = 0;
            int inbound = 0,
                delivered = 0,
                dropped = 0;
            while (PeerLink.Now - began < 6_000_000)
            {
                if (PeerLink.Now >= next)
                {
                    a.Pulse();
                    b.Pulse();
                    next = PeerLink.Now + ProbeSession.IntervalMs * 1000;
                }
                foreach (var endpoint in hkPorts)
                {
                    while (endpoint.Available > 0)
                    {
                        var sent = await endpoint.ReceiveAsync(token);
                        Assert.Equal(serverBind, sent.RemoteEndPoint);
                        await current.SendAsync(sent.Buffer, hkBind, token);
                        if (endpoint == hkCurrent && sent.Buffer.Length >= ProbeSession.BaseSize)
                            inbound++;
                    }
                }
                foreach (var gateway in ports)
                {
                    while (gateway.Available > 0)
                    {
                        var sent = await gateway.ReceiveAsync(token);
                        Assert.Equal(hkBind, sent.RemoteEndPoint);
                        if (gateway == current)
                        {
                            await hkCurrent.SendAsync(sent.Buffer, serverBind, token);
                            if (sent.Buffer.Length >= ProbeSession.BaseSize)
                                delivered++;
                        }
                        else
                            dropped++;
                    }
                }
                if (delivered >= 4 && inbound >= 4 && Fresh(a, began) && Fresh(b, began))
                {
                    Assert.Equal(path, a.Path);
                    Assert.Equal(reverse, b.Path);
                    Assert.Equal(serverId, a.Neighbor().Direct);
                    Assert.Equal(hkId, b.Neighbor().Direct);
                    return;
                }
                await Task.Delay(10, token);
            }
            Assert.Fail(
                $"UDP drift phase {Array.IndexOf(ports, current)}: incoming {inbound}, current-port quality {delivered}, old-port drops {dropped}."
            );
        }
    }

    /// <summary>获取操作系统分配的实际回环端口.</summary>
    /// <param name="socket">已绑定的网关套接字.</param>
    /// <returns>本地端口.</returns>
    private static int Port(UdpClient socket) => ((IPEndPoint)socket.Client.LocalEndPoint!).Port;

    /// <summary>用正式认证路径启动隔离套接字, 不启动后台或邀请监听.</summary>
    /// <param name="path">逻辑身份.</param>
    /// <param name="key">本轮临时网络凭据.</param>
    /// <param name="device">固定的测试设备标识.</param>
    /// <returns>已启用的回环路径.</returns>
    private static PeerLink Start(PeerPath path, byte[] key, Guid device)
    {
        var link = new PeerLink(
            path,
            key,
            10,
            Guid.NewGuid(),
            _ => { },
            device,
            () => { },
            Gateway
        );
        link.Advertise(true, []);
        link.Start();
        return link;
    }

    /// <summary>排除上一阶段残余的双向样本.</summary>
    /// <param name="link">测量路径.</param>
    /// <param name="since">本次变更的单调时刻.</param>
    /// <returns>两个方向均已恢复.</returns>
    private static bool Fresh(PeerLink link, long since)
    {
        var (sent, received) = link.Snapshot(10);
        return sent.Samples >= 2
            && received.Samples >= 2
            && sent.ObservedAtUtc > ProbeSession.Instant(since)
            && received.ObservedAtUtc > ProbeSession.Instant(since);
    }
}
