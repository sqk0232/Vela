using Vela.Cli;
using Vela.Core;
using Xunit;

namespace Vela.Tests;

/// <summary>固定输入回放, 检查两条中继在不同方向上独立确认.</summary>
public sealed class RelayPreviewTests
{
    private readonly RelayPreview _planner = new();
    private readonly RoutePolicy _policy = new(Confirmations: 2, SwitchMargin: 5);
    private readonly HashSet<string> _allowed = ["AB", "AC", "AD"];

    /// <summary>两个中继只有轮流达标时不能合并票数. 旧的远端窗口和失效直达也不能加票.</summary>
    [Fact]
    public void AlternatingAndRepeatedSamplesCannotConfirm()
    {
        Assert.Null(Replay(1, 2, 100));
        Assert.Null(Replay(2, 100, 2));
        Assert.Null(Replay(3, 2, 100));
        Assert.Null(Replay(4, 2, 100, observed: 3));
        Assert.Null(Replay(5, 2, 100, direct: false));
        Assert.Null(Replay(6, 2, 100));
        var only = Assert.Single(Replay(7, 2, 100)!);
        Assert.Equal("A", only.From);
        Assert.Equal("D", only.To);
        Assert.Equal(["AB", "BD"], only.Hops.Select(h => h.Path));
        Assert.Equal(2.98, only.EstimatedLossPercent, 4);
        Assert.Equal(3, only.EstimatedJitterMs);
    }

    /// <summary>排名交替但各自持续达标时选当前已确认的最优组合. 去程和回程可经不同节点.</summary>
    [Fact]
    public void BothRelaysStayQualifiedAcrossRankChangesAndDirections()
    {
        Assert.Null(Replay(1, 1, 4, 2, 1));
        var result = Replay(2, 4, 1, 1, 3)!;
        Assert.Equal(2, result.Length);
        Assert.Equal(
            ["AC", "CD"],
            Assert.Single(result, s => s.From == "A").Hops.Select(h => h.Path)
        );
        Assert.Equal(
            ["BD", "AB"],
            Assert.Single(result, s => s.From == "D").Hops.Select(h => h.Path)
        );
        Assert.Equal(
            ["BD", "AB"],
            Assert.Single(Replay(3, 100, 100, 1, 8)!).Hops.Select(h => h.Path)
        );
        _allowed.Remove("AB");
        Assert.Equal(
            ["CD", "AC"],
            Assert.Single(Replay(4, 100, 100, 1, 8)!).Hops.Select(h => h.Path)
        );
    }

    /// <summary>同一时刻分别输入 B 和 C 的两向质量. 直达的异常高 RTT 不参与方向比较.</summary>
    private RouteSuggestion[]? Replay(
        int round,
        int b,
        int c,
        int backB = 100,
        int backC = 100,
        int? observed = null,
        bool direct = true
    )
    {
        var now = round * 1_000_000L;
        var at = (observed ?? round) * 1_000_000L;
        RouteDecision[] directions =
        [
            Selected("A->D", "AD", 40),
            Selected("D->A", "AD", 40),
            Selected("A->B", "AB", 1),
            Selected("B->A", "AB", 1),
            Selected("A->C", "AC", 1),
            Selected("C->A", "AC", 1),
        ];
        _planner.Begin();
        Add("B", b, backB);
        Add("C", c, backC);
        Add("A", 0, 0);
        var result = _planner.Finish(_policy);
        Assert.All(directions, d => Assert.True(d.SelectedPath == d.Candidates[0].Path || !direct));
        return result;

        RouteDecision Selected(string direction, string path, double jitter) =>
            new(
                direction,
                !direct && path == "AD" ? null : path,
                "",
                [
                    new RouteObservation(
                        path,
                        ProbeSession.Instant(now),
                        100,
                        1,
                        0,
                        jitter,
                        Relative: true,
                        RttMs: 5000
                    )
                    {
                        Score = jitter + 5,
                        State = "ready",
                        Loss = 1,
                    },
                ]
            );

        void Add(string via, int forward, int reverse)
        {
            Candidate Sample(int jitter) => new(via + "D", null, jitter, 2, 100, null, "ready", 1);
            _planner.Consider(
                "A",
                new(via, "D", via + "D", Sample(forward), Sample(reverse)),
                at,
                at,
                directions,
                _policy,
                now,
                _allowed
            );
        }
    }
}
