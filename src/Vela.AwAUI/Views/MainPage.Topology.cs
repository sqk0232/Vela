using AwAUI;
using AwAUI.Svg;
using AwAUI.UI;
using Vela.AwAUI.Models;
using Vela.Core;

namespace Vela.AwAUI.Views;

internal sealed partial class MainPage
{
    /// <summary>模拟示例保留合成节点, 实际网络按本机显示设置映射.</summary>
    /// <param name="node">快照节点标识.</param>
    /// <returns>展示给用户的完整名称.</returns>
    private string NodeName(string node) =>
        _example is null ? model.DisplayNode(node, hideAddress: true) : node;

    /// <summary>图表共享同一快照, 将本机选路与设备间的共享读数、待验证建议分开展示.</summary>
    /// <param name="content">概览内容区.</param>
    /// <param name="width">可用宽度.</param>
    /// <param name="height">可用高度.</param>
    /// <param name="compact">是否启用紧凑布局.</param>
    private void Overview(Div content, int width, int height, bool compact)
    {
        if (_example == null && model.NoNetworks)
        {
            EmptyNetworks(content);
            return;
        }
        if (_example == null && model.ReadingNetwork)
            return;
        if (
            _example == null
            && model.Status is { NetworkConfigured: false }
            && model.Status.Preview?.Synthetic != true
        )
        {
            content.Children.Add(
                new TextBlock(model.Networks == null ? "等待网络状态" : "请选择已配置的网络。")
                {
                    Class = "muted",
                }
            );
            return;
        }
        var map = _example ?? Topology.From(model.Status);
        var toolbar = new Div
        {
            Class = "toolbar",
            Children =
            {
                new TextBlock(_example == null ? "节点拓扑" : "模拟拓扑")
                {
                    Class = "section-title",
                },
                new TextBlock($"{map.Nodes.Length} 个节点    /    {map.Links.Length} 条链路")
                {
                    Class = "hint",
                },
            },
        };
        if (_example is null && model.Status?.NetworkConfigured == true)
            toolbar.Children.Add(
                new TextBlock($"本机 · {NodeName(map.Local ?? "local")}")
                {
                    Id = "machine-caption",
                    Class = "accent machine-tag",
                }
            );
        content.Children.Add(toolbar);
        var toggle = new Div { Class = "toggle" };
        foreach (bool table in new[] { false, true })
            toggle.Children.Add(
                new Button(table ? "表格" : "图形")
                {
                    Class = table == _table ? "switch checked" : "switch",
                    Id = table ? "table" : "graph",
                    OnClick = _ =>
                    {
                        _hover = null;
                        _table = table;
                        Invalidate();
                    },
                }
            );
        toolbar.Children.Add(toggle);
        var alerts = map.Rows.Count(r => r.Sample is { State: not ("ready" or "tcp") });
        var backups = map.Links.Count(link => link.TcpRttMs.HasValue);
        if (backups > 0)
            content.Children.Add(
                new TextBlock(
                    $"{backups} 条链路使用 TCP 备用，UDP 双向尚未稳定。选路、抖动和丢包仅统计 UDP。"
                )
                {
                    Class = "offline",
                }
            );
        if (alerts > 0)
            content.Children.Add(
                new TextBlock($"注意: {alerts} 条 UDP 方向候选路径不可用或数据不足")
                {
                    Class = "offline",
                }
            );
        if (map.Links.Length == 0)
        {
            content.Children.Add(
                new Div
                {
                    Class = "empty",
                    Children =
                    {
                        new TextBlock(model.Status == null ? "后台未连接" : "还没有设备路径")
                        {
                            Class = "section-title",
                        },
                        new TextBlock(
                            model.Status == null
                                ? "连接后会自动显示当前网络的选路预览。"
                                : "在网络管理中加入网络并添加设备路径, 即可查看选路预览。"
                        )
                        {
                            Class = "muted",
                        },
                        new Button("网络管理")
                        {
                            Class = "primary",
                            Id = "manage",
                            OnClick = _ =>
                            {
                                _section = 1;
                                Invalidate();
                            },
                        },
                    },
                }
            );
            return;
        }
        if (_table)
            Table(content, map);
        else
        {
            var target = _hover ?? _pinned;
            if (target != null && !map.Nodes.Contains(target))
                _hover = _pinned = target = null;
            // 为共享链路的两向详情预留空间, 不随悬浮目标改变画布尺寸.
            var graphHeight = height - (compact ? 225 : 260) - (alerts > 0 ? 22 : 0);
            var graph = Diagram(
                map,
                width - 2,
                map.Links.Any(r => r.SharedLabel != null)
                    ? Math.Max(238, graphHeight - 52)
                    : Math.Max(260, graphHeight),
                target,
                compact
            );
            content.Children.Add(graph);
            var outgoing = map.Rows.Where(r => r.From == map.Local || map.Local == null).ToArray();
            var selected =
                target
                ?? outgoing.FirstOrDefault(r => r.Recommended)?.To
                ?? outgoing.FirstOrDefault()?.To;
            var detail = new Div { Class = "detail", Id = "detail" };
            content.Children.Add(detail);
            var heading = new Div
            {
                Class = "detail-heading",
                Children =
                {
                    new TextBlock(
                        selected == null
                            ? "选路预览"
                            : $"{NodeName(map.Local ?? "节点")} → {NodeName(selected)}"
                    )
                    {
                        Class = "section-title",
                    },
                    new TextBlock(
                        target == null ? "选路预览"
                        : _pinned == target ? "已锁定"
                        : "悬停预览"
                    )
                    {
                        Class = "accent",
                    },
                    new TextBlock(
                        _pinned != null ? "再次点击节点取消锁定" : "悬停查看链路，点击锁定"
                    )
                    {
                        Class = "hint end",
                    },
                },
            };
            detail.Children.Add(heading);
            var rows = map
                .Rows.Where(r =>
                    r.From == map.Local && r.To == selected
                    || r.From == selected && r.To == map.Local
                )
                .OrderByDescending(r => r.Recommended)
                .ThenBy(r => r.From != map.Local)
                .ToArray();
            if (rows.Length == 0)
                detail.Children.Add(
                    new TextBlock("暂无本机到此节点的已知链路") { Class = "muted" }
                );
            foreach (var row in rows)
            {
                bool back = row.From != map.Local;
                var accent =
                    back ? "back"
                    : row.Recommended ? "accent"
                    : "hint";
                detail.Children.Add(
                    new Div
                    {
                        Class = compact ? "reading narrow" : "reading",
                        Children =
                        {
                            new TextBlock((back ? "回程  " : "去程  ") + row.Route(NodeName))
                            {
                                Class = accent,
                            },
                            new TextBlock(row.Label) { Class = "path-name" },
                            new TextBlock(row.Latency) { Class = back ? "delay back" : "delay" },
                            new TextBlock(
                                (row.TcpRttMs.HasValue ? "UDP 抖动 " : "抖动 ")
                                    + row.Metric(row.Sample?.JitterMs, " ms")
                            )
                            {
                                Class = "hint",
                            },
                            new TextBlock(
                                (row.TcpRttMs.HasValue ? "UDP 丢包 " : "丢包 ")
                                    + row.Metric(row.Sample?.LossPercent, "%")
                            )
                            {
                                Class = "hint",
                            },
                            new TextBlock(StatusLabel(row)) { Class = accent + " end" },
                        },
                    }
                );
            }
            foreach (var suggestion in map.Suggestions)
                if (suggestion.From == selected || suggestion.To == selected)
                    detail.Children.Add(Suggestion(suggestion));
            foreach (
                var row in map.Rows.Where(r =>
                    r.SharedLabel != null && (r.From == selected || r.To == selected)
                )
            )
                detail.Children.Add(
                    new TextBlock(
                        $"{row.Label}  {row.Route(NodeName)}    {row.Latency}    抖动 {row.Metric(row.Sample?.JitterMs, " ms")}    丢包 {row.Metric(row.Sample?.LossPercent, "%")}"
                    )
                    {
                        Class = "hint",
                    }
                );
            if (rows.Any(r => r.Hops.Length == 0))
                detail.Children.Add(
                    new TextBlock("仅有端到端观测的路径未报告途经节点。") { Class = "muted" }
                );
        }
        content.Children.Add(
            new TextBlock(
                _example != null || model.Status?.Preview?.Synthetic == true
                    ? "模拟预览使用合成数据，不代表真实网络质量。选路建议不会修改系统路由。"
                    : "选路预览仅显示已知链路，建议不会修改系统路由。"
            )
            {
                Class = "foot",
            }
        );
    }

    /// <summary>只输出估算指标和建议方向, 不宣称已中继或整程已测.</summary>
    /// <param name="route">已核实两段测量的后台建议.</param>
    /// <returns>图表共用的建议说明.</returns>
    private TextBlock Suggestion(RouteSuggestion route) =>
        new(
            $"建议 · 待验证    {NodeName(route.From)} → {NodeName(route.Hops[0].To)} → {NodeName(route.To)}    预计丢包 {route.EstimatedLossPercent:0.##}%    预计抖动 {route.EstimatedJitterMs:0.##} ms"
        )
        {
            Class = "offline",
        };

    /// <summary>展示后端状态和方向推荐.</summary>
    /// <param name="row">当前方向的实际读数或挂起状态.</param>
    /// <returns>概览和表格共用的状态说明.</returns>
    private static string StatusLabel(PathReading row) =>
        row.TcpRttMs.HasValue ? "TCP 备用"
        : row.Sample is { } sample
            ? (row.Recommended ? "推荐 · " : "") + PathReading.StateName(sample.State)
        : row.WaitingForAddress ? "等待本机地址恢复"
        : "待测";

    /// <summary>每个方向列出本机或共享测量, 不合并反向数据, 共享报告不作为本机推荐.</summary>
    /// <param name="content">当前表格的滚动区域.</param>
    /// <param name="map">当前网络的已验证拓扑.</param>
    private void Table(Div content, Topology map)
    {
        var table = new Div { Class = "data" };
        content.Children.Add(table);
        Div Line(bool header, params string[] cells)
        {
            var row = new Div { Class = header ? "line headings" : "line" };
            foreach (var (index, cell) in cells.Index())
            {
                if (index == 0 && !header)
                {
                    var values = cell.Split('\n');
                    row.Children.Add(
                        new Div
                        {
                            Class = "col wide",
                            Children =
                            {
                                new TextBlock(values[0]),
                                new TextBlock(values[1]) { Class = "sub" },
                            },
                        }
                    );
                    continue;
                }
                row.Children.Add(
                    new TextBlock(cell)
                    {
                        Class =
                            index == 0 ? "col wide"
                            : index == 6 && cell.StartsWith("推荐") ? "col accent"
                            : "col",
                    }
                );
            }
            return row;
        }
        table.Children.Add(
            Line(
                true,
                "方向 / 路径",
                "单向",
                map.Rows.Any(row => row.Sample?.State == "tcp") ? "RTT"
                    : map.Links.Any(row => row.TcpRttMs.HasValue) ? "UDP RTT"
                    : "RTT",
                "相对额外延迟",
                "抖动",
                "丢包",
                "状态"
            )
        );
        foreach (var group in map.Rows.GroupBy(r => (r.From, r.To)))
        {
            var direction = group.FirstOrDefault(r => r.Direction != null)?.Direction;
            var path = group.FirstOrDefault(r => r.Recommended);
            bool remote = group.First().SharedLabel != null;
            var route =
                path?.Hops.Length > 0
                    ? path.Route(NodeName)
                    : $"{NodeName(group.Key.From)} → {NodeName(group.Key.To)}  ·  途经节点未上报";
            table.Children.Add(
                new TextBlock(
                    remote
                        ? $"{NodeName(group.Key.From)} → {NodeName(group.Key.To)}     ·     设备共享测量"
                        : $"{route}     ·     {(group.Any(r => r.TcpRttMs.HasValue) ? "UDP " : "")}建议  {DeviceLabels.Path(direction?.SelectedPath ?? "无可用路径")}      {DeviceLabels.Reason(direction)}"
                )
                {
                    Class = "pair",
                }
            );
            foreach (var suggestion in map.Suggestions)
                if (suggestion.From == group.Key.From && suggestion.To == group.Key.To)
                    table.Children.Add(Suggestion(suggestion));
            foreach (var row in group)
            {
                var c = row.Sample;
                table.Children.Add(
                    Line(
                        false,
                        remote && c?.State == "tcp" ? $"{row.Label}\nTCP 实测"
                            : remote ? $"{row.Label}\n样本 {c?.Samples}"
                            : row.TcpRttMs is double rtt ? $"{row.Label}\nTCP 备用 RTT {rtt:0.#} ms"
                            : $"{row.Label}\n样本 {c?.Samples.ToString() ?? (row.WaitingForAddress ? "—" : "待测")}   评分 {row.Metric(c?.Score, "")}",
                        c is { DelayMs: null } ? "—" : row.Metric(c?.DelayMs, "ms"),
                        row.Metric(c?.RttMs, "ms"),
                        remote && c?.RelativeDelayMs == null
                            ? "—"
                            : row.Metric(c?.RelativeDelayMs, "ms"),
                        row.Metric(c?.JitterMs, "ms"),
                        row.Metric(c?.LossPercent, "%"),
                        StatusLabel(row)
                    )
                );
            }
        }
    }

    /// <summary>用同一布局绘制直测和共享链路, 平行线沿法线分开. 只有选中的本机路线可加粗或绘制箭头.</summary>
    /// <param name="map">当前拓扑.</param>
    /// <param name="width">图形宽度.</param>
    /// <param name="height">图形高度.</param>
    /// <param name="target">当前选中节点的原始标识.</param>
    /// <param name="compact">是否采用紧凑布局.</param>
    /// <returns>带有可交互节点的拓扑图.</returns>
    private Div Diagram(Topology map, int width, int height, string? target, bool compact)
    {
        var panel = new Div
        {
            Class = "diagram",
            Style = $"height:{height + 2}px",
            Id = "diagram",
        };
        var n = map.Nodes.Length;
        int radius =
            n > 6 ? 20
            : compact ? 24
            : 30;
        var points = new Dictionary<string, Point>();
        for (int i = 0; i < n; i++)
        {
            var angle = 2 * Math.PI * i / n;
            var x = n == 2 ? (i == 0 ? .21 : .79) : .5 - Math.Sin(angle) * (n == 3 ? .34 : .37);
            var y =
                n == 2 ? .5
                : n == 3 ? (i == 0 ? .20 : .81)
                : .5 - Math.Cos(angle) * .33;
            points[map.Nodes[i]] = new Point(
                (int)Math.Round(width * x),
                (int)Math.Round(height * y)
            );
        }
        var svg = new System.Text.StringBuilder(
            $"""<svg xmlns="http://www.w3.org/2000/svg" width="{width}" height="{height}" viewBox="0 0 {width} {height}">"""
        );
        var labels = new List<Div>();
        Rect Caption(Point p) =>
            new(
                Math.Clamp(p.X - 72, 0, width - 144),
                Math.Clamp(
                    p.Y <= height / 2 ? p.Y - radius - 23 : p.Y + radius + 2,
                    0,
                    height - 20
                ),
                144,
                20
            );
        var taken = points
            .Values.Select(v => new Rect(
                v.X - radius - 5,
                v.Y - radius - 5,
                2 * radius + 10,
                2 * radius + 10
            ))
            .Concat(points.Values.Select(Caption))
            .ToList();
        var forward = map.Rows.FirstOrDefault(r =>
            r.From == map.Local && r.To == target && r.Recommended
        );
        var reverse = map.Rows.FirstOrDefault(r =>
            r.To == map.Local && r.From == target && r.Recommended
        );
        bool Featured(PathReading r) =>
            map.Resolve(forward, r).Reading != null || map.Resolve(reverse, r).Reading != null;
        foreach (
            var group in map
                .Links.GroupBy(r => (From: r.Key.A, To: r.Key.B))
                .OrderByDescending(g => g.Any(Featured))
        )
        {
            var a = points[group.Key.From];
            var b = points[group.Key.To];
            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var length = Math.Sqrt(dx * dx + dy * dy);
            foreach (var (i, row) in group.Index().OrderByDescending(pair => Featured(pair.Item)))
            {
                var offset =
                    (i - (group.Count() - 1) * .5)
                    * Math.Min(22, 1.6 * radius / Math.Max(1, group.Count() - 1));
                var ox = -dy * offset / length;
                var oy = dx * offset / length;
                var (sent, outward) = map.Resolve(forward, row);
                var (received, inward) = map.Resolve(reverse, row);
                bool selected =
                    target != null
                    && (
                        row.From == map.Local && row.To == target
                        || row.From == target && row.To == map.Local
                    );
                bool focus = sent != null || received != null || selected;
                var reading = sent ?? received ?? row;
                var hue =
                    sent != null ? "#52f6d1"
                    : received != null ? "#ffb15f"
                    : selected ? "#76bfff"
                    : target != null ? "#446580"
                    : row.Recommended || row.SharedLabel != null ? "#37c8b6"
                    : "#5980a2";
                var stroke = sent != null || received != null ? 4 : 2;
                bool shared = sent != null && received != null;
                void Draw(string color, RouteHop? hop, double shift)
                {
                    double x = a.X + ox - shift * dy / length,
                        y = a.Y + oy + shift * dx / length;
                    svg.Append(
                        FormattableString.Invariant(
                            $"""<path d="M{x:0.#} {y:0.#} l{dx:0.#} {dy:0.#}" stroke="{color}" stroke-width="{stroke}" fill="none"/>"""
                        )
                    );
                    if (hop == null)
                        return;
                    // 箭头靠近接收端. 不在只有端到端读数的线上补画逐跳方向.
                    var sign = hop.From == group.Key.From ? 1 : -1;
                    var ux = sign * dx / length;
                    var uy = sign * dy / length;
                    double tx = x + (sign > 0 ? dx : 0) - ux * (radius + 7),
                        ty = y + (sign > 0 ? dy : 0) - uy * (radius + 7);
                    svg.Append(
                        FormattableString.Invariant(
                            $"""<path fill="{color}" d="M{tx:0.#} {ty:0.#} l{-ux * 16 - uy * 8:0.#} {-uy * 16 + ux * 8:0.#} l{uy * 16:0.#} {-ux * 16:0.#} Z"/>"""
                        )
                    );
                }
                Draw(hue, sent != null ? outward : inward, shared ? 4 : 0);
                if (shared)
                    Draw("#ffb15f", inward, -4);
                if (!_showLabels && !focus)
                    continue;
                var labelWidth =
                    focus ? (compact ? 100 : 120)
                    : compact ? 96
                    : 110;
                int labelHeight = focus ? 46 : 26;
                Rect? position = null;
                var positions =
                    group.Count() > 1 && focus
                        ? new[] { .35, .65, .5, .27, .73, .43, .57, .18, .82 }
                        : new[] { .50, .36, .64, .27, .73, .43, .57, .18, .82 };
                foreach (var t in positions)
                {
                    var location = new Rect(
                        (int)Math.Round(a.X + dx * t + ox - labelWidth / 2),
                        (int)Math.Round(a.Y + dy * t + oy - labelHeight / 2),
                        labelWidth,
                        labelHeight
                    );
                    if (
                        !taken.Any(p =>
                            p.X < location.X + labelWidth + 2
                            && p.X + p.Width > location.X - 2
                            && p.Y < location.Y + labelHeight + 3
                            && p.Y + p.Height > location.Y - 3
                        )
                    )
                    {
                        position = location;
                        break;
                    }
                }
                // 密集区域不覆盖节点和已有读数. 完整数据始终保留在详情和表格中.
                if (position is not { } rect)
                    continue;
                taken.Add(rect);
                var tag = new Div
                {
                    Class = focus
                        ? received != null && sent == null
                            ? "tag inbound"
                            : sent != null
                                ? "tag focus"
                                : "tag alternate"
                        : "tag",
                    Style =
                        $"left:{rect.X}px;top:{rect.Y}px;width:{labelWidth}px;height:{labelHeight}px",
                };
                if (focus)
                    tag.Children.Add(new TextBlock(row.Label) { Class = "tag-name" });
                tag.Children.Add(new TextBlock(reading.Latency));
                labels.Add(tag);
            }
        }
        svg.Append("</svg>");
        panel.Children.Add(
            new Svg(SvgDocument.Parse(svg.ToString()))
            {
                Width = width,
                Height = height,
                Style = "position:absolute;top:0;left:0",
            }
        );
        foreach (var label in labels)
            panel.Children.Add(label);
        foreach (var (i, name) in map.Nodes.Index())
        {
            var p = points[name];
            bool local = name == map.Local;
            var display = NodeName(name);
            panel.Children.Add(
                new Button(System.Globalization.StringInfo.GetNextTextElement(display))
                {
                    Id = $"node-{i}",
                    Key = name,
                    AriaLabel = display,
                    Class =
                        "node"
                        + (
                            local ? " local"
                            : name == target ? " target"
                            : ""
                        ),
                    Style =
                        $"left:{p.X - radius}px;top:{p.Y - radius}px;width:{radius * 2}px;height:{radius * 2}px;font-size:21px",
                    OnPointerEnter = _ =>
                    {
                        if (!local)
                        {
                            _hover = name;
                            Invalidate();
                        }
                    },
                    OnPointerLeave = _ =>
                    {
                        if (_hover == name)
                        {
                            _hover = null;
                            Invalidate();
                        }
                    },
                    OnClick = _ =>
                    {
                        _pinned = local || _pinned == name ? null : name;
                        Invalidate();
                    },
                }
            );
            var caption = Caption(p);
            panel.Children.Add(
                new TextBlock(local && display != "本机" ? $"本机 {display}" : display)
                {
                    Id = $"node-label-{i}",
                    Class = "node-label",
                    Style = $"left:{caption.X}px;top:{caption.Y}px",
                }
            );
        }
        return panel;
    }
}
