using System.Text.Json.Serialization;

namespace Vela.Core;

/// <summary>用源生成的元数据读写配置和状态, 兼容 Native AOT.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false,
    RespectNullableAnnotations = true
)]
[JsonSerializable(typeof(RoutePolicy))]
[JsonSerializable(typeof(PolicyUpdate))]
[JsonSerializable(typeof(PathUpdate))]
[JsonSerializable(typeof(PeerPath[]))]
[JsonSerializable(typeof(DaemonStatus))]
[JsonSerializable(typeof(Preview[]))]
public sealed partial class VelaJson : JsonSerializerContext;
