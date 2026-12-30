using AwAUI;
using AwAUI.Headless;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.UI;
using Vela.AwAUI.Models;
using Vela.AwAUI.ViewModels;
using Vela.Core;
using Xunit;

namespace Vela.AwAUI.Tests;

/// <summary>在无头宿主上验证路径下拉菜单的命中和视口边界.</summary>
public sealed partial class DesktopTests
{
    /// <summary>展开推荐来源不挤动表单, 可滚动到末项, 选择后收起.</summary>
    /// <param name="width">客户区宽度.</param>
    /// <param name="height">客户区高度.</param>
    /// <param name="scale">渲染倍率.</param>
    /// <returns>离屏窗口及模型已释放.</returns>
    [Theory]
    [InlineData(800, 600, 1)]
    [InlineData(800, 600, 2)]
    [InlineData(1100, 780, 1.5)]
    public async Task PeerPickerOverlaysWithoutMovingForm(int width, int height, double scale)
    {
        await using var model = new MainViewModel(defaultMachineName: "模拟设备");
        var candidates = Enumerable
            .Range(1, 10)
            .Select(i => new PeerSuggestion(
                $"{i:x32}{i:x16}",
                $"路径 {i}",
                $"10.20.0.{i}:22000",
                "10.30.0.1:22000",
                $"192.168.100.{i}:22000"
            ))
            .ToArray();
        model.ApplyStatus(
            EmptyStatus() with
            {
                NetworkConfigured = true,
                DiscoveryEnabled = true,
                Suggestions = candidates,
                Networks = Summary(1),
            },
            0
        );
        WithForm(
            model,
            (ui, host, _) =>
            {
                ui.Click("nav-1");
                Assert.Contains("收到新推荐", ui.Find("discovery-hint").TextContent);
                var scroll = ui.Find("choose-peer").GetScrollContainer()!;
                Assert.Equal(0, scroll.MaxOffset.X);
                scroll.JumpTo(0, scroll.MaxOffset.Y);
                host.RunFrame();
                var peer = ui.Find("toggle-advanced").GetBoundingClientRect();
                var extent = scroll.MaxOffset.Y;
                ui.Click("choose-peer");
                Assert.Equal(extent, scroll.MaxOffset.Y);
                Assert.Equal(peer, ui.Find("toggle-advanced").GetBoundingClientRect());
                var trigger = ui.Find("choose-peer").GetBoundingClientRect();
                var popup = ui.Find("path-menu").GetBoundingClientRect();
                Assert.InRange(popup.X, trigger.X - 1, trigger.X + 1);
                Assert.True(
                    popup.X + popup.Width <= width && popup.Y + popup.Height <= height,
                    popup.ToString()
                );
                Assert.True(
                    popup.Y >= 0
                        && (
                            popup.Y + popup.Height <= trigger.Y
                            || popup.Y >= trigger.Y + trigger.Height
                        ),
                    popup.ToString()
                );
                Capture(host, $"peer-dropdown-{width}-{scale}");
                ui.Click("nav-0");
                Assert.DoesNotContain("通过 路径", ui.Content);
                ui.Click("choose-peer");
                var lastId = "suggestion-" + candidates[^1].Id;
                var inner = ui.Find(lastId).GetScrollContainer()!;
                Assert.NotSame(scroll, inner);
                Assert.True(inner.MaxOffset.Y > 0);
                Assert.Equal(0, inner.MaxOffset.X);
                Assert.Equal(
                    global::AwAUI.Css.Values.CssScrollbarWidth.None,
                    ui.Find("path-menu").ComputedStyle!.ScrollbarWidth
                );
                inner.JumpTo(0, inner.MaxOffset.Y);
                host.RunFrame();
                ui.Click(lastId);
                Assert.Contains("192.168.100.10", ui.Find("choose-peer").TextContent);
                Assert.Contains("确认添加此来源", ui.Content);
                Assert.DoesNotContain("通过 路径 1 推荐", ui.Content);
                ui.Click("choose-peer");
                Assert.Contains("✓", ui.Find(lastId).TextContent);
                ((HeadlessWindow)host.Window).TypeKey(PhysicalKey.Escape, KeyModifiers.None);
                host.RunFrame();
                Assert.DoesNotContain("通过 路径 1 推荐", ui.Content);
            },
            width,
            height,
            scale: scale,
            classic: true
        );
    }

    /// <summary>可选保存离屏模拟画面, 仅启用指定的输出目录.</summary>
    /// <param name="host">无头宿主.</param>
    /// <param name="name">用例名称.</param>
    private static void Capture(UIHost host, string name)
    {
        if (
            Environment.GetEnvironmentVariable("VELA_PICKER_RENDER_OUTPUT") is
            { Length: > 0 } directory
        )
        {
            using var frame = host.CaptureSnapshot(null)!;
            PngCodec.Save(frame, Path.Combine(directory, $"{name}.png"));
        }
    }

    /// <summary>无可用路由时禁止提交, 修复后可重试, 提交前源地址变化要求用户再次确认.</summary>
    [Fact]
    public async Task RouteIsResolvedOnDemandAndRecheckedBeforeSubmit()
    {
        await using var model = new MainViewModel(defaultMachineName: "模拟设备");
        model.ApplyStatus(
            EmptyStatus() with
            {
                NetworkConfigured = true,
                Networks = Summary(1),
            },
            0
        );
        var attempts = new Queue<string?>([null, "10.20.0.1", "10.20.0.3", null]);
        WithForm(
            model,
            (ui, host, _) =>
            {
                ui.Click("nav-1");
                var scroll = ui.Find("simple-peer").GetScrollContainer()!;
                scroll.JumpTo(0, scroll.MaxOffset.Y);
                host.RunFrame();
                ui.Click("simple-peer");
                var window = (HeadlessWindow)host.Window;
                window.SendText("10.20.");
                host.RunFrame();
                Assert.Equal(4, attempts.Count);
                window.SendText("0.2");
                host.RunFrame();
                Assert.Equal(3, attempts.Count);
                Assert.True(ui.Find("add-simple").IsDisabled);
                Assert.Contains("高级设置", ui.Find("simple-error").TextContent);
                scroll.JumpTo(0, scroll.MaxOffset.Y);
                host.RunFrame();
                ui.Click("retry-route");
                Assert.Contains("10.20.0.1:", ui.Find("simple-preview").TextContent);
                ui.Click("nav-1");
                Assert.Equal(2, attempts.Count);
                scroll.JumpTo(0, scroll.MaxOffset.Y);
                host.RunFrame();
                ui.Click("add-simple");
                Assert.False(model.Configuring);
                Assert.Contains("10.20.0.3:", ui.Find("simple-preview").TextContent);
                Assert.Contains("再次确认", ui.Content);
                scroll.JumpTo(0, scroll.MaxOffset.Y);
                host.RunFrame();
                ui.Click("add-simple");
                Assert.Empty(attempts);
                Assert.True(ui.Find("add-simple").IsDisabled);
                Assert.False(model.Configuring);
            },
            route: target =>
            {
                Assert.Equal("10.20.0.2", target.Address.ToString());
                if (attempts.Count <= 2)
                    Assert.Equal(
                        System
                            .Net.IPEndPoint.Parse(
                                SimplePeerPath.Create(model.SimpleLocal, model.SimplePeer, []).Peer
                            )
                            .Port,
                        target.Port
                    );
                return attempts.Dequeue();
            }
        );
    }

    /// <summary>按对端求源, 允许公网地址. 空值、特殊地址、同址和错误都不能生成路径.</summary>
    [Fact]
    public void SelectsSourceForDestinationAndRejectsUntrustedAddresses()
    {
        var routes = new Dictionary<string, string>
        {
            ["10.0.1.2"] = "10.0.1.1",
            ["10.0.2.2"] = "10.0.2.1",
            ["8.8.8.8"] = "1.1.1.1",
            ["9.9.9.9"] = "10.0.2.1",
        };
        foreach (var entry in routes.Reverse())
            Assert.Equal(
                entry.Value,
                SimplePeerPath.ResolveSource(entry.Key, ip => routes[ip.Address.ToString()])
            );
        foreach (
            var invalid in new[] { "10.0.1.2", "169.254.1.1", "127.0.0.1", "0.0.0.0", "::1", null }
        )
            Assert.Empty(SimplePeerPath.ResolveSource("10.0.1.2", _ => invalid));
        Assert.Empty(
            SimplePeerPath.ResolveSource(
                "10.0.1.2",
                _ => throw new System.Net.Sockets.SocketException()
            )
        );
        foreach (var invalid in new[] { "localhost", "203.0.113.1", "10.1", "127.0.0.1" })
            Assert.Empty(
                SimplePeerPath.ResolveSource(invalid, _ => throw new InvalidOperationException())
            );
    }

    /// <summary>离屏验证公网预览、手动映射校验、推荐的独立映射及换网清理, 不发起后台请求.</summary>
    /// <returns>窗口模型已释放.</returns>
    [Fact]
    public async Task PublicMappingDraftIsIsolatedFromSuggestions()
    {
        await using var model = new MainViewModel(defaultMachineName: "模拟设备");
        var suggestion = new PeerSuggestion(
            Guid.NewGuid().ToString("N") + "0011223344556677",
            "primary",
            "8.8.8.8:41110",
            "10.20.0.1:21111",
            "8.8.8.8:21112"
        )
        {
            Advertise = "1.1.1.1:21111",
        };
        model.ApplyStatus(
            EmptyStatus() with
            {
                NetworkConfigured = true,
                Networks = Summary(1),
                DiscoveryEnabled = true,
                Suggestions = [suggestion],
            },
            0
        );
        WithForm(
            model,
            (ui, host, _) =>
            {
                ui.Click("nav-1");
                var scroll = ui.Find("choose-peer").GetScrollContainer()!;
                var window = (HeadlessWindow)host.Window;
                void Bottom()
                {
                    scroll.JumpTo(0, scroll.MaxOffset.Y);
                    host.RunFrame();
                }
                void Type(string id, string value)
                {
                    ui.Click(id);
                    Assert.IsType<InputElement>(ui.Find(id)).SelectAll();
                    window.SendText(value);
                    host.RunFrame();
                }
                Bottom();
                ui.Click("choose-peer");
                ui.Click("suggestion-" + suggestion.Id);
                Bottom();
                Assert.Equal(
                    suggestion.Advertise,
                    Assert.IsType<InputElement>(ui.Find("suggested-mapping")).Value
                );
                Assert.Contains("原映射不保证", ui.Content);
                Type("suggested-mapping", "10.0.0.1:21111");
                Assert.True(ui.Find("confirm-source").IsDisabled);
                Type("suggested-mapping", "1.1.1.1:21111");
                Assert.False(ui.Find("confirm-source").IsDisabled);
                ui.Click("manual-peer");
                Bottom();
                Type("simple-peer", "8.8.8.8");
                Assert.Contains("10.20.0.1:", ui.Find("simple-preview").TextContent);
                Bottom();
                ui.Click("toggle-advanced");
                Bottom();
                Assert.Empty(model.Advertise);
                Type("advertise-address", "192.168.1.1:41001");
                Assert.True(ui.Find("add-path").IsDisabled);
                Type("advertise-address", "1.1.1.1:41001");
                Assert.Equal("1.1.1.1:41001", model.ManualPath.Advertise);
                Assert.False(ui.Find("add-path").IsDisabled);
                model.SelectNetwork(2);
                Assert.Empty(model.Advertise);
                Assert.Null(model.ManualPath.Advertise);
            }
        );
    }

    /// <summary>选择同一设备的另一条推荐路径, 不复用来源失效时的旧确认, 切网不带入来源.</summary>
    [Fact]
    public async Task RecommendationUsesActualSourceAndDoesNotCrossNetworks()
    {
        await using var model = new MainViewModel(defaultMachineName: "模拟设备");
        const string id = "0123456789abcdef0123456789abcdef";
        var alternate = new PeerSuggestion(
            id + "0011223344556688",
            "路径乙",
            "10.12.0.3:22000",
            "10.12.0.1:22000",
            "10.12.0.2:22000"
        );
        var primary = new PeerSuggestion(
            id + "0011223344556677",
            "路径甲",
            "10.20.0.3:22000",
            "10.20.0.1:22000",
            "10.20.0.2:22000",
            [alternate]
        );
        var status = EmptyStatus() with
        {
            NetworkConfigured = true,
            Networks = Summary(1, 2),
            DiscoveryEnabled = true,
            Suggestions = [primary],
        };
        model.ApplyStatus(status, 0);
        WithForm(
            model,
            (ui, host, _) =>
            {
                ui.Click("nav-1");
                var scroll = ui.Find("choose-peer").GetScrollContainer()!;
                scroll.JumpTo(0, scroll.MaxOffset.Y);
                host.RunFrame();
                ui.Click("choose-peer");
                Capture(host, "recommendations-800");
                ui.Click("suggestion-" + alternate.Id);
                Assert.Contains(alternate.Bind, ui.Content);
                Assert.Contains(alternate.Peer, ui.Content);
                Assert.DoesNotContain(primary.Peer, ui.Content);
                model.ApplyStatus(
                    status with
                    {
                        Suggestions = [alternate with { SourceReading = new("TCP", 32.7) }],
                    },
                    model.Generation
                );
                ui.Click("nav-1");
                Assert.Contains("确认添加此来源", ui.Content);
                Assert.Contains("来源到目标 TCP RTT 32.7 ms", ui.Content);
                Assert.Empty(model.SimplePeer);
                Assert.False(model.Configuring);
                model.ApplyStatus(
                    status with
                    {
                        Suggestions = [alternate with { Peer = "10.12.0.4:22000" }],
                    },
                    model.Generation
                );
                ui.Click("nav-1");
                Assert.DoesNotContain("确认添加此来源", ui.Content);
                ui.Click("choose-peer");
                ui.Click("suggestion-" + alternate.Id);
                Assert.Contains("10.12.0.4", ui.Content);
                ui.Click("network-picker");
                ui.Click("network-2");
                model.ApplyStatus(
                    status with
                    {
                        NetworkId = 2,
                        Suggestions = [],
                        DiscoveryEnabled = false,
                    },
                    model.Generation
                );
                ui.Click("nav-1");
                Assert.DoesNotContain("10.12.", ui.Content);
                Assert.IsType<InputElement>(ui.Find("simple-peer"));
                model.DecideSuggestion(
                    status,
                    alternate.Id,
                    true,
                    host.Root.Host!.Dispatcher!,
                    () => { }
                );
                Assert.False(model.Configuring);
            }
        );
    }

    /// <summary>来源失效、页面刷新后的旧确认和本地拒绝均可见. 已保存路径仅在真实认证后显示连通.</summary>
    /// <returns>离屏窗口和模拟快照已释放, 无有效后台写请求.</returns>
    [Fact]
    public async Task SuggestionFeedbackSurvivesRefreshAndClearsOnNetworkChange()
    {
        await using var model = new MainViewModel(defaultMachineName: "模拟设备");
        var offer = new PeerSuggestion(
            "invalid",
            "HK",
            "10.11.0.3:22000",
            "10.11.0.1:22001",
            "10.11.0.3:22002"
        )
        {
            DeviceName = "LA",
        };
        var status = EmptyStatus() with
        {
            NetworkConfigured = true,
            DiscoveryEnabled = true,
            Suggestions = [offer],
            Networks = Summary(1, 2),
        };
        model.ApplyStatus(status, 0);
        WithForm(
            model,
            (ui, host, platform) =>
            {
                void Refresh(DaemonStatus next)
                {
                    Assert.True(model.ApplyStatus(next, model.Generation));
                    ui.Click("nav-1");
                }
                ui.Click("nav-1");
                var scroll = ui.Find("choose-peer").GetScrollContainer()!;
                scroll.JumpTo(0, scroll.MaxOffset.Y);
                host.RunFrame();
                ui.Click("choose-peer");
                ui.Click("suggestion-invalid");
                Refresh(status with { Suggestions = [] });
                Refresh(status with { });
                Assert.Contains("来源已变化", ui.Content);
                Assert.DoesNotContain("确认添加此来源", ui.Content);
                model.DecideSuggestion(
                    status,
                    offer.Id,
                    true,
                    host.Root.Host!.Dispatcher!,
                    () => { }
                );
                Assert.False(model.Configuring);
                Refresh(status with { });
                Assert.Contains("未提交", ui.Content);
                scroll.JumpTo(0, scroll.MaxOffset.Y);
                host.RunFrame();
                ui.Click("choose-peer");
                ui.Click("suggestion-invalid");
                Assert.DoesNotContain("未提交", ui.Content);
                scroll.JumpTo(0, scroll.MaxOffset.Y);
                host.RunFrame();
                ui.Click("confirm-source");
                platform.RunFrame();
                host.RunFrame();
                Assert.False(model.Configuring);
                Refresh(status with { });
                Assert.Contains("未能确认添加", ui.Content);
                var path = new PeerPath(
                    "local",
                    "LA",
                    "west",
                    offer.Bind,
                    offer.Peer,
                    Guid.NewGuid()
                );
                var saved = status with
                {
                    Suggestions = [],
                    Paths = [path],
                    Preview = new Preview(1, "live", DateTimeOffset.UtcNow, [], false),
                    Transports = [new(null, false, "unverified", null)],
                };
                Refresh(saved);
                Assert.DoesNotContain("未能确认添加", ui.Content);
                Assert.Contains("已保存 · 待双向认证", ui.Content);
                Refresh(saved with { Transports = [new("TCP", false, "ready", 12)] });
                Assert.DoesNotContain("待双向认证", ui.Content);
                Assert.Contains("TCP 备用", ui.Content);
                model.SelectNetwork(2);
                Refresh(status with { NetworkId = 2, Suggestions = [] });
                Assert.DoesNotContain("待双向认证", ui.Content);
                Assert.DoesNotContain("未提交", ui.Content);
            }
        );
    }

    /// <summary>临时驻留与服务安装分开显示, 托盘退出后提示重开, 过期按钮不触发其他操作.</summary>
    /// <param name="mode">模拟普通后台运行方式.</param>
    /// <param name="resident">是否已经驻留.</param>
    /// <returns>离屏页面已经释放.</returns>
    [Theory]
    [InlineData("desktop", false)]
    [InlineData("resident-linked", true)]
    [InlineData("resident", true)]
    public async Task TemporaryModeNeverImpliesInstalledService(string mode, bool resident)
    {
        await using var model = new MainViewModel(defaultMachineName: "模拟设备");
        var status = EmptyStatus() with { Mode = mode };
        model.ApplyStatus(status, model.Generation);
        var temporary = new DesktopSwitch(
            VelaService.Missing,
            resident,
            true,
            status.Pid,
            status.StartedAtUtc
        );
        model.ApplyBackground(temporary);
        WithForm(
            model,
            (ui, host, _) =>
            {
                ui.Click("nav-4");
                Assert.Contains("系统服务", ui.Content);
                Assert.Contains("未安装", ui.Content);
                if (OperatingSystem.IsWindows())
                {
                    Assert.Contains(resident ? "右键托盘图标" : "托盘不可用", ui.Content);
                    if (!resident)
                        Assert.Contains("托盘不可用", ui.Find("connection-message").TextContent);
                    Assert.Throws<InvalidOperationException>(() => ui.Find("resident-switch"));
                    Assert.Throws<InvalidOperationException>(() => ui.Find("background-switch"));
                }
                else
                {
                    Assert.Contains("关闭窗口后继续运行", ui.Content);
                    Assert.Contains(resident ? "已开启" : "已关闭", ui.Content);
                    Assert.False(ui.Find("resident-switch").IsDisabled);
                }
                Assert.DoesNotContain("已安装", ui.Content);
                Assert.DoesNotContain("后台运行", ui.Content);
                model.ApplyBackground(new(VelaService.Stopped, true, true, null, null));
                model.ToggleBackground(temporary, false, host.Root.Host!.Dispatcher!, () => { });
                Assert.False(model.ConfirmStop);
                Assert.False(model.Switching);
                model.ApplyStatus(new(false, NetworkId: model.NetworkId), model.Generation);
                model.ApplyBackground(new(VelaService.Missing, false, false, null, null));
                ui.Click("labels");
                Assert.Contains("重新打开窗口可启动临时后台", ui.Content);
                if (!OperatingSystem.IsWindows())
                    Assert.True(ui.Find("resident-switch").IsDisabled);
            }
        );
    }

    /// <summary>卸载前要求明确确认, 取消不触发操作, 目标变化使确认失效, 卸载回读后保留提示.</summary>
    [Fact]
    public async Task StoppedServiceCanBeRemovedOnlyAfterConfirmation()
    {
        await using var model = new MainViewModel(defaultMachineName: "模拟设备");
        var stopped = new DaemonStatus(false);
        var control = DesktopSwitch.Inspect(
            VelaService.Stopped,
            stopped,
            null,
            AppContext.BaseDirectory
        );
        model.ApplyBackground(control);
        WithForm(
            model,
            (ui, host, _) =>
            {
                ui.Click("nav-4");
                Assert.Contains("已安装 · 已停止", ui.Content);
                Assert.Contains("系统服务", ui.Content);
                Assert.Contains("关闭窗口不影响服务", ui.Content);
                Assert.DoesNotContain("驻留托盘", ui.Content);
                ui.Click("background-switch");
                Assert.True(model.ConfirmStop);
                Assert.Contains("确认卸载服务", ui.Content);
                Assert.Contains("全部网络", ui.Content);
                Assert.Contains("配置将保留", ui.Content);
                Capture(host, "uninstall-800");
                ui.Click("cancel-stop");
                Assert.False(model.ConfirmStop);
                Assert.False(model.Switching);
                ui.Click("background-switch");
                model.ApplyBackground(
                    DesktopSwitch.Inspect(
                        VelaService.Unavailable,
                        stopped,
                        null,
                        AppContext.BaseDirectory
                    )
                );
                ui.Click("labels");
                Assert.False(model.ConfirmStop);
                Assert.True(ui.Find("background-switch").IsDisabled);
                Assert.DoesNotContain("确认卸载服务", ui.Content);
                var missing = DesktopSwitch.Inspect(
                    VelaService.Missing,
                    stopped,
                    null,
                    AppContext.BaseDirectory
                );
                model.ApplyBackground(missing, removed: true);
                model.ApplyStatus(stopped, model.Generation);
                model.ApplyBackground(missing);
                ui.Click("labels");
                Assert.Contains("已卸载", ui.Content);
                Assert.DoesNotContain("等待重新连接", ui.Content);
                Assert.Contains("正在恢复普通后台", ui.Content);
                if (!OperatingSystem.IsWindows())
                    Assert.True(ui.Find("resident-switch").IsDisabled);
                Assert.False(model.Switching);
            }
        );
    }

    /// <summary>推荐到达和撤销不能让已打开的菜单切换到另一种来源, 手动地址在两种模式之间保留.</summary>
    [Fact]
    public async Task MenuNeverChangesSourceUnderPointer()
    {
        await using var model = new MainViewModel(defaultMachineName: "模拟设备");
        var status = EmptyStatus() with
        {
            NetworkConfigured = true,
            DiscoveryEnabled = true,
            Networks = Summary(1),
        };
        var source = new PeerSuggestion(
            "0123456789abcdef0123456789abcdef0011223344556677",
            "推荐甲",
            "10.20.0.3:22000",
            "10.20.0.1:22000",
            "10.20.0.2:22000"
        );
        var withSource = status with { Suggestions = [source] };
        model.ApplyStatus(status, 0);
        WithForm(
            model,
            (ui, host, _) =>
            {
                ui.Click("nav-1");
                // 使用同页独立输入触发重绘, 不经过下拉的遮罩或选项.
                void Redraw()
                {
                    ui.Find("machine-alias").Focus();
                    ((HeadlessWindow)host.Window).SendText("a");
                    host.RunFrame();
                }
                var scroll = ui.Find("simple-peer").GetScrollContainer()!;
                model.ApplyStatus(withSource, model.Generation);
                Redraw();
                scroll.JumpTo(0, scroll.MaxOffset.Y);
                host.RunFrame();
                Assert.DoesNotContain("推荐甲", ui.Content);
                Assert.Contains("选择推荐设备", ui.Content);
                ui.Click("choose-peer");
                Assert.Contains("推荐甲", ui.Content);
                model.ApplyStatus(status, model.Generation);
                Redraw();
                scroll.JumpTo(0, scroll.MaxOffset.Y);
                host.RunFrame();
                Assert.DoesNotContain("推荐甲", ui.Content);
                Assert.IsType<InputElement>(ui.Find("simple-peer"));
                model.ApplyStatus(withSource, model.Generation);
                Redraw();
                scroll.JumpTo(0, scroll.MaxOffset.Y);
                host.RunFrame();
                ui.Click("manual-peer");
                scroll.JumpTo(0, scroll.MaxOffset.Y);
                host.RunFrame();
                ui.Click("simple-peer");
                ((HeadlessWindow)host.Window).SendText("10.20.0.9");
                host.RunFrame();
                Assert.Contains("10.20.0.9", ui.Find("simple-preview").TextContent);
                ui.Click("use-recommendations");
                Assert.DoesNotContain("确认添加此来源", ui.Content);
                ui.Click("manual-peer");
                Assert.Equal(
                    "10.20.0.9",
                    Assert.IsType<InputElement>(ui.Find("simple-peer")).Value
                );
            }
        );
    }
}
