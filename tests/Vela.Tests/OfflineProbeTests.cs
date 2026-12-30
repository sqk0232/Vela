using System.Net.Sockets;
using System.Security.Cryptography;
using Vela.Cli;
using Vela.Core;
using Xunit;

namespace Vela.Tests;

/// <summary>通过实际回环调度和合成单调时刻, 区分主动发包节拍与测量有效期.</summary>
public sealed partial class NetworkTests
{
    /// <summary>同一网络同时运行健康链路和无响应链路, 对比两个等长收包窗口, 降频时撤销并立即复用端口.</summary>
    /// <returns>所有回环路径已释放.</returns>
    [Fact]
    public async Task OfflinePathSlowsWithoutBlockingHealthyPathOrRemoval()
    {
        var paths = Pairs(2);
        var key = RandomNumberGenerator.GetBytes(32);
        using var sink = new UdpClient(PeerPath.Parse(paths[0].Peer));
        await using var a = new LivePreview(Guid.NewGuid());
        await using var b = new LivePreview(Guid.NewGuid());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await b.ApplyAsync([Reverse(paths[1])], key, false, Fast, () => { });
        await a.ApplyAsync(paths, key, false, Fast, () => { });
        long start = PeerLink.Now;
        int initial = 0,
            offline = 0;
        while (PeerLink.Now - start < 37_000_000)
        {
            while (sink.Available > 0)
            {
                var packet = await sink.ReceiveAsync(timeout.Token);
                Assert.Equal(ProbeSession.BaseSize, packet.Buffer.Length);
                long elapsed = PeerLink.Now - start;
                if (elapsed < 6_000_000)
                    initial++;
                if (elapsed >= 31_000_000)
                    offline++;
            }
            await Task.Delay(50, timeout.Token);
        }
        log.WriteLine(
            $"每 6 秒实际回环质量帧: 起初 {initial}, 长期离线 {offline}, 每帧 {ProbeSession.BaseSize} 字节."
        );
        Assert.InRange(initial, 25, 31);
        Assert.InRange(offline, 4, 8);
        Assert.Equal(2, a.Next(Fast).Directions.Count(d => d.SelectedPath == paths[1].Path));
        await a.ApplyAsync([paths[1]], key, false, Fast, () => { }).WaitAsync(timeout.Token);
        using var rebound = new UdpClient(PeerPath.Parse(paths[0].Bind));
        Assert.All(a.Next(Fast).Directions, d => Assert.Equal(paths[1].Path, d.SelectedPath));
    }

    /// <summary>常规节拍下对端重启, 已收过的上一会话质量帧不能反复打断新握手. 前任的新序号仍能发起复核.</summary>
    [Fact]
    public void RestartIgnoresPreviousQualityReplay()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var a = new ProbeSession(A, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var b = new ProbeSession(B, key, 0, Guid.NewGuid(), Guid.NewGuid());
        long last = Warm(a, b) + 200_000;
        var replay = Write(b, last);
        Assert.True(a.Accept(replay, last, 1));
        using var replacement = new ProbeSession(B, key, last, Guid.NewGuid(), Guid.NewGuid());
        long now = last + 2_000_000;
        for (int i = 0; i < 20; i++, now += 200_000)
        {
            Assert.False(a.Accept(replay, now, 1));
            replacement.Accept(Write(a, now), now, 1);
            a.Accept(Write(replacement, now), now, 1);
        }
        Assert.True(a.CanConfirm(now, 1));
        Assert.True(replacement.CanConfirm(now, 1));
        now += 2_000_000;
        for (int i = 0; i < 10; i++, now += 200_000)
        {
            b.Accept(Write(a, now), now, 1);
            a.Accept(Write(b, now), now, 1);
        }
        Assert.True(a.CanConfirm(now, 1));
        Assert.True(b.CanConfirm(now, 1));
    }

    /// <summary>健康路径和短断保持原节拍. 相邻冷启动路径静默后持续轮试, 非法包不能加速发送.</summary>
    [Fact]
    public void OfflineProbesAreBoundedAndIndependent()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var a = new ProbeSession(A, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var b = new ProbeSession(B, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var idle = new ProbeSession(A, key, 0, Guid.NewGuid(), Guid.NewGuid());
        var invalid = new byte[ProbeSession.BaseSize];
        int sent = 0;
        for (int tick = 0; tick < 450; tick++)
        {
            long now = tick * 200_000L;
            Assert.True(a.TryScheduleProbe(now, out var target));
            Assert.Null(target);
            var request = Write(a, now);
            if (tick is < 160 or >= 190)
            {
                b.Accept(request, now, 1);
                a.Accept(Write(b, now), now, 1);
            }
            if (tick < 150)
            {
                Assert.True(idle.TryScheduleProbe(now, out target));
                Assert.Null(target);
                continue;
            }
            Assert.False(idle.Accept(invalid, now, 1));
            Assert.Equal(tick % 15 < 3, idle.TryScheduleProbe(now, out target));
            if (target.HasValue)
            {
                Assert.Equal(tick / 15 % 2 == 1, target.Value);
                Assert.Equal(ProbeSession.BaseSize, Write(idle, now).Length);
                sent++;
            }
        }
        Assert.Equal(60, sent);
        Assert.True(a.CanConfirm(90_000_000, 1));
    }

    /// <summary>已认证的双方停报后错开 7 轮. 旧包不续期, 新握手必须在对方下一个低频窗口之前唤醒接收方.</summary>
    /// <param name="restart">恢复前是否替换远端会话.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OfflinePeersRecoverWithDisjointWindows(bool restart)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var a = new ProbeSession(A, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var b = new ProbeSession(B, key, 0, Guid.NewGuid(), Guid.NewGuid());
        long last = Warm(a, b) + 200_000;
        var replay = Write(b, last);
        Assert.True(a.Accept(replay, last, 1));
        using var replacement = new ProbeSession(B, key, last, Guid.NewGuid(), Guid.NewGuid());
        var peer = restart ? replacement : b;
        long start = last + 30_000_000;
        for (int tick = 0; tick < 30; tick++)
        {
            long now = start + tick * 200_000L;
            Assert.False(a.Accept(replay, now, 1));
            bool send = a.TryScheduleProbe(now, out var target);
            bool reply = tick >= 7 && peer.TryScheduleProbe(now, out _);
            if (tick <= 7)
            {
                Assert.Equal(tick < 3, send);
                Assert.False(send && reply);
            }
            else
            {
                Assert.True(send);
                Assert.Null(target);
            }
            // 前三帧被丢弃, 第 7 轮首先收到远端的新握手帧.
            var request = send ? Write(a, now) : null;
            var response = reply ? Write(peer, now) : null;
            if (request is not null && tick >= 7)
                peer.Accept(request, now, 1);
            if (response is not null)
            {
                bool accepted = a.Accept(response, now, 1);
                if (tick == 7)
                    Assert.False(accepted);
            }
        }
        foreach (var session in new[] { a, peer })
        {
            long now = start + 6_000_000;
            Assert.True(session.CanConfirm(now, 1));
            foreach (bool outgoing in new[] { true, false })
            {
                var sample = session.Sample("primary", outgoing, now, 1);
                Assert.True(sample.Samples >= 2);
                Assert.True(sample.ObservedAtUtc > ProbeSession.Instant(start));
            }
        }
    }
}
