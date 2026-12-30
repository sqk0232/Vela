namespace Vela.Core;

/// <summary>分段测量推算的待验证候选, 不表示已选或实测了整条路径.</summary>
/// <param name="From">发送节点.</param>
/// <param name="To">接收节点.</param>
/// <param name="Hops">按传输方向依次排列的两条直连链路.</param>
/// <param name="EstimatedLossPercent">按两段独立丢包估计的合计丢包百分数.</param>
/// <param name="EstimatedJitterMs">两段抖动之和, 单位毫秒.</param>
public sealed record RouteSuggestion(
    string From,
    string To,
    RouteHop[] Hops,
    double EstimatedLossPercent,
    double EstimatedJitterMs
);
