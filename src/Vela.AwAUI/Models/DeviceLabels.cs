using Vela.Core;

namespace Vela.AwAUI.Models;

/// <summary>将自动产生的节点和路径标识转换为桌面显示文字, 保留手工填写的普通名称.</summary>
internal static class DeviceLabels
{
    /// <summary>明确设置的名称不按内部编号格式猜测, 仅接受非空合法名称.</summary>
    /// <param name="name">通过后台核验的显式名称.</param>
    /// <returns>可展示的名称或空.</returns>
    internal static string? Explicit(string? name) =>
        !string.IsNullOrEmpty(name) && MachineAlias.Valid(name) ? name : null;

    /// <summary>仅识别自动编号的格式, 例如用户自命名的 peer-lab 仍原样保留.</summary>
    /// <param name="value">原始标识或显示名称.</param>
    /// <returns>可展示的名称, 缺失或为自动编号时返回空.</returns>
    internal static string? Friendly(string? value) =>
        string.IsNullOrWhiteSpace(value) || value == "local" || Path(value) != value ? null : value;

    /// <summary>只去掉端口用于标签, 不改动提交的完整地址.</summary>
    /// <param name="endpoint">后台端点.</param>
    /// <returns>数字地址.</returns>
    internal static string Address(string endpoint) =>
        endpoint.LastIndexOf(':') is > 0 and var separator ? endpoint[..separator] : endpoint;

    /// <summary>路径来源按自动编号格式显示, 保留原始标识用于匹配和选路.</summary>
    /// <param name="id">真实节点或路径标识.</param>
    /// <returns>路径说明或手动名称.</returns>
    internal static string Path(string id) =>
        PeerPath.GeneratedKind(id) switch
        {
            "auto" or "node" => "推荐直连",
            "peer" => "直连",
            "in" => "接收直连",
            "udp" => "简易直连",
            _ => id,
        };

    /// <summary>将切换判据中的候选路径名同步换为显示文字.</summary>
    /// <param name="direction">后台方向快照.</param>
    /// <returns>可展示的原因.</returns>
    internal static string Reason(DirectionPreview? direction)
    {
        var reason = direction?.Reason ?? "";
        foreach (var candidate in direction?.Candidates ?? [])
            if (reason.StartsWith(candidate.Path + " ", StringComparison.Ordinal))
                return Path(candidate.Path) + reason[candidate.Path.Length..];
        return reason;
    }
}
