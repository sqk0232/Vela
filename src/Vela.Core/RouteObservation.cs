namespace Vela.Core;

/// <summary>一个方向的逐轮输入及就地评分, 字段含义与 <see cref="PathSample"/> 一致. 仅在判定器独占的缓冲中使用.</summary>
internal record struct RouteObservation(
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
    /// <summary>对端时钟实例.</summary>
    internal Guid Clock { get; init; }

    /// <summary>窗口内最小原始时差, 单位微秒.</summary>
    internal long MinimumUs { get; init; }

    /// <summary>评分采用的丢包百分比.</summary>
    internal double Loss { get; set; }

    /// <summary>排除的候选没有评分.</summary>
    internal double? Score { get; set; }

    /// <summary>本轮可用性或排除原因.</summary>
    internal string State { get; set; } = "";

    /// <summary>将公开输入复制到内部缓冲, 不修改调用方的样本.</summary>
    /// <param name="sample">公开输入.</param>
    /// <returns>尚未评分的观测值.</returns>
    public static implicit operator RouteObservation(PathSample sample) =>
        new(
            sample.Path,
            sample.ObservedAtUtc,
            sample.Samples,
            sample.Lost,
            sample.DelayMs,
            sample.JitterMs,
            sample.Failed,
            sample.Relative,
            sample.RttMs,
            sample.Expired
        )
        {
            Clock = sample.Clock,
            MinimumUs = sample.MinimumUs,
        };

    /// <summary>把已算好的指标导出为独立候选, 不重新采样或判定.</summary>
    /// <returns>当前方向的公开指标.</returns>
    internal readonly Candidate Snapshot() =>
        new(
            Path,
            Relative ? null : DelayMs,
            Samples - Lost < 2 ? null : JitterMs,
            Samples == 0 ? null : Loss,
            Samples,
            Score,
            State,
            RttMs,
            Relative && Samples - Lost >= 2 ? DelayMs : null
        );
}

/// <summary>仅在当前判定轮次内有效, 对外发布前必须复制全部候选.</summary>
/// <param name="Direction">方向名称.</param>
/// <param name="SelectedPath">本轮选择.</param>
/// <param name="Reason">选择依据.</param>
/// <param name="Candidates">本方向借用的评分缓冲.</param>
internal readonly record struct RouteDecision(
    string Direction,
    string? SelectedPath,
    string Reason,
    RouteObservation[] Candidates
)
{
    /// <summary>导出与判定缓冲完全隔离的方向快照.</summary>
    /// <returns>可跨轮读取的判定结果.</returns>
    internal DirectionPreview Snapshot()
    {
        var candidates = new Candidate[Candidates.Length];
        for (var i = 0; i < candidates.Length; i++)
        {
            candidates[i] = Candidates[i].Snapshot();
        }
        return new(Direction, SelectedPath, Reason, candidates);
    }
}
