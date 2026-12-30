using AwAUI;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Vela.AwAUI.Models;
using Vela.AwAUI.ViewModels;
using Vela.Core;

namespace Vela.AwAUI.Views;

/// <summary>后台状态、网络配置、选路预览和策略编辑页面.</summary>
/// <param name="model">窗口状态和后台操作.</param>
/// <param name="connect">挂载时是否连接后台.</param>
/// <param name="sourceAddress">离屏测试使用的路由查询.</param>
internal sealed partial class MainPage(
    MainViewModel model,
    bool connect = true,
    Func<System.Net.IPEndPoint, string?>? sourceAddress = null
) : Component
{
    /// <summary>加载本页样式.</summary>
    internal static string Css
    {
        get
        {
            using var reader = new StreamReader(
                typeof(MainPage).Assembly.GetManifestResourceStream(
                    "Vela.AwAUI.Views.MainPage.css"
                )!
            );
            return reader.ReadToEnd();
        }
    }

    private static readonly string[] Sections =
    [
        "运行概览",
        "网络管理",
        "选路策略",
        "切换记录",
        "系统设置",
    ];
    private static readonly string[] Icons =
    [
        "M3 12h4l3-8 4 16 3-8h4",
        "M9 3h6v5H9z M12 8v5 M5 16v-3h14v3 M2 16h6v5H2z M16 16h6v5h-6z",
        "M3 6h4 m4 0h10 M3 12h11 m4 0h3 M3 18h6 m4 0h8 M7 4h4v4H7z M14 10h4v4h-4z M9 16h4v4H9z",
        "M3 5v5h5 M3.5 10a9 9 0 1 1 1 7 M12 7v5l4 2",
        "M12 2l9 5v10l-9 5-9-5V7z M16 12a4 4 0 1 1-8 0a4 4 0 1 1 8 0",
    ];
    private static readonly SvgDocument Logo = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 36 36"><path fill="#48e3ca" d="M1 6L14 31 19 21 12 6Z"/><path fill="#86f4df" d="M15 31L25 6 36 6Z"/></svg>"""
    );
    private static readonly SvgDocument[] NavIcons = Icons
        .SelectMany(icon =>
            new[] { "#99b1ca", "#61edd3" }.Select(color =>
                SvgDocument.Parse(
                    $"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24"><path d="{icon}" stroke="{color}" stroke-width="1.7" fill="none" stroke-linecap="round" stroke-linejoin="round"/></svg>"""
                )
            )
        )
        .ToArray();
    private int _section;
    private bool _showLabels = true;
    private Topology? _example;
    private int? _pendingNetwork;
    private bool _menu;
    private bool _table;
    private string? _hover;
    private string? _pinned;
    private Size _size;
    private bool _advancedPaths;
    private int _pathNetworkId;
    private readonly Ref<Element> _content = new();

    /// <summary>挂载后只启动一次轮询, 窗口缩放单独更新布局.</summary>
    protected override void OnMount()
    {
        Root!.LayoutCompleted += Resized;
        if (connect)
            model.Start(Root.Host!.Dispatcher!, Invalidate);
    }

    /// <summary>页面卸载时清除控件内的输入并移除监听.</summary>
    protected override void OnUnmount()
    {
        ClearNetworkInputs();
        Root!.LayoutCompleted -= Resized;
    }

    /// <summary>客户区或下拉锚点位置变化时收起浮层, 按新尺寸布局.</summary>
    /// <param name="root">完成布局的宿主根节点.</param>
    private void Resized(UIRoot root)
    {
        if (
            root.Host?.Window.ClientSize != _size
            || _openPathMenu && _pathAnchor.Current?.GetBoundingClientRect().Y != _anchorY
        )
        {
            _openPathMenu = false;
            Invalidate();
        }
    }

    /// <summary>编辑网络时仅绘制表单, 页面或身份变化时清空已展开的密码.</summary>
    /// <returns>当前窗口内容.</returns>
    protected override Node Build()
    {
        _size = Root?.Host?.Window.ClientSize ?? new Size(1100, 780);
        if (
            _revealed is not null
            && (
                _section != 1
                || model.EditingNetwork
                || model.Configuring
                || model.Switching
                || model.Details(model.NetworkId) != _revealed
                || model.Status?.NetworkRevision != _revealRevision
            )
        )
            HideStoredPassword();
        if (model.Editor is { } editor)
            return NetworkForm(editor);
        var width = Math.Max(800, (int)_size.Width);
        var height = Math.Max(600, (int)_size.Height);
        bool compact = width < 960 || height < 700;
        int side = compact ? 150 : 196;
        int pad = compact ? 18 : 30;
        int top = compact ? 72 : 88;
        int bodyWidth = width - side - 2 * pad;
        var status = model.Status;
        var sources = PathSources(status);
        bool recommending = sources.Length > 0 && !_manualPeer;
        var page = new Div
        {
            Class = "page",
            OnKeyDown = e =>
            {
                if (_openPathMenu && e.PhysicalKey is PhysicalKey.Escape or PhysicalKey.Tab)
                    ClosePathMenu();
                else if (
                    !_menu
                    && !_openPathMenu
                    && e.Target is not InputElement
                    && !e.IsComposing
                    && !e.DefaultPrevented
                    && _content.Current?.ScrollController is { } scroll
                )
                {
                    double? y = e.PhysicalKey switch
                    {
                        PhysicalKey.PageDown => scroll.Offset.Y + scroll.ViewportSize.Height,
                        PhysicalKey.PageUp => scroll.Offset.Y - scroll.ViewportSize.Height,
                        PhysicalKey.End => scroll.MaxOffset.Y,
                        PhysicalKey.Home => 0,
                        _ => null,
                    };
                    if (y.HasValue)
                    {
                        scroll.JumpTo(0, y.Value);
                        e.PreventDefault();
                    }
                }
            },
        };
        var rail = new Div { Class = "rail", Style = $"width:{side}px" };
        page.Children.Add(rail);
        rail.Children.Add(
            new Div
            {
                Class = "logo",
                Style = $"height:{top}px",
                Children =
                {
                    new Svg(Logo) { Width = 34, Height = 34 },
                    new TextBlock("Vela") { Class = "brand" },
                },
            }
        );
        for (int i = 0; i < Sections.Length; i++)
        {
            int index = i;
            rail.Children.Add(
                new Button
                {
                    Id = $"nav-{index}",
                    Class = index == _section ? "nav active" : "nav",
                    Children =
                    {
                        new Svg(NavIcons[i * 2 + (index == _section ? 1 : 0)])
                        {
                            Width = 20,
                            Height = 20,
                        },
                        new TextBlock(Sections[index]),
                    },
                    OnClick = _ =>
                    {
                        _example = null;
                        _pinned = null;
                        HideStoredPassword();
                        _section = index;
                        model.SettingsVisible = index == 4;
                        model.CancelServiceConfirmation();
                        _hover = null;
                        model.ConfirmLeave = false;
                        Invalidate();
                    },
                }
            );
        }
        rail.Children.Add(
            new Div
            {
                Class = "health",
                Children =
                {
                    new TextBlock(
                        model.ReadingNetwork ? "●  读取中"
                        : status == null ? "●  未连接"
                        : "●  本机后台已启动"
                    )
                    {
                        Class = status == null ? "offline" : "online",
                    },
                    new TextBlock(
                        status?.Preview is { } snap
                            ? $"快照   {snap.SampledAtUtc.ToLocalTime():HH:mm:ss}"
                            : "等待快照"
                    )
                    {
                        Class = "muted",
                    },
                },
            }
        );
        var header = new Div
        {
            Class = "header",
            Style = $"left:{side + pad}px;width:{bodyWidth}px;height:{top}px",
        };
        page.Children.Add(header);
        header.Children.Add(new TextBlock(Sections[_section]) { Class = "title" });
        if (_example != null)
            header.Children.Add(
                new Button("模拟示例   ×  退出")
                {
                    Class = "badge",
                    Id = "exit-example",
                    OnClick = _ =>
                    {
                        _example = null;
                        _hover = _pinned = null;
                        Invalidate();
                    },
                }
            );
        else if (status?.Preview?.Synthetic == true)
            header.Children.Add(new TextBlock("模拟预览") { Class = "badge" });
        bool busy = model.Configuring || model.Saving || model.Switching;
        var networks = model.Networks;
        if (networks == null)
        {
            _menu = false;
            _pendingNetwork = null;
        }
        var available = model.AddCandidate;
        var empty = model.NoNetworks;
        string picker =
            model.ReadingNetwork ? "正在读取…"
            : status == null ? "后台未连接"
            : networks == null ? "网络状态未知"
            : empty
                ? available.HasValue ? "＋  添加网络"
                    : "暂无网络"
            : status.NetworkConfigured ? $"{model.NetworkLabel(model.NetworkId)}     ▾"
            : "选择网络       ▾";
        header.Children.Add(
            new Button(picker)
            {
                Class = "selector",
                Id = "network-picker",
                Disabled = busy || networks == null || empty && !available.HasValue,
                OnClick = _ => OpenPicker(empty ? available : null),
            }
        );
        var content = new Div
        {
            Class = "content",
            Id = "content",
            Ref = _content,
            Key = $"{model.NetworkId}-{_section}-{_table}",
            Style =
                $"left:{side + pad}px;top:{top}px;width:{bodyWidth}px;height:{height - top - pad}px",
        };
        page.Children.Add(content);
        if (
            _example == null
            && !(_section == 1 && status is { Running: true } && model.Message == "后台已连接")
            && (
                _section != 0
                || status == null
                || model.Message != "后台已连接" && model.Message != "正在连接后台…"
            )
        )
            content.Children.Add(
                new TextBlock(model.Message) { Class = "message", Id = "connection-message" }
            );
        if (_section == 0)
            Overview(content, bodyWidth, height - top - pad, compact);
        else if (_section == 1)
            Network(content, status, recommending, sources.Length > 0);
        else if (_section == 2)
            Policy(content, status);
        else if (_section == 3)
            History(content);
        else
            Settings(content, status);
        if (_menu && networks != null)
        {
            page.Children.Add(new Div { Class = "dismiss", OnClick = _ => ClosePicker() });
            var choices = new Div { Class = "menu", Style = $"top:{top - 12}px;right:{pad}px" };
            page.Children.Add(choices);
            if (_pendingNetwork is int next)
            {
                choices.Children.Add(
                    new TextBlock($"切换到「{model.NetworkLabel(next)}」将清空未提交的草稿。")
                    {
                        Class = "warning",
                    }
                );
                choices.Children.Add(
                    new Button("放弃草稿并切换")
                    {
                        Id = "discard",
                        Class = "option",
                        Disabled = busy || !networks.Any(n => n.Id == next && n.Configured),
                        OnClick = _ => SwitchNetwork(next),
                    }
                );
            }
            else
            {
                foreach (var id in networks.Where(n => n.Configured).Select(n => n.Id))
                    choices.Children.Add(
                        new Button(
                            $"{model.NetworkLabel(id)}    {(id == model.NetworkId ? "✓" : "")}"
                        )
                        {
                            Id = $"network-{id}",
                            Class = id == model.NetworkId ? "option active" : "option",
                            Disabled = busy,
                            OnClick = _ =>
                            {
                                if (id != model.NetworkId && model.HasDraft)
                                {
                                    _pendingNetwork = id;
                                    Invalidate();
                                }
                                else
                                    SwitchNetwork(id);
                            },
                        }
                    );
                if (available is int free)
                    choices.Children.Add(
                        new Button("＋  添加网络")
                        {
                            Class = "option",
                            Id = "add-network",
                            Disabled = busy,
                            OnClick = _ => OpenPicker(free),
                        }
                    );
            }
            if (_pendingNetwork.HasValue)
                choices.Children.Add(
                    new Button("取消")
                    {
                        Id = "cancel",
                        Class = "option",
                        OnClick = _ => ClosePicker(),
                    }
                );
        }
        PathMenu(page, recommending ? sources : []);
        return page;
    }

    /// <summary>空位直接打开录入表单, 已有网络通过列表选择.</summary>
    /// <param name="addTo">要添加的空位, 留空时列出已配置网络.</param>
    private void OpenPicker(int? addTo)
    {
        if (addTo.HasValue)
        {
            OpenNetworkForm(addTo);
            return;
        }
        HideStoredPassword();
        _menu = true;
        _pendingNetwork = null;
        model.ConfirmLeave = false;
        Invalidate();
    }

    /// <summary>关闭菜单, 不提交网络操作.</summary>
    private void ClosePicker()
    {
        _menu = false;
        _pendingNetwork = null;
        Invalidate();
    }

    /// <summary>确认切换后清理交互状态, 保留页面和显示方式.</summary>
    /// <param name="id">目标网络槽位.</param>
    private void SwitchNetwork(int id)
    {
        ClosePicker();
        if (id != model.NetworkId && model.Networks?.Any(n => n.Id == id && n.Configured) == true)
        {
            _example = null;
            _hover = _pinned = null;
            model.SelectNetwork(id);
        }
        Invalidate();
    }

    /// <summary>只在后台确认空列表时提示添加, 不显示空位编号.</summary>
    /// <param name="content">当前页面的内容容器.</param>
    private void EmptyNetworks(Div content)
    {
        var panel = new Div { Class = "empty" };
        content.Children.Add(panel);
        panel.Children.Add(new TextBlock("尚未加入网络") { Class = "section-title" });
        panel.Children.Add(
            new TextBlock(
                model.AddCandidate.HasValue
                    ? "点击右上角「添加网络」，加入后即可配置设备路径并查看选路预览。"
                    : "请先检查本机已有的设备路径和发现设置。"
            )
            {
                Class = "muted",
            }
        );
    }

    /// <summary>网络设备与发现操作仅在管理页显示.</summary>
    /// <param name="content">管理页的内容容器.</param>
    /// <param name="status">当前网络快照.</param>
    /// <param name="recommending">是否显示推荐选择器.</param>
    /// <param name="hasSources">当前是否有可用推荐.</param>
    private void Network(Div content, DaemonStatus? status, bool recommending, bool hasSources)
    {
        if (model.StalePathDraft)
        {
            content.Children.Add(
                new TextBlock("原网络已变化，未提交的路径草稿已隔离。") { Class = "warning" }
            );
            content.Children.Add(
                new Button("放弃原路径草稿")
                {
                    Class = "secondary",
                    Id = "discard-path",
                    OnClick = _ =>
                    {
                        model.DiscardPathDraft();
                        _manualPeer = _routeChanged = false;
                        Invalidate();
                    },
                }
            );
        }
        if (model.NoNetworks)
        {
            EmptyNetworks(content);
            return;
        }
        if (status?.NetworkConfigured != true)
        {
            content.Children.Add(
                new TextBlock(model.Networks == null ? "等待网络状态" : "请选择已配置的网络。")
                {
                    Class = "muted",
                }
            );
            return;
        }
        var network = new Div { Class = "form" };
        network.Children.Add(new TextBlock("网络信息") { Class = "section-title" });
        NetworkInformation(network);
        MachineNameEditor(network);
        network.Children.Add(
            new TextBlock(
                $"更换或退出「{model.NetworkLabel(model.NetworkId)}」将清除设备地址和推荐，并关闭自动发现。"
            )
            {
                Class = "muted",
            }
        );
        var actions = new Div { Class = "management-actions" };
        network.Children.Add(actions);
        actions.Children.Add(
            new Button("更换当前网络")
            {
                Id = "replace-network",
                Class = "primary",
                Disabled =
                    model.Switching || model.Configuring || model.Saving || model.Networks is null,
                OnClick = _ => OpenNetworkForm(null),
            }
        );
        actions.Children.Add(
            new Button(
                model.ConfirmLeave
                    ? $"确认退出「{model.NetworkLabel(model.NetworkId)}」"
                    : "退出网络"
            )
            {
                Id = "leave-network",
                Disabled = status?.NetworkConfigured != true || model.Configuring,
                Class = "secondary",
                OnClick = _ =>
                {
                    HideStoredPassword();
                    if (model.ConfirmLeave)
                        model.LeaveNetwork(Root!.Host!.Dispatcher!, Invalidate);
                    else
                    {
                        model.ConfirmLeave = true;
                        Invalidate();
                    }
                },
            }
        );
        network.Children.Add(
            new TextBlock("自动发现") { Class = "section-title management-title" }
        );
        network.Children.Add(
            new TextBlock(
                $"自动发现{(status!.DiscoveryEnabled ? "已开启" : "已关闭")} · 自动添加推荐设备{(status.AutoAddEnabled ? "已开启" : "已关闭")}"
            )
            {
                Class = "muted",
            }
        );
        network.Children.Add(
            new TextBlock(
                "同网双方开启发现后，会共享自定义名称和地址（含公网地址）。推荐设备只需一端发起，另一端无需操作。自动添加只控制本机是否主动发起，双方仍须双向认证。"
            )
            {
                Class = "muted",
            }
        );
        var discovery = new Div { Class = "management-actions" };
        network.Children.Add(discovery);
        bool busy = model.Switching || model.Configuring || model.Saving || !status.Running;
        discovery.Children.Add(
            new Button(status.DiscoveryEnabled ? "关闭自动发现" : "开启自动发现")
            {
                Id = "toggle-discovery",
                Class = "secondary",
                Disabled = busy,
                OnClick = _ =>
                    model.ToggleDiscovery(status, false, Root!.Host!.Dispatcher!, Invalidate),
            }
        );
        discovery.Children.Add(
            new Button(status.AutoAddEnabled ? "关闭自动添加推荐设备" : "开启自动添加推荐设备")
            {
                Id = "toggle-auto-add",
                Class = "secondary",
                Disabled = busy || !status.DiscoveryEnabled,
                OnClick = _ =>
                    model.ToggleDiscovery(status, true, Root!.Host!.Dispatcher!, Invalidate),
            }
        );
        if (status is { DiscoveryEnabled: true, InvitationError: { Length: > 0 } error })
            network.Children.Add(
                new TextBlock($"直连邀请不可用 · {error.TrimEnd('。', '.')}。已有路径仍可测量。")
                {
                    Class = "offline",
                    Id = "invitation-error",
                }
            );
        if (status?.DiscoveryEnabled == true)
            network.Children.Add(
                new TextBlock(
                    hasSources
                        ? status.AutoAddEnabled
                            ? "本机会主动验证推荐设备。若未连通，请核对地址和端口，也可手动选择来源。"
                            : "收到新推荐，请在设备路径下选择来源。"
                        : "暂无可选的推荐设备。三台设备需在同一网络开启发现，并与中间设备双向连通。首次连接或重连时推荐。"
                )
                {
                    Class = "muted",
                    Id = "discovery-hint",
                }
            );
        network.Children.Add(
            new TextBlock("设备路径") { Class = "section-title management-title" }
        );
        foreach (var path in status?.Paths ?? [])
        {
            var row = new Div { Class = "candidate" };
            var remote = model.DisplayNode(path.Remote);
            var label = DeviceLabels.Path(path.Path);
            row.Children.Add(
                new TextBlock(
                    $"{model.DisplayNode(path.Local)} → {remote} · {label} · {PathState(status!, path)}"
                )
            );
            row.Children.Add(new TextBlock($"{path.Bind} → {path.Peer}") { Class = "muted" });
            row.Children.Add(
                new Button("移除")
                {
                    AriaLabel = $"移除 {remote} 的{label}（{path.Peer}）",
                    Class = "secondary",
                    Disabled = model.Configuring,
                    OnClick = _ =>
                        model.UpdatePaths(
                            (model.Status?.Paths ?? []).Where(p => p != path).ToArray(),
                            Root!.Host!.Dispatcher!,
                            Invalidate
                        ),
                }
            );
            network.Children.Add(row);
            if (status!.VerifiedEndpoints?.TryGetValue(path.Path, out var actual) == true)
                network.Children.Add(
                    new TextBlock($"最近验证的对端地址 {actual}") { Class = "muted" }
                );
            if (path.Advertise is not null)
                network.Children.Add(
                    new TextBlock($"本机固定公网映射 {path.Advertise}") { Class = "muted" }
                );
        }
        if (model.StalePathDraft)
        {
            content.Children.Add(network);
            return;
        }
        var pathActions = new Div { Class = "actions", Key = "path-actions" };
        if (!_advancedPaths && recommending)
            RecommendedPeer(network, pathActions, status!);
        var valid = SimplePeerPath.TryCreate(
            model.SimpleLocal,
            model.SimplePeer,
            status!.Paths ?? [],
            out var simplePath,
            out var simpleError
        );
        if (!_advancedPaths && !recommending)
        {
            if (hasSources)
                network.Children.Add(
                    new Button("改选推荐设备")
                    {
                        Id = "use-recommendations",
                        Class = "secondary",
                        Disabled = model.Configuring,
                        OnClick = _ =>
                        {
                            _manualPeer = false;
                            Invalidate();
                        },
                    }
                );
            network.Children.Add(
                new TextBlock(
                    "输入对方的私网、共享或公网 IPv4，本机地址自动选择。已有固定公网映射请用高级设置。"
                )
                {
                    Class = "muted",
                }
            );
            network.Children.Add(
                PathField("对方 IPv4", "simple-peer", model.SimplePeer, PreviewPeer)
            );

            if (valid)
                network.Children.Add(
                    new TextBlock($"本机 {simplePath!.Bind}  →  对方 {simplePath.Peer}")
                    {
                        Class = "muted",
                        Id = "simple-preview",
                    }
                );
            else if (model.SimplePeer.Length > 0)
                network.Children.Add(
                    new TextBlock(simpleError) { Class = "warning", Id = "simple-error" }
                );
            if (valid && _routeChanged)
                network.Children.Add(
                    new TextBlock("本机地址已变化，请核对新路径后再次确认添加。")
                    {
                        Class = "warning",
                    }
                );
            if (model.SimpleLocal.Length == 0 && SimplePeerPath.IsAllowed(model.SimplePeer))
                pathActions.Children.Add(
                    new Button("重新检查")
                    {
                        Id = "retry-route",
                        Class = "secondary",
                        Disabled = model.Configuring,
                        OnClick = _ => PreviewPeer(model.SimplePeer),
                    }
                );
            pathActions.Children.Add(
                new Button(_routeChanged && valid ? "确认添加" : "添加设备")
                {
                    Id = "add-simple",
                    Class = "primary",
                    Disabled =
                        !valid
                        || model.Configuring
                        || status.Running != true
                        || !status.NetworkConfigured,
                    OnClick = _ => AddSimplePeer(status, simplePath!),
                }
            );
        }
        pathActions.Children.Add(
            new Button(_advancedPaths ? "收起高级设置 / 手动配置" : "高级设置 / 手动配置")
            {
                Id = "toggle-advanced",
                Key = "toggle-advanced",
                Class = "secondary",
                OnClick = _ =>
                {
                    if (
                        !_advancedPaths
                        && !recommending
                        && valid
                        && model.LocalNode.Length
                            + model.RemoteNode.Length
                            + model.Path.Length
                            + model.Bind.Length
                            + model.Peer.Length
                            + model.Advertise.Length
                            == 0
                    )
                    {
                        model.LocalNode = simplePath!.Local;
                        model.RemoteNode = simplePath.Remote;
                        model.Path = simplePath.Path;
                        model.Bind = simplePath.Bind;
                        model.Peer = simplePath.Peer;
                    }
                    _advancedPaths = !_advancedPaths;
                    Invalidate();
                },
            }
        );
        network.Children.Add(pathActions);
        if (model.SuggestionError is { } suggestionError)
            network.Children.Add(
                new TextBlock(suggestionError) { Class = "offline", Id = "suggestion-error" }
            );
        if (!_advancedPaths)
        {
            content.Children.Add(network);
            return;
        }
        network.Children.Add(
            new TextBlock(
                "节点标识和路径名均为 1–32 位，只能使用英文字母、数字、下划线 _ 或短横线 -。"
            )
            {
                Class = "hint",
                Id = "path-name-rules",
            }
        );
        var pathFields = new Div { Class = "fields" };
        var localError = PathNameError(model.LocalNode);
        var remoteError = PathNameError(model.RemoteNode);
        var nameError = PathNameError(model.Path);
        if (
            localError == ""
            && remoteError == ""
            && string.Equals(model.LocalNode, model.RemoteNode, StringComparison.OrdinalIgnoreCase)
        )
            remoteError = "请使用与本端不同的标识";
        pathFields.Children.Add(
            PathField(
                "本端节点标识",
                "local-node",
                model.LocalNode,
                v => model.LocalNode = v,
                localError
            )
        );
        pathFields.Children.Add(
            PathField(
                "对端节点标识",
                "remote-node",
                model.RemoteNode,
                v => model.RemoteNode = v,
                remoteError
            )
        );
        pathFields.Children.Add(
            PathField("路径名", "path-name", model.Path, v => model.Path = v, nameError)
        );
        pathFields.Children.Add(
            PathField("本端地址:端口", "bind-address", model.Bind, v => model.Bind = v)
        );
        pathFields.Children.Add(
            PathField(
                "对端地址:端口",
                "peer-address",
                model.Peer,
                v =>
                {
                    model.Peer = v;
                    Invalidate();
                }
            )
        );
        var isPublic = PeerPath.IsPublicEndpoint(model.Peer);
        var hasMapping = model.Advertise.Length > 0;
        var mappingError =
            hasMapping && !PeerPath.ValidMapping(model.Advertise, model.Peer)
                ? "请核对对端及本机公网映射"
                : "";
        pathFields.Children.Add(
            PathField(
                "本机固定公网映射（可选）",
                "advertise-address",
                model.Advertise,
                v => model.Advertise = v,
                mappingError
            )
        );
        network.Children.Add(pathFields);
        network.Children.Add(
            new TextBlock(
                isPublic || hasMapping
                    ? "本端填实际 IPv4 和端口。已有固定映射时另填本机公网 IPv4:端口。端口 1024–65535。"
                    : "支持私网、共享、公网或回环 IPv4，端口 1024–65535。最多 8 条路径。"
            )
            {
                Class = "muted",
            }
        );
        network.Children.Add(
            new Button("添加设备路径")
            {
                Id = "add-path",
                Class = "secondary",
                Disabled =
                    localError != ""
                    || remoteError != ""
                    || nameError != ""
                    || mappingError != ""
                    || status?.NetworkConfigured != true
                    || model.Configuring
                    || (status.Paths?.Length ?? 0) >= 8,
                OnClick = _ =>
                    model.UpdatePaths(
                        [.. model.Status?.Paths ?? [], model.ManualPath],
                        Root!.Host!.Dispatcher!,
                        Invalidate
                    ),
            }
        );
        content.Children.Add(network);
    }

    /// <summary>用本条路径的实际认证和测量状态区分已保存推荐、等待认证及连通.</summary>
    /// <param name="status">当前网络的状态.</param>
    /// <param name="path">当前路径配置.</param>
    /// <returns>本条路径的测量状态.</returns>
    private static string PathState(DaemonStatus status, PeerPath path)
    {
        if (PathReading.IsWaiting(status, path))
            return "等待本机地址恢复";
        if (status.Preview is not { Synthetic: false, Phase: "live" } preview)
            return "已配置 · 待认证";
        if (PathReading.BackupRtt(status, path.Path) is double rtt)
            return $"TCP 备用 · RTT {rtt:0.#} ms";
        if (
            path.ExpectedId.HasValue
            && status.Paths is { } paths
            && status.Transports is { } transports
            && paths.Length == transports.Length
            && Array.IndexOf(paths, path) is var index and >= 0
            && transports[index] is { Selected: null, TcpState: "unverified", UdpAvailable: false }
        )
            return "已保存 · 待双向认证";
        Candidate? Reading(string from, string to) =>
            preview
                .Directions.FirstOrDefault(d => d.Direction == $"{from}->{to}")
                ?.Candidates.FirstOrDefault(c => c.Path == path.Path);
        var outgoing = Reading(path.Local, path.Remote);
        var incoming = Reading(path.Remote, path.Local);
        return (outgoing, incoming) switch
        {
            ({ State: "ready", Samples: > 0 }, { State: "ready", Samples: > 0 }) => "双向连通",
            ({ State: "ready", Samples: > 0 }, _) => "仅去程就绪",
            (_, { State: "ready", Samples: > 0 }) => "仅回程就绪",
            ({ State: "failed" }, _) or (_, { State: "failed" }) => "未连通",
            _ => "已配置 · 等待双向测量",
        };
    }

    /// <summary>按实际服务状态显示安装或卸载操作. Windows 临时托盘无需开关.</summary>
    /// <param name="content">设置页滚动区域.</param>
    /// <param name="status">当前后台状态.</param>
    private void ServiceSettings(Div content, DaemonStatus? status)
    {
        var control = model.Background;
        var temporary = control?.Service == VelaService.Missing;
        var enabled = control?.Enabled;
        var disabled =
            control?.CanChange != true
            || model.Switching
            || model.ConfirmStop
            || model.ConfirmInstall
            || model.Saving
            || model.Configuring;
        var label = temporary ? "关闭窗口后继续运行" : "系统服务";
        if (temporary)
        {
            var serviceCard = new Div
            {
                Class = "form",
                Children =
                {
                    new Div
                    {
                        Class = "detail-heading",
                        Children =
                        {
                            new TextBlock("系统服务") { Class = "section-title" },
                            new TextBlock("未安装") { Class = "hint end" },
                        },
                    },
                    new TextBlock("安装后开机自动启动，关闭窗口不影响服务。") { Class = "muted" },
                },
            };
            if (OperatingSystem.IsWindows())
                serviceCard.Children.Add(
                    new TextBlock("安装需 Windows 授权，切换时会短暂中断测量，保留所有配置。")
                    {
                        Class = "muted",
                    }
                );
            content.Children.Add(serviceCard);
            var locked =
                model.Switching || model.Saving || model.Configuring || model.EditingNetwork;
            if (model.Maintenance)
                serviceCard.Children.Add(
                    new TextBlock("请在普通窗口中安装服务。") { Class = "muted" }
                );
            else if (model.ConfirmInstall)
            {
                serviceCard.Children.Add(
                    new TextBlock("需要当前账号启用 Linger，安装不会更改该设置。")
                    {
                        Class = "muted",
                    }
                );
                if (control!.Pid is not null)
                    serviceCard.Children.Add(
                        new TextBlock("安装时会切换当前临时后台，短暂中断测量，保留所有配置。")
                        {
                            Class = "muted",
                        }
                    );
                serviceCard.Children.Add(
                    new Div
                    {
                        Class = "actions",
                        Children =
                        {
                            new Button("确认安装服务")
                            {
                                Id = "confirm-install",
                                Class = "primary",
                                Disabled = locked,
                                OnClick = _ =>
                                    model.InstallService(
                                        control!,
                                        true,
                                        Root!.Host!.Dispatcher!,
                                        Invalidate
                                    ),
                            },
                            new Button("取消")
                            {
                                Id = "cancel-install",
                                Class = "secondary",
                                OnClick = _ =>
                                {
                                    model.CancelServiceConfirmation();
                                    model.SwitchError = "";
                                    Invalidate();
                                },
                            },
                        },
                    }
                );
            }
            else
            {
                serviceCard.Children.Add(
                    new Button(model.Switching ? "处理中…" : "安装服务")
                    {
                        Id = "install-service",
                        Class = "primary",
                        Disabled = locked || !control!.CanInstall,
                        OnClick = _ =>
                            model.InstallService(
                                control!,
                                false,
                                Root!.Host!.Dispatcher!,
                                Invalidate
                            ),
                    }
                );
                if (!control!.CanInstall)
                    serviceCard.Children.Add(
                        new TextBlock("请先在所属窗口或手动进程中退出后台，再安装服务。")
                        {
                            Class = "muted",
                        }
                    );
            }
            if (model.SwitchError.Length > 0)
                serviceCard.Children.Add(new TextBlock(model.SwitchError) { Class = "offline" });
            if (OperatingSystem.IsWindows())
            {
                var trayHint = status?.Mode switch
                {
                    "resident-linked" or "resident" =>
                        "关窗后继续测量。右键托盘图标选择退出，将关闭所有配套窗口并停止测量。",
                    "desktop" when control?.CanChange == true => "当前临时后台由本窗口管理。",
                    null => "当前没有临时后台。",
                    _ => "正在借用已有后台，关闭本窗口不会停止测量。",
                };
                serviceCard.Children.Add(new TextBlock(trayHint) { Class = "muted" });
                return;
            }
        }
        var card = new Div { Class = "form" };
        content.Children.Add(card);
        card.Children.Add(
            new Div
            {
                Class = "detail-heading",
                Children =
                {
                    new TextBlock(label) { Class = "section-title" },
                    new TextBlock("全部网络") { Class = "hint" },
                    new TextBlock(
                        model.Switching ? "切换中…"
                        : control?.Service == VelaService.Stopped ? "已安装 · 已停止"
                        : control?.Service == VelaService.Running ? "已安装 · 运行中"
                        : enabled switch
                        {
                            true => "已开启",
                            false => "已关闭",
                            _ => "未确认",
                        }
                    )
                    {
                        Class = enabled == true ? "accent end" : "hint end",
                    },
                    new Button
                    {
                        Id = temporary ? "resident-switch" : "background-switch",
                        AriaLabel = temporary ? label : "卸载系统服务",
                        Class =
                            "background-switch"
                            + (enabled == true ? " on" : "")
                            + (disabled ? " locked" : ""),
                        Disabled = disabled,
                        Children = { new Div { Class = "knob" } },
                        OnClick = _ =>
                            model.ToggleBackground(
                                control,
                                false,
                                Root!.Host!.Dispatcher!,
                                Invalidate
                            ),
                    },
                },
            }
        );
        var hint = control switch
        {
            null => "正在核对后台与服务状态，暂不可操作。",
            { Service: VelaService.Unknown } => "无法确认服务状态，请检查当前账号权限。",
            { IsService: true, CanChange: false } =>
                "服务状态与本机连接尚未确认，请检查服务及运行账号。",
            { IsService: true } =>
                "服务默认随系统启动。关闭窗口不影响服务，关闭开关并确认会卸载服务。",
            { CanChange: false } when status is null => "未连接到可管理的后台，请重新打开窗口。",
            { CanChange: false } =>
                "正在借用其他窗口、目录或手动启动的后台，此窗口无法更改其运行方式。",
            _ => "仅限当前账号，不随系统启动。关闭开关后，退出本窗口会停止全部网络的测量。",
        };
        card.Children.Add(new TextBlock(hint) { Class = "muted" });
        if (!temporary && model.SwitchError.Length > 0)
            card.Children.Add(new TextBlock(model.SwitchError) { Class = "offline" });
        if (model.ServiceNotice.Length > 0)
            card.Children.Add(new TextBlock(model.ServiceNotice) { Class = "accent" });
        if (
            model.FilteredAdministrator
            && control?.Service is VelaService.Running or VelaService.Stopped
        )
            card.Children.Add(
                new Button("以管理员身份维护")
                {
                    Id = "maintain-service",
                    Class = "primary",
                    Disabled = model.Switching || model.Saving || model.Configuring,
                    OnClick = _ => model.MaintainService(Root!.Host!.Dispatcher!, Invalidate),
                }
            );
        if (model.ConfirmStop)
        {
            card.Children.Add(
                new TextBlock(
                    "卸载服务会中断全部网络的测量。配置将保留，普通窗口将自动恢复临时后台。"
                )
                {
                    Class = "offline",
                }
            );
            card.Children.Add(
                new Div
                {
                    Class = "actions",
                    Children =
                    {
                        new Button("确认卸载服务")
                        {
                            Id = "confirm-stop",
                            Class = "badge",
                            OnClick = _ =>
                                model.ToggleBackground(
                                    control,
                                    true,
                                    Root!.Host!.Dispatcher!,
                                    Invalidate
                                ),
                        },
                        new Button("取消")
                        {
                            Id = "cancel-stop",
                            Class = "secondary",
                            OnClick = _ =>
                            {
                                model.CancelServiceConfirmation();
                                Invalidate();
                            },
                        },
                    },
                }
            );
        }
    }

    /// <summary>独立显示服务安装状态与临时驻留, 并提供窗口显示和安全边界说明.</summary>
    /// <param name="content">设置页滚动区域.</param>
    /// <param name="status">当前后台状态.</param>
    private void Settings(Div content, DaemonStatus? status)
    {
        var control = model.Background;
        ServiceSettings(content, status);
        var preferences = new Div
        {
            Class = "form",
            Children =
            {
                new TextBlock("图形显示 · 仅当前窗口") { Class = "section-title" },
                new Button("查看示例拓扑")
                {
                    Id = "example",
                    Class = "primary",
                    OnClick = _ =>
                    {
                        _example = Topology.Example();
                        model.SettingsVisible = false;
                        model.CancelServiceConfirmation();
                        _hover = _pinned = null;
                        _table = false;
                        _section = 0;
                        Invalidate();
                    },
                },
                new Button(_showLabels ? "隐藏延迟标签" : "显示延迟标签")
                {
                    Id = "labels",
                    Class = "secondary",
                    OnClick = _ =>
                    {
                        _showLabels = !_showLabels;
                        Invalidate();
                    },
                },
            },
        };
        content.Children.Add(preferences);
        content.Children.Add(new TextBlock("后台与权限") { Class = "section-title" });
        content.Children.Add(
            new TextBlock(
                "管理接口限本机当前账号, 同账号程序共享信任范围。选路建议不修改系统路由。"
            )
            {
                Class = "muted",
            }
        );
        var mode = status?.Mode switch
        {
            "desktop" => "窗口联动临时后台",
            "resident-linked" or "resident" => "当前账号后台驻留",
            "manual" => "手动后台",
            "windows" => "Windows 服务",
            "systemd" => "systemd 用户服务",
            _ => "未知",
        };
        content.Children.Add(
            new TextBlock(
                status is null
                    ? control
                        is { Service: VelaService.Missing, Enabled: false }
                            or { Service: VelaService.Stopped }
                        ? "后台未运行"
                        : "后台不可用 · 等待重新连接"
                    : $"运行模式: {mode}    进程: {status.Pid}    快照: {status.Preview?.SampledAtUtc.ToLocalTime().ToString("HH:mm:ss") ?? "等待中"}"
            )
            {
                Class = "muted",
            }
        );
    }

    /// <summary>查看当前槽位的会话记录.</summary>
    private void History(Div content)
    {
        var history = new Div { Class = "form" };
        history.Children.Add(
            new TextBlock("变化记录 · 仅当前窗口会话") { Class = "section-title" }
        );
        if (model.Events.Count == 0)
            history.Children.Add(new TextBlock("暂无变化") { Class = "muted" });
        foreach (var entry in model.Events)
            history.Children.Add(new TextBlock(entry) { Class = "muted" });
        content.Children.Add(history);
    }

    /// <summary>编辑共用策略, 保留原有冲突校验.</summary>
    private void Policy(Div content, DaemonStatus? status)
    {
        var form = new Div { Class = "form" };
        content.Children.Add(form);
        form.Children.Add(new TextBlock("策略参数") { Class = "section-title" });
        form.Children.Add(
            new TextBlock("策略由全部网络共享。自动刷新保留草稿, 切换网络会清空未提交修改。")
            {
                Class = "muted",
            }
        );
        if (model.Draft.Conflict)
            form.Children.Add(
                new TextBlock("后台策略已变化, 请先恢复当前策略后重新编辑。")
                {
                    Class = "simulation",
                    Id = "conflict",
                }
            );
        var fields = new Div { Class = "fields" };
        form.Children.Add(fields);
        var draft = model.Draft;
        fields.Children.Add(
            Field("最少样本 (1–100)", "samples", draft.MinSamples, s => draft.MinSamples = s)
        );
        fields.Children.Add(
            Field("有效期 / 秒 (1–3600)", "age", draft.MaxAgeSeconds, s => draft.MaxAgeSeconds = s)
        );
        fields.Children.Add(
            Field("切换分差 (0–1000)", "margin", draft.SwitchMargin, s => draft.SwitchMargin = s)
        );
        fields.Children.Add(
            Field(
                "连续确认 (1–10)",
                "confirmations",
                draft.Confirmations,
                s => draft.Confirmations = s
            )
        );
        fields.Children.Add(
            Field(
                "窗口间隔 / 毫秒 (200–60000)",
                "interval",
                draft.IntervalMs,
                s => draft.IntervalMs = s
            )
        );
        var actions = new Div { Class = "actions" };
        form.Children.Add(actions);
        actions.Children.Add(
            new Button(model.Saving ? "提交中…" : "提交策略")
            {
                Id = "save",
                Class = "primary",
                Disabled =
                    status?.Policy is null || model.Saving || !draft.Initialized || draft.Conflict,
                OnClick = _ => model.Save(Root!.Host!.Dispatcher!, Invalidate),
            }
        );
        actions.Children.Add(
            new Button("恢复当前策略")
            {
                Id = "reset",
                Class = "secondary",
                Disabled = status?.Policy is null || model.Saving,
                OnClick = _ =>
                {
                    if (model.Status?.Policy is { } policy)
                    {
                        draft.Load(policy);
                        Invalidate();
                    }
                },
            }
        );
        actions.Children.Add(new TextBlock(draft.Dirty ? "有未提交修改" : "") { Class = "muted" });
    }

    /// <summary>生成草稿字段; 输入时更新内存草稿.</summary>
    private Div Field(string label, string id, string value, Action<string> set) =>
        new()
        {
            Class = "field",
            Children =
            {
                new TextBlock(label) { Class = "label" },
                new Input
                {
                    Id = id,
                    AriaLabel = label,
                    Value = value,
                    Disabled = model.Saving || !model.Draft.Initialized,
                    Class = "input",
                    OnInput = e =>
                    {
                        set(e.Value);
                        model.Draft.Dirty = true;
                    },
                },
            },
        };

    private Guid? _pathRevision;
    private readonly HashSet<string> _editedPathNames = [];

    /// <summary>复用后台实际名称规则, 按失败原因提供不包含输入原文的提示.</summary>
    /// <param name="value">节点标识或路径名.</param>
    /// <returns>可直接用于输入框下方的提示, 合法时为空串.</returns>
    private static string PathNameError(string value)
    {
        if (value.Length == 0)
            return "必填，请输入 1–32 位";
        try
        {
            PeerPath.ValidateName(value);
            return "";
        }
        catch (InvalidDataException)
        {
            return value.Length > 32 ? "长度不能超过 32 位" : "仅限英文字母、数字、_ 和 -";
        }
    }

    /// <summary>编辑路径字段. 名称和公网映射在输入法提交后校验.</summary>
    /// <param name="label">字段标签.</param>
    /// <param name="id">控件标识.</param>
    /// <param name="value">草稿值.</param>
    /// <param name="set">更新草稿.</param>
    /// <param name="error">需要实时反馈的校验结果, 其他字段不传.</param>
    /// <returns>独立输入及就近提示.</returns>
    private Div PathField(
        string label,
        string id,
        string value,
        Action<string> set,
        string? error = null
    )
    {
        var showError =
            !string.IsNullOrEmpty(error) && (value.Length > 0 || _editedPathNames.Contains(id));
        var automatic =
            id is "local-node" or "remote-node" or "path-name"
            && value.Length > 0
            && !_editedPathNames.Contains(id)
            && DeviceLabels.Friendly(value) is null;
        var field = new Div
        {
            Class = "field",
            Children =
            {
                new TextBlock(label) { Class = "label" },
                new Input
                {
                    Id = id,
                    AriaLabel = label,
                    Value = automatic ? "" : value,
                    Placeholder = automatic ? "自动生成，可自定义" : "",
                    Disabled = model.Configuring,
                    Class = showError ? "input invalid" : "input",
                    OnInput = e =>
                    {
                        if (e.Target is InputElement { IsComposing: true })
                            return;
                        set(e.Value);
                        if (error is not null)
                        {
                            _editedPathNames.Add(id);
                            Invalidate();
                        }
                    },
                },
            },
        };
        if (showError)
            field.Children.Add(
                new TextBlock(error!)
                {
                    Id = id + "-error",
                    Class = "field-error",
                    Role = Role.Status,
                }
            );
        return field;
    }
}
