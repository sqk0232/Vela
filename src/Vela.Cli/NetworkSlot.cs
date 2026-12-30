using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vela.Core;
using NetworkCredential = Vela.Core.NetworkCredential;

namespace Vela.Cli;

/// <summary>隔离单个本机网络的配置、会话、发现和独立方向决策.</summary>
/// <param name="networkId">本机编号.</param>
/// <param name="device">同一安装共享的设备标识.</param>
/// <param name="slots">管理循环当前所有网络, 仅在提交路径前核对跨网绑定和固定映射.</param>
/// <param name="directory">可注入的隔离测试根目录, 默认使用实际后台目录.</param>
/// <param name="loopbackGateway">仅在回环模拟中改写专口, 测试共享口恢复.</param>
internal sealed class NetworkSlot(
    int networkId,
    Guid device,
    Func<IEnumerable<NetworkSlot>> slots,
    string? directory = null,
    IPAddress? loopbackGateway = null
) : IAsyncDisposable
{
    private DaemonStatus _status = new(false, NetworkId: networkId);
    private readonly LivePreview _monitor = new(device, loopbackGateway);

    /// <summary>共享端口只访问本槽现行测量表, 无权由来包新增授权.</summary>
    internal LivePreview Measurements => _monitor;
    private readonly PeerStore _store = new(
        Path.Combine(directory ?? Configuration.DirectoryPath, "Config"),
        networkId
    );
    private readonly string _credential = NetworkCredential.FilePath(
        directory ?? Configuration.DirectoryPath,
        networkId
    );

    // 仅记原地址启动时不可用的保存路径. null 为挂起, 其他值为实际套接字源地址.
    private Dictionary<PeerPath, IPAddress?> _bindings = [];
    private RoamingStore? _roaming;
    private Dictionary<string, byte[]> _pendingKeys = [];
    private long _cleanupAfter;
    private bool _roamingError;
    private byte[]? _identity;
    private byte[]? _invitation;

    /// <summary>只有已加入并启用发现的网络才参与邀请认证. 不常驻网络原始凭据.</summary>
    internal byte[]? InvitationKey => _status.DiscoveryEnabled ? _invitation : null;

    /// <summary>仅管理循环维护入口异常, 不改变原发现开关.</summary>
    internal string? InvitationError { get; set; }

    /// <summary>相同凭据的多个本地网络无法区分, 禁止自动接收. 共享 UDP 口故障仅影响该入口.</summary>
    internal bool Ambiguous { get; set; }

    /// <summary>供邀请入口核对已手动保存的直连路径, 不枚举推荐.</summary>
    internal PeerPath[] Paths => _status.Paths ?? [];

    /// <summary>只有已授权且仍有可用来源与剩余名额时才检查推荐.</summary>
    internal bool CanAutoAdd => _status.AutoAddEnabled && CanCheckSuggestions && Paths.Length < 8;

    /// <summary>有直连的发现槽可处理定向请求, 已保存路径即使满八条也可恢复.</summary>
    internal bool CanCheckSuggestions => InvitationKey is not null && !Ambiguous && IsLive;

    /// <summary>只查询明确保存的身份和当前重新认证的来源.</summary>
    /// <returns>待恢复的推荐路径.</returns>
    internal IEnumerable<PeerSuggestion> Recoverable() => _monitor.Recoverable();

    /// <summary>发起前再次校验磁盘授权及已保存的路径.</summary>
    /// <param name="item">当前有效介绍.</param>
    internal void RequestSaved(PeerSuggestion item)
    {
        if (CanCheckSuggestions && _store.LoadDiscovery() && _store.Load().SequenceEqual(Paths))
            _monitor.Request(item);
    }

    /// <summary>在管理循环内读取仍有效的单跳推荐, 包括同一设备的其他已认证来源.</summary>
    /// <returns>通过发现过滤的独立来源.</returns>
    internal IEnumerable<PeerSuggestion> Suggestions() =>
        _monitor.Discover().SelectMany(item => new[] { item }.Concat(item.Alternatives ?? []));

    /// <summary>只有仍由用户明确授权且未连通的简易路径需要发送入站邀请.</summary>
    /// <param name="path">用户保存的直连地址.</param>
    /// <returns>单次限时邀请, 已认证或授权已失效则返回空.</returns>
    internal byte[]? Invite(PeerPath path) =>
        InvitationKey is { } key
        && Paths.Contains(path)
        && PeerInvitation.Eligible(path)
        && _monitor.Direct(path) == Guid.Empty
            ? PeerInvitation.Create(
                key,
                device,
                PeerPath.Parse(path.Bind).Address,
                PeerPath.Parse(path.Peer).Address,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            )
            : null;

    /// <summary>按实际收件和发件地址重建固定反向路径, 不采用报文中的第三方端点或别名.</summary>
    /// <param name="local">实际目的地址.</param>
    /// <param name="remote">实际源地址.</param>
    /// <returns>仅供临时验证的反向路径.</returns>
    internal PeerPath Reverse(IPAddress local, IPAddress remote)
    {
        var port = PeerPath.SimplePort(local, remote);
        return new(
            Paths.FirstOrDefault()?.Local ?? "local",
            "peer-" + remote.ToString().Replace('.', '-'),
            $"in-{port}",
            $"{local}:{port}",
            $"{remote}:{port}"
        );
    }

    /// <summary>开始和提交时均核实当前网络、磁盘许可、已忽略设备及全局固定端点.</summary>
    /// <param name="path">由实际邀请或有效推荐产生的固定路径.</param>
    /// <param name="id">须由专属端口再次证明的设备标识.</param>
    /// <param name="suggestion">自动添加时必须重新匹配的具体来源编号.</param>
    /// <param name="incoming">定向邀请必须在有效期内.</param>
    /// <returns>当前可接受该路径.</returns>
    private bool CanAccept(PeerPath path, Guid id, string? suggestion, bool incoming)
    {
        if (
            InvitationKey is null
            || Ambiguous
            || suggestion is null && InvitationError is not null
            || Paths.Length >= 8
            || _roaming?.HasPeer(id) == true
            || !_monitor.AllowsInvitation(id)
        )
            return false;
        if (suggestion is not null)
        {
            if (
                !incoming && !CanAutoAdd
                || path.ExpectedId != id
                || !Suggestions()
                    .Any(item =>
                        item.Id == suggestion
                        && (!incoming || item.Requested)
                        && _monitor.SuggestedPath(item) == path
                    )
            )
                return false;
        }
        else if (path.ExpectedId is not null)
            return false;
        var remote = PeerPath.Parse(path.Peer).Address;
        if (
            Paths.Any(old =>
                old.Peer == path.Peer
                || suggestion is null && PeerPath.Parse(old.Peer).Address.Equals(remote)
                || old.Remote.Equals(path.Remote, StringComparison.OrdinalIgnoreCase)
            )
        )
            return false;
        var state = _store.Read();
        if (
            !state.Paths.SequenceEqual(Paths)
            || _store.DiscoverySettings() != (true, _status.AutoAddEnabled)
            || state.Accepted?.ContainsValue(id) == true
            || state.Removed.Contains("*")
            || state.Removed.Contains(remote.ToString())
            || state.Removed.Contains(id.ToString("N"))
        )
            return false;
        if (slots().Any(other => other != this && !other._store.Load().SequenceEqual(other.Paths)))
            return false;
        PeerStore.Validate([.. Paths, path]);
        PeerStore.ValidateBindings(slots().SelectMany(slot => slot.Paths).Append(path));
        return true;
    }

    /// <summary>已保存但未登记的推荐仍须重新取得同一目标的有效介绍. 过期恢复宽限不授予首次登记.</summary>
    /// <param name="path">已明确保存的路径.</param>
    /// <param name="id">预期的固定设备.</param>
    /// <param name="suggestion">本轮独立来源.</param>
    /// <returns>仅在凭据和推荐仍有效时可验证.</returns>
    private bool CanRestore(PeerPath path, Guid id, string? suggestion) =>
        CanCheckSuggestions
        && path.ExpectedId == id
        && _roaming?.HasPeer(id) == false
        && Paths.Contains(path)
        && _store.LoadDiscovery()
        && _store.Load().SequenceEqual(Paths)
        && Recoverable()
            .Any(item => item.Id == suggestion && item.ToPath(path.Local, path.Advertise) == path);

    /// <summary>为旧版已保存但未验证的推荐补上公钥限制. 先提交本地限制, 再允许本次验证.</summary>
    /// <param name="path">原始授权.</param>
    /// <param name="key">当前介绍的预期公钥.</param>
    /// <returns>已在本次身份存储和路径文件中拒绝异钥登记.</returns>
    private bool RequireKey(PeerPath path, byte[] key)
    {
        if (_roaming?.ExpectKey(path, key) != true)
            return false;
        if (_pendingKeys.TryGetValue(path.Path, out var previous))
            return previous.AsSpan().SequenceEqual(key);
        var state = _store.Read();
        if (!state.Paths.SequenceEqual(Paths))
            return false;
        var pending = state.PendingKeys ?? [];
        if (!pending.TryAdd(path.Path, key))
            return false;
        _store.Write(state with { PendingKeys = pending });
        _pendingKeys = pending;
        return true;
    }

    /// <summary>只为有效邀请创建临时会话. 签名介绍绑定当前授权来源和目标公钥, 网络凭据读后立即清除.</summary>
    /// <param name="path">反向固定地址.</param>
    /// <param name="id">候选标识.</param>
    /// <param name="suggestion">推荐的独立来源编号, 入站邀请为空.</param>
    /// <param name="incoming">本次推荐是接收已授权对端的请求.</param>
    /// <param name="token">验证时限和关闭信号.</param>
    /// <returns>确认时刻或拒绝, 临时会话由有界验证任务释放.</returns>
    /// <param name="saved">是否为已明确保存的推荐补齐首次签名.</param>
    internal Task<PeerInvitation.Verification>? BeginInvitation(
        PeerPath path,
        Guid id,
        string? suggestion = null,
        bool incoming = false,
        CancellationToken token = default,
        bool saved = false
    )
    {
        if (
            !(saved ? CanRestore(path, id, suggestion) : CanAccept(path, id, suggestion, incoming))
            || NetworkCredential.Read(_credential) is not { } key
        )
            return null;
        try
        {
            if (!SHA256.HashData(key).AsSpan().SequenceEqual(_identity))
                return null;
            if (suggestion is null)
                return PeerInvitation.VerifyAsync(
                    path,
                    new(path, key, PeerLink.Now, Guid.NewGuid(), device),
                    id,
                    token
                );
            var offer = (saved ? Recoverable() : Suggestions()).FirstOrDefault(item =>
                item.Id == suggestion
            );
            if (
                offer is null
                || _monitor.SourceCheck(offer, incoming, out var introducedKey) is not { } source
                || !source()
            )
                return null;
            var bound = saved ? _monitor.BoundLink(path) : null;
            if (
                saved
                && (bound is null || introducedKey is not null && !RequireKey(path, introducedKey))
            )
                return null;
            var lifetime = bound?.BindingLifetime ?? default;
            bool Active() => !lifetime.IsCancellationRequested && source();
            if (!incoming && !saved)
                _monitor.Request(offer);
            var original = Paths;
            var required = _pendingKeys.GetValueOrDefault(path.Path);
            var identity = _roaming;
            var fingerprint = _identity!;
            bool Check(RoamingPeer candidate)
            {
                if (
                    token.IsCancellationRequested
                    || !Active()
                    || identity is null
                    || identity != _roaming
                    || candidate.Device != id
                    || candidate.Path != path
                )
                    return false;
                try
                {
                    var state = _store.Read();
                    var settings = _store.DiscoverySettings();
                    if (
                        !state.Paths.SequenceEqual(original)
                        || saved
                            && required is not null
                            && !required
                                .AsSpan()
                                .SequenceEqual(state.PendingKeys?.GetValueOrDefault(path.Path))
                        || !settings.Discovery
                        || !saved
                            && (
                                !incoming && !settings.AutoAdd
                                || state.Removed.Contains("*")
                                || state.Removed.Contains(id.ToString("N"))
                                || state.Removed.Contains(
                                    PeerPath.Parse(path.Peer).Address.ToString()
                                )
                            )
                        || !MatchesNetwork(fingerprint)
                        || !identity.ValidSigningFile(candidate)
                    )
                        return false;
                    return !identity.HasPeer(id) && identity.RegisterTcp(candidate, false);
                }
                catch (Exception error)
                    when (MachineAlias.Unavailable(error) || error is JsonException)
                {
                    return false;
                }
            }
            return PeerInvitation.VerifyDirectAsync(
                path,
                key,
                device,
                incoming,
                saved,
                identity,
                introducedKey,
                Check,
                Active,
                loopbackGateway,
                bound?.SuggestionSource.Bind,
                lifetime,
                token
            );
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>由管理循环串行保存已经在专属端口双向认证且同意发现的直连, 不传递第三方推荐.</summary>
    /// <param name="path">已核对的反向地址.</param>
    /// <param name="id">邀请与会话一致的直连标识.</param>
    /// <param name="result">最近一次双向确认的单调时刻及可选的签名对端.</param>
    /// <param name="suggestion">推荐的独立来源编号, 入站邀请为空.</param>
    /// <param name="incoming">仅凭对方的定向请求验证.</param>
    /// <returns>预绑定及持久化完成, 或因时效或许可变化而放弃.</returns>
    /// <param name="saved">路径已经由本机显式保存, 本次只补齐签名身份.</param>
    internal async Task AcceptAsync(
        PeerPath path,
        Guid id,
        PeerInvitation.Verification result,
        string? suggestion = null,
        bool incoming = false,
        bool saved = false
    )
    {
        var (verifiedAt, peer, source) = result;
        if (suggestion is not null && source?.Invoke() != true)
            return;
        if (
            peer is not null
            && (
                suggestion is null
                || peer.Device != id
                || peer.Path != path
                || _roaming?.ValidSigningFile(peer) != true
                || !MatchesNetwork(_identity!)
            )
        )
            return;
        if (saved)
        {
            if (
                peer is not null
                && verifiedAt > 0
                && PeerLink.Now - verifiedAt <= 1_000_000
                && CanRestore(path, id, suggestion)
                && source?.Invoke() == true
            )
            {
                _roaming!.AcceptRecommendation(peer, static () => { });
                _roaming.Flush(true);
            }
            return;
        }
        if (
            verifiedAt == 0
            || PeerLink.Now - verifiedAt > 1_000_000
            || !CanAccept(path, id, suggestion, incoming)
        )
            return;
        PeerPath[] paths = [.. Paths, path];
        await ApplyAsync(
            paths,
            NetworkCredential.Read(_credential),
            false,
            _status.Policy!,
            () =>
            {
                if (
                    PeerLink.Now - verifiedAt > 1_000_000
                    || !CanAccept(path, id, suggestion, incoming)
                    || suggestion is not null && source?.Invoke() != true
                )
                    throw new InvalidDataException("邀请已失效.");
                void Save() =>
                    _store.Update(Paths, paths, _monitor.Direct, suggestion is null ? id : null);
                if (peer is not null)
                    _roaming!.AcceptRecommendation(peer, Save);
                else
                    Save();
            },
            suggestion is null ? new Dictionary<string, Guid> { [path.Peer] = id } : null
        );
    }

    /// <summary>本机显式请求的恢复计数. 与常规状态分开, 兼容严格解析旧状态的客户端.</summary>
    internal DaemonStatus RecoveryStatus =>
        new(true, NetworkId: networkId) { Recovery = _monitor.Recovery() };

    /// <summary>公开只含当前网络的快照, 不推动测量.</summary>
    internal DaemonStatus Status => ReadStatus(false);

    /// <summary>只在新版扩展状态附加介绍者的实测报告. 旧状态保持原字段.</summary>
    /// <param name="detailed">是否请求推荐设备的来源报告.</param>
    /// <returns>本机当前网络状态.</returns>
    internal DaemonStatus ReadStatus(bool detailed)
    {
        var peers = _roaming is null
            ? []
            : Paths.Select(path => _roaming.Find(path)).OfType<RoamingPeer>().ToArray();
        return _status with
        {
            RoamingPeers =
                peers.Length == 0 ? null : peers.Select(peer => peer.Path.Path).ToArray(),
            VerifiedEndpoints = peers.Any(peer => peer.Endpoint != null)
                ? peers
                    .Where(peer => peer.Endpoint != null)
                    .ToDictionary(peer => peer.Path.Path, peer => peer.Endpoint!)
                : null,
            Suggestions = _monitor.Discover(detailed),
            DeviceNames = _monitor.DeviceNames(),
            Preview = _monitor.Latest ?? _status.Preview,
            InvitationError = InvitationError,
            WaitingPaths = _bindings.Count(pair => pair.Value is null),
            ReboundPaths = _bindings.Count(pair => pair.Value is not null),
        };
    }

    /// <summary>发现关闭时, 同一已发布快照才允许复用该槽的状态编码. 异步故障也会替换快照.</summary>
    internal Preview? ReusablePreview => _status.DiscoveryEnabled ? null : _monitor.Latest;

    /// <summary>简略状态不枚举邻居.</summary>
    internal NetworkSummary Summary =>
        new(
            networkId,
            _status.NetworkConfigured,
            _status.Paths?.Length ?? 0,
            _status.DiscoveryEnabled
        )
        {
            AutoAddEnabled = _status.AutoAddEnabled,
        };

    /// <summary>管理循环内核对网络版本. 旧网络的等待不能延续到新配置.</summary>
    /// <param name="revision">最后读到的本地网络版本.</param>
    /// <param name="round">最后读到的预览轮次.</param>
    /// <returns>只表示需要重新读取, 不携带状态或凭据.</returns>
    internal Task WhenChanged(Guid revision, long round) =>
        revision == _status.NetworkRevision ? _monitor.WhenChanged(round) : Task.CompletedTask;

    /// <summary>启动时读取本地独立配置和未完成首次认证的公钥约束.</summary>
    /// <param name="host">共享宿主信息.</param>
    /// <param name="policy">统一判定参数.</param>
    /// <returns>链路已初始化.</returns>
    internal async Task StartAsync(DaemonStatus host, RoutePolicy policy)
    {
        var settings = _store.DiscoverySettings();
        var saved = _store.Read();
        _pendingKeys = saved.PendingKeys ?? [];
        _status = host with
        {
            NetworkId = networkId,
            Paths = saved.Paths,
            NetworkRevision = Guid.NewGuid(),
            DiscoveryEnabled = settings.Discovery,
            AutoAddEnabled = settings.AutoAdd,
        };
        _monitor.SetDiscovery(_status.DiscoveryEnabled);
        await ApplyAsync(
            _status.Paths!,
            NetworkCredential.Read(_credential),
            false,
            policy,
            () => { },
            saved.Accepted
        );
        _status = _status with { Policy = policy };
        if (_status.DiscoveryEnabled && _status.Mode != "windows")
            SetName(MachineAlias.Read(_status));
    }

    /// <summary>仅实际配置了非回环路径的网络需要低频核对网卡.</summary>
    internal bool NeedsBindingCheck { get; private set; }

    /// <summary>只有已实际绑定的简易路径才可消耗邀请次数.</summary>
    /// <param name="path">已保存路径.</param>
    /// <returns>当前可启动定向邀请.</returns>
    internal bool CanInvite(PeerPath path) =>
        !_bindings.ContainsKey(path) && PeerInvitation.Eligible(path);

    /// <summary>低频复核本机地址. 已登记设备按系统路由换源, 未登记设备仅保留既有公网推荐重试.</summary>
    /// <param name="assigned">根据本轮本机地址快照判定地址是否有效.</param>
    /// <param name="loopbackRoute">仅用于回环模拟换网. 真实网卡不接受外部指定的源地址.</param>
    /// <returns>是否重新绑定了路径, 需要同步定向邀请.</returns>
    internal async Task<bool> RetryBindingsAsync(
        Func<IPAddress, bool> assigned,
        Func<IPEndPoint, IPAddress?>? loopbackRoute = null
    )
    {
        bool changed = false;
        foreach (var path in Paths)
        {
            var original = PeerPath.Parse(path.Bind);
            var restore = assigned(original.Address);
            var pending = _bindings.TryGetValue(path, out var current);
            if (restore && !pending)
                continue;
            IPAddress? source = null;
            var pin = _roaming?.Find(path);
            bool allowOriginal = true,
                allowLast = true;
            if (
                !restore
                && !_roamingError
                && path.Advertise is null
                && (
                    pin is not null && RoamingStore.Supports(path, pin.Device)
                    || _monitor.CanReselect(path)
                )
            )
            {
                if (pin?.Endpoint is string last)
                    source = Select(PeerPath.Parse(last), true);
                var originalSource = Select(PeerPath.Parse(path.Peer), true);
                allowLast = source is not null;
                source ??= originalSource;
                allowOriginal = originalSource is not null && Equals(source, originalSource);
                if (source is null && pin is not null)
                {
                    // 只有共享口仍能到达时, 也必须允许原移动路径重新建立实际套接字.
                    if (_roaming!.Shared(path) is { } shared)
                        source = Select(shared.Target, true);
                    source ??=
                        Select(_monitor.Hint(path, true), false)
                        ?? Select(_monitor.Hint(path, false), false);
                    if (source is null)
                        foreach (var other in _roaming.Alternates(pin))
                            if ((source = Select(other, true)) is not null)
                                break;
                }
            }

            IPAddress? Select(IPEndPoint? peer, bool saved)
            {
                if (peer is null)
                    return null;
                if (
                    loopbackRoute is not null
                    && IPAddress.IsLoopback(original.Address)
                    && IPAddress.IsLoopback(peer.Address)
                )
                    return
                        loopbackRoute(peer) is { } test
                        && IPAddress.IsLoopback(test)
                        && assigned(test)
                        && !test.Equals(peer.Address)
                        ? test
                        : null;
                if (assigned(peer.Address) || IPAddress.IsLoopback(peer.Address))
                    return null;
                return
                    RoamingRoute.SourceFor(peer) is { } selected
                    && assigned(selected)
                    && PeerPath.IsUnicast(selected)
                    && !IPAddress.IsLoopback(selected)
                    && RoamingRoute.Allows(selected, peer, saved)
                    ? selected
                    : null;
            }
            if (pending && !restore && Equals(current, source))
                continue;
            var next = new Dictionary<PeerPath, IPAddress?>(_bindings);
            if (restore)
                next.Remove(path);
            else
                next[path] = source;
            var state = _store.Read();
            if (!state.Paths.SequenceEqual(Paths))
                break;
            try
            {
                await ApplyAsync(
                    Paths,
                    NetworkCredential.Read(_credential),
                    false,
                    _status.Policy!,
                    () => { },
                    state.Accepted,
                    next,
                    (path, allowOriginal, allowLast)
                );
                changed = true;
            }
            catch (SocketException)
            {
                // 地址再次变化或端口已占用时只保留本条原状态, 不回滚其他已恢复路径.
            }
        }
        return changed;
    }

    /// <summary>管理循环已完成初始化或配置提交, 且有实际活动链路需要推进判定.</summary>
    internal bool IsLive => _status.Preview!.Phase == "live";

    /// <summary>统一节拍推进选路. 正式身份写盘成功后, 再清除同一路径的待验证约束.</summary>
    internal void Tick()
    {
        if (IsLive)
        {
            _monitor.Tick(_status.Policy!);
            _roaming?.Flush();
            if (_pendingKeys.Count > 0 && PeerLink.Now >= _cleanupAfter)
                ClearVerifiedKeys();
        }
    }

    /// <summary>管理循环核对存档后移除已有持久签名的约束. 路径变更或写入失败时保留旧限制.</summary>
    private void ClearVerifiedKeys()
    {
        if (_roaming is null)
            return;
        bool Complete(PeerPath path) =>
            _pendingKeys.TryGetValue(path.Path, out var key) && _roaming.Persisted(path, key);
        if (!Array.Exists(Paths, Complete))
            return;
        _cleanupAfter = PeerLink.Now + 60_000_000;
        try
        {
            var state = _store.Read();
            if (!state.Paths.SequenceEqual(Paths) || state.PendingKeys is not { } pending)
                return;
            var confirmed = new List<PeerPath>();
            foreach (var path in Paths)
                if (
                    Complete(path)
                    && pending.TryGetValue(path.Path, out var key)
                    && key.AsSpan().SequenceEqual(_pendingKeys[path.Path])
                )
                {
                    pending.Remove(path.Path);
                    confirmed.Add(path);
                }
            if (confirmed.Count == 0)
                return;
            _store.Write(state with { PendingKeys = pending.Count > 0 ? pending : null });
            foreach (var path in confirmed)
                if (_monitor.BoundLink(path) is { } bound)
                    bound.FinishIntroduction();
                else
                    _roaming.FinishIntroduction(path);
            _pendingKeys = pending;
            _cleanupAfter = 0;
        }
        catch (Exception error)
            when (MachineAlias.Unavailable(error) || error is JsonException or InvalidDataException)
        {
            // 正式签名已保存. 即使路径文件暂不可写, 公钥约束也不能放宽.
        }
    }

    /// <summary>全局策略变更后重置本网络的判定器.</summary>
    /// <param name="policy">新策略.</param>
    internal void Reset(RoutePolicy policy)
    {
        _monitor.Reset(policy);
        _status = _status with { Policy = policy, Preview = _monitor.Next(policy) };
    }

    /// <summary>仅在签名回程完成后读取当前文件, 拒绝切网、撤销发现或路径已变更的旧连接.</summary>
    /// <param name="path">建立连接时使用的完整授权.</param>
    /// <param name="fingerprint">创建该签名存储时的网络凭据版本.</param>
    /// <returns>活动路径、许可和凭据仍匹配.</returns>
    private bool CanRegisterTcp(PeerPath path, byte[] fingerprint)
    {
        var state = _store.Read();
        if (
            !state.Paths.Contains(path)
            || !state.Paths.SequenceEqual(Paths)
            || state.Accepted?.ContainsKey(path.Peer) == true
            || !_store.LoadDiscovery()
        )
            return false;
        return MatchesNetwork(fingerprint);
    }

    /// <summary>校验本地凭据仍属于发起本次验证的网络.</summary>
    /// <param name="fingerprint">开始验证时的凭据摘要.</param>
    /// <returns>磁盘凭据未被替换.</returns>
    private bool MatchesNetwork(byte[] fingerprint)
    {
        var key = NetworkCredential.Read(_credential);
        if (key is null)
            return false;
        try
        {
            return CryptographicOperations.FixedTimeEquals(SHA256.HashData(key), fingerprint);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>加载待验推荐的公钥限制后再启动测量. 仅保留独立派生值和版本比较值, 撤销时清除相关限制.</summary>
    /// <param name="paths">完整路径集.</param>
    /// <param name="key">本次使用的派生值.</param>
    /// <param name="rotate">是否切换网络身份.</param>
    /// <param name="policy">判定参数.</param>
    /// <param name="commit">持久化操作.</param>
    /// <param name="accepted">首次加载或新入站时已验证的简易路径身份.</param>
    /// <param name="retryBindings">由串行恢复检查生成的实际绑定. 正常编辑只保留未变更路径的绑定.</param>
    /// <param name="allowed">重绑时由系统路由确认能使用选定源地址的目标.</param>
    /// <returns>已替换活动状态.</returns>
    private async Task ApplyAsync(
        PeerPath[] paths,
        byte[]? key,
        bool rotate,
        RoutePolicy policy,
        Action commit,
        IReadOnlyDictionary<string, Guid>? accepted = null,
        Dictionary<PeerPath, IPAddress?>? retryBindings = null,
        (PeerPath Path, bool Original, bool Last)? allowed = null
    )
    {
        try
        {
            PeerStore.Validate(paths);
            var fingerprint = key is null ? null : SHA256.HashData(key);
            if (
                !rotate
                && _status.Policy is not null
                && !(_identity ?? []).AsSpan().SequenceEqual(fingerprint ?? [])
            )
            {
                throw new InvalidDataException("本地网络文件已被改动, 请重新加入网络.");
            }
            if (
                !rotate
                && key is not null
                && _roaming is null
                && !_roamingError
                && paths.Length != 0
            )
            {
                try
                {
                    _roaming = new(
                        Path.GetDirectoryName(_credential)!,
                        networkId,
                        device,
                        key,
                        Paths,
                        path => CanRegisterTcp(path, fingerprint!)
                    );
                }
                catch (Exception ex)
                    when (ex
                            is IOException
                                or InvalidDataException
                                or JsonException
                                or CryptographicException
                                or UnauthorizedAccessException
                                or ArgumentException
                                or System.Security.SecurityException
                    )
                {
                    // 不重建损坏的私钥, 仍允许原固定端点通信.
                    _roamingError = true;
                }
            }
            var bindings =
                retryBindings ?? _bindings.Where(pair => paths.Contains(pair.Key)).ToDictionary();
            if (!rotate && _pendingKeys.Count != 0)
                foreach (var path in Paths)
                    if (_pendingKeys.TryGetValue(path.Path, out var expected))
                    {
                        if (_roaming is null)
                        {
                            if (paths.Contains(path))
                                bindings[path] = null;
                        }
                        else if (!_roaming.ExpectKey(path, expected))
                            throw new InvalidDataException("待验证推荐与已登记的公钥不一致.");
                    }
            await _monitor.ApplyAsync(
                paths,
                key,
                rotate,
                policy,
                () =>
                {
                    // 管理循环串行提交. socket 只能检查实际绑定, 不能发现跨网重复的公网映射.
                    PeerStore.ValidateBindings(
                        slots()
                            .Where(slot => slot != this)
                            .SelectMany(slot => slot._status.Paths ?? [])
                            .Concat(paths)
                    );
                    commit();
                },
                accepted,
                bindings,
                _status.Policy is null ? null : _bindings,
                _roaming,
                _roamingError,
                allowed
            );
            _roaming?.Retain(paths);
            foreach (var removed in Paths.Except(paths))
                _pendingKeys.Remove(removed.Path);
            if (rotate)
            {
                _roaming?.Dispose();
                _roaming = null;
                _roamingError = false;
            }
            _bindings = bindings;
            NeedsBindingCheck =
                key is not null
                && paths.Any(path => !IPAddress.IsLoopback(PeerPath.Parse(path.Bind).Address));
            _identity = fingerprint;
            if (rotate || _invitation is null)
            {
                if (_invitation is not null)
                    CryptographicOperations.ZeroMemory(_invitation);
                _invitation = key is null ? null : HMACSHA256.HashData(key, "Vela/invitation/1"u8);
            }
            _status = _status with
            {
                Paths = paths,
                NetworkConfigured = key is not null,
                NetworkRevision = rotate ? Guid.NewGuid() : _status.NetworkRevision,
                Preview = _monitor.Next(policy),
            };
            SetName(rotate ? null : _status.SharedDeviceName);
        }
        finally
        {
            if (key is not null)
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }
    }

    /// <summary>仅分享当前网络显式别名或手动路径本机名, 不发送默认用户名.</summary>
    /// <param name="name">桌面绑定此网络的别名, 空值表示清除.</param>
    private void SetName(string? name)
    {
        var alias = _status.DiscoveryEnabled && !string.IsNullOrEmpty(name) ? name : null;
        _status = _status with { SharedDeviceName = alias };
        var local = Paths.FirstOrDefault()?.Local;
        if (local == "local")
            local = null;
        // 两种传输都只分享显式别名或手工本机名.
        var manual = local is not null && PeerPath.GeneratedKind(local) is null ? local : null;
        _monitor.SetName(alias ?? manual);
    }

    /// <summary>处理本账号的配置变更. 手动确认签名推荐时与路径原子保存待验证公钥, 不传递网络密码.</summary>
    /// <param name="command">控制帧.</param>
    /// <param name="releaseListener">仅新授权显式占用共享端口时, 在预绑定前让出套接字.</param>
    /// <returns>新状态或无敏感内容的拒绝提示.</returns>
    internal async Task<string?> UpdateNetworkAsync(byte[] command, Action? releaseListener = null)
    {
        try
        {
            if (command[0] is not ((byte)'N' or (byte)'L'))
            {
                if (!_status.NetworkConfigured)
                {
                    return "!请先加入此网络.";
                }
                if (
                    command.Length < 34
                    || !Guid.TryParseExact(
                        Encoding.ASCII.GetString(command, 1, 32),
                        "N",
                        out var revision
                    )
                    || revision != _status.NetworkRevision
                )
                {
                    return "!网络版本已变更, 请刷新.";
                }
                command = [command[0], .. command.AsSpan(33)];
            }
            if (command[0] == 'M')
            {
                if (
                    command[1] != '|'
                    || command.Length > 130
                    || !_status.DiscoveryEnabled
                    || !_store.LoadDiscovery()
                )
                    return "!本网络未授权分享或设备名称无效.";
                var name = new UTF8Encoding(false, true).GetString(command.AsSpan(2));
                if (!MachineAlias.Valid(name))
                    return "!设备名称无效.";
                SetName(name);
            }
            else if (command[0] is (byte)'D' or (byte)'T')
            {
                var auto = command[0] == 'T';
                var current = auto ? _status.AutoAddEnabled : _status.DiscoveryEnabled;
                if (
                    command.Length != 3
                    || command[1] != (current ? '1' : '0')
                    || command[2] is not (48 or 49)
                    || _store.DiscoverySettings()
                        != (_status.DiscoveryEnabled, _status.AutoAddEnabled)
                )
                {
                    return "!发现开关已变化, 请刷新.";
                }
                var enabled = command[2] == '1';
                if (auto && enabled && !_status.DiscoveryEnabled)
                    return "!请先开启当前网络的自动发现.";
                var discovery = auto ? _status.DiscoveryEnabled : enabled;
                var autoAdd = discovery && (auto ? enabled : _status.AutoAddEnabled);
                _store.SaveDiscovery(discovery, autoAdd);
                _monitor.SetDiscovery(discovery, autoAdd != _status.AutoAddEnabled);
                _status = _status with { DiscoveryEnabled = discovery, AutoAddEnabled = autoAdd };
                if (!auto)
                    SetName(
                        discovery && _status.Mode != "windows" ? MachineAlias.Read(_status) : null
                    );
            }
            else if (command[0] is (byte)'A' or (byte)'I')
            {
                var id = Encoding.ASCII.GetString(command, 1, command.Length - 1);
                string? advertise = null;
                if (command[0] == 'A' && id.Length > 48 && id[48] == '|')
                {
                    advertise = id[49..];
                    id = id[..48];
                }
                var item = Suggestions().FirstOrDefault(item => item.Id == id);
                if (!_status.DiscoveryEnabled || item is null || !_store.LoadDiscovery())
                {
                    return "!该来源已失效或已处理, 请刷新.";
                }
                if (command[0] == 'I')
                {
                    _monitor.Ignore(id);
                }
                else
                {
                    if (!_store.Load().SequenceEqual(_status.Paths!))
                    {
                        return "!地址列表已变化, 请刷新.";
                    }
                    PeerPath[] paths = [.. _status.Paths!, _monitor.SuggestedPath(item, advertise)];
                    var active = _monitor.SourceCheck(item, false, out var introducedKey);
                    await ApplyAsync(
                        paths,
                        NetworkCredential.Read(_credential),
                        false,
                        _status.Policy!,
                        () =>
                        {
                            if (active?.Invoke() != true)
                                throw new InvalidDataException("该来源已失效或已处理, 请刷新.");
                            _store.Update(Paths, paths, _monitor.Direct, pendingKey: introducedKey);
                            if (introducedKey is not null)
                            {
                                _roaming!.ExpectKey(paths[^1], introducedKey);
                                _pendingKeys[paths[^1].Path] = introducedKey;
                            }
                        }
                    );
                }
            }
            else if (command[0] == 'P')
            {
                var update = JsonSerializer.Deserialize(
                    command.AsSpan(1),
                    VelaJson.Default.PathUpdate
                );
                if (
                    update?.Paths is null
                    || update.Expected is null
                    || !update.Expected.SequenceEqual(_status.Paths!)
                    || !update.Expected.SequenceEqual(_store.Load())
                )
                {
                    return "!路径已变更, 请刷新后重试.";
                }
                if (
                    update
                        .Paths.Except(Paths)
                        .Any(path =>
                            path is not null
                            && PeerPath.Parse(path.Bind).Port == PeerInvitation.Port
                        )
                )
                    releaseListener?.Invoke();
                await ApplyAsync(
                    update.Paths,
                    NetworkCredential.Read(_credential),
                    false,
                    _status.Policy!,
                    () =>
                        _store.Update(
                            Paths,
                            update.Paths,
                            path => _roaming?.Find(path)?.Device ?? _monitor.Direct(path)
                        )
                );
            }
            else
            {
                if (
                    command.Length != (command[0] == 'N' ? 65 : 33)
                    || !Guid.TryParseExact(
                        Encoding.ASCII.GetString(command, 1, 32),
                        "N",
                        out var version
                    )
                    || version != _status.NetworkRevision
                )
                {
                    return "!网络版本已变更, 请刷新后重试.";
                }
                if (command[0] == 'L')
                {
                    await ReplaceAsync(null);
                }
                else
                {
                    if (
                        !Guid.TryParseExact(
                            Encoding.ASCII.GetString(command, 33, 32),
                            "N",
                            out var request
                        )
                    )
                    {
                        return "!网络请求格式无效.";
                    }
                    var staged = NetworkCredential.FilePath(
                        directory ?? Configuration.DirectoryPath,
                        networkId,
                        request
                    );
                    var key =
                        NetworkCredential.Read(staged)
                        ?? throw new InvalidDataException("网络更新已失效.");
                    await ReplaceAsync(key);
                }
            }
            return null;
        }
        catch (SocketException)
        {
            return "!本地端点无法绑定. 请检查本地地址、端口占用或先移除旧绑定.";
        }
        catch (InvalidDataException error)
        {
            return "!" + error.Message;
        }
        catch (Exception error)
            when (error
                    is UnauthorizedAccessException
                        or IOException
                        or JsonException
                        or ArgumentException
                        or System.Security.SecurityException
            )
        {
            return "!更新被拒绝, 请检查数据格式、配置权限和实际后台目录.";
        }
    }

    /// <summary>先清理旧网络的授权和发现, 最后替换凭据. 故障时恢复已写入的旧授权, 不把旧端点带到新网络.</summary>
    /// <param name="key">新的派生凭据, 退出时为空.</param>
    /// <returns>旧会话已失效.</returns>
    private async Task ReplaceAsync(byte[]? key)
    {
        await ApplyAsync(
            [],
            key,
            true,
            _status.Policy!,
            () =>
            {
                var old = _store.Read();
                var oldPaths = old.Paths;
                var settings = _store.DiscoverySettings();
                if (
                    !oldPaths.SequenceEqual(_status.Paths!)
                    || settings != (_status.DiscoveryEnabled, _status.AutoAddEnabled)
                )
                {
                    throw new InvalidDataException("本地授权配置已变化, 请重新读取.");
                }
                var removed = false;
                var disabled = false;
                try
                {
                    if (settings.Discovery)
                    {
                        _store.SaveDiscovery(false);
                        disabled = true;
                    }
                    if (oldPaths.Length > 0 || old.Removed.Length > 0)
                    {
                        _store.Save([]);
                        removed = true;
                    }
                    if (key is null)
                    {
                        File.Delete(_credential);
                    }
                    else
                    {
                        NetworkCredential.Save(_credential, key, true);
                    }
                }
                catch
                {
                    if (removed)
                    {
                        _store.Write(old);
                    }
                    if (disabled)
                    {
                        _store.SaveDiscovery(true, settings.AutoAdd);
                    }
                    throw;
                }
            }
        );
        _monitor.SetDiscovery(false);
        _status = _status with
        {
            DiscoveryEnabled = false,
            AutoAddEnabled = false,
            Suggestions = [],
        };
    }

    /// <summary>关闭本网络所有链路.</summary>
    /// <returns>资源已释放.</returns>
    public async ValueTask DisposeAsync()
    {
        if (_invitation is not null)
            CryptographicOperations.ZeroMemory(_invitation);
        await _monitor.DisposeAsync();
        _roaming?.Dispose();
    }
}
