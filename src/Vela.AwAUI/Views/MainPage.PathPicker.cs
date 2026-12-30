using AwAUI.UI;
using Vela.AwAUI.Models;
using Vela.Core;

namespace Vela.AwAUI.Views;

/// <summary>按当前网络选择已认证邻居推荐的来源, 或手动配置一对端点.</summary>
internal sealed partial class MainPage
{
    private readonly Ref<Element> _pathAnchor = new();
    private bool _openPathMenu;
    private bool _routeChanged;
    private float _anchorY;
    private bool _manualPeer;
    private PeerSuggestion? _selectedSuggestion;
    private string _suggestedMapping = "";

    /// <summary>只在用户更新输入、重试或提交前查询路由. 刷新与重绘不创建套接字.</summary>
    /// <param name="remote">对方输入的数字地址.</param>
    private void PreviewPeer(string remote)
    {
        _routeChanged = false;
        _manualPeer = true;
        model.SimplePeer = remote;
        model.SimpleLocal = SimplePeerPath.ResolveSource(remote, sourceAddress);
        Invalidate();
    }

    /// <summary>提交前复核本机地址, 变化时先刷新预览, 不将旧端点提交给后台.</summary>
    /// <param name="status">生成预览的网络快照.</param>
    /// <param name="path">用户当前看到的完整路径.</param>
    private void AddSimplePeer(DaemonStatus status, PeerPath path)
    {
        if (
            !ReferenceEquals(model.Status, status)
            || status.NetworkId != model.NetworkId
            || model.Configuring
            || model.StalePathDraft
        )
            return;
        var peer = PeerPath.Parse(path.Peer);
        if (peer.Address.ToString() != model.SimplePeer)
            return;
        var local = SimplePeerPath.ResolveSource(model.SimplePeer, sourceAddress, peer.Port);
        if (local != model.SimpleLocal)
        {
            model.SimpleLocal = local;
            _routeChanged = true;
            Invalidate();
            return;
        }
        _routeChanged = false;
        model.UpdatePaths(
            [.. status.Paths ?? [], path],
            Root!.Host!.Dispatcher!,
            Invalidate,
            clearSimple: true
        );
    }

    /// <summary>身份变化时关闭旧菜单. 推荐必须完整匹配来源、两端端点与编号, 不能把地址拷入手动路径.</summary>
    /// <param name="status">当前网络最新快照.</param>
    /// <returns>可供选择的真实来源, 同设备的不同推荐可分别确认.</returns>
    private PeerSuggestion[] PathSources(DaemonStatus? status)
    {
        if (_pathNetworkId != model.NetworkId || _pathRevision != status?.NetworkRevision)
        {
            if (_pathNetworkId != model.NetworkId)
                _advancedPaths = false;
            _pathNetworkId = model.NetworkId;
            _pathRevision = status?.NetworkRevision;
            _editedPathNames.Clear();
            _selectedSuggestion = null;
            _openPathMenu = false;
            _manualPeer = model.SimplePeer.Length > 0;
            _routeChanged = false;
        }
        if (_section != 1 || _advancedPaths || model.StalePathDraft || model.Configuring || _menu)
            _openPathMenu = false;
        if (_section != 1)
        {
            _selectedSuggestion = null;
            return [];
        }
        PeerSuggestion[] sources =
            status is { Running: true, NetworkConfigured: true, DiscoveryEnabled: true }
            && status.NetworkId == model.NetworkId
                ? (status.Suggestions ?? [])
                    .SelectMany(s => new[] { s }.Concat(s.Alternatives ?? []))
                    .DistinctBy(s => s.Id)
                    .Select(s => s with { Alternatives = null })
                    .ToArray()
                : [];
        if (_selectedSuggestion is { } selected)
        {
            _selectedSuggestion = sources.FirstOrDefault(item =>
                item.Id == selected.Id
                && item == (selected with { SourceReading = item.SourceReading })
            );
            if (_selectedSuggestion is null && status?.DiscoveryEnabled == true)
                model.SuggestionError = "所选推荐来源已变化或过期，请核对设备路径后重新选择。";
        }
        return sources;
    }

    /// <summary>选项和收起状态将 IPv4 单独排版, 长名称只占剩余空间.</summary>
    /// <param name="name">推荐来源或提示文字.</param>
    /// <param name="address">完整 IPv4.</param>
    /// <param name="id">命中测试标识.</param>
    /// <param name="select">选中回调, 为空时构造展开按钮.</param>
    /// <param name="selected">是否为当前选项.</param>
    /// <returns>选择按钮.</returns>
    private Button PathOption(
        string name,
        string address,
        string id,
        Action? select = null,
        bool selected = false
    )
    {
        var button = new Button
        {
            Id = id,
            Class =
                select is null ? "path-selector"
                : selected ? "path-option active"
                : "path-option",
            Disabled = model.Configuring,
            AriaLabel = $"{name} {address}",
            Children =
            {
                new TextBlock(name) { Class = "path-label" },
                new TextBlock(address) { Class = "path-ip" },
                new TextBlock(
                    select is null ? "▾"
                    : selected ? "✓"
                    : ""
                )
                {
                    Class = "accent",
                },
            },
            OnClick = _ =>
            {
                _openPathMenu = select is null;
                select?.Invoke();
                Invalidate();
            },
        };
        if (select is null)
            button.Ref = _pathAnchor;
        return button;
    }

    /// <summary>在根页面根据触发器的视口坐标定位, 保持表单滚动范围不变. 下方不足时向上展开.</summary>
    /// <param name="page">不受内容滚动裁剪的根容器.</param>
    /// <param name="sources">当前推荐来源, 手动配置时传空数组.</param>
    private void PathMenu(Div page, PeerSuggestion[] sources)
    {
        if (!_openPathMenu)
            return;
        if (sources.Length == 0 || _pathAnchor.Current is not { } anchor)
        {
            _openPathMenu = false;
            return;
        }
        var rect = anchor.GetBoundingClientRect();
        _anchorY = rect.Y;
        // 最小窗口也为长来源名称预留空间, 高度与 42px 选项、两侧 6px 内边距和边框一致.
        int width = Math.Min(Math.Max((int)rect.Width, 550), (int)(_size.Width - rect.X) - 12);
        int height = Math.Min(sources.Length, 6) * 42 + 14;
        int below = (int)(rect.Y + rect.Height) + 4;
        int top = below + height <= _size.Height - 8 ? below : (int)rect.Y - height - 4;
        page.Children.Add(new Div { Class = "dismiss", OnClick = _ => ClosePathMenu() });
        var menu = new Div
        {
            Id = "path-menu",
            Class = "menu path-menu",
            Style =
                $"left:{(int)rect.X}px;top:{Math.Max(8, top)}px;width:{width}px;height:{height}px",
        };
        page.Children.Add(menu);
        foreach (var source in sources)
            menu.Children.Add(
                PathOption(
                    model.SuggestionLabel(source),
                    DeviceLabels.Address(source.Peer),
                    "suggestion-" + source.Id,
                    () =>
                    {
                        _selectedSuggestion = source;
                        model.SuggestionError = null;
                        _suggestedMapping = source.Advertise ?? "";
                    },
                    source == _selectedSuggestion
                )
            );
    }

    /// <summary>取消菜单不修改草稿.</summary>
    private void ClosePathMenu()
    {
        _openPathMenu = false;
        Invalidate();
    }

    /// <summary>推荐确认锁定目标和本机绑定, 映射仅对本次选择有效, 不复用手动路径草稿.</summary>
    /// <param name="network">当前网络表单.</param>
    /// <param name="actions">确认与忽略按钮所在行.</param>
    /// <param name="target">本次操作对应的网络快照.</param>
    private void RecommendedPeer(Div network, Div actions, DaemonStatus target)
    {
        var selected = _selectedSuggestion;
        network.Children.Add(
            new TextBlock("对方设备 · 选择推荐来源") { Class = "label path-caption" }
        );
        network.Children.Add(
            new Div
            {
                Class = "machine-row",
                Children =
                {
                    PathOption(
                        selected is null ? "选择推荐设备" : model.SuggestionLabel(selected),
                        selected is null ? "" : DeviceLabels.Address(selected.Peer),
                        "choose-peer"
                    ),
                    new Button("手动输入")
                    {
                        Id = "manual-peer",
                        Class = "secondary",
                        Disabled = model.Configuring,
                        OnClick = _ =>
                        {
                            _manualPeer = true;
                            _selectedSuggestion = null;
                            Invalidate();
                        },
                    },
                },
            }
        );
        if (selected is null)
            return;
        network.Children.Add(
            new TextBlock(
                $"设备 GUID: {(selected.Id.Length >= 32 ? selected.Id[..32] : selected.Id)}\n来源 {selected.Endpoint} · 本端 {selected.Bind} → 对端 {selected.Peer}"
            )
            {
                Class = "muted",
            }
        );
        var mappingError = "";
        if (selected.Advertise is not null || PeerPath.IsPublicEndpoint(selected.Peer))
        {
            if (
                (_suggestedMapping.Length > 0 || selected.Advertise is not null)
                && !PeerPath.ValidMapping(_suggestedMapping, selected.Peer)
            )
            {
                mappingError = "请核对本机固定公网映射";
            }
            network.Children.Add(
                PathField(
                    "本机固定公网映射",
                    "suggested-mapping",
                    _suggestedMapping,
                    v => _suggestedMapping = v,
                    mappingError
                )
            );
            network.Children.Add(
                new TextBlock("公网地址和端口须与对方看到的一致，原映射不保证覆盖新端口。")
                {
                    Class = "muted",
                }
            );
        }
        // 提交后不保留已确认状态, 再试必须重新选择.
        void Decide(bool accept)
        {
            var mapping = _suggestedMapping;
            _selectedSuggestion = null;
            model.DecideSuggestion(
                target,
                selected.Id,
                accept,
                Root!.Host!.Dispatcher!,
                Invalidate,
                mapping.Length == 0 || mapping == selected.Advertise ? null : mapping
            );
        }
        actions.Children.Add(
            new Button("确认添加此来源")
            {
                Id = "confirm-source",
                Class = "primary",
                Disabled = model.Configuring || mappingError.Length > 0,
                OnClick = _ => Decide(true),
            }
        );
        actions.Children.Add(
            new Button("忽略")
            {
                Id = "ignore-source",
                Class = "secondary",
                Disabled = model.Configuring,
                OnClick = _ => Decide(false),
            }
        );
    }
}
