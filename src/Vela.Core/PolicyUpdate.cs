using System.Text.Json.Serialization;

namespace Vela.Core;

/// <summary>一次条件写入, 两份配置都必须显式提供.</summary>
/// <param name="Expected">客户端编辑前读取的配置.</param>
/// <param name="Policy">期望生效的新值.</param>
public sealed record PolicyUpdate(
    [property: JsonRequired] RoutePolicy Expected,
    [property: JsonRequired] RoutePolicy Policy
);
