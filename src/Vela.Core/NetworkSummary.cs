namespace Vela.Core;

/// <summary>每个网络仅公开本机编号和必要的运行摘要.</summary>
/// <param name="Id">本机编号.</param>
/// <param name="Configured">是否已加入.</param>
/// <param name="PathCount">已保存路径数.</param>
/// <param name="DiscoveryEnabled">是否允许自动发现.</param>
public sealed record NetworkSummary(int Id, bool Configured, int PathCount, bool DiscoveryEnabled)
{
    /// <summary>本网络是否允许自动添加通过验证的推荐设备.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault
    )]
    public bool AutoAddEnabled { get; init; }
}
