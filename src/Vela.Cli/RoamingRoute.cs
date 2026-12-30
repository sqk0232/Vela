using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Vela.Core;

namespace Vela.Cli;

/// <summary>私网换址需要本机有明确路由. 第三方转交的局域网候选只允许实际绑定的同一子网.</summary>
internal static partial class RoamingRoute
{
    /// <summary>用未绑定的 IPv4 UDP 套接字询问系统的默认出站源, 不发出数据报.</summary>
    /// <param name="peer">待验证的精确目标.</param>
    /// <returns>系统选中的本地源地址, 无法路由时为空.</returns>
    internal static IPAddress? SourceFor(IPEndPoint peer)
    {
        try
        {
            using var route = new Socket(
                AddressFamily.InterNetwork,
                SocketType.Dgram,
                ProtocolType.Udp
            );
            route.Connect(peer);
            return (route.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    // MIB_IPFORWARDROW 为 14 个 DWORD, 前两项分别为目标与掩码, 均保持网络字节序.
    [StructLayout(LayoutKind.Sequential, Size = 56)]
    private struct RouteRow
    {
        internal uint Destination;
        internal uint Mask;
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetBestRoute(uint destination, uint source, out RouteRow row);

    /// <summary>只有已固定的精确私网目标允许显式专线路由, 从不把默认路由当成私网证据.</summary>
    /// <param name="source">系统为当前路径选择的源地址.</param>
    /// <param name="peer">已校验的对端候选.</param>
    /// <param name="saved">是原授权端点或已签名回程端点.</param>
    /// <returns>可在本机明确的目的范围内验证.</returns>
    internal static bool Allows(IPAddress source, IPEndPoint peer, bool saved)
    {
        if (!PeerPath.IsUnicast(peer.Address) || source.Equals(peer.Address))
            return false;
        if (IPAddress.IsLoopback(source) || IPAddress.IsLoopback(peer.Address))
            return IPAddress.IsLoopback(source) && IPAddress.IsLoopback(peer.Address);
        if (PeerPath.IsPublicEndpoint(peer.ToString()))
            return true;
        var from = source.GetAddressBytes();
        var to = peer.Address.GetAddressBytes();
        if (
            saved
            && OperatingSystem.IsWindows()
            && GetBestRoute(BitConverter.ToUInt32(to), BitConverter.ToUInt32(from), out var row)
                == 0
        )
            return row.Mask != 0
                && row.Destination != 0
                && (row.Mask & BitConverter.ToUInt32(to)) == row.Destination;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                foreach (var address in nic.GetIPProperties().UnicastAddresses)
                {
                    if (!source.Equals(address.Address) || address.PrefixLength is <= 0 or >= 32)
                        continue;
                    var mask = BitConverter.ToUInt32(address.IPv4Mask.GetAddressBytes());
                    var target = BitConverter.ToUInt32(to);
                    if (
                        (target & mask) == (BitConverter.ToUInt32(from) & mask)
                        && (
                            address.PrefixLength == 31
                            || (target & ~mask) != 0 && (target & ~mask) != ~mask
                        )
                    )
                        return true;
                }
            }
        }
        catch (NetworkInformationException)
        {
            // 无法核对源接口时不使用未经验证的私网线索.
        }
        return false;
    }
}
