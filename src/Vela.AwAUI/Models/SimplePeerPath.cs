using System.Net;
using System.Net.Sockets;
using Vela.Core;

namespace Vela.AwAUI.Models;

/// <summary>依据系统路由预览本机 IPv4, 不发送探测数据, 构建双方一致的手动路径.</summary>
internal static class SimplePeerPath
{
    /// <summary>仅对合法的数字 IPv4 读取系统选定的源地址. UDP 只设置默认端点, 不调用发送或 DNS.</summary>
    /// <param name="remote">对方 IPv4.</param>
    /// <param name="route">离屏验证时提供模拟路由查询.</param>
    /// <param name="port">首次预览用协议范围的起始端口, 提交时改用计算出的实际对方端口.</param>
    /// <returns>可用的本机地址, 没有可信源时返回空串.</returns>
    internal static string ResolveSource(
        string remote,
        Func<IPEndPoint, string?>? route = null,
        int port = 20000
    )
    {
        if (!IsAllowed(remote))
            return "";
        try
        {
            var target = new IPEndPoint(IPAddress.Parse(remote), port);
            string? local;
            if (route is not null)
                local = route(target);
            else
            {
                using var socket = new Socket(
                    AddressFamily.InterNetwork,
                    SocketType.Dgram,
                    ProtocolType.Udp
                );
                socket.Connect(target);
                local = (socket.LocalEndPoint as IPEndPoint)?.Address.ToString();
            }
            return local is not null && local != remote && IsAllowed(local) ? local : "";
        }
        catch (Exception error)
            when (error
                    is SocketException
                        or System.Security.SecurityException
                        or PlatformNotSupportedException
            )
        {
            return "";
        }
    }

    /// <summary>复用手动路径的单播地址规则, 简易入口排除回环.</summary>
    /// <param name="address">本机或对端的数字地址.</param>
    /// <returns>标准十进制单播 IPv4 且非回环.</returns>
    internal static bool IsAllowed(string address) =>
        IPAddress.TryParse(address, out var ip)
        && ip.ToString() == address
        && PeerPath.IsUnicast(ip)
        && !IPAddress.IsLoopback(ip);

    /// <summary>构造两端对称的路径, 提前提示重复和绑定冲突.</summary>
    /// <param name="local">路由选出的本机 IPv4.</param>
    /// <param name="remote">对方 IPv4.</param>
    /// <param name="existing">当前网络已有路径.</param>
    /// <param name="path">成功时生成的双端路径.</param>
    /// <param name="error">失败时可展示的说明.</param>
    /// <returns>是否可按预览添加.</returns>
    internal static bool TryCreate(
        string local,
        string remote,
        PeerPath[] existing,
        out PeerPath? path,
        out string error
    )
    {
        path = null;
        if (!IsAllowed(local) || !IsAllowed(remote) || local == remote)
        {
            error = !IsAllowed(remote)
                ? "请输入有效的非回环单播 IPv4，末段不能为 0 或 255。"
                : "无法确定可用的本机 IPv4，请检查对方地址和网络连接，或使用高级设置。";
            return false;
        }
        var port = PeerPath.SimplePort(IPAddress.Parse(local), IPAddress.Parse(remote));
        var result = new PeerPath(
            existing.FirstOrDefault()?.Local ?? "local",
            "peer-" + remote.Replace('.', '-'),
            $"udp-{port}",
            $"{local}:{port}",
            $"{remote}:{port}"
        );
        if (result.Local.Equals(result.Remote, StringComparison.OrdinalIgnoreCase))
            error = "本端标识与对端自动标识相同，请使用高级设置自定义。";
        else if (existing.Length >= 8)
            error = "最多添加 8 条路径。";
        else if (
            existing.Any(p =>
                PeerPath.Parse(p.Peer).Address.ToString() == remote
                || p.Remote.Equals(result.Remote, StringComparison.OrdinalIgnoreCase)
            )
        )
            error = "该对端已有路径, 请检查已有设备。";
        else if (
            existing.Any(p =>
                p.Bind == result.Bind
                || p.Path.Equals(result.Path, StringComparison.OrdinalIgnoreCase)
            )
        )
            error = "自动端口与已有路径冲突, 请展开高级设置自定义。";
        else
        {
            result.Validate();
            path = result;
            error = "";
            return true;
        }
        return false;
    }

    /// <summary>无效输入时抛出供调用方显示的提示.</summary>
    internal static PeerPath Create(string local, string remote, PeerPath[] existing) =>
        TryCreate(local, remote, existing, out var path, out var error)
            ? path!
            : throw new InvalidDataException(error);
}
