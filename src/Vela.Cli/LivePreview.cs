using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Vela.Core;

namespace Vela.Cli;

/// <summary>同目标多路径独立判定. 后台逐轮采集, 状态读取不推进确认计数.</summary>
/// <param name="device">持久化的独立设备编号.</param>
/// <param name="loopbackGateway">仅供回环测试模拟专口不可达.</param>
internal sealed class LivePreview(Guid device, IPAddress? loopbackGateway = null) : IAsyncDisposable
{
    private readonly List<PeerLink> _links = [];
    private Socket? _sharedSocket;

    /// <summary>入口关闭或重新绑定时, 在路径表锁内一次替换所有测量的发送句柄.</summary>
    /// <param name="socket">由邀请入口独占的套接字, 空值表示停用共享传输.</param>
    internal void SetSharedSocket(Socket? socket)
    {
        lock (_sync)
        {
            _sharedSocket = socket;
            foreach (var link in _links)
                link.SetSharedSocket(socket);
        }
    }

    /// <summary>查找唯一的已授权路径, 不按源 IP 猜测归属, 不在表锁内回调.</summary>
    /// <param name="socket">当前监听实例.</param>
    /// <param name="destination">本机收件地址.</param>
    /// <param name="packet">完整共享测量帧.</param>
    /// <param name="found">之前匹配的路径.</param>
    /// <returns>所有已检查的路径都没有歧义.</returns>
    internal bool MatchShared(
        Socket socket,
        IPAddress destination,
        ReadOnlySpan<byte> packet,
        ref PeerLink? found
    )
    {
        lock (_sync)
        {
            if (_sharedSocket == socket)
                foreach (var link in _links)
                    if (link.MatchesShared(destination, packet))
                    {
                        if (found is not null)
                            return false;
                        found = link;
                    }
            return true;
        }
    }

    private RoamingStore? _roaming;
    private SharedTopology? _topology;
    private PeerPath[] _authorized = [];

    // 挂起的路径没有套接字. 每条授权路径最多保留局域网与实际观测两个线索, 跨过一次十秒选源周期.
    private readonly Dictionary<
        (PeerPath Path, bool Lan),
        (IPEndPoint Address, long Until)
    > _hints = [];

    /// <summary>仅返回当前授权尚未过期的候选, 用于按系统路由重选源地址.</summary>
    internal IPEndPoint? Hint(PeerPath path, bool lan)
    {
        lock (_sync)
            return _hints.TryGetValue((path, lan), out var hint) && hint.Until > PeerLink.Now
                ? hint.Address
                : null;
    }

    private readonly List<(
        PeerLink[] Paths,
        RouteObservation[] OutgoingSamples,
        RouteObservation[] IncomingSamples,
        RouteSelector Outgoing,
        RouteSelector Incoming
    )> _routes = [];
    private long _round;
    private long _changedRound;
    private TaskCompletionSource? _changed;
    private RoutePolicy _policy = new();
    private RouteDecision[] _directions = [];
    private RouteObservation[] _retrySamples = [];
    private DateTimeOffset? _sampledAtUtc;
    private Preview? _latest;
    private readonly long[] _retry = new long[16];

    /// <summary>读取最后一个完整快照, 不驱动判定或增加连续领先次数.</summary>
    internal Preview? Latest
    {
        get
        {
            lock (_sync)
            {
                return _sampledAtUtc.HasValue ? Snapshot() : null;
            }
        }
    }
    private Guid _clock = Guid.NewGuid();
    private byte[] _portContext = [];
    private readonly HashSet<string> _ignored = new(StringComparer.Ordinal);
    private readonly Lock _sync = new();
    private readonly HashSet<PeerLink> _connected = [];
    private bool _discover;
    private string? _name;
    private CancellationTokenSource? _sending;
    private Task? _sender;
    private readonly AutoResetEvent _wake = new(false);

    /// <summary>合并同时到达的断链和备用确认, 不在收包路径上获取网络锁.</summary>
    private void Wake() => _wake.Set();

    /// <summary>产生介绍的直连事件次数, 用于验证稳定连接不重复发布.</summary>
    internal int Publications { get; private set; }

    /// <summary>取得当前双向认证的直连标识, 不使用第三方提供的地址或身份.</summary>
    /// <param name="path">已保存路径.</param>
    /// <returns>当前可见的直连设备, 过期或未同意时为空标识.</returns>
    internal Guid Direct(PeerPath path) =>
        _links.Find(link => link.Path == path)?.Neighbor().Direct ?? Guid.Empty;

    /// <summary>同一网络内拒绝当前已忽略、已固定身份或已经直连的设备.</summary>
    /// <param name="id">邀请中经过验证的设备标识.</param>
    /// <returns>是否允许开始或完成新的入站验证.</returns>
    internal bool AllowsInvitation(Guid id) =>
        _discover
        && id != device
        && id != Guid.Empty
        && !_ignored.Contains(id.ToString("N"))
        && !_links.Any(link => link.Path.ExpectedId == id || link.Neighbor().Direct == id);

    /// <summary>只对本机凭据、双方身份与专属端口均匹配的公网推荐记录允许重选源地址.</summary>
    /// <param name="path">已保存且原地址不可绑定的路径.</param>
    /// <returns>按原推荐规则重新生成的固定记录完全一致.</returns>
    internal bool CanReselect(PeerPath path) =>
        path.Advertise is null
        && path.ExpectedId is Guid id
        && id != Guid.Empty
        && id != device
        && PeerPath.IsPublicEndpoint(path.Peer)
        && Discovery.Suggest(path, new(id, path.Peer), device, _portContext).ToPath(path.Local)
            == path;

    /// <summary>先验证并预绑定新端点. 保存成功才启用, 失败只回收本次新资源.</summary>
    /// <param name="paths">固定授权列表.</param>
    /// <param name="key">本次网络派生值, 未配置时为空.</param>
    /// <param name="rotate">是否丢弃全部旧认证.</param>
    /// <param name="policy">当前策略.</param>
    /// <param name="commit">持久化操作.</param>
    /// <param name="accepted">创建直连时原邀请所绑定的设备.</param>
    /// <param name="bindings">已保存路径的实际源地址, 空值表示等待. 首次加载时在此登记缺址路径.</param>
    /// <param name="previous">上次提交的运行期源地址, 用于确认是否可复用套接字.</param>
    /// <param name="roaming">本网络可选的设备签名和回程提示.</param>
    /// <param name="preventUnverifiedMove">签名存储不可用时禁止接纳地址变化.</param>
    /// <param name="allowed">当前重绑路径的原目标及最近认证端点是否分别可用.</param>
    /// <returns>变更后已关闭所有不再授权的测量.</returns>
    internal async Task ApplyAsync(
        PeerPath[] paths,
        byte[]? key,
        bool rotate,
        RoutePolicy policy,
        Action commit,
        IReadOnlyDictionary<string, Guid>? accepted = null,
        Dictionary<PeerPath, IPAddress?>? bindings = null,
        IReadOnlyDictionary<PeerPath, IPAddress?>? previous = null,
        RoamingStore? roaming = null,
        bool preventUnverifiedMove = false,
        (PeerPath Path, bool Original, bool Last)? allowed = null
    )
    {
        PeerStore.Validate(paths);
        var clock = rotate ? Guid.NewGuid() : _clock;
        var next = new List<PeerLink>();
        try
        {
            if (key is not null)
            {
                foreach (var path in paths)
                {
                    IPAddress? source = null;
                    if (
                        bindings is not null
                        && bindings.TryGetValue(path, out source)
                        && source is null
                    )
                        continue;
                    var existing = _links.Find(link => link.Path == path);
                    if (existing is not null && Equals(source, previous?.GetValueOrDefault(path)))
                    {
                        next.Add(existing);
                        continue;
                    }
                    try
                    {
                        next.Add(
                            new PeerLink(
                                path,
                                key,
                                policy.MaxAgeSeconds,
                                clock,
                                OnConnected,
                                device,
                                Wake,
                                loopbackGateway,
                                signal: OnSignal,
                                inviter: accepted?.GetValueOrDefault(path.Peer),
                                source: source,
                                roaming: rotate ? null : roaming,
                                preventUnverifiedMove: preventUnverifiedMove,
                                allowOriginal: allowed?.Path != path || allowed.Value.Original,
                                allowLast: allowed?.Path != path || allowed.Value.Last
                            )
                        );
                    }
                    catch (SocketException error)
                        when (bindings is not null
                            && previous is null
                            && error.SocketErrorCode == SocketError.AddressNotAvailable
                        )
                    {
                        // 只容忍从磁盘首次加载时丢失的本机地址. 新配置仍按原事务拒绝.
                        bindings[path] = null;
                    }
                }
            }
            commit();
        }
        catch
        {
            await Task.WhenAll(next.Except(_links).Select(link => link.DisposeAsync().AsTask()));
            throw;
        }
        var removed = _links.Except(next).ToArray();
        lock (_sync)
        {
            if (rotate)
            {
                if (key is not null)
                {
                    foreach (var link in next.Intersect(_links))
                    {
                        link.Rotate(key, clock);
                    }
                }
                _ignored.Clear();
                _connected.Clear();
            }
            _roaming = rotate ? null : roaming;
            _authorized = paths;
            foreach (
                var entry in _hints.Keys.Where(k => rotate || !paths.Contains(k.Path)).ToArray()
            )
                _hints.Remove(entry);
            _connected.ExceptWith(removed);
            foreach (var link in removed)
                link.SetSharedSocket(null);
            _links.Clear();
            _clock = clock;
            CryptographicOperations.ZeroMemory(_portContext);
            _portContext = key is null ? [] : HMACSHA256.HashData(key, "Vela/direct/1"u8);
            _links.AddRange(next);
            foreach (var link in next)
            {
                link.SetSharedSocket(_sharedSocket);
                link.Advertise(_discover, []);
                ApplyName(link);
                if (_discover && link.PairedDevice is Guid id)
                    foreach (var (entry, hint) in _hints)
                        if (entry.Path == link.Path && hint.Until > PeerLink.Now)
                            link.TryHint(id, hint.Address, entry.Lan, hint.Until);
                link.Start();
            }
            Reset(policy);
        }
        try
        {
            if (_links.Count == 0)
            {
                await StopSendingAsync();
            }
            else if (_sender is null)
            {
                _sending = new();
                var token = _sending.Token;
                _sender = Task.Factory.StartNew(
                    () => Send(token),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                );
            }
        }
        finally
        {
            if (rotate)
                foreach (var link in next)
                    await link.RetiredTcp;
            await Task.WhenAll(removed.Select(link => link.DisposeAsync().AsTask()));
        }
    }

    /// <summary>每个活动网络共用一个可唤醒调度线程, 全进程至多四个. 仅在锁外等待, 收发仍用独立的异步套接字.</summary>
    /// <param name="token">网络停机信号.</param>
    private void Send(CancellationToken token)
    {
        using var alarm = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134)
            ? new WindowsAlarm()
            : null;
        WaitHandle[] handles = alarm is null ? [] : [_wake, alarm];
        long qualityDue = 0;
        long deadline = long.MaxValue;
        // 重启或重置期间保留合并的断链提示, 只在得到完整快照后消费.
        bool signaled = true;
        while (!token.IsCancellationRequested)
        {
            long due;
            lock (_sync)
            {
                var now = PeerLink.Now;
                if (now >= deadline)
                {
                    deadline = long.MaxValue;
                }
                if (now >= qualityDue)
                {
                    Pulse();
                    qualityDue = now + ProbeSession.IntervalMs * 1000;
                }
                due = qualityDue;
                if (_sampledAtUtc.HasValue)
                {
                    for (int i = 0; i < _routes.Count; i++)
                    {
                        if (signaled)
                        {
                            HandleDown(i);
                        }
                        if (_routes[i].Paths.Length > 1)
                        {
                            due = Math.Min(due, CheckRoute(i, PeerLink.Now, ref deadline));
                        }
                    }
                    signaled = false;
                }
            }
            // 质量帧或其他分组先到期时先处理, 单调时钟复核实发下限.
            var delay = Math.Max(1, Math.Min(due, deadline) - PeerLink.Now);
            if (
                alarm is not null
                && (deadline != long.MaxValue || delay < 2_000)
                && delay <= 15_000
                && alarm.Arm(delay)
            )
            {
                signaled |= WaitHandle.WaitAny(handles, 50) == 0;
            }
            else
            {
                // Windows 短等待向下取整, 过早唤醒时再按单调时间补足余量, 不提前发包.
                var milliseconds =
                    alarm is not null && delay <= 15_000 ? delay / 1000 : (delay + 999) / 1000;
                signaled |= _wake.WaitOne((int)Math.Max(1, milliseconds));
            }
        }
    }

    /// <summary>明确断链时不等待静默超时. 只对该目标已就绪的备用重新验证, 其余方向保留原判定.</summary>
    /// <param name="index">目标分组下标.</param>
    private void HandleDown(int index)
    {
        var paths = _routes[index].Paths;
        var outgoing = _directions[2 * index];
        var incoming = _directions[2 * index + 1];
        bool send = false,
            receive = false;
        foreach (var link in paths)
        {
            if (link.TakeDown())
            {
                send |= outgoing.SelectedPath == link.Path.Path;
                receive |= incoming.SelectedPath == link.Path.Path;
            }
        }
        if (!send && !receive)
        {
            return;
        }
        var now = PeerLink.Now;
        for (int i = 0; i < paths.Length; i++)
        {
            if (
                send
                    && outgoing.Candidates[i].Score.HasValue
                    && outgoing.SelectedPath != paths[i].Path.Path
                || receive
                    && incoming.Candidates[i].Score.HasValue
                    && incoming.SelectedPath != paths[i].Path.Path
            )
            {
                paths[i].Confirm(now, now);
            }
        }
        Failover(index, now, send, receive);
    }

    /// <summary>有已就绪备用时才监视当前路径, 首次未确认时并行复核备用. 常态不重新评分或构造快照.</summary>
    /// <param name="index">目标分组下标.</param>
    /// <param name="now">本轮单调时间.</param>
    /// <param name="deadline">各目标最后一次挑战后的最早复查时间.</param>
    /// <returns>最早的下次探测时间.</returns>
    private long CheckRoute(int index, long now, ref long deadline)
    {
        var route = _routes[index];
        var outgoing = _directions[2 * index];
        var incoming = _directions[2 * index + 1];
        var next = RetryBackup(index, now);
        for (int i = 0; i < route.Paths.Length; i++)
        {
            var link = route.Paths[i];
            bool send = IsProtected(outgoing, i);
            bool receive = IsProtected(incoming, i);
            if (!send && !receive)
            {
                link.Disarm();
                continue;
            }
            var check = link.Check(now);
            if (check.Since != 0)
            {
                for (int j = 0; j < route.Paths.Length; j++)
                {
                    if (
                        i != j
                        && (
                            send && outgoing.Candidates[j].Score.HasValue
                            || receive && incoming.Candidates[j].Score.HasValue
                        )
                    )
                    {
                        var backup = route.Paths[j].Confirm(now, check.Since);
                        // 备用复核只在下一次主路检查时发出, 无需为其最短间隔额外唤醒.
                        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134))
                        {
                            next = Math.Min(next, backup);
                        }
                    }
                }
                if (check.Failed)
                {
                    var withdrawn = link.Withdraw(check.Since);
                    if (send && withdrawn.Outgoing || receive && withdrawn.Incoming)
                    {
                        Failover(
                            index,
                            check.Since,
                            send && withdrawn.Outgoing,
                            receive && withdrawn.Incoming
                        );
                        return Math.Min(next, now + 12_000);
                    }
                }
            }
            var probeAt = link.Confirm(now, 0);
            next = Math.Min(next, probeAt);
            if (check.Since != 0)
            {
                deadline = Math.Min(deadline, Math.Min(probeAt, link.Deadline));
            }
        }
        return next;
    }

    /// <summary>只保护已经选中且同一方向有可用备用的路径.</summary>
    /// <param name="direction">上个正式判定结果.</param>
    /// <param name="index">本路径编号.</param>
    /// <returns>是否需要独立快速检测.</returns>
    private static bool IsProtected(in RouteDecision direction, int index)
    {
        if (direction.SelectedPath != direction.Candidates[index].Path)
        {
            return false;
        }
        for (int i = 0; i < direction.Candidates.Length; i++)
        {
            if (i != index && direction.Candidates[i].Score.HasValue)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>只重判已失效的方向. 重新核对质量和备用的新鲜确认, 不让快速事件为正常质量切换增加票数.</summary>
    /// <param name="index">故障所属目标.</param>
    /// <param name="since">本次未确认的首包时刻.</param>
    /// <param name="send">是否重判出向.</param>
    /// <param name="receive">是否重判入向.</param>
    private void Failover(int index, long since, bool send, bool receive)
    {
        var route = _routes[index];
        var outgoing = _directions[2 * index];
        var incoming = _directions[2 * index + 1];
        for (int i = 0; i < route.Paths.Length; i++)
        {
            var link = route.Paths[i];
            link.RequireConfirmation(since, send, receive);
            var pair = link.Snapshot(_policy.MaxAgeSeconds, _policy.MinSamples);
            // 评分结果和采样共用方向缓冲. 未失效方向仍须保留原轮数据.
            if (send)
            {
                route.OutgoingSamples[i] = outgoing.Candidates[i].Score.HasValue
                    ? pair.Outgoing
                    : pair.Outgoing with
                    {
                        Expired = true,
                    };
            }
            if (receive)
            {
                route.IncomingSamples[i] = incoming.Candidates[i].Score.HasValue
                    ? pair.Incoming
                    : pair.Incoming with
                    {
                        Expired = true,
                    };
            }
        }
        var now = ProbeSession.Instant(PeerLink.Now);
        if (send)
        {
            StoreDecision(2 * index, Compare(route.Outgoing, now, route.OutgoingSamples));
            if (_directions[2 * index].SelectedPath == null)
            {
                _retry[2 * index] = since;
            }
        }
        if (receive)
        {
            StoreDecision(2 * index + 1, Compare(route.Incoming, now, route.IncomingSamples));
            if (_directions[2 * index + 1].SelectedPath == null)
            {
                _retry[2 * index + 1] = since;
            }
        }
        Publish();
    }

    /// <summary>慢备用的确认可能晚于主路失效. 新鲜确认唤醒后立即重查尚未选中路径的方向, 定时复查兜底, 不积累选优票数.</summary>
    /// <param name="index">目标分组下标.</param>
    /// <param name="now">调度时刻.</param>
    /// <returns>重查截止时刻.</returns>
    private long RetryBackup(int index, long now)
    {
        var route = _routes[index];
        long due = long.MaxValue;
        for (int slot = 2 * index; slot <= 2 * index + 1; slot++)
        {
            var since = _retry[slot];
            if (since == 0)
            {
                continue;
            }
            if (_directions[slot].SelectedPath != null || now - since > 1_200_000)
            {
                _retry[slot] = 0;
                continue;
            }
            due = now + 20_000;
            // 复查可能没有可用备用, 不能覆盖已发布的撤销依据.
            if (_retrySamples.Length != route.Paths.Length)
            {
                _retrySamples = new RouteObservation[route.Paths.Length];
            }
            var samples = _retrySamples;
            bool available = false;
            for (int i = 0; i < route.Paths.Length; i++)
            {
                var pair = route.Paths[i].Snapshot(_policy.MaxAgeSeconds, _policy.MinSamples);
                samples[i] = slot % 2 == 0 ? pair.Outgoing : pair.Incoming;
                available |= samples[i].Samples >= _policy.MinSamples && !samples[i].Expired;
            }
            if (available)
            {
                var selector = slot % 2 == 0 ? route.Outgoing : route.Incoming;
                var updated = Compare(selector, ProbeSession.Instant(PeerLink.Now), samples);
                if (updated.SelectedPath != null)
                {
                    var target = _directions[slot].Candidates;
                    samples.CopyTo(target, 0);
                    StoreDecision(slot, updated with { Candidates = target });
                    Publish();
                    _retry[slot] = 0;
                }
            }
        }
        return due;
    }

    /// <summary>最后一条路径移除时唤醒并等待调度线程退出. 释放网络前仍须等到所有接收回调结束.</summary>
    /// <returns>共享循环已经结束.</returns>
    private async Task StopSendingAsync()
    {
        if (_sending is null)
        {
            return;
        }
        _sending.Cancel();
        Wake();
        try
        {
            await _sender!;
        }
        finally
        {
            _sending.Dispose();
            _sending = null;
            _sender = null;
        }
    }

    /// <summary>复用质量帧调度, 先采集本机授权的直连读数, 再供各条会话独立筛选.</summary>
    private void Pulse()
    {
        if (_topology is null)
        {
            foreach (var link in _links)
                link.Pulse();
            return;
        }
        if (_topology.Refresh(_links, _policy) && _sampledAtUtc.HasValue)
        {
            _changedRound = _round + 1;
            Publish(_sampledAtUtc);
        }
        for (int i = 0; i < _links.Count; i++)
            _links[i].Pulse(_topology.Local, i);
    }

    /// <summary>单条正式路径也接收介绍者的实测读数. 只有双端独立证据才能合成拓扑边.</summary>
    private void ResetTopology()
    {
        _topology = _discover && _roaming is not null && _links.Count >= 1 ? new() : null;
        foreach (var link in _links)
            link.ResetSharing();
    }

    /// <summary>修改发现或推荐自动添加许可时通知观察者, 不产生推荐或重启会话.</summary>
    /// <param name="enabled">本机显式开关.</param>
    /// <param name="autoAddChanged">推荐自动添加许可是否变化.</param>
    internal void SetDiscovery(bool enabled, bool autoAddChanged = false)
    {
        lock (_sync)
        {
            var changed = _discover != enabled;
            _discover = enabled;
            if (changed)
                ResetTopology();
            if (!enabled)
            {
                _hints.Clear();
                _ignored.Clear();
            }
            foreach (var link in _links)
            {
                link.Advertise(enabled, []);
                ApplyName(link);
            }
            if ((changed || autoAddChanged) && _sampledAtUtc.HasValue)
            {
                _changedRound = _round + 1;
                Publish(_sampledAtUtc);
            }
        }
    }

    /// <summary>新直连或恢复后只介绍一次. 两条直连均支持签名介绍时, 双方各获对方的固定公钥.</summary>
    /// <param name="source">刚得到双向认证的直接伙伴.</param>
    private void OnConnected(PeerLink source)
    {
        lock (_sync)
        {
            if (!_links.Contains(source))
            {
                return;
            }
            _connected.Add(source);
            var current = source.Neighbor();
            if (!_discover || !current.Consent)
            {
                return;
            }
            if (source.PairedDevice == current.Direct)
                source.Signal(
                    current.Direct,
                    new(Discovery.Kind.LocalAddress, device, Endpoint: source.BoundEndpoint)
                );
            var offers = new List<Discovery.Neighbor>();
            foreach (var other in _connected)
            {
                var neighbor = other.Neighbor();
                if (!neighbor.Consent || neighbor.Direct == current.Direct)
                {
                    continue;
                }
                if (source.PairedDevice == current.Direct && other.PairedDevice == neighbor.Direct)
                {
                    if (other.ObservedEndpoint is string otherAddress)
                        source.Signal(
                            current.Direct,
                            new(
                                Discovery.Kind.ObservedAddress,
                                neighbor.Direct,
                                Endpoint: otherAddress
                            )
                        );
                    if (source.ObservedEndpoint is string sourceAddress)
                        other.Signal(
                            neighbor.Direct,
                            new(
                                Discovery.Kind.ObservedAddress,
                                current.Direct,
                                Endpoint: sourceAddress
                            )
                        );
                    // 后到设备无法得到旧会话的本机地址, 请先到的一端重新自报.
                    other.Signal(neighbor.Direct, new(Discovery.Kind.RequestAddress, device));
                }
                var sourceKey = source.IntroductionKey(current.Direct);
                var otherKey = other.IntroductionKey(neighbor.Direct);
                offers.Add(
                    new(
                        neighbor.Direct,
                        other.Path.Peer,
                        neighbor.Name,
                        Key: sourceKey is null ? null : otherKey
                    )
                );
                other.Advertise(
                    true,
                    [
                        new(
                            current.Direct,
                            source.Path.Peer,
                            current.Name,
                            Key: otherKey is null ? null : sourceKey
                        ),
                    ]
                );
            }
            if (offers.Count > 0)
            {
                source.Advertise(true, offers.ToArray());
                Publications++;
            }
        }
    }

    /// <summary>本网络显式设备名仅在双方许可和双向认证后发送. 改名不重置会话或选路.</summary>
    /// <param name="name">空值表示撤销分享.</param>
    internal void SetName(string? name)
    {
        lock (_sync)
        {
            _name = name;
            foreach (var link in _links)
                ApplyName(link);
        }
    }

    /// <summary>将本网络许可和别名同步至新建或已有的链路.</summary>
    /// <param name="link">当前网络的授权链路.</param>
    private void ApplyName(PeerLink link) => link.SetName(_name, _discover ? _name ?? "" : null);

    /// <summary>仅向已认证直连转递名称和请求. 签名请求须匹配目标的原授权端点和本机固定的公钥.</summary>
    /// <param name="source">收到新事件的直连.</param>
    /// <param name="signal">经认证且确认序号前进的事件.</param>
    private void OnSignal(PeerLink source, Discovery.Signal signal)
    {
        lock (_sync)
        {
            if (
                !_discover
                || !_connected.Contains(source)
                || source.Neighbor() is not { Consent: true } from
            )
                return;
            if (Discovery.AddressHint(signal.Type))
            {
                if (source.PairedDevice != from.Direct)
                    return;
                if (signal.Type == Discovery.Kind.RequestAddress && signal.Id == from.Direct)
                {
                    source.Signal(
                        from.Direct,
                        new(Discovery.Kind.LocalAddress, device, Endpoint: source.BoundEndpoint)
                    );
                    return;
                }
                if (
                    signal.Type is Discovery.Kind.ObservedAddress or Discovery.Kind.LanAddress
                    && signal.Endpoint is string hint
                )
                {
                    if (signal.Id == from.Direct || _roaming is null)
                        return;
                    bool lan = signal.Type == Discovery.Kind.LanAddress;
                    if (lan && PeerPath.IsPublicEndpoint(hint))
                        return;
                    var address = PeerPath.Parse(hint).Address;
                    foreach (var path in _authorized)
                    {
                        if (
                            _roaming.Find(path)?.Device != signal.Id
                            || path.Advertise is not null
                            || !RoamingStore.Supports(path, signal.Id)
                        )
                            continue;
                        var peer = PeerPath.Parse(path.Peer);
                        if (IPAddress.IsLoopback(peer.Address) != IPAddress.IsLoopback(address))
                            continue;
                        var now = PeerLink.Now;
                        if (
                            _hints.TryGetValue((path, lan), out var previous)
                            && previous.Until > now + 12_000_000
                        )
                            continue;
                        // 端口由双方原授权确定, 不采用第三方的专用端口.
                        var candidate = new IPEndPoint(address, peer.Port);
                        _hints[(path, lan)] = (candidate, now + 16_000_000);
                        _links
                            .Find(link => link.Path == path)
                            ?.TryHint(signal.Id, candidate, lan, now + 16_000_000);
                    }
                    return;
                }
            }
            foreach (var other in _connected)
            {
                if (
                    other == source
                    || other.Neighbor() is not { Consent: true } target
                    || target.Direct == from.Direct
                )
                    continue;
                if (
                    signal.Type == Discovery.Kind.LocalAddress
                    && signal.Id == from.Direct
                    && signal.Endpoint is string local
                    && other.PairedDevice == target.Direct
                )
                    other.Signal(
                        target.Direct,
                        new(Discovery.Kind.LanAddress, from.Direct, Endpoint: local)
                    );
                else if (signal.Type == Discovery.Kind.Name)
                    other.Signal(target.Direct, new(Discovery.Kind.Label, from.Direct, from.Name));
                else if (signal.Type == Discovery.Kind.KeyRequest && target.Direct == signal.Id)
                {
                    if (
                        signal.Endpoint == other.Path.Peer
                        && source.IntroductionKey(from.Direct) is { } sender
                        && other.IntroductionKey(target.Direct) is { } receiver
                        && receiver.AsSpan().SequenceEqual(signal.Key)
                        && other.Signal(
                            target.Direct,
                            new(
                                Discovery.Kind.KeyInvite,
                                from.Direct,
                                Endpoint: source.Path.Peer,
                                Key: sender
                            )
                        )
                    )
                        return;
                }
                else if (signal.Type == Discovery.Kind.Request && target.Direct == signal.Id)
                {
                    other.Signal(
                        target.Direct,
                        new(Discovery.Kind.Invite, from.Direct, from.Name, source.Path.Peer)
                    );
                    return;
                }
            }
        }
    }

    /// <summary>锁定用于本次验证的确切介绍路径, 不允许由同设备的其他来源替代.</summary>
    /// <param name="offer">当前来源编号和端点.</param>
    /// <param name="incoming">是否依赖对端主动请求.</param>
    /// <returns>本次专口验证的来源复查操作.</returns>
    /// <param name="key">原介绍会话附带的目标公钥, 普通介绍为空.</param>
    internal Func<bool>? SourceCheck(PeerSuggestion offer, bool incoming, out byte[]? key)
    {
        key = null;
        return _links
            .Find(link => link.Path.Path == offer.Via)
            ?.SourceCheck(offer, incoming, out key);
    }

    /// <summary>只经当前介绍路径申请临时验证. 签名介绍的请求绑定原端点和公钥.</summary>
    /// <param name="offer">已校验的本次推荐.</param>
    internal void Request(PeerSuggestion offer)
    {
        var via = _links.Find(link => link.Path.Path == offer.Via);
        if (!_discover || via?.Neighbor(saved: true) is not { Consent: true } current)
            return;
        var target = Guid.ParseExact(offer.Id[..32], "N");
        var item = current.Offers.FirstOrDefault(item =>
            item.Id == target && item.Endpoint == offer.Endpoint && !item.RecoveryExpired
        );
        if (
            item.Id != Guid.Empty
            && (
                item.Key is null
                || via.Neighbor().Offers.Any(active => ReferenceEquals(active.Key, item.Key))
            )
        )
            via.Signal(
                current.Direct,
                item.Key is null
                    ? new(Discovery.Kind.Request, target)
                    : new(Discovery.Kind.KeyRequest, target, Endpoint: item.Endpoint, Key: item.Key)
            );
    }

    /// <summary>按本地保存顺序只读取各路径的恢复计数, 不导出地址、名称或设备标识.</summary>
    /// <returns>挂起路径以空值占位.</returns>
    internal RecoveryCounts?[] Recovery()
    {
        lock (_sync)
            return _authorized
                .Select(path => _links.Find(link => link.Path == path)?.Recovery)
                .ToArray();
    }

    /// <summary>按当前网络授权顺序导出独立协议快照, 不包含设备编号或实际端点.</summary>
    /// <returns>挂起路径保留等待状态.</returns>
    internal TransportStatus[] Transports()
    {
        lock (_sync)
            return _authorized
                .Select(path =>
                    _links.Find(link => link.Path == path)?.Transport
                    ?? new TransportStatus(null, false, "waiting", null)
                )
                .ToArray();
    }

    /// <summary>获取当前实际持有专口的授权路径, 停止后其验证结果不能提交.</summary>
    /// <param name="path">原始已保存的授权.</param>
    /// <returns>仍实际绑定的正式路径, 不包括挂起路径.</returns>
    internal PeerLink? BoundLink(PeerPath path) => _links.Find(link => link.Path == path);

    /// <summary>复核换源后签名介绍的端口和目标. 原绑定只用于识别存档, 来源编号仍取当前接口.</summary>
    /// <param name="path">已保存的推荐.</param>
    /// <param name="current">当前来源形成的推荐.</param>
    /// <param name="bound">正式链路获准拨向原目标的实际绑定.</param>
    /// <param name="signed">本轮双向签名介绍提供公钥.</param>
    /// <returns>仅完整授权、原端口和当前本机源完全一致时允许恢复.</returns>
    internal PeerSuggestion? ReboundOffer(
        PeerPath path,
        PeerSuggestion current,
        string? bound,
        bool signed
    ) =>
        signed
        && CanReselect(path)
        && current.Peer == path.Peer
        && current.Bind == bound
        && PeerPath.Parse(current.Bind).Port == PeerPath.Parse(path.Bind).Port
        && current.Advertise is null
        && path.ExpectedId?.ToString("N") == current.Id[..32]
            ? current with
            {
                Bind = path.Bind,
            }
            : null;

    /// <summary>按当前推荐匹配已保存端点. 再次换源仅接受已获准的公网目标和有效签名介绍.</summary>
    /// <returns>仅尚未连通且仍有合法介绍的已授权路径.</returns>
    internal IEnumerable<PeerSuggestion> Recoverable()
    {
        if (!_discover || !_links.Any(link => link.Path.ExpectedId.HasValue))
            yield break;
        foreach (var via in _links)
        {
            if (via.Neighbor(saved: true) is not { Consent: true } current)
                continue;
            foreach (var item in current.Offers)
            {
                var saved = _links.Find(link => link.Path.ExpectedId == item.Id);
                if (
                    saved is null
                    || item.RecoveryExpired
                    || saved.Neighbor().Direct != Guid.Empty
                        && (item.Key is null || _roaming?.Find(saved.Path) is not null)
                )
                    continue;
                var offer = Discovery.Suggest(via.SuggestionSource, item, device, _portContext);
                if (saved.SuggestionSource != saved.Path)
                {
                    if (
                        ReboundOffer(saved.Path, offer, saved.RecoveryBind, item.Key is not null) is
                        { } currentOffer
                    )
                        yield return currentOffer;
                    continue;
                }
                if (offer.Bind != saved.Path.Bind && via.SuggestionSource != via.Path)
                    offer = Discovery.Suggest(via.Path, item, device, _portContext);
                if (offer.Bind == saved.Path.Bind && offer.Peer == saved.Path.Peer)
                    yield return offer;
            }
        }
    }

    /// <summary>按路径读取当前授权直连的名称. 仅支持名称协商的旧连接可本地显示, 不能为其他设备提供推荐.</summary>
    /// <returns>没有可信显示名时省略字段.</returns>
    internal Dictionary<string, string>? DeviceNames()
    {
        if (!_discover)
            return null;
        Dictionary<string, string>? names = null;
        foreach (var link in _links)
        {
            var current = link.Neighbor();
            var name = current.Consent ? current.Name : link.TcpName;
            if (name is null && current.Direct == Guid.Empty && link.Path.ExpectedId is Guid id)
                name = _links
                    .Select(other => other.Neighbor(saved: true))
                    .Where(view => view.Consent)
                    .SelectMany(view => view.Offers)
                    .FirstOrDefault(item => item.Id == id)
                    .Name;
            if (!string.IsNullOrEmpty(name))
                (names ??= [])[link.Path.Path] = name;
        }
        return names;
    }

    /// <summary>只介绍已双向确认且明确同意的邻居. 推荐编号和本机绑定均取自本轮有效来源.</summary>
    /// <returns>当前有效的待确认建议, 不向建议目标发送任何消息.</returns>
    /// <param name="detailed">只为新版详细状态附加来源读数.</param>
    internal PeerSuggestion[] Discover(bool detailed = false)
    {
        if (!_discover)
        {
            return [];
        }
        var direct = _links.Select(link => link.Neighbor()).ToArray();
        // 只检查本次读取的邻居快照. 没有获得同意的推荐时, 无需为去重和排序创建集合.
        if (!Array.Exists(direct, static view => view.Consent && view.Offers.Length != 0))
        {
            return [];
        }
        var known = direct.Select(view => view.Direct).ToHashSet();
        known.Add(device);
        foreach (var path in _authorized)
        {
            if ((path.ExpectedId ?? _roaming?.Find(path)?.Device) is Guid id)
            {
                known.Add(id);
            }
        }
        known.Add(Guid.Empty);
        var addresses = _authorized
            .SelectMany(path => new[] { path.Peer, path.Bind, path.LocalEndpoint })
            .ToHashSet();
        var result = new List<PeerSuggestion>();
        for (int i = 0; i < _links.Count; i++)
        {
            var view = direct[i];
            var link = _links[i];
            if (view.Consent)
            {
                foreach (var target in view.Offers)
                {
                    if (known.Contains(target.Id) || addresses.Contains(target.Endpoint))
                    {
                        continue;
                    }
                    try
                    {
                        var value = Discovery.Suggest(
                            link.SuggestionSource,
                            target,
                            device,
                            _portContext,
                            detailed
                        );
                        var candidate = SuggestedPath(value);
                        if (
                            !addresses.Contains(value.Peer)
                            && !addresses.Contains(value.Bind)
                            && !addresses.Contains(candidate.LocalEndpoint)
                            && !_ignored.Contains(value.Id[..32])
                        )
                        {
                            result.Add(value);
                        }
                    }
                    catch (InvalidDataException)
                    {
                        // 即使邻居已认证, 也不允许推荐未授权的地址范围.
                    }
                }
            }
        }
        return Merge(result);
    }

    /// <summary>按稳定设备标识分组, 同一设备下保留每个已认证来源和具体地址.</summary>
    /// <param name="items">所有可选方案.</param>
    /// <returns>每个目标只出现一项, 主项和其他来源均保留独立编号.</returns>
    internal static PeerSuggestion[] Merge(IEnumerable<PeerSuggestion> items) =>
        items
            .DistinctBy(item => item.Id)
            .OrderBy(item => item.Via, StringComparer.Ordinal)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .GroupBy(item => item.Id[..32])
            .Select(group => group.First() with { Alternatives = group.Skip(1).ToArray() })
            .ToArray();

    /// <summary>在当前发现周期忽略一条已核验的推荐.</summary>
    /// <param name="id">当前编号.</param>
    internal void Ignore(string id)
    {
        if (_ignored.Count >= 128)
        {
            throw new InvalidDataException("本次忽略列表已满, 可关闭发现.");
        }
        _ignored.Add(id[..32]);
    }

    /// <summary>生成独立端点和唯一的本地路径标签.</summary>
    /// <param name="item">经当前网络发现的单跳建议.</param>
    /// <param name="advertise">用户核对后的本机固定公网映射.</param>
    /// <returns>绑定已确认设备身份的固定路径.</returns>
    internal PeerPath SuggestedPath(PeerSuggestion item, string? advertise = null) =>
        item.ToPath(_links[0].Path.Local, advertise);

    /// <summary>参数变更时重置防抖状态并分配可复用的采样缓冲, 不重新绑定端口或重用已结束的会话.</summary>
    /// <param name="policy">经后台校验的策略.</param>
    internal void Reset(RoutePolicy policy)
    {
        lock (_sync)
        {
            _latest = null;
            _sampledAtUtc = null;
            _retrySamples = [];
            Array.Clear(_retry);
            foreach (var link in _links)
            {
                link.Disarm();
            }
            _policy = policy;
            ResetTopology();
            _routes.Clear();
            foreach (var group in _links.GroupBy(link => link.Path.Remote))
            {
                var local = group.First().Path.Local;
                var paths = group.ToArray();
                _routes.Add(
                    (
                        paths,
                        new RouteObservation[paths.Length],
                        new RouteObservation[paths.Length],
                        new($"{local}->{group.Key}", policy),
                        new($"{group.Key}->{local}", policy)
                    )
                );
            }
            _directions = new RouteDecision[2 * _routes.Count];
            _changedRound = _round + 1;
        }
    }

    /// <summary>串行复用各方向输入, 每次仍返回独立的预览结果. 即使没有任何端点也不回退到合成数据.</summary>
    /// <param name="policy">当前判定策略.</param>
    /// <returns>供 CLI 和桌面共用的状态.</returns>
    internal Preview Next(RoutePolicy policy)
    {
        lock (_sync)
        {
            Tick(policy);
            return Snapshot();
        }
    }

    /// <summary>每轮推进评分和防抖, 未读取时不构建对外快照.</summary>
    /// <param name="policy">当前判定策略.</param>
    internal void Tick(RoutePolicy policy)
    {
        lock (_sync)
        {
            if (_sender?.IsCompleted == true)
            {
                throw new IOException("测量发送任务意外终止.");
            }
            int index = 0;
            foreach (var route in _routes)
            {
                var outgoing = route.OutgoingSamples;
                var incoming = route.IncomingSamples;
                for (int i = 0; i < route.Paths.Length; i++)
                {
                    (outgoing[i], incoming[i]) = route
                        .Paths[i]
                        .Snapshot(policy.MaxAgeSeconds, policy.MinSamples);
                }
                var now = ProbeSession.Instant(PeerLink.Now);
                StoreDecision(index++, Compare(route.Outgoing, now, outgoing));
                StoreDecision(index++, Compare(route.Incoming, now, incoming));
            }
            if (!_sampledAtUtc.HasValue && _sender is not null)
            {
                Wake();
            }
            Publish();
        }
    }

    /// <summary>在同一网络锁内检查轮次并登记共享信号, 覆盖读完状态到请求等待之间的变更.</summary>
    /// <param name="round">客户端已读轮次.</param>
    /// <returns>变更提示, 不传递任何网络数据. 调用方负责等待时限.</returns>
    internal Task WhenChanged(long round)
    {
        lock (_sync)
        {
            if (round < _changedRound || round > _round)
            {
                return Task.CompletedTask;
            }
            return (_changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    /// <summary>持锁替换一个方向的决定. 指标更新不单独触发通知.</summary>
    /// <param name="slot">目标和方向对应的下标.</param>
    /// <param name="decision">完成判定的当前结果.</param>
    private void StoreDecision(int slot, RouteDecision decision)
    {
        if (_directions[slot].SelectedPath != decision.SelectedPath)
        {
            _changedRound = _round + 1;
        }
        _directions[slot] = decision;
    }

    /// <summary>持锁提交完整轮次, 仅配置变化时保留指标原时间.</summary>
    /// <param name="sampledAtUtc">未重新采样时的原时间, 重新判定后采用当前时间.</param>
    private void Publish(DateTimeOffset? sampledAtUtc = null)
    {
        if (_topology is not null)
        {
            if (!sampledAtUtc.HasValue && _topology.Refresh(_links, _policy))
                _changedRound = _round + 1;
            _topology.Evaluate(_links, _directions, _policy);
        }
        _round++;
        _sampledAtUtc = sampledAtUtc ?? DateTimeOffset.UtcNow;
        _latest = null;
        if (_changed is not null && _changedRound == _round)
        {
            _changed.TrySetResult();
            _changed = null;
        }
    }

    /// <summary>持锁按需导出已提交的轮次, 同一轮的多次读取复用独立副本.</summary>
    /// <returns>不引用内部采样缓冲的状态.</returns>
    private Preview Snapshot()
    {
        if (_latest is not null)
        {
            return _latest;
        }
        var directions = new DirectionPreview[_directions.Length];
        for (var i = 0; i < directions.Length; i++)
        {
            directions[i] = _directions[i].Snapshot();
        }
        return _latest = new(
            _round,
            directions.Length == 0 ? "idle" : "live",
            _sampledAtUtc!.Value,
            directions,
            false
        )
        {
            RemoteLinks = _topology?.Links,
            RouteSuggestions = _topology?.Suggestions,
        };
    }

    /// <summary>同一对实例的同向最低时钟差作为共享基线, 保留稳定路径间的延迟差. 不混合不同设备的时钟.</summary>
    /// <param name="selector">单向判定器.</param>
    /// <param name="now">内部单调时刻.</param>
    /// <param name="samples">同目标的最新样本.</param>
    /// <returns>相对延迟判定结果.</returns>
    internal static RouteDecision Compare(
        RouteSelector selector,
        DateTimeOffset now,
        RouteObservation[] samples
    )
    {
        Guid clock = default;
        long minimum = long.MaxValue;
        bool mixed = false;
        foreach (ref readonly var sample in samples.AsSpan())
        {
            if (sample.Samples == 0)
            {
                continue;
            }
            mixed |= clock != default && clock != sample.Clock;
            clock = sample.Clock;
            minimum = Math.Min(minimum, sample.MinimumUs);
        }
        for (int i = 0; i < samples.Length; i++)
        {
            ref var sample = ref samples[i];
            if (sample.Samples == 0)
            {
                continue;
            }
            if (mixed)
            {
                sample.Failed = true;
            }
            else if (sample.MinimumUs != minimum)
            {
                sample.DelayMs += ((double)sample.MinimumUs - minimum) / 1000;
            }
        }
        return selector.Decide(now, samples);
    }

    /// <summary>并行取消所有收发任务, 确保单实例锁释放前关闭套接字.</summary>
    /// <returns>全部已退出.</returns>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopSendingAsync();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(_portContext);
            try
            {
                await Task.WhenAll(_links.Select(link => link.DisposeAsync().AsTask()));
            }
            finally
            {
                _wake.Dispose();
            }
        }
    }
}
