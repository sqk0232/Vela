namespace Vela.Core;

/// <summary>一个方向上一条完整路径的观测窗口. 只用单向数据评分.</summary>
/// <param name="Path">方向内唯一的路径名.</param>
/// <param name="ObservedAtUtc">窗口结束时间.</param>
/// <param name="Samples">发送次数.</param>
/// <param name="Lost">未收到的次数.</param>
/// <param name="DelayMs">单向平均延迟, Relative 时为相对窗口基线的额外延迟估计, 单位毫秒.</param>
/// <param name="JitterMs">相邻到达样本的延迟差绝对值均值, 单位毫秒.</param>
/// <param name="Failed">是否已明确故障.</param>
/// <param name="Relative">异机时钟不可直接相减, 仅用相对延迟.</param>
/// <param name="RttMs">独立诊断用的实测往返时间.</param>
/// <param name="Expired">单调时钟判定窗口过期.</param>
public sealed record PathSample(
    string Path,
    DateTimeOffset ObservedAtUtc,
    int Samples,
    int Lost,
    double DelayMs,
    double JitterMs,
    bool Failed = false,
    bool Relative = false,
    double? RttMs = null,
    bool Expired = false
)
{
    /// <summary>对方时钟实例. 不同实例的单向基线不可混合.</summary>
    internal Guid Clock { get; init; }

    /// <summary>原始时钟差基线, 不通过状态返回.</summary>
    internal long MinimumUs { get; init; }
}
