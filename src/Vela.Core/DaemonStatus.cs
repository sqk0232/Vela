namespace Vela.Core;

/// <summary>本机后台状态, 停止时仅保留版本和运行标记.</summary>
/// <param name="Running">后台是否运行.</param>
/// <param name="Pid">运行中的进程号.</param>
/// <param name="StartedAtUtc">后台启动时间.</param>
/// <param name="Preview">最近一次真实测量或空闲快照.</param>
/// <param name="Policy">当前生效配置.</param>
/// <param name="Mode">后台运行方式.</param>
/// <param name="NetworkConfigured">是否已配置网络凭据.</param>
/// <param name="CliDirectory">当前后台使用的实际程序目录.</param>
/// <param name="Paths">已保存的固定测量路径.</param>
/// <param name="NetworkRevision">仅用于阻止旧编辑覆盖新网络设置的版本号.</param>
/// <param name="DiscoveryEnabled">是否已明确开启单跳发现.</param>
/// <param name="Suggestions">尚未确认的单跳推荐.</param>
/// <param name="NetworkId">所选本机网络编号.</param>
/// <param name="Networks">本后台的所有网络概要.</param>
public sealed record DaemonStatus(
    bool Running,
    int? Pid = null,
    DateTimeOffset? StartedAtUtc = null,
    Preview? Preview = null,
    RoutePolicy? Policy = null,
    string? Mode = null,
    bool NetworkConfigured = false,
    string? CliDirectory = null,
    PeerPath[]? Paths = null,
    Guid NetworkRevision = default,
    bool DiscoveryEnabled = false,
    PeerSuggestion[]? Suggestions = null,
    int NetworkId = 1,
    NetworkSummary[]? Networks = null
)
{
    /// <summary>状态接口版本.</summary>
    public int SchemaVersion => 2;

    /// <summary>本网络是否允许先验证再自动保存推荐设备. 旧版缺省为关闭.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault
    )]
    public bool AutoAddEnabled { get; init; }

    /// <summary>本网络路径名到已认证直连或已绑定设备推荐显示名的映射. 不参与路径比较或身份判断.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    )]
    public Dictionary<string, string>? DeviceNames { get; init; }

    /// <summary>桌面可核对本次网络会话正在分享的显式别名, 不包含系统默认名或路径标签.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    )]
    public string? SharedDeviceName { get; init; }

    /// <summary>原本机地址不可用且尚未重新绑定的已保存路径数.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault
    )]
    public int WaitingPaths { get; init; }

    /// <summary>仅套接字改用系统所选源地址的已验证推荐路径数, 不表示对端已经在线.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault
    )]
    public int ReboundPaths { get; init; }

    /// <summary>已登记设备签名公钥的本地路径名. 不导出公钥或私钥.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    )]
    public string[]? RoamingPeers { get; init; }

    /// <summary>经设备签名回程验证且已取得新双向报告的最近对端地址, 不等同于在线状态.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    )]
    public Dictionary<string, string>? VerifiedEndpoints { get; init; }

    /// <summary>仅本机显式诊断命令按配置顺序返回计数. 未绑定路径为空, 常规状态省略此字段.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    )]
    public RecoveryCounts?[]? Recovery { get; init; }

    /// <summary>仅扩展状态按已保存路径顺序返回独立协议测量, 不改变原有预览和旧版状态帧.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    )]
    public TransportStatus[]? Transports { get; init; }

    /// <summary>本网络无法接收直连邀请的原因. 不影响已保存的测量和推荐.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    )]
    public string? InvitationError { get; init; }
}

/// <summary>本地双向测量的当前协议与备用探测状态, 不参与 UDP 选路或共享.</summary>
/// <param name="Selected">当前测量协议 UDP 或 TCP, 两者均无新鲜验证时为空.</param>
/// <param name="UdpAvailable">UDP 是否有新鲜的双向认证进展.</param>
/// <param name="TcpState">备用状态, 区分未登记、等待、验证中、不可用和已验证.</param>
/// <param name="TcpRttMs">TCP 应用层认证往返毫秒数, 无新鲜响应时为空.</param>
public sealed record TransportStatus(
    string? Selected,
    bool UdpAvailable,
    string TcpState,
    double? TcpRttMs
);

/// <summary>仅本机可见的当前路径会话计数. 发包计数仅表示生成控制帧, 不保证对方已收到.</summary>
/// <param name="Received">收到的数据报总数.</param>
/// <param name="SignedReceived">符合签名控制帧长度的数据报数, 不代表验证通过.</param>
/// <param name="Challenges">已生成的回程挑战数.</param>
/// <param name="Replies">已核准应答的挑战数.</param>
/// <param name="Promotions">已通过回程验证的次数, 不等同于恢复双向测量.</param>
/// <param name="ViaOriginal">是否正向原授权目标发送以验证独立的回程来源.</param>
public sealed record RecoveryCounts(
    long Received,
    long SignedReceived,
    long Challenges,
    long Replies,
    long Promotions,
    bool ViaOriginal
);
