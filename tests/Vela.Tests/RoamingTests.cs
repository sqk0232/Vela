using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Vela.Cli;
using Vela.Core;
using Xunit;
using Xunit.Abstractions;

namespace Vela.Tests;

/// <summary>只用回环转发模拟主动方同时更换公网地址和端口, 被动方保留原会话与固定映射.</summary>
/// <param name="log">记录回环实际收包量和恢复耗时.</param>
public sealed class RoamingTests(ITestOutputHelper log)
{
    /// <summary>原地址经网关转发, 反向报文显示已登记的网关地址. 仅原目标可达时也要重新双向验证.</summary>
    /// <param name="symmetric">重启后是否只有上次来源可以用作发送目标.</param>
    /// <param name="active">服务端是否也可向签名来源主动发起测量.</param>
    /// <param name="offline">首次连通前让两端都进入低频探测, 并错开各自的发送窗口.</param>
    /// <returns>路径和模拟网关均已释放.</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, true, true)]
    public async Task PinnedSimplePeersReconnectAcrossGateway(
        bool symmetric,
        bool active,
        bool offline = false
    )
    {
        var old = IPAddress.Parse("127.63.1.1");
        var lan = IPAddress.Parse("127.63.1.2");
        int port = PeerPath.SimplePort(old, lan);
        var client = new IPEndPoint(IPAddress.Parse("127.63.2.1"), port);
        var server = new IPEndPoint(IPAddress.Parse("127.63.1.3"), port);
        var observed = new IPEndPoint(IPAddress.Parse("127.63.2.2"), port);
        var forwarded = new IPEndPoint(IPAddress.Parse("127.63.2.3"), port);
        var up = new PeerPath("A", "B", $"udp-{port}", $"{old}:{port}", $"{lan}:{port}");
        var down = new PeerPath("B", "A", $"in-{port}", up.Peer, up.Bind);
        var local = Guid.NewGuid();
        var remote = Guid.NewGuid();
        var key = RandomNumberGenerator.GetBytes(32);
        var root = Path.Combine(
            AppContext.BaseDirectory,
            "gateway-" + Guid.NewGuid().ToString("N")
        );
        try
        {
            using var left = new RoamingStore(root, 1, local, key, [up]);
            using var right = new RoamingStore(root, 2, remote, key, [down]);
            Assert.True(left.Pin(up, remote, right.PublicKey));
            Assert.True(right.Pin(down, local, left.PublicKey));
            left.Remember(up, remote, observed);
            right.Remember(down, local, forwarded);
            using var original = new UdpClient(PeerPath.Parse(up.Peer));
            using var gateway = new UdpClient(observed);
            using var transit = new UdpClient(forwarded);
            using var obsolete = new UdpClient(PeerPath.Parse(up.Bind));
            using var timeout = new CancellationTokenSource(
                TimeSpan.FromSeconds(offline ? 76 : 34)
            );
            var token = timeout.Token;
            await using var b = new PeerLink(
                down,
                key,
                10,
                Guid.NewGuid(),
                _ => { },
                remote,
                () => { },
                inviter: local,
                source: server.Address,
                roaming: right,
                allowOriginal: false,
                allowLast: active
            );
            b.Advertise(true, []);
            b.Start();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                await using var a = new PeerLink(
                    up,
                    key,
                    10,
                    Guid.NewGuid(),
                    _ => { },
                    local,
                    () => { },
                    source: client.Address,
                    roaming: left
                );
                a.Advertise(true, []);
                a.Start();
                if (offline && attempt == 0)
                {
                    // 两端均未连通. 等真实宽限期过去后, 服务端晚 7 个调度点开始, 两端都不转发.
                    await Task.Delay(TimeSpan.FromSeconds(30), token);
                    int saved = 0,
                        fallback = 0,
                        reverse = 0;
                    for (int tick = 0; tick < 27; tick++)
                    {
                        a.Pulse();
                        if (tick >= 7)
                            b.Pulse();
                        await Task.Delay(ProbeSession.IntervalMs, token);
                        bool forward = gateway.Available > 0 || original.Available > 0;
                        Assert.False(forward && transit.Available > 0);
                        if (gateway.Available > 0)
                        {
                            await gateway.ReceiveAsync(token);
                            saved++;
                        }
                        if (original.Available > 0)
                        {
                            await original.ReceiveAsync(token);
                            fallback++;
                        }
                        if (transit.Available > 0)
                        {
                            await transit.ReceiveAsync(token);
                            reverse++;
                        }
                    }
                    log.WriteLine(
                        $"离线 A 27 轮: 已存来源 {saved}, 原地址 {fallback}. B 20 轮: {reverse}."
                    );
                    Assert.Equal((3, 3, 6), (saved, fallback, reverse));
                }
                await VerifyAsync(symmetric);
                if (attempt == 1 && !symmetric)
                    await VerifyAsync(true);

                async Task VerifyAsync(bool direct)
                {
                    var started = PeerLink.Now;
                    long next = started;
                    int challenges = 0,
                        lostProofs = 0;
                    while (true)
                    {
                        if (PeerLink.Now >= next)
                        {
                            a.Pulse();
                            b.Pulse();
                            next = PeerLink.Now + ProbeSession.IntervalMs * 1000;
                        }
                        foreach (var endpoint in new[] { original, gateway })
                        {
                            while (endpoint.Available > 0)
                            {
                                var packet = await endpoint.ReceiveAsync(token);
                                Assert.Equal(client, packet.RemoteEndPoint);
                                if (direct == (endpoint == gateway))
                                    await transit.SendAsync(packet.Buffer, server, token);
                                else if (packet.Buffer.Length == ProbeSession.SignedProofSize)
                                    lostProofs++;
                            }
                        }
                        while (transit.Available > 0)
                        {
                            var packet = await transit.ReceiveAsync(token);
                            Assert.Equal(server, packet.RemoteEndPoint);
                            if (packet.Buffer.Length == ProbeSession.SignedProofSize)
                                challenges++;
                            await gateway.SendAsync(packet.Buffer, client, token);
                        }
                        if (
                            a.Neighbor().Direct == remote
                            && b.Neighbor().Direct == local
                            && a.Recovery.ViaOriginal != direct
                        )
                        {
                            var x = a.Snapshot(10);
                            var y = b.Snapshot(10);
                            if (
                                new[] { x.Incoming, x.Outgoing, y.Incoming, y.Outgoing }.All(
                                    sample =>
                                        sample.Samples >= 2
                                        && sample.ObservedAtUtc > ProbeSession.Instant(started)
                                )
                            )
                                break;
                        }
                        Assert.True(
                            PeerLink.Now - started < 9_000_000,
                            $"单边重启={attempt}, 对端签名控制帧={challenges}, 误投签名控制帧={lostProofs}."
                        );
                        await Task.Delay(10, token);
                    }
                    if (direct == symmetric)
                        Assert.True(challenges > 0);
                    if (offline && attempt == 0)
                        log.WriteLine(
                            $"放行至两端双向各至少 2 个新样本: {(PeerLink.Now - started) / 1000} ms."
                        );
                    Assert.True(a.Recovery.Promotions >= 1 && b.Recovery.Promotions >= 1);
                    Assert.True(a.Recovery.Challenges >= 1 && b.Recovery.Replies >= 1);
                    Assert.True(a.Recovery.SignedReceived >= 1 && b.Recovery.SignedReceived >= 1);
                    Assert.Equal(observed.ToString(), a.ObservedEndpoint);
                    Assert.Equal(forwarded.ToString(), b.ObservedEndpoint);
                    Assert.Equal(0, obsolete.Available);
                }
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    /// <summary>首次认证后停用旧映射. 只有新映射完成双向挑战并收到新测量才算恢复.</summary>
    /// <param name="restart">是否重建主动端, 模拟本机地址变化后后台重绑或重启.</param>
    /// <returns>所有套接字均已释放.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedRecommendationRecoversAfterSourceAndPortChange(bool restart)
    {
        var gateway = IPAddress.Parse("127.61.1.2");
        using var inbound = new UdpClient(new IPEndPoint(gateway, 0));
        using var original = new UdpClient(new IPEndPoint(IPAddress.Parse("127.61.1.3"), 0));
        using var moved = new UdpClient(new IPEndPoint(IPAddress.Parse("127.61.1.4"), 0));
        using var reserved = new UdpClient(new IPEndPoint(gateway, 0));
        var client = new IPEndPoint(
            IPAddress.Loopback,
            ((IPEndPoint)reserved.Client.LocalEndPoint!).Port
        );
        var server = new IPEndPoint(
            IPAddress.Loopback,
            ((IPEndPoint)inbound.Client.LocalEndPoint!).Port
        );
        Assert.NotEqual(
            ((IPEndPoint)original.Client.LocalEndPoint!).Port,
            ((IPEndPoint)moved.Client.LocalEndPoint!).Port
        );
        var key = RandomNumberGenerator.GetBytes(32);
        var local = Guid.NewGuid();
        var remote = Guid.NewGuid();
        var up = new PeerPath(
            "A",
            "B",
            "auto-" + remote.ToString("N")[..16],
            $"10.1.1.2:{client.Port}",
            $"8.8.8.8:{server.Port}",
            remote
        );
        var down = new PeerPath(
            "B",
            "A",
            "auto-" + local.ToString("N")[..16],
            $"10.1.2.3:{server.Port}",
            up.Bind,
            local
        )
        {
            Advertise = up.Peer,
        };
        // 新版主动端与未登记的旧式接收端共用原挑战格式. 旧端忽略额外登记帧.
        var root = Path.Combine(AppContext.BaseDirectory, "mixed-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var identities = new RoamingStore(root, 1, local, key, [up]);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            var token = timeout.Token;
            await using var listener = new PeerLink(
                down,
                key,
                10,
                Guid.NewGuid(),
                _ => { },
                remote,
                () => { },
                gateway
            );
            listener.Advertise(true, []);
            listener.Start();
            PeerLink CreateClient()
            {
                var link = new PeerLink(
                    up,
                    key,
                    10,
                    Guid.NewGuid(),
                    _ => { },
                    local,
                    () => { },
                    gateway,
                    roaming: identities
                );
                link.Advertise(true, []);
                link.Start();
                return link;
            }
            await using (var sender = CreateClient())
            {
                await CheckAsync(sender, original);
                if (!restart)
                    await CheckAsync(sender, moved);
            }
            if (restart)
            {
                await using var restarted = CreateClient();
                await CheckAsync(restarted, moved);
            }

            async Task CheckAsync(PeerLink sender, UdpClient current)
            {
                var start = PeerLink.Now;
                var next = start;
                int proofs = 0,
                    replies = 0,
                    fresh = 0;
                while (PeerLink.Now - start < 8_000_000)
                {
                    if (PeerLink.Now >= next)
                    {
                        sender.Pulse();
                        listener.Pulse();
                        next = PeerLink.Now + ProbeSession.IntervalMs * 1000;
                    }
                    while (inbound.Available > 0)
                    {
                        var sent = await inbound.ReceiveAsync(token);
                        Assert.Equal(client, sent.RemoteEndPoint);
                        if (sent.Buffer.Length == ProbeSession.EnrollmentSize)
                            continue;
                        if (sent.Buffer.Length == 108)
                            replies++;
                        else if (replies == 0 && (current == original || restart))
                            Assert.Equal(166, sent.Buffer.Length);
                        else
                            Assert.True(sent.Buffer.Length is 166 or 210);
                        await current.SendAsync(sent.Buffer, server, token);
                    }
                    while (current.Available > 0)
                    {
                        var sent = await current.ReceiveAsync(token);
                        Assert.Equal(server, sent.RemoteEndPoint);
                        if (sent.Buffer.Length == 108)
                            proofs++;
                        else
                        {
                            Assert.True(sent.Buffer.Length is 166 or 210);
                            if (replies > 0)
                                fresh++;
                        }
                        await inbound.SendAsync(sent.Buffer, client, token);
                    }
                    if (
                        fresh >= 5
                        && proofs > 0
                        && replies > 0
                        && sender.Neighbor().Direct == remote
                        && listener.Neighbor().Direct == local
                    )
                    {
                        var a = sender.Snapshot(10);
                        var b = listener.Snapshot(10);
                        if (
                            new[] { a.Incoming, a.Outgoing, b.Incoming, b.Outgoing }.All(s =>
                                s.Samples >= 2 && s.ObservedAtUtc > ProbeSession.Instant(start)
                            )
                        )
                            return;
                    }
                    await Task.Delay(10, token);
                }
                Assert.Fail(
                    $"换网={current == moved}, 重启={restart}, 回程挑战={proofs}, 回应={replies}, 回程质量帧={fresh}."
                );
            }
            Assert.Null(identities.Find(up));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }
}
