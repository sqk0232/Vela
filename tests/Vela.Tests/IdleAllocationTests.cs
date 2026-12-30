using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vela.Cli;
using Vela.Core;
using Xunit;
using Xunit.Abstractions;

namespace Vela.Tests;

/// <summary>以同一线程的预热后分配量隔离每轮采样、判定和导出成本.</summary>
/// <param name="log">测试记录.</param>
public sealed class IdleAllocationTests(ITestOutputHelper log)
{
    private const int Count = 10000;

    /// <summary>预热后重复调用固定的操作, 排除测试准备和等待.</summary>
    /// <param name="name">被测步骤.</param>
    /// <param name="action">执行一轮.</param>
    /// <returns>测量区间累计字节数.</returns>
    private long Measure(string name, Action action)
    {
        for (var i = 0; i < 1000; ++i)
            action();
        var start = Stopwatch.GetTimestamp();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Count; ++i)
            action();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var time = Stopwatch.GetElapsedTime(start);
        log.WriteLine(
            $"{name} B/round={bytes / (double)Count:F1} ns/round={time.TotalNanoseconds / Count:F0}"
        );
        return bytes;
    }

    /// <summary>复用缓冲发送不同网络的大、小状态及停机帧, 逐字节核对原协议和换行边界.</summary>
    [Fact]
    public void StatusFramesPreserveBytesAcrossNetworks()
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        var status = new DaemonStatus(
            true,
            123,
            DateTimeOffset.UnixEpoch,
            new Preview(9, "live", DateTimeOffset.UnixEpoch, [], false),
            new RoutePolicy(),
            "desktop",
            true,
            "D:\\中文目录\\<test>\n",
            NetworkTests.Pairs(2),
            Guid.NewGuid(),
            true,
            [new("1", "a", "b", "c", "d", [new("2", "e", "f", "g", "h")])],
            2,
            [
                new(1, false, 0, false),
                new(2, true, 2, true),
                new(3, false, 0, false),
                new(4, false, 0, false),
            ]
        );
        var expanded = status with { CliDirectory = new string('测', 2048) };
        var other = new DaemonStatus(true, NetworkId: 4);
        foreach (var snapshot in new[] { status, expanded, other, new DaemonStatus(false), status })
        {
            var expected = LegacyFrame(snapshot);
            var actual = Daemon.EncodeStatus(buffer, snapshot);
            Assert.Equal(expected, actual.ToArray());
        }
        Assert.True(buffer.Capacity > 4096);
    }

    /// <summary>保留原有两次字符串构造和 UTF-8 转换作为独立对照.</summary>
    /// <param name="status">同一份只读快照.</param>
    /// <returns>含单个 LF 的原始字节.</returns>
    private static byte[] LegacyFrame(DaemonStatus status) =>
        Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(status, VelaJson.Default.DaemonStatus) + "\n"
        );

    /// <summary>测量同一活动网络在无查询、立即导出、重复读取三种情况下的双向判定开销.</summary>
    /// <param name="count">两路时为同目标主备, 其余为独立目标.</param>
    /// <returns>各端点已释放.</returns>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(8)]
    public async Task MeasuresSteadyRoutes(int count)
    {
        var policy = new RoutePolicy(MinSamples: 2, IntervalMs: 400, SwitchMargin: 1000);
        var paths = NetworkTests.Pairs(count);
        if (count == 2)
            paths[1] = paths[1] with { Remote = paths[0].Remote };
        var reverse = paths
            .Select(p => new PeerPath("peer", p.Local, p.Path, p.Peer, p.Bind))
            .ToArray();
        var key = RandomNumberGenerator.GetBytes(32);
        await using var a = new LivePreview(Guid.NewGuid());
        await using var b = new LivePreview(Guid.NewGuid());
        await b.ApplyAsync(reverse, key, false, policy, () => { });
        await a.ApplyAsync(paths, key, false, policy, () => { });
        CryptographicOperations.ZeroMemory(key);
        await NetworkTests.UntilAsync(() =>
            a.Next(policy).Directions.All(d => d.Candidates.All(c => c.State == "ready"))
        );
        var first = a.Latest!;
        var original = JsonSerializer.Serialize(first, VelaJson.Default.Preview);
        Assert.Equal(0, Measure($"tick{count}", () => a.Tick(policy)));
        var beforeRead = DateTimeOffset.UtcNow;
        var next = a.Latest!;
        Assert.Equal(first.Round + Count + 1000, next.Round);
        Assert.True(next.SampledAtUtc <= beforeRead);
        Assert.Same(next, a.Latest);
        Assert.NotSame(first.Directions, next.Directions);
        Assert.NotSame(first.Directions[0].Candidates, next.Directions[0].Candidates);
        var changed = a.WhenChanged(next.Round);
        Assert.True(Measure($"full{count}", () => a.Next(policy)) > 0);
        Assert.Equal(0, Measure("cached", () => _ = a.Latest));
        Assert.False(changed.IsCompleted);
        a.Reset(policy);
        Assert.Null(a.Latest);
        a.Tick(policy);
        Assert.True(changed.IsCompletedSuccessfully);
        Assert.True(a.WhenChanged(next.Round).IsCompletedSuccessfully);
        var reconfigured = a.Latest!;
        a.SetDiscovery(true);
        Assert.Equal(reconfigured.SampledAtUtc, a.Latest!.SampledAtUtc);
        Assert.True(a.Latest.Round > reconfigured.Round);
        await Task.Delay(25);
        a.Tick(policy);
        Assert.True(a.Latest.SampledAtUtc > reconfigured.SampledAtUtc);
        Assert.Equal(original, JsonSerializer.Serialize(first, VelaJson.Default.Preview));
        if (count == 2)
        {
            var status = new DaemonStatus(
                true,
                Environment.ProcessId,
                DateTimeOffset.UtcNow,
                first,
                policy,
                "desktop",
                true,
                AppContext.BaseDirectory,
                paths,
                Guid.NewGuid(),
                Suggestions: [],
                Networks:
                [
                    new(1, true, 2, false),
                    new(2, false, 0, false),
                    new(3, false, 0, false),
                    new(4, false, 0, false),
                ]
            );
            var buffer = new ArrayBufferWriter<byte>(4096);
            var expected = LegacyFrame(status);
            Assert.Equal(expected, Daemon.EncodeStatus(buffer, status).ToArray());
            log.WriteLine($"status_frame_bytes={expected.Length}");
            var before = Measure("status-text", () => LegacyFrame(status));
            var after = Measure("status-utf8", () => Daemon.EncodeStatus(buffer, status));
            Assert.True(after < before);
        }
    }

    /// <summary>比较公开入口与复用缓冲的选路、重复窗口、确认计数、过期和双向独立输入.</summary>
    [Fact]
    public void DeferredDecisionsMatchPublicResults()
    {
        var policy = new RoutePolicy(Confirmations: 2);
        var direct = new RouteSelector("A->B", policy);
        var deferred = new RouteSelector("A->B", policy);
        RouteObservation[] buffer = new RouteObservation[2];
        var rounds = new[] { 0, 1, 1, 2, 3, 4 };
        string?[] expected = ["a", "a", "a", "b", "a", null];
        for (var n = 0; n < rounds.Length; n++)
        {
            var i = rounds[n];
            var now = DateTimeOffset.UnixEpoch.AddSeconds(i);
            PathSample[] samples =
            [
                new("a", now, 20, 0, i == 0 ? 1 : 50, 1, Expired: i == 4),
                new("b", now, 20, 0, 10, 2, Failed: i >= 3, Relative: true, RttMs: 5),
            ];
            buffer[0] = samples[0];
            buffer[1] = samples[1];
            var result = deferred.Decide(now, buffer);
            var reference = direct.Evaluate(now, samples);
            Assert.Equal(expected[n], result.SelectedPath);
            Assert.Equal(reference.Reason, result.Reason);
            Assert.Equal(reference.Candidates, result.Snapshot().Candidates);
        }
    }
}
