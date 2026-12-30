using System.Text.Json.Serialization;

namespace Vela.Core;

/// <summary>已认证邻居提供的单跳建议. 手动确认或本网络已启用自动添加后才可尝试直连.</summary>
/// <param name="Id">本次建议编号.</param>
/// <param name="Via">推荐路径.</param>
/// <param name="Endpoint">候选原始地址.</param>
/// <param name="Bind">确认后绑定的独立本地端点.</param>
/// <param name="Peer">确认后测量的独立对端.</param>
/// <param name="Alternatives">同一设备由其他路径介绍的候选, 必须按所选编号确认.</param>
public sealed record PeerSuggestion(
    string Id,
    string Via,
    string Endpoint,
    string Bind,
    string Peer,
    PeerSuggestion[]? Alternatives = null
)
{
    /// <summary>按来源公网地址和新端口推导的本机映射, 尚未验证可达性.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Advertise { get; init; }

    /// <summary>经当前直连介绍的设备显示名, 仅用于界面提示.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeviceName { get; init; }

    /// <summary>推荐来源到被介绍者的单端实测, 不代表本机与目标已直连, 不参与评分.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SourceMeasurement? SourceReading { get; init; }

    /// <summary>仅后台内存可见的限时验证请求, 客户端无法凭编号构造该许可.</summary>
    internal bool Requested { get; init; }

    /// <summary>只允许覆盖本机固定映射, 始终保留后台指定的对端、地址和设备标识.</summary>
    /// <param name="local">本网络已使用的本机别名.</param>
    /// <param name="advertise">确认时另行指定的本机固定映射, 为空则沿用建议.</param>
    /// <returns>已按手动路径相同规则校验的绑定.</returns>
    internal PeerPath ToPath(string local, string? advertise = null)
    {
        var path = new PeerPath(
            local,
            "node-" + Id[..16],
            "auto-" + Id[..16],
            Bind,
            Peer,
            Guid.ParseExact(Id[..32], "N")
        )
        {
            Advertise = advertise ?? Advertise,
        };
        path.Validate();
        return path;
    }
}

/// <summary>介绍者在同网授权直连上取得的新鲜往返, 不代表两端已完成拓扑互证.</summary>
/// <param name="Protocol">实际测量协议.</param>
/// <param name="RttMs">往返毫秒数.</param>
public sealed record SourceMeasurement(string Protocol, double RttMs);
