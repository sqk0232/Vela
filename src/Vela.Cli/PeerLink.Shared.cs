using System.Net;
using System.Net.Sockets;
using Vela.Core;

namespace Vela.Cli;

/// <summary>专口和共享口各自维护随机会话与测量窗口. 同一路径只向选路发布其中一份.</summary>
internal sealed partial class PeerLink
{
    private SharedProbe? _shared;

    /// <summary>共享回程和双向质量报告均已通过后才切换读数.</summary>
    private ProbeSession Current => _shared is { Active: true } shared ? shared.Session : _session;

    /// <summary>共享传输每条路径的有界候选和独立回程状态, 仅在路径锁内访问.</summary>
    /// <param name="session">本路径独立的共享会话.</param>
    /// <param name="local">已授权的实际绑定 IP.</param>
    /// <param name="peer">原配置对端.</param>
    /// <param name="allowOriginal">此源地址能主动访问原对端.</param>
    private sealed class SharedProbe(
        ProbeSession session,
        IPAddress local,
        IPEndPoint peer,
        bool allowOriginal
    )
    {
        internal readonly ProbeSession Session = session;
        internal readonly IPAddress Local = local;
        internal readonly IPAddress Remote = peer.Address;
        internal readonly byte[] Frame = new byte[ProbeSession.FrameSize];
        internal readonly long StartAt = Now + 2_000_000;
        internal Task Pending = Task.CompletedTask;
        internal Socket? Socket;
        internal bool Active;
        internal IPEndPoint? Source;
        internal IPEndPoint? Target;
        internal IPEndPoint? ChallengeTarget;
        internal long HandshakeUntil;
        internal bool TrySource;
        internal bool Wildcard;
        private IPEndPoint? _checkedTarget;
        private long _checkedUntil;
        private readonly IPEndPoint? _original =
            allowOriginal && !local.Equals(peer.Address)
                ? new(peer.Address, PeerInvitation.Port)
                : null;
        private (IPEndPoint? Target, long Until) _lan,
            _observed;
        private long _nextTrial;
        private int _trial;
        private long _originalAt;
        private bool _alternate;

        /// <summary>是否能主动尝试共享口, 无路由的被动路径不占用原端口的离线轮次.</summary>
        internal bool CanTry => Target is not null || _original is not null;

        /// <summary>通配监听由系统决定出站源. 不把其他接口的质量计给原绑定, 切换目标立即重查.</summary>
        /// <param name="target">本次精确发件目标.</param>
        /// <param name="now">单调微秒数.</param>
        /// <returns>显式绑定已匹配或系统选源仍与授权相同.</returns>
        internal bool CanSend(IPEndPoint target, long now)
        {
            if (!Wildcard || now < _checkedUntil && target.Equals(_checkedTarget))
                return true;
            if (!Local.Equals(RoamingRoute.SourceFor(target)))
                return false;
            _checkedTarget = target;
            _checkedUntil = now + 1_000_000;
            return true;
        }

        /// <summary>每次专口低频发包组只切换一次原候选.</summary>
        /// <param name="now">单调微秒数.</param>
        /// <returns>该组使用的专口候选.</returns>
        internal bool AlternateOriginal(long now)
        {
            if (now >= _originalAt)
            {
                _alternate = !_alternate;
                _originalAt = now + 1_200_000;
            }
            return _alternate;
        }

        /// <summary>只在前一候选到期后轮换. 同一批数据必须留足至少两帧和回程挑战的时间.</summary>
        /// <param name="path">完整原授权.</param>
        /// <param name="store">当前网络的设备登记.</param>
        /// <param name="now">单调微秒数.</param>
        /// <param name="age">策略有效期秒数.</param>
        /// <returns>本轮实际发送目标. 新鲜握手期间维持候选以便验签, 不主动探测未经许可的地址.</returns>
        internal IPEndPoint? Select(PeerPath path, RoamingStore store, long now, int age)
        {
            if (
                !Session.CanRecoverAddress
                && Target is { } current
                && (
                    !current.Address.Equals(Remote)
                    || Source is { } from && !from.Address.Equals(Remote)
                )
            )
            {
                var remaining = store.Find(path) is { } owner ? store.Alternates(owner) : [];
                if (
                    !Allowed(current.Address)
                    || Source is { } incoming && !Allowed(incoming.Address)
                )
                    Deactivate();

                bool Allowed(IPAddress ip) =>
                    ip.Equals(Remote)
                    || remaining.Exists(candidate => candidate.Address.Equals(ip));
            }
            if (Source is not null)
            {
                if (now < HandshakeUntil || Session.HasReports(now, age))
                    return Target;
                // 不能向下一候选附带旧会话的推荐和拓扑, 也不能继承尚未返回的挑战.
                Deactivate();
            }
            if (now < _nextTrial)
                return Target;
            _nextTrial = now + 1_200_000;
            var candidates = new List<IPEndPoint>();
            if (now < _lan.Until)
            {
                _nextTrial = Math.Min(_nextTrial, _lan.Until);
                Add(_lan.Target);
            }
            if (now < _observed.Until)
            {
                _nextTrial = Math.Min(_nextTrial, _observed.Until);
                Add(_observed.Target);
            }
            var saved = store.Shared(path);
            Add(saved?.Target);
            Add(_original);
            if (store.Find(path) is { } pin)
            {
                if (pin.Endpoint is { } last)
                    Add(new(PeerPath.Parse(last).Address, PeerInvitation.Port));
                foreach (var other in store.Alternates(pin))
                    Add(other);
            }
            Target = candidates.Count == 0 ? null : candidates[_trial++ % candidates.Count];
            return Target;

            void Add(IPEndPoint? item)
            {
                if (
                    item is not null
                    && !candidates.Contains(item)
                    && (item == _original || RoamingRoute.Allows(Local, item, true))
                )
                    candidates.Add(item);
            }
        }

        /// <summary>只接纳同网同设备通过路由检查的短时提示, 不沿用介绍者自己的专口.</summary>
        /// <param name="address">已登记设备的候选地址.</param>
        /// <param name="lan">是否为本地网段线索.</param>
        /// <param name="until">线索截止的单调微秒数.</param>
        internal void Hint(IPEndPoint address, bool lan, long until)
        {
            var hint = (address, until);
            if (lan)
                _lan = hint;
            else
                _observed = hint;
            _nextTrial = 0;
            _trial = 0;
        }

        /// <summary>撤销发现后立即失效所有未经验证的介绍候选.</summary>
        internal void ClearHints()
        {
            if (
                Source is null
                && Target is not null
                && (Target.Equals(_lan.Target) || Target.Equals(_observed.Target))
            )
                Deactivate();
            _lan = _observed = default;
            _nextTrial = 0;
        }

        /// <summary>解绑或专口恢复后不再发布共享会话状态. 后续接管重新进行回程挑战.</summary>
        internal void Deactivate()
        {
            Active = false;
            Source = Target = ChallengeTarget = null;
            _nextTrial = HandshakeUntil = 0;
            _checkedUntil = 0;
            Session.DetachShared();
        }
    }

    /// <summary>公钥已可靠落盘. 先隔离两个入口未验签的旧会话, 再允许新握手按已登记设备重连.</summary>
    internal void FinishIntroduction()
    {
        lock (_sync)
        {
            _session.KeepUnverifiedPeer();
            _shared?.Session.KeepUnverifiedPeer();
            _roaming!.FinishIntroduction(Path);
        }
    }

    /// <summary>共享套接字由入口释放. 显式绑定的模拟入口不能用于其他地址.</summary>
    /// <param name="socket">当前唯一入口或停用信号.</param>
    internal void SetSharedSocket(Socket? socket)
    {
        lock (_sync)
        {
            if (_shared is not { } shared || shared.Socket == socket)
                return;
            if (
                socket?.LocalEndPoint is IPEndPoint local
                && !IPAddress.Any.Equals(local.Address)
                && !local.Address.Equals(shared.Local)
            )
                socket = null;
            shared.Socket = socket;
            shared.Wildcard =
                socket?.LocalEndPoint is IPEndPoint actual && actual.Address.Equals(IPAddress.Any);
            if (socket is null)
                shared.Deactivate();
        }
    }

    /// <summary>按实际本机地址和网络方向密钥筛选. 此处不产生确认或消耗路径握手额度.</summary>
    /// <param name="destination">系统提供的收包地址.</param>
    /// <param name="packet">完整报文.</param>
    /// <returns>是否是本路径的候选报文.</returns>
    internal bool MatchesShared(IPAddress destination, ReadOnlySpan<byte> packet)
    {
        lock (_sync)
            return _shared is { Socket: not null } shared
                && destination.Equals(shared.Local)
                && shared.Session.Matches(packet);
    }

    /// <summary>优先原有专口. 共享口在独立核实签名后才能被选用, 待验时允许发送签名声明.</summary>
    /// <param name="shared">本路径共享口状态.</param>
    /// <param name="now">单调微秒数.</param>
    /// <returns>本次发包完成, 或本轮无需发包.</returns>
    private Task SendSharedAsync(SharedProbe shared, long now)
    {
        var session = shared.Session;
        if (
            now < shared.StartAt && shared.Source is null
            || !session.TryScheduleProbe(now, out var alternate)
            || alternate == false && shared.Source is null
        )
            return Task.CompletedTask;
        session.RefreshPin();
        var target = shared.Select(Path, _roaming!, now, _maxAge);
        if (target is null || !shared.CanSend(target, now))
            return Task.CompletedTask;
        var length =
            (shared.Active || session.AwaitingKey)
            && session.WriteEnrollment(shared.Frame, now, _maxAge)
                ? ProbeSession.EnrollmentSize
                : session.Write(shared.Frame, now, _maxAge);
        return length == 0
            ? Task.CompletedTask
            : SendAsync(
                shared.Frame.AsMemory(0, length),
                session,
                target,
                _stop.Token,
                shared.Socket
            );
    }

    /// <summary>保持当前回程以交换签名, 验证通过才激活共享口. 在路径锁内更新状态, 回调在锁外执行.</summary>
    /// <param name="socket">实际收包的共享套接字.</param>
    /// <param name="frame">已由短标签唯一定位的整帧.</param>
    /// <param name="source">系统提供的实际来源.</param>
    /// <param name="reply">当前入口独占的应答缓冲.</param>
    /// <returns>回包或回调已结束, 可再次收件.</returns>
    internal ValueTask ReceiveSharedAsync(
        Socket socket,
        ReadOnlyMemory<byte> frame,
        IPEndPoint source,
        byte[] reply
    )
    {
        bool connected;
        Discovery.Signal? signal;
        lock (_sync)
        {
            var now = Now;
            if (
                _shared is not { } shared
                || shared.Socket != socket
                || _stop.IsCancellationRequested
                || _session.CanConfirm(now, _maxAge)
                || _session.Blocked(now)
                || shared.Session.Blocked(now)
            )
                return default;
            var session = shared.Session;
            session.RefreshPin();
            if (
                !PeerPath.IsUnicast(source.Address)
                || IPAddress.IsLoopback(source.Address) != IPAddress.IsLoopback(shared.Local)
                || source.Address.Equals(shared.Local)
                || !source.Address.Equals(shared.Remote)
                    && (
                        _roaming!.Find(Path) is not { } pin
                        || !(
                            session.CanRecoverAddress
                                && RoamingRoute.Allows(shared.Local, source, false)
                            || _roaming
                                .Alternates(pin)
                                .Exists(endpoint => endpoint.Address.Equals(source.Address))
                                && RoamingRoute.Allows(shared.Local, source, true)
                        )
                    )
            )
                return default;
            _received++;
            if (frame.Length == ProbeSession.SignedProofSize)
                _signedReceived++;
            var alternate =
                !source.Equals(shared.Source)
                || now >= shared.HandshakeUntil && !session.HasReports(now, _maxAge);
            if (alternate || frame.Length is ProbeSession.ProofSize or ProbeSession.SignedProofSize)
            {
                var action = session.CheckPort(
                    frame.Span,
                    source.Port,
                    alternate,
                    now,
                    _maxAge,
                    reply,
                    source.Address
                );
                if (action.Promote && shared.ChallengeTarget is { } verified)
                {
                    // 只在内存中试用本次挑战证实的出站目标和实际入站来源.
                    shared.Active = false;
                    shared.Source = source;
                    shared.Target = verified;
                    shared.TrySource = false;
                    shared.HandshakeUntil = now + 1_200_000;
                    shared.ChallengeTarget = null;
                    _promotions++;
                }
                if (!action.Send)
                    return default;
                var target =
                    shared.Target ?? shared.Select(Path, _roaming!, now, _maxAge) ?? source;
                int size;
                if (frame.Length is ProbeSession.ProofSize or ProbeSession.SignedProofSize)
                {
                    _replies++;
                    size = frame.Length;
                }
                else
                {
                    _challenges++;
                    size = session.ReturnProofSize;
                    if (!target.Equals(source))
                    {
                        if (shared.TrySource)
                            target = source;
                        shared.TrySource = !shared.TrySource;
                    }
                    shared.ChallengeTarget = target;
                }
                if (!shared.CanSend(target, now))
                    return default;
                return new(
                    SendAsync(reply.AsMemory(0, size), session, target, _stop.Token, socket)
                );
            }
            if (frame.Length == ProbeSession.ConfirmSize)
            {
                var request = session.AcceptConfirm(frame.Span, now, _maxAge);
                if (session.TakeConfirmation(now))
                    _wake();
                return
                    request != 0
                    && shared.CanSend(shared.Target!, now)
                    && session.WriteConfirm(reply, now, _maxAge, request)
                    ? new(
                        SendAsync(
                            reply.AsMemory(0, ProbeSession.ConfirmSize),
                            session,
                            shared.Target!,
                            _stop.Token,
                            socket
                        )
                    )
                    : default;
            }
            if (frame.Length == ProbeSession.EnrollmentSize)
                connected = session.ReadEnrollment(frame.Span, now, _maxAge);
            else
            {
                session.Accept(frame.Span, now, _maxAge);
                connected = session.Connected;
            }
            if (session.TakeConfirmation(now))
                _wake();
            if (connected && session.CanConfirm(now, _maxAge))
            {
                shared.Active = true;
                session.RememberShared(source, shared.Target!);
                _session.ResetSharing();
                _session.Fast.Disarm();
                _wake();
            }
            signal = session.TakeSignal();
        }
        if (connected)
            _connected(this);
        if (signal is { } update)
            _signal?.Invoke(this, update);
        return default;
    }
}
