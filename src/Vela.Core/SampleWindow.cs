namespace Vela.Core;

/// <summary>将带序号的模拟接收记录汇总成单方向的窗口统计.</summary>
public static class SampleWindow
{
    /// <summary>按原始发送序号还原时间顺序. 重复包只取最早到达时间, 序号越界的包不计入窗口.</summary>
    /// <param name="path">完整直达或中继路径名.</param>
    /// <param name="at">窗口时间.</param>
    /// <param name="sentMs">按序号排列的相对发送时间.</param>
    /// <param name="arrivals">同一时钟下的接收记录, 可以乱序或重复.</param>
    /// <returns>按唯一收包数计算的丢包统计和按序号计算的延迟与抖动.</returns>
    public static PathSample Measure(
        string path,
        DateTimeOffset at,
        ReadOnlySpan<double> sentMs,
        IEnumerable<Arrival> arrivals
    )
    {
        // 模拟窗口固定为 100, 在栈上复用短缓冲. 外部大窗口保留堆分配以限制栈占用.
        Span<double?> delays =
            sentMs.Length <= 128 ? stackalloc double?[sentMs.Length] : new double?[sentMs.Length];
        delays.Clear();
        foreach (var arrival in arrivals)
        {
            var index = arrival.Sequence;
            if ((uint)index >= (uint)sentMs.Length)
            {
                continue;
            }
            var delay = arrival.ReceivedMs - sentMs[index];
            if (
                double.IsFinite(delay)
                && delay >= 0
                && (delays[index] is not double old || delay < old)
            )
            {
                delays[index] = delay;
            }
        }

        var received = 0;
        double sum = 0,
            difference = 0,
            previous = 0;
        foreach (var value in delays)
        {
            if (value is double delay)
            {
                sum += delay;
                if (received > 0)
                {
                    difference += Math.Abs(delay - previous);
                }
                received++;
                previous = delay;
            }
        }
        return new(
            path,
            at,
            sentMs.Length,
            sentMs.Length - received,
            received == 0 ? 0 : sum / received,
            received < 2 ? 0 : difference / (received - 1)
        );
    }
}
