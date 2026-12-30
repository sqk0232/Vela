using Vela.Core;
using Xunit;

namespace Vela.Tests;

/// <summary>验证双向选路、指标计算和校验边界.</summary>
public sealed class SelectionTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.UnixEpoch.AddMinutes(1);
    private static readonly PathSample Direct = new("direct", At, 100, 0, 12, 1);
    private static readonly PathSample Relay = new("relay-1", At, 100, 0, 25, 2);

    /// <summary>去除重复和越界序号, 用相对时间计算延迟差.</summary>
    [Fact]
    public void MeasuresLossAndJitterBySequence()
    {
        var sample = SampleWindow.Measure(
            "direct",
            At,
            [0, 10, 20, 30],
            [new(3, 46), new(1, 40), new(0, 10), new(1, 22), new(4, 58), new(-1, 0)]
        );
        Assert.Equal(1, sample.Lost);
        Assert.Equal(38d / 3, sample.DelayMs);
        Assert.Equal(3, sample.JitterMs);
        var view = new RouteSelector("A->B", new(MinSamples: 4)).Evaluate(At, sample);
        Assert.Equal(25, Assert.Single(view.Candidates).LossPercent);
    }

    /// <summary>正向劣化不影响反向, 反转时等待独立确认, 恢复后两边都直达.</summary>
    [Fact]
    public void ReversesAndRecoversIndependently()
    {
        var simulation = new Simulation(new());
        var frames = Enumerable
            .Range(0, simulation.CycleLength)
            .Select(i => simulation.Next(At.AddSeconds(i)))
            .ToArray();
        Assert.Equal(["relay-1", "direct"], frames[0].Directions.Select(d => d.SelectedPath));
        Assert.Equal(["relay-1", "direct"], frames[3].Directions.Select(d => d.SelectedPath));
        Assert.Equal(["direct", "relay-1"], frames[4].Directions.Select(d => d.SelectedPath));
        Assert.Equal(["direct", "direct"], frames[^1].Directions.Select(d => d.SelectedPath));
        Assert.All(frames, frame => Assert.True(frame.Synthetic));
    }

    /// <summary>同一窗口不能重复确认, 中断后须重新累计.</summary>
    [Fact]
    public void RequiresConsecutiveDistinctWins()
    {
        var selector = new RouteSelector("A->B", new());
        var impaired = Direct with { Lost = 10 };
        selector.Evaluate(At, Direct, Relay);
        selector.Evaluate(At, impaired, Relay);
        Assert.Equal("direct", selector.Evaluate(At, impaired, Relay).SelectedPath);
        selector.Evaluate(At, Direct, Relay);
        var next = At.AddSeconds(1);
        Assert.Equal(
            "direct",
            selector.Evaluate(next, impaired, Relay with { ObservedAtUtc = next }).SelectedPath
        );
        Assert.Equal(
            "relay-1",
            selector
                .Evaluate(
                    next.AddSeconds(1),
                    impaired,
                    Relay with
                    {
                        ObservedAtUtc = next.AddSeconds(1),
                    }
                )
                .SelectedPath
        );
    }

    /// <summary>故障绕过防抖, 不使用过期、未来、全丢或样本不足的路径.</summary>
    [Fact]
    public void ExcludesUnavailableAndFailsOverImmediately()
    {
        var selector = new RouteSelector("A->B", new());
        selector.Evaluate(At, Direct, Relay);
        Assert.Equal(
            "relay-1",
            selector.Evaluate(At, Direct with { Failed = true }, Relay).SelectedPath
        );
        var none = selector.Evaluate(
            At,
            Direct with
            {
                Samples = 1,
            },
            Relay with
            {
                ObservedAtUtc = At.AddSeconds(-11),
            },
            Direct with
            {
                Path = "future",
                ObservedAtUtc = At.AddSeconds(1),
            },
            Direct with
            {
                Path = "lost",
                Lost = 100,
            }
        );
        Assert.Null(none.SelectedPath);
        Assert.Equal(
            ["insufficient", "stale", "stale", "failed"],
            none.Candidates.Select(c => c.State)
        );
        Assert.All(none.Candidates, candidate => Assert.Null(candidate.Score));
        Assert.Equal("direct", selector.Evaluate(At, Direct).SelectedPath);
    }

    /// <summary>小幅优势不切换, 允许不止一个中继候选.</summary>
    [Fact]
    public void ComparesAllCandidatesAndEnforcesMargin()
    {
        var selector = new RouteSelector("A->B", new(Confirmations: 1));
        selector.Evaluate(At, Direct);
        Assert.Equal(
            "direct",
            selector
                .Evaluate(
                    At.AddSeconds(1),
                    Direct,
                    Relay with
                    {
                        DelayMs = 10,
                        ObservedAtUtc = At.AddSeconds(1),
                    }
                )
                .SelectedPath
        );
        Assert.Equal(
            "relay-2",
            selector
                .Evaluate(
                    At.AddSeconds(2),
                    Direct,
                    Relay,
                    Relay with
                    {
                        Path = "relay-2",
                        DelayMs = 3,
                        ObservedAtUtc = At.AddSeconds(2),
                    }
                )
                .SelectedPath
        );
    }

    /// <summary>拒绝非法参数和无效样本.</summary>
    [Fact]
    public void RejectsBadValues()
    {
        Assert.Throws<ArgumentException>(() =>
            new RoutePolicy(MaxAgeSeconds: 1, IntervalMs: 1001).Validate()
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new RoutePolicy(SwitchMargin: double.NaN).Validate()
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new RoutePolicy(Confirmations: 0).Validate()
        );
        var selector = new RouteSelector("A->B", new());
        Assert.Throws<ArgumentException>(() => selector.Evaluate(At, Direct, Direct));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            selector.Evaluate(At, Direct with { Lost = 101 })
        );
    }
}
