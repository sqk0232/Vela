namespace Vela.Core;

/// <summary>为一个方向维护独立的当前路径和候选确认次数. 逐窗口串行调用.</summary>
public sealed class RouteSelector
{
    private readonly string _direction;
    private readonly RoutePolicy _policy;
    private string? _selected;
    private RouteObservation[] _inputs = [];
    private Dictionary<string, int> _wins = new(StringComparer.Ordinal);
    private Dictionary<string, int> _nextWins = new(StringComparer.Ordinal);
    private readonly HashSet<string> _paths = new(StringComparer.Ordinal);
    private DateTimeOffset? _lastWindow;

    /// <summary>创建仅绑定一个方向的判定器.</summary>
    /// <param name="direction">方向标识.</param>
    /// <param name="policy">已配置的阈值.</param>
    public RouteSelector(string direction, RoutePolicy policy)
    {
        policy.Validate();
        _direction = direction;
        _policy = policy;
    }

    /// <summary>比较同一方向各候选. 当前路径失效时立即重新选择, 正常切换须连续领先.</summary>
    /// <param name="now">当前判定时刻.</param>
    /// <param name="samples">本轮所有候选, 同分时优先传入顺序.</param>
    /// <returns>当前建议和每条路径的判定依据.</returns>
    public DirectionPreview Evaluate(DateTimeOffset now, params PathSample[] samples)
    {
        if (_inputs.Length != samples.Length)
        {
            _inputs = new RouteObservation[samples.Length];
        }
        for (int i = 0; i < samples.Length; i++)
        {
            _inputs[i] = samples[i];
        }
        return Decide(now, _inputs).Snapshot();
    }

    /// <summary>对调用方独占的缓冲原地评分. 重复窗口、故障和防抖共用同一套判定.</summary>
    /// <param name="now">当前判定时刻.</param>
    /// <param name="samples">同方向全部候选及其评分缓冲.</param>
    /// <returns>借用本轮缓冲的决定, 需要跨轮保留时先导出快照.</returns>
    internal RouteDecision Decide(DateTimeOffset now, RouteObservation[] samples)
    {
        _paths.Clear();
        int best = -1,
            current = -1;
        var latest = DateTimeOffset.MinValue;
        for (var i = 0; i < samples.Length; i++)
        {
            ref var sample = ref samples[i];
            if (string.IsNullOrWhiteSpace(sample.Path) || !_paths.Add(sample.Path))
            {
                throw new ArgumentException("候选路径名称必须非空且不重复.", nameof(samples));
            }
            Rank(ref sample, now);
            if (sample.ObservedAtUtc <= now && sample.ObservedAtUtc > latest)
            {
                latest = sample.ObservedAtUtc;
            }
            if (sample.Score is null)
            {
                continue;
            }
            if (sample.Path == _selected)
            {
                current = i;
            }
            if (best < 0 || sample.Score < samples[best].Score)
            {
                best = i;
            }
        }

        // 最新窗口在候选中断或切换后仍保留. 当前路径失效时允许同一时刻的故障通知立即生效.
        var previous = _lastWindow;
        if (
            (
                samples.Length > 0
                && previous is { } last
                && latest < last
                && (now - last).TotalSeconds <= _policy.MaxAgeSeconds
            ) || (current >= 0 && latest == previous)
        )
        {
            return new(_direction, _selected, "忽略重复或较旧的窗口", samples);
        }
        if (previous is null || latest > previous)
        {
            _lastWindow = latest;
        }
        string reason;
        if (best < 0)
        {
            _selected = null;
            reason = "无可用路径";
        }
        else if (current < 0)
        {
            reason = _selected is null ? "首次选择" : "当前路径不可用, 立即切换";
            _selected = samples[best].Path;
        }
        else if (
            samples[best].Score >= samples[current].Score
            || samples[current].Score - samples[best].Score < _policy.SwitchMargin
        )
        {
            reason =
                samples[best].Score >= samples[current].Score
                    ? "保持当前最优路径"
                    : "优势未达切换分差";
        }
        else
        {
            if (previous is { } prior && (latest - prior).TotalSeconds > _policy.MaxAgeSeconds)
            {
                _wins.Clear();
            }
            // 每条路径独立与现用路径比较, 允许领先者互换名次. 仅保留相邻轮次, 丢弃消失或掉出分差的候选.
            _nextWins.Clear();
            var confirmed = -1;
            for (var i = 0; i < samples.Length; i++)
            {
                ref readonly var candidate = ref samples[i];
                if (
                    candidate.Score is null
                    || candidate.Score >= samples[current].Score
                    || samples[current].Score - candidate.Score < _policy.SwitchMargin
                    || samples[i].ObservedAtUtc <= previous
                )
                {
                    continue;
                }
                var count = _wins.GetValueOrDefault(candidate.Path) + 1;
                _nextWins[candidate.Path] = count;
                if (
                    count >= _policy.Confirmations
                    && (confirmed < 0 || candidate.Score < samples[confirmed].Score)
                )
                {
                    confirmed = i;
                }
            }
            (_wins, _nextWins) = (_nextWins, _wins);
            _nextWins.Clear();
            if (confirmed < 0)
            {
                return new(
                    _direction,
                    _selected,
                    _wins.TryGetValue(samples[best].Path, out var wins)
                        ? $"{samples[best].Path} 连续领先 {wins}/{_policy.Confirmations}"
                        : "等待新的候选样本",
                    samples
                );
            }
            _selected = samples[confirmed].Path;
            reason = "连续领先, 确认切换";
        }

        _wins.Clear();
        return new(_direction, _selected, reason, samples);
    }

    /// <summary>同方向抖动和丢包惩罚. 只有同一对时钟下可比的直连测量才额外计入延迟.</summary>
    internal static double QualityCost(double jitterMs, double lossPercent, double delayMs = 0) =>
        delayMs + jitterMs + 5 * lossPercent;

    /// <summary>排除失效窗口, 按单向延迟、抖动及丢包百分数评分.</summary>
    /// <param name="sample">路径观测.</param>
    /// <param name="now">判定时刻.</param>
    private void Rank(ref RouteObservation sample, DateTimeOffset now)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sample.Samples);
        ArgumentOutOfRangeException.ThrowIfNegative(sample.Lost);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sample.Lost, sample.Samples);
        var loss = sample.Samples == 0 ? 0 : 100d * sample.Lost / sample.Samples;
        var score = QualityCost(sample.JitterMs, loss, sample.DelayMs);
        if (!double.IsFinite(score) || sample.DelayMs < 0 || sample.JitterMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sample), "延迟和抖动必须为非负有限值.");
        }

        var age = (now - sample.ObservedAtUtc).TotalSeconds;
        var state = sample switch
        {
            { Failed: true } => "failed",
            _ when sample.Expired || age < 0 || age > _policy.MaxAgeSeconds => "stale",
            _ when sample.Samples > 0 && sample.Lost == sample.Samples => "failed",
            _ when sample.Samples < _policy.MinSamples || sample.Samples - sample.Lost < 2 =>
                "insufficient",
            _ => "ready",
        };
        sample.Loss = loss;
        sample.State = state;
        sample.Score = state == "ready" ? score : null;
    }
}
