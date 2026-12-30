namespace Vela.Cli;

/// <summary>单一接收方向的定长序号窗口, 同一序号只记一次, 允许窗口内乱序补洞.</summary>
internal sealed class ReceiveWindow
{
    internal const int Capacity = 100;
    private readonly long[] _sequences = new long[Capacity];
    private readonly long[] _transits = new long[Capacity];
    private long _first;
    private long _last;

    /// <summary>清除会话切换或长时间断线前的观测.</summary>
    internal void Reset()
    {
        _first = _last = 0;
        Array.Clear(_sequences);
    }

    /// <summary>写入单调时钟差. 不把来自异机的时间差当作实际单向延迟.</summary>
    /// <param name="seq">认证的发送序号.</param>
    /// <param name="transit">两端单调时钟之差, 单位微秒.</param>
    /// <returns>是否为新的有效观测.</returns>
    internal bool Add(long seq, long transit)
    {
        if (seq <= 0 || seq <= _last - Capacity || _first != 0 && seq < _first)
        {
            return false;
        }
        var index = (int)(seq % Capacity);
        if (_sequences[index] == seq)
        {
            return false;
        }
        _first = _first == 0 ? seq : Math.Max(_first, seq - Capacity + 1);
        _last = Math.Max(_last, seq);
        _sequences[index] = seq;
        _transits[index] = transit;
        return true;
    }

    /// <summary>用窗口最小差消除常量时钟偏移, 按发送顺序统计平均绝对相邻差和丢包数.</summary>
    /// <returns>本地接收方向的可移交摘要.</returns>
    internal Metrics Measure()
    {
        if (_first == 0)
        {
            return default;
        }
        var count = (int)(_last - _first + 1);
        int received = 0;
        double sum = 0,
            jitter = 0,
            previous = 0,
            minimum = double.MaxValue;
        for (int i = 0; i < count; i++)
        {
            var sequence = _first + i;
            var index = (int)(sequence % Capacity);
            if (_sequences[index] != sequence)
            {
                continue;
            }
            double transit = _transits[index];
            if (received > 0)
            {
                jitter += Math.Abs(transit - previous);
            }
            previous = transit;
            sum += transit;
            minimum = Math.Min(minimum, transit);
            received++;
        }
        return new(
            count,
            count - received,
            Math.Max(0, sum / received - minimum) / 1000,
            received < 2 ? 0 : jitter / (received - 1) / 1000,
            (long)minimum
        );
    }
}

/// <summary>接收方按序号统计的单向指标, 不含端点和时间戳.</summary>
/// <param name="Samples">序号跨度.</param>
/// <param name="Lost">窗口中的缺口.</param>
/// <param name="RelativeMs">相对基线的额外延迟估算.</param>
/// <param name="JitterMs">相邻延迟差的绝对值均值.</param>
/// <param name="MinimumUs">该窗口内的最低时钟差, 仅与同一对实例的同方向比较.</param>
internal readonly record struct Metrics(
    int Samples,
    int Lost,
    double RelativeMs,
    double JitterMs,
    long MinimumUs
);
