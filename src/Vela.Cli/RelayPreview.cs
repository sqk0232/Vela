using Vela.Core;

namespace Vela.Cli;

/// <summary>独立评估两跳候选. 不比较不同路径的相对时钟基线, 不推算端到端延时, 不写入已选路径.</summary>
internal sealed class RelayPreview
{
    /// <summary>候选的三个独立证据窗口, 只有全部推进才计一次确认.</summary>
    private readonly record struct Evidence(
        long DirectAt,
        long LocalAt,
        long RemoteAt,
        double Cost,
        RouteSuggestion Suggestion
    );

    /// <summary>基准直达路径或任一跳变化均需重新确认, 同一方向不同中继独立累计.</summary>
    private readonly record struct RouteKey(
        string Direction,
        string Direct,
        string Via,
        string Local,
        string Remote
    );

    private readonly Dictionary<RouteKey, Evidence> _qualified = [];
    private readonly Dictionary<RouteKey, (Evidence Last, int Count)> _wins = [];
    private readonly Dictionary<string, Evidence> _best = [];

    /// <summary>新一轮方向比较不继承上轮候选.</summary>
    internal void Begin()
    {
        _qualified.Clear();
        _best.Clear();
    }

    /// <summary>从本地已选且仍然就绪的直连中取得独立方向的实测窗口.</summary>
    private static RouteObservation? Selected(
        RouteDecision[] directions,
        string direction,
        long now,
        int maxAge,
        HashSet<string> allowed
    )
    {
        foreach (var route in directions)
            if (route.Direction == direction && route.SelectedPath is not null)
                foreach (var sample in route.Candidates)
                    if (
                        sample.Path == route.SelectedPath
                        && allowed.Contains(sample.Path)
                        && sample.Score.HasValue
                        && (ProbeSession.Instant(now) - sample.ObservedAtUtc).TotalSeconds < maxAge
                    )
                        return sample;
        return null;
    }

    /// <summary>同一远端边的两个方向可用于不同目标的去程或回程. 每个候选只经过一个不同的中间节点.</summary>
    /// <param name="self">本机节点名.</param>
    /// <param name="link">双方签名匹配的远端边.</param>
    /// <param name="forwardAt">正向读数的本地单调时刻.</param>
    /// <param name="reverseAt">反向读数的本地单调时刻.</param>
    /// <param name="directions">本机当前已选方向.</param>
    /// <param name="policy">确认次数和优势分差.</param>
    /// <param name="now">本轮单调时刻.</param>
    /// <param name="allowed">本轮仍可共享且身份唯一的本地路径名.</param>
    internal void Consider(
        string self,
        RemoteLink link,
        long forwardAt,
        long reverseAt,
        RouteDecision[] directions,
        RoutePolicy policy,
        long now,
        HashSet<string> allowed
    )
    {
        if (self == link.From || self == link.To || link.From == link.To)
            return;
        Check(link.From, link.To, true, link.Forward, forwardAt);
        Check(link.To, link.From, false, link.Forward, forwardAt);
        Check(link.To, link.From, true, link.Reverse, reverseAt);
        Check(link.From, link.To, false, link.Reverse, reverseAt);

        void Check(string via, string target, bool outgoing, Candidate remote, long remoteAt)
        {
            var from = outgoing ? self : target;
            var to = outgoing ? target : self;
            var direction = $"{from}->{to}";
            var direct = Selected(directions, direction, now, policy.MaxAgeSeconds, allowed);
            var local = Selected(
                directions,
                outgoing ? $"{self}->{via}" : $"{via}->{self}",
                now,
                policy.MaxAgeSeconds,
                allowed
            );
            if (
                direct is not { } current
                || local is not { } first
                || remote.JitterMs is not double jitter
                || remote.LossPercent is not double loss
            )
                return;
            var estimatedLoss = first.Loss + (1 - first.Loss / 100) * loss;
            var estimatedJitter = first.JitterMs + jitter;
            var cost = RouteSelector.QualityCost(estimatedJitter, estimatedLoss);
            var baseline = RouteSelector.QualityCost(current.JitterMs, current.Loss);
            if (cost >= baseline || baseline - cost < policy.SwitchMargin)
                return;
            RouteHop[] hops =
            [
                new(from, via, outgoing ? first.Path : link.Path),
                new(via, to, outgoing ? link.Path : first.Path),
            ];
            _qualified[new(direction, current.Path, via, first.Path, link.Path)] = new(
                current.ObservedAtUtc.Ticks,
                first.ObservedAtUtc.Ticks,
                remoteAt,
                cost,
                new(from, to, hops, estimatedLoss, estimatedJitter)
            );
        }
    }

    /// <summary>丢失证据或更换组合即重新计数. 共享刷新和重复读取不能代替本机的新窗口.</summary>
    /// <returns>满足连续优势阈值的建议, 仍须实际端到端验证.</returns>
    internal RouteSuggestion[]? Finish(RoutePolicy policy)
    {
        foreach (var key in _wins.Keys)
            if (!_qualified.ContainsKey(key))
                _wins.Remove(key);
        foreach (var (key, current) in _qualified)
        {
            var (last, count) = _wins.GetValueOrDefault(key);
            if (
                count == 0
                || current.RemoteAt - last.RemoteAt > LinkSharing.Lifetime(policy.MaxAgeSeconds)
            )
            {
                count = 1;
                _wins[key] = (current, count);
            }
            else if (
                current.DirectAt > last.DirectAt
                && current.LocalAt > last.LocalAt
                && current.RemoteAt > last.RemoteAt
            )
            {
                count = Math.Min(policy.Confirmations, count + 1);
                _wins[key] = (current, count);
            }
            if (
                count >= policy.Confirmations
                && (!_best.TryGetValue(key.Direction, out var prior) || current.Cost < prior.Cost)
            )
                _best[key.Direction] = current;
        }
        return _best.Count == 0 ? null : _best.Values.Select(entry => entry.Suggestion).ToArray();
    }
}
