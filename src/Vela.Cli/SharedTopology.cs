using Vela.Core;

namespace Vela.Cli;

/// <summary>只在所属网络锁内合并双方签名的直连证据. 同一会话只出一条边, 并行链路独立.</summary>
internal sealed class SharedTopology
{
    private readonly LinkReading[] _local = new LinkReading[8];
    private int _count;
    private readonly List<LinkReading>[] _reports =
    [
        [],
        [],
        [],
        [],
        [],
        [],
        [],
        [],
    ];
    private readonly Dictionary<
        Guid,
        (string From, string To, LinkReading Forward, LinkReading Reverse)
    > _edges = [];
    private readonly HashSet<Guid> _seen = [];
    private readonly HashSet<string> _allowed = new(StringComparer.Ordinal);
    private readonly RelayPreview _planner = new();

    /// <summary>上次完成配对的实测链路, 不与本机已选方向混放.</summary>
    internal RemoteLink[]? Links { get; private set; }

    /// <summary>最近一次判定仍有证据的待测建议.</summary>
    internal RouteSuggestion[]? Suggestions { get; private set; }

    /// <summary>本次实测的本机邻居集, 只用于本轮心跳发送.</summary>
    internal ReadOnlySpan<LinkReading> Local => _local.AsSpan(0, _count);

    /// <summary>拒绝同名不同设备和同设备异名的歧义映射, 保留同名同设备的并行直连.</summary>
    private bool Unique(List<PeerLink> links, int index)
    {
        var node = _local[index].Node;
        if (node == default)
            return false;
        for (int i = 0; i < links.Count; i++)
            if (
                _local[i] != default
                && (node == _local[i].Node) != (links[index].Path.Remote == links[i].Path.Remote)
            )
                return false;
        return true;
    }

    /// <summary>按本机授权路径取两端各自的接收方向. 单端声明, 旧会话和有任意一段失效的报告均不能成边.</summary>
    /// <param name="links">当前网络活动路径.</param>
    /// <param name="policy">本地窗口策略.</param>
    /// <returns>是否有新增, 更新或撤销.</returns>
    internal bool Refresh(List<PeerLink> links, RoutePolicy policy)
    {
        _seen.Clear();
        _count = links.Count;
        bool changed = false;
        for (var i = 0; i < links.Count; i++)
        {
            _reports[i].Clear();
            _local[i] = links[i].Reading(policy, _reports[i]);
        }
        Span<bool> valid = stackalloc bool[8];
        for (int i = 0; i < _count; i++)
            valid[i] = Unique(links, i);
        for (int i = 0; i < _count; i++)
            if (Links is not null && valid[i] != _allowed.Contains(links[i].Path.Path))
                changed = true;
        _allowed.Clear();
        for (int i = 0; i < _count; i++)
            if (!valid[i])
                _local[i] = default;
            else
                _allowed.Add(links[i].Path.Path);
        for (var i = 0; i < links.Count; i++)
        {
            if (_reports[i].Count == 0 || !valid[i])
                continue;
            for (var j = i + 1; j < links.Count; j++)
            {
                if (_reports[j].Count == 0 || _local[i].Node == _local[j].Node || !valid[j])
                    continue;
                foreach (var reverse in _reports[i])
                {
                    if (reverse.Node != _local[j].Node)
                        continue;
                    foreach (var forward in _reports[j])
                    {
                        if (
                            forward.Node != _local[i].Node
                            || forward.Tcp != reverse.Tcp
                            || forward.Segment != reverse.Segment
                            || !_seen.Add(forward.Segment)
                        )
                            continue;
                        var pair = (links[i].Path.Remote, links[j].Path.Remote, forward, reverse);
                        if (_edges.GetValueOrDefault(forward.Segment) != pair)
                        {
                            _edges[forward.Segment] = pair;
                            changed = true;
                        }
                    }
                }
            }
        }
        foreach (var segment in _edges.Keys)
            if (!_seen.Contains(segment))
            {
                _edges.Remove(segment);
                changed = true;
            }
        if (changed)
            Links =
                _edges.Count == 0
                    ? null
                    : _edges
                        .Select(item =>
                        {
                            var (from, to, forward, reverse) = item.Value;
                            var path = "link-" + item.Key.ToString("N")[..24];
                            var rtt = (forward.At >= reverse.At ? forward.Rtt : reverse.Rtt) / 10d;
                            return new RemoteLink(
                                from,
                                to,
                                path,
                                forward.Candidate(path, rtt),
                                reverse.Candidate(path, rtt)
                            );
                        })
                        .ToArray();
        return changed;
    }

    /// <summary>在本轮已选方向上单独评估经一个中间节点的候选, 不改变直连选择器.</summary>
    internal void Evaluate(List<PeerLink> links, RouteDecision[] directions, RoutePolicy policy)
    {
        _planner.Begin();
        if (Links is not null)
        {
            int i = 0;
            foreach (var edge in _edges.Values)
            {
                var remote = Links[i++];
                if (edge.Forward.Tcp)
                    continue;
                _planner.Consider(
                    links[0].Path.Local,
                    remote,
                    edge.Forward.At,
                    edge.Reverse.At,
                    directions,
                    policy,
                    PeerLink.Now,
                    _allowed
                );
            }
        }
        Suggestions = _planner.Finish(policy);
    }
}
