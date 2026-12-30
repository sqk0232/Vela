using System.Text.Json.Serialization;

namespace Vela.Core;

/// <summary>单方向选路结果, 不修改系统路由.</summary>
/// <param name="Direction">方向标识.</param>
/// <param name="SelectedPath">建议路径, 无可用路径时为空.</param>
/// <param name="Reason">建议依据.</param>
/// <param name="Candidates">全部候选与排除原因.</param>
/// <param name="SelectedHops">选中路径按传输顺序报告的各跳. 为空时仅表示端到端观测.</param>
public sealed record DirectionPreview(
    string Direction,
    string? SelectedPath,
    string Reason,
    Candidate[] Candidates,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        RouteHop[]? SelectedHops = null
);

/// <summary>选中方向中有明确证据的一段链路, 不包含端到端指标.</summary>
/// <param name="From">发送节点.</param>
/// <param name="To">接收节点.</param>
/// <param name="Path">该段在两个节点之间的链路名.</param>
public sealed record RouteHop(string From, string To, string Path);
