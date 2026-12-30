namespace Vela.Core;

/// <summary>两个已认证邻居之间的一条双向直连测量, 仅在当前网络和测量有效期内展示.</summary>
/// <param name="From">本机配置中的第一个对端节点名.</param>
/// <param name="To">本机配置中的第二个对端节点名.</param>
/// <param name="Path">区分同一对节点间不同链路的匿名标记.</param>
/// <param name="Forward">从 From 到 To 的实测指标.</param>
/// <param name="Reverse">从 To 到 From 的实测指标.</param>
public sealed record RemoteLink(
    string From,
    string To,
    string Path,
    Candidate Forward,
    Candidate Reverse
);
