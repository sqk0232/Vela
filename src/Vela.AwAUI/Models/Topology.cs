using Vela.Core;

namespace Vela.AwAUI.Models;

/// <summary>同一条路径上的单个方向, 空测量表示只有配置.</summary>
internal sealed record PathReading(
    string From,
    string To,
    string Name,
    Candidate? Sample,
    DirectionPreview? Direction
)
{
    /// <summary>确有挂起路径且本条路径在真实快照两向均无候选时才标识等待本机网络.</summary>
    /// <param name="status">本网络的同一轮完整快照.</param>
    /// <param name="path">已保存的唯一名称路径.</param>
    /// <returns>因本机地址不可用挂起, 尚未开启测量.</returns>
    internal static bool IsWaiting(DaemonStatus status, PeerPath path) =>
        status
            is {
                Running: true,
                NetworkConfigured: true,
                WaitingPaths: > 0,
                Preview.Synthetic: false
            }
        && !status.Preview.Directions.Any(direction =>
            direction.Candidates.Any(candidate => candidate.Path == path.Path)
        );

    /// <summary>本条保存路径在等候本机地址恢复, 与尚未收到第一份测量区分.</summary>
    internal bool WaitingForAddress { get; init; }

    /// <summary>仅当前本机路径的 TCP 备用读数, 不改变任何 UDP 样本或选路建议.</summary>
    internal double? TcpRttMs { get; init; }

    /// <summary>按完整快照中的授权顺序读取, 拒绝错位或模拟状态.</summary>
    /// <param name="status">后台同一次读取的本地状态.</param>
    /// <param name="path">本地唯一的路径名.</param>
    /// <returns>已选中且已验证的备用往返时间.</returns>
    internal static double? BackupRtt(DaemonStatus? status, string path)
    {
        if (
            status
                is not {
                    Running: true,
                    Preview.Synthetic: false,
                    Paths: { } paths,
                    Transports: { } transports
                }
            || paths.Length != transports.Length
        )
            return null;
        var index = Array.FindIndex(paths, p => p.Path == path);
        return index >= 0 && transports[index] is { Selected: "TCP", TcpState: "ready" } active
            ? active.TcpRttMs
            : null;
    }

    /// <summary>仅使用后台给出的方向建议.</summary>
    internal bool Recommended => Direction?.SelectedPath == Name;

    /// <summary>选中路径经过的实际链路, 无证据时保持为空.</summary>
    internal RouteHop[] Hops { get; init; } = [];

    /// <summary>只在显示已验证路线时映射节点名称, 不修改逐跳信息和选路标识.</summary>
    /// <param name="display">当前网络的节点显示名称.</param>
    /// <returns>完整的有向节点序列.</returns>
    internal string Route(Func<string, string> display) =>
        Hops.Length == 0
            ? $"{display(From)} → {display(To)}"
            : string.Join(" → ", Hops.Select(h => display(h.From)).Append(display(To)));

    /// <summary>按无向端点及链路名定位同一条线.</summary>
    internal (string A, string B, string Path) Key =>
        string.CompareOrdinal(From, To) < 0 ? (From, To, Name) : (To, From, Name);

    /// <summary>匹配指定链路的两个端点及路径名.</summary>
    internal bool Matches(RouteHop hop) =>
        hop.Path == Name && (hop.From == From && hop.To == To || hop.From == To && hop.To == From);

    /// <summary>远端共享链路的展示名称, 不向界面输出匿名路径标记.</summary>
    internal string? SharedLabel { get; init; }

    /// <summary>路径名仅用于显示, 原始 Name 仍用于逐跳匹配.</summary>
    internal string Label => SharedLabel ?? DeviceLabels.Path(Name);

    /// <summary>转换候选状态, 未知状态保留原值.</summary>
    /// <param name="state">后台实时判定.</param>
    /// <returns>中文状态.</returns>
    internal static string StateName(string state) =>
        state switch
        {
            "ready" => "可用",
            "tcp" => "TCP 实测",
            "failed" => "未连通",
            "stale" => "样本过期",
            "insufficient" => "样本不足",
            _ => state,
        };

    /// <summary>无指标的失败路径不展示待测或零值.</summary>
    /// <param name="value">真实测量值.</param>
    /// <param name="unit">单位.</param>
    /// <returns>数值或缺失标记.</returns>
    internal string Metric(double? value, string unit) =>
        WaitingForAddress
        || Sample is { State: "failed", Samples: 0 }
        || value is null && Sample?.State == "tcp"
            ? "—"
        : value != null ? $"{value:0.0}{unit}"
        : Sample?.State == "failed" ? "—"
        : "待测";

    /// <summary>标签明确标注测量口径, 不用往返时间推算单程. 无有效测量时区分未连通与待测.</summary>
    internal string Latency =>
        TcpRttMs is double rtt
            ? $"TCP {rtt:0.#} ms"
            : Sample switch
            {
                null when WaitingForAddress => "等待地址恢复",
                { State: "failed", Samples: 0 } => "未连通",
                { State: "tcp", RttMs: double tcp } => $"TCP RTT {tcp:0.#} ms",
                { DelayMs: double ms } => $"单向 {ms:0.#} ms",
                { RttMs: double ms } => $"RTT {ms:0.#} ms",
                { RelativeDelayMs: double ms } => $"相对 {ms:0.#} ms",
                { State: "failed" } => "未连通",
                _ => "待测",
            };
}

/// <summary>图表共享的快照. 反向观测属于同一条线, 不构造未上报的中继或节点关系.</summary>
internal sealed record Topology(
    string? Local,
    string[] Nodes,
    PathReading[] Rows,
    PathReading[] Links
)
{
    /// <summary>仅展示可由本快照两段测量支持的建议, 不参与已选路线解析.</summary>
    internal RouteSuggestion[] Suggestions { get; init; } = [];

    /// <summary>匹配选中方向与图中的一条线. 无逐跳报告时仅突出端到端观测, 不产生箭头.</summary>
    /// <param name="route">某一方向的选中路径.</param>
    /// <param name="link">按无向端点和路径名去重后的线.</param>
    /// <returns>当前方向的读数及可验证的箭头, 缺少分段测量时显示待测.</returns>
    internal (PathReading? Reading, RouteHop? Hop) Resolve(PathReading? route, PathReading link)
    {
        if (route == null)
            return default;
        if (route.Hops.Length == 0)
            return route.Key == link.Key ? (route, null) : default;
        var hop = route.Hops.FirstOrDefault(link.Matches);
        if (hop == null)
            return default;
        var reading = Rows.FirstOrDefault(r =>
            r.From == hop.From
            && r.To == hop.To
            && r.Name == hop.Path
            && (r.Hops.Length == 0 || r.Hops.Length == 1 && r.Hops[0].Path == hop.Path)
        );
        return (reading ?? new PathReading(hop.From, hop.To, hop.Path, null, null), hop);
    }

    /// <summary>逐跳证据必须贯通且无环, 不能只采信其中一段.</summary>
    private static RouteHop[] VerifiedHops(DirectionPreview direction, string from, string to)
    {
        if (direction.SelectedHops is not { Length: > 0 } hops || direction.SelectedPath is null)
            return [];
        var visited = new HashSet<string> { from };
        foreach (var hop in hops)
        {
            if (
                hop == null
                || hop.From != from
                || string.IsNullOrWhiteSpace(hop.To)
                || string.IsNullOrWhiteSpace(hop.Path)
                || !visited.Add(hop.To)
            )
                return [];
            from = hop.To;
        }
        return from == to ? hops : [];
    }

    /// <summary>用户主动进入的本地示例, 不参与连接状态、事件记录或配置提交.</summary>
    internal static Topology Example()
    {
        static Candidate Reading(string name, double rtt, double jitter = .4) =>
            new(name, null, jitter, 0, 100, jitter + 1, "ready", rtt, 1.1);
        var preview = new Preview(
            1,
            "example",
            DateTimeOffset.UnixEpoch,
            [
                new(
                    "A->C",
                    "direct-03",
                    "单跳",
                    [Reading("direct-03", 18.2)],
                    [new("A", "C", "direct-03")]
                ),
                new(
                    "C->A",
                    "return-02",
                    "经 B 返回",
                    [Reading("return-02", 25.7, .7)],
                    [new("C", "B", "metro-04"), new("B", "A", "fiber-01")]
                ),
                new(
                    "A->B",
                    "fiber-01",
                    "优先低抖动",
                    [Reading("fiber-01", 12.6), Reading("wan-02", 28.4, 1.1)],
                    [new("A", "B", "fiber-01")]
                ),
                new(
                    "C->B",
                    "metro-04",
                    "单跳",
                    [Reading("metro-04", 9.8)],
                    [new("C", "B", "metro-04")]
                ),
                new(
                    "B->A",
                    "fiber-01",
                    "单跳",
                    [Reading("fiber-01", 13.1)],
                    [new("B", "A", "fiber-01")]
                ),
            ],
            true
        );
        return From(new DaemonStatus(false, Preview: preview));
    }

    /// <summary>仅接收本网络已知对端间的实测报告. 后台负责时效和认证, 每帧重新投影, 不缓存旧边.</summary>
    /// <param name="status">本机当前快照.</param>
    /// <param name="rows">已有方向读数, 追加共享双向读数.</param>
    private static void AddRemoteLinks(DaemonStatus? status, List<PathReading> rows)
    {
        if (
            status
            is not {
                Running: true,
                NetworkConfigured: true,
                DiscoveryEnabled: true,
                Paths: { Length: > 0 } paths,
                Preview: { Synthetic: false, Phase: "live", RemoteLinks: { Length: > 0 } reports }
            }
        )
            return;

        var peers = paths.Select(p => p.Remote).ToHashSet();
        peers.Remove(paths[0].Local);
        static bool Valid(Candidate? sample, string path) =>
            sample
                is {
                    State: "ready" or "tcp",
                    Samples: > 0,
                    RttMs: >= 0 and < double.PositiveInfinity
                }
            && (
                sample.State != "tcp"
                || sample is { Samples: 1, JitterMs: null, LossPercent: null, Score: null }
            )
            && sample.Path == path;
        var groups = reports
            .Where(link =>
                link != null
                && link.From != link.To
                && peers.Contains(link.From)
                && peers.Contains(link.To)
                && !string.IsNullOrWhiteSpace(link.Path)
                && Valid(link.Forward, link.Path)
                && Valid(link.Reverse, link.Path)
                && link.Forward.State == link.Reverse.State
            )
            .GroupBy(link =>
                string.CompareOrdinal(link.From, link.To) < 0
                    ? (link.From, link.To)
                    : (link.To, link.From)
            );
        foreach (var group in groups)
        {
            var links = group
                .DistinctBy(link => link.Path)
                .OrderBy(link => link.Path, StringComparer.Ordinal)
                .ToArray();
            foreach (var (i, link) in links.Index())
            {
                var label = links.Length == 1 ? "共享直连" : $"共享直连 {i + 1}";
                rows.Add(
                    new(link.From, link.To, link.Path, link.Forward, null) { SharedLabel = label }
                );
                rows.Add(
                    new(link.To, link.From, link.Path, link.Reverse, null) { SharedLabel = label }
                );
            }
        }
    }

    /// <summary>核对建议的方向、连续性和每段对应的本机或共享读数, 不推断中继已生效.</summary>
    /// <param name="suggestion">后台提供的两跳估算.</param>
    /// <param name="local">本机节点.</param>
    /// <param name="rows">当前快照中的方向读数.</param>
    /// <returns>建议仅在两段对应方向的测量均有效时可展示.</returns>
    private static bool Supported(RouteSuggestion suggestion, string? local, List<PathReading> rows)
    {
        if (
            suggestion?.Hops is not [{ } first, { } last]
            || first.From != suggestion.From
            || last.To != suggestion.To
            || first.To != last.From
            || first.From == last.To
            || (first.From != local && last.To != local)
        )
            return false;

        bool Measured(RouteHop hop) =>
            rows.Any(row =>
                row.From == hop.From
                && row.To == hop.To
                && row.Name == hop.Path
                && row.Sample?.State == "ready"
                && (row.SharedLabel != null) == (hop.From != local && hop.To != local)
            );
        return first.To != local && Measured(first) && Measured(last);
    }

    /// <summary>将当前网络的配置与本机、共享方向测量合并, 仅以配置或已知模拟场景确定本机.</summary>
    /// <param name="status">经过网络编号及代次校验的后台快照.</param>
    /// <returns>稳定排序的节点、方向及去重后的链路.</returns>
    internal static Topology From(DaemonStatus? status)
    {
        var rows = new List<PathReading>();
        var paths = status?.Paths ?? [];
        var local = paths.FirstOrDefault()?.Local;
        foreach (var direction in status?.Preview?.Directions ?? [])
        {
            var pair = direction.Direction.Split("->", StringSplitOptions.TrimEntries);
            if (pair.Length != 2 || pair.Any(string.IsNullOrEmpty) || pair[0] == pair[1])
                continue;
            foreach (var sample in direction.Candidates)
                rows.Add(
                    new(pair[0], pair[1], sample.Path, sample, direction)
                    {
                        TcpRttMs = PathReading.BackupRtt(status, sample.Path),
                        Hops =
                            sample.Path == direction.SelectedPath
                                ? VerifiedHops(direction, pair[0], pair[1])
                                : [],
                    }
                );
        }
        if (local is null && status?.Preview?.Synthetic == true)
            local = rows.FirstOrDefault()?.From;

        foreach (var path in paths)
            if (!rows.Any(r => r.From == path.Local && r.To == path.Remote && r.Name == path.Path))
                rows.Add(
                    new(path.Local, path.Remote, path.Path, null, null)
                    {
                        WaitingForAddress = PathReading.IsWaiting(status!, path),
                    }
                );

        AddRemoteLinks(status, rows);

        // 多跳只投影实际经过的各段, 不能把整程时延标成某一跳的时延.
        var links = rows.Where(r =>
                r.Hops.Length == 0 || r.Hops.Length == 1 && r.Hops[0].Path == r.Name
            )
            .OrderBy(r => r.Sample is null)
            .ThenBy(r => r.From != local)
            .DistinctBy(r => r.Key)
            .ToList();
        foreach (var hop in rows.SelectMany(r => r.Hops))
            if (!links.Any(r => r.Matches(hop)))
                links.Add(new(hop.From, hop.To, hop.Path, null, null));

        var nodes = links
            .SelectMany(r => new[] { r.From, r.To })
            .Distinct()
            .OrderBy(n => n != local)
            .ThenBy(n => n, StringComparer.Ordinal)
            .ToArray();
        return new(local, nodes, rows.ToArray(), links.ToArray())
        {
            Suggestions = (status?.Preview?.RouteSuggestions ?? [])
                .Where(s => Supported(s, local, rows))
                .DistinctBy(s => (s.From, s.To))
                .ToArray(),
        };
    }
}
