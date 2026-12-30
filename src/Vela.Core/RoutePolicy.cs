using System.Text.Json.Serialization;

namespace Vela.Core;

/// <summary>按方向共用的判定阈值, 在启动时校验.</summary>
/// <param name="MinSamples">窗口最少发送次数.</param>
/// <param name="MaxAgeSeconds">允许的最大窗口年龄, 单位秒.</param>
/// <param name="SwitchMargin">切换所需的最小分差.</param>
/// <param name="Confirmations">连续优势窗口数.</param>
/// <param name="IntervalMs">选路判定间隔毫秒数.</param>
public sealed record RoutePolicy(
    [property: JsonRequired] int MinSamples = 20,
    [property: JsonRequired] int MaxAgeSeconds = 10,
    [property: JsonRequired] double SwitchMargin = 5,
    [property: JsonRequired] int Confirmations = 2,
    [property: JsonRequired] int IntervalMs = 1000
)
{
    /// <summary>拒绝非法阈值, 接收窗口最多覆盖 100 个序号.</summary>
    /// <exception cref="ArgumentOutOfRangeException">任一字段超出范围.</exception>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MinSamples, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MinSamples, 100);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxAgeSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxAgeSeconds, 3600);
        if (!double.IsFinite(SwitchMargin) || SwitchMargin < 0 || SwitchMargin > 1000)
        {
            throw new ArgumentOutOfRangeException(
                nameof(SwitchMargin),
                "分差必须在 0 到 1000 之间."
            );
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(Confirmations, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Confirmations, 10);
        ArgumentOutOfRangeException.ThrowIfLessThan(IntervalMs, 200);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(IntervalMs, 60_000);
        if (IntervalMs > MaxAgeSeconds * 1000)
        {
            throw new ArgumentException("窗口间隔不能超过样本有效期.");
        }
    }
}
