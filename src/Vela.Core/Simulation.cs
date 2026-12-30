namespace Vela.Core;

/// <summary>循环演示正向劣化、反向劣化、双向恢复. 不访问网络.</summary>
/// <param name="policy">选路阈值.</param>
public sealed class Simulation(RoutePolicy policy)
{
    private static readonly double[] SentMs = Enumerable
        .Range(0, 100)
        .Select(i => i * 5d)
        .ToArray();
    private readonly RouteSelector _forward = new("A->B", policy);
    private readonly RouteSelector _reverse = new("B->A", policy);
    private long _round;

    /// <summary>模拟时钟的窗口间隔, 单位毫秒.</summary>
    public int IntervalMs => policy.IntervalMs;

    /// <summary>完整演示包含三阶段, 每阶段留一轮稳定状态.</summary>
    public int CycleLength => 3 * (policy.Confirmations + 1);

    /// <summary>按时间推进一轮, 不以客户端读取次数驱动判定.</summary>
    /// <param name="at">模拟窗口结束时间.</param>
    /// <returns>同一时刻两个方向的独立预览.</returns>
    public Preview Next(DateTimeOffset at)
    {
        var stage = _round++ % CycleLength / (policy.Confirmations + 1);
        var phase = stage switch
        {
            0 => "forward",
            1 => "reverse",
            _ => "recovery",
        };
        var direct = SampleWindow.Measure("direct", at, SentMs, Receive(12, 2, false));
        var impaired = SampleWindow.Measure("direct", at, SentMs, Receive(26, 18, true));
        var relay = SampleWindow.Measure("relay-1", at, SentMs, Receive(26, 2, false));
        return new(
            _round,
            phase,
            at,
            [
                _forward.Evaluate(at, stage == 0 ? impaired : direct, relay),
                _reverse.Evaluate(at, stage == 1 ? impaired : direct, relay),
            ]
        );
    }

    /// <summary>由模拟传播时间合成到达记录. 劣化时每十个包丢一个.</summary>
    /// <param name="delay">基础延迟毫秒数.</param>
    /// <param name="variation">交替起伏的毫秒数.</param>
    /// <param name="lossy">是否引入丢包.</param>
    /// <returns>模拟接收端看到的序号及到达时刻.</returns>
    private static IEnumerable<Arrival> Receive(int delay, int variation, bool lossy)
    {
        for (var i = 0; i < SentMs.Length; i++)
        {
            if (!lossy || i % 10 != 0)
            {
                yield return new Arrival(i, SentMs[i] + delay + i % 2 * variation);
            }
        }
    }
}
