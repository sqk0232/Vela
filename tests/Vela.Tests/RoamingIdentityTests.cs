using System.Net;
using System.Security.Cryptography;
using Vela.Cli;
using Vela.Core;
using Xunit;

namespace Vela.Tests;

/// <summary>仅在内存中交换随机测试凭据生成的报文和私有临时目录, 不访问网卡.</summary>
public sealed class RoamingIdentityTests
{
    /// <summary>固定公钥后, 共享网络凭据且自称同一设备的其他实例、旧挑战及错误端点均不能提升.</summary>
    [Fact]
    public void OnlyPinnedDeviceMayChangeReturnEndpoint()
    {
        using var fixture = new Pair();
        var (a, b) = fixture.Authenticate();
        using (a)
        using (b)
        {
            var candidate = IPAddress.Parse("127.60.1.3");
            var challenge = new byte[ProbeSession.SignedProofSize];
            var response = new byte[ProbeSession.SignedProofSize];
            var packet = new byte[ProbeSession.FrameSize];
            bool Check(long now)
            {
                var count = a.Write(packet, now, 10);
                return b.CheckPort(
                    packet.AsSpan(0, count),
                    47001,
                    true,
                    now,
                    10,
                    challenge,
                    candidate
                ).Send;
            }
            Assert.False(Check(5_000_000));
            Assert.True(Check(5_200_000));
            Assert.True(
                a.CheckPort(
                    challenge,
                    47002,
                    false,
                    5_205_000,
                    10,
                    response,
                    IPAddress.Loopback
                ).Send
            );
            var impostor = response.ToArray();
            using (var other = ECDsa.Create(ECCurve.NamedCurves.nistP256))
                other.SignData(
                    impostor.AsSpan(0, 108),
                    impostor.AsSpan(108),
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation
                );
            Assert.False(
                b.CheckPort(impostor, 47001, true, 5_210_000, 10, challenge, candidate).Promote
            );
            Assert.False(
                b.CheckPort(
                    response.AsSpan(0, 108),
                    47001,
                    true,
                    5_215_000,
                    10,
                    challenge,
                    candidate
                ).Promote
            );
            Assert.False(
                b.CheckPort(
                    response,
                    47001,
                    true,
                    5_220_000,
                    10,
                    challenge,
                    IPAddress.Loopback
                ).Promote
            );
            Assert.True(
                b.CheckPort(response, 47001, true, 5_225_000, 10, challenge, candidate).Promote
            );
            Assert.False(
                b.CheckPort(response, 47001, true, 5_230_000, 10, challenge, candidate).Promote
            );
            Assert.Null(fixture.Right.Find(fixture.B)!.Endpoint);
            for (long now = 5_400_000; now < 7_000_000; now += 200_000)
            {
                b.Accept(packet.AsSpan(0, a.Write(packet, now, 10)), now, 10);
                b.RememberVerifiedEndpoint(new(candidate, 47001));
                a.Accept(packet.AsSpan(0, b.Write(packet, now, 10)), now, 10);
            }
            Assert.Equal(
                new IPEndPoint(candidate, 47001).ToString(),
                fixture.Right.Find(fixture.B)!.Endpoint
            );
            fixture.Right.Flush();
            using (
                var copy = new RoamingStore(
                    fixture.Root,
                    2,
                    fixture.Remote,
                    fixture.Key,
                    [fixture.B]
                )
            )
            {
                Assert.Equal(fixture.Right.PublicKey, copy.PublicKey);
                Assert.Equal(
                    fixture.Right.Find(fixture.B)!.Endpoint,
                    copy.Find(fixture.B)!.Endpoint
                );
            }
            fixture.Right.Retain([]);
            using var removed = new RoamingStore(
                fixture.Root,
                2,
                fixture.Remote,
                fixture.Key,
                [fixture.B]
            );
            Assert.Null(removed.Find(fixture.B));
        }
    }

    /// <summary>只完成单边登记后, 对端仍能应答固定来源的签名挑战, 已登记侧绝不接受截短回复.</summary>
    [Fact]
    public void SingleEnrollmentCanRecoverWithoutAcceptingUnsignedReturn()
    {
        using var fixture = new Pair();
        var (a, b) = fixture.Authenticate(false);
        using (a)
        using (b)
        {
            Assert.Null(fixture.Left.Find(fixture.A));
            Assert.NotNull(fixture.Right.Find(fixture.B));
            var frame = new byte[ProbeSession.FrameSize];
            var proof = new byte[ProbeSession.SignedProofSize];
            var reply = new byte[ProbeSession.SignedProofSize];
            var moved = IPAddress.Parse("127.60.2.3");
            for (long time = 5_000_000; time <= 5_200_000; time += 200_000)
            {
                var sent = a.Write(frame, time, 10);
                Assert.Equal(
                    time == 5_200_000,
                    b.CheckPort(frame.AsSpan(0, sent), 47001, true, time, 10, proof, moved).Send
                );
            }
            Assert.True(
                a.CheckPort(proof, 47002, false, 5_210_000, 10, reply, IPAddress.Loopback).Send
            );
            Assert.False(
                b.CheckPort(reply.AsSpan(0, 108), 47001, true, 5_220_000, 10, proof, moved).Promote
            );
            Assert.True(b.CheckPort(reply, 47001, true, 5_230_000, 10, proof, moved).Promote);
        }
    }

    /// <summary>只有当前已认证的双方能登记. 首次登记前身份已持久化, 其他网络或更换凭据后不得沿用.</summary>
    [Fact]
    public void RegistrationRequiresLivePairAndSurvivesOneSidedRestart()
    {
        using var fixture = new Pair();
        using (
            var copy = new RoamingStore(fixture.Root, 1, fixture.Local, fixture.Key, [fixture.A])
        )
            Assert.Equal(fixture.Left.PublicKey, copy.PublicKey);
        var (a, b) = fixture.Authenticate();
        using (a)
        using (b)
        {
            var enrollment = new byte[ProbeSession.EnrollmentSize];
            Assert.True(a.WriteEnrollment(enrollment, 3_150_000, 10));
            using var fresh = new ProbeSession(
                fixture.B,
                fixture.Key,
                0,
                Guid.NewGuid(),
                fixture.Remote,
                fixture.Right
            );
            Assert.False(fresh.ReadEnrollment(enrollment, 3_305_000, 10));
            Assert.False(b.ReadEnrollment(enrollment, 3_305_000, 10));
            Assert.False(fixture.Right.Pin(fixture.B, fixture.Local, fixture.Right.PublicKey));
            fixture.Right.Flush();
            using var replaced = new RoamingStore(
                fixture.Root,
                2,
                fixture.Remote,
                RandomNumberGenerator.GetBytes(32),
                [fixture.B]
            );
            Assert.Null(replaced.Find(fixture.B));
            Assert.NotEqual(replaced.PublicKey, fixture.Right.PublicKey);
        }
    }

    /// <summary>回放旧包, 错误签名, 未知目标, 已撤回及过期读数都不能恢复或续期. 原有发现事件优先.</summary>
    [Fact]
    public void SharedQualityIsSignedBoundedAndOnlyRefreshesNewMeasurements()
    {
        using var fixture = new Pair();
        var peer = Guid.NewGuid();
        var target = new LinkReading(
            Guid.NewGuid(),
            new Guid(5, 6, 7, 8, 9, 10, 11, 0, 0, 0, 0),
            101,
            30,
            50,
            3,
            1_000_000
        );
        var sender = new LinkSharing();
        var receiver = new LinkSharing();
        var frame = new byte[284];
        var now = 1_000_000L;
        sender.Update(peer, [target], now, 10);
        receiver.Update(peer, [target], now, 10);
        frame[129] = 1;
        sender.Write(frame, fixture.Left, now, 10);
        Assert.Equal(1, frame[129]);
        frame[129] = 0;
        sender.Write(frame, fixture.Left, now, 10);
        Assert.Equal(6, frame[129]);
        Assert.Equal(132, frame[129] * 22);
        var legacy = new Discovery();
        legacy.Update(true, []);
        frame[128] = 1;
        Assert.Null(legacy.Read(frame.AsSpan(128)));
        Assert.Empty(legacy.Snapshot(peer).Offers);
        frame[128] = 0;
        receiver.Read(frame, fixture.Right.PublicKey, now, now, 10);
        Assert.Empty(receiver.Received);
        frame[24] ^= 1;
        receiver.Read(frame, fixture.Left.PublicKey, now += 200_000, now, 10);
        Assert.Empty(receiver.Received);
        frame[24] ^= 1;
        var unknown = new LinkSharing();
        unknown.Read(frame, fixture.Left.PublicKey, now, now, 10);
        Assert.Empty(unknown.Received);
        receiver.Read(frame, fixture.Left.PublicKey, now += 200_000, now, 10);
        Assert.Equal(target with { At = now }, Assert.Single(receiver.Received));
        Assert.Equal(0, Send(target with { At = now, Jitter = 35 }));
        target = target with { At = now, Jitter = 50 };
        Assert.Equal(6, Send(target));
        target = target with { At = now + 100_000, Lost = 5 };
        now += 100_000;
        Assert.Equal(0, Send(target));
        now += 300_000;
        Assert.Equal(6, Send(target));
        receiver.Read(frame, fixture.Left.PublicKey, now, now, 10);
        Assert.Equal(5, Assert.Single(receiver.Received).Lost);
        now += 3_000_000;
        Assert.Equal(0, Send(target));
        Assert.Equal(6, Send(target with { At = now }));
        receiver.Read(frame, fixture.Left.PublicKey, now, now, 10);
        now += 400_000;
        Assert.Equal(6, Send());
        receiver.Read(frame, fixture.Left.PublicKey, now, now, 10);
        Assert.Empty(receiver.Received);
        now += 400_000;
        Assert.Equal(
            7,
            Send(
                target with
                {
                    At = now,
                },
                target with
                {
                    Segment = new Guid(6, 7, 8, 9, 1, 2, 3, 0, 0, 0, 0),
                    At = now,
                }
            )
        );
        receiver.Read(frame, fixture.Left.PublicKey, now, now, 10);
        Assert.Equal(2, receiver.Received.Count);
        receiver.Update(peer, [target], now + 6_000_000, 10);
        Assert.Empty(receiver.Received);

        int Send(params LinkReading[] items)
        {
            Array.Clear(frame);
            sender.Update(peer, items, now, 10);
            sender.Write(frame, fixture.Left, now, 10);
            return frame[129];
        }
    }

    /// <summary>单一邻居没有可回报的其他直连, 仍可协商短时限, 同时刷新两台设备时分别关联来源.</summary>
    /// <param name="single">接收端只有介绍者一条路径, 或另有无关的直连.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TransportSingleNeighborReportsRequireConsentAndRotate(bool single)
    {
        using var fixture = new Pair();
        var sending = new LinkSharing();
        var receiving = new LinkSharing();
        var offers = new Discovery();
        var origin = Guid.NewGuid();
        var one = Guid.NewGuid();
        var two = Guid.NewGuid();
        string first = "127.61.0.1:41110",
            second = "127.61.0.2:41112";
        var announce = new Discovery();
        announce.Update(true, []);
        announce.Read([1, 0]);
        announce.Update(true, [new(one, first), new(two, second)]);
        var frame = new byte[284];
        announce.Write(frame.AsSpan(128));
        offers.Update(true, []);
        offers.Read(frame.AsSpan(128));
        var now = PeerLink.Now;
        var left = new LinkReading(
            Guid.NewGuid(),
            new Guid(1, 2, 3, 4, 5, 6, 7, 0, 0, 0, 0),
            125,
            0,
            1,
            0,
            now
        )
        {
            Target = LinkReading.TargetId(one, first),
        };
        var right = left with
        {
            Target = LinkReading.TargetId(two, second),
            Node = Guid.NewGuid(),
            Segment = new Guid(2, 3, 4, 5, 6, 7, 8, 0, 0, 0, 0),
        };
        Array.Clear(frame);
        if (!single)
            receiving.Update(origin, [left with { Node = Guid.NewGuid() }], now, 1);
        receiving.Write(frame, fixture.Right, now, 1, true);
        Assert.Equal(single ? 5 : 6, frame[129]);
        sending.Read(frame, fixture.Right.PublicKey, now, now, 10);
        for (int i = 0; i < 2; i++)
        {
            now += 400_000;
            Array.Clear(frame);
            sending.Update(origin, [left with { At = now }, right with { At = now }], now, 10);
            sending.Write(frame, fixture.Left, now, 10);
            Assert.Equal(6, frame[129]);
            receiving.Read(frame, fixture.Left.PublicKey, now, now, 1, offers);
        }
        Assert.Empty(receiving.Received);
        var results = offers.Snapshot(origin, at: now).Offers;
        Assert.Equal(2, results.Length);
        Assert.All(results, x => Assert.True(x.Report.Tcp));
        Assert.All(
            offers.Snapshot(origin, at: now + 1_000_000).Offers,
            x => Assert.Equal(default, x.Report)
        );
        if (!single)
        {
            now += 400_000;
            Array.Clear(frame);
            sending.Update(origin, [left with { At = now }, right with { At = now }], now, 10);
            sending.Write(frame, fixture.Left, now, 10);
            Assert.Equal(7, frame[129]);
            receiving.Read(frame, fixture.Left.PublicKey, now, now, 1, offers);
            Assert.All(
                offers.Snapshot(origin, at: now).Offers,
                item => Assert.Equal(now, item.Report.At)
            );
        }
        offers.WithdrawReading(default);
        Assert.All(offers.Snapshot(origin, at: now).Offers, x => Assert.Equal(default, x.Report));
    }

    /// <summary>短有效期端只在对端已确认新的刷新周期后才展示, 不延长接收期限.</summary>
    [Fact]
    public void SharedQualityRequiresShortRefreshAcknowledgement()
    {
        using var fixture = new Pair();
        var slow = new LinkSharing();
        var fast = new LinkSharing();
        var peer = Guid.NewGuid();
        var target = new LinkReading(
            Guid.NewGuid(),
            new Guid(5, 6, 7, 8, 9, 10, 11, 0, 0, 0, 0),
            101,
            30,
            50,
            3,
            1_000_000
        );
        var frame = new byte[284];
        slow.Update(peer, [target], target.At, 10);
        fast.Update(peer, [target], target.At, 1);
        slow.Write(frame, fixture.Left, target.At, 10);
        fast.Read(frame, fixture.Left.PublicKey, target.At, target.At, 1);
        Assert.Empty(fast.Received);
        Array.Clear(frame);
        fast.Write(frame, fixture.Right, target.At, 1);
        slow.Read(frame, fixture.Right.PublicKey, target.At, target.At, 10);
        Assert.Single(slow.Received);
        Array.Clear(frame);
        var now = target.At + 400_000;
        slow.Update(peer, [target with { At = now }], now, 10);
        slow.Write(frame, fixture.Left, now, 10);
        fast.Read(frame, fixture.Left.PublicKey, now, now, 1);
        Assert.Single(fast.Received);
        fast.Update(peer, [target], now + 1_000_000, 1);
        Assert.Empty(fast.Received);
    }

    /// <summary>接收进度未变的多个报告保留发现意愿, 不消耗推荐和标签. 关闭后不再携带发现标记.</summary>
    [Fact]
    public void DiscoveryWaitsForAnAdvancingReceipt()
    {
        using var fixture = new Pair();
        var (a, b) = fixture.Authenticate();
        using (a)
        using (b)
        {
            var frame = new byte[ProbeSession.FrameSize];
            var now = 2_200_000L;
            Assert.True(b.Accept(frame.AsSpan(0, a.Write(frame, now, 10)), now, 10));
            var target = new Discovery.Neighbor(Guid.NewGuid(), "127.60.1.3:47004", "Station");
            a.UpdateDiscovery(true, [target]);
            for (int round = 0; round < 3; round++)
            {
                for (int i = 0; i < 2; i++)
                {
                    now += 50_000;
                    Assert.Equal(166, a.Write(frame, now, 10));
                    Assert.True(b.Accept(frame.AsSpan(0, 166), now, 10));
                }
                Assert.True(b.Neighbor(now, 10).Consent);
                now += 50_000;
                Assert.True(a.Accept(frame.AsSpan(0, b.Write(frame, now, 10)), now, 10));
                now += 50_000;
                Assert.True(b.Accept(frame.AsSpan(0, a.Write(frame, now, 10)), now, 10));
            }
            Assert.Equal(target, Assert.Single(b.Neighbor(now, 10).Offers));
            a.UpdateDiscovery(false, []);
            Assert.Equal(148, a.Write(frame, now + 50_000, 10));
        }
    }

    /// <summary>同一回执的第二个质量包不会被对方采纳. 必须把新测量留到真正前进的下一帧.</summary>
    [Fact]
    public void SharedQualityWaitsForAnAdvancingReceipt()
    {
        using var fixture = new Pair();
        var (a, b) = fixture.Authenticate();
        using (a)
        using (b)
        {
            var policy = new RoutePolicy(MinSamples: 2);
            var frame = new byte[ProbeSession.FrameSize];
            var now = 2_200_000L;
            var left = a.Reading(now, policy, null);
            var right = b.Reading(now, policy, null);
            var target = left with { Node = Guid.NewGuid(), At = now };
            Assert.True(b.Accept(frame.AsSpan(0, a.Write(frame, now, 10)), now, 10));
            a.Share(left, [target], now, 10);
            Assert.Equal(166, a.Write(frame, now + 200_000, 10));
            Assert.True(
                a.Accept(frame.AsSpan(0, b.Write(frame, now + 220_000, 10)), now + 220_000, 10)
            );
            b.Share(right, [target], now + 220_000, 10);
            var length = a.Write(frame, now + 400_000, 10);
            Assert.Equal(298, length);
            Assert.True(b.Accept(frame.AsSpan(0, length), now + 400_000, 10));
            var received = new List<LinkReading>();
            b.Reading(now + 400_000, policy, received);
            Assert.Equal(target.Node, Assert.Single(received).Node);
        }
    }

    /// <summary>真实外层认证帧只按新回执采纳一次, 乱序重放不延寿, 重建会话不继承.</summary>
    [Fact]
    public void SharedQualityRejectsOldSessionAndReplayedFrames()
    {
        using var fixture = new Pair();
        var (a, b) = fixture.Authenticate();
        using (a)
        using (b)
        {
            var policy = new RoutePolicy(MinSamples: 2);
            var frame = new byte[ProbeSession.FrameSize];
            var now = 2_200_000L;
            var reports = new List<LinkReading>();
            var left = a.Reading(now, policy, null);
            var right = b.Reading(now, policy, null);
            Assert.NotEqual(default, left);
            Assert.Equal(left.Segment, right.Segment);
            var target = left with { Node = Guid.NewGuid(), At = now };
            a.Share(left, [target], now, 10);
            b.Share(right, [target], now, 10);
            var length = a.Write(frame, now, 10);
            Assert.Equal(298, length);
            Assert.True(b.Accept(frame.AsSpan(0, length), now, 10));
            b.Reading(now, policy, reports);
            var accepted = Assert.Single(reports);
            reports.Clear();
            Assert.False(b.Accept(frame.AsSpan(0, length), now + 400_000, 10));
            b.Reading(now + 400_000, policy, reports);
            Assert.Equal(accepted, Assert.Single(reports));
            using var fresh = new ProbeSession(
                fixture.B,
                fixture.Key,
                0,
                Guid.NewGuid(),
                fixture.Remote,
                fixture.Right
            );
            fresh.Discovery.Update(true, []);
            Assert.False(fresh.Accept(frame.AsSpan(0, length), now + 450_000, 10));
            reports.Clear();
            fresh.Reading(now + 450_000, policy, reports);
            Assert.Empty(reports);
            b.Withdraw(now + 450_000, true, false);
            b.Reading(now + 450_000, policy, reports);
            Assert.Empty(reports);
        }
    }

    /// <summary>删掉一条已共享边后, 网络仍有另一条可分享的直连. 先刷新本地, 再到达新 ACK 也须发出撤回.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SharedQualityWithdrawalSurvivesEditBeforeAcknowledgement(bool anotherLink)
    {
        using var fixture = new Pair();
        var (a, b) = fixture.Authenticate();
        using (a)
        using (b)
        {
            var policy = new RoutePolicy(MinSamples: 2);
            var frame = new byte[ProbeSession.FrameSize];
            var reports = new List<LinkReading>();
            var now = 2_200_000L;
            var left = a.Reading(now, policy, null);
            var right = b.Reading(now, policy, null);
            var removed = left with { Node = Guid.NewGuid(), At = now };
            var kept = right with
            {
                Node = Guid.NewGuid(),
                Segment = new Guid(5, 6, 7, 8, 9, 1, 2, 0, 0, 0, 0),
                At = now,
            };
            LinkReading[] original = anotherLink ? [removed, kept] : [removed];
            a.Share(left, original, now, 10);
            b.Share(right, original, now, 10);
            Send(a, b);
            b.Reading(now, policy, reports);
            Assert.Contains(reports, item => item.Node == removed.Node);
            a.ResetSharing(withdraw: true);
            for (int i = 0; i < 3; i++)
            {
                now += 200_000;
                if (anotherLink)
                {
                    var current = a.Reading(now, policy, null);
                    if (i == 0)
                        Assert.Equal(default, current);
                    a.Share(current, [kept with { At = now }], now, 10);
                }
                Send(a, b);
                Send(b, a);
            }
            reports.Clear();
            b.Reading(now, policy, reports);
            Assert.DoesNotContain(reports, item => item.Node == removed.Node);
            if (anotherLink)
                Assert.Equal(kept.Node, Assert.Single(reports).Node);

            void Send(ProbeSession source, ProbeSession destination)
            {
                var count = source.Write(frame, now, 10);
                destination.Accept(frame.AsSpan(0, count), now, 10);
            }
        }
    }

    /// <summary>两端设备及两个私有配置文件.</summary>
    private sealed class Pair : IDisposable
    {
        internal readonly string Root = Path.Combine(
            AppContext.BaseDirectory,
            "roam-" + Guid.NewGuid().ToString("N")
        );
        internal readonly Guid Local = Guid.NewGuid();
        internal readonly Guid Remote = Guid.NewGuid();
        internal readonly byte[] Key = RandomNumberGenerator.GetBytes(32);
        internal readonly PeerPath A = new(
            "A",
            "B",
            "simple",
            "127.60.1.1:47001",
            "127.60.1.2:47002"
        );
        internal readonly PeerPath B = new(
            "B",
            "A",
            "simple",
            "127.60.1.2:47002",
            "127.60.1.1:47001"
        );
        internal readonly RoamingStore Left;
        internal readonly RoamingStore Right;

        internal Pair()
        {
            Left = new(Root, 1, Local, Key, [A]);
            Right = new(Root, 2, Remote, Key, [B]);
        }

        internal (ProbeSession, ProbeSession) Authenticate(bool both = true)
        {
            var a = new ProbeSession(A, Key, 0, Guid.NewGuid(), Local, Left);
            var b = new ProbeSession(B, Key, 0, Guid.NewGuid(), Remote, Right);
            var frame = new byte[ProbeSession.FrameSize];
            Assert.False(a.WriteEnrollment(frame, 1, 10));
            a.Discovery.Update(true, []);
            b.Discovery.Update(true, []);
            for (long now = 200_000; now <= 2_000_000; now += 200_000)
            {
                b.Accept(frame.AsSpan(0, a.Write(frame, now, 10)), now, 10);
                a.Accept(frame.AsSpan(0, b.Write(frame, now, 10)), now, 10);
            }
            Assert.True(a.WriteEnrollment(frame, 2_100_000, 10));
            Assert.True(
                b.ReadEnrollment(frame.AsSpan(0, ProbeSession.EnrollmentSize), 2_110_000, 10)
            );
            if (!both)
                return (a, b);
            Assert.True(b.WriteEnrollment(frame, 2_120_000, 10));
            Assert.True(
                a.ReadEnrollment(frame.AsSpan(0, ProbeSession.EnrollmentSize), 2_130_000, 10)
            );
            return (a, b);
        }

        public void Dispose()
        {
            Left.Dispose();
            Right.Dispose();
            Directory.Delete(Root, true);
        }
    }
}
