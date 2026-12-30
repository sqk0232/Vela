using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Vela.Cli;
using Vela.Core;
using Xunit;
using NetworkCredential = Vela.Core.NetworkCredential;

namespace Vela.Tests;

/// <summary>用本机临时端点和合成单调时刻验证握手限流及临时拉黑.</summary>
public sealed partial class NetworkTests
{
    /// <summary>真实的两类凭据不匹配都在第五次时限制本路径, 其他会话不受影响, 到期自动恢复双向测量.</summary>
    /// <param name="wrongName">更改网络名或更改口令.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BlocksWrongCredentialsForOneMinuteOnly(bool wrongName)
    {
        var name = Guid.NewGuid().ToString("N");
        var password = Guid.NewGuid().ToString("N");
        var key = NetworkCredential.Derive(name, password);
        var wrongKey = NetworkCredential.Derive(
            wrongName ? name + "x" : name,
            wrongName ? password : password + "x"
        );
        using var local = new ProbeSession(A, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var wrong = new ProbeSession(B, wrongKey, 0, Guid.NewGuid(), Guid.NewGuid());
        using var peer = new ProbeSession(B, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var other = new ProbeSession(A, wrongKey, 0, Guid.NewGuid(), Guid.NewGuid());
        for (long time = 200_000; time <= 1_000_000; time += 200_000)
        {
            Assert.False(local.Accept(Write(wrong, time), time, 10));
            Assert.Equal(time == 1_000_000 ? 0 : ProbeSession.BaseSize, Write(local, time).Length);
        }

        // 不允许正确或错误重试提前解除或延长限制, 不影响另一网络的同一端点.
        for (long time = 1_000_001; time < 61_000_000; time += 1_000_000)
        {
            Assert.False(local.Accept(Write(peer, time), time, 10));
            Assert.False(local.Accept(Write(wrong, time), time, 10));
            Assert.False(local.Connected);
            Assert.Empty(Write(local, time));
            Assert.NotEmpty(Write(other, time));
            Assert.True(local.Sample(A.Path, false, time, 10).Failed);
            Assert.True(local.Sample(A.Path, true, time, 10).Failed);
        }
        Assert.Empty(Write(local, 60_999_999));
        for (long time = 61_000_000; time <= 63_000_000; time += 200_000)
        {
            var request = Write(local, time);
            Assert.NotEmpty(request);
            peer.Accept(request, time, 10);
            local.Accept(Write(peer, time), time, 10);
        }
        Assert.True(local.Sample(A.Path, true, 63_000_000, 10).Samples >= 3);
        Assert.True(local.Sample(A.Path, false, 63_000_000, 10).Samples >= 3);
    }

    /// <summary>连续三十秒按滑动窗口判断. 旧失败超窗后只退出该次, 其他失败继续累计.</summary>
    [Fact]
    public void HandshakeFailureWindowSlides()
    {
        using var local = new ProbeSession(
            A,
            RandomNumberGenerator.GetBytes(32),
            0,
            Guid.NewGuid(),
            Guid.NewGuid()
        );
        using var wrong = new ProbeSession(
            B,
            RandomNumberGenerator.GetBytes(32),
            0,
            Guid.NewGuid(),
            Guid.NewGuid()
        );
        foreach (var now in new long[] { 0, 6_000_000, 12_000_000, 18_000_000, 30_000_001 })
        {
            Assert.False(local.Accept(Write(wrong, now), now, 10));
            Assert.NotEmpty(Write(local, now));
        }
        Assert.False(local.Accept(Write(wrong, 36_000_000), 36_000_000, 10));
        Assert.Empty(Write(local, 36_000_000));
    }

    /// <summary>认证成功时清零, 同一无效包重复到达、成功报文重放和非法时钟均不能计为新失败.</summary>
    [Fact]
    public void HandshakeRejectsReplaysAndClearsFailuresOnProgress()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var clock = Guid.NewGuid();
        using var local = new ProbeSession(A, key, 0, clock, Guid.NewGuid());
        using var peer = new ProbeSession(B, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var invalidClock = new ProbeSession(B, key, 0, clock, Guid.NewGuid());
        using var wrong = new ProbeSession(
            B,
            RandomNumberGenerator.GetBytes(32),
            0,
            Guid.NewGuid(),
            Guid.NewGuid()
        );
        for (long time = 0; time < 800_000; time += 200_000)
            Assert.False(local.Accept(Write(wrong, time), time, 10));
        var initial = Write(peer, 800_000);
        Assert.False(local.Accept(initial, 800_000, 10));
        var repeated = Write(wrong, 1_000_000);
        for (long time = 1_000_000; time < 3_000_000; time += 200_000)
        {
            Assert.False(local.Accept(repeated, time, 10));
            Assert.False(local.Accept(initial, time, 10));
            Assert.False(local.Accept(Write(invalidClock, time), time, 10));
            Assert.NotEmpty(Write(local, time));
        }
        for (long time = 3_000_000; time < 3_600_000; time += 200_000)
        {
            Assert.False(local.Accept(Write(wrong, time), time, 10));
            Assert.NotEmpty(Write(local, time));
        }
        Assert.False(local.Accept(Write(wrong, 3_600_000), 3_600_000, 10));
        Assert.Empty(Write(local, 3_600_000));
    }

    /// <summary>握手鉴权可突发五次, 之后每 100 毫秒一次. 非法长度和短帧不占该预算, 被丢弃的包不计失败.</summary>
    [Fact]
    public void HandshakeBudgetDropsExcessBeforeCountingFailures()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var clock = Guid.NewGuid();
        using var local = new ProbeSession(A, key, 0, clock, Guid.NewGuid());
        using var invalidClock = new ProbeSession(B, key, 0, clock, Guid.NewGuid());
        using var wrong = new ProbeSession(
            B,
            RandomNumberGenerator.GetBytes(32),
            0,
            Guid.NewGuid(),
            Guid.NewGuid()
        );
        foreach (var length in new[] { 0, 1, 76, 147, 149, 167, 321, 8192 })
        {
            Assert.False(local.Accept(new byte[length], 0, 10));
            Assert.Equal(0, local.AcceptConfirm(new byte[length], 0, 10));
        }
        for (int i = 0; i < 4; i++)
            Assert.False(local.Accept(Write(wrong, 0), 0, 10));
        Assert.False(local.Accept(Write(invalidClock, 0), 0, 10));
        for (int i = 0; i < 16; i++)
            Assert.False(local.Accept(Write(wrong, 99_999), 99_999, 10));
        Assert.NotEmpty(Write(local, 99_999));
        Assert.False(local.Accept(Write(wrong, 100_000), 100_000, 10));
        Assert.Empty(Write(local, 100_000));
    }

    /// <summary>活跃会话仍按原协议处理连续有效帧. 混入的无效报文不会断开, 失效后重新保护握手.</summary>
    [Fact]
    public void ActiveSessionBypassesHandshakeLimitsUntilSilent()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var local = new ProbeSession(A, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var peer = new ProbeSession(B, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var wrong = new ProbeSession(
            B,
            RandomNumberGenerator.GetBytes(32),
            0,
            Guid.NewGuid(),
            Guid.NewGuid()
        );
        var now = Warm(local, peer);
        for (int i = 0; i < 10; i++)
        {
            now += 1_000;
            Assert.False(local.Accept(Write(wrong, now), now, 10));
            Assert.True(local.Accept(Write(peer, now), now, 10));
        }
        for (int i = 0; i < 6; i++)
            Assert.False(local.Accept(Write(wrong, now), now, 10));
        Assert.NotEmpty(Write(local, now));
        Assert.True(local.WriteConfirm(new byte[ProbeSession.ConfirmSize], now, 10));
        Assert.True(local.Sample(A.Path, false, now, 10).Samples > 0);

        now += 1_200_001;
        for (int i = 0; i < 5; i++)
            Assert.False(local.Accept(Write(wrong, now), now, 10));
        Assert.Empty(Write(local, now));
        Assert.False(local.WriteConfirm(new byte[ProbeSession.ConfirmSize], now, 10));
        Assert.True(local.Sample(A.Path, false, now, 10).Failed);
    }

    /// <summary>固定 UDP 端点过滤外部来源, 受限路径不发空包, 另一条真实回环路径仍然持续探测.</summary>
    /// <returns>所有临时套接字已释放.</returns>
    [Fact]
    public async Task LoopbackBlockIsScopedToOneConfiguredEndpoint()
    {
        var paths = Pairs(2);
        using var first = new UdpClient(PeerPath.Parse(paths[0].Peer));
        using var second = new UdpClient(PeerPath.Parse(paths[1].Peer));
        using var outsider = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var token = timeout.Token;
        var target = PeerPath.Parse(paths[0].Bind);
        using var wrong = new ProbeSession(
            Reverse(paths[0]),
            RandomNumberGenerator.GetBytes(32),
            0,
            Guid.NewGuid(),
            Guid.NewGuid()
        );
        await using var monitor = new LivePreview(Guid.NewGuid());
        var key = RandomNumberGenerator.GetBytes(32);
        await monitor.ApplyAsync(paths, key, false, Fast, () => { });
        await first.ReceiveAsync(token);
        for (int i = 0; i < 6; i++)
            await outsider.SendAsync(Write(wrong, PeerLink.Now), target, token);
        await first.SendAsync(new byte[ProbeSession.FrameSize + 20], target, token);
        await first.SendAsync(new byte[3], target, token);
        await first.ReceiveAsync(token);
        for (int i = 0; i < 5; i++)
            await first.SendAsync(Write(wrong, PeerLink.Now), target, token);
        using var quiet = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await first.ReceiveAsync(quiet.Token)
        );
        for (int i = 0; i < 4; i++)
            Assert.Equal(ProbeSession.BaseSize, (await second.ReceiveAsync(token)).Buffer.Length);
        Assert.Equal(0, outsider.Available);
        await monitor.ApplyAsync(paths, key, true, Fast, () => { });
        Assert.Equal(ProbeSession.BaseSize, (await first.ReceiveAsync(token)).Buffer.Length);
    }
}
