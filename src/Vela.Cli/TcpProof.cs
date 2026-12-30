using System.Security.Cryptography;
using System.Text;
using Vela.Core;

namespace Vela.Cli;

/// <summary>每个 TCP 连接独用收发器. 先验证服务端的网络认证前导, 再以定长签名帧逐次回显新挑战.</summary>
/// <param name="send">从原逻辑端点与网络凭据派生的发送密码器.</param>
/// <param name="receive">与反向发送匹配的接收密码器.</param>
/// <param name="identity">本网络的本机设备签名身份.</param>
/// <param name="device">本机编号, 仅出现在密文中.</param>
/// <param name="peer">已登记的对端. 未登记时须先通过独立的首配阶段.</param>
internal sealed partial class TcpProof(
    AesGcm send,
    AesGcm receive,
    RoamingStore identity,
    Guid device,
    RoamingPeer? peer
)
{
    private RoamingPeer? _peer = peer;

    /// <summary>已固定推荐的拨号方只在首次认证前导时可识别设备对方向. 选择后整条连接不再切换.</summary>
    internal (AesGcm Send, AesGcm Receive)? DeviceKeys { private get; init; }

    // 前导只有 12 字节随机数和 16 字节认证标签. 其余帧加密上一个随机数和一对设备编号, 再签名.
    internal const int HelloSize = 28;
    internal const int ProofSize = HelloSize + 12 + 16 + 16 + 64;
    internal const byte Hello = 1,
        Request = 2,
        Reply = 3,
        Ack = 4;

    // 首轮只有阶段号不同, 老拨号方仍发 Request. 完整认证后的轮次才允许多带一字节许可.
    private const byte Offer = 5,
        Accept = 6,
        Poll = 7,
        Report = 8,
        NamedAck = 10;
    internal const byte NamedReport = 9;
    private static readonly UTF8Encoding Text = new(false, true);
    private const byte SharedReport = 16,
        SharedAck = 17;
    private readonly byte[] _sent = new byte[ProofSize + 1 + TcpDiscovery.Size];
    private readonly byte[] _received = new byte[ProofSize + 1 + TcpDiscovery.Size];
    private bool _sharing;
    private Guid _peerClock;
    private Guid _segment;

    /// <summary>本网络本次启动的测量时钟. 未提供时保留原有名称协议.</summary>
    internal Guid Clock { get; init; }

    /// <summary>名称帧双方均确认支持后才切换固定长度. 仅在本条双向认证连接内有效.</summary>
    internal bool Sharing => _sharing && Permission != 0;

    /// <summary>对端在本条双向签名连接上明确支持设备公钥介绍.</summary>
    internal bool Introductions { get; private set; }

    /// <summary>当前连接的发现区, 由拥有连接的路径在每轮开始时指定.</summary>
    internal TcpDiscovery? Channel { get; set; }

    /// <summary>按同一启动时钟识别并行直连. 匿名链路号取自服务端首次签名名称帧的随机挑战.</summary>
    internal Guid PeerClock => _peerClock;

    /// <summary>当前测量连接的随机链路号, 重连后不可沿用.</summary>
    internal Guid Segment => _segment;
    private bool _first = true;
    private bool _extended;
    private bool _includeName;

    /// <summary>仅在发送首个扩展请求后等候响应时, 允许对端关闭后另建旧版连接.</summary>
    internal bool AwaitingVersionReply { get; private set; }

    /// <summary>最近一次认证的发现许可. 零表示关闭, 一表示不变, 二表示需要同步.</summary>
    internal byte Permission { get; private set; }

    /// <summary>未协商为 null, 认证对端明确关闭发现或撤销别名时为空串, 避免回退到旧推荐名.</summary>
    internal string? RemoteName { get; private set; }

    /// <summary>按预期阶段确定密文长度, 不接受对端指定的帧长度.</summary>
    /// <param name="phase">当前收发阶段.</param>
    /// <returns>含挑战和设备对的完整载荷长度.</returns>
    private static int BodySize(byte phase) =>
        phase switch
        {
            Poll or Report => 45,
            SharedReport or SharedAck => 45 + TcpDiscovery.Size,
            Enroll or Identify or Confirm or Registered => 44 + 91,
            NamedReport or NamedAck => 46 + 128,
            _ => 44,
        };

    /// <summary>为每次发送生成全新挑战. 名称帧的保留区声明本连接支持的扩展, 阶段号参与认证.</summary>
    /// <param name="phase">预定的单一阶段.</param>
    /// <param name="permission">双方完成首轮认证后才可携带的发现许可.</param>
    /// <param name="name">本网络显式别名, 空值表示撤销.</param>
    /// <returns>本次必须完整写出的帧, 下次发送时覆盖.</returns>
    internal ReadOnlyMemory<byte> Write(byte phase, byte permission = 0, string? name = null)
    {
        var nonce = _sent.AsSpan(0, 12);
        RandomNumberGenerator.Fill(nonce);
        if (phase is Hello or NeedIdentity)
        {
            send.Encrypt(nonce, [], [], _sent.AsSpan(12, 16), [phase]);
            return _sent.AsMemory(0, HelloSize);
        }
        Span<byte> body = stackalloc byte[BodySize(phase)];
        _received.AsSpan(0, 12).CopyTo(body);
        device.TryWriteBytes(body[12..28]);
        (_peer?.Device ?? _enrolling?.ExpectedId ?? Guid.Empty).TryWriteBytes(body[28..]);
        if (phase is Enroll or Identify)
            identity.PublicKey.CopyTo(body[44..]);
        if (phase is Confirm or Registered)
            _peer!.PublicKey.CopyTo(body[44..]);
        if (phase is Poll or Report or NamedReport or NamedAck or SharedReport or SharedAck)
            body[44] = permission;
        if (phase is NamedReport or NamedAck)
        {
            body[45..].Clear();
            if (permission != 0 && name is not null && MachineAlias.Valid(name))
                body[45] = (byte)Text.GetBytes(name, body[46..]);
            // 显式别名最多占用 96 个 UTF-8 字节. 旧版忽略定长名称帧的剩余填充.
            if (Clock != default)
            {
                "VDK1"u8.CopyTo(body[^24..]);
                "VDS1"u8.CopyTo(body[^20..]);
                Clock.TryWriteBytes(body[^16..]);
                if (phase == NamedReport && _segment == default)
                    _segment = SegmentId(nonce);
            }
        }
        if (phase is SharedReport or SharedAck)
        {
            body[45..].Clear();
            if (permission == 1 && Permission == 1)
                Channel?.Write(body[45..], nonce);
        }
        var signed = HelloSize + body.Length;
        send.Encrypt(
            nonce,
            body,
            _sent.AsSpan(12, body.Length),
            _sent.AsSpan(signed - 16, 16),
            [phase]
        );
        identity.Sign(_sent.AsSpan(0, signed), _sent.AsSpan(signed, 64));
        return _sent.AsMemory(0, signed + 64);
    }

    /// <summary>与共享读数相同的 96 位标记. 使用连接本轮实际随机数, 不涉及设备号或地址.</summary>
    /// <param name="nonce">服务端的 12 字节随机数.</param>
    /// <returns>可发送到现有共享通道的标记.</returns>
    private static Guid SegmentId(ReadOnlySpan<byte> nonce)
    {
        Span<byte> bytes = stackalloc byte[16];
        bytes.Clear();
        nonce.CopyTo(bytes);
        return new(bytes);
    }

    /// <summary>先核对方向、阶段和新挑战, 再验证设备签名. 首次前导可选择已授权的设备方向, 不能产生测量.</summary>
    /// <param name="stream">独占此连接的字节流.</param>
    /// <param name="phase">当前唯一接受的阶段.</param>
    /// <param name="token">整轮读写共享的期限.</param>
    /// <param name="prefix">首包兼容判断已读入的固定字节数.</param>
    /// <returns>与本次请求和双方设备一致.</returns>
    internal async ValueTask<bool> ReadAsync(
        Stream stream,
        byte phase,
        CancellationToken token,
        int prefix = 0
    )
    {
        var length = phase is Hello or NeedIdentity ? 0 : BodySize(phase);
        var signed = HelloSize + length;
        var total = length == 0 ? HelloSize : signed + 64;
        if (total > prefix)
            await stream.ReadExactlyAsync(_received.AsMemory(prefix, total - prefix), token);
        AwaitingVersionReply = false;
        var nonce = _received.AsSpan(0, 12);
        if (length == 0)
        {
            try
            {
                receive.Decrypt(nonce, [], _received.AsSpan(12, 16), [], [phase]);
            }
            catch (AuthenticationTagMismatchException) when (DeviceKeys is { } pair && _first)
            {
                pair.Receive.Decrypt(nonce, [], _received.AsSpan(12, 16), [], [phase]);
                (send, receive) = pair;
            }
            return true;
        }
        Span<byte> body = stackalloc byte[length];
        var encrypted = _received.AsSpan(12, length);
        var tag = _received.AsSpan(signed - 16, 16);
        try
        {
            receive.Decrypt(nonce, encrypted, tag, body, [phase]);
        }
        catch (AuthenticationTagMismatchException) when (phase == Offer)
        {
            phase = Request;
            receive.Decrypt(nonce, encrypted, tag, body, [phase]);
        }
        if (!CryptographicOperations.FixedTimeEquals(body[..12], _sent.AsSpan(0, 12)))
            return false;
        if (phase is Enroll or Identify)
            return VerifyIdentity(phase, body, _received.AsSpan(0, total));
        if (
            _peer is null
            || new Guid(body[12..28]) != _peer.Device
            || new Guid(body[28..44]) != device
            || phase is Confirm or Registered && !body[44..].SequenceEqual(identity.PublicKey)
            || !RoamingStore.Verify(_peer.PublicKey, _received.AsSpan(0, total))
        )
            return false;
        if (phase is Offer or Accept)
            _extended = true;
        if (phase is Poll or Report or NamedReport or NamedAck or SharedReport or SharedAck)
        {
            if (body[44] > 2 || phase is NamedAck or SharedAck && body[44] != Permission)
                return false;
            Permission = body[44];
            if (Permission != 1)
                RemoteName = "";
        }
        if (phase is NamedReport or NamedAck)
        {
            if (body[45] > 128 || Permission == 0 && body[45] != 0)
                return false;
            try
            {
                var name = Text.GetString(body.Slice(46, body[45]));
                if (!MachineAlias.Valid(name))
                    return false;
                RemoteName = name;
                if (Clock != default && body[45] <= 96 && body[^20..^16].SequenceEqual("VDS1"u8))
                {
                    var clock = new Guid(body[^16..]);
                    if (clock == default || _peerClock != default && _peerClock != clock)
                        return false;
                    _peerClock = clock;
                    Introductions = body[^24..^20].SequenceEqual("VDK1"u8);
                    if (phase == NamedReport && _segment == default)
                        _segment = SegmentId(nonce);
                }
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }
        if (
            phase is SharedReport or SharedAck
            && Permission == 1
            && body[45] == 1
            && Channel is { } channel
        )
            channel.Receive(body[45..], nonce);
        return true;
    }

    /// <summary>服务端先发网络认证前导. 双方各用新挑战测一次往返, 服务端必须等到客户端的签名确认.</summary>
    /// <param name="stream">已建立的独占流.</param>
    /// <param name="dial">本端是否为主动拨号方.</param>
    /// <param name="token">整轮期限, 不因零碎字节延长.</param>
    /// <param name="permission">本轮发现许可, 首轮和旧版连接不发送.</param>
    /// <param name="legacy">只使用旧版阶段, 仍完整验证挑战与签名.</param>
    /// <param name="localName">仅在已互许且本轮许可仍然有效时, 重新核实待发名称.</param>
    /// <returns>新鲜的本地往返时间, 微秒. 身份不符则关闭连接.</returns>
    internal async Task<long?> MeasureAsync(
        Stream stream,
        bool dial,
        CancellationToken token,
        byte permission = 0,
        bool legacy = false,
        Func<string?>? localName = null
    )
    {
        var negotiate = _first && !legacy;
        var request =
            negotiate ? Offer
            : _extended ? Poll
            : Request;
        if (_peer is null || _enrolling is not null)
            return null;
        if (_started)
            _started = false;
        else if (dial)
        {
            if (!await ReadAsync(stream, Hello, token))
                return null;
        }
        else
        {
            await stream.WriteAsync(Write(Hello), token);
            if (!await ReadAsync(stream, request, token))
                return null;
        }
        var reply =
            negotiate && (dial || _extended) ? Accept
            : _includeName ? NamedReport
            : _sharing ? SharedReport
            : _extended ? Report
            : Reply;
        // 上一轮决定双方收发的固定长度, 本轮再核对许可. 只附加在原回复和确认中, 不增加往返.
        var ack =
            _includeName ? NamedAck
            : _sharing ? SharedAck
            : Ack;
        string? Name() =>
            _includeName && permission == 1 && Permission == 1 ? localName?.Invoke() : null;
        var packet = Write(dial ? request : reply, permission, dial ? null : Name());
        var start = PeerLink.Now;
        await stream.WriteAsync(packet, token);
        AwaitingVersionReply = dial && negotiate;
        if (!await ReadAsync(stream, dial ? reply : ack, token))
            return null;
        var elapsed = PeerLink.Now - start;
        if (dial)
            await stream.WriteAsync(Write(ack, permission, Name()), token);
        // 重开可能发生在同两轮间, 对方从未看到关闭. 旧许可下的名称不能沿用到新设置.
        if (_extended && (permission != 1 || Permission != 1))
            RemoteName = "";
        if (permission == 0 || Permission == 0)
            _sharing = false;
        else if (_includeName && _peerClock != default && _segment != default)
            _sharing = true;
        _includeName = permission != 0 && Permission != 0 && (permission == 2 || Permission == 2);
        _first = false;
        return elapsed;
    }
}
