using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;

namespace Vela.Core;

/// <summary>手动授权或经启用发现后双向认证保存的固定测量链路. 秘密不属于该记录.</summary>
/// <param name="Local">本节点名称.</param>
/// <param name="Remote">对端名称.</param>
/// <param name="Path">两端约定的路径名.</param>
/// <param name="Bind">本端固定地址和端口.</param>
/// <param name="Peer">对端固定地址和端口.</param>
/// <param name="ExpectedId">已确认推荐所绑定的远端设备, 不替代身份验证.</param>
public sealed record PeerPath(
    string Local,
    string Remote,
    string Path,
    string Bind,
    string Peer,
    Guid? ExpectedId = null
)
{
    /// <summary>用户已配置的本机固定公网映射, 只用于端点认证. 省略时保持原有存档和控制协议.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Advertise { get; init; }

    /// <summary>双方约定的本端线上身份, 不改变本机套接字绑定.</summary>
    internal string LocalEndpoint => Advertise ?? Bind;

    /// <summary>只识别程序生成的节点和路径编号, 供名称分享及桌面展示共同使用.</summary>
    /// <param name="id">待检查的节点名或路径名.</param>
    /// <returns>生成编号的前缀, 手动名称返回空.</returns>
    internal static string? GeneratedKind(string id)
    {
        int dash = id.IndexOf('-');
        if (dash <= 0 || dash == id.Length - 1)
            return null;
        var suffix = id[(dash + 1)..];
        var prefix = id[..dash];
        return prefix switch
        {
            "auto" or "node" when suffix.Length == 16 && suffix.All(char.IsAsciiHexDigit) => prefix,
            "peer"
                when suffix.Split('-') is { Length: 4 } parts
                    && parts.All(p => byte.TryParse(p, out var octet) && octet.ToString() == p) =>
                prefix,
            "in"
                when int.TryParse(suffix, out var port)
                    && port is >= 20000 and <= 47999
                    && suffix.Length == 5 => prefix,
            "udp"
                when ushort.TryParse(suffix, out var number)
                    && number >= 1024
                    && number.ToString() == suffix => prefix,
            _ => null,
        };
    }

    /// <summary>按从小到大的两个 IPv4 地址计算简易路径的对称端口, 与既有桌面配置一致.</summary>
    /// <param name="local">已校验的本机地址.</param>
    /// <param name="remote">已校验的对端地址.</param>
    /// <returns>双方共用的 20000 到 47999 端口.</returns>
    internal static int SimplePort(IPAddress local, IPAddress remote)
    {
        var first = local.GetAddressBytes();
        var second = remote.GetAddressBytes();
        if (first.AsSpan().SequenceCompareTo(second) > 0)
            (first, second) = (second, first);
        uint hash = 2166136261;
        foreach (byte value in first.Concat(second))
            hash = unchecked((hash ^ value) * 16777619);
        return 20000 + (int)(hash % 28000);
    }

    /// <summary>禁止路径拼接、终端控制符和任意长标识.</summary>
    /// <param name="value">节点或路径名称.</param>
    internal static void ValidateName(string value)
    {
        if (
            string.IsNullOrEmpty(value)
            || value.Length > 32
            || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
        )
        {
            throw new InvalidDataException("名称限 1 到 32 位 ASCII 字母、数字、下划线或短横线.");
        }
    }

    /// <summary>手动路径只接受 IPv4 单播, 保留末段限制并排除组播、保留和特殊用途网段.</summary>
    /// <param name="address">待检查的数字地址.</param>
    /// <returns>可用于手动路径的地址, 回环配对另行检查.</returns>
    internal static bool IsUnicast(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork
        && address.GetAddressBytes()
            is not (
                [0 or >= 224, _, _, _]
                or [_, _, _, 0 or 255]
                or [169, 254, _, _]
                or [192, 0, 0 or 2, _]
                or [192, 31, 196, _]
                or [192, 52, 193, _]
                or [192, 88, 99, _]
                or [192, 175, 48, _]
                or [198, 18 or 19, _, _]
                or [198, 51, 100, _]
                or [203, 0, 113, _]
            );

    /// <summary>判断手工输入的完整端点是否为可用的公网单播地址.</summary>
    /// <param name="value">IPv4:端口.</param>
    /// <returns>可以作为公网对端或本机固定公网映射.</returns>
    internal static bool IsPublicEndpoint(string value) =>
        TryParse(value) is { } endpoint
        && endpoint.Address.GetAddressBytes()
            is not (
                [10 or 127, _, _, _]
                or [172, >= 16 and <= 31, _, _]
                or [192, 168, _, _]
                or [100, >= 64 and <= 127, _, _]
            );

    /// <summary>固定映射须为与对端不同的公网单播端点, 禁止跨越回环边界.</summary>
    /// <param name="advertise">本机对外端点.</param>
    /// <param name="peer">对端实际可达地址.</param>
    /// <returns>声明的映射及对端是否符合要求.</returns>
    internal static bool ValidMapping(string advertise, string peer) =>
        IsPublicEndpoint(advertise)
        && advertise != peer
        && TryParse(peer) is { } remote
        && !IPAddress.IsLoopback(remote.Address);

    /// <summary>校验规范十进制 IPv4 和非特权端口, 不解析主机名.</summary>
    /// <param name="value">IPv4:端口.</param>
    /// <returns>许可端点, 非法输入返回空.</returns>
    private static IPEndPoint? TryParse(string value) =>
        !string.IsNullOrEmpty(value)
        && IPEndPoint.TryParse(value, out var endpoint)
        && endpoint.ToString() == value
        && endpoint.Port >= 1024
        && IsUnicast(endpoint.Address)
            ? endpoint
            : null;

    /// <summary>解析显式授权的固定测量端点.</summary>
    /// <param name="value">IPv4:端口.</param>
    /// <returns>许可端点.</returns>
    internal static IPEndPoint Parse(string value) =>
        TryParse(value)
        ?? throw new InvalidDataException(
            "请输入固定单播 IPv4:端口 (1024 到 65535), 末段不能为 0 或 255, 不支持链路本地等特殊地址."
        );

    /// <summary>校验节点身份和固定地址对, 禁止同一端点自测或跨回环边界.</summary>
    internal void Validate()
    {
        ValidateName(Local);
        ValidateName(Remote);
        ValidateName(Path);
        var local = Parse(Bind);
        var remote = Parse(Peer);
        if (
            Local.Equals(Remote, StringComparison.OrdinalIgnoreCase)
            || local.Equals(remote)
            || IPAddress.IsLoopback(local.Address) != IPAddress.IsLoopback(remote.Address)
        )
        {
            throw new InvalidDataException("两端名称和端点须不同, 回环地址只能与回环地址配对.");
        }
        if (Advertise is not null && !ValidMapping(Advertise, Peer))
        {
            throw new InvalidDataException(
                "本机固定映射须为与对端不同的公网单播端点, 不支持回环映射."
            );
        }
    }
}
