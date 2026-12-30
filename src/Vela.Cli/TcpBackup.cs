using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Vela.Core;

namespace Vela.Cli;

/// <summary>单条已保存路径的独立备用测量. 由原 UDP 调度器启停, 最多各一个入站和出站任务.</summary>
internal sealed class TcpBackup : IAsyncDisposable
{
    private const long Second = 1_000_000;
    private readonly IPEndPoint _local,
        _original,
        _remote;
    private readonly bool _dial,
        _mobile;
    private readonly Guid _device;
    private readonly RoamingStore _identity;
    private readonly PeerPath _path;
    private readonly Func<RoamingPeer, bool, bool>? _register;
    private readonly byte[] _sendKey,
        _receiveKey;
    private readonly byte[]? _deviceSend,
        _deviceReceive,
        _introducedKey;
    private readonly Lock _sync;
    private readonly Guid _clock;
    private readonly Action<TcpDiscovery, Discovery.Signal?>? _notify;
    private bool _udp;
    private Func<RoamingPeer, bool>? _check;
    private TaskCompletionSource<RoamingPeer?>? _verified;
    private CancellationTokenSource? _enabled;
    private Task _workers = Task.CompletedTask;
    private long _lostAt,
        _healthyAt;
    private volatile bool _failed;
    private volatile Reading? _reading;

    /// <summary>只有当前仍在线的认证连接可以撤销自己的读数.</summary>
    /// <param name="Dial">是否为拨号方.</param>
    /// <param name="At">本轮认证完成时刻.</param>
    /// <param name="RttUs">原测量帧的一次往返时间.</param>
    /// <param name="Setting">本轮同步所依据的本机许可.</param>
    /// <param name="Name">已认证设备本轮允许显示的名称.</param>
    /// <param name="Channel">已协商且双方许可的本连接发现区.</param>
    private sealed record Reading(
        bool Dial,
        long At,
        long RttUs,
        NameSetting? Setting,
        string? Name,
        TcpDiscovery? Channel
    );

    /// <summary>每次许可变化都替换引用, 关闭后立即重开也不能继承旧轮的显示名.</summary>
    /// <param name="Name">空串表示同意发现但没有显式名称.</param>
    /// <param name="Grant">同一次开启的许可. 改名只更换名称, 不撤销授权.</param>
    private sealed record NameSetting(string Name, object Grant);

    private volatile NameSetting? _setting;

    /// <summary>仅首轮扩展请求被对方关闭时计入兼容重试.</summary>
    private enum Attempt
    {
        Failed,
        Verified,
        RetryLegacy,
    }

    /// <summary>由路径锁内同步本地发现许可和显式名称, 不使用系统用户名或节点编号.</summary>
    /// <param name="name">未开启发现时为 null, 未设置别名时为空串.</param>
    internal void SetName(string? name)
    {
        if (_setting?.Name != name)
        {
            if (name is null)
                _reading?.Channel?.Clear();
            _setting = name is null ? null : new(name, _setting?.Grant ?? new object());
        }
    }

    /// <summary>只接受当前许可下仍在工作的连接和新鲜双向读数. 空串表示对端本轮明确撤销.</summary>
    internal string? RemoteName =>
        _setting is { } setting
        && _enabled is { IsCancellationRequested: false }
        && !_workers.IsCompleted
        && _reading is { } sample
        && ReferenceEquals(setting, sample.Setting)
        && PeerLink.Now - sample.At <= 3 * Second
            ? sample.Name
            : null;

    /// <summary>调用方持路径锁. 只返回当前许可、有效回程和同一获选连接拥有的控制区.</summary>
    /// <param name="now">单调微秒.</param>
    /// <param name="age">本地测量有效期.</param>
    /// <returns>可用于单跳发现的连接.</returns>
    internal TcpDiscovery? Active(long now, int age) =>
        !_udp
        && _setting is { } permission
        && _enabled is { IsCancellationRequested: false }
        && _reading is { Channel: { } channel } current
        && ReferenceEquals(permission.Grant, current.Setting?.Grant)
        && now - current.At <= Math.Min(2, age) * Second
        && channel.Discovery.Sharing
            ? channel
            : null;

    /// <summary>在同一路径锁内使用当前 TCP 实测, 不生成 UDP 质量窗口.</summary>
    /// <param name="channel">已核对的当前连接.</param>
    /// <param name="policy">本地策略.</param>
    /// <param name="reports">本轮已核验报告.</param>
    /// <returns>本条路径的实测往返.</returns>
    internal LinkReading Read(
        TcpDiscovery channel,
        RoutePolicy policy,
        List<LinkReading>? reports
    ) => channel.Reading(_reading!.At, _reading.RttUs, policy, reports);

    /// <summary>普通路径按原授权端点认证. 签名介绍及已固定的推荐另按双方设备和原专口派生独立方向.</summary>
    /// <param name="path">已保存的固定授权.</param>
    /// <param name="key">本网络派生密钥, 不保留原值.</param>
    /// <param name="device">本机设备编号.</param>
    /// <param name="identity">本网络签名存储.</param>
    /// <param name="local">UDP 当前已核准的实际绑定.</param>
    /// <param name="dial">允许从当前绑定向原配置目标主动发起连接.</param>
    /// <param name="mobile">已获准接受签名设备从新地址返回.</param>
    /// <param name="register">仅授权的手工路径提供登记操作.</param>
    /// <param name="sync">与路径共用的许可和登记锁.</param>
    /// <param name="clock">同网测量启动时钟, 默认只启用原测量及名称协议.</param>
    /// <param name="notify">路径锁外通知当前控制区的首次就绪或新事件.</param>
    /// <param name="introducedKey">仅限时临时验证可用的目标设备公钥, 不等同于本机已有登记.</param>
    internal TcpBackup(
        PeerPath path,
        ReadOnlySpan<byte> key,
        Guid device,
        RoamingStore identity,
        IPEndPoint local,
        bool dial,
        bool mobile,
        Func<RoamingPeer, bool, bool>? register = null,
        Lock? sync = null,
        Guid clock = default,
        Action<TcpDiscovery, Discovery.Signal?>? notify = null,
        byte[]? introducedKey = null
    )
    {
        _clock = clock;
        _notify = notify;
        _device = device;
        _identity = identity;
        _local = local;
        _path = path;
        _sync = sync ?? new();
        _original = PeerPath.Parse(path.Bind);
        _remote = PeerPath.Parse(path.Peer);
        if (path.ExpectedId is null && local.Equals(_original) && device != Guid.Empty)
            _register = register;
        _dial = dial;
        _mobile = mobile;
        if (
            path.ExpectedId is Guid expected
            && RoamingStore.Supports(path)
            && (mobile || introducedKey is not null)
        )
        {
            _introducedKey = introducedKey;
            _deviceSend = HMACSHA256.HashData(
                key,
                Encoding.ASCII.GetBytes(
                    $"Vela1|tcp-device|{device:N}|{_original.Port}|{expected:N}|{_remote.Port}"
                )
            );
            _deviceReceive = HMACSHA256.HashData(
                key,
                Encoding.ASCII.GetBytes(
                    $"Vela1|tcp-device|{expected:N}|{_remote.Port}|{device:N}|{_original.Port}"
                )
            );
        }
        else if (introducedKey is not null)
            throw new InvalidDataException("签名介绍只允许固定设备的推荐路径.");
        _sendKey = HMACSHA256.HashData(
            key,
            Encoding.ASCII.GetBytes($"Vela1|tcp|{path.LocalEndpoint}|{path.Peer}")
        );
        _receiveKey = HMACSHA256.HashData(
            key,
            Encoding.ASCII.GetBytes($"Vela1|tcp|{path.Peer}|{path.LocalEndpoint}")
        );
    }

    /// <summary>正式路径的当前源地址仍可主动拨向原授权目标.</summary>
    internal bool MayDial => CanDial(_original, _local, _remote, _dial);

    /// <summary>在路径锁内处理启停. 连续失去双向进展三秒才尝试, 恢复时间须超过 UDP 单次报告的有效期.</summary>
    /// <param name="now">单调微秒数.</param>
    /// <param name="udp">原口或共享口具有新鲜双向进展.</param>
    /// <param name="peer">此路径已固定的身份, 未登记时为空.</param>
    /// <param name="blocked">认证受限或已登记的设备不符合路径约束.</param>
    internal void Pulse(long now, bool udp, RoamingPeer? peer, bool blocked = false)
    {
        _udp = udp;
        if (udp || blocked)
            _reading?.Channel?.Clear();
        var denied = blocked || peer is null && (_register is null || _setting is null);
        if (udp || denied)
        {
            _lostAt = 0;
            if (_healthyAt == 0)
                _healthyAt = now;
            if (denied || now - _healthyAt >= 1_500_000)
                _enabled?.Cancel();
            return;
        }
        _healthyAt = 0;
        if (_lostAt == 0)
            _lostAt = now;
        if (now - _lostAt < 3 * Second || !_workers.IsCompleted)
            return;
        _enabled?.Dispose();
        _enabled = new();
        _failed = false;
        _workers = RunAsync(peer, _enabled.Token);
    }

    /// <summary>读取当前测量, 不唤醒探测. 已过期、已取消或已断开的连接不能选作备用.</summary>
    /// <param name="udp">是否仍有新鲜 UDP 双向进展.</param>
    /// <returns>独立的协议状态和本地往返时间.</returns>
    internal TransportStatus Status(bool udp)
    {
        var active = _enabled is { IsCancellationRequested: false } && !_workers.IsCompleted;
        if (!active && !_workers.IsCompleted)
            return new(udp ? "UDP" : null, udp, "stopping", null);
        if (active && _reading is { } sample && PeerLink.Now - sample.At <= 3 * Second)
            return new("TCP", udp, "ready", sample.RttUs / 1000.0);
        return new(
            udp ? "UDP" : null,
            udp,
            !active ? "standby"
                : _failed ? "unavailable"
                : "probing",
            null
        );
    }

    /// <summary>推荐专口仅返回已签名候选. 只有签名介绍允许复用正式路径按原公网目标获准的重绑源.</summary>
    /// <param name="check">应答与提交前核对来源、磁盘许可和身份.</param>
    /// <param name="token">管理循环的验证时限或撤销信号.</param>
    /// <returns>完整签名回程已完成的对端, 超时或撤销为空.</returns>
    internal async Task<RoamingPeer?> VerifyAsync(
        Func<RoamingPeer, bool> check,
        CancellationToken token
    )
    {
        if (
            _path.ExpectedId is not Guid expected
            || expected == Guid.Empty
            || expected == _device
            || !_local.Equals(_original)
                && (
                    _introducedKey is null
                    || !PeerPath.IsPublicEndpoint(_path.Peer)
                    || _path.Advertise is not null
                    || !MayDial
                )
            || _register is not null
            || _enabled is not null
        )
            return null;
        _check = check;
        _verified = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _enabled = CancellationTokenSource.CreateLinkedTokenSource(token);
        _workers = RunAsync(null, _enabled.Token);
        using var cancel = token.Register(() => _verified.TrySetResult(null));
        var peer = await _verified.Task;
        _enabled.Cancel();
        await _workers;
        return peer;
    }

    /// <summary>离开 UDP 路径锁后才处理 TCP 套接字. 即使不能监听也可单独拨出.</summary>
    /// <param name="peer">启用时核对的固定身份, 首配时为空.</param>
    /// <param name="token">回切、撤销或停机信号.</param>
    /// <returns>本路径所有连接和监听已经释放.</returns>
    private async Task RunAsync(RoamingPeer? peer, CancellationToken token)
    {
        await Task.Yield();
        try
        {
            await Task.WhenAll(
                ListenAsync(token),
                _dial ? DialAsync(peer, token) : Task.CompletedTask
            );
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // UDP 稳定恢复或配置已撤销.
        }
    }

    /// <summary>精确绑定专口, 每秒至多接纳一次. 仅固定身份或持有签名介绍的临时会话允许异址入站.</summary>
    /// <param name="token">路径停止信号.</param>
    /// <returns>监听已经释放.</returns>
    private async Task ListenAsync(CancellationToken token)
    {
        // 已登记路径先兼容原地址方向. 若对端无法认证此前导, 下一条独立连接尝试设备方向.
        // 两者都只接受同一固定签名身份, 每次连接均须重新挑战.
        var deviceDirection = false;
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var listener = new TcpListener(_local) { ExclusiveAddressUse = true };
                listener.Start(2);
                while (!token.IsCancellationRequested)
                {
                    using (var client = await listener.AcceptTcpClientAsync(token))
                    {
                        // 只承载可作废的测量. 拒绝来源或撤销会话时丢弃未完成探测, 避免旧连接阻止端口再次接管.
                        client.LingerState = new(true, 0);
                        var current = _identity.Find(_path);
                        if (
                            client.Client.RemoteEndPoint is IPEndPoint source
                            && PeerPath.IsUnicast(source.Address)
                            && IPAddress.IsLoopback(source.Address)
                                == IPAddress.IsLoopback(_local.Address)
                            && (
                                source.Address.Equals(_remote.Address)
                                || _mobile && current is not null
                                || _check is not null && _introducedKey is not null
                            )
                        )
                        {
                            var result = await MeasureAsync(
                                client,
                                current,
                                false,
                                token,
                                deviceDirection: deviceDirection
                            );
                            if (
                                current is not null
                                && _deviceSend is not null
                                && result == Attempt.Failed
                            )
                                deviceDirection = !deviceDirection;
                        }
                    }
                    await Task.Delay(1000, token);
                }
            }
            catch (SocketException)
            {
                _failed = true;
                await Task.Delay(10_000, token);
            }
        }
    }

    /// <summary>原绑定按既有显式授权拨号, 不要求虚拟网卡和对端在同一子网. 换源后仍须核实路由.</summary>
    /// <param name="original">配置中的绑定.</param>
    /// <param name="local">已实际绑定的测量端点.</param>
    /// <param name="remote">原授权对端.</param>
    /// <param name="allowed">当前路径允许主动访问原对端.</param>
    /// <returns>仅允许非自连、来源边界一致且符合已有主动发送约束的目标.</returns>
    internal static bool CanDial(
        IPEndPoint original,
        IPEndPoint local,
        IPEndPoint remote,
        bool allowed
    ) =>
        allowed
        && original.Port == local.Port
        && !local.Equals(remote)
        && IPAddress.IsLoopback(local.Address) == IPAddress.IsLoopback(remote.Address)
        && (IPAddress.IsLoopback(local.Address) || !local.Address.Equals(remote.Address))
        && (local.Equals(original) || RoamingRoute.Allows(local.Address, remote, true));

    /// <summary>主动连接只使用原配置端点. 不把漫游缓存、源端口或第三方线索当成 TCP 授权.</summary>
    /// <param name="peer">登记设备, 其编号仅用于错开双方首拨.</param>
    /// <param name="token">路径停止信号.</param>
    /// <returns>拨号连接已经释放.</returns>
    private async Task DialAsync(RoamingPeer? peer, CancellationToken token)
    {
        var first = peer is null
            ? string.CompareOrdinal(_path.LocalEndpoint, _path.Peer) < 0
            : _device.CompareTo(peer.Device) < 0;
        await Task.Delay(first ? 400 : 1600, token);
        var delay = 1000;
        var rejected = 0;
        while (!token.IsCancellationRequested)
        {
            if (_reading is not null)
            {
                await Task.Delay(1000, token);
                continue;
            }
            try
            {
                if (MayDial)
                {
                    using var client = new TcpClient(new IPEndPoint(_local.Address, 0));
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        timeout.CancelAfter(2000);
                        await client.ConnectAsync(_remote, timeout.Token);
                    }
                    // 单次意外断流仍重试新版. 连续两次拒绝扩展才尝试一条完整的旧版连接.
                    var result = await MeasureAsync(
                        client,
                        _identity.Find(_path),
                        true,
                        token,
                        rejected == 2
                    );
                    rejected = result == Attempt.RetryLegacy ? rejected + 1 : 0;
                    if (result != Attempt.Failed)
                        delay = 1000;
                }
            }
            catch (Exception error) when (error is SocketException or OperationCanceledException)
            {
                // 拒绝或超时只影响本轮 TCP.
            }
            _failed = true;
            await Task.Delay(delay, token);
            if (_verified is null)
                delay = Math.Min(30_000, delay * 2);
        }
    }

    /// <summary>同一连接交替挑战. 临时签名介绍全程核对指定公钥. 同时拨号时保留设备编号较小一方发起的连接.</summary>
    /// <param name="client">由调用方负责释放的单个连接.</param>
    /// <param name="peer">完整授权路径的固定公钥与编号, 缺少时必须先完成登记.</param>
    /// <param name="dial">本端是拨号方.</param>
    /// <param name="token">本路径停止信号.</param>
    /// <param name="legacy">本条新连接只尝试原有测量阶段.</param>
    /// <param name="deviceDirection">已登记推荐在独立的新连接中改用设备方向, 与此前的认证状态隔离.</param>
    /// <returns>本连接是否完成双向认证, 或需尝试旧版.</returns>
    private async Task<Attempt> MeasureAsync(
        TcpClient client,
        RoamingPeer? peer,
        bool dial,
        CancellationToken token,
        bool legacy = false,
        bool deviceDirection = false
    )
    {
        var result = Attempt.Failed;
        TcpProof? proof = null;
        try
        {
            client.NoDelay = true;
            using var stream = client.GetStream();
            var byDevice = deviceDirection || _introducedKey is not null;
            using var send = new AesGcm(byDevice ? _deviceSend! : _sendKey, 16);
            using var receive = new AesGcm(byDevice ? _deviceReceive! : _receiveKey, 16);
            var dual = dial && peer is not null && _deviceSend is not null;
            using var alternateSend = dual ? new AesGcm(_deviceSend!, 16) : null;
            using var alternateReceive = dual ? new AesGcm(_deviceReceive!, 16) : null;
            proof = new TcpProof(send, receive, _identity, _device, peer)
            {
                Clock = _clock,
                DeviceKeys = dual ? (alternateSend!, alternateReceive!) : null,
            };
            NameSetting? previous = null;
            NameSetting? setting = null;
            string? LocalName() => ReferenceEquals(setting, _setting) ? setting?.Name : null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(2000);
            if (_check is { } check)
            {
                bool Verify(RoamingPeer candidate, bool commit) =>
                    !timeout.IsCancellationRequested
                    && candidate.Path == _path
                    && candidate.Device == _path.ExpectedId
                    && (
                        _introducedKey is null
                        || _introducedKey.AsSpan().SequenceEqual(candidate.PublicKey)
                    )
                    && check(candidate);
                if (
                    peer is not null
                    || client.Client.RemoteEndPoint is not IPEndPoint actual
                    || !actual.Address.Equals(_remote.Address) && (dial || _introducedKey is null)
                )
                    return Attempt.Failed;
                var confirmed = await proof.StartAsync(
                    stream,
                    dial,
                    _path,
                    () => !timeout.IsCancellationRequested,
                    Verify,
                    timeout.Token
                );
                if (confirmed is null || !Verify(confirmed, true))
                    return Attempt.Failed;
                _verified!.TrySetResult(confirmed);
                return Attempt.Verified;
            }
            if (
                !legacy
                && (_register is not null || _path.ExpectedId is not null && peer is not null)
                && _setting is { } permissionAtStart
                && client.Client.RemoteEndPoint is IPEndPoint source
                && (source.Address.Equals(_remote.Address) || deviceDirection && peer is not null)
            )
            {
                bool Allowed() =>
                    !timeout.IsCancellationRequested
                    && ReferenceEquals(permissionAtStart, _setting);
                bool Register(RoamingPeer candidate, bool commit)
                {
                    // 先核实网络、方向和签名. 首配应答和最终提交均在 UDP 收发锁外核对文件.
                    if (!Allowed() || !_identity.CanRegisterTcp(candidate))
                        return false;
                    lock (_sync)
                        return Allowed()
                            && (
                                _register is not null
                                    ? _register(candidate, commit)
                                    : _path.ExpectedId == candidate.Device
                                        && _identity.Find(_path) is { } pin
                                        && pin.Device == candidate.Device
                                        && pin.PublicKey.AsSpan().SequenceEqual(candidate.PublicKey)
                            );
                }
                peer = await proof.StartAsync(
                    stream,
                    dial,
                    _path,
                    Allowed,
                    Register,
                    timeout.Token
                );
            }
            if (peer is null || timeout.IsCancellationRequested)
                return Attempt.Failed;
            while (!token.IsCancellationRequested)
            {
                if (!proof.MeasurementStarted)
                    timeout.CancelAfter(2000);
                setting = _setting;
                byte permission =
                    setting is null
                    || proof.Sharing && previous is not null && previous.Grant != setting.Grant
                        ? (byte)0
                    : ReferenceEquals(setting, previous) ? (byte)1
                    : (byte)2;
                var rtt = await proof.MeasureAsync(
                    stream,
                    dial,
                    timeout.Token,
                    permission,
                    legacy,
                    LocalName
                );
                if (rtt is null || timeout.IsCancellationRequested)
                    break;
                var measuredAt = PeerLink.Now;
                previous = permission != 0 && proof.Permission != 0 ? setting : null;
                Discovery.Signal? signal = null;
                bool connected = false;
                int interval = 1000;
                timeout.CancelAfter(Timeout.Infinite);
                lock (_sync)
                {
                    if (
                        _reading is { } current
                        && current.Dial != dial
                        && dial != (_device.CompareTo(peer.Device) < 0)
                    )
                        break;
                    if (token.IsCancellationRequested)
                        break;
                    if (
                        _udp
                        || permission == 0
                        || !proof.Sharing
                        || setting?.Grant != _setting?.Grant
                    )
                    {
                        proof.Channel?.Clear();
                        proof.Channel = null;
                    }
                    else
                    {
                        var channel = proof.Channel ??= new(
                            _identity,
                            peer,
                            proof.PeerClock,
                            proof.Segment,
                            _sync,
                            proof.Introductions
                        );
                        connected = _reading?.Channel != channel || !channel.Discovery.Sharing;
                        if (permission == 1 && proof.Permission == 1)
                        {
                            var changed = channel.Discovery.Authorize(proof.RemoteName);
                            signal = channel.Commit(measuredAt, rtt.Value);
                            if (!connected && changed)
                                signal ??= new(Discovery.Kind.Name, Guid.Empty, proof.RemoteName);
                        }
                        interval = channel.Interval;
                    }
                    _reading = new(
                        dial,
                        measuredAt,
                        rtt.Value,
                        setting,
                        setting is null ? null : proof.RemoteName,
                        proof.Channel
                    );
                    result = Attempt.Verified;
                }
                if ((connected || signal is not null) && proof.Channel is { } active)
                    _notify?.Invoke(active, signal);
                await Task.Delay(interval, token);
            }
        }
        catch (Exception error)
            when (error
                    is IOException
                        or SocketException
                        or OperationCanceledException
                        or CryptographicException
            )
        {
            // 断流、超时或鉴权失败均撤销本连接的读数, 交由有界重试处理.
            if (proof?.AwaitingVersionReply == true && error is IOException or SocketException)
                result = Attempt.RetryLegacy;
        }
        finally
        {
            lock (_sync)
            {
                if (_reading?.Dial == dial)
                {
                    _reading.Channel?.Clear();
                    _reading = null;
                }
                _failed = true;
            }
        }
        return result;
    }

    /// <summary>先撤销所有 I/O, 等待双方任务退出再擦除方向密钥.</summary>
    /// <returns>所有资源均已释放.</returns>
    public async ValueTask DisposeAsync()
    {
        _enabled?.Cancel();
        try
        {
            await _workers;
        }
        finally
        {
            _enabled?.Dispose();
            CryptographicOperations.ZeroMemory(_sendKey);
            CryptographicOperations.ZeroMemory(_receiveKey);
            if (_deviceSend is not null)
            {
                CryptographicOperations.ZeroMemory(_deviceSend);
                CryptographicOperations.ZeroMemory(_deviceReceive!);
            }
        }
    }
}
