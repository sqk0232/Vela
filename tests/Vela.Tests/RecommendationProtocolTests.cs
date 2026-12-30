using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Vela.Cli;
using Vela.Core;
using Xunit;

namespace Vela.Tests;

/// <summary>验证单跳控制区的失序、有效期及实际源地址和端口的回程证明.</summary>
public sealed class RecommendationProtocolTests
{
    /// <summary>同一网络和直连地址换了设备标识时, 已保存的简易邀请不能把新设备名称交给桌面或介绍者.</summary>
    [Fact]
    public void MismatchedSavedInviterCannotSupplyADeviceName()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var path = NetworkTests.Pairs(1)[0];
        var reverse = new PeerPath("HK", "Server", "direct", path.Peer, path.Bind);
        using var a = new ProbeSession(path, key, 0, Guid.NewGuid(), Guid.NewGuid())
        {
            Inviter = Guid.NewGuid(),
        };
        using var b = new ProbeSession(reverse, key, 0, Guid.NewGuid(), Guid.NewGuid());
        a.Discovery.Update(true, []);
        b.Discovery.Update(true, []);
        b.Discovery.SetName("错误设备");
        var frame = new byte[ProbeSession.FrameSize];
        for (long now = 200_000; now <= 4_000_000; now += 200_000)
        {
            b.Accept(frame.AsSpan(0, a.Write(frame, now, 1)), now, 1);
            a.Accept(frame.AsSpan(0, b.Write(frame, now, 1)), now, 1);
        }
        Assert.False(a.Neighbor(4_000_000, 1).Consent);
        Assert.Null(a.Neighbor(4_000_000, 1).Name);
    }

    /// <summary>故意丢首个名称和首次介绍, 先交付标签. 标签不可提前添加设备, 过期后也不能续期.</summary>
    [Fact]
    public void EarlyLabelsAndLostFirstFramesRemainBoundToTheSession()
    {
        var a = new Discovery();
        var b = new Discovery();
        var bridge = Guid.NewGuid();
        var target = Guid.NewGuid();
        const string endpoint = "127.4.5.6:32123";
        byte[] Frame()
        {
            var frame = new byte[156];
            b.Write(frame);
            return frame;
        }
        b.Update(true, []);
        b.Read([1, 0]);
        b.SetName("Server");
        var name = Frame();
        a.Read(name);
        Assert.Null(a.Snapshot(bridge).Name);
        a.Update(true, []);
        a.Read([1, 0]);
        b.Update(true, [new(target, endpoint, "HK")]);
        _ = Frame();
        var secondOffer = Frame();
        _ = Frame();
        a.Read(Frame());
        Assert.Empty(a.Snapshot(bridge).Offers);
        a.Read(secondOffer);
        Assert.Equal("HK", Assert.Single(a.Snapshot(bridge).Offers).Name);
        b.Queue(new(Discovery.Kind.Invite, target, "香港", endpoint));
        a.Read(Frame());
        Assert.True(Assert.Single(a.Snapshot(bridge).Offers).Requested);
        Assert.False(
            Assert.Single(a.Snapshot(bridge, at: PeerLink.Now + 8_000_000).Offers).Requested
        );
        var expired = PeerLink.Now + 60_000_000;
        Assert.Empty(a.Snapshot(bridge, at: expired).Offers);
        Assert.Equal(
            "香港",
            Assert.Single(a.Snapshot(bridge, saved: true, at: expired).Offers).Name
        );
        Assert.False(
            Assert.Single(a.Snapshot(bridge, saved: true, at: expired).Offers).RecoveryExpired
        );
        Assert.True(
            Assert
                .Single(a.Snapshot(bridge, saved: true, at: expired + 15_000_000).Offers)
                .RecoveryExpired
        );
        a.Clear();
        Assert.Empty(a.Snapshot(bridge, saved: true).Offers);
        Assert.Null(a.Snapshot(bridge).Name);
    }

    /// <summary>七个同意发现的直连均可携带介绍公钥. 普通 UDP 和旧版 TCP 不处理该授权, 标签和重发不延长邀请.</summary>
    [Fact]
    public void SignedOffersRequireNegotiatedTransportAndExpireWithSource()
    {
        var bridge = Guid.NewGuid();
        var sender = new Discovery(reliable: true, introductions: true);
        var receiver = new Discovery(reliable: true, introductions: true);
        var legacy = new Discovery(reliable: true);
        var udp = new Discovery();
        foreach (var endpoint in new[] { sender, receiver, legacy, udp })
            endpoint.Authorize(null);
        var offers = Enumerable
            .Range(1, 7)
            .Select(index => new Discovery.Neighbor(
                Guid.NewGuid(),
                $"127.4.6.{index}:32123",
                $"test-{index}",
                Key: RandomNumberGenerator.GetBytes(91)
            ))
            .ToArray();
        sender.Update(true, offers);
        void Deliver()
        {
            var frame = new byte[156];
            sender.Write(frame);
            Assert.False(LinkSharing.IsExtension(frame));
            receiver.Read(frame);
            legacy.Read(frame);
            udp.Read(frame);
        }
        for (int i = 0; i < 14; i++)
            Deliver();
        Assert.Empty(legacy.Snapshot(bridge).Offers);
        Assert.Empty(udp.Snapshot(bridge).Offers);
        var received = receiver.Snapshot(bridge).Offers;
        Assert.Equal(7, received.Length);
        foreach (var value in offers)
        {
            var actual = Assert.Single(received, item => item.Id == value.Id);
            Assert.Equal(value.Name, actual.Name);
            Assert.Equal(value.Key, actual.Key);
            Assert.False(actual.Requested);
        }
        var target = received[0];
        sender.Queue(
            new(Discovery.Kind.KeyInvite, target.Id, Endpoint: target.Endpoint, Key: target.Key)
        );
        Deliver();
        var original = receiver.Snapshot(bridge).Offers.Single(item => item.Id == target.Id);
        Assert.True(original.Requested);
        Assert.Same(target.Key, original.Key);
        sender.Update(true, [target]);
        Deliver();
        var expired = receiver
            .Snapshot(bridge, at: PeerLink.Now + 8_000_000)
            .Offers.Single(item => item.Id == target.Id);
        Assert.False(expired.Requested);
        Assert.Empty(receiver.Snapshot(bridge, at: PeerLink.Now + 60_000_000).Offers);
        var generation = receiver.Generation;
        receiver.Update(false, []);
        receiver.Authorize(null);
        Assert.NotEqual(generation, receiver.Generation);
        Assert.Empty(receiver.Snapshot(bridge, saved: true).Offers);
    }

    /// <summary>同一端口换地址、错误设备、过期和历史回复均无法提升. 本轮有效的同一实际地址回复只接受一次.</summary>
    [Fact]
    public void AddressProofRejectsSubstitutionAndReplay()
    {
        var a = Guid.NewGuid();
        var c = Guid.NewGuid();
        var key = RandomNumberGenerator.GetBytes(32);
        const string source = "127.7.3.1:31112";
        const string target = "127.7.3.2:31113";
        var ac = new PeerPath("A", "C", "auto-" + c.ToString("N")[..16], source, target, c);
        var ca = new PeerPath("C", "A", "auto-" + a.ToString("N")[..16], target, source, a);
        using var sender = new ProbeSession(ac, key, 0, Guid.NewGuid(), a);
        using var wrong = new ProbeSession(ac, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var listener = new ProbeSession(ca, key, 0, Guid.NewGuid(), c);
        var proof = new byte[ProbeSession.ProofSize];
        var answer = new byte[ProbeSession.ProofSize];
        var frame = new byte[ProbeSession.FrameSize];
        var ip = IPAddress.Parse("127.8.9.2");
        var other = IPAddress.Parse("127.8.9.3");
        bool Check(ProbeSession session, long now)
        {
            var length = session.Write(frame, now, 1);
            return listener.CheckPort(frame.AsSpan(0, length), 53013, true, now, 1, proof, ip).Send;
        }
        Assert.False(Check(wrong, 100_000));
        Assert.False(Check(wrong, 300_000));
        Assert.False(Check(sender, 500_000));
        Assert.True(Check(sender, 700_000));
        Assert.True(sender.CheckPort(proof, 31113, false, 710_000, 1, answer, other).Send);
        Assert.False(listener.CheckPort(answer, 53013, true, 720_000, 1, proof, other).Promote);
        Assert.False(listener.CheckPort(answer, 53014, true, 730_000, 1, proof, ip).Promote);
        Assert.True(listener.CheckPort(answer, 53013, true, 740_000, 1, proof, ip).Promote);
        Assert.False(listener.CheckPort(answer, 53013, true, 750_000, 1, proof, ip).Promote);
        Assert.Equal(Guid.Empty, listener.Neighbor(750_000, 1).Direct);
        Assert.Equal(0, listener.Sample("path", false, 750_000, 1).Samples);
    }

    /// <summary>逻辑配置是私网到公网映射. 限定本机回环模拟网关改写源 IP 和端口, 先临时认证再按已保存路径重建.</summary>
    /// <returns>临时和正式链路都只能向已通过挑战的回程端点发送.</returns>
    [Fact]
    public async Task MappedRecipientLearnsRealReturnAddressAndPortAfterChallenge()
    {
        var gateway = IPAddress.Parse("127.63.1.2");
        var observed = IPAddress.Parse("127.63.1.3");
        using var inbound = new UdpClient(new IPEndPoint(gateway, 0));
        using var translated = new UdpClient(new IPEndPoint(observed, 0));
        using var wrong = new UdpClient(new IPEndPoint(gateway, 0));
        var hkBind = new IPEndPoint(
            IPAddress.Loopback,
            ((IPEndPoint)inbound.Client.LocalEndPoint!).Port
        );
        var aBind = new IPEndPoint(
            IPAddress.Loopback,
            ((IPEndPoint)wrong.Client.LocalEndPoint!).Port
        );
        var key = RandomNumberGenerator.GetBytes(32);
        var a = Guid.NewGuid();
        var hk = Guid.NewGuid();
        var path = new PeerPath(
            "A",
            "HK",
            "auto-" + hk.ToString("N")[..16],
            $"10.0.0.5:{aBind.Port}",
            $"1.1.1.1:{hkBind.Port}",
            hk
        );
        var reverse = new PeerPath(
            "HK",
            "A",
            "auto-" + a.ToString("N")[..16],
            $"10.3.1.5:{hkBind.Port}",
            path.Bind,
            a
        )
        {
            Advertise = path.Peer,
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        await using var sender = new PeerLink(
            path,
            key,
            1,
            Guid.NewGuid(),
            _ => { },
            a,
            () => { },
            gateway
        );
        sender.Advertise(true, []);
        sender.Start();
        var verifying = PeerInvitation.VerifySuggestionAsync(
            reverse,
            key,
            hk,
            true,
            token,
            gateway
        );
        var firstProofs = await TransferAsync(null, () => verifying.IsCompleted);
        Assert.True(firstProofs > 0);
        Assert.True(await verifying > 0);
        // 临时验证方先 Pulse 再判定成功, 关闭前可能恰好多发一份已授权报告.
        // 此刻正式监听尚未创建. 分阶段核验, 避免将上一会话的尾帧误算作正式方未挑战就发送.
        while (translated.Available > 0)
        {
            var final = await translated.ReceiveAsync(token);
            Assert.Equal(hkBind, final.RemoteEndPoint);
            Assert.True(final.Buffer.Length is 166 or 210);
        }
        await using var listener = new PeerLink(
            reverse,
            key,
            1,
            Guid.NewGuid(),
            _ => { },
            hk,
            () => { },
            gateway
        );
        listener.Advertise(true, []);
        listener.Start();
        var proofs = await TransferAsync(
            listener,
            () =>
                sender.Neighbor().Direct == hk
                && listener.Neighbor().Direct == a
                && listener.Snapshot(1).Outgoing.Samples >= 2
                && sender.Snapshot(1).Incoming.Samples >= 2
        );
        Assert.True(proofs > 0);
        Assert.Equal(reverse, listener.Path);
        Assert.Equal(0, wrong.Available);

        async Task<int> TransferAsync(PeerLink? receiver, Func<bool> done)
        {
            long next = 0;
            int proofs = 0;
            while (!done())
            {
                if (PeerLink.Now >= next)
                {
                    sender.Pulse();
                    receiver?.Pulse();
                    next = PeerLink.Now + ProbeSession.IntervalMs * 1_000;
                }
                while (inbound.Available > 0)
                {
                    var sent = await inbound.ReceiveAsync(token);
                    Assert.Equal(aBind, sent.RemoteEndPoint);
                    await translated.SendAsync(sent.Buffer, hkBind, token);
                }
                while (translated.Available > 0)
                {
                    var sent = await translated.ReceiveAsync(token);
                    Assert.Equal(hkBind, sent.RemoteEndPoint);
                    if (sent.Buffer.Length == ProbeSession.ProofSize)
                        proofs++;
                    else
                        Assert.True(proofs > 0);
                    await inbound.SendAsync(sent.Buffer, aBind, token);
                }
                Assert.Equal(0, wrong.Available);
                await Task.Delay(10, token);
            }
            return proofs;
        }
    }
}
