using AwAUI.Threading;
using Vela.AwAUI.Models;
using Vela.Core;

namespace Vela.AwAUI.ViewModels;

/// <summary>管理后台会话、状态轮询、网络编辑及独立策略草稿.</summary>
/// <param name="directory">配套 CLI 的目录.</param>
/// <param name="defaultMachineName">离屏预览可显式使用合成账号名.</param>
/// <param name="maintenance">管理员维护窗口绝不补启临时后台.</param>
internal sealed class MainViewModel(
    string? directory = null,
    string? defaultMachineName = null,
    bool maintenance = false
) : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly string _directory = directory ?? DaemonClient.FindCliDirectory();
    private DesktopSession? _session;
    private Task? _monitor;
    private Task? _save;
    private Task? _configuration;
    private Task? _targetRead;
    private Task? _passwordCheck;
    private NetworkDetails?[] _details = new NetworkDetails?[5];
    private string? _machineAlias;
    private string? _machineDraft;
    private string? _machineBaseline;

    /// <summary>未设置别名时采用当前桌面用户的名称, 不传给后台.</summary>
    internal string DefaultMachineName { get; } = defaultMachineName ?? Environment.UserName;

    /// <summary>已确认的本机显示名称. 系统账号默认值不参与设备名同步.</summary>
    internal string MachineName =>
        string.IsNullOrEmpty(_machineAlias) ? DefaultMachineName : _machineAlias;

    /// <summary>按本网络的已认证路径或绑定推荐显示名称. 重名附加端点, 不替换选路和操作使用的标识.</summary>
    /// <param name="node">路径或测量方向中的节点标识.</param>
    /// <returns>可辨别的本机或对端显示名.</returns>
    internal string DisplayNode(string node) => DisplayNode(node, hideAddress: false);

    /// <summary>拓扑中缺名使用自然语言, 同名附加简短区分, 避免把寻址信息带入图表.</summary>
    /// <param name="node">原始节点标识, 不用显示名称匹配设备.</param>
    /// <param name="hideAddress">是否隐藏端点和地址.</param>
    /// <returns>当前网络的节点显示名.</returns>
    internal string DisplayNode(string node, bool hideAddress)
    {
        var paths = Status?.Paths ?? [];
        var local =
            DeviceLabels.Explicit(_machineAlias) ?? DeviceLabels.Friendly(MachineName) ?? "本机";
        if (node == (paths.FirstOrDefault()?.Local ?? "local"))
            return local;

        string RemoteName(PeerPath path) =>
            paths
                .Where(p => p.Remote == path.Remote && p.ExpectedId == path.ExpectedId)
                .Select(p => DeviceLabels.Explicit(Status?.DeviceNames?.GetValueOrDefault(p.Path)))
                .FirstOrDefault(name => name is not null)
            ?? DeviceLabels.Friendly(path.Remote)
            ?? (hideAddress ? "未命名设备" : DeviceLabels.Address(path.Peer));

        var remote = paths.FirstOrDefault(p => p.Remote == node);
        if (remote is null)
            return DeviceLabels.Friendly(node) ?? "其他设备";
        var name = RemoteName(remote);
        if (name == local || paths.Any(p => p.Remote != node && RemoteName(p) == name))
        {
            if (hideAddress)
                return $"{name}（{Array.IndexOf(paths, remote) + 1}）";
            return name == DeviceLabels.Address(remote.Peer)
                ? remote.Peer
                : $"{name}（{remote.Peer}）";
        }
        return name;
    }

    /// <summary>推荐关联的目标名和介绍设备名. 地址由选择器独立展示.</summary>
    /// <param name="source">原始推荐项.</param>
    /// <returns>不会用于授权或寻址的推荐说明.</returns>
    internal string SuggestionLabel(PeerSuggestion source)
    {
        var via = Status?.Paths?.FirstOrDefault(p => p.Path == source.Via);
        var sender = via is null
            ? DeviceLabels.Explicit(Status?.DeviceNames?.GetValueOrDefault(source.Via))
                ?? DeviceLabels.Friendly(source.Via)
                ?? "同网设备"
            : DisplayNode(via.Remote);
        var label = DeviceLabels.Explicit(source.DeviceName) is { } name
            ? $"{name}（由 {sender} 推荐）"
            : $"通过 {sender} 推荐";
        return source.SourceReading is { } reading
            ? $"{label} · 来源到目标 {reading.Protocol} RTT {reading.RttMs:0.#} ms"
            : label;
    }

    /// <summary>当前网络的独立改名草稿. 后台轮询不覆盖输入.</summary>
    internal string MachineInput
    {
        get => _machineDraft ?? MachineName;
        set
        {
            if (_machineDraft is null)
                _machineBaseline = _machineAlias;
            _machineDraft = value;
        }
    }

    /// <summary>撤销改名草稿, 恢复最后一次确认的本机名称.</summary>
    internal void DiscardMachineDraft() => _machineDraft = _machineBaseline = null;

    /// <summary>空值或当前账号的默认显示无需写入用户名.</summary>
    /// <param name="input">本机输入值.</param>
    /// <returns>要保存的自定义别名.</returns>
    private string Alias(string input) => input == DefaultMachineName ? "" : input;

    /// <summary>就近提示自定义别名的输入规则, 不限制系统自带用户名.</summary>
    /// <param name="input">机器名称草稿.</param>
    /// <returns>合法时为空串.</returns>
    internal string MachineError(string input) =>
        MachineAlias.Valid(Alias(input)) ? ""
        : input.Length > 32 ? "机器名称最多 32 个字符。"
        : input.Length != input.Trim().Length ? "机器名称首尾不能留空格，清空可恢复默认。"
        : "机器名称不能包含控制字符或无效文字。";

    /// <summary>更新当前网络的本机别名, 发现开启时同步显式名称. 不改变路径和发现开关.</summary>
    /// <param name="dispatcher">当前界面调度器.</param>
    /// <param name="changed">界面更新通知.</param>
    internal void RenameMachine(IDispatcher dispatcher, Action changed)
    {
        if (
            Configuring
            || Switching
            || Saving
            || EditingNetwork
            || Status is not { NetworkConfigured: true, CliDirectory: not null } target
        )
            return;
        var value = Alias(MachineInput);
        if (MachineError(MachineInput) is { Length: > 0 } error)
        {
            Message = error;
            changed();
            return;
        }
        var expected = _machineDraft is null ? _machineAlias : _machineBaseline;
        var identity = MachineAlias.Identity(target);
        Configuring = true;
        ConfirmLeave = false;
        Interlocked.Increment(ref _generation);
        changed();
        _configuration = ConfigureAsync(
            async token =>
            {
                var current = await DaemonClient
                    .GetStatusAsync(target.CliDirectory, target.NetworkId, token)
                    .ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (
                    !SameNetwork(target, current)
                    || !MachineAlias.Save(target, expected, value, identity)
                )
                    throw new InvalidOperationException("机器名称或网络已变化.");
                var verified = await DaemonClient
                    .GetStatusAsync(target.CliDirectory, target.NetworkId, token)
                    .ConfigureAwait(false);
                if (!SameNetwork(target, verified) || MachineAlias.Read(verified) != value)
                    throw new InvalidOperationException("机器名称未确认.");
                return await SyncDeviceNameAsync(verified, token).ConfigureAwait(false);
            },
            "已更新本网络的机器名称。",
            dispatcher,
            changed,
            DiscardMachineDraft,
            "机器名称未确认，请点「重载」核对其他窗口的修改或检查文件权限。"
        );
    }

    /// <summary>只在网络目录与当前后台状态可信时向界面提供显示信息.</summary>
    /// <param name="id">本机网络编号.</param>
    /// <returns>已核验的信息, 未配置或无法读取时为空.</returns>
    internal NetworkDetails? Details(int id) =>
        Networks?.Any(n => n.Id == id && n.Configured) == true ? _details[id] : null;

    /// <summary>名称只用于本机提示. 多网时保留编号以区分同名网络, 截断时保留完整字素.</summary>
    /// <param name="id">当前或候选编号.</param>
    /// <param name="limit">主标签最多显示的字素数.</param>
    /// <returns>可用于当前界面的本地标签.</returns>
    internal string NetworkLabel(int id, int limit = 10)
    {
        if (Details(id) is not { } details)
            return $"网络 {id} · 待补全";
        string ShortName(string full)
        {
            var starts = System.Globalization.StringInfo.ParseCombiningCharacters(full);
            return starts.Length > limit ? full[..starts[limit]] + "…" : full;
        }
        var name = ShortName(details.Name);
        var repeated = Networks!.Any(n =>
            n.Configured
            && n.Id != id
            && (Details(n.Id) is { } other ? ShortName(other.Name) : $"网络 {n.Id} · 待补全")
                == name
        );
        return repeated ? $"{name}  ·  {id}" : name;
    }

    /// <summary>读取后台实际目录内已加入的网络, 不访问未配置位置.</summary>
    /// <param name="status">轮询或提交返回的状态.</param>
    /// <returns>以本机编号索引的快照.</returns>
    private NetworkDetails?[] ReadDetails(DaemonStatus status)
    {
        var details = new NetworkDetails?[5];
        if (
            status
                is {
                    Running: true,
                    Pid: > 0,
                    StartedAtUtc: not null,
                    CliDirectory: { } directory,
                    Networks: { Length: 4 } networks
                }
            && status.NetworkRevision != Guid.Empty
        )
        {
            var previous = Volatile.Read(ref _details);
            foreach (var n in networks)
                if (n is { Configured: true, Id: >= 1 and <= 4 })
                    details[n.Id] = NetworkDetails.Read(directory, n.Id, previous[n.Id]);
        }
        return details;
    }

    /// <summary>后台实例、目录及目标身份必须与请求发起时完全相符.</summary>
    /// <param name="target">请求发起时的快照.</param>
    /// <param name="current">最近读到的状态.</param>
    /// <returns>能否继续使用原始身份.</returns>
    private static bool SameNetwork(DaemonStatus target, DaemonStatus? current) =>
        current
            is {
                Running: true,
                NetworkConfigured: true,
                Pid: > 0,
                StartedAtUtc: not null,
                CliDirectory: not null
            }
        && current.NetworkId == target.NetworkId
        && current.NetworkRevision != Guid.Empty
        && current.NetworkRevision == target.NetworkRevision
        && current.Pid == target.Pid
        && current.StartedAtUtc == target.StartedAtUtc
        && current.CliDirectory == target.CliDirectory;

    /// <summary>用户点击查看时先重新查询后台, 仅向仍在等待的页面回传确认结果.</summary>
    /// <param name="dispatcher">界面线程调度器.</param>
    /// <param name="result">收到确认后由页面决定是否解密.</param>
    internal void CheckPasswordTarget(IDispatcher dispatcher, Action<bool> result)
    {
        if (
            Status is not { NetworkConfigured: true, CliDirectory: not null } target
            || _passwordCheck is { IsCompleted: false }
        )
        {
            result(false);
            return;
        }
        _passwordCheck = CheckAsync(_lifetime.Token);

        async Task CheckAsync(CancellationToken token)
        {
            DaemonStatus? current;
            try
            {
                current = await DaemonClient
                    .GetStatusAsync(target.CliDirectory, target.NetworkId, token)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (IsNetworkError(error))
            {
                current = null;
            }
            if (!token.IsCancellationRequested)
                dispatcher.Post(() =>
                {
                    if (!token.IsCancellationRequested)
                        result(SameNetwork(target, current) && SameNetwork(target, Status));
                });
        }
    }

    private Task? _switching;
    private long _nextToggle;

    /// <summary>在界面线程通知桌面切换托盘归属, 服务没有图形界面.</summary>
    internal event Action? BackgroundChanged;

    /// <summary>最近一次核实的后台与服务状态.</summary>
    internal DesktopSwitch? Background
    {
        get;
        set
        {
            field = value;
            // 服务状态相同时, 管道回读也可能刚从临时后台切到服务.
            BackgroundChanged?.Invoke();
        }
    }
    private bool _removedService;
    private volatile bool _resumeAfterService;
    private volatile bool _removalUnconfirmed;
    internal bool ConfirmStop;
    internal bool ConfirmInstall;
    internal string ServiceNotice = "";
    internal readonly bool FilteredAdministrator =
        OperatingSystem.IsWindows() && WindowsSetup.RequiresElevation;
    internal Func<
        DesktopSwitch,
        CancellationToken,
        Task<(DesktopSwitch Switch, DaemonStatus Status)>
    >? InstallOperation { get; init; }

    /// <summary>切换页面、实例变化或用户取消时废弃本次确认.</summary>
    internal void CancelServiceConfirmation()
    {
        ConfirmInstall = ConfirmStop = false;
    }

    internal bool Switching;
    internal volatile bool SettingsVisible;
    internal string SwitchError = "";
    internal DaemonStatus? Status;

    /// <summary>自动定位保留共享策略, 手动切换时按确认重置.</summary>
    internal PolicyDraft Draft { get; private set; } = new();
    internal string Message = "正在连接后台…";

    /// <summary>仅保留当前网络和路径集的推荐操作提示, 常规轮询不覆盖.</summary>
    internal string? SuggestionError { get; set; }
    internal bool Saving;
    internal bool Configuring;
    internal bool ConfirmLeave;

    /// <summary>本次网络编辑的非敏感状态, 两项输入仅由窗口控件持有.</summary>
    internal NetworkEditor? Editor { get; private set; }

    /// <summary>编辑时阻止切网和冲突写入, 仍允许轮询.</summary>
    internal bool EditingNetwork => Editor is not null;

    internal string LocalNode = "";
    internal string RemoteNode = "";
    internal string Path = "";
    internal string Bind = "";
    internal string Peer = "";
    internal string Advertise = "";

    /// <summary>将本网络的手动路径草稿提交为固定端点对, 未填映射时沿用实际绑定.</summary>
    internal PeerPath ManualPath =>
        new(LocalNode, RemoteNode, Path, Bind, Peer)
        {
            Advertise = Advertise.Length == 0 ? null : Advertise,
        };
    internal string SimpleLocal = "";
    internal string SimplePeer = "";
    internal readonly List<string> Events = [];
    private string? _lastSnapshot;
    private Guid? _lastRevision;

    /// <summary>网络已更换时隔离原路径草稿, 不把地址提交到新的网络.</summary>
    internal bool StalePathDraft { get; private set; }

    /// <summary>手动确认后清空原网络的路径输入.</summary>
    internal void DiscardPathDraft()
    {
        LocalNode = RemoteNode = Path = Bind = Peer = Advertise = SimpleLocal = SimplePeer = "";
        StalePathDraft = false;
    }

    /// <summary>切换期间只显示加载提示, 不沿用上一网络的快照.</summary>
    internal bool ReadingNetwork { get; private set; }

    /// <summary>只接受完整且与当前状态一致的目录, 未知状态不能用于添加.</summary>
    internal NetworkSummary[]? Networks
    {
        get
        {
            if (
                Status is not { Running: true, Networks: { Length: 4 } entries } status
                || entries.Any(n => n.Id is < 1 or > 4)
                || entries.Select(n => n.Id).Distinct().Count() != 4
                || !entries.Any(n =>
                    n.Id == status.NetworkId && n.Configured == status.NetworkConfigured
                )
            )
                return null;
            return entries;
        }
    }

    /// <summary>只将无凭据、路径和发现设置的位置用于添加.</summary>
    internal int? AddCandidate =>
        Networks?.FirstOrDefault(n => !n.Configured && n.PathCount == 0 && !n.DiscoveryEnabled)?.Id;

    /// <summary>只有后台已确认所有位置未配置才显示空态.</summary>
    internal bool NoNetworks => Networks?.All(n => !n.Configured) == true;

    private int _networkId = 1;
    private int _generation;

    /// <summary>路径输入仅属于当前网络, 不能自动转到其他网络.</summary>
    internal bool HasPathDraft =>
        LocalNode.Length
            + RemoteNode.Length
            + Path.Length
            + Bind.Length
            + Peer.Length
            + Advertise.Length
            + SimplePeer.Length
        > 0;

    /// <summary>路径和机器名均只属于当前网络, 禁止无确认时随自动选择清空.</summary>
    private bool HasNetworkDraft =>
        HasPathDraft || _machineDraft is not null && _machineDraft != MachineName;

    /// <summary>切网前保护尚未提交的策略、机器名和路径表单.</summary>
    internal bool HasDraft => Draft.Dirty || HasNetworkDraft;
    internal int NetworkId => Volatile.Read(ref _networkId);
    internal int Generation => Volatile.Read(ref _generation);

    /// <summary>切换网络时清空旧视图及草稿, 旧请求的结果不可再应用.</summary>
    /// <param name="id">已配置的目标编号.</param>
    /// <param name="automatic">自动定位只允许保留共享策略草稿, 禁止转移路径及机器名草稿.</param>
    internal void SelectNetwork(int id, bool automatic = false)
    {
        if (
            id is < 1 or > 4
            || id == NetworkId
            || automatic && HasNetworkDraft
            || Saving
            || Configuring
            || EditingNetwork
            || Switching
        )
            return;
        Interlocked.Increment(ref _generation);
        Volatile.Write(ref _networkId, id);
        Status = null;
        SuggestionError = null;
        _machineAlias = _machineDraft = _machineBaseline = null;
        ReadingNetwork = true;
        _lastRevision = null;
        ConfirmStop = false;
        ConfirmLeave = false;
        Events.Clear();
        _lastSnapshot = null;
        DiscardPathDraft();
        if (!automatic)
            Draft = new();
        Message = "正在读取网络状态…";
    }

    /// <summary>仅接收当前网络和当前切换代次的状态, 同步检查打开的表单是否过期.</summary>
    /// <param name="status">轮询或提交返回的快照.</param>
    /// <param name="generation">发起请求时的界面代次.</param>
    /// <param name="details">后台线程预读的本机信息, 未提供时就地读取.</param>
    /// <returns>当前界面已接受此结果.</returns>
    internal bool ApplyStatus(
        DaemonStatus status,
        int generation,
        NetworkDetails?[]? details = null
    )
    {
        if (generation != Generation || status.NetworkId != NetworkId)
            return false;
        if (
            !SameNetwork(status, Status)
            || !status.DiscoveryEnabled
            || !(status.Paths ?? []).SequenceEqual(Status?.Paths ?? [])
        )
            SuggestionError = null;
        if (!status.NetworkConfigured || !SameNetwork(status, Status))
            ConfirmLeave = false;
        _machineAlias = MachineAlias.Read(status);
        if (status.Running && _lastRevision != status.NetworkRevision)
            _machineDraft = _machineBaseline = null;
        Volatile.Write(ref _details, details ?? ReadDetails(status));
        ReadingNetwork = false;
        Status = status.Running ? status : null;
        Editor?.Observe(Status);
        if (
            status.Running && (!status.NetworkConfigured || _lastRevision != status.NetworkRevision)
        )
        {
            Events.Clear();
            _lastSnapshot = null;
            if (HasPathDraft && (_lastRevision.HasValue || !status.NetworkConfigured))
                StalePathDraft = true;
            _lastRevision = status.NetworkRevision;
        }
        if (
            status is { Running: true, NetworkConfigured: false }
            && Networks?.FirstOrDefault(n => n.Configured) is { } first
            && !HasNetworkDraft
            && !EditingNetwork
        )
        {
            SelectNetwork(first.Id, automatic: true);
            return true;
        }
        if (status.NetworkConfigured || !status.Running)
            RecordChanges(Status);
        Message =
            !status.Running ? "后台未连接, 正在重试"
            : status.WaitingPaths > 0
                ? $"后台已连接。{status.WaitingPaths} 条路径因本机地址不可用已暂停，正在自动重试。"
            : "后台已连接";
        if (status.Running && !Saving && status.Policy is not null)
            Draft.Observe(status.Policy);
        return true;
    }

    /// <summary>打开本窗口内的表单. 写入其他空位时先读取完整版本, 不切换当前网络.</summary>
    /// <param name="dispatcher">界面线程调度器.</param>
    /// <param name="changed">重绘通知.</param>
    /// <param name="addTo">要添加的空位, 留空表示更换当前网络.</param>
    /// <param name="complete">只核对并补全已有网络的显示信息.</param>
    internal void OpenNetworkEditor(
        IDispatcher dispatcher,
        Action changed,
        int? addTo = null,
        bool complete = false
    )
    {
        if (
            EditingNetwork
            || Configuring
            || Saving
            || Switching
            || Networks is null
            || Status is not { } current
            || (addTo.HasValue ? addTo != AddCandidate : !current.NetworkConfigured)
        )
            return;

        ConfirmStop = ConfirmLeave = false;
        var editor = new NetworkEditor(current, addTo ?? NetworkId, !addTo.HasValue, complete)
        {
            MachineName = complete ? MachineName : DefaultMachineName,
            OriginalMachineName = complete ? _machineAlias : "",
        };
        Editor = editor;
        editor.Observe(current);
        if (!editor.Stale)
        {
            if (editor.Id == NetworkId)
                editor.Begin(current);
            else
            {
                var load = ReadTargetAsync(editor, dispatcher, changed, _lifetime.Token);
                _targetRead = _targetRead is { IsCompleted: false } pending
                    ? Task.WhenAll(pending, load)
                    : load;
            }
        }
        changed();
    }

    /// <summary>仅向仍打开的同一表单交付空位详情, 已取消的读取不会影响下次编辑.</summary>
    /// <param name="editor">打开时的目标和实例.</param>
    /// <param name="dispatcher">界面线程调度器.</param>
    /// <param name="changed">重绘通知.</param>
    /// <param name="token">窗口生命周期.</param>
    /// <returns>已完成读取并安排更新.</returns>
    private async Task ReadTargetAsync(
        NetworkEditor editor,
        IDispatcher dispatcher,
        Action changed,
        CancellationToken token
    )
    {
        DaemonStatus? target;
        try
        {
            target = await DaemonClient
                .GetStatusAsync(_directory, editor.Id, token)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (IsNetworkError(error))
        {
            target = null;
        }

        if (token.IsCancellationRequested)
            return;
        dispatcher.Post(() =>
        {
            if (token.IsCancellationRequested || editor != Editor)
                return;
            if (target is null)
                editor.Reject("无法读取网络状态，请取消后重试。");
            else
                editor.Begin(target);
            changed();
        });
    }

    /// <summary>取消编辑, 不影响策略和路径草稿. 提交已发出时不提供虚假的撤销.</summary>
    internal void CancelNetworkEditor()
    {
        if (!Configuring)
            Editor = null;
    }

    /// <summary>只在显式提交时复制两项输入, 先校验长度, 再由共用派生逻辑检查强度.</summary>
    /// <param name="name">可见输入框中的网络名.</param>
    /// <param name="password">默认隐藏的密码.</param>
    /// <param name="dispatcher">界面线程调度器.</param>
    /// <param name="changed">重绘通知.</param>
    internal void SaveNetwork(
        ReadOnlySpan<char> name,
        ReadOnlySpan<char> password,
        IDispatcher dispatcher,
        Action changed
    )
    {
        if (
            Editor is not { Target: not null, Stale: false } editor
            || Configuring
            || Saving
            || Switching
            || editor.Replacing && !editor.Confirmed
        )
            return;
        editor.Observe(Status);
        if (editor.Stale)
        {
            changed();
            return;
        }
        editor.Error =
            name.Length is < 1 or > 64 ? "网络名须为 1 至 64 个字符。"
            : password.Length is < 12 or > 128 ? "密码须为 12 至 128 个字符。"
            : name.Trim().Length != name.Length || password.Trim().Length != password.Length
                ? "网络名和密码的首尾不能有空白。"
            : name.SequenceEqual(password) ? "密码不能与网络名相同。"
            : MachineError(editor.MachineName);
        if (editor.Error.Length > 0)
        {
            changed();
            return;
        }
        Configuring = true;
        Interlocked.Increment(ref _generation);
        _configuration = SaveNetworkAsync(
            editor,
            name.ToArray(),
            password.ToArray(),
            dispatcher,
            changed,
            _lifetime.Token
        );
        changed();
    }

    /// <summary>提交前复核后台和目标快照, 始终使用原版本提交. 不将输入写入进程参数或提示.</summary>
    /// <param name="editor">已锁定目标的表单.</param>
    /// <param name="name">本次提交独占的网络名副本, 使用后清零.</param>
    /// <param name="password">本次提交独占的密码副本, 使用后清零.</param>
    /// <param name="dispatcher">界面线程调度器.</param>
    /// <param name="changed">重绘通知.</param>
    /// <param name="token">窗口生命周期.</param>
    /// <returns>已清空副本并安排更新.</returns>
    private async Task SaveNetworkAsync(
        NetworkEditor editor,
        char[] name,
        char[] password,
        IDispatcher dispatcher,
        Action changed,
        CancellationToken token
    )
    {
        var target = editor.Target!;
        var directory = target.CliDirectory!;
        var machineAlias = Alias(editor.MachineName);
        bool named = false;
        DaemonStatus? saved = null;
        NetworkDetails? details = null;
        string? validation = null;
        try
        {
            var current = await DaemonClient
                .GetStatusAsync(directory, editor.Id, token)
                .ConfigureAwait(false);
            if (editor.MatchesTarget(current))
            {
                var result = editor.Completing
                    ? current
                    : await DaemonClient
                        .SetNetworkAsync(
                            directory,
                            name,
                            password,
                            target.NetworkRevision,
                            token,
                            editor.Id
                        )
                        .ConfigureAwait(false);
                if (
                    result is { Running: true, NetworkConfigured: true }
                    && result.NetworkId == editor.Id
                    && result.CliDirectory == directory
                    && result.Pid == target.Pid
                    && result.StartedAtUtc == target.StartedAtUtc
                    && result.NetworkRevision != Guid.Empty
                    && (result.NetworkRevision == target.NetworkRevision) == editor.Completing
                )
                {
                    details = await Task.Run(
                            () => NetworkDetails.Save(result, name, password, token),
                            token
                        )
                        .ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (details is not null)
                        named = MachineAlias.Save(
                            result,
                            editor.OriginalMachineName,
                            machineAlias,
                            details.Identity
                        );
                    var verified = await DaemonClient
                        .GetStatusAsync(directory, editor.Id, token)
                        .ConfigureAwait(false);
                    if (SameNetwork(result, verified))
                    {
                        if (editor.Completing && details is null)
                            validation = "网络名或密码与当前网络不匹配，请核对后重试。";
                        else if (
                            details is not null
                            && NetworkDetails.Read(directory, editor.Id, details) == details
                        )
                            saved = verified;
                    }
                }
            }
        }
        catch (ArgumentException)
        {
            saved = null;
            validation = "请使用至少 6 种不同字符的密码，两项均不能含控制字符。";
        }
        catch (Exception error) when (IsNetworkError(error))
        {
            // 通信中断也可能已写入. 禁止基于这份快照重试.
            saved = null;
        }
        finally
        {
            Array.Clear(name);
            Array.Clear(password);
        }

        if (token.IsCancellationRequested)
            return;
        dispatcher.Post(() =>
        {
            if (token.IsCancellationRequested || Editor != editor)
                return;
            Configuring = false;
            Interlocked.Increment(ref _generation);
            if (validation is not null)
                editor.Error = validation;
            else if (saved is null || details is null)
                editor.Reject("未能确认保存结果，请取消并核对最新网络状态。");
            else
            {
                Editor = null;
                var snapshot = (NetworkDetails?[])_details.Clone();
                snapshot[editor.Id] = details;
                Volatile.Write(ref _details, snapshot);
                if (saved.NetworkId != NetworkId && !HasNetworkDraft)
                    SelectNetwork(saved.NetworkId, automatic: true);
                if (saved.NetworkId == NetworkId)
                    ApplyStatus(saved, Generation);
                else if (Status is not null)
                    Status = Status with { Networks = saved.Networks };
                Message =
                    !named ? "已核对网络，机器名称未能保存，请在网络管理中核对。"
                    : details.SessionOnly
                        ? "已核对网络，本机未能安全保存名称和密码，仅本窗口可查看。"
                    : (
                        editor.Completing ? "已补全"
                        : editor.Replacing ? "已更换"
                        : "已添加"
                    )
                        + "「"
                        + NetworkLabel(editor.Id)
                        + "」";
            }
            changed();
        });
    }

    /// <summary>只处理可向用户报告为未确认的本地配置和通信故障.</summary>
    /// <param name="error">原始异常, 不传给视图.</param>
    /// <returns>是否属于可报告的本地故障.</returns>
    private static bool IsNetworkError(Exception error) =>
        error
            is IOException
                or InvalidDataException
                or TimeoutException
                or InvalidOperationException
                or ArgumentException
                or UnauthorizedAccessException
                or OperationCanceledException
                or System.Text.Json.JsonException
                or System.ComponentModel.Win32Exception
                or System.Security.SecurityException
                or System.Security.Cryptography.CryptographicException;

    /// <summary>服务无权读取私有显示文件. 只在已确认的同一网络开启发现时向后台同步显式别名, 失败由轮询重试.</summary>
    /// <param name="status">当前运行实例的真实状态.</param>
    /// <param name="token">窗口生命周期.</param>
    /// <returns>同一身份的最新状态, 不用失效请求切换网络.</returns>
    internal static async Task<DaemonStatus> SyncDeviceNameAsync(
        DaemonStatus status,
        CancellationToken token
    )
    {
        if (
            !status.DiscoveryEnabled
            || MachineAlias.Read(status) is not { } alias
            || alias == (status.SharedDeviceName ?? "")
        )
            return status;
        try
        {
            var result = await DaemonClient
                .SetDeviceNameAsync(status, alias, token)
                .ConfigureAwait(false);
            return SameNetwork(status, result) ? result : status;
        }
        catch (Exception error) when (!token.IsCancellationRequested && IsNetworkError(error))
        {
            return status;
        }
    }

    /// <summary>未选中的网络也可独立发现设备. 逐一核实该网络的真实版本, 不复用选中网络的别名.</summary>
    /// <param name="status">当前网络和其余槽位摘要.</param>
    /// <param name="token">窗口生命周期.</param>
    /// <returns>本轮已完成, 失败的槽位稍后重试.</returns>
    internal static async Task SyncOtherNetworksAsync(DaemonStatus status, CancellationToken token)
    {
        if (!status.Running || status.CliDirectory is not { } directory)
            return;
        foreach (var network in status.Networks ?? [])
        {
            if (!network.Configured || !network.DiscoveryEnabled || network.Id == status.NetworkId)
                continue;
            try
            {
                var target = await DaemonClient
                    .GetStatusAsync(directory, network.Id, token)
                    .ConfigureAwait(false);
                if (
                    target.Pid != status.Pid
                    || target.StartedAtUtc != status.StartedAtUtc
                    || target.CliDirectory != directory
                    || target.NetworkId != network.Id
                )
                    return;
                await SyncDeviceNameAsync(target, token).ConfigureAwait(false);
            }
            catch (Exception error) when (!token.IsCancellationRequested && IsNetworkError(error))
            {
                continue;
            }
        }
    }

    /// <summary>启动唯一轮询并将状态更新派发到界面线程.</summary>
    internal void Start(IDispatcher dispatcher, Action changed)
    {
        _monitor ??= MonitorAsync(dispatcher, changed, _lifetime.Token);
    }

    /// <summary>仅在确认未安装服务后建立一次窗口会话. 服务移交会释放旧管道, 卸载后须重新核实并借用或启动.</summary>
    /// <param name="service">本轮服务管理器的查询结果.</param>
    /// <param name="token">窗口生命周期.</param>
    /// <returns>本窗口已有的会话或新会话. 服务仍在、状态不明或只允许维护时不启动.</returns>
    internal async Task<DesktopSession?> EnsureWindowSessionAsync(
        VelaService service,
        CancellationToken token
    )
    {
        if (
            maintenance
            || Switching
            || _lifetime.IsCancellationRequested
            || token.IsCancellationRequested
            || _removalUnconfirmed
            || service != VelaService.Missing
            || Background?.IsService == true
        )
            return null;
        if (_resumeAfterService)
        {
            if (_session is { HasRunningChild: false } old)
            {
                _session = null;
                await old.DisposeAsync().ConfigureAwait(false);
            }
            _resumeAfterService = false;
        }
        // 即使临时托盘主动退出也保留原会话标记, 避免将退出误认作服务卸载.
        return _session ??= await DesktopSession
            .OpenWindowAsync(_directory, token)
            .ConfigureAwait(false);
    }

    /// <summary>托盘退出时先取消轮询与重连, 由宿主正常关窗并释放本窗口的会话.</summary>
    internal void StopForTrayExit() => _lifetime.Cancel();

    /// <summary>刷新服务与临时驻留状态. 即使服务停止也显示, 托盘退出后不自动重启临时进程.</summary>
    /// <param name="dispatcher">界面线程调度器.</param>
    /// <param name="changed">重绘通知.</param>
    /// <param name="token">窗口生命周期.</param>
    private async Task MonitorAsync(IDispatcher dispatcher, Action changed, CancellationToken token)
    {
        var service = VelaService.Unknown;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var generation = Generation;
                var networkId = NetworkId;
                try
                {
                    if (Switching)
                    {
                        await Task.Delay(200, token).ConfigureAwait(false);
                        continue;
                    }
                    if (
                        SettingsVisible
                        || service != VelaService.Missing
                        || maintenance
                        || _resumeAfterService
                    )
                        service = await DesktopSession
                            .QueryServiceAsync(token)
                            .ConfigureAwait(false);
                    // 其他窗口卸载时先让界面释放旧服务托盘, 下一轮再启动可拥有图标的临时后台.
                    await EnsureWindowSessionAsync(service, token).ConfigureAwait(false);
                    var status = await DaemonClient
                        .GetTransportStatusAsync(_directory, networkId, token)
                        .ConfigureAwait(false);
                    status = await SyncDeviceNameAsync(status, token).ConfigureAwait(false);
                    var details = ReadDetails(status);
                    var control = DesktopSwitch.Inspect(service, status, _session, _directory);
                    if (!status.Running || service == VelaService.Stopped)
                        service = VelaService.Unknown;
                    dispatcher.Post(() =>
                    {
                        if (
                            !token.IsCancellationRequested
                            && !Switching
                            && !Configuring
                            && !Saving
                            && ApplyStatus(
                                status.Running ? status : status with { NetworkId = networkId },
                                generation,
                                details
                            )
                        )
                        {
                            ApplyBackground(control);
                            changed();
                        }
                    });
                    await SyncOtherNetworksAsync(status, token).ConfigureAwait(false);
                }
                catch (Exception error)
                    when (error
                            is IOException
                                or TimeoutException
                                or InvalidOperationException
                                or UnauthorizedAccessException
                                or System.Text.Json.JsonException
                                or System.ComponentModel.Win32Exception
                        || error is OperationCanceledException && !token.IsCancellationRequested
                    )
                {
                    // 权限不同的普通窗口仍能看到已注册的服务, 并可主动打开同账号管理员维护窗口.
                    var observed = service;
                    service = VelaService.Unknown;
                    dispatcher.Post(() =>
                    {
                        if (
                            !token.IsCancellationRequested
                            && generation == Generation
                            && !Configuring
                            && !Switching
                        )
                        {
                            Background = observed is VelaService.Running or VelaService.Stopped
                                ? new(observed, true, false, null, null)
                                : null;
                            CancelServiceConfirmation();
                            ConfirmLeave = false;
                            ReadingNetwork = false;
                            RecordChanges(null);
                            Status = null;
                            Editor?.Observe(null);
                            Message =
                                Background?.IsService == true && FilteredAdministrator
                                    ? "系统服务已安装，请在系统设置中以管理员身份维护。"
                                    : "后台未连接, 正在重试。";
                            changed();
                        }
                    });
                }
                await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    /// <summary>切换与轮询共用状态显示. 只有本窗口明确卸载成功的回读可以显示成功提示.</summary>
    /// <param name="control">已核对的后台开关.</param>
    /// <param name="removed">是否刚刚成功执行卸载.</param>
    internal void ApplyBackground(DesktopSwitch control, bool removed = false)
    {
        if (Background != control)
        {
            CancelServiceConfirmation();
            ServiceNotice = "";
        }
        Background = control;
        if (control.Service is VelaService.Running or VelaService.Stopped || removed)
        {
            _resumeAfterService = true;
            _removalUnconfirmed = false;
        }
        _removedService =
            (removed || _removedService)
            && control is { Service: VelaService.Missing, Enabled: false }
            && Status is null;
        if (_removedService)
            Message = maintenance
                ? "服务已卸载，配置已保留。请返回普通窗口。"
                : "服务已卸载，配置已保留。正在恢复普通后台。";
        else if (control.Service == VelaService.Stopped)
            Message = "系统服务已安装，当前已停止。";
        else if (control.Service == VelaService.Missing && Status is null && control.Pid is null)
            Message = "后台未运行。重新打开窗口可启动临时后台。";
        else if (
            OperatingSystem.IsWindows()
            && control is { Service: VelaService.Missing, CanChange: true }
            && Status?.Mode == "desktop"
        )
            Message = "托盘不可用，关闭本窗口将停止测量。";
    }

    /// <summary>只接受当前未安装快照. Windows 点击后直接交由系统授权, Linux 保留确认.</summary>
    /// <param name="expected">渲染时的后台快照.</param>
    /// <param name="confirmed">已点击安装确认.</param>
    /// <param name="dispatcher">窗口调度器.</param>
    /// <param name="changed">重绘通知.</param>
    internal void InstallService(
        DesktopSwitch expected,
        bool confirmed,
        IDispatcher dispatcher,
        Action changed
    )
    {
        if (
            Switching
            || Saving
            || Configuring
            || EditingNetwork
            || ConfirmStop
            || !SettingsVisible
            || expected != Background
            || !expected.CanInstall
            || maintenance
        )
            return;
        if (!OperatingSystem.IsWindows() && !confirmed)
        {
            if (ConfirmInstall)
                return;
            SwitchError = ServiceNotice = "";
            ConfirmInstall = true;
            changed();
            return;
        }
        if (!OperatingSystem.IsWindows() && !ConfirmInstall)
            return;
        CancelServiceConfirmation();
        SwitchError = ServiceNotice = "";
        Switching = true;
        Interlocked.Increment(ref _generation);
        changed();
        _switching = InstallServiceAsync(expected, dispatcher, changed, _lifetime.Token);
    }

    /// <summary>异步交接临时后台. 只在回读成功后展示已安装, 失败后等待新快照.</summary>
    private async Task InstallServiceAsync(
        DesktopSwitch expected,
        IDispatcher dispatcher,
        Action changed,
        CancellationToken token
    )
    {
        try
        {
            var result = await (
                InstallOperation?.Invoke(expected, token)
                ?? ServiceInstallation.InstallAsync(
                    expected,
                    _directory,
                    _session,
                    NetworkId,
                    token
                )
            ).ConfigureAwait(false);
            dispatcher.Post(() =>
            {
                if (token.IsCancellationRequested)
                    return;
                Switching = false;
                var generation = Interlocked.Increment(ref _generation);
                ApplyStatus(
                    result.Status.Running
                        ? result.Status
                        : result.Status with
                        {
                            NetworkId = NetworkId,
                        },
                    generation
                );
                ApplyBackground(result.Switch);
                ServiceNotice = "系统服务已安装并启动，开机自动运行。";
                changed();
            });
        }
        catch (Exception error) when (IsNetworkError(error))
        {
            dispatcher.Post(() =>
            {
                if (token.IsCancellationRequested)
                    return;
                Switching = false;
                Interlocked.Increment(ref _generation);
                Background = null;
                Status = null;
                Message = "正在重新核对后台状态…";
                SwitchError = error switch
                {
                    InstallationException known => known.Message,
                    OperationCanceledException => "已取消安装。",
                    UnauthorizedAccessException => "安装权限不足，请检查管理员授权。",
                    _ => "无法确认安装结果，请核对服务状态。",
                };
                changed();
            });
        }
    }

    /// <summary>只有普通管理员令牌且已确认服务存在时允许请求同账号授权.</summary>
    /// <param name="dispatcher">窗口调度器.</param>
    /// <param name="changed">重绘通知.</param>
    internal void MaintainService(IDispatcher dispatcher, Action changed)
    {
        if (
            !OperatingSystem.IsWindows()
            || !FilteredAdministrator
            || Switching
            || Saving
            || Configuring
            || Background?.Service is not (VelaService.Running or VelaService.Stopped)
        )
            return;
        CancelServiceConfirmation();
        Switching = true;
        SwitchError = "";
        changed();
        _switching = OpenAsync(_lifetime.Token);

        async Task OpenAsync(CancellationToken token)
        {
            var errorMessage = "";
            try
            {
                await WindowsSetup.MaintainAsync(_directory, token).ConfigureAwait(false);
            }
            catch (Exception error) when (IsNetworkError(error))
            {
                errorMessage = error
                    is System.ComponentModel.Win32Exception { NativeErrorCode: 1223 }
                    ? "已取消管理员授权。"
                    : "无法打开维护窗口，请检查账号和程序目录。";
            }
            if (!token.IsCancellationRequested)
                dispatcher.Post(() =>
                {
                    if (token.IsCancellationRequested)
                        return;
                    Switching = false;
                    SwitchError = errorMessage;
                    changed();
                });
        }
    }

    /// <summary>维护窗口不把服务消失当作普通安装入口.</summary>
    internal bool Maintenance => maintenance;

    /// <summary>仅处理当前页面对应的操作. 驻留和卸载不可互换, 卸载另需确认.</summary>
    /// <param name="expected">生成此按钮时绑定的实例及服务状态.</param>
    /// <param name="confirm">是否点击了单独的确认按钮.</param>
    /// <param name="dispatcher">界面线程调度器.</param>
    /// <param name="changed">重绘通知.</param>
    internal void ToggleBackground(
        DesktopSwitch? expected,
        bool confirm,
        IDispatcher dispatcher,
        Action changed
    )
    {
        if (
            Switching
            || ConfirmInstall
            || Environment.TickCount64 < _nextToggle
            || Saving
            || Configuring
            || EditingNetwork
            || Background is not { CanChange: true } current
            || expected != current
            || OperatingSystem.IsWindows() && !current.IsService
        )
            return;
        if (current.IsService && current.Enabled != true)
            return;
        if (current.IsService && !confirm)
        {
            ConfirmStop = true;
            changed();
            return;
        }
        if (confirm && (!ConfirmStop || !current.IsService || current.Enabled != true))
            return;
        ConfirmStop = false;
        ConfirmLeave = false;
        Switching = true;
        // 本地管道可能在双击的第二次释放前完成, 防止一次双击连续翻转两次.
        _nextToggle = Environment.TickCount64 + 450;
        SwitchError = "";
        Interlocked.Increment(ref _generation);
        changed();
        _switching = SwitchAsync(current, dispatcher, changed, _lifetime.Token);
    }

    /// <summary>丢弃切换前或切换中到达的轮询结果, 失败时仅显示重新核实的状态.</summary>
    /// <param name="current">用户操作所依据的快照.</param>
    /// <param name="dispatcher">界面线程调度器.</param>
    /// <param name="changed">重绘通知.</param>
    /// <param name="token">窗口生命周期.</param>
    /// <returns>切换已完成或已安排刷新.</returns>
    private async Task SwitchAsync(
        DesktopSwitch current,
        IDispatcher dispatcher,
        Action changed,
        CancellationToken token
    )
    {
        try
        {
            var result = await current
                .ChangeAsync(_directory, _session, NetworkId, token)
                .ConfigureAwait(false);
            dispatcher.Post(() =>
            {
                if (token.IsCancellationRequested)
                    return;
                var generation = Interlocked.Increment(ref _generation);
                Switching = false;
                ApplyStatus(
                    result.Status.Running
                        ? result.Status
                        : result.Status with
                        {
                            NetworkId = NetworkId,
                        },
                    generation
                );
                ApplyBackground(result.Switch, removed: current.IsService);
                changed();
            });
        }
        catch (Exception error) when (ServiceInstallation.IsExpected(error))
        {
            dispatcher.Post(() =>
            {
                if (token.IsCancellationRequested)
                    return;
                Interlocked.Increment(ref _generation);
                Switching = false;
                Background = null;
                Status = null;
                Message = "正在重新核对后台状态…";
                _removalUnconfirmed = current.IsService;
                SwitchError = current.IsService
                    ? "未能确认卸载，请检查服务状态、管理权限和运行账号。"
                    : "上次操作未确认，请检查后台是否已由其他窗口管理。";
                changed();
            });
        }
    }

    /// <summary>记录窗口会话中的状态和建议变化, 仅替换方向两端的节点显示名称.</summary>
    /// <param name="status">已通过代次检查的网络快照.</param>
    private void RecordChanges(DaemonStatus? status)
    {
        var preview = status?.Preview;
        var snapshot =
            status is null ? "后台断开"
            : preview is null ? "等待后台快照"
            : preview.Directions.Length == 0 ? "空闲, 暂无方向"
            : string.Join(
                "; ",
                preview.Directions.Select(d =>
                    $"{string.Join(" → ", d.Direction.Split("->", StringSplitOptions.TrimEntries).Select(DisplayNode))} · 建议 {DeviceLabels.Path(d.SelectedPath ?? "无")}，"
                    + string.Join(
                        "，",
                        d.Candidates.Select(c =>
                            $"{DeviceLabels.Path(c.Path)} {PathReading.StateName(c.State)}"
                        )
                    )
                )
            );
        if (snapshot == _lastSnapshot)
            return;
        _lastSnapshot = snapshot;
        var label = preview?.Synthetic == true ? "模拟预览" : "选路预览";
        Events.Insert(0, $"{DateTime.Now:HH:mm:ss}  {label}: {snapshot}");
        if (Events.Count > 30)
            Events.RemoveAt(Events.Count - 1);
    }

    /// <summary>验证后提交完整策略, 失败时保留用户草稿.</summary>
    internal void Save(IDispatcher dispatcher, Action changed)
    {
        if (
            Saving
            || Switching
            || EditingNetwork
            || Status?.Policy is null
            || Draft.Conflict
            || Draft.Baseline is null
        )
            return;
        RoutePolicy policy;
        try
        {
            policy = Draft.Parse();
        }
        catch (ArgumentException error)
        {
            Message = "策略无效: " + error.Message;
            changed();
            return;
        }
        Saving = true;
        Interlocked.Increment(ref _generation);
        changed();
        _save = SaveAsync(policy, Draft.Baseline, dispatcher, changed, _lifetime.Token);
    }

    /// <summary>提交路径集合, 使用后台版本进行冲突检测.</summary>
    internal void UpdatePaths(
        PeerPath[] paths,
        IDispatcher dispatcher,
        Action changed,
        bool clearSimple = false
    )
    {
        if (Switching || Configuring || EditingNetwork || Status?.CliDirectory is not { } directory)
            return;
        var expected = Status.Paths ?? [];
        var revision = Status.NetworkRevision;
        ConfirmLeave = false;
        Configuring = true;
        Interlocked.Increment(ref _generation);
        changed();
        _configuration = ConfigureAsync(
            token =>
                DaemonClient.UpdatePathsAsync(
                    directory,
                    paths,
                    expected,
                    token,
                    NetworkId,
                    revision
                ),
            "路径配置已更新",
            dispatcher,
            changed,
            clearSimple
                ? () =>
                {
                    SimpleLocal = SimplePeer = "";
                }
                : null
        );
    }

    /// <summary>退出已配置的网络, 使用版本号防止覆盖并发变更.</summary>
    /// <param name="dispatcher">界面线程调度器.</param>
    /// <param name="changed">重绘通知.</param>
    internal void LeaveNetwork(IDispatcher dispatcher, Action changed)
    {
        if (
            Configuring
            || Switching
            || EditingNetwork
            || Status?.CliDirectory is not { } directory
            || !Status.NetworkConfigured
        )
            return;
        var target = Status;
        var details = Details(target.NetworkId);
        var label = NetworkLabel(target.NetworkId);
        ConfirmLeave = false;
        Configuring = true;
        Interlocked.Increment(ref _generation);
        changed();
        _configuration = ConfigureAsync(
            async token =>
            {
                var current = await DaemonClient
                    .GetStatusAsync(directory, target.NetworkId, token)
                    .ConfigureAwait(false);
                if (!SameNetwork(target, current))
                    throw new InvalidOperationException("网络状态已变化.");
                var left = await DaemonClient
                    .LeaveNetworkAsync(directory, target.NetworkRevision, token, target.NetworkId)
                    .ConfigureAwait(false);
                if (
                    !left.Running
                    || left.NetworkConfigured
                    || left.CliDirectory != directory
                    || left.NetworkId != target.NetworkId
                    || left.Pid != target.Pid
                    || left.StartedAtUtc != target.StartedAtUtc
                    || left.NetworkRevision == target.NetworkRevision
                )
                    throw new InvalidOperationException("未确认退出.");
                if (details?.Forget(target) == false)
                    throw new IOException("无法删除本机显示记录.");
                return left;
            },
            $"已退出「{label}」",
            dispatcher,
            changed
        );
    }

    /// <summary>按按钮显示的网络快照切换发现或推荐自动添加, 只采用后台实际返回的状态.</summary>
    /// <param name="target">生成按钮的原始网络快照.</param>
    /// <param name="autoAdd">是否切换推荐自动添加.</param>
    /// <param name="dispatcher">界面调度器.</param>
    /// <param name="changed">重绘通知.</param>
    internal void ToggleDiscovery(
        DaemonStatus target,
        bool autoAdd,
        IDispatcher dispatcher,
        Action changed
    )
    {
        if (
            Switching
            || Configuring
            || Saving
            || EditingNetwork
            || !ReferenceEquals(target, Status)
            || !target.Running
            || !target.NetworkConfigured
            || target.NetworkId != NetworkId
            || target.CliDirectory is not { } directory
            || autoAdd && !target.DiscoveryEnabled
        )
            return;
        var expected = autoAdd ? target.AutoAddEnabled : target.DiscoveryEnabled;
        Func<string, bool, bool, CancellationToken, int, Guid, Task<DaemonStatus>> update = autoAdd
            ? DaemonClient.SetAutoAddAsync
            : DaemonClient.SetDiscoveryAsync;
        var message = autoAdd
            ? expected
                ? "本机已停止自动发起，仍可接收对端发起的连接，已保存路径保留"
                : "已开启自动添加推荐设备，本机会主动发起，双向认证通过后保存"
            : expected
                ? "已关闭自动发现和自动添加，已保存路径保留"
                : "已开启自动发现，任一端可发起添加";
        ConfirmLeave = false;
        Configuring = true;
        Interlocked.Increment(ref _generation);
        changed();
        _configuration = ConfigureAsync(
            async token =>
            {
                var updated = await update(
                        directory,
                        !expected,
                        expected,
                        token,
                        target.NetworkId,
                        target.NetworkRevision
                    )
                    .ConfigureAwait(false);
                return await SyncDeviceNameAsync(updated, token).ConfigureAwait(false);
            },
            message,
            dispatcher,
            changed
        );
    }

    /// <summary>只按原始快照提交一次. 来源过期或提交未确认时, 保留可在设备路径处核对的提示.</summary>
    /// <param name="target">选择来源时显示的网络快照.</param>
    /// <param name="id">当前来源编号.</param>
    /// <param name="accept">确认添加或忽略.</param>
    /// <param name="dispatcher">界面线程调度器.</param>
    /// <param name="changed">重绘通知.</param>
    /// <param name="advertise">只用于当前推荐的本机固定映射覆盖.</param>
    internal void DecideSuggestion(
        DaemonStatus target,
        string id,
        bool accept,
        IDispatcher dispatcher,
        Action changed,
        string? advertise = null
    )
    {
        if (Configuring || Switching || EditingNetwork || target.NetworkId != NetworkId)
            return;
        if (
            !ReferenceEquals(target, Status)
            || !target.NetworkConfigured
            || Status?.CliDirectory is not { } directory
            || !Status.DiscoveryEnabled
        )
        {
            SuggestionError = "网络状态已刷新，本次操作未提交，请重新选择来源。";
            changed();
            return;
        }
        SuggestionError = null;
        var revision = Status.NetworkRevision;
        ConfirmLeave = false;
        Configuring = true;
        Interlocked.Increment(ref _generation);
        changed();
        _configuration = ConfigureAsync(
            token =>
                accept
                    ? DaemonClient.AcceptSuggestionAsync(
                        directory,
                        id,
                        token,
                        NetworkId,
                        revision,
                        advertise
                    )
                    : DaemonClient.IgnoreSuggestionAsync(directory, id, token, NetworkId, revision),
            accept ? "已保存设备路径，双向认证通过后显示连通状态。" : "已忽略推荐",
            dispatcher,
            changed,
            failed: error =>
                SuggestionError = error switch
                {
                    InvalidOperationException e
                        when e.Message.StartsWith("本地端点无法绑定", StringComparison.Ordinal) =>
                        "本机地址或端口无法绑定，路径未保存。请核对本机地址和端口占用后重新选择来源。",
                    InvalidOperationException e
                        when e.Message.StartsWith("该来源已失效", StringComparison.Ordinal) =>
                        "推荐来源已失效或已处理，请核对设备路径后重新选择。",
                    _ => accept
                        ? "未能确认添加，请先核对设备路径。若尚未保存，请检查推荐来源、地址和端口后重试。"
                        : "未能确认忽略，请核对最新推荐。",
                }
        );
    }

    /// <summary>在界面线程更新配置结果. 失败后保留输入并重新读取后台.</summary>
    /// <param name="operation">本次操作.</param>
    /// <param name="success">成功提示.</param>
    /// <param name="dispatcher">界面调度器.</param>
    /// <param name="changed">界面重绘通知.</param>
    /// <param name="committed">仅在确认持久化后清理相应草稿.</param>
    /// <param name="failure">未确认时的通用提示.</param>
    /// <param name="failed">在界面线程保留本次操作的具体失败提示.</param>
    /// <returns>完成请求或已安排界面更新.</returns>
    private async Task ConfigureAsync(
        Func<CancellationToken, Task<DaemonStatus>> operation,
        string success,
        IDispatcher dispatcher,
        Action changed,
        Action? committed = null,
        string failure = "配置未确认, 请等待刷新并检查输入或冲突后重试。",
        Action<Exception>? failed = null
    )
    {
        try
        {
            var status = await operation(_lifetime.Token).ConfigureAwait(false);
            dispatcher.Post(() =>
            {
                if (_lifetime.IsCancellationRequested)
                    return;
                Configuring = false;
                committed?.Invoke();
                ApplyStatus(status, Interlocked.Increment(ref _generation));
                if (!ReadingNetwork)
                    Message = success;
                changed();
            });
        }
        catch (Exception error)
            when (error
                    is IOException
                        or TimeoutException
                        or InvalidOperationException
                        or ArgumentException
                        or System.Text.Json.JsonException
                        or OperationCanceledException
            )
        {
            dispatcher.Post(() =>
            {
                if (_lifetime.IsCancellationRequested)
                    return;
                Interlocked.Increment(ref _generation);
                Configuring = false;
                Message = failure;
                failed?.Invoke(error);
                changed();
            });
        }
    }

    /// <summary>等待后台确认并在界面线程显示结果.</summary>
    private async Task SaveAsync(
        RoutePolicy policy,
        RoutePolicy expected,
        IDispatcher dispatcher,
        Action changed,
        CancellationToken token
    )
    {
        try
        {
            await DaemonClient
                .UpdatePolicyAsync(_directory, policy, expected, token)
                .ConfigureAwait(false);
            var status = await DaemonClient
                .GetTransportStatusAsync(_directory, NetworkId, token)
                .ConfigureAwait(false);
            dispatcher.Post(() =>
            {
                if (!token.IsCancellationRequested)
                {
                    Draft.Load(policy);
                    Saving = false;
                    ApplyStatus(status, Interlocked.Increment(ref _generation));
                    Message = "策略已提交并生效";
                    changed();
                }
            });
        }
        catch (Exception error)
            when (error
                    is IOException
                        or TimeoutException
                        or InvalidOperationException
                        or ArgumentException
                        or System.Text.Json.JsonException
                        or OperationCanceledException
            )
        {
            var message = error.Message;
            dispatcher.Post(() =>
            {
                if (!token.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _generation);
                    Saving = false;
                    Message = "提交失败: " + message;
                    changed();
                }
            });
        }
    }

    /// <summary>停止请求、丢弃本机显示缓存并只释放本界面持有的会话.</summary>
    public async ValueTask DisposeAsync()
    {
        Editor = null;
        _lifetime.Cancel();
        if (_monitor is not null)
            await _monitor.ConfigureAwait(false);
        if (_save is not null)
            await _save.ConfigureAwait(false);
        if (_configuration is not null)
            await _configuration.ConfigureAwait(false);
        if (_passwordCheck is not null)
            await _passwordCheck.ConfigureAwait(false);
        _details = new NetworkDetails?[5];
        if (_targetRead is not null)
            await _targetRead.ConfigureAwait(false);
        if (_switching is not null)
            await _switching.ConfigureAwait(false);
        if (_session is not null)
            await _session.DisposeAsync().ConfigureAwait(false);
        _lifetime.Dispose();
    }
}
