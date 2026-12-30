using System.Net.Sockets;
using System.Security.Cryptography;
using Vela.Cli;
using Vela.Core;
using Xunit;
using Xunit.Abstractions;

namespace Vela.Tests;

/// <summary>用确定性单调时刻回放丢包和乱序, 再用两个真实后台测量循环验证回环及生命周期.</summary>
/// <param name="log">确定性检测器回放摘要.</param>
public sealed class FastProbeTests(ITestOutputHelper log)
{
    /// <summary>预热到可用, 让后续挑战独立于旧端的认证握手.</summary>
    /// <param name="a">本端.</param>
    /// <param name="b">对端.</param>
    /// <returns>最后样本的单调时刻.</returns>
    internal static long Warm(ProbeSession a, ProbeSession b)
    {
        byte[] frame = new byte[ProbeSession.FrameSize];
        for (long now = 200_000; now <= 6_000_000; now += 200_000)
        {
            b.Accept(frame.AsSpan(0, a.Write(frame, now, 10)), now, 10);
            a.Accept(frame.AsSpan(0, b.Write(frame, now, 10)), now, 10);
        }
        return 6_000_000;
    }

    /// <summary>认证前拒绝短帧, 回复不可反射或重放, 乱序与篡改不能增加质量窗口或刷新备用存活.</summary>
    [Fact]
    public void AuthenticatedReplyIsBoundToChallengeSessionAndDirection()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var path = NetworkTests.Pairs(1)[0];
        var reverse = new PeerPath(path.Remote, path.Local, path.Path, path.Peer, path.Bind);
        using var a = new ProbeSession(path, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var b = new ProbeSession(reverse, key, 0, Guid.NewGuid(), Guid.NewGuid());
        var request = new byte[ProbeSession.ConfirmSize];
        Assert.False(a.WriteConfirm(request, 1, 10));
        var now = Warm(a, b);
        var quality = a.Sample("line0", true, now, 10);
        byte[] reply = new byte[ProbeSession.ConfirmSize];
        byte[]? first = null;
        for (int i = 0; i < 3; i++)
        {
            now += 15_000;
            Assert.True(a.WriteConfirm(request, now, 10));
            Assert.Equal(0, a.AcceptConfirm(request, now, 10));
            Assert.False(b.Accept(request, now, 10));
            var seq = b.AcceptConfirm(request, now, 10);
            Assert.Equal(now, seq);
            Assert.Equal(0, b.AcceptConfirm(request, now, 10));
            Assert.True(b.WriteConfirm(reply, now, 10, seq));
            first ??= reply.ToArray();
        }
        reply[^1] ^= 1;
        Assert.Equal(0, a.AcceptConfirm(reply, now, 10));
        Assert.False(a.Verified(now));
        reply[^1] ^= 1;
        Assert.Equal(0, a.AcceptConfirm(reply, now + 1, 10));
        Assert.True(a.Verified(now));
        Assert.Equal(0, a.AcceptConfirm(first!, now + 30_000, 10));
        Assert.Equal(0, a.AcceptConfirm(reply, now + 40_000, 10));
        Assert.Equal(quality, a.Sample("line0", true, now + 40_000, 10));
        a.RequireConfirmation(now, now + 40_000, true, false);
        Assert.True(a.Sample("line0", true, now + 40_000, 10).Expired);
        Assert.False(a.Sample("line0", false, now + 40_000, 10).Expired);
        Assert.True(a.WriteConfirm(request, now + 50_000, 10));
        var delayed = b.AcceptConfirm(request, now + 51_000, 10);
        Assert.True(b.WriteConfirm(reply, now + 51_000, 10, delayed));
        Assert.Equal(0, a.AcceptConfirm(reply, now + 60_000, 10));
        Assert.False(a.Sample("line0", true, now + 60_000, 10).Expired);
        a.Withdraw(now + 65_000, true, false);
        Assert.True(a.Sample("line0", true, now + 66_000, 10).Expired);
        Assert.False(a.Sample("line0", false, now + 66_000, 10).Expired);
        var frame = new byte[ProbeSession.FrameSize];
        for (int i = 1; i <= 4; i++)
        {
            now += 200_000;
            b.Accept(frame.AsSpan(0, a.Write(frame, now, 10)), now, 10);
            a.Accept(frame.AsSpan(0, b.Write(frame, now, 10)), now, 10);
            Assert.Equal(i < 4, a.Sample("line0", true, now, 10, 4).Expired);
        }
    }

    /// <summary>交错的双向故障事件不得取消另一方向未完成的复核, 后续更严格的门槛也不撤销已核实的方向.</summary>
    /// <param name="outgoing">先撤销出向或入向.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InterleavedVerificationKeepsEachDirectionIndependent(bool outgoing)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var path = NetworkTests.Pairs(1)[0];
        var reverse = new PeerPath(path.Remote, path.Local, path.Path, path.Peer, path.Bind);
        using var a = new ProbeSession(path, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var b = new ProbeSession(reverse, key, 0, Guid.NewGuid(), Guid.NewGuid());
        var now = Warm(a, b);
        a.RequireConfirmation(now + 1, now + 10_000, outgoing, !outgoing);
        Assert.True(a.Sample("p", outgoing, now + 10_000, 10).Expired);
        Assert.False(a.Sample("p", !outgoing, now + 10_000, 10).Expired);
        var frame = new byte[ProbeSession.ConfirmSize];
        Assert.True(a.WriteConfirm(frame, now + 12_000, 10));
        var seq = b.AcceptConfirm(frame, now + 13_000, 10);
        Assert.Equal(now + 12_000, seq);
        Assert.True(b.WriteConfirm(frame, now + 14_000, 10, seq));
        a.RequireConfirmation(now + 15_000, now + 20_000, !outgoing, outgoing);
        Assert.True(a.Sample("p", true, now + 20_000, 10).Expired);
        Assert.True(a.Sample("p", false, now + 20_000, 10).Expired);
        a.AcceptConfirm(frame, now + 21_000, 10);
        Assert.False(a.Sample("p", outgoing, now + 21_000, 10).Expired);
        Assert.True(a.Sample("p", !outgoing, now + 21_000, 10).Expired);
        a.RequireConfirmation(now + 22_000, now + 28_000, !outgoing, outgoing);
        Assert.False(a.Sample("p", outgoing, now + 28_000, 10).Expired);
        Assert.True(a.Sample("p", !outgoing, now + 28_000, 10).Expired);
    }

    /// <summary>同一确认可解除两个等待, 乱序、重放、过期证据和已满足的复核不产生额外唤醒.</summary>
    [Fact]
    public void LateBackupOnlySignalsNewlyVerifiedDirections()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var path = NetworkTests.Pairs(1)[0];
        var reverse = new PeerPath(path.Remote, path.Local, path.Path, path.Peer, path.Bind);
        using var a = new ProbeSession(path, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var b = new ProbeSession(reverse, key, 0, Guid.NewGuid(), Guid.NewGuid());
        var start = Warm(a, b);
        var first = Challenge(15_000);
        var second = Challenge(30_000);
        var third = Challenge(45_000);
        a.RequireConfirmation(start + 1, start + 65_000, true, false);
        a.RequireConfirmation(start + 20_000, start + 66_000, false, true);
        Assert.False(a.TakeConfirmation(start + 66_000));
        first[^1] ^= 1;
        a.AcceptConfirm(first, start + 67_000, 10);
        Assert.False(a.TakeConfirmation(start + 67_000));
        first[^1] ^= 1;
        a.AcceptConfirm(first, start + 68_000, 10);
        Assert.True(a.TakeConfirmation(start + 68_000));
        Assert.False(a.Sample("p", true, start + 68_000, 10).Expired);
        Assert.True(a.Sample("p", false, start + 68_000, 10).Expired);
        a.AcceptConfirm(first, start + 69_000, 10);
        Assert.False(a.TakeConfirmation(start + 69_000));
        a.AcceptConfirm(third, start + 70_000, 10);
        Assert.True(a.TakeConfirmation(start + 70_000));
        Assert.False(a.Sample("p", false, start + 70_000, 10).Expired);
        a.RequireConfirmation(start + 20_000, start + 71_000, true, true);
        a.AcceptConfirm(second, start + 72_000, 10);
        Assert.False(a.TakeConfirmation(start + 72_000));

        var next = Challenge(80_000);
        a.RequireConfirmation(start + 75_000, start + 81_000, true, true);
        a.AcceptConfirm(next, start + 90_000, 10);
        Assert.True(a.TakeConfirmation(start + 90_000));
        Assert.False(a.TakeConfirmation(start + 90_001));
        a.RequireConfirmation(start + 100_000, start + 120_000, true, true);
        Assert.False(a.TakeConfirmation(start + 1_300_001));

        byte[] Challenge(long offset)
        {
            var frame = new byte[ProbeSession.ConfirmSize];
            var sent = start + offset;
            Assert.True(a.WriteConfirm(frame, sent, 10));
            var sequence = b.AcceptConfirm(frame, sent, 10);
            Assert.Equal(sent, sequence);
            Assert.True(b.WriteConfirm(frame, sent, 10, sequence));
            return frame;
        }
    }

    /// <summary>仅本地网络关闭是明确断链. 持续错误合并, 新鲜确认使排队的过期错误失效.</summary>
    [Fact]
    public void OnlyLocalNetworkDownWithdrawsAndCoalesces()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var path = NetworkTests.Pairs(1)[0];
        var reverse = new PeerPath(path.Remote, path.Local, path.Path, path.Peer, path.Bind);
        using var a = new ProbeSession(path, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var b = new ProbeSession(reverse, key, 0, Guid.NewGuid(), Guid.NewGuid());
        Assert.False(a.ReportError(SocketError.NetworkDown, 1));
        var now = Warm(a, b);
        foreach (
            var error in new[]
            {
                SocketError.ConnectionReset,
                SocketError.MessageSize,
                SocketError.ConnectionRefused,
                SocketError.NetworkUnreachable,
            }
        )
        {
            Assert.False(a.ReportError(error, now + 1));
        }
        Assert.False(a.TakeDown());
        Assert.True(a.ReportError(SocketError.NetworkDown, now + 2));
        Assert.False(a.ReportError(SocketError.NetworkDown, now + 3));
        var frame = new byte[ProbeSession.FrameSize];
        now += 200_000;
        b.Accept(frame.AsSpan(0, a.Write(frame, now, 10)), now, 10);
        a.Accept(frame.AsSpan(0, b.Write(frame, now, 10)), now, 10);
        Assert.False(a.TakeDown());
        Assert.True(a.ReportError(SocketError.NetworkDown, now + 1));
        Assert.True(a.TakeDown());
        Assert.False(a.TakeDown());
        Assert.False(a.ReportError(SocketError.NetworkDown, now + 2));
        Assert.True(a.Sample("primary", true, now + 3, 10).Expired);
        Assert.True(a.Sample("primary", false, now + 3, 10).Expired);
    }

    /// <summary>在每个故障相位丢弃 50 ms 或持续静默. 一次短丢包不会击穿连续确认.</summary>
    /// <param name="step">实发间距微秒.</param>
    [Theory]
    [InlineData(13_000)]
    [InlineData(15_625)]
    [InlineData(18_000)]
    public void ShortBurstAndSilence(int step)
    {
        for (int phase = 0; phase < step; phase += 500)
        {
            foreach (bool silent in new[] { false, true })
            {
                var probe = new FastProbe(step);
                long fault = 1_000_000 + phase;
                long failed = 0;
                for (long t = 1_000_000 - step; t <= 1_200_000; t += step)
                {
                    if (probe.Check(t).Failed)
                    {
                        failed = t;
                        break;
                    }
                    probe.Sent(t);
                    if (t < fault || !silent && t >= fault + 50_000)
                    {
                        probe.Reply(t, t + 3_000);
                    }
                }
                if (silent)
                {
                    Assert.InRange(failed - fault, 65_000, 103_000);
                }
                else
                {
                    Assert.Equal(0, failed);
                }
            }
        }
    }

    /// <summary>使用同一检测器对比不同稳态实发频率. 计入故障开始时在途回复丢失, 分别回放首次未确认后加快复核和保持原间距.</summary>
    /// <param name="period">正常实发间距, 单位微秒.</param>
    /// <param name="precise">是否允许在末次挑战等待已足够后提前检查.</param>
    /// <param name="fixedInterval">是否将同一实发下限用于常态和可疑期.</param>
    [Theory]
    [InlineData(13_000, false, false)]
    [InlineData(14_000, false, false)]
    [InlineData(15_000, false, false)]
    [InlineData(15_625, false, false)]
    [InlineData(31_250, false, false)]
    [InlineData(15_000, true, false)]
    [InlineData(15_625, true, false)]
    [InlineData(18_000, true, false)]
    [InlineData(19_000, true, false)]
    [InlineData(20_000, true, false)]
    [InlineData(31_250, true, false)]
    [InlineData(15_625, true, true)]
    [InlineData(18_000, true, true)]
    [InlineData(19_000, true, true)]
    [InlineData(20_000, true, true)]
    public void ReplayDifferentIdleCadences(int period, bool precise, bool fixedInterval)
    {
        const int trials = 512;
        long[] failures = new long[trials];
        int falseShort = 0,
            falseLong = 0;
        for (int trial = 0; trial < trials; trial++)
        {
            var fault = 1_000_000L + trial * period / trials;
            foreach (var duration in new[] { 30_000, 50_000, 400_000 })
            {
                var probe = new FastProbe(fixedInterval ? period : Math.Min(15_000, period));
                var quality = 975_000L + trial * 193 % 200_000;
                for (long t = 1_000_000 - 2 * period; t < 1_300_000; )
                {
                    // 每次 2-6 ms RTT, 质量报告按独立 200 ms 周期确认. 故障期间在途和发出包均丢弃.
                    if (quality + 6_000 <= t)
                    {
                        if (quality + 6_000 < fault || quality >= fault + duration)
                        {
                            probe.Report(quality);
                        }
                        quality += 200_000;
                    }
                    var check = probe.Check(t, precise);
                    if (check.Failed)
                    {
                        if (duration == 30_000)
                        {
                            falseShort++;
                        }
                        else if (duration == 50_000)
                        {
                            falseLong++;
                        }
                        else
                        {
                            failures[trial] = t - fault;
                        }
                        break;
                    }
                    probe.Sent(t);
                    var reply = t + 2_000 + (trial * 83 + t / 100) % 4_001;
                    var next =
                        t + (fixedInterval || check.Since == 0 ? period : Math.Min(period, 15_625));
                    var delivered = reply < fault || t >= fault + duration;
                    if (precise && probe.Deadline < next && (!delivered || probe.Deadline < reply))
                    {
                        t = probe.Deadline;
                        continue;
                    }
                    if (delivered)
                    {
                        probe.Reply(t, reply);
                    }
                    t = next;
                }
            }
        }
        Array.Sort(failures);
        log.WriteLine(
            $"fixed={fixedInterval} precise={precise} cadence_us={period} trials={trials} misses={failures.Count(t => t == 0)} false_30={falseShort} false_50={falseLong} p50_us={(failures[255] + failures[256]) / 2d:F1} p95_us={failures[486]} max_us={failures[^1]}"
        );
        Assert.Equal(0, falseShort);
        Assert.Equal(0, falseLong);
        Assert.DoesNotContain(0L, failures);
    }

    /// <summary>按真实到达时刻回放在途丢包. 同一覆盖下对比正常发送点与可疑期内提前一次复核.</summary>
    /// <param name="rtt">基准往返微秒.</param>
    /// <param name="jitter">往返波动上限微秒.</param>
    /// <param name="advance">是否按调度器最早允许时间发送复核挑战.</param>
    [Theory]
    [InlineData(4_000, 2_000, true)]
    [InlineData(14_000, 2_000, true)]
    [InlineData(15_000, 2_000, true)]
    [InlineData(16_000, 0, true)]
    [InlineData(16_000, 1_000, true)]
    [InlineData(17_000, 1_000, true)]
    [InlineData(24_000, 1_000, true)]
    [InlineData(39_000, 0, true)]
    [InlineData(40_000, 0, false)]
    [InlineData(40_000, 0, true)]
    [InlineData(40_000, 2_000, true)]
    [InlineData(41_000, 0, true)]
    [InlineData(80_000, 2_000, true)]
    [InlineData(200_000, 2_000, true)]
    [InlineData(300_000, 2_000, true)]
    [InlineData(600_000, 2_000, true)]
    public void ReplayInFlightLoss(int rtt, int jitter, bool advance)
    {
        const int trials = 512;
        var silent = new long[trials];
        foreach (int duration in new[] { 30_000, 50_000, 4_000_000 })
        {
            int withdrawn = 0;
            for (int trial = 0; trial < trials; trial++)
            {
                var probe = new FastProbe();
                long next = 1_000_000;
                // 预热也按到达时间交付, 尤其是往返长于实发间隔上限的链路.
                var pending = new PriorityQueue<(long Sent, bool Quality), long>();
                for (int i = 0; i < 96; i++)
                {
                    while (pending.TryPeek(out var ack, out long at) && at <= next)
                    {
                        pending.Dequeue();
                        probe.Reply(ack.Sent, at);
                    }
                    Assert.False(probe.Check(next, true).Failed);
                    probe.Sent(next);
                    pending.Enqueue((next, false), next + rtt);
                    next = probe.Due(false);
                }
                var interval = probe.IntervalUs;
                long fault = next + interval * 8 + 1 + trial * interval / trials;
                long quality = next + trial * 193 % 200_000;
                int sample = trial;
                while (next < fault + 3_000_000)
                {
                    while (quality <= next)
                    {
                        Queue(quality, true);
                        quality += 200_000;
                    }
                    while (pending.TryPeek(out var item, out long received) && received <= next)
                    {
                        pending.Dequeue();
                        if (item.Quality)
                            probe.Report(item.Sent);
                        else
                            probe.Reply(item.Sent, received);
                    }
                    if (probe.Check(next, true).Failed)
                    {
                        Assert.True(next >= fault);
                        withdrawn++;
                        if (duration == 4_000_000)
                            silent[trial] = next - fault;
                        break;
                    }
                    long regular = 0;
                    if (next >= probe.Due(false))
                    {
                        probe.Sent(next);
                        Queue(next, false);
                        regular = next + probe.IntervalUs;
                    }
                    long due = probe.Due(false);
                    long wake = Math.Min(advance ? due : Math.Max(regular, due), probe.Deadline);
                    Assert.True(wake > next);
                    next = wake;
                }

                void Queue(long sent, bool report)
                {
                    long received = sent + rtt + (sample++ * 997 % (2 * jitter + 1)) - jitter;
                    if (received < fault || sent >= fault + duration)
                        pending.Enqueue((sent, report), received);
                }
            }
            log.WriteLine(
                $"rtt_us={rtt} jitter_us={jitter} advance={advance} duration_us={duration} trials={trials} withdrawn={withdrawn}"
            );
            Assert.Equal(duration == 4_000_000 ? trials : 0, withdrawn);
        }
        Array.Sort(silent);
        log.WriteLine(
            $"silent_p50_us={(silent[255] + silent[256]) / 2d:F1} p95_us={silent[486]} max_us={silent[^1]}"
        );
    }

    /// <summary>末次发送前或尚未等够往返余量时不可早判, 在高精度复查前的新进展须优先.</summary>
    [Fact]
    public void EarlyCheckRequiresDeadlineAndAnOutstandingChallenge()
    {
        var probe = new FastProbe();
        probe.Sent(100_000);
        probe.Reply(100_000, 101_000);
        for (long t = 115_000; t <= 175_000; t += 15_000)
        {
            Assert.False(probe.Check(t, true).Failed);
            probe.Sent(t);
        }
        Assert.Equal(180_000, probe.Deadline);
        Assert.False(probe.Check(179_999, true).Failed);
        Assert.False(probe.Check(180_000, false).Failed);
        Assert.True(probe.Check(180_000, true).Failed);
        probe.Reply(175_000, 180_001);
        Assert.False(probe.Check(180_002, true).Failed);
        Assert.Equal(long.MaxValue, probe.Deadline);
    }

    /// <summary>手动唤醒不能丢失, 同一高精度计时器可在前次到期前重设, 触发后自动复位.</summary>
    [Fact]
    public void WakeCoalescesAndInterruptedDeadlineCanBeRearmed()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134))
        {
            return;
        }
        using var alarm = new WindowsAlarm();
        using var wake = new AutoResetEvent(false);
        WaitHandle[] handles = [wake, alarm];
        Assert.True(alarm.Arm(5_000_000));
        wake.Set();
        wake.Set();
        Assert.Equal(0, WaitHandle.WaitAny(handles, 2000));
        Assert.True(alarm.Arm(3000));
        Assert.Equal(1, WaitHandle.WaitAny(handles, 2000));
        Assert.Equal(WaitHandle.WaitTimeout, WaitHandle.WaitAny(handles, 0));
    }

    /// <summary>只在支持的平台验证高精度等待可取消和释放, 不修改系统分辨率.</summary>
    /// <returns>本次计时器和注册已释放.</returns>
    [Fact]
    public async Task OneShotCanBeCancelledAndRearmed()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134))
        {
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                WindowsAlarm.TryWaitAsync(15_000, cancel.Token)
            );
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            Assert.True(await WindowsAlarm.TryWaitAsync(3_000, timeout.Token));
        }
    }

    /// <summary>旧端无短帧回复时不判障, 暂停后重试, 旧回复不能复活, 已有新鲜质量确认可解除怀疑.</summary>
    [Fact]
    public void PausesAndOldPeersNeverCountAsMissedDeadlines()
    {
        var probe = new FastProbe();
        for (long t = 500_000; t <= 2_500_000; t += 500_000)
        {
            Assert.False(probe.Check(t).Failed);
            probe.Sent(t);
        }
        probe.Reply(2_500_000, 2_501_000);
        for (int i = 1; i <= 4; i++)
            probe.Sent(2_500_000 + 15_000 * i);
        Assert.False(probe.Check(3_000_000).Failed);
        probe.Sent(3_000_000);
        Assert.False(probe.Check(3_015_000).Failed);
        probe.Reply(2_560_000, 3_020_000);
        Assert.False(probe.Verified(2_560_000, 0));
        probe.Report(3_001_000);
        Assert.Equal(0, probe.Check(3_030_000).Since);
        Assert.True(probe.TimeoutUs > 65_000);
        probe.Disarm();
        Assert.False(probe.Check(4_000_000).Failed);
    }

    /// <summary>收发过程中反复原序提交和换密钥, 验证新会话仍能双向进展且删空后能够重新绑定.</summary>
    /// <returns>全部回环路径与调度线程已回收.</returns>
    [Fact]
    public async Task ReapplyWhileReceivingAndRotateRecovers()
    {
        var paths = NetworkTests.Pairs(2);
        paths[1] = paths[1] with { Remote = paths[0].Remote };
        var back = paths
            .Select(p => new PeerPath(p.Remote, p.Local, p.Path, p.Peer, p.Bind))
            .ToArray();
        var policy = new RoutePolicy(MinSamples: 2);
        await using var a = new LivePreview(Guid.NewGuid());
        await using var b = new LivePreview(Guid.NewGuid());
        for (int round = 0; round < 2; round++)
        {
            var key = RandomNumberGenerator.GetBytes(32);
            await a.ApplyAsync(paths, key, true, policy, () => { });
            await b.ApplyAsync(back, key, true, policy, () => { });
            await NetworkTests.UntilAsync(() =>
                a.Next(policy).Directions.All(d => d.Candidates.All(c => c.State == "ready"))
                && b.Next(policy).Directions.All(d => d.Candidates.All(c => c.State == "ready"))
            );
            for (int i = 0; i < 64; i++)
            {
                await a.ApplyAsync(paths, key, false, policy, () => { });
                Assert.All(a.Next(policy).Directions, d => Assert.NotNull(d.SelectedPath));
                await Task.Delay(1);
            }
            CryptographicOperations.ZeroMemory(key);
        }
        await a.ApplyAsync([], null, true, policy, () => { });
        using var rebound = new UdpClient(PeerPath.Parse(paths[0].Bind));
        Assert.Empty(a.Next(policy).Directions);
    }

    /// <summary>两端均用真实 PeerLink, 对端分别启用相同多路或独立单路. 断开后不调用 Next 也必须撤销, 同时断开时常规轮次不能复活旧的备用.</summary>
    /// <param name="both">是否同时停止备用.</param>
    /// <param name="symmetric">对端是否也按同一目标分组.</param>
    /// <returns>全部监听已释放.</returns>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task LivePeersFailOverBetweenQualityRounds(bool both, bool symmetric)
    {
        var paths = NetworkTests.Pairs(2);
        paths[1] = paths[1] with { Remote = paths[0].Remote };
        var reverse = paths
            .Select(
                (p, i) =>
                    new PeerPath(
                        p.Remote,
                        symmetric ? p.Local : "remote" + i,
                        p.Path,
                        p.Peer,
                        p.Bind
                    )
            )
            .ToArray();
        var policy = new RoutePolicy(MinSamples: 2, IntervalMs: 5_000, SwitchMargin: 1000);
        var key = RandomNumberGenerator.GetBytes(32);
        await using var a = new LivePreview(Guid.NewGuid());
        await using var b = new LivePreview(Guid.NewGuid());
        await a.ApplyAsync(paths, key, false, policy, () => { });
        await b.ApplyAsync([reverse[0]], key, false, policy, () => { });
        await NetworkTests.UntilAsync(() =>
            a.Next(policy).Directions.All(d => d.SelectedPath == "line0")
        );
        await b.ApplyAsync(reverse, key, false, policy, () => { });
        await NetworkTests.UntilAsync(() =>
            b.Next(policy).Directions.All(d => d.Candidates.All(c => c.State == "ready"))
            && a.Next(policy).Directions.All(d => d.Candidates.All(c => c.State == "ready"))
        );
        var healthy = a.Latest!;
        Assert.All(healthy.Directions, d => Assert.Equal("line0", d.SelectedPath));
#if VELA_INTERNAL_AOT
        // 单独运行此组时, 统计整个测试进程 (双方均在进程内), 不包括启动和路径切换.
        var before = GC.GetTotalAllocatedBytes(true);
        await Task.Delay(3000);
        log.WriteLine(
            $"live_allocated_bytes={GC.GetTotalAllocatedBytes(true) - before} elapsed_target_ms=3000 symmetric={symmetric}"
        );
#else
        await Task.Delay(900);
#endif
        Assert.Same(healthy, a.Latest);
        await b.ApplyAsync(both ? [] : [reverse[1]], key, false, policy, () => { });
        await NetworkTests.UntilAsync(() =>
            a.Latest!.Directions.All(d => d.SelectedPath != "line0")
        );
        string? expected = both ? null : "line1";
        Assert.All(a.Latest!.Directions, d => Assert.Equal(expected, d.SelectedPath));
        Assert.All(a.Next(policy).Directions, d => Assert.Equal(expected, d.SelectedPath));
        await Task.Delay(250);
        Assert.All(a.Next(policy).Directions, d => Assert.Equal(expected, d.SelectedPath));
    }
}
