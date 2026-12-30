namespace Vela.Cli;

/// <summary>只在有备用的现用路径上连续检查. 单调微秒数兼作挑战序号, 和质量窗口完全隔离.</summary>
/// <param name="minimumIntervalUs">短帧最低发送间距. 生产使用固定默认值, 回放可比较不同实发下限.</param>
internal sealed class FastProbe(long minimumIntervalUs = 15_000)
{
    private readonly long[] _sent = new long[16];
    private int _cursor;
    private long _lastSend;
    private long _lastAck;
    private long _lastAckAt;
    private long _lastSample;
    private long _lastRequest;
    private long _lastReply;
    private long _since;
    private long _proof;
    private int _missed;
    private double _rtt;
    private long _lateRtt;
    private double _variation;

    /// <summary>未收到短帧确认时仅低频探询能力, 不以短帧判定旧端失效.</summary>
    internal long IntervalUs =>
        _lastAck == 0
            ? 500_000
            : Math.Clamp((long)(_rtt + 2 * _variation), minimumIntervalUs, 200_000);

    /// <summary>给正常往返和延迟波动留余量.</summary>
    internal long TimeoutUs => Math.Clamp((long)(3 * _rtt + 4 * _variation), 65_000, 1_200_000);

    /// <summary>离开现用状态或切换策略时, 不沿用旧的未确认计数.</summary>
    internal void Disarm() => _missed = 0;

    /// <summary>短断可能在首个未确认请求的回复仍在途时开始. 复核挑战必须覆盖 50 ms 短断和在途时间.</summary>
    private long CoverageUs => 50_000 + Math.Clamp((long)(_rtt * 1.25), 4_000, 1_200_000);

    /// <summary>当往返时间接近实发下限时, 为复核回复至少留出 2 ms 的抖动余量, 不影响低延迟链路.</summary>
    private long ReplyWaitUs =>
        _rtt + 2_000 <= minimumIntervalUs
            ? Math.Clamp((long)(_rtt + 4 * _variation), 4_000, IntervalUs)
            : Math.Min(
                (long)(_rtt + Math.Max(2_000, Math.Max(_rtt / 8, 4 * _variation))),
                1_200_000
            );

    /// <summary>常态按往返及抖动探测. 可疑时允许一次提前复核, 备用不受低频协商节拍约束.</summary>
    /// <param name="verify">是否正在复核备用.</param>
    /// <returns>下次可发送时刻.</returns>
    internal long Due(bool verify)
    {
        if (_lastSend == 0 || verify)
        {
            return _lastSend == 0 ? 0 : _lastSend + 12_000;
        }
        var next = _lastSend + IntervalUs;
        if (_rtt + 2_000 <= minimumIntervalUs || _missed < 2)
        {
            return next;
        }
        // 尚未覆盖短断时仅把跨过覆盖点的那一次挑战提前, 不突破最低实发间距.
        if (_lastSend - _since < CoverageUs)
        {
            return Math.Min(next, Math.Max(_since + CoverageUs, _lastSend + minimumIntervalUs));
        }
        // 可在下一次发送附近完成确认时直接等到截止, 长等待仍按原节拍发包防止本地停顿误判.
        var deadline = Deadline;
        return deadline > next && deadline - next <= IntervalUs / 2 ? deadline : next;
    }

    /// <summary>记录实发挑战及本次停报的首个有效复核时刻. 调度长时间停顿后从头确认, 不补发.</summary>
    /// <param name="now">发送时间.</param>
    internal void Sent(long now)
    {
        if (Paused(now))
        {
            _missed = 0;
        }
        if (_missed++ == 0)
        {
            _since = now;
            _proof = 0;
        }
        if (_missed >= 3 && _proof == 0 && now - _since >= CoverageUs)
        {
            _proof = now;
        }
        _sent[_cursor++ & 15] = _lastSend = now;
    }

    /// <summary>按当前探测节拍识别本地调度停顿.</summary>
    /// <param name="now">当前时间.</param>
    /// <returns>是否错过多个发送机会.</returns>
    private bool Paused(long now) => now - _lastSend > Math.Max(36_000, IntervalUs * 2);

    /// <summary>仅响应前进的认证请求. 不允许重放补发或一对多回复.</summary>
    /// <param name="sequence">远端单调序号.</param>
    /// <param name="now">接收时间.</param>
    /// <returns>是否允许发送一条等长回复.</returns>
    internal bool Request(long sequence, long now)
    {
        if (sequence <= _lastRequest)
        {
            return false;
        }
        _lastRequest = sequence;
        if (now - _lastReply < 8_000)
        {
            return false;
        }
        _lastReply = now;
        return true;
    }

    /// <summary>回复须命中未过期的实际挑战. 被乱序或重复的确认不能刷新检测器.</summary>
    /// <param name="sequence">本端发出的挑战.</param>
    /// <param name="now">本端接收时间.</param>
    internal void Reply(long sequence, long now)
    {
        if (
            sequence <= _lastSample
            || sequence > now
            || !_sent.Contains(sequence)
            || now - sequence > 1_200_000
        )
        {
            return;
        }
        _lastSample = sequence;
        var sample = now - sequence;
        if (_lastAck != 0 && sample > TimeoutUs)
        {
            // 迟到回复仅帮助学习下一轮延迟, 不改变当前失效线或确认进展.
            _lateRtt = Math.Max(_lateRtt, sample);
            return;
        }
        _variation = _lastAck == 0 ? sample / 2d : .75 * _variation + .25 * Math.Abs(sample - _rtt);
        _rtt = _lastAck == 0 ? sample : .875 * _rtt + .125 * sample;
        _lastAck = sequence;
        _lastAckAt = now;
        if (sequence >= _since)
        {
            _missed = 0;
        }
    }

    /// <summary>质量报告也可证明本端挑战后的双向进展, 但不参与短帧能力协商.</summary>
    /// <param name="sentAt">对端新确认的本端质量帧发送时刻.</param>
    internal void Report(long sentAt)
    {
        if (sentAt >= _since)
        {
            _rtt = Math.Max(_rtt, _lateRtt);
            _lateRtt = 0;
            _missed = 0;
        }
    }

    /// <summary>满足实发保护条件后, 允许在最后一次往返及静默门槛都到期时提前复查.</summary>
    internal long Deadline
    {
        get
        {
            // 锚定首个满足覆盖条件的实际挑战. 此后继续发包也不能无限后移复核截止.
            return _lastAck == 0 || _missed < 3 || _proof == 0
                ? long.MaxValue
                : Math.Max(_since + TimeoutUs, _proof + ReplyWaitUs);
        }
    }

    /// <summary>检查前一次挑战是否仍未确认, 复核期间同步要求备用产生新的进展.</summary>
    /// <param name="now">单调时间.</param>
    /// <param name="precise">是否允许在发包间隔内按已到期的单调时间复查.</param>
    /// <returns>首个未确认的发送时刻及是否达到静默判据.</returns>
    internal (long Since, bool Failed) Check(long now, bool precise = false)
    {
        if (_lastAck == 0 || _missed == 0 || Paused(now))
        {
            return default;
        }
        var due = Deadline;
        if (now < Due(false) && !(precise && now >= due))
        {
            return default;
        }
        return (_since, now >= due);
    }

    /// <summary>确认必须对应本次复核期间送出的挑战.</summary>
    /// <param name="since">复核起点.</param>
    /// <param name="after">允许采纳的最早接收时刻.</param>
    /// <returns>是否已确认.</returns>
    internal bool Verified(long since, long after) => _lastAck >= since && _lastAckAt >= after;
}
