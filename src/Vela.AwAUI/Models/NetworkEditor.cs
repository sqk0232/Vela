using Vela.Core;

namespace Vela.AwAUI.Models;

/// <summary>记录打开表单时的后台及目标网络快照, 不保留网络名或密码.</summary>
/// <param name="origin">用户选择时正在查看的网络.</param>
/// <param name="id">要写入的网络编号.</param>
/// <param name="replacing">只有明确选择更换时才允许覆盖已配置的网络.</param>
/// <param name="complete">只验证并补全本机显示信息, 不重置网络.</param>
internal sealed class NetworkEditor(
    DaemonStatus origin,
    int id,
    bool replacing,
    bool complete = false
)
{
    /// <summary>固定写入目标, 不随下次可用位置的变化而移动.</summary>
    internal int Id => id;

    /// <summary>更换已有网络需要另行确认清除操作.</summary>
    internal bool Replacing => replacing && !complete;

    /// <summary>仅补全信息时需要已配置的网络, 不需要清除确认.</summary>
    internal bool Completing => complete;

    /// <summary>此网络在本机显示的机器名称, 不参与凭据派生.</summary>
    internal string MachineName { get; set; } = "";

    /// <summary>补全时固定原始别名, 避免同时编辑互相覆盖.</summary>
    internal string? OriginalMachineName { get; init; } = "";

    /// <summary>用户是否已明确同意清除现有设置.</summary>
    internal bool Confirmed { get; set; }

    /// <summary>开始输入前固定的目标版本和目录.</summary>
    internal DaemonStatus? Target { get; private set; }

    /// <summary>仅显示本地预设的提示, 不显示后台错误原文.</summary>
    internal string Error { get; set; } = "";

    /// <summary>状态不再可信时必须关闭重开, 不静默切换基准版本.</summary>
    internal bool Stale { get; private set; }

    /// <summary>拒绝后续提交, 直到用户重新打开表单.</summary>
    /// <param name="message">提示用户下一步操作.</param>
    internal void Reject(string message = "网络状态已变化，请取消后重新打开。")
    {
        Stale = true;
        Error = message;
    }

    /// <summary>后台实例、实际目录和摘要必须仍然允许原操作.</summary>
    /// <param name="status">本次收到的后台快照.</param>
    /// <returns>后台和摘要仍匹配.</returns>
    private bool Matches(DaemonStatus status) =>
        status is { Running: true, Pid: > 0, StartedAtUtc: not null, CliDirectory: not null }
        && status.Pid == origin.Pid
        && status.StartedAtUtc == origin.StartedAtUtc
        && status.CliDirectory == origin.CliDirectory
        && Path.IsPathFullyQualified(status.CliDirectory)
        && status.Networks is { Length: 4 } entries
        && entries.All(n => n.Id is >= 1 and <= 4)
        && entries.Select(n => n.Id).Distinct().Count() == 4
        && entries.Any(n =>
            n.Id == id
            && n.Configured == replacing
            && (replacing || n is { PathCount: 0, DiscoveryEnabled: false })
        );

    /// <summary>检查当前网络的轮询, 不以摘要替换其他位置的已锁定详情.</summary>
    /// <param name="status">界面最新快照.</param>
    internal void Observe(DaemonStatus? status)
    {
        if (
            !Stale
            && (
                status is null
                || !Matches(status)
                || status.NetworkId != origin.NetworkId
                || status.NetworkRevision != origin.NetworkRevision
                || status.NetworkConfigured != origin.NetworkConfigured
                || status.NetworkId == id && !MatchesTarget(status)
            )
        )
            Reject();
    }

    /// <summary>固定空位或原网络的完整详情. 只有第一次读取成功才允许开始输入.</summary>
    /// <param name="status">目标网络详情.</param>
    internal void Begin(DaemonStatus status)
    {
        if (Stale || Target is not null || !MatchesTarget(status))
            Reject();
        else
            Target = status;
    }

    /// <summary>凭据变化会换版, 路径和发现开关需独立比对.</summary>
    /// <param name="status">待检查的目标网络详情.</param>
    /// <returns>目标仍与打开表单时相符.</returns>
    internal bool MatchesTarget(DaemonStatus status) =>
        Matches(status)
        && status.NetworkId == id
        && status.NetworkRevision != Guid.Empty
        && status.NetworkConfigured == replacing
        && status.Paths is { } paths
        && (replacing || paths.Length == 0 && !status.DiscoveryEnabled)
        && (
            Target is null
            || status.NetworkRevision == Target.NetworkRevision
                && status.DiscoveryEnabled == Target.DiscoveryEnabled
                && status.AutoAddEnabled == Target.AutoAddEnabled
                && paths.SequenceEqual(Target.Paths!)
        );
}
