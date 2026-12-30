using System.Net;
using Vela.Core;

namespace Vela.Cli;

/// <summary>设备公钥只在当前已双向认证且允许发现的会话内首次登记. 额外帧长度与原协议互斥.</summary>
internal sealed partial class ProbeSession
{
    internal const int SignedProofSize = ProofSize + 64;
    internal const int EnrollmentSize = 36 + 48 + 91 + 64;
    private readonly RoamingStore? _roaming;
    private readonly PeerPath _path;
    private RoamingPeer? _pin;
    private int _announcements;
    private long _announceAt;
    private long _verifyAt;
    private Guid _promotedPeer;
    private Guid _provisionalPeer;
    private Guid _unverifiedPeer;

    /// <summary>另一入口完成公钥登记时, 保留本入口尚未验签的会话限制, 不让旧测量继承新身份.</summary>
    internal void KeepUnverifiedPeer()
    {
        if (_peer != Guid.Empty && _provisionalPeer != _peer)
            _unverifiedPeer = _peer;
    }

    /// <summary>待验证推荐在本 UDP 会话核实设备签名前, 只允许交换握手和签名, 不发布质量或推荐.</summary>
    internal bool AwaitingKey =>
        _recommended
        && (_provisionalPeer == default || _provisionalPeer != _peer)
        && (
            _peer != Guid.Empty && _unverifiedPeer == _peer
            || _roaming?.RequiresProof(_path) == true
        );

    /// <summary>临时推荐专口只使用本机签名与介绍公钥进行直接验证, 不读写任何正式登记.</summary>
    internal (RoamingStore Signer, byte[] Key)? Provisional { get; init; }

    /// <summary>本次会话已收到匹配挑战和介绍公钥的直接签名, 并发送过自己的签名声明.</summary>
    internal bool ProvisionalVerified =>
        _provisionalPeer != default && _provisionalPeer == _peer && _announcements != 0;

    /// <summary>已固定设备身份的双方使用签名回程证据, 未升级推荐继续使用原有格式.</summary>
    internal int ReturnProofSize => _pin is null ? ProofSize : SignedProofSize;

    /// <summary>签名交换仅依赖双向新鲜进展和双方许可, 不要求已通过该次交换.</summary>
    /// <param name="now">本机单调时刻.</param>
    /// <param name="maxAge">策略有效期.</param>
    /// <returns>已具备交换签名声明的条件.</returns>
    private bool EnrollmentReady(long now, int maxAge) =>
        HasReports(now, Math.Min(2, maxAge)) && _remoteDevice != Guid.Empty && Discovery.Sharing;

    /// <summary>在正式或临时会话中有限次发送本机签名公钥, 会话标识随机且必须双向匹配.</summary>
    /// <param name="packet">签名声明缓冲.</param>
    /// <param name="now">单调时刻.</param>
    /// <param name="maxAge">报告有效期.</param>
    /// <returns>当前允许发送有效签名声明.</returns>
    internal bool WriteEnrollment(Span<byte> packet, long now, int maxAge)
    {
        var signer = Provisional?.Signer ?? _roaming;
        if (
            signer is null
            || _announcements >= 3
            || now < _announceAt
            || !EnrollmentReady(now, maxAge)
        )
            return false;
        Span<byte> body = stackalloc byte[48 + 91];
        _id.TryWriteBytes(body);
        _peer.TryWriteBytes(body[16..]);
        _device.TryWriteBytes(body[32..]);
        signer.PublicKey.CopyTo(body[48..]);
        Seal(packet[..(EnrollmentSize - 64)], body);
        signer.Sign(packet[..(EnrollmentSize - 64)], packet[(EnrollmentSize - 64)..EnrollmentSize]);
        _announcements++;
        _announceAt = now + 1_000_000;
        return true;
    }

    /// <summary>验证当前回程和对方签名. 临时会话只核对介绍公钥, 不改变任何正式登记.</summary>
    /// <param name="packet">对端的签名声明.</param>
    /// <param name="now">单调时刻.</param>
    /// <param name="maxAge">报告有效期.</param>
    /// <returns>本轮已核对设备签名和会话.</returns>
    internal bool ReadEnrollment(ReadOnlySpan<byte> packet, long now, int maxAge)
    {
        if (
            _roaming is null && Provisional is null
            || _pin is not null && !AwaitingKey
            || packet.Length != EnrollmentSize
            || now < _verifyAt
            || !EnrollmentReady(now, maxAge)
        )
            return false;
        _verifyAt = now + 200_000;
        Span<byte> body = stackalloc byte[48 + 91];
        if (
            !Open(packet[..^64], body)
            || new Guid(body[..16]) != _peer
            || new Guid(body[16..32]) != _id
            || new Guid(body[32..48]) != _remoteDevice
            || !RoamingStore.Verify(body[48..], packet)
        )
            return false;
        if (Provisional is { } temporary)
        {
            if (!body[48..].SequenceEqual(temporary.Key))
                return false;
            _provisionalPeer = _peer;
            return true;
        }
        if (!_roaming!.Pin(_path, _remoteDevice, body[48..]))
            return false;
        _pin = _roaming.Find(_path);
        _provisionalPeer = _peer;
        return true;
    }

    /// <summary>只在已固定公钥验证了新鲜回程证明, 且随后重新完成双向测量时更新提示.</summary>
    internal void RememberVerifiedEndpoint(IPEndPoint source)
    {
        if (_pin is null || !Connected || _promotedPeer != _peer || _peer == Guid.Empty)
            return;
        _roaming!.Remember(_path, _pin.Device, source);
        _promotedPeer = Guid.Empty;
    }

    /// <summary>共享会话通过回程证明、双向报告及设备登记后, 记录不同的发送目标和接收来源.</summary>
    /// <param name="source">实际收件端点.</param>
    /// <param name="target">通过本次回程挑战的发件目标.</param>
    internal void RememberShared(IPEndPoint source, IPEndPoint target)
    {
        if (_pin is not null)
            _roaming!.RememberShared(_pin, source, target);
        _promotedPeer = Guid.Empty;
    }
}
