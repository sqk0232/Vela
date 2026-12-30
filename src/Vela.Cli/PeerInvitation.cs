using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Vela.Core;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Vela.Cli;

/// <summary>共享入口的限时邀请. 地址来自实际数据包, 专属端口由双方独立计算.</summary>
internal static class PeerInvitation
{
    /// <summary>完整双向验证的结果. 临时 TCP 只交还签名身份, 不修改正式记录.</summary>
    /// <param name="At">单调时刻, 零表示未完成.</param>
    /// <param name="Peer">已在专口完成签名挑战的对端.</param>
    /// <param name="Source">仅在仍是原介绍会话与同一授权代次时有效.</param>
    internal readonly record struct Verification(
        long At,
        RoamingPeer? Peer = null,
        Func<bool>? Source = null
    );

    internal const int Port = 48971;
    internal const int Size = 12 + 24 + 16;
    internal const int LifetimeSeconds = 60;

    /// <summary>只允许用户已保存的简易直连发起邀请. 映射、推荐和自动保存的反向路径均不发起.</summary>
    /// <param name="path">当前固定路径.</param>
    /// <returns>是否符合已发布的简易路径格式.</returns>
    internal static bool Eligible(PeerPath path)
    {
        if (path.Advertise is not null || path.ExpectedId is not null)
            return false;
        var from = PeerPath.Parse(path.Bind);
        var to = PeerPath.Parse(path.Peer);
        return !from.Address.Equals(to.Address)
            && from.Port == to.Port
            && path.Path == $"udp-{from.Port}"
            && from.Port == PeerPath.SimplePort(from.Address, to.Address);
    }

    /// <summary>认证数据固定为线上源和目的地址, NAT 改写地址或转发给第三方均无法通过.</summary>
    /// <param name="from">发起方实际绑定.</param>
    /// <param name="to">监听端实际收件地址.</param>
    /// <returns>两个 IPv4 地址的网络字节序.</returns>
    private static byte[] Addresses(IPAddress from, IPAddress to) =>
        [.. from.GetAddressBytes(), .. to.GetAddressBytes()];

    /// <summary>仅在已配置的对端地址发送. 网络专用邀请密钥与质量帧方向密钥分离.</summary>
    /// <param name="key">邀请专用派生值.</param>
    /// <param name="device">本机随机设备标识.</param>
    /// <param name="from">本机实际绑定.</param>
    /// <param name="to">已授权的直连 IP.</param>
    /// <param name="seconds">发出时的 Unix 秒数.</param>
    /// <returns>随机 nonce、加密时间和设备标识、完整 GCM 标签.</returns>
    internal static byte[] Create(
        ReadOnlySpan<byte> key,
        Guid device,
        IPAddress from,
        IPAddress to,
        long seconds
    )
    {
        Span<byte> body = stackalloc byte[24];
        WriteInt64LittleEndian(body, seconds);
        device.TryWriteBytes(body[8..]);
        var frame = new byte[Size];
        var nonce = frame.AsSpan(0, 12);
        RandomNumberGenerator.Fill(nonce);
        using var cipher = new AesGcm(key, 16);
        cipher.Encrypt(nonce, body, frame.AsSpan(12, 24), frame.AsSpan(36), Addresses(from, to));
        return frame;
    }

    /// <summary>只在固定格式和地址通过后尝试解密. 不因失败分配临时路径或回包.</summary>
    /// <param name="key">本网络的邀请密钥.</param>
    /// <param name="packet">实际长度的数据报.</param>
    /// <param name="from">系统报告的源地址.</param>
    /// <param name="to">系统报告的目的地址.</param>
    /// <param name="now">当前 Unix 秒数.</param>
    /// <returns>通过时效和认证的候选标识, 无效返回空标识.</returns>
    internal static Guid Open(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> packet,
        IPAddress from,
        IPAddress to,
        long now
    )
    {
        if (
            packet.Length != Size
            || from.Equals(to)
            || !PeerPath.IsUnicast(from)
            || !PeerPath.IsUnicast(to)
            || IPAddress.IsLoopback(from) != IPAddress.IsLoopback(to)
        )
            return Guid.Empty;
        Span<byte> body = stackalloc byte[24];
        try
        {
            using var cipher = new AesGcm(key, 16);
            cipher.Decrypt(packet[..12], packet[12..36], packet[36..], body, Addresses(from, to));
        }
        catch (AuthenticationTagMismatchException)
        {
            return Guid.Empty;
        }
        var time = ReadInt64LittleEndian(body);
        return time >= now - LifetimeSeconds && time <= now + LifetimeSeconds
            ? new Guid(body[8..])
            : Guid.Empty;
    }

    /// <summary>简易入站邀请只被动应答. 临时会话不加入预览或发送推荐.</summary>
    /// <param name="path">依据实际数据报地址生成的固定路径.</param>
    /// <param name="session">全新的挑战与认证窗口, 由此方法释放.</param>
    /// <param name="expected">经过邀请认证的对方标识.</param>
    /// <param name="token">超时、退出或授权失效.</param>
    /// <returns>双向报告确认的本机单调时刻, 失败返回零.</returns>
    internal static async Task<Verification> VerifyAsync(
        PeerPath path,
        ProbeSession session,
        Guid expected,
        CancellationToken token
    )
    {
        using (session)
        using (
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
        )
        {
            try
            {
                socket.ExclusiveAddressUse = true;
                socket.ReceiveBufferSize = 8192;
                socket.Bind(PeerPath.Parse(path.Bind));
                socket.Connect(PeerPath.Parse(path.Peer));
                var frame = new byte[ProbeSession.FrameSize + 1];
                long nextReply = 0;
                while (!token.IsCancellationRequested)
                {
                    var count = await socket.ReceiveAsync(frame, SocketFlags.None, token);
                    var now = PeerLink.Now;
                    var previous = session.ProgressAt;
                    session.Discovery.Update(true, []);
                    session.Accept(frame.AsSpan(0, count), now, 1);
                    if (session.Connected)
                    {
                        var peer = session.Neighbor(now, 1);
                        return peer.Consent && peer.Direct == expected ? new(now) : default;
                    }
                    if (now >= nextReply && session.ProgressAt > previous)
                    {
                        // 正式保存前不宣布同意, 防止临时链路被对方推荐.
                        session.Discovery.Update(false, []);
                        var length = session.Write(frame, now, 1);
                        if (length != 0)
                            await socket.SendAsync(
                                frame.AsMemory(0, length),
                                SocketFlags.None,
                                token
                            );
                        nextReply = now + 150_000;
                    }
                    await Task.Delay(20, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return default;
            }
            catch (SocketException)
            {
                return default;
            }
            return default;
        }
    }

    /// <summary>签名介绍要求直接验签. 普通推荐保留 UDP 回程和 TCP 原址验证, 已保存路径继续原 UDP 测量.</summary>
    /// <param name="path">本机推导并确认的专口.</param>
    /// <param name="key">当前网络凭据, 所有方向值在首次等待前派生.</param>
    /// <param name="device">本机标识.</param>
    /// <param name="incoming">只接收有效定向请求.</param>
    /// <param name="saved">本机已手动确认并保存.</param>
    /// <param name="identity">本网络的签名存储.</param>
    /// <param name="introducedKey">签名介绍提供的固定公钥. 异址首配必须直接用该公钥验签.</param>
    /// <param name="check">复核当前来源、签名存档和磁盘许可.</param>
    /// <param name="gateway">仅回环测试给 UDP 专口指定的模拟网关.</param>
    /// <param name="boundEndpoint">已保存推荐的正式路径当前实际占用的绑定.</param>
    /// <param name="lifetime">正式路径换源或关闭即撤销本次临时验证.</param>
    /// <param name="token">本次验证剩余期限.</param>
    /// <returns>符合该介绍约束的验证结果, 先取消并释放所有临时资源.</returns>
    /// <param name="source">签名认证或原回程验证时锁定的介绍来源.</param>
    internal static async Task<Verification> VerifyDirectAsync(
        PeerPath path,
        byte[] key,
        Guid device,
        bool incoming,
        bool saved,
        RoamingStore? identity,
        byte[]? introducedKey,
        Func<RoamingPeer, bool> check,
        Func<bool> source,
        IPAddress? gateway,
        string? boundEndpoint,
        CancellationToken lifetime,
        CancellationToken token
    )
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        var passive =
            !PeerPath.IsPublicEndpoint(path.Peer)
            && (
                incoming
                || path.Advertise is not null
                || PeerPath.IsPublicEndpoint(path.LocalEndpoint)
            );
        await using var tcp =
            identity is null
            || gateway is not null && !IPAddress.IsLoopback(PeerPath.Parse(path.Peer).Address)
                ? null
                : new TcpBackup(
                    path,
                    key,
                    device,
                    identity,
                    PeerPath.Parse(boundEndpoint ?? path.Bind),
                    !passive,
                    false,
                    introducedKey: introducedKey
                );
        if (introducedKey is not null && identity is null)
            return default;
        Verification FromUdp(long at)
        {
            if (at == 0 || introducedKey is null)
                return new(at, Source: source);
            var peer = new RoamingPeer(path, path.ExpectedId!.Value, introducedKey, null);
            return check(peer) ? new(at, peer, source) : default;
        }
        var bound = saved;
        var udp = saved
            ? Task.FromResult(0L)
            : VerifySuggestionAsync(
                path,
                key,
                device,
                incoming,
                stop.Token,
                gateway,
                () => bound = true,
                introducedKey is null ? null : (identity!, introducedKey)
            );
        // 正式路径必须能够预绑定相同的本地专口. UDP 丢包和对端不可达不影响 TCP 验证.
        if (!bound || tcp is null || token.IsCancellationRequested)
            return FromUdp(await udp);
        var signed = tcp.VerifyAsync(check, stop.Token);
        try
        {
            if (await Task.WhenAny(udp, signed) == udp && await udp is > 0)
                return FromUdp(await udp);
            if (await signed is { } peer)
                return new(PeerLink.Now, peer, source);
            return FromUdp(await udp);
        }
        finally
        {
            stop.Cancel();
            await Task.WhenAll(udp, signed);
        }
    }

    /// <summary>推荐验证复用正式回程挑战和双向握手. 有公钥介绍时须再交换本次会话的签名声明.</summary>
    /// <param name="path">固定目标和预期设备.</param>
    /// <param name="key">本次网络凭据, 只在首次异步等待前派生会话.</param>
    /// <param name="device">本机设备标识.</param>
    /// <param name="incoming">只按定向邀请验证, 私网接收方可向被请求的公网目标建立出站映射.</param>
    /// <param name="token">限时和撤销.</param>
    /// <param name="loopbackGateway">只用于验证真实 UDP 改写, PeerLink 强制双端回环.</param>
    /// <returns>首次双向认证时刻或零.</returns>
    /// <param name="bound">同步确认本地专口预绑定成功. 只表示端口可用, 不是直连证据.</param>
    /// <param name="provisional">签名介绍需要的本机签名和对方预期公钥.</param>
    internal static async Task<long> VerifySuggestionAsync(
        PeerPath path,
        byte[] key,
        Guid device,
        bool incoming,
        CancellationToken token,
        IPAddress? loopbackGateway = null,
        Action? bound = null,
        (RoamingStore Signer, byte[] Key)? provisional = null
    )
    {
        try
        {
            await using var link = new PeerLink(
                path,
                key,
                1,
                Guid.NewGuid(),
                static _ => { },
                device,
                static () => { },
                loopbackGateway,
                passive: incoming && !PeerPath.IsPublicEndpoint(path.Peer),
                provisional: provisional
            );
            bound?.Invoke();
            link.Advertise(true, []);
            link.Start();
            while (!token.IsCancellationRequested)
            {
                link.Pulse();
                var peer = link.Neighbor();
                if (peer.Direct != Guid.Empty)
                {
                    if (!peer.Consent || peer.Direct != path.ExpectedId)
                        return 0;
                    if (provisional is null || link.ProvisionalVerified)
                        return PeerLink.Now;
                }
                await Task.Delay(ProbeSession.IntervalMs, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return 0;
        }
        catch (SocketException)
        {
            return 0;
        }
        return 0;
    }
}
