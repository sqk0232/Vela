using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Vela.Cli;

/// <summary>已约定公网身份的路径只验证回程端口. 锁定设备的推荐路径另核对实际地址. 状态随会话一同销毁.</summary>
internal sealed partial class ProbeSession
{
    // 认证长度与 76 字节短确认及最小 148 字节质量帧互斥. 正序号为挑战, 负序号为一次性回复.
    internal const int ProofSize = 72 + 36;
    private readonly Recovery? _recovery;

    /// <summary>共享端口总是验证回程, 专用端口沿用已有映射及设备权限.</summary>
    internal bool CanRecoverPort =>
        _recovery is not null && (_sharedPort || _roaming is null || !_mobile || CanRecoverAddress);

    /// <summary>一个待验证端口和固定的收发预算, 不按来源创建集合.</summary>
    private sealed class Recovery
    {
        internal long NextCheck;
        internal long NextChallenge;
        internal long NextReply;
        internal long Answered;
        internal int Port;
        internal System.Net.IPAddress? Address;
        internal Guid Peer;
        internal Guid Clock;
        internal Guid Device;
        internal long Sequence;
        internal long Until;
        internal Guid Token;
    }

    /// <summary>处理候选质量帧或独立控制帧. 不向选路或发现提交样本.</summary>
    /// <param name="packet">完整数据报.</param>
    /// <param name="port">套接字报告的来源端口.</param>
    /// <param name="alternate">与正在使用的端口不同.</param>
    /// <param name="now">本地单调微秒数.</param>
    /// <param name="maxAge">策略有效期秒数.</param>
    /// <param name="reply">一次性等长控制帧缓冲.</param>
    /// <param name="address">推荐路径必须额外绑定实际来源地址, 防止同端口跨地址回放.</param>
    /// <returns>是否发送一个控制帧, 以及能否切换到此来源端口.</returns>
    internal (bool Send, bool Promote) CheckPort(
        ReadOnlySpan<byte> packet,
        int port,
        bool alternate,
        long now,
        int maxAge,
        Span<byte> reply,
        System.Net.IPAddress? address = null
    )
    {
        // 单边登记时允许回复对方选择的证明格式. 提升仍须满足本地要求的签名和挑战.
        var answerOnly =
            (!alternate || _sharedPort)
            && _roaming is not null
            && packet.Length is ProofSize or SignedProofSize;
        if (
            !CanRecoverPort && !answerOnly
            || _recovery is not { } state
            || now < _blockedUntil
            || port is < 1024 or > 65535
            || CanRecoverAddress && address is null
        )
            return default;
        var live = _sharedPort
            ? CanConfirm(now, maxAge)
            : _authenticated && IsLive(now, _acceptedAt, maxAge);
        if (alternate && live || !AllowHandshake(now, ref state.NextCheck))
            return default;
        if (packet.Length is not (ProofSize or SignedProofSize))
        {
            if (!alternate || now < state.NextChallenge)
                return default;
            return (ReadQuality(packet, now, maxAge, port, reply, address), false);
        }

        Span<byte> frame = stackalloc byte[ProofSize - 36];
        bool signed = packet.Length == SignedProofSize;
        if (
            packet.Length != ReturnProofSize && !answerOnly
            || !Open(packet[..ProofSize], frame)
            || signed && _pin is not null && !RoamingStore.Verify(_pin.PublicKey, packet)
        )
            return default;
        var peer = new Guid(frame[..16]);
        var device = new Guid(frame[32..48]);
        var token = new Guid(frame[48..64]);
        var sequence = ReadInt64LittleEndian(frame[64..]);
        if (
            new Guid(frame[16..32]) != _id
            || peer == Guid.Empty
            || peer == _id
            || device == Guid.Empty
            || device == _device
            || _expected.HasValue && device != _expected.Value
            || Inviter != Guid.Empty && Inviter != device
            || _pin is not null && _pin.Device != device
            || token == Guid.Empty
            || _remoteDevice != Guid.Empty && device != _remoteDevice
            || live && peer != _peer
        )
            return default;

        if (sequence > 0)
        {
            // 只回显针对自己本轮会话近期实发序号的挑战, 不应答重放或已过期的旧探测.
            if (
                now < state.NextReply
                || sequence <= state.Answered
                || sequence > _sent
                || _sent - sequence >= _sentAt.Length
                || !IsLive(now, _sentAt[sequence % _sentAt.Length], maxAge)
            )
                return default;
            state.Answered = sequence;
            state.NextReply = now + IntervalMs * 1000;
            WriteProof(reply, peer, token, -sequence, signed);
            return (true, false);
        }

        if (
            !alternate
            || packet.Length != ReturnProofSize
            || state.Port != port
            || (_sharedPort || CanRecoverAddress) && !Equals(address, state.Address)
            || now > state.Until
            || token != state.Token
            || peer != state.Peer
            || sequence != -state.Sequence
            || state.Device != Guid.Empty && device != state.Device
            || peer == _peer && state.Sequence <= _highest
        )
            return default;
        state.Token = Guid.Empty;
        Discovery.Clear();
        BeginHandshake(peer, state.Clock, state.Sequence, now);
        if (_sharedPort || _mobile && _pin is not null)
            _promotedPeer = peer;
        return (false, true);
    }

    /// <summary>同一来源连续出现两次已认证且递进的质量帧才探测. 只有一个在途挑战, 超时后须取得新序号.</summary>
    /// <param name="peer">远端会话标识.</param>
    /// <param name="clock">远端测量时钟.</param>
    /// <param name="device">报文携带的可选设备标识.</param>
    /// <param name="sequence">远端质量帧序号.</param>
    /// <param name="port">待验证端口.</param>
    /// <param name="now">单调微秒数.</param>
    /// <param name="reply">挑战帧缓冲.</param>
    /// <param name="address">已通过认证的候选实际地址.</param>
    /// <returns>本次是否可发送一个挑战.</returns>
    private bool TryChallenge(
        Guid peer,
        Guid clock,
        Guid device,
        long sequence,
        int port,
        long now,
        Span<byte> reply,
        System.Net.IPAddress? address
    )
    {
        var state = _recovery!;
        if (
            peer == _id
            || peer == _peer && (sequence <= _highest || clock != _peerClock)
            || device != Guid.Empty && _remoteDevice != Guid.Empty && device != _remoteDevice
            || peer == state.Peer && sequence <= state.Sequence
        )
            return false;
        bool ready =
            peer == state.Peer
            && clock == state.Clock
            && port == state.Port
            && ((!_sharedPort && !CanRecoverAddress) || Equals(state.Address, address))
            && now <= state.Until
            && (state.Device == Guid.Empty || device == Guid.Empty || state.Device == device);
        state.Peer = peer;
        state.Clock = clock;
        state.Port = port;
        state.Address = address;
        state.Device = device;
        state.Sequence = sequence;
        state.Until = now + SilenceUs;
        state.Token = Guid.Empty;
        if (!ready)
            return false;
        state.NextChallenge = state.Until;
        state.Token = new Guid(RandomNumberGenerator.GetBytes(16));
        WriteProof(reply, peer, state.Token, sequence, _pin is not null);
        return true;
    }

    /// <summary>复用方向密钥和原有认证封装, 不附带测量或推荐.</summary>
    /// <param name="packet">加密输出缓冲.</param>
    /// <param name="peer">目标会话.</param>
    /// <param name="token">本次随机挑战.</param>
    /// <param name="sequence">正数挑战序号或其相反数回复.</param>
    /// <param name="signed">是否附加本机设备签名.</param>
    private void WriteProof(Span<byte> packet, Guid peer, Guid token, long sequence, bool signed)
    {
        Span<byte> frame = stackalloc byte[ProofSize - 36];
        _id.TryWriteBytes(frame);
        peer.TryWriteBytes(frame[16..]);
        _device.TryWriteBytes(frame[32..]);
        token.TryWriteBytes(frame[48..]);
        WriteInt64LittleEndian(frame[64..], sequence);
        Seal(packet[..ProofSize], frame);
        if (signed)
            _roaming!.Sign(packet[..ProofSize], packet[ProofSize..SignedProofSize]);
    }
}
