using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Vela.Core;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Vela.Cli;

/// <summary>固定端点间的认证心跳. 常规握手失败只限制本路径, 所有状态在单条路径锁内更新.</summary>
internal sealed partial class ProbeSession : IDisposable
{
    private const int BodySize = 284;
    internal const int FrameSize = BodySize + 36;
    internal const int BaseSize = 112 + 36;
    internal const int ConfirmSize = 40 + 36;
    internal const int IntervalMs = 200;
    private const long Second = 1_000_000;
    private const int FailureLimit = 5;
    private const long FailureWindowUs = 30 * Second;
    private const long BlockUs = 60 * Second;
    private const int HandshakeBurst = 5;
    private const long HandshakeStepUs = Second / 10;
    private long _nextHandshake;

    // 只在首次认证失败时分配, 最多记录阈值前的四个外层随机数, 不保存凭据或报文.
    private (long At, ulong Prefix, uint Suffix)[]? _failures;
    private int _failureCount;
    private long _blockedUntil;

    // 容忍连续五个探测周期没有进展, 另给一个周期的调度与网络抖动余量.
    private const long SilenceUs = 6L * IntervalMs * 1000;
    private const long ProbeGraceUs = 30 * Second;
    private long _regularUntil;
    private long _nextBurst;
    private int _burstRemaining;
    private bool _alternate = true;
    private readonly byte[] _sendKey;
    private readonly byte[] _receiveKey;
    private readonly AesGcm _seal;
    private readonly AesGcm _open;
    private readonly Guid _clock;
    private readonly Guid _device;
    private readonly Guid? _expected;
    private Guid _remoteDevice;
    private Guid _peerClock;
    private readonly Guid _id = new(RandomNumberGenerator.GetBytes(16));
    private readonly ReceiveWindow _window = new();
    private readonly long[] _sentAt = new long[32];
    private readonly long _started;
    private Guid _peer;
    private (Guid Id, long Highest) _previousPeer;
    private long _challengeAfter;
    private long _sent;
    private long _highest;
    private long _highestAt;
    private long _acceptedAt;
    private long _ack;
    private long _withdrawAt;
    private long _reportedSequence;
    private long _reportAt;
    private Guid _reportedPeer;
    private int _recoveryReports = ReceiveWindow.Capacity;
    private double _rtt;
    private Metrics _outbound;
    private bool _authenticated;
    private long _highestSent;
    private long _outage;
    private long _downAt;
    private bool _pendingDown;
    private long _lastConfirmed;
    private int _incomingRecovery = ReceiveWindow.Capacity;
    private (long Since, long After, bool Waiting) _outgoingCheck;
    private (long Since, long After, bool Waiting) _incomingCheck;

    /// <summary>故障时未能证明备用有效, 后续常规轮次也不得复用旧质量窗口.</summary>
    /// <param name="since">故障复核的起点.</param>
    /// <param name="now">故障撤销时刻.</param>
    /// <param name="send">是否限制出向.</param>
    /// <param name="receive">是否限制入向.</param>
    internal void RequireConfirmation(long since, long now, bool send, bool receive)
    {
        // Windows 两次唤醒可能相隔约 31 ms. 仅在实际复核跨度足够时放到 32 ms, 仍需后半段的回复.
        var after = now - Math.Clamp((now - since) / 2, 24_000, 32_000);
        var waiting = !Verified(since, after);
        if (send)
        {
            _outgoingCheck = (since, after, waiting);
        }
        if (receive)
        {
            _incomingCheck = (since, after, waiting);
        }
    }

    /// <summary>只在待复核方向首次获得合格确认时唤醒调度器. 此提示不替代实际选路时的重新采样.</summary>
    /// <param name="now">收包时的单调微秒数.</param>
    /// <returns>至少一个方向在备用重查期内获得新证据.</returns>
    internal bool TakeConfirmation(long now)
    {
        // 两个方向可以在不同轮次撤销. 同一回复同时满足两者时只唤醒一次.
        return Take(ref _outgoingCheck) | Take(ref _incomingCheck);

        bool Take(ref (long Since, long After, bool Waiting) check)
        {
            if (!check.Waiting)
            {
                return false;
            }
            if (now - check.Since > SilenceUs)
            {
                check.Waiting = false;
                return false;
            }
            if (!Verified(check.Since, check.After))
            {
                return false;
            }
            check.Waiting = false;
            return true;
        }
    }

    /// <summary>只处理操作系统明确报告的本地网络不可用. 同一次中断只唤醒一次, 直到收到中断后的双向确认.</summary>
    /// <param name="error">套接字错误码.</param>
    /// <param name="now">本地时刻.</param>
    /// <returns>是否有新的断链通知.</returns>
    internal bool ReportError(SocketError error, long now)
    {
        if (
            error != SocketError.NetworkDown
            || !_authenticated
            || _downAt != 0 && !Verified(_downAt)
        )
        {
            return false;
        }
        _downAt = now;
        _pendingDown = true;
        return true;
    }

    /// <summary>只消费一次当前会话的明确断链通知, 忽略调度前已经获得新确认的旧事件.</summary>
    /// <returns>是否撤销本路径.</returns>
    internal bool TakeDown()
    {
        if (!_pendingDown)
        {
            return false;
        }
        _pendingDown = false;
        if (Verified(_downAt))
        {
            return false;
        }
        Withdraw(_downAt, true, true);
        return true;
    }

    /// <summary>当前认证会话的独立挑战状态.</summary>
    internal FastProbe Fast { get; private set; } = new();

    /// <summary>复核期内新鲜的入向进展, 只接受通过当前会话验证的消息.</summary>
    internal long LastIncoming { get; private set; }

    /// <summary>只有复核开始后发出的探测获得确认才算备用可达.</summary>
    /// <param name="since">首个未确认的主路挑战时刻.</param>
    /// <param name="after">最早可接受的确认接收时间.</param>
    /// <returns>备用路径是否有双向证据.</returns>
    internal bool Verified(long since, long after = 0) =>
        _lastConfirmed >= since && _reportAt >= after || Fast.Verified(since, after);

    /// <summary>故障后冻结对应方向, 等待足量新质量样本, 不改变发现授权.</summary>
    /// <param name="now">故障时刻.</param>
    /// <param name="outgoing">是否撤销出向.</param>
    /// <param name="incoming">是否撤销入向.</param>
    internal void Withdraw(long now, bool outgoing, bool incoming)
    {
        ResetSharing();
        if (outgoing)
        {
            _outage = now;
            _recoveryReports = 0;
        }
        if (incoming)
        {
            _incomingRecovery = 0;
        }
    }

    /// <summary>仅在首次获得可用的双向认证报告或失效恢复后置位一次.</summary>
    internal bool Connected { get; private set; }

    /// <summary>首次收到认证帧或最高序号前进的本地时刻. 临时入站验证只据此允许一次回包.</summary>
    internal long ProgressAt => _highestAt;

    /// <summary>本条已认证链路的发现状态.</summary>
    internal Discovery Discovery { get; } = new();

    /// <summary>关闭后迅速重开时, 等对方确认至少一个撤回帧, 再接收新一轮推荐.</summary>
    /// <param name="enabled">本网络当前许可.</param>
    /// <param name="offers">本轮可以介绍的直接邻居.</param>
    internal void UpdateDiscovery(bool enabled, Discovery.Neighbor[] offers)
    {
        if (!enabled && _roaming is not null && Discovery.Sharing)
            _withdrawAt = _sent + 1;
        Discovery.Update(enabled, offers);
    }

    /// <summary>本帧首次通过双向认证后需交由同网直连处理的事件, 不在路径锁内回调.</summary>
    private Discovery.Signal? _receivedSignal;

    /// <summary>仅提取一次新事件, 旧帧、回程验证及短确认不会重新触发.</summary>
    /// <returns>当前双向报告中的事件.</returns>
    internal Discovery.Signal? TakeSignal()
    {
        var signal = _receivedSignal;
        _receivedSignal = null;
        return signal;
    }

    private readonly bool _recommended;
    private readonly bool _mobile;
    private readonly bool _sharedPort;

    /// <summary>共用端口与专用端口分别握手, 同一条授权的认证失败限制仍同时生效.</summary>
    /// <param name="now">当前单调微秒数.</param>
    /// <returns>是否仍在禁止收发期.</returns>
    internal bool Blocked(long now) => now < _blockedUntil;

    /// <summary>另一传输端口可能刚完成登记, 处理认证前同步同一条路径不可替换的公钥.</summary>
    internal void RefreshPin() => _pin ??= _roaming?.Find(_path);

    /// <summary>监听实例释放后保留已见最高序号, 撤销双向证据及尚未完成的回程挑战.</summary>
    internal void DetachShared()
    {
        _authenticated = false;
        _ack = 0;
        _lastConfirmed = LastIncoming = 0;
        _promotedPeer = Guid.Empty;
        _recovery!.Token = Guid.Empty;
        Fast.Disarm();
        ResetSharing();
        Discovery.Clear();
    }

    /// <summary>已登记的手填固定路径仍保持原地址边界. 只有简易及推荐允许换址.</summary>
    internal bool CanRecoverAddress => _recommended || _mobile && _pin is not null;

    /// <summary>已接受简易邀请的设备. 对方自愿发送身份时核对, 保留关闭发现时的匿名测量.</summary>
    internal Guid Inviter { get; init; }

    /// <summary>受限或待核对推荐公钥的路径不可用于发现. 其余路径要求最近两秒内有双向进展.</summary>
    /// <param name="now">单调时钟微秒数.</param>
    /// <param name="maxAge">策略有效期.</param>
    /// <param name="saved">是否为已确认设备获取本会话的显示名和限时恢复信息.</param>
    /// <returns>双向认证有效的临时邻居.</returns>
    internal Discovery.View Neighbor(long now, int maxAge, bool saved = false)
    {
        var limit = Math.Min(2, maxAge) * Second;
        return
            !AwaitingKey
            && now >= _blockedUntil
            && _authenticated
            && _ack > 0
            && now - _acceptedAt <= limit
            && now - _reportAt <= limit
            ? Discovery.Snapshot(_remoteDevice, saved)
            : new(Guid.Empty, false, []);
    }

    /// <summary>用联合凭据绑定双方约定的固定端点和方向, 映射仅替换本端线上身份, 不改变实际绑定.</summary>
    /// <param name="path">固定配置.</param>
    /// <param name="secret">网络联合凭据.</param>
    /// <param name="now">本地单调时钟微秒数.</param>
    /// <param name="clock">本进程测量时钟标识.</param>
    /// <param name="device">本地设备标识.</param>
    /// <param name="roaming">仅正式保存的路径接收此网络的设备签名配置.</param>
    /// <param name="mobile">允许原简易和推荐路径换址, 手填路径仅登记身份用于介绍.</param>
    /// <param name="sharedPort">共享端口的独立会话要求每个实际来源先通过回程挑战.</param>
    internal ProbeSession(
        PeerPath path,
        ReadOnlySpan<byte> secret,
        long now,
        Guid clock,
        Guid device,
        RoamingStore? roaming = null,
        bool mobile = true,
        bool sharedPort = false
    )
    {
        path.Validate();
        _path = path;
        _roaming = roaming;
        _mobile = mobile;
        _sharedPort = sharedPort;
        _pin = roaming?.Find(path);
        if (secret.Length != 32)
        {
            throw new InvalidDataException("密钥长度不符.");
        }
        _started = now;
        _regularUntil = now + ProbeGraceUs;
        _clock = clock;
        _device = device;
        _expected = path.ExpectedId;
        _recommended =
            _expected is Guid id
            && id != Guid.Empty
            && path.Path == "auto-" + id.ToString("N")[..16];
        if (
            sharedPort
            || CanRecoverAddress
            || roaming is not null && mobile
            || path.Advertise is not null
                && _expected is null
                && PeerPath.IsPublicEndpoint(path.Peer)
        )
        {
            _recovery = new();
        }
        var local = path.LocalEndpoint;
        _sendKey = HMACSHA256.HashData(
            secret,
            Encoding.ASCII.GetBytes($"Vela1|screen|{local}|{path.Peer}")
        );
        _receiveKey = HMACSHA256.HashData(
            secret,
            Encoding.ASCII.GetBytes($"Vela1|screen|{path.Peer}|{local}")
        );
        _seal = Cipher(secret, local, path.Peer);
        _open = Cipher(secret, path.Peer, local);
    }

    /// <summary>按方向派生独立的认证加密密钥, 与短筛选标签密钥隔离.</summary>
    /// <param name="secret">本机派生的网络凭据.</param>
    /// <param name="from">发送地址.</param>
    /// <param name="to">接收地址.</param>
    /// <returns>标准 AES-GCM 实例.</returns>
    private static AesGcm Cipher(ReadOnlySpan<byte> secret, string from, string to)
    {
        var key = HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes($"Vela1|aead|{from}|{to}"));
        try
        {
            return new AesGcm(key, 16);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>只限速本路径的主动质量帧. 长期静默后每 3 秒连发 3 帧, 让同一来源有机会通过递增序号检查.</summary>
    /// <param name="now">本次调度的单调微秒数.</param>
    /// <param name="alternate">低频时按整组交替选择候选, 避免与原轮试周期同步. 正常节拍返回空值.</param>
    /// <returns>本轮是否应生成质量帧.</returns>
    internal bool TryScheduleProbe(long now, out bool? alternate)
    {
        alternate = null;
        if (now < _blockedUntil)
            return false;
        if (now < _regularUntil)
        {
            _nextBurst = 0;
            return true;
        }
        if (now >= _nextBurst)
        {
            _alternate = !_alternate;
            _nextBurst = now + 3 * Second;
            _burstRemaining = 3;
        }
        if (_burstRemaining == 0)
            return false;
        _burstRemaining--;
        alternate = _alternate;
        return true;
    }

    /// <summary>受限期间不生成帧. 验证介绍公钥前只发送握手进展和许可, 不发送推荐.</summary>
    /// <param name="packet">定长发送缓冲.</param>
    /// <param name="now">本地单调时钟微秒数.</param>
    /// <param name="maxAge">最新观测最长保留秒数.</param>
    /// <returns>需发送的有效字节数, 零表示跳过本轮发送.</returns>
    internal int Write(Span<byte> packet, long now, int maxAge)
    {
        if (now < _blockedUntil)
            return 0;
        Span<byte> frame = stackalloc byte[BodySize];
        frame.Clear();
        _id.TryWriteBytes(frame);
        _peer.TryWriteBytes(frame[16..]);
        WriteInt64LittleEndian(frame[32..], ++_sent);
        WriteInt64LittleEndian(frame[40..], now);
        _sentAt[_sent % _sentAt.Length] = now;
        if (_highest > 0 && _highestAt >= _blockedUntil && now - _highestAt <= maxAge * Second)
        {
            WriteInt64LittleEndian(frame[48..], _highest);
            WriteInt64LittleEndian(frame[56..], now - _highestAt);
            if (_authenticated)
            {
                var report = _window.Measure();
                WriteInt32LittleEndian(frame[64..], report.Samples);
                WriteInt32LittleEndian(frame[68..], report.Lost);
                WriteDoubleLittleEndian(frame[72..], report.RelativeMs);
                WriteDoubleLittleEndian(frame[80..], report.JitterMs);
                WriteInt64LittleEndian(frame[88..], report.MinimumUs);
            }
        }
        _clock.TryWriteBytes(frame[96..]);
        // 推荐端点的来源可能经过 NAT, 首帧即须让被动方核对邀请中的预期身份.
        if (_recommended)
            _device.TryWriteBytes(frame[112..128]);
        if (_authenticated && _acceptedAt >= _blockedUntil && now - _acceptedAt <= maxAge * Second)
        {
            // 只有前进回执才会被对方消费. 同一回执的后续质量帧只重申当前许可.
            var advancing = _highest != _reportedSequence;
            if (_ack >= _withdrawAt)
                Discovery.Write(frame[128..], advancing && !AwaitingKey);
            if (frame[128] != 0 || _expected.HasValue)
            {
                _device.TryWriteBytes(frame[112..128]);
            }
            if (advancing && _sharing is not null && CanShare(now, maxAge))
                _sharing.Write(frame, _roaming!, now, maxAge, Discovery.HasOffers);
            _reportedSequence = _highest;
        }
        var length =
            frame[128] == 0 && !_expected.HasValue ? BaseSize : BaseSize + 18 + 22 * frame[129];
        Seal(packet[..length], frame[..(length - 36)]);
        return length;
    }

    /// <summary>短帧和常规帧共用现有方向密钥与随机 nonce, 经认证的不同长度隔离消息类型.</summary>
    /// <param name="packet">准确长度的发送区.</param>
    /// <param name="frame">明文消息.</param>
    private void Seal(Span<byte> packet, ReadOnlySpan<byte> frame)
    {
        var nonce = packet[..12];
        RandomNumberGenerator.Fill(nonce);
        Span<byte> screen = stackalloc byte[32];
        HMACSHA256.HashData(_sendKey, nonce, screen);
        screen[..8].CopyTo(packet[12..20]);
        _seal.Encrypt(nonce, frame, packet[20..^16], packet[^16..], packet[..20]);
    }

    /// <summary>共享监听器只用短标签定位唯一的候选路径, 不产生认证结果或改变会话.</summary>
    /// <param name="packet">已检查最小长度的报文.</param>
    /// <returns>是否匹配本方向的短标签.</returns>
    internal bool Matches(ReadOnlySpan<byte> packet)
    {
        Span<byte> tag = stackalloc byte[32];
        HMACSHA256.HashData(_receiveKey, packet[..12], tag);
        return CryptographicOperations.FixedTimeEquals(tag[..8], packet[12..20]);
    }

    /// <summary>先筛选短标签, 再校验整帧认证标签.</summary>
    /// <param name="packet">外层长度已校验的报文.</param>
    /// <param name="frame">与密文等长的解密区.</param>
    /// <returns>是否认证成功.</returns>
    private bool Open(ReadOnlySpan<byte> packet, Span<byte> frame)
    {
        if (!Matches(packet))
        {
            return false;
        }
        try
        {
            _open.Decrypt(packet[..12], packet[20..^16], packet[^16..], frame, packet[..20]);
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }
        return true;
    }

    /// <summary>仅在既有双向认证有效期内生成一次挑战或一次等长回复.</summary>
    /// <param name="packet">短帧缓冲.</param>
    /// <param name="now">单调时刻.</param>
    /// <param name="maxAge">策略有效期秒数.</param>
    /// <param name="reply">为零时发起挑战, 否则为刚接受的对端请求序号.</param>
    /// <returns>是否生成短帧.</returns>
    internal bool WriteConfirm(Span<byte> packet, long now, int maxAge, long reply = 0)
    {
        if (!CanConfirm(now, maxAge))
        {
            return false;
        }
        Span<byte> frame = stackalloc byte[40];
        _id.TryWriteBytes(frame);
        _peer.TryWriteBytes(frame[16..]);
        WriteInt64LittleEndian(frame[32..], reply == 0 ? now : -reply);
        Seal(packet[..ConfirmSize], frame);
        if (reply == 0)
        {
            Fast.Sent(now);
        }
        return true;
    }

    /// <summary>受限或尚未核实介绍公钥时, 禁止短帧认证及对外报告 UDP 就绪.</summary>
    /// <param name="now">单调时刻.</param>
    /// <param name="maxAge">策略有效期秒数.</param>
    /// <returns>是否具有已确认的对端身份和新鲜双向质量进展.</returns>
    internal bool CanConfirm(long now, int maxAge) => !AwaitingKey && HasReports(now, maxAge);

    /// <summary>仅握手和公钥交换所需的双向进展, 不等同于可供使用的质量报告.</summary>
    /// <param name="now">单调时刻.</param>
    /// <param name="maxAge">有效期秒数.</param>
    /// <returns>已完成双向回程并仍有新鲜报告.</returns>
    internal bool HasReports(long now, int maxAge) =>
        now >= _blockedUntil
        && _authenticated
        && _ack > 0
        && IsLive(now, _acceptedAt, maxAge)
        && IsLive(now, _reportAt, maxAge);

    /// <summary>隔离请求和回复. 只对新鲜请求返回正数, 回复及无效消息均不再触发发包.</summary>
    /// <param name="packet">短帧原文.</param>
    /// <param name="now">单调时刻.</param>
    /// <param name="maxAge">策略有效期秒数.</param>
    /// <returns>允许回复的挑战序号, 或零.</returns>
    internal long AcceptConfirm(ReadOnlySpan<byte> packet, long now, int maxAge)
    {
        Span<byte> frame = stackalloc byte[40];
        if (
            packet.Length != ConfirmSize
            || !CanConfirm(now, maxAge)
            || !Open(packet, frame)
            || new Guid(frame[..16]) != _peer
            || new Guid(frame[16..32]) != _id
        )
        {
            return 0;
        }
        var sequence = ReadInt64LittleEndian(frame[32..]);
        if (sequence < 0)
        {
            Fast.Reply(-sequence, now);
        }
        else if (
            sequence > _highestSent
            && now - _highestAt - (sequence - _highestSent) <= Fast.TimeoutUs
            && Fast.Request(sequence, now)
        )
        {
            LastIncoming = now;
            return sequence;
        }
        return 0;
    }

    /// <summary>以单调时钟检查探测进展, 更短的策略有效期仍优先.</summary>
    /// <param name="now">当前微秒数.</param>
    /// <param name="last">上次有效进展的微秒数.</param>
    /// <param name="maxAge">策略有效期秒数.</param>
    /// <returns>是否仍在容忍范围内.</returns>
    private static bool IsLive(long now, long last, int maxAge) =>
        now - last <= Math.Min(SilenceUs, maxAge * Second);

    /// <summary>固定握手和端口验证各自限流. 允许五次突发, 之后每 100 毫秒补一次, 超出直接丢弃.</summary>
    /// <param name="now">本地单调时刻, 单位微秒.</param>
    /// <param name="next">本类报文独立的下次额度时刻.</param>
    /// <returns>本帧是否可执行鉴权.</returns>
    private static bool AllowHandshake(long now, ref long next)
    {
        if (next - now > (HandshakeBurst - 1) * HandshakeStepUs)
            return false;
        next = Math.Max(now, next) + HandshakeStepUs;
        return true;
    }

    /// <summary>统计滑动窗口内不同随机数的常规握手认证失败. 重复包不计数, 受限期间不续期.</summary>
    /// <param name="packet">来自已配置端点、长度合法但未通过认证的常规帧.</param>
    /// <param name="now">本地单调时刻, 单位微秒.</param>
    private void RecordFailure(ReadOnlySpan<byte> packet, long now)
    {
        var failures = _failures ??= new (long At, ulong Prefix, uint Suffix)[FailureLimit - 1];
        var recent = failures.AsSpan(0, _failureCount);
        while (!recent.IsEmpty && now - recent[0].At > FailureWindowUs)
            recent = recent[1..];

        var prefix = ReadUInt64LittleEndian(packet);
        var suffix = ReadUInt32LittleEndian(packet[8..]);
        foreach (var failure in recent)
            if (failure.Prefix == prefix && failure.Suffix == suffix)
                return;

        if (recent.Length == failures.Length)
        {
            _blockedUntil = now + BlockUs;
            _failureCount = 0;
            _challengeAfter = _sent + 1;
            return;
        }
        recent.CopyTo(failures);
        failures[recent.Length] = (now, prefix, suffix);
        _failureCount = recent.Length + 1;
    }

    /// <summary>仅在握手或失效时累计认证不匹配. 旧序号、非法内容或握手过渡不计失败, 不允许假包打断活跃会话.</summary>
    /// <param name="packet">收到的整帧.</param>
    /// <param name="now">本地单调时钟微秒数.</param>
    /// <param name="maxAge">最新观测最长保留秒数.</param>
    /// <returns>是否接受了一个新的测量样本.</returns>
    internal bool Accept(ReadOnlySpan<byte> packet, long now, int maxAge)
    {
        Connected = false;
        _receivedSignal = null;
        return ReadQuality(packet, now, maxAge, 0, default);
    }

    /// <summary>常规帧校验长度、方向、认证及内容. 待验签路径不接收推荐, 候选来源不能更新测量.</summary>
    /// <param name="packet">完整报文.</param>
    /// <param name="now">单调微秒数.</param>
    /// <param name="maxAge">策略有效期秒数.</param>
    /// <param name="candidatePort">待验证的端口, 零表示当前端点.</param>
    /// <param name="challenge">候选回程挑战缓冲.</param>
    /// <param name="candidateAddress">推荐回程的实际来源地址, 仅认证通过后才可更新挑战状态.</param>
    /// <returns>当前端点已接受样本, 或候选端点已生成挑战.</returns>
    private bool ReadQuality(
        ReadOnlySpan<byte> packet,
        long now,
        int maxAge,
        int candidatePort,
        Span<byte> challenge,
        System.Net.IPAddress? candidateAddress = null
    )
    {
        if (now < _blockedUntil)
            return false;
        if (
            packet.Length != BaseSize
            && (
                packet.Length is < BaseSize + 18 or > FrameSize
                || (packet.Length - BaseSize - 18) % 22 != 0
            )
        )
        {
            return false;
        }
        // 非当前端口有独立的鉴权预算. 不允许伪包用掉固定握手额度或封禁原端点.
        var handshake =
            candidatePort == 0 && (!_authenticated || !IsLive(now, _acceptedAt, maxAge));
        if (handshake && !AllowHandshake(now, ref _nextHandshake))
            return false;
        Span<byte> frame = stackalloc byte[BodySize];
        frame.Clear();
        if (!Open(packet, frame[..(packet.Length - 36)]))
        {
            if (handshake)
                RecordFailure(packet, now);
            return false;
        }
        if (
            packet.Length > BaseSize
            && (frame[128] > 1 || packet.Length != BaseSize + 18 + 22 * frame[129])
        )
        {
            return false;
        }
        var peer = new Guid(frame[..16]);
        var echo = new Guid(frame[16..32]);
        var sequence = ReadInt64LittleEndian(frame[32..]);
        var sentAt = ReadInt64LittleEndian(frame[40..]);
        var ack = ReadInt64LittleEndian(frame[48..]);
        var hold = ReadInt64LittleEndian(frame[56..]);
        var report = new Metrics(
            ReadInt32LittleEndian(frame[64..]),
            ReadInt32LittleEndian(frame[68..]),
            ReadDoubleLittleEndian(frame[72..]),
            ReadDoubleLittleEndian(frame[80..]),
            ReadInt64LittleEndian(frame[88..])
        );
        var clock = new Guid(frame[96..112]);
        var remoteDevice = new Guid(frame[112..128]);
        if (
            remoteDevice == _device
            || _pin is not null && remoteDevice != Guid.Empty && _pin.Device != remoteDevice
            || Inviter != Guid.Empty && remoteDevice != Guid.Empty && remoteDevice != Inviter
            || _expected.HasValue
                && (report.Samples > 0 || remoteDevice != Guid.Empty || candidatePort != 0)
                && remoteDevice != _expected.Value
            || peer == _peer
                && _remoteDevice != Guid.Empty
                && remoteDevice != Guid.Empty
                && _remoteDevice != remoteDevice
            || frame[128] == 1 && remoteDevice == Guid.Empty
        )
        {
            return false;
        }
        if (
            clock == Guid.Empty
            || clock == _clock
            || peer == Guid.Empty
            || sequence < 1
            || sentAt < 0
            || ack < 0
            || hold is < 0 or > 3600 * Second
            || report.Samples is < 0 or > ReceiveWindow.Capacity
            || report.Lost < 0
            || report.Lost > report.Samples
            || report.RelativeMs is not (>= 0 and <= 3600000)
            || report.JitterMs is not (>= 0 and <= 3600000)
        )
        {
            return false;
        }
        if (candidatePort != 0)
        {
            return TryChallenge(
                peer,
                clock,
                remoteDevice,
                sequence,
                candidatePort,
                now,
                challenge,
                candidateAddress
            );
        }
        var live = _authenticated && IsLive(now, _acceptedAt, maxAge);
        if (peer != _peer || _authenticated && !live)
        {
            // 重启后的旧帧不能反复替换正在验证的会话, 否则每次都会重置挑战并延长快速握手窗口.
            if (
                live
                || peer == _peer && sequence <= _highest
                || peer == _previousPeer.Id && sequence <= _previousPeer.Highest
            )
            {
                return false;
            }
            // 同会话短暂停报只重建测量窗口, 不触发新一轮发现.
            if (peer != _peer || now - _acceptedAt > maxAge * Second)
            {
                Discovery.Clear();
            }
            BeginHandshake(peer, clock, sequence, now);
            return false;
        }
        // 持续前进的慢链路仍按原有效期和发送环校验 RTT. 单向停报后必须确认失效线之后发出的探测.
        var reportLive = IsLive(now, _reportAt, maxAge);
        var freshAck =
            ack > _ack
            && ack >= _challengeAfter
            && ack <= _sent
            && _sent - ack < _sentAt.Length
            && now - _sentAt[ack % _sentAt.Length] <= maxAge * Second
            && (
                _ack == 0 || reportLive || !IsLive(_sentAt[ack % _sentAt.Length], _reportAt, maxAge)
            );
        if (clock != _peerClock || echo != _id || !_authenticated && !freshAck)
        {
            if (!_authenticated && sequence > _highest)
            {
                _highest = sequence;
                _highestAt = now;
                if (clock == _peerClock)
                    _regularUntil = Math.Max(_regularUntil, now + SilenceUs);
            }
            return false;
        }
        if (sequence <= _highest)
        {
            // 只补本窗口内的洞, 乱序帧不得改变最新序号、认证状态和存活时间.
            return live && _window.Add(sequence, now - sentAt);
        }
        _failureCount = 0;
        _authenticated = true;
        if (_recovery is not null)
            _recovery.Token = Guid.Empty;
        _highest = sequence;
        _highestSent = sentAt;
        LastIncoming = _acceptedAt = _highestAt = now;
        if (!_sharedPort)
            _regularUntil = now + ProbeGraceUs;
        _incomingRecovery = Math.Min(ReceiveWindow.Capacity, _incomingRecovery + 1);
        _window.Add(sequence, now - sentAt);
        if (freshAck && report.Samples > report.Lost)
        {
            if (_sharedPort)
                _regularUntil = now + ProbeGraceUs;
            // 对端仍可能持有断流前的完整窗口. 只有新的前进确认才算恢复进度.
            if (_reportedPeer != Guid.Empty && !reportLive)
            {
                _recoveryReports = 0;
            }
            _lastConfirmed = _sentAt[ack % _sentAt.Length];
            Fast.Report(_lastConfirmed);
            if (_lastConfirmed > _outage)
            {
                _recoveryReports = Math.Min(ReceiveWindow.Capacity, _recoveryReports + 1);
            }
            Connected =
                _promotedPeer == peer || _reportedPeer != peer || now - _reportAt > maxAge * Second;
            _reportedPeer = peer;
            _remoteDevice = remoteDevice;
            var sharing = Discovery.Sharing;
            if (AwaitingKey)
            {
                // 只同步签名交换所需的发现许可. 不缓存任何未验签的名称、请求、介绍或共享读数.
                if (ack >= _withdrawAt)
                    Discovery.Read([frame[128], 0]);
                Connected = false;
            }
            else
            {
                _receivedSignal = ack >= _withdrawAt ? Discovery.Read(frame[128..]) : null;
                if (_roaming is not null && !sharing && Discovery.Sharing)
                    Connected = true;
            }
            _ack = ack;
            _reportAt = now;
            if (!Discovery.Sharing || !reportLive)
                ResetSharing();
            else if (_sharing is not null && CanShare(now, maxAge))
            {
                // 远端的等待发生在收到本机探测之后. 扣除该等待, 避免质量周期在样本年龄中计算两次.
                var earliest =
                    hold <= now - _lastConfirmed ? _lastConfirmed + hold : _lastConfirmed;
                _sharing.Read(frame, _pin!.PublicKey, now, earliest, maxAge, Discovery);
            }
            _outbound = report;
            // 使用本机序号对应的发送时刻, 扣除对方单调时钟测得的回报等待时间.
            _rtt = Math.Max(0, now - _sentAt[ack % _sentAt.Length] - hold) / 1000d;
        }
        return true;
    }

    /// <summary>重建质量握手, 首次观测本身不能用于选路, 须确认此后新发的探测.</summary>
    /// <param name="peer">远端会话.</param>
    /// <param name="clock">远端测量时钟.</param>
    /// <param name="sequence">已见序号上限.</param>
    /// <param name="now">单调微秒数.</param>
    private void BeginHandshake(Guid peer, Guid clock, long sequence, long now)
    {
        ResetSharing();
        _node = _segment = default;
        _reportedSequence = 0;
        if (_peer != peer)
        {
            _previousPeer = (_peer, _highest);
            _announcements = 0;
            _announceAt = 0;
            _promotedPeer = Guid.Empty;
        }
        _failureCount = 0;
        _peer = peer;
        _peerClock = clock;
        _remoteDevice = Guid.Empty;
        _challengeAfter = _sent + 1;
        _highest = sequence;
        _highestAt = now;
        // 首帧及回程验证成功时还没有样本. 在下一个常规调度点参与握手, 不要求两端的发送窗口重叠.
        _regularUntil = Math.Max(_regularUntil, now + SilenceUs);
        _authenticated = false;
        _window.Reset();
        Fast = new();
        _lastConfirmed = LastIncoming = _downAt = 0;
        _outgoingCheck = _incomingCheck = default;
        _pendingDown = false;
        _ack = 0;
    }

    /// <summary>受限或公钥尚未核实时两向皆无有效样本. 入向只看前进的接收序号, 出向只看前进的有效报告.</summary>
    /// <param name="path">路径名称.</param>
    /// <param name="outgoing">是否为本端发送方向.</param>
    /// <param name="now">本地单调时钟微秒数.</param>
    /// <param name="maxAge">最新观测最长保留秒数.</param>
    /// <param name="minSamples">停报恢复后需重新积累的出向报告数.</param>
    /// <returns>以单调时钟为基准的选路输入.</returns>
    internal RouteObservation Sample(
        string path,
        bool outgoing,
        long now,
        int maxAge,
        int minSamples = 2
    )
    {
        if (now < _blockedUntil)
            return new(path, Instant(now), 0, 0, 0, 0, Failed: true, Relative: true);
        var hasReport = _authenticated && _ack != 0;
        var seen =
            !AwaitingKey
            && (outgoing ? hasReport : _authenticated)
            && (!_expected.HasValue || _expected == _remoteDevice);
        var time = outgoing ? _reportAt : _acceptedAt;
        var recovering =
            (outgoing ? _recoveryReports : _incomingRecovery) < Math.Max(2, minSamples);
        var check = outgoing ? _outgoingCheck : _incomingCheck;
        var expired =
            seen
            && (!IsLive(now, time, maxAge) || recovering || !Verified(check.Since, check.After));
        var failed = !seen && now - _started > maxAge * Second;
        if (!seen || expired)
        {
            return new(path, Instant(now), 0, 0, 0, 0, failed, true, Expired: expired);
        }
        var report = outgoing ? _outbound : _window.Measure();
        double? rtt = hasReport && IsLive(now, _reportAt, maxAge) ? _rtt : null;
        return new(
            path,
            Instant(time),
            report.Samples,
            report.Lost,
            report.RelativeMs,
            report.JitterMs,
            Relative: true,
            RttMs: rtt
        )
        {
            Clock = _peerClock,
            MinimumUs = report.MinimumUs,
        };
    }

    /// <summary>将单调时间映射到仅在进程内使用的比较轴, 避免系统时间调整改变过期判定.</summary>
    /// <param name="microseconds">单调时钟微秒数.</param>
    /// <returns>内部比较时间.</returns>
    internal static DateTimeOffset Instant(long microseconds) =>
        DateTimeOffset.UnixEpoch.AddTicks(microseconds * 10);

    /// <summary>收发停止后擦除认证材料.</summary>
    public void Dispose()
    {
        _seal.Dispose();
        _open.Dispose();
        CryptographicOperations.ZeroMemory(_sendKey);
        CryptographicOperations.ZeroMemory(_receiveKey);
    }
}
