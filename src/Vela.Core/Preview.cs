using System.Text.Json.Serialization;

namespace Vela.Core;

/// <summary>一轮双向选路预览.</summary>
/// <param name="Round">从 1 开始的轮次.</param>
/// <param name="Phase">后台为 idle 或 live, 离线时为模拟阶段.</param>
/// <param name="SampledAtUtc">快照时间.</param>
/// <param name="Directions">按方向独立计算的预览.</param>
/// <param name="Synthetic">仅离线演示使用合成样本.</param>
public sealed record Preview(
    long Round,
    string Phase,
    DateTimeOffset SampledAtUtc,
    DirectionPreview[] Directions,
    bool Synthetic = true
)
{
    /// <summary>经本网络认证邻居共享且仍有效的直连测量, 不参与本机已选路径.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemoteLink[]? RemoteLinks { get; init; }

    /// <summary>按方向独立估算, 尚待端到端实测的两跳候选.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RouteSuggestion[]? RouteSuggestions { get; init; }
}
