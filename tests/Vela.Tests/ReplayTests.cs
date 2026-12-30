using System.Diagnostics;
using Vela.Core;
using Xunit;
using Xunit.Abstractions;

namespace Vela.Tests;

/// <summary>验证防抖窗口边界, 用固定演示输入记录同线程分配量.</summary>
/// <param name="output">测试输出.</param>
public sealed class ReplayTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset At = DateTimeOffset.UnixEpoch;

    /// <summary>构造三条路径的同一观测窗口, 允许用新的判定时刻重放.</summary>
    /// <param name="selector">方向判定器.</param>
    /// <param name="second">观测窗口序号.</param>
    /// <param name="best">唯一领先的路径.</param>
    /// <param name="now">可选判定时刻.</param>
    /// <returns>当前建议.</returns>
    private static string? Select(RouteSelector selector, int second, string best, int? now = null)
    {
        var at = At.AddSeconds(second);
        return selector
            .Evaluate(
                At.AddSeconds(now ?? second),
                new PathSample("direct", at, 100, 0, best == "direct" ? 5 : 30, 1),
                new PathSample("A", at, 100, 0, best == "A" ? 5 : 30, 1),
                new PathSample("B", at, 100, 0, best == "B" ? 5 : 30, 1)
            )
            .SelectedPath;
    }

    /// <summary>交替领先不能合并, 同一候选连续领先才允许切换.</summary>
    [Fact]
    public void AlternatingLeadersNeverCombine()
    {
        var selector = new RouteSelector("A->B", new());
        Assert.Equal("direct", Select(selector, 0, "direct"));
        Assert.Equal("direct", Select(selector, 1, "A"));
        Assert.Equal("direct", Select(selector, 2, "B"));
        Assert.Equal("direct", Select(selector, 3, "A"));
        Assert.Equal("A", Select(selector, 4, "A"));
    }

    /// <summary>两条中继都连续强于当前路径时, 名次交替不应阻止切换.</summary>
    [Fact]
    public void SustainedChallengersMayExchangeRanks()
    {
        var selector = new RouteSelector("A->B", new());
        var direct = new PathSample("direct", At, 100, 0, 100, 0);
        selector.Evaluate(At, direct);
        var first = At.AddSeconds(1);
        var second = At.AddSeconds(2);
        var a = direct with { Path = "A", ObservedAtUtc = first, DelayMs = 20 };
        var b = direct with { Path = "B", ObservedAtUtc = first, DelayMs = 21 };
        Assert.Equal("direct", selector.Evaluate(first, direct, a, b).SelectedPath);
        Assert.Equal(
            "B",
            selector
                .Evaluate(
                    second,
                    direct,
                    a with
                    {
                        ObservedAtUtc = second,
                        DelayMs = 21,
                    },
                    b with
                    {
                        ObservedAtUtc = second,
                        DelayMs = 20,
                    }
                )
                .SelectedPath
        );
    }

    /// <summary>当轮第一名尚未达标时, 应选择已达标的次优中继.</summary>
    [Fact]
    public void PicksBestConfirmedInsteadOfNewLeader()
    {
        var selector = new RouteSelector("A->B", new());
        Select(selector, 0, "direct");
        Select(selector, 1, "A");
        var second = At.AddSeconds(2);
        Assert.Equal(
            "A",
            selector
                .Evaluate(
                    second,
                    new PathSample("direct", second, 100, 0, 30, 1),
                    new PathSample("A", second, 100, 0, 10, 1),
                    new PathSample("B", second, 100, 0, 5, 1)
                )
                .SelectedPath
        );
    }

    /// <summary>恢复保持后回放旧窗口, 不得提前达到两次确认.</summary>
    [Fact]
    public void ReplayedBeforeResetDoesNotCountAgain()
    {
        var selector = new RouteSelector("A->B", new());
        Select(selector, 0, "direct");
        Select(selector, 1, "A");
        Select(selector, 2, "direct");
        Assert.Equal("direct", Select(selector, 1, "A", 3));
        Assert.Equal("direct", Select(selector, 4, "A"));
        Assert.Equal("direct", Select(selector, 4, "A", 5));
        Assert.Equal("A", Select(selector, 6, "A"));
    }

    /// <summary>切换后重放旧的两个胜出窗口, 不允许切回旧路径.</summary>
    [Fact]
    public void ReplayedBeforeSwitchCannotRevert()
    {
        var selector = new RouteSelector("A->B", new());
        Select(selector, 0, "direct");
        Select(selector, 1, "direct");
        Select(selector, 2, "A");
        Assert.Equal("A", Select(selector, 3, "A"));
        Assert.Equal("A", Select(selector, 0, "direct", 4));
        Assert.Equal("A", Select(selector, 1, "direct", 5));
    }

    /// <summary>迟到的全故障旧窗口不能清除较新选择, 最新故障及过期仍须立即生效.</summary>
    [Fact]
    public void IgnoresOldFailureWhileDecisionIsFresh()
    {
        var selector = new RouteSelector("A->B", new());
        Select(selector, 5, "direct");
        var failed = new PathSample("direct", At.AddSeconds(4), 100, 100, 0, 0);
        Assert.Equal("direct", selector.Evaluate(At.AddSeconds(6), failed).SelectedPath);
        Assert.Null(
            selector
                .Evaluate(At.AddSeconds(6), failed with { ObservedAtUtc = At.AddSeconds(6) })
                .SelectedPath
        );
        Select(selector, 7, "direct");
        Assert.Null(selector.Evaluate(At.AddSeconds(18), failed).SelectedPath);
    }

    /// <summary>同一线程在预热后测量完整模拟轮次的托管分配, 验证每种双向组合的次数.</summary>
    [Fact]
    public void ReportsAllocationPerRound()
    {
        var simulation = new Simulation(new());
        const int rounds = 9000;
        for (var i = 0; i < 900; i++)
        {
            simulation.Next(At.AddSeconds(i));
        }

        var expected = new[] { 0, 2, 2, 2, 1, 1, 1, 0, 0 };
        var timings = new double[7];
        var allocations = new long[timings.Length];
        for (var repeat = 0; repeat < timings.Length; repeat++)
        {
            var counts = new int[4];
            var mismatches = 0;
            var before = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            for (var i = 0; i < rounds; i++)
            {
                var frame = simulation.Next(At.AddSeconds(900 + repeat * rounds + i));
                var forward = frame.Directions[0].SelectedPath;
                var reverse = frame.Directions[1].SelectedPath;
                var index = (forward == "relay-1" ? 2 : 0) + (reverse == "relay-1" ? 1 : 0);
                counts[index]++;
                if (
                    forward is not ("direct" or "relay-1")
                    || reverse is not ("direct" or "relay-1")
                    || index != expected[i % expected.Length]
                )
                {
                    mismatches++;
                }
            }
            timings[repeat] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            allocations[repeat] = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0, mismatches);
            Assert.Equal([3000, 3000, 3000, 0], counts);
            output.WriteLine(
                $"run={repeat + 1}, ms={timings[repeat]:F3}, bytes={allocations[repeat]}, combinations={string.Join(",", counts)}"
            );
        }
        Array.Sort(timings);
        Array.Sort(allocations);
        var middle = timings.Length / 2;
        output.WriteLine(
            $"rounds={rounds}, median ms={timings[middle]:F3}, median bytes/round={allocations[middle] / (double)rounds:F2}"
        );
    }
}
