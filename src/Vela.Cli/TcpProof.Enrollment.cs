using System.Security.Cryptography;
using Vela.Core;

namespace Vela.Cli;

/// <summary>只在首条测量前交换设备身份. 各阶段沿用 TCP 方向密钥、随机挑战、加密和设备签名.</summary>
internal sealed partial class TcpProof
{
    internal const byte NeedIdentity = 11,
        Enroll = 12,
        Identify = 13,
        Confirm = 14,
        Registered = 15;

    private PeerPath? _enrolling;
    private bool _started;

    /// <summary>已登记双方已读入原协议前导时, 继续使用该轮的剩余期限.</summary>
    internal bool MeasurementStarted => _started;

    /// <summary>校验声明中的设备及公钥. 暂存在本连接的候选只能用于确认阶段, 不授予测量权限.</summary>
    /// <param name="phase">首配请求或监听方响应.</param>
    /// <param name="body">已验证网络、方向、阶段和挑战的载荷.</param>
    /// <param name="frame">带签名的完整密文.</param>
    /// <returns>与本机、当前路径和已有登记一致的有效签名.</returns>
    private bool VerifyIdentity(byte phase, ReadOnlySpan<byte> body, ReadOnlySpan<byte> frame)
    {
        var id = new Guid(body[12..28]);
        var target = new Guid(body[28..44]);
        var key = body[44..];
        if (
            _enrolling is null
            || id == Guid.Empty
            || id == device
            || key.SequenceEqual(identity.PublicKey)
            || _enrolling.ExpectedId is Guid expected && expected != id
            || target != device
                && !(phase == Enroll && target == Guid.Empty && _enrolling.ExpectedId is null)
            || _peer is not null && (_peer.Device != id || !key.SequenceEqual(_peer.PublicKey))
            || !RoamingStore.Verify(key, frame)
        )
            return false;
        _peer ??= new(_enrolling, id, key.ToArray(), null);
        return true;
    }

    /// <summary>本端或对端缺少登记时交换签名声明, 再签署对方的编号、公钥和新挑战. 回执丢失可在新连接按原公钥补齐.</summary>
    /// <param name="stream">本连接唯一的有界读写流.</param>
    /// <param name="dial">是否为拨号方.</param>
    /// <param name="path">当前允许登记的手工路径或限时推荐专口.</param>
    /// <param name="allowed">检查本轮发现许可仍有效.</param>
    /// <param name="register">应答前无副作用预检, 完成后重新核实并固定不可替换的身份.</param>
    /// <param name="token">覆盖整个首配阶段的期限.</param>
    /// <returns>可继续原协议测量的对端, 失败时为空.</returns>
    internal async Task<RoamingPeer?> StartAsync(
        Stream stream,
        bool dial,
        PeerPath path,
        Func<bool> allowed,
        Func<RoamingPeer, bool, bool> register,
        CancellationToken token
    )
    {
        if (device == Guid.Empty || !allowed())
            return null;
        _enrolling = path;
        if (dial)
        {
            try
            {
                await ReadAsync(stream, Hello, token);
                _started = _peer is not null;
            }
            catch (AuthenticationTagMismatchException)
            {
                // 已登记的拨号方也能向尚未收到最后回执的监听方证明原身份.
                await ReadAsync(stream, NeedIdentity, token, HelloSize);
            }
            if (!_started)
            {
                if (!allowed())
                    return null;
                await stream.WriteAsync(Write(Enroll), token);
                if (!await ReadAsync(stream, Identify, token) || !register(_peer!, false))
                    return null;
                await stream.WriteAsync(Write(Confirm), token);
                if (!await ReadAsync(stream, Registered, token) || !register(_peer!, true))
                    return null;
            }
        }
        else
        {
            await stream.WriteAsync(Write(_peer is null ? NeedIdentity : Hello), token);
            int prefix = 0;
            if (_peer is not null)
            {
                try
                {
                    if (!await ReadAsync(stream, Offer, token))
                        return null;
                    _started = true;
                }
                catch (AuthenticationTagMismatchException)
                {
                    // 原版与名称扩展均未匹配. 只补读首配多出的固定长度, 仍须完整认证.
                    prefix = ProofSize;
                }
            }
            if (!_started)
            {
                if (!await ReadAsync(stream, Enroll, token, prefix) || !register(_peer!, false))
                    return null;
                await stream.WriteAsync(Write(Identify), token);
                if (!await ReadAsync(stream, Confirm, token) || !register(_peer!, true))
                    return null;
                await stream.WriteAsync(Write(Registered), token);
            }
        }
        _enrolling = null;
        return _peer;
    }
}
