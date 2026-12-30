using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Vela.Core;

namespace Vela.Cli;

/// <summary>后台唯一的 UDP 共享入口. 邀请及配置仍由管理循环处理, 测量直接交给已授权的路径.</summary>
/// <param name="slots">本后台的所有网络.</param>
/// <param name="address">测试时限制为单个回环地址, 正常运行接收本机 IPv4 单播.</param>
/// <param name="loopbackPort">回环测试可注入独占冲突端口, 不触及已有后台.</param>
internal sealed class InvitationInbox(
    NetworkSlot[] slots,
    IPAddress? address = null,
    int? loopbackPort = null
) : IAsyncDisposable
{
    private readonly byte[] _frame = new byte[ProbeSession.FrameSize + 1];
    private readonly byte[] _reply = new byte[ProbeSession.SignedProofSize];
    private readonly Dictionary<NetworkSlot, Dictionary<Guid, long>> _seen = [];
    private readonly List<Pending> _pending = [];
    private readonly Dictionary<
        (NetworkSlot Slot, string Source),
        (int Attempts, long Due, long Expires)
    > _attempts = [];
    private Task? _suggestionsDue;
    private Task? _bindingsDue;
    private Task? _listenerDue;
    private readonly Dictionary<
        (NetworkSlot Slot, PeerPath Path),
        (int Attempt, Task? Due)
    > _outgoing = [];
    private volatile Socket? _socket;
    private volatile bool _acceptInvitations;
    private long _receiveUntil;
    private int _receiveBudget;
    private Task<SocketReceiveMessageFromResult?>? _receive;
    private readonly CancellationTokenSource _stop = new();

    /// <summary>验证任务最多存活五秒. 关闭或切换网络时立即取消并回收.</summary>
    /// <param name="Slot">唯一匹配的网络.</param>
    /// <param name="Path">临时反向路径.</param>
    /// <param name="Id">邀请身份.</param>
    /// <param name="Timeout">本次握手时限.</param>
    /// <param name="Result">双向验证完成时刻.</param>
    /// <param name="Suggestion">有效推荐的来源编号, 单端邀请为空.</param>
    /// <param name="Incoming">本网络只接收对方经共同邻居提交的定向请求.</param>
    /// <param name="Saved">本机已明确保存的推荐只补充签名, 不消耗新增路径名额.</param>
    private sealed record Pending(
        NetworkSlot Slot,
        PeerPath Path,
        Guid Id,
        CancellationTokenSource Timeout,
        Task<PeerInvitation.Verification> Result,
        string? Suggestion,
        bool Incoming,
        bool Saved
    );

    /// <summary>邀请收件、验证完成或重试到期之一. 没有发现、保存路径及待重绑目标时不等待.</summary>
    internal Task? Ready { get; private set; }

    /// <summary>当前有界临时握手数, 永不计入正式测量路径.</summary>
    internal int PendingCount => _pending.Count;

    /// <summary>手动配置仍优先使用任何约定端口, 包括邀请端口. 先让出绑定再重新核实入口.</summary>
    internal void ReleaseListener()
    {
        var socket = _socket;
        _socket = null;
        if (socket is not null)
            foreach (var slot in slots)
                slot.Measurements.SetSharedSocket(null);
        socket?.Dispose();
    }

    /// <summary>本地确认或路径编辑优先使用本槽端口, 不取消其他槽或直接入站的握手.</summary>
    /// <param name="slot">正在编辑的网络.</param>
    /// <returns>临时推荐会话均已让出绑定.</returns>
    internal async Task ReleaseSuggestionsAsync(NetworkSlot slot)
    {
        foreach (
            var item in _pending
                .Where(item => item.Slot == slot && item.Suggestion is not null)
                .ToArray()
        )
            await CancelAsync(item);
    }

    /// <summary>不接纳尚未提交的结果, 等待套接字释放.</summary>
    /// <param name="item">管理循环持有的验证任务.</param>
    /// <returns>临时资源已释放.</returns>
    private async Task CancelAsync(Pending item)
    {
        item.Timeout.Cancel();
        await item.Result;
        item.Timeout.Dispose();
        _pending.Remove(item);
    }

    /// <summary>启动、管理操作和端口占用重试时检查入口. 无法区分的邀请不匹配.</summary>
    /// <param name="changed">主动修改过授权或开关的网络, 不再接纳其旧握手.</param>
    /// <returns>入口和有界重试已与当前配置一致.</returns>
    internal async Task RefreshAsync(NetworkSlot? changed = null)
    {
        foreach (var slot in slots)
        {
            slot.Ambiguous =
                slot.InvitationKey is { } key
                && slots.Any(other =>
                    other != slot
                    && other.InvitationKey is { } value
                    && key.AsSpan().SequenceEqual(value)
                );
            slot.InvitationError = slot.Ambiguous
                ? "多个已开启发现的网络使用相同凭据, 无法区分直连邀请."
                : null;
        }
        var active = slots
            .Where(slot => slot.InvitationKey is not null && slot.InvitationError is null)
            .ToArray();
        _acceptInvitations = active.Length > 0;
        var listen = _acceptInvitations || Array.Exists(slots, static slot => slot.IsLive);
        _listenerDue = null;
        if (!listen)
            ReleaseListener();
        if (_socket is null && _receive is not null)
        {
            await _receive;
            _receive = null;
        }
        if (listen && _socket is null)
        {
            try
            {
                _socket = new Socket(
                    AddressFamily.InterNetwork,
                    SocketType.Dgram,
                    ProtocolType.Udp
                );
                _socket.ExclusiveAddressUse = true;
                _socket.SetSocketOption(
                    SocketOptionLevel.IP,
                    SocketOptionName.PacketInformation,
                    true
                );
                var port =
                    address is not null && IPAddress.IsLoopback(address) && loopbackPort.HasValue
                        ? loopbackPort.Value
                        : PeerInvitation.Port;
                _socket.Bind(new IPEndPoint(address ?? IPAddress.Any, port));
                foreach (var slot in slots)
                    slot.Measurements.SetSharedSocket(_socket);
                _receive = ReceiveAsync(_socket);
            }
            catch (Exception error)
                when (error
                        is SocketException
                            or NotSupportedException
                            or System.Security.SecurityException
                )
            {
                ReleaseListener();
                _listenerDue = Task.Delay(10_000, _stop.Token);
                foreach (var slot in slots)
                    if (slot.IsLive || active.Contains(slot))
                        slot.InvitationError ??=
                            $"无法监听 UDP {PeerInvitation.Port}, 共享测量和直连邀请不可用. 请核对端口及权限.";
            }
        }
        foreach (var item in _pending.ToArray())
        {
            if (
                changed != item.Slot
                && active.Contains(item.Slot)
                && (
                    item.Suggestion is null
                        ? item.Slot.InvitationError is null
                        : item.Saved || item.Incoming || item.Slot.CanAutoAdd
                )
            )
                continue;
            await CancelAsync(item);
        }
        foreach (var key in _attempts.Keys.ToArray())
            if (!key.Slot.CanCheckSuggestions)
                _attempts.Remove(key);

        // 每次新增、启用或启动最多发三次. 保留已完成标记, 读状态或添加另一条路径不会触发重发.
        foreach (var entry in _outgoing.Keys.ToArray())
            if (
                !active.Contains(entry.Slot)
                || !entry.Slot.Paths.Contains(entry.Path)
                || !entry.Slot.CanInvite(entry.Path)
            )
                _outgoing.Remove(entry);
        foreach (var slot in active)
        foreach (var path in slot.Paths)
            if (slot.CanInvite(path))
                _outgoing.TryAdd((slot, path), (0, Task.CompletedTask));
        Schedule();
    }

    /// <summary>合并管理等待. 地址缺失时即便没有活动链路或未启用发现也会低频唤醒.</summary>
    private void Schedule()
    {
        var tasks = new List<Task>();
        if (_receive is not null)
            tasks.Add(_receive);
        if (_listenerDue is not null)
            tasks.Add(_listenerDue);
        if (Array.Exists(slots, static slot => slot.CanCheckSuggestions))
            tasks.Add(_suggestionsDue ??= Task.Delay(1000, _stop.Token));
        else
            _suggestionsDue = null;
        if (Array.Exists(slots, static slot => slot.NeedsBindingCheck))
            tasks.Add(_bindingsDue ??= Task.Delay(10_000, _stop.Token));
        else
            _bindingsDue = null;
        tasks.AddRange(_pending.Select(item => item.Result));
        foreach (var (_, due) in _outgoing.Values)
            if (due is not null)
                tasks.Add(due);
        Ready = tasks.Count switch
        {
            0 => null,
            1 => tasks[0],
            _ => Task.WhenAny(tasks),
        };
    }

    /// <summary>共享套接字只挂一次异步接收. 测量不唤醒管理循环, 每 100 ms 限制总收件预算.</summary>
    /// <param name="socket">当前独占监听端口.</param>
    /// <returns>收件元数据或可忽略的失败.</returns>
    private async Task<SocketReceiveMessageFromResult?> ReceiveAsync(Socket socket)
    {
        try
        {
            var any = new IPEndPoint(IPAddress.Any, 0);
            while (socket == _socket)
            {
                if (_receiveBudget == 0 && PeerLink.Now < _receiveUntil)
                {
                    await Task.Delay(
                        (int)Math.Max(1, (_receiveUntil - PeerLink.Now + 999) / 1000),
                        _stop.Token
                    );
                    continue;
                }
                var packet = await socket.ReceiveMessageFromAsync(
                    _frame,
                    SocketFlags.None,
                    any,
                    _stop.Token
                );
                if (socket != _socket)
                    return null;
                if (PeerLink.Now >= _receiveUntil)
                {
                    _receiveUntil = PeerLink.Now + 100_000;
                    _receiveBudget = 512;
                }
                _receiveBudget--;
                if (packet.ReceivedBytes == PeerInvitation.Size)
                {
                    if (!_acceptInvitations)
                        continue;
                    await Task.Delay(15, _stop.Token);
                    return socket == _socket ? packet : null;
                }
                if (
                    packet.ReceivedBytes
                        is >= ProbeSession.ConfirmSize
                            and <= ProbeSession.FrameSize
                    && (packet.SocketFlags & SocketFlags.Truncated) == 0
                    && packet.RemoteEndPoint is IPEndPoint { Port: >= 1024 } source
                    && packet.PacketInformation.Address is { } destination
                    && Match(socket, destination, _frame.AsSpan(0, packet.ReceivedBytes))
                        is { } link
                )
                    await link.ReceiveSharedAsync(
                        socket,
                        _frame.AsMemory(0, packet.ReceivedBytes),
                        source,
                        _reply
                    );
            }
            return null;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested || socket != _socket)
        {
            return null;
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException)
        {
            if (socket == _socket)
                await Task.Delay(15);
            return null;
        }
    }

    /// <summary>全后台仅接受唯一的方向标签匹配. 之后仍须在所属路径内校验完整报文和回程.</summary>
    /// <param name="socket">本轮监听实例.</param>
    /// <param name="destination">实际本机收件地址.</param>
    /// <param name="packet">完整报文.</param>
    /// <returns>唯一候选或空值.</returns>
    private PeerLink? Match(Socket socket, IPAddress destination, ReadOnlySpan<byte> packet)
    {
        PeerLink? found = null;
        foreach (var slot in slots)
            if (!slot.Measurements.MatchShared(socket, destination, packet, ref found))
                return null;
        return found;
    }

    /// <summary>固定入口不回包. 经完整认证后才登记 nonce 和一个有界的专属端口验证任务.</summary>
    /// <param name="packet">内核提供的源地址、目的地址和数据长度.</param>
    private void Receive(SocketReceiveMessageFromResult packet)
    {
        if (
            packet.ReceivedBytes != PeerInvitation.Size
            || (packet.SocketFlags & SocketFlags.Truncated) != 0
            || packet.RemoteEndPoint is not IPEndPoint { Port: >= 1024 } source
            || packet.PacketInformation.Address is not { } destination
        )
            return;
        var now = PeerLink.Now;
        var nonce = new Guid(_frame.AsSpan(0, 16));
        foreach (var slot in slots)
        {
            if (slot.InvitationKey is not { } key || slot.InvitationError is not null)
                continue;
            var id = PeerInvitation.Open(
                key,
                _frame.AsSpan(0, packet.ReceivedBytes),
                source.Address,
                destination,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            );
            if (id == Guid.Empty)
                continue;
            if (!_seen.TryGetValue(slot, out var seen))
                _seen[slot] = seen = [];
            foreach (var entry in seen)
                if (entry.Value <= now)
                    seen.Remove(entry.Key);
            if (
                seen.Count >= 128
                || !seen.TryAdd(nonce, now + (2L * PeerInvitation.LifetimeSeconds + 1) * 1_000_000)
            )
                return;
            var path = slot.Reverse(destination, source.Address);
            Begin(slot, path, id, null);
            return;
        }
    }

    /// <summary>两种握手共用每槽剩余路径数和全局绑定限制, 同一设备同一时刻只试一个来源.</summary>
    /// <param name="slot">已授权网络.</param>
    /// <param name="path">临时固定端点.</param>
    /// <param name="id">必须由目标证明的设备标识.</param>
    /// <param name="suggestion">推荐来源编号, 入站邀请为空.</param>
    /// <param name="incoming">接收对方的定向请求.</param>
    /// <returns>是否消费了验证机会. 仅临时被其他任务占用时延后.</returns>
    /// <param name="saved">不增加正式路径的推荐恢复.</param>
    private bool Begin(
        NetworkSlot slot,
        PeerPath path,
        Guid id,
        string? suggestion,
        bool incoming = false,
        bool saved = false
    )
    {
        if (
            !saved
                && _pending.Count(item => item.Slot == slot && !item.Saved) >= 8 - slot.Paths.Length
            || _pending.Any(item =>
                item.Path.Bind == path.Bind || item.Slot == slot && item.Id == id
            )
        )
            return false;
        var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            if (
                slot.BeginInvitation(path, id, suggestion, incoming, timeout.Token, saved) is
                { } result
            )
            {
                _pending.Add(new(slot, path, id, timeout, result, suggestion, incoming, saved));
                return true;
            }
        }
        catch
        {
            timeout.Dispose();
            throw;
        }
        timeout.Dispose();
        return true;
    }

    /// <summary>从仍有效的已认证来源选择候选. 每个来源一分钟最多三次, 不重发推荐或向邀请端口发包.</summary>
    /// <returns>已失效的临时握手已经结束.</returns>
    private async Task CheckSuggestionsAsync()
    {
        var now = PeerLink.Now;
        foreach (var entry in _attempts)
            if (entry.Value.Expires <= now)
                _attempts.Remove(entry.Key);
        foreach (var slot in slots)
        {
            if (!slot.CanCheckSuggestions)
                continue;
            var offers = slot.Suggestions().Concat(slot.Recoverable()).ToArray();
            foreach (var pending in _pending.ToArray())
                if (
                    pending.Slot == slot
                    && pending.Suggestion is not null
                    && !offers.Any(item =>
                        item.Id == pending.Suggestion && (!pending.Incoming || item.Requested)
                    )
                )
                    await CancelAsync(pending);
            foreach (var item in offers)
            {
                var saved = slot.Paths.Any(path =>
                    path.Bind == item.Bind && path.Peer == item.Peer && path.ExpectedId.HasValue
                );
                if (!saved && !slot.CanAutoAdd && !item.Requested)
                    continue;
                var key = (slot, item.Id);
                var attempt = _attempts.GetValueOrDefault(key);
                if (
                    attempt.Attempts >= 3
                    || attempt.Due > now
                    || attempt.Attempts == 0 && _attempts.Keys.Count(k => k.Slot == slot) >= 128
                )
                    continue;
                try
                {
                    if (saved)
                    {
                        var path = slot.Paths.First(path =>
                            path.Bind == item.Bind
                            && path.Peer == item.Peer
                            && path.ExpectedId.HasValue
                        );
                        if (!Begin(slot, path, path.ExpectedId!.Value, item.Id, saved: true))
                            continue;
                        if (!item.Requested)
                            slot.RequestSaved(item);
                    }
                    else
                    {
                        var path = item.ToPath(slot.Paths[0].Local);
                        if (!Begin(slot, path, path.ExpectedId!.Value, item.Id, !slot.CanAutoAdd))
                            continue;
                    }
                }
                catch (Exception error) when (IsInvalid(error))
                {
                    // 冲突或授权失效仅拒绝此次推荐, 不影响已授权的入站邀请.
                }
                _attempts[key] = (
                    attempt.Attempts + 1,
                    now + (attempt.Attempts == 0 ? 8_000_000 : 20_000_000),
                    attempt.Attempts == 0 ? now + 60_000_000 : attempt.Expires
                );
            }
        }
    }

    /// <summary>管理线程复核授权后仅向原本明确保存的单个地址发送, 不沿推荐扩散.</summary>
    /// <param name="entry">已登记的主动简易路径.</param>
    /// <param name="attempt">本批次数.</param>
    /// <returns>停止或安排一次有限重试.</returns>
    private async Task SendAsync((NetworkSlot Slot, PeerPath Path) entry, int attempt)
    {
        var packet = entry.Slot.Invite(entry.Path);
        if (packet is not null)
        {
            try
            {
                using var sender = new Socket(
                    AddressFamily.InterNetwork,
                    SocketType.Dgram,
                    ProtocolType.Udp
                );
                sender.Bind(new IPEndPoint(PeerPath.Parse(entry.Path.Bind).Address, 0));
                await sender.SendToAsync(
                    packet,
                    SocketFlags.None,
                    new IPEndPoint(PeerPath.Parse(entry.Path.Peer).Address, PeerInvitation.Port),
                    _stop.Token
                );
            }
            catch (SocketException)
            {
                // UDP 暂不可达仅消耗本次机会, 已有专属端口的正常探测继续.
            }
        }
        _outgoing[entry] = (
            attempt + 1,
            packet is null || attempt >= 2
                ? null
                : Task.Delay(attempt == 0 ? 2_000 : 6_000, _stop.Token)
        );
    }

    /// <summary>处理一批就绪事件. 所有正式提交与本地管道编辑使用同一事件循环.</summary>
    /// <returns>下一批等待已登记.</returns>
    internal async Task ProcessAsync()
    {
        if (_listenerDue?.IsCompleted == true)
            await RefreshAsync();
        if (_bindingsDue?.IsCompleted == true)
        {
            _bindingsDue = null;
            await CheckBindingsAsync();
        }
        foreach (var item in _pending.Where(item => item.Result.IsCompleted).ToArray())
        {
            _pending.Remove(item);
            using var timeout = item.Timeout;
            try
            {
                var at = await item.Result;
                if (!timeout.IsCancellationRequested && at.At != 0)
                    await item.Slot.AcceptAsync(
                        item.Path,
                        item.Id,
                        at,
                        item.Suggestion,
                        item.Incoming,
                        item.Saved
                    );
            }
            catch (Exception error) when (IsInvalid(error))
            {
                if (item.Suggestion is null)
                    item.Slot.InvitationError =
                        "未保存直连邀请. 请核对路径冲突、配置和写入权限后重新开启发现.";
            }
        }
        if (_receive is { IsCompleted: true })
        {
            var message = await _receive;
            if (message.HasValue)
            {
                try
                {
                    Receive(message.Value);
                }
                catch (Exception error) when (IsInvalid(error))
                {
                    // 磁盘异常、端点冲突或授权变化时不发起临时测量.
                }
            }
            _receive = _socket is null ? null : ReceiveAsync(_socket);
        }
        foreach (
            var entry in _outgoing.Where(item => item.Value.Due?.IsCompleted == true).ToArray()
        )
            await SendAsync(entry.Key, entry.Value.Attempt);
        if (_suggestionsDue?.IsCompleted == true)
        {
            _suggestionsDue = null;
            await CheckSuggestionsAsync();
        }
        Schedule();
    }

    /// <summary>首次加载所有固定端口后及以后每次重试, 仅让成功恢复的简易路径重新获得邀请次数.</summary>
    /// <returns>各槽已独立尝试恢复.</returns>
    internal async Task CheckBindingsAsync()
    {
        if (!Array.Exists(slots, static slot => slot.NeedsBindingCheck))
            return;
        HashSet<IPAddress> local;
        try
        {
            local = NetworkInterface
                .GetAllNetworkInterfaces()
                .Where(nic => nic.OperationalStatus == OperationalStatus.Up)
                .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
                .Select(item => item.Address)
                .Where(address => address.AddressFamily == AddressFamily.InterNetwork)
                .ToHashSet();
        }
        catch (NetworkInformationException)
        {
            // 枚举失败时保留当前配置, 下一轮再检查.
            return;
        }
        bool changed = false;
        foreach (var slot in slots)
        {
            if (!slot.NeedsBindingCheck)
                continue;
            try
            {
                changed |= await slot.RetryBindingsAsync(ip =>
                    IPAddress.IsLoopback(ip) || local.Contains(ip)
                );
            }
            catch (Exception error) when (IsInvalid(error))
            {
                // 不以磁盘授权变化或损坏的配置替换既有会话.
            }
        }
        if (changed)
            await RefreshAsync();
    }

    /// <summary>收到邀请时本地配置、绑定或持久化异常只拒绝本次加入.</summary>
    /// <param name="error">入站校验或保存阶段的异常.</param>
    /// <returns>是否为可拒绝的本地错误.</returns>
    private static bool IsInvalid(Exception error) =>
        error
            is IOException
                or InvalidDataException
                or SocketException
                or UnauthorizedAccessException
                or JsonException
                or ArgumentException
                or System.Security.SecurityException;

    /// <summary>退出前销毁监听及所有临时会话, 不处理尚未提交的邀请.</summary>
    public async ValueTask DisposeAsync()
    {
        ReleaseListener();
        _stop.Cancel();
        if (_receive is not null)
            await _receive;
        foreach (var item in _pending.ToArray())
            await CancelAsync(item);
        _stop.Dispose();
    }
}
