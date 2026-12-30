using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Vela.Core;

namespace Vela.Cli;

/// <summary>每条路径保留原端口及其认证身份. 已保存的路径另可在共享套接字上独立验证和测量.</summary>
internal sealed partial class PeerLink : IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly IPEndPoint? _configured;
    private readonly int _ownPublicPort;
    private IPEndPoint? _destination;
    private readonly IPEndPoint? _loopbackGateway;
    private IPEndPoint? _hint;
    private readonly IPEndPoint? _fallback;

    // 仅同端口简易路径允许收发地址不同. 实际签名来源与授权出站目标分别保存.
    private IPEndPoint? _gateway;
    private bool _viaOriginal;
    private bool _challengeViaOriginal;
    private long _nextTrial;
    private long _received,
        _signedReceived,
        _challenges,
        _replies,
        _promotions;
    private RoamingStore? _roaming;
    private TcpBackup? _tcp;
    private Guid _target;
    private Guid _targetPeer;

    /// <summary>轮换网络时先撤销旧连接, 调用方须在释放旧设备签名身份前等待收尾.</summary>
    internal Task RetiredTcp { get; private set; } = Task.CompletedTask;
    private readonly bool _preventUnverifiedMove;
    private (IPEndPoint? Address, long Until) _lanHint,
        _observedHint;
    private ProbeSession _session;
    private readonly TaskCompletionSource _ready = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly CancellationTokenSource _stop = new();
    private readonly byte[] _sendFrame = new byte[ProbeSession.FrameSize];
    private readonly byte[] _challenge = new byte[ProbeSession.ConfirmSize];
    private Task _confirming = Task.CompletedTask;
    private volatile Task _pending = Task.CompletedTask;
    private readonly Task _receiver;
    private volatile int _maxAge;
    private readonly Lock _sync = new();
    private readonly Action<PeerLink> _connected;
    private readonly Action<PeerLink, Discovery.Signal>? _signal;
    private readonly bool _passive;
    private readonly Guid _device;
    private readonly Action _wake;
    private static readonly long Origin = Stopwatch.GetTimestamp();

    /// <summary>所有路径共用的单调时钟, 单位微秒.</summary>
    internal static long Now => Stopwatch.GetElapsedTime(Origin).Ticks / 10;

    /// <summary>不可由报文修改的路径身份.</summary>
    internal PeerPath Path { get; }

    /// <summary>仅在系统已为本路径重绑时, 新推荐沿用当前源地址. 已有连接仍以 Path 的原端点认证.</summary>
    internal PeerPath SuggestionSource { get; }

    /// <summary>绑定用户明确指定的本地地址. 仅可验证回程的路径按数据报读取实际来源.</summary>
    /// <param name="path">已授权的命名路径.</param>
    /// <param name="key">原始配对密钥, 初始化后由调用者擦除.</param>
    /// <param name="maxAge">最长保留秒数.</param>
    /// <param name="clock">测量实例标识.</param>
    /// <param name="connected">首次双向认证和故障恢复事件.</param>
    /// <param name="device">本地持久化设备编号.</param>
    /// <param name="wake">只唤醒本网络的调度器, 回调不获取路径锁或网络锁.</param>
    /// <param name="loopbackGateway">仅供隔离验证, 将两端套接字都限制在回环, 保留真实逻辑身份及端口.</param>
    /// <param name="signal">新的双向报告携带的名称或定向介绍请求.</param>
    /// <param name="passive">定向邀请的接收方只在新鲜回程挑战成功后发送测量.</param>
    /// <param name="inviter">已落盘简易邀请对应的设备, 不要求关闭发现后仍发送身份.</param>
    /// <param name="source">仅已核验的路径临时更换套接字源地址. 认证仍用原始端点.</param>
    /// <param name="preventUnverifiedMove">本地签名材料损坏时不允许降级换址.</param>
    /// <param name="allowOriginal">原目标可从本源地址到达.</param>
    /// <param name="allowLast">最近一次核实的目标可从本源地址到达.</param>
    /// <param name="roaming">仅持久化授权的设备路径提供签名和已验证端点.</param>
    /// <param name="provisional">仅临时 UDP 介绍的签名及公钥限制, 不加载或写入正式登记.</param>
    internal PeerLink(
        PeerPath path,
        ReadOnlySpan<byte> key,
        int maxAge,
        Guid clock,
        Action<PeerLink> connected,
        Guid device,
        Action wake,
        IPAddress? loopbackGateway = null,
        Action<PeerLink, Discovery.Signal>? signal = null,
        bool passive = false,
        Guid? inviter = null,
        IPAddress? source = null,
        RoamingStore? roaming = null,
        bool preventUnverifiedMove = false,
        bool allowOriginal = true,
        bool allowLast = true,
        (RoamingStore Signer, byte[] Key)? provisional = null
    )
    {
        Path = path;
        _wake = wake;
        _connected = connected;
        _signal = signal;
        _maxAge = maxAge;
        _device = device;
        _roaming = roaming;
        _preventUnverifiedMove = preventUnverifiedMove;
        var mobile = RoamingStore.Supports(path, inviter);
        _session = new(path, key, Now, clock, device, roaming, mobile)
        {
            Inviter = inviter.GetValueOrDefault(),
            Provisional = provisional,
        };
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            _socket.ExclusiveAddressUse = true;
            _socket.ReceiveBufferSize = 8192;
            var local = PeerPath.Parse(path.Bind);
            var peer = PeerPath.Parse(path.Peer);
            var sharedPeer = peer;
            if (loopbackGateway is not null)
            {
                if (!IPAddress.IsLoopback(loopbackGateway))
                    throw new ArgumentException("模拟网关仅限回环.", nameof(loopbackGateway));
                if (!IPAddress.IsLoopback(local.Address))
                    local.Address = IPAddress.Loopback;
                peer = _loopbackGateway = new(loopbackGateway, peer.Port);
            }
            if (source is not null)
            {
                if (
                    !_session.CanRecoverAddress
                    || path.Advertise is not null
                    || !PeerPath.IsPublicEndpoint(path.Peer) && roaming?.Find(path) is null
                    || !PeerPath.IsUnicast(source)
                    || IPAddress.IsLoopback(source) != IPAddress.IsLoopback(local.Address)
                    || source.Equals(peer.Address)
                        && !(
                            roaming?.Find(path) is { } saved
                            && (
                                !allowOriginal
                                || saved.Endpoint is string target
                                    && RoamingRoute.Allows(source, PeerPath.Parse(target), true)
                            )
                        )
                )
                    throw new InvalidDataException("不允许更改此路径的实际绑定.");
                local.Address = source;
            }
            _socket.Bind(local);
            SuggestionSource = source is null ? path : path with { Bind = local.ToString() };
            if (_session.CanRecoverPort || roaming is not null && mobile)
            {
                _configured = peer;
                // 本机有公网映射而介绍者只见到对方私网地址时, 该地址仅作逻辑身份, 禁止盲发.
                _passive =
                    _session.CanRecoverAddress
                    && (
                        passive
                        || path.Advertise is not null && !PeerPath.IsPublicEndpoint(path.Peer)
                    );
                var pinned = roaming?.Find(path);
                _destination =
                    _passive
                    || !allowOriginal
                    || source is not null
                        && pinned is not null
                        && !RoamingRoute.Allows(local.Address, peer, true)
                        ? null
                        : peer;
                if (pinned?.Endpoint is string last)
                {
                    // 曾迁移的伙伴即使返回原地址也要重新挑战. 验证成功后清除已过期的异址.
                    _fallback = _destination;
                    _destination = null;
                    if (allowLast && RoamingRoute.Allows(local.Address, PeerPath.Parse(last), true))
                        _hint = PeerPath.Parse(last);
                    if (
                        mobile
                        && path.ExpectedId is null
                        && _fallback is not null
                        && _hint?.Port == peer.Port
                        && RoamingRoute.Allows(local.Address, peer, true)
                    )
                        _gateway = _hint;
                }
                var advertised = PeerPath.Parse(path.LocalEndpoint);
                if (advertised.Address.Equals(PeerPath.Parse(path.Peer).Address))
                    _ownPublicPort = advertised.Port;
            }
            else
            {
                _socket.Connect(peer);
            }
            if (
                roaming is not null
                && !preventUnverifiedMove
                && (loopbackGateway is null || IPAddress.IsLoopback(sharedPeer.Address))
            )
            {
                _shared = new(
                    new ProbeSession(
                        path,
                        key,
                        Now,
                        clock,
                        device,
                        roaming,
                        mobile,
                        sharedPort: true
                    )
                    {
                        Inviter = inviter.GetValueOrDefault(),
                    },
                    local.Address,
                    sharedPeer,
                    allowOriginal && !_passive
                );
                // 公网推荐中对方的私网地址只代表历史身份, 即使本机直接持有公网地址也不主动拨入.
                var passiveTcp =
                    _passive
                    || path.ExpectedId.HasValue
                        && PeerPath.IsPublicEndpoint(path.LocalEndpoint)
                        && !PeerPath.IsPublicEndpoint(path.Peer);
                // 常驻路径只有手工配置允许首配. 有效推荐的临时验证另由管理循环限时启动.
                var manual =
                    path.ExpectedId is null
                    && _session.Inviter == Guid.Empty
                    && PeerPath.GeneratedKind(path.Path) is not ("in" or "auto");
                _tcp = new(
                    path,
                    key,
                    device,
                    roaming,
                    local,
                    allowOriginal && !passiveTcp,
                    mobile,
                    manual ? RegisterTcp : null,
                    _sync,
                    clock,
                    OnTcpEvent
                );
            }
            _receiver = ReceiveAsync(_stop.Token);
        }
        catch
        {
            _socket.Dispose();
            _session.Dispose();
            _shared?.Session.Dispose();
            _stop.Dispose();
            throw;
        }
    }

    /// <summary>临时 UDP 专口已在本轮会话核实介绍公钥和直接双向签名.</summary>
    internal bool ProvisionalVerified
    {
        get
        {
            lock (_sync)
                return _session.ProvisionalVerified && _session.Neighbor(Now, _maxAge).Consent;
        }
    }

    /// <summary>只有配置持久化成功后才允许测量.</summary>
    internal void Start() => _ready.TrySetResult();

    /// <summary>只按路径当前认证及许可选择一个控制会话. UDP 恢复时立即停止消费旧备用会话.</summary>
    /// <param name="now">当前单调微秒.</param>
    /// <returns>当前允许使用的备用控制会话.</returns>
    private TcpDiscovery? ActiveTcp(long now) =>
        _tcp?.Active(now, _maxAge) is { } channel
        && TcpPeer() is not null
        && !_stop.IsCancellationRequested
        && !_session.Blocked(now)
        && _shared?.Session.Blocked(now) != true
        && !Current.CanConfirm(now, _maxAge)
            ? channel
            : null;

    /// <summary>只转交当前会话的事件, 调用网络管理器前必须释放路径锁.</summary>
    /// <param name="channel">产生通知的认证会话.</param>
    /// <param name="signal">空值表示首次建立.</param>
    private void OnTcpEvent(TcpDiscovery channel, Discovery.Signal? signal)
    {
        lock (_sync)
        {
            if (channel != ActiveTcp(Now))
                return;
            if (signal is null)
            {
                // 旧 UDP 时钟即使尚未过期, 回切时也须重新取得发现同意并触发一次同步.
                _session.Discovery.Clear();
                _shared?.Session.Discovery.Clear();
            }
        }
        if (signal is { } update)
            _signal?.Invoke(this, update);
        else
            _connected(this);
    }

    /// <summary>读取已认证直连对端的最新自愿发现状态.</summary>
    /// <param name="saved">仅用于查询已确认设备名称和限时恢复信息.</param>
    /// <returns>独立于网络更新的快照.</returns>
    internal Discovery.View Neighbor(bool saved = false)
    {
        lock (_sync)
        {
            var now = Now;
            return ActiveTcp(now)?.Discovery.Snapshot(TcpPeer()!.Device, saved)
                ?? Current.Neighbor(now, _maxAge, saved);
        }
    }

    /// <summary>仅提供正在使用的签名 TCP 测量所固定的直连公钥, 不转发别人给出的介绍.</summary>
    /// <param name="id">应与当前会话匹配的直连设备.</param>
    /// <returns>仅双方都支持签名介绍时提供固定公钥.</returns>
    internal byte[]? IntroductionKey(Guid id)
    {
        lock (_sync)
            return
                ActiveTcp(Now)?.Discovery.Introductions == true
                && TcpPeer() is { } peer
                && peer.Device == id
                ? peer.PublicKey
                : null;
    }

    /// <summary>将临时首配绑定到原介绍会话、公钥和授权代次. 切换会话或撤销许可时即失效.</summary>
    /// <param name="offer">已在管理循环核实的推荐.</param>
    /// <param name="incoming">是否要求仍有对方的请求.</param>
    /// <returns>仅在同一来源和目标均有效时返回真的复查操作.</returns>
    /// <param name="key">仅签名 TCP 介绍提供的目标公钥, 由同一来源持有.</param>
    internal Func<bool> SourceCheck(PeerSuggestion offer, bool incoming, out byte[]? key)
    {
        lock (_sync)
        {
            var original = ActiveTcp(Now)?.Discovery ?? Current.Discovery;
            var target = Guid.ParseExact(offer.Id[..32], "N");
            var initial = Neighbor();
            var direct = initial.Direct;
            var expected = initial
                .Offers.FirstOrDefault(item => item.Id == target && item.Endpoint == offer.Endpoint)
                .Key;
            key = expected;
            var generation = original.Generation;
            return () =>
            {
                lock (_sync)
                {
                    var current = Neighbor();
                    return !_stop.IsCancellationRequested
                        && current.Consent
                        && current.Direct == direct
                        && original.Generation == generation
                        && original == (ActiveTcp(Now)?.Discovery ?? Current.Discovery)
                        && current.Offers.Any(item =>
                            item.Id == target
                            && item.Endpoint == offer.Endpoint
                            && ReferenceEquals(item.Key, expected)
                            && (!incoming || item.Requested)
                        );
                }
            };
        }
    }

    /// <summary>写入本机选择和允许发送的直连伙伴.</summary>
    /// <param name="enabled">本机发现开关.</param>
    /// <param name="offers">允许介绍的直接邻居.</param>
    internal void Advertise(bool enabled, Discovery.Neighbor[] offers)
    {
        lock (_sync)
        {
            var tcp = ActiveTcp(Now);
            tcp?.Discovery.Update(enabled, offers);
            _session.UpdateDiscovery(enabled, tcp is null && Current == _session ? offers : []);
            _shared?.Session.UpdateDiscovery(
                enabled,
                tcp is not null || Current == _session ? [] : offers
            );
            if (!enabled)
            {
                _session.ResetSharing();
                _shared?.Session.ResetSharing();
                _shared?.ClearHints();
                _lanHint = _observedHint = default;
            }
        }
    }

    /// <summary>按网络更新显式显示名, 不改变节点或端点身份.</summary>
    /// <param name="name">本网络显示名, 可撤销.</param>
    /// <param name="tcpName">TCP 可分享的别名或手工本机名, 空串表示未设名, null 表示关闭发现.</param>
    internal void SetName(string? name, string? tcpName)
    {
        lock (_sync)
        {
            _session.Discovery.SetName(name);
            _shared?.Session.Discovery.SetName(name);
            _tcp?.SetName(tcpName);
        }
    }

    /// <summary>仅在 UDP 无有效双向报告且路径仍允许该登记设备时返回 TCP 对端显示名.</summary>
    internal string? TcpName
    {
        get
        {
            lock (_sync)
            {
                var now = Now;
                return
                    _tcp is not null
                    && TcpPeer() is not null
                    && !_session.Blocked(now)
                    && _shared?.Session.Blocked(now) != true
                    && !Current.CanConfirm(now, _maxAge)
                    ? _tcp.RemoteName
                    : null;
            }
        }
    }

    /// <summary>仅在相同的有效双向会话中排队, 防止换端后旧事件发给新设备.</summary>
    /// <param name="id">当前直连设备.</param>
    /// <param name="signal">本次事件.</param>
    /// <returns>当前会话已经接收此事件.</returns>
    internal bool Signal(Guid id, Discovery.Signal signal)
    {
        lock (_sync)
        {
            var now = Now;
            if (ActiveTcp(now) is { } tcp)
            {
                if (TcpPeer()!.Device == id)
                    return tcp.Discovery.Queue(signal);
            }
            else if (
                Current.Neighbor(now, _maxAge) is { Consent: true } current
                && current.Direct == id
            )
                return Current.Discovery.Queue(signal);
            return false;
        }
    }

    /// <summary>本路径已固定的对端, 不因暂时离线而允许重新添加.</summary>
    internal Guid? PairedDevice => _roaming?.Find(Path)?.Device;

    /// <summary>正式路径仍可按原目标发起 TCP 时, 返回其实际绑定供签名推荐恢复.</summary>
    internal string? RecoveryBind => _tcp?.MayDial == true ? SuggestionSource.Bind : null;

    /// <summary>本次绑定撤销即取消依附其上的临时验证.</summary>
    internal CancellationToken BindingLifetime => _stop.Token;

    /// <summary>本次实际绑定的地址, 只在已认证并同意发现的直接连接上共享.</summary>
    internal string BoundEndpoint => _socket.LocalEndPoint!.ToString()!;

    /// <summary>只对同网络已登记的设备接受短时线索. 不能由介绍者改写实际目的地址或持久记录.</summary>
    /// <param name="device">已固定的伙伴.</param>
    /// <param name="target">由授权专口和短时线索构成的候选.</param>
    /// <param name="lan">是否由伙伴自报局域网地址.</param>
    /// <param name="until">候选失效时刻.</param>
    internal void TryHint(Guid device, IPEndPoint target, bool lan, long until)
    {
        lock (_sync)
        {
            if (
                PairedDevice != device
                || Current.Neighbor(Now, _maxAge).Direct != Guid.Empty
                || _configured is null
                || target.Port != _configured.Port
                || !RoamingRoute.Allows(((IPEndPoint)_socket.LocalEndPoint!).Address, target, false)
            )
                return;
            if (lan)
                _lanHint = (target, until);
            else
                _observedHint = (target, until);
            _shared?.Hint(new(target.Address, PeerInvitation.Port), lan, until);
        }
    }

    /// <summary>当前实际收到已认证双向报告的来源. 不把第三方线索作已核实来源.</summary>
    internal string? ObservedEndpoint
    {
        get
        {
            lock (_sync)
                return ActiveTcp(Now) is not null ? null
                    : _shared is { Active: true } active ? active.Source?.ToString()
                    : _configured is null ? Path.Peer
                    : _destination?.ToString();
        }
    }

    /// <summary>保留已有绑定, 更换网络后废弃全部旧会话及统计.</summary>
    /// <param name="key">新网络的联合派生凭据.</param>
    /// <param name="clock">新测量实例标识.</param>
    internal void Rotate(byte[] key, Guid clock)
    {
        lock (_sync)
        {
            if (_tcp is not null)
            {
                RetiredTcp = _tcp.DisposeAsync().AsTask();
                _tcp = null;
            }
            _session.Dispose();
            _shared?.Session.Dispose();
            _shared = null;
            _session = new ProbeSession(Path, key, Now, clock, _device);
            _roaming = null;
            _gateway = null;
            _viaOriginal = _challengeViaOriginal = false;
            _received = _signedReceived = _challenges = _replies = _promotions = 0;
            _hint = null;
            _lanHint = _observedHint = default;
            _destination = _passive ? null : _configured;
        }
    }

    /// <summary>在本路径锁内取得已核验的直连测量和来自同一会话的签名读数.</summary>
    internal LinkReading Reading(RoutePolicy policy, List<LinkReading>? reports = null)
    {
        lock (_sync)
        {
            var now = Now;
            var value = ActiveTcp(now) is { } channel
                ? _tcp!.Read(channel, policy, reports)
                : Current.Reading(now, policy, reports);
            if (value == default || PairedDevice is not Guid id)
                return default;
            if (_targetPeer != id)
            {
                _targetPeer = id;
                _target = LinkReading.TargetId(id, Path.Peer);
            }
            return value with { Target = _target };
        }
    }

    /// <summary>路径集合或策略变更后, 不沿用上一个集合的共享授权和缓存.</summary>
    internal void ResetSharing()
    {
        lock (_sync)
        {
            ActiveTcp(Now)?.ResetSharing();
            _session.ResetSharing(withdraw: true);
            _shared?.Session.ResetSharing(withdraw: true);
        }
    }

    /// <summary>网络只从同一轮询循环触发. 在途发送独占本路径缓冲, 阻塞只跳过本路径.</summary>
    /// <param name="local">同网刚完成的直连测量.</param>
    /// <param name="index">对应本链路的测量位置.</param>
    internal void Pulse(ReadOnlySpan<LinkReading> local = default, int index = 0)
    {
        lock (_sync)
        {
            var now = Now;
            if (!local.IsEmpty)
            {
                if (ActiveTcp(now) is { } channel)
                    channel.Share(local[index], local, now, _maxAge);
                else
                    Current.Share(local[index], local, now, _maxAge);
            }
            var blocked = _session.Blocked(now) || _shared?.Session.Blocked(now) == true;
            if (_tcp is not null)
            {
                var peer = TcpPeer();
                if (peer is not null)
                {
                    _session.RefreshPin();
                    _shared?.Session.RefreshPin();
                }
                _tcp.Pulse(
                    now,
                    Current.CanConfirm(now, _maxAge),
                    peer,
                    blocked || peer is null && _roaming?.Find(Path) is not null
                );
            }
            if (blocked)
                return;
            if (_shared is { Socket: not null } shared && !_session.CanConfirm(now, _maxAge))
            {
                if (shared.Pending.IsCompletedSuccessfully)
                    shared.Pending = SendSharedAsync(shared, now);
                if (shared.Active && shared.Session.CanConfirm(now, _maxAge))
                    return;
            }
            if (_pending.IsCompletedSuccessfully)
                _pending = SendFrameAsync(_stop.Token);
        }
    }

    /// <summary>在路径锁内复核停止、限流和 UDP 身份, 同步固定两个端口的公钥, 不注入 UDP 测量.</summary>
    /// <param name="peer">已签署本轮挑战的对端.</param>
    /// <param name="commit">完成双向签名确认后才可提交.</param>
    /// <returns>预检通过或已登记为同一设备和公钥.</returns>
    private bool RegisterTcp(RoamingPeer peer, bool commit)
    {
        var now = Now;
        if (
            _stop.IsCancellationRequested
            || _tcp is null
            || _roaming is null
            || peer.Path != Path
            || _session.Blocked(now)
            || _shared?.Session.Blocked(now) == true
            || Current.CanConfirm(now, _maxAge)
            || !_roaming.RegisterTcp(peer, commit)
        )
            return false;
        if (commit)
        {
            _session.RefreshPin();
            _shared?.Session.RefreshPin();
        }
        return true;
    }

    /// <summary>只接受本登记路径和邀请要求的设备, 禁止本机、匿名或尚未固定公钥的连接.</summary>
    /// <returns>可参与 TCP 认证的固定对端.</returns>
    private RoamingPeer? TcpPeer() =>
        _device != Guid.Empty
        && _roaming?.Find(Path) is { } peer
        && peer.Device != Guid.Empty
        && peer.Device != _device
        && (Path.ExpectedId is null || Path.ExpectedId == peer.Device)
        && (_session.Inviter == Guid.Empty || _session.Inviter == peer.Device)
            ? peer
            : null;

    /// <summary>独立读取最新协议状态, 不推进 UDP 测量、漫游或拓扑.</summary>
    internal TransportStatus Transport
    {
        get
        {
            lock (_sync)
            {
                var now = Now;
                var udp = Current.CanConfirm(now, _maxAge);
                if (_tcp is null || TcpPeer() is null)
                    return new(udp ? "UDP" : null, udp, "unverified", null);
                if (_session.Blocked(now) || _shared?.Session.Blocked(now) == true)
                    return new(null, false, "blocked", null);
                return _tcp.Status(udp);
            }
        }
    }

    /// <summary>只在两个已获准的精确目标间轮试. 双向回报连续时保持当前出站目标, 停报后恢复轮试.</summary>
    /// <param name="now">本机单调微秒数.</param>
    /// <param name="alternate">低频探测按组选择原地址或已保存的回程来源, 常规探测按时间轮试.</param>
    /// <returns>本轮质量帧的出站目标.</returns>
    private IPEndPoint? ProbeTarget(long now, bool? alternate)
    {
        if (_gateway is null || _destination is not null && !_destination.Equals(_gateway))
            return _destination
                ?? (
                    _fallback is not null && (alternate ?? now / 3_000_000 % 2 == 1)
                        ? _fallback
                        : _hint ?? _fallback
                );
        if (alternate.HasValue)
        {
            _viaOriginal = alternate.Value;
            _nextTrial = now + 3_000_000;
        }
        else if (_session.CanConfirm(now, _maxAge))
            _nextTrial = now + 3_000_000;
        else if (now >= _nextTrial)
        {
            _viaOriginal = _nextTrial != 0 && !_viaOriginal;
            _nextTrial = now + 3_000_000;
        }
        return _viaOriginal ? _fallback : _gateway;
    }

    /// <summary>只为已保存的精确回程来源选择原授权出站目标. 其他来源仍原路应答.</summary>
    /// <param name="source">实际收包来源.</param>
    /// <returns>本次已获准发送的端点.</returns>
    private IPEndPoint? ReplyTarget(IPEndPoint? source) =>
        _viaOriginal && _gateway is not null && _gateway.Equals(source) ? _fallback : source;

    /// <summary>检查专口发送节拍, 正式或临时会话按同一回程条件签名. 不影响接收和挑战应答.</summary>
    /// <param name="token">路径停止信号.</param>
    /// <returns>缓冲已经可复用.</returns>
    private Task SendFrameAsync(CancellationToken token)
    {
        lock (_sync)
        {
            var now = Now;
            if (!_session.TryScheduleProbe(now, out var alternate))
                return Task.CompletedTask;
            if (_shared is { Socket: not null, CanTry: true } shared && alternate.HasValue)
            {
                // 两个传输都已静默时, 按整组轮换, 每条授权仍只发三帧.
                if (alternate.Value)
                    return Task.CompletedTask;
                alternate = shared.AlternateOriginal(now);
            }
            if (now >= _lanHint.Until)
                _lanHint = default;
            if (now >= _observedHint.Until)
                _observedHint = default;
            if (
                (
                    _hint is not null
                    || _lanHint.Address is not null
                    || _observedHint.Address is not null
                )
                && _session.Neighbor(now, _maxAge).Direct != Guid.Empty
            )
            {
                _hint = null;
                _lanHint = _observedHint = default;
            }
            // 每个候选获得连续多帧和一次回程挑战的机会. 过期后回到原授权地址.
            var trial =
                alternate ?? now / 1_200_000 % 2 == 1
                    ? _observedHint.Address ?? _lanHint.Address
                    : _lanHint.Address ?? _observedHint.Address;
            // 隔离回环模拟时, 漫游线索也必须通过指定网关.
            var destination = trial is null
                ? ProbeTarget(now, alternate)
                : _loopbackGateway ?? trial;
            if (_configured is not null && destination is null)
                return Task.CompletedTask;
            var length =
                _hint is null && _session.WriteEnrollment(_sendFrame, now, _maxAge)
                    ? ProbeSession.EnrollmentSize
                    : _session.Write(_sendFrame, now, _maxAge);
            return length == 0
                ? Task.CompletedTask
                : SendAsync(_sendFrame.AsMemory(0, length), _session, destination, token);
        }
    }

    /// <summary>忽略轮换前旧操作的错误. 唤醒本网络的共享到期检查, 不立即重发.</summary>
    /// <param name="owner">发起操作时的会话.</param>
    /// <param name="error">操作系统报告的错误.</param>
    private void ReportError(ProbeSession owner, SocketError error)
    {
        lock (_sync)
        {
            if (owner == Current && owner.ReportError(error, Now))
            {
                _wake();
            }
        }
    }

    /// <summary>消费当前会话的明确断链通知.</summary>
    /// <returns>是否撤销本路径.</returns>
    internal bool TakeDown()
    {
        lock (_sync)
        {
            return Current.TakeDown();
        }
    }

    /// <summary>读取主路尚未确认的发送时间. 质量报告和短帧均在同一把锁内更新.</summary>
    /// <param name="now">检查时刻.</param>
    /// <returns>未确认首包时刻及是否确认失效.</returns>
    internal (long Since, bool Failed) Check(long now)
    {
        lock (_sync)
        {
            // 调度器已按单调时钟复核截止时间, 普通等待到期也无需再等下一次发包.
            return Current.Fast.Check(now, precise: true);
        }
    }

    /// <summary>取得已满足实发条件的最后复查时间.</summary>
    internal long Deadline
    {
        get
        {
            lock (_sync)
            {
                return Current.Fast.Deadline;
            }
        }
    }

    /// <summary>按到期时间发起一条挑战, 复核备用时只发到收到新鲜确认.</summary>
    /// <param name="now">调度时刻.</param>
    /// <param name="since">复核开始时刻, 零表示主动监测.</param>
    /// <returns>下次到期时刻.</returns>
    internal long Confirm(long now, long since)
    {
        lock (_sync)
        {
            var session = Current;
            if (since != 0 && session.Verified(since, now - 9_000))
            {
                return long.MaxValue;
            }
            var due = session.Fast.Due(since != 0);
            if (now < due)
            {
                return due;
            }
            if (
                !_confirming.IsCompletedSuccessfully
                || !session.WriteConfirm(_challenge, Now, _maxAge)
            )
            {
                return now + ProbeSession.IntervalMs * 1000;
            }
            if (_shared is { Active: true } shared)
            {
                if (
                    shared.Socket is null
                    || shared.Target is null
                    || !shared.CanSend(shared.Target, now)
                )
                    return now + ProbeSession.IntervalMs * 1000;
                _confirming = SendAsync(
                    _challenge,
                    session,
                    shared.Target,
                    _stop.Token,
                    shared.Socket
                );
            }
            else
                _confirming = SendAsync(
                    _challenge,
                    session,
                    ReplyTarget(_destination),
                    _stop.Token
                );
            return session.Fast.Due(since != 0);
        }
    }

    /// <summary>本机读取当前会话的累计接收和恢复控制动作, 不含端点或身份.</summary>
    internal RecoveryCounts Recovery
    {
        get
        {
            lock (_sync)
                return new(
                    _received,
                    _signedReceived,
                    _challenges,
                    _replies,
                    _promotions,
                    _viaOriginal
                );
        }
    }

    /// <summary>清理该路径的主动监测计数.</summary>
    internal void Disarm()
    {
        lock (_sync)
        {
            Current.Fast.Disarm();
        }
    }

    /// <summary>检查备用路径复核期内的新确认.</summary>
    /// <param name="since">发起复核的单调时间.</param>
    /// <param name="send">是否限制出向.</param>
    /// <param name="receive">是否限制入向.</param>
    internal void RequireConfirmation(long since, bool send, bool receive)
    {
        lock (_sync)
        {
            Current.RequireConfirmation(since, Now, send, receive);
        }
    }

    /// <summary>在最终撤销前重新检查确认, 保留有新鲜入向证据的方向.</summary>
    /// <param name="since">开始复核的单调时刻.</param>
    /// <returns>本次撤销的方向.</returns>
    internal (bool Outgoing, bool Incoming) Withdraw(long since)
    {
        lock (_sync)
        {
            if (Current.Verified(since))
            {
                return default;
            }
            var incoming = Current.LastIncoming < Math.Max(since, Now - Current.Fast.TimeoutUs);
            Current.Withdraw(Now, true, incoming);
            return (true, incoming);
        }
    }

    /// <summary>质量帧, 挑战和回复各自独占缓冲. 目的端点与生成报文的会话同时取定.</summary>
    /// <param name="frame">已认证的完整帧.</param>
    /// <param name="owner">发起操作时的会话.</param>
    /// <param name="destination">显式发送端点, 空值使用固定连接.</param>
    /// <param name="token">路径停止信号.</param>
    /// <param name="sharedSocket">发送时选定的共享监听实例, 专用端口发送时为空.</param>
    /// <returns>缓冲可以安全复用.</returns>
    private async Task SendAsync(
        ReadOnlyMemory<byte> frame,
        ProbeSession owner,
        IPEndPoint? destination,
        CancellationToken token,
        Socket? sharedSocket = null
    )
    {
        try
        {
            if (destination is null)
                await _socket.SendAsync(frame, SocketFlags.None, token);
            else
                await (sharedSocket ?? _socket).SendToAsync(
                    frame,
                    SocketFlags.None,
                    destination,
                    token
                );
        }
        catch (ObjectDisposedException) when (sharedSocket is not null)
        {
            // 配置编辑期间入口可先于本次在途的异步发送释放.
        }
        catch (OperationCanceledException) when (sharedSocket is not null)
        {
            // 共享入口重绑或原路径撤销.
        }
        catch (SocketException error)
        {
            ReportError(owner, error.SocketErrorCode);
        }
    }

    /// <summary>每 100 ms 最多尝试 24 次接收, 正常收包不逐包休眠. 超长包及错误同样消耗预算.</summary>
    /// <param name="token">停机信号.</param>
    /// <returns>收包循环已结束.</returns>
    private async Task ReceiveAsync(CancellationToken token)
    {
        await _ready.Task.WaitAsync(token);
        var frame = new byte[ProbeSession.FrameSize + 1];
        var reply = new byte[ProbeSession.SignedProofSize];
        long end = 0;
        int remaining = 0;
        while (!token.IsCancellationRequested)
        {
            if (remaining == 0 && Now < end)
            {
                await Task.Delay((int)Math.Max(1, (end - Now + 999) / 1000), token);
                continue;
            }
            var owner = _session;
            try
            {
                int length;
                IPEndPoint? source = null;
                if (_configured is null)
                    length = await _socket.ReceiveAsync(frame, SocketFlags.None, token);
                else
                {
                    var result = await _socket.ReceiveFromAsync(
                        frame,
                        SocketFlags.None,
                        _configured,
                        token
                    );
                    length = result.ReceivedBytes;
                    source = (IPEndPoint)result.RemoteEndPoint;
                }
                bool connected;
                Discovery.Signal? signal;
                Task? sending;
                lock (_sync)
                {
                    owner = _session;
                    var size = ProcessPacket(frame.AsSpan(0, length), source, reply, out connected);
                    signal = owner.TakeSignal();
                    sending =
                        size == 0
                            ? null
                            : SendAsync(
                                reply.AsMemory(0, size),
                                owner,
                                size == ProbeSession.ProofSize ? source : ReplyTarget(source),
                                token
                            );
                }
                if (sending is not null)
                {
                    await sending;
                }
                else if (connected)
                {
                    _connected(this);
                }
                if (signal is { } update)
                    _signal?.Invoke(this, update);
            }
            catch (SocketException error)
            {
                ReportError(owner, error.SocketErrorCode);
            }
            if (Now >= end)
            {
                end = Now + 100_000;
                remaining = 24;
            }
            remaining--;
        }
    }

    /// <summary>在路径锁内分流报文. 未通过回程验证的端口不能触发普通短确认, 测量或发现.</summary>
    /// <param name="frame">完整报文.</param>
    /// <param name="source">实际来源, 空值表示内核已过滤的固定对端.</param>
    /// <param name="reply">单次应答缓冲.</param>
    /// <param name="connected">是否出现新的双向质量报告.</param>
    /// <returns>允许发送的回复长度.</returns>
    private int ProcessPacket(
        ReadOnlySpan<byte> frame,
        IPEndPoint? source,
        Span<byte> reply,
        out bool connected
    )
    {
        connected = false;
        if (_shared is { } shared)
        {
            if (
                shared.Session.Blocked(Now)
                || shared.Active && shared.Session.CanConfirm(Now, _maxAge)
            )
                return 0;
            _session.RefreshPin();
        }
        _received++;
        if (frame.Length == ProbeSession.SignedProofSize)
            _signedReceived++;
        var now = Now;
        if (frame.Length == ProbeSession.EnrollmentSize)
        {
            if (source is null || source.Equals(_destination))
                connected = _session.ReadEnrollment(frame, now, _maxAge);
            return 0;
        }
        if (source is not null)
        {
            if (
                (!_session.CanRecoverAddress && !source.Address.Equals(_configured!.Address))
                || _session.CanRecoverAddress
                    && (
                        !PeerPath.IsUnicast(source.Address)
                        || IPAddress.IsLoopback(source.Address)
                            != IPAddress.IsLoopback(_configured!.Address)
                    )
                || source.Port < 1024
                || source.Port == _ownPublicPort && source.Address.Equals(_configured!.Address)
                || source.Equals(_socket.LocalEndPoint)
            )
                return 0;
            var alternate = !source.Equals(_destination);
            if (alternate && _preventUnverifiedMove && _session.CanRecoverAddress)
                return 0;
            if (alternate || frame.Length is ProbeSession.ProofSize or ProbeSession.SignedProofSize)
            {
                var action = _session.CheckPort(
                    frame,
                    source.Port,
                    alternate,
                    now,
                    _maxAge,
                    reply,
                    source.Address
                );
                if (action.Promote)
                {
                    _promotions++;
                    // 只在签名令牌与实际地址及端口全部匹配后沿用该挑战的出站方向.
                    _viaOriginal = _challengeViaOriginal && source.Equals(_gateway);
                    _nextTrial = now + 3_000_000;
                    _destination = source;
                    _hint = null;
                    _lanHint = _observedHint = default;
                }
                if (!action.Send)
                    return 0;
                if (frame.Length is ProbeSession.ProofSize or ProbeSession.SignedProofSize)
                {
                    _replies++;
                    return frame.Length;
                }
                _challenges++;
                _challengeViaOriginal = _viaOriginal && source.Equals(_gateway);
                return _session.ReturnProofSize;
            }
        }
        int size = 0;
        if (frame.Length == ProbeSession.ConfirmSize)
        {
            var request = _session.AcceptConfirm(frame, now, _maxAge);
            if (request != 0 && _session.WriteConfirm(reply, now, _maxAge, request))
                size = ProbeSession.ConfirmSize;
        }
        else
        {
            _session.Accept(frame, now, _maxAge);
            connected = _session.Connected;
            if (_shared is { Active: true } previous && _session.CanConfirm(now, _maxAge))
            {
                previous.Deactivate();
                connected = true;
            }
            if (connected && source is not null)
                _session.RememberVerifiedEndpoint(source);
        }
        if (_session.TakeConfirmation(now))
            _wake();
        return size;
    }

    /// <summary>在同一把锁内采集两个方向, 与网络读写互斥.</summary>
    /// <param name="maxAge">本次策略有效期.</param>
    /// <param name="minSamples">恢复出向测量需重新积累的报告数.</param>
    /// <returns>本机发送和接收方向的独立样本.</returns>
    internal (RouteObservation Outgoing, RouteObservation Incoming) Snapshot(
        int maxAge,
        int minSamples = 2
    )
    {
        if (
            _pending.IsFaulted
            || _confirming.IsFaulted
            || _receiver.IsCompleted
            || _shared?.Pending.IsFaulted == true
        )
        {
            throw new IOException("测量任务意外终止.");
        }
        lock (_sync)
        {
            var now = Now;
            _maxAge = maxAge;
            return (
                Current.Sample(Path.Path, true, now, maxAge, minSamples),
                Current.Sample(Path.Path, false, now, maxAge, minSamples)
            );
        }
    }

    /// <summary>等待收发退出后才释放固定端点和密钥.</summary>
    /// <returns>本链路已停止.</returns>
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try
        {
            await Task.WhenAll(
                _pending,
                _confirming,
                _receiver,
                _tcp?.DisposeAsync().AsTask() ?? RetiredTcp,
                _shared?.Pending ?? Task.CompletedTask
            );
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // 正常停机.
        }
        finally
        {
            _socket.Dispose();
            _session.Dispose();
            _shared?.Session.Dispose();
            _stop.Dispose();
        }
    }
}
