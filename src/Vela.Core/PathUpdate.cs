namespace Vela.Core;

/// <summary>以完整路径列表进行乐观并发核对, 不包含凭据.</summary>
/// <param name="Expected">调用者看到的基准.</param>
/// <param name="Paths">更新后的完整路径.</param>
public sealed record PathUpdate(PeerPath[] Expected, PeerPath[] Paths);
