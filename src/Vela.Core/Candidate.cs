namespace Vela.Core;

/// <summary>带可用性与评分的路径摘要.</summary>
/// <param name="Path">路径名.</param>
/// <param name="DelayMs">已知单向延迟毫秒数, 异机实测时为空.</param>
/// <param name="JitterMs">抖动毫秒数.</param>
/// <param name="LossPercent">丢包百分数.</param>
/// <param name="Samples">发送次数.</param>
/// <param name="Score">可用时的评分, 越小越优.</param>
/// <param name="State">可用性或排除原因.</param>
/// <param name="RttMs">最近一次有效往返时间, 仅供诊断.</param>
/// <param name="RelativeDelayMs">相对本方向窗口最低值的平均额外延迟估算, 单位毫秒.</param>
public sealed record Candidate(
    string Path,
    double? DelayMs,
    double? JitterMs,
    double? LossPercent,
    int Samples,
    double? Score,
    string State,
    double? RttMs = null,
    double? RelativeDelayMs = null
);
