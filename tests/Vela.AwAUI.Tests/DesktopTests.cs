using System.Text.Json;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.UI;
using Vela.AwAUI.Models;
using Vela.AwAUI.ViewModels;
using Vela.AwAUI.Views;
using Vela.Core;
using Xunit;
using Simulation = Vela.Core.Simulation;

namespace Vela.AwAUI.Tests;

/// <summary>只有显式指定测试目录时才运行真实后台测试.</summary>
internal sealed class LiveBackendFactAttribute : FactAttribute
{
    /// <summary>未配置真实测试目录时在测试结果中显示跳过.</summary>
    public LiveBackendFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VELA_DESKTOP_TEST_CLI")))
            Skip = "未设置 VELA_DESKTOP_TEST_CLI; 未启动实际后台.";
    }
}

/// <summary>在无窗口宿主验证界面及策略草稿.</summary>
public sealed partial class DesktopTests
{
    /// <summary>构造真实协议的四项摘要, 只有指定位置已配置.</summary>
    /// <param name="configured">已配置位置.</param>
    /// <returns>模拟后台目录.</returns>
    private static NetworkSummary[] Summary(params int[] configured) =>
        Enumerable
            .Range(1, 4)
            .Select(id => new NetworkSummary(id, configured.Contains(id), 0, false))
            .ToArray();

    /// <summary>仅按新网络详情绘制, 不混用旧记录或覆盖共享策略.</summary>
    [Fact]
    public async Task AutoSelectionProtectsDraftAndRejectsStaleDetails()
    {
        await using var model = new MainViewModel();
        Assert.Null(model.AddCandidate);
        Assert.False(model.NoNetworks);
        var unknown = new DaemonStatus(true);
        model.ApplyStatus(unknown, 0);
        Assert.False(model.NoNetworks);
        Assert.Null(model.AddCandidate);
        model.Draft.Dirty = true;
        model.Draft.MinSamples = "87";
        var other = unknown with { Networks = Summary(2, 4) };
        model.ApplyStatus(other, 0);
        Assert.Equal(2, model.NetworkId);
        Assert.True(model.ReadingNetwork);
        Assert.Null(model.Status);
        Assert.Empty(model.Events);
        Assert.False(model.ApplyStatus(other, 0));
        var current = other with
        {
            NetworkId = 2,
            NetworkConfigured = true,
            NetworkRevision = Guid.NewGuid(),
        };
        model.ApplyStatus(current, model.Generation);
        Assert.Equal(1, model.AddCandidate);
        model.Events.Add("previous");
        model.ApplyStatus(current with { NetworkRevision = Guid.NewGuid() }, model.Generation);
        Assert.DoesNotContain("previous", model.Events);
        model.ApplyStatus(other with { NetworkId = 2, Networks = Summary(4) }, model.Generation);
        Assert.Equal(4, model.NetworkId);
        Assert.Empty(model.Events);
        model.ApplyStatus(current with { NetworkId = 4, Networks = Summary(4) }, model.Generation);
        model.ApplyStatus(unknown with { NetworkId = 4, Networks = Summary() }, model.Generation);
        Assert.True(model.NoNetworks);
        Assert.Empty(model.Events);
        Assert.Equal("87", model.Draft.MinSamples);
        Assert.Equal(1, model.AddCandidate);
        model.ApplyStatus(current with { NetworkId = 4, Networks = Summary(4) }, model.Generation);
        model.LocalNode = "unsaved";
        model.ApplyStatus(
            current with
            {
                NetworkId = 4,
                Networks = Summary(4),
                NetworkRevision = Guid.NewGuid(),
            },
            model.Generation
        );
        Assert.True(model.StalePathDraft);
        Assert.Equal("unsaved", model.LocalNode);
        model.DiscardPathDraft();
        Assert.False(model.StalePathDraft || model.HasPathDraft);
        Assert.Equal("87", model.Draft.MinSamples);
    }

    /// <summary>离屏验证空态、稀疏目录、添加取消、重新选网以及窗口图标.</summary>
    [Fact]
    public async Task PickerOnlyShowsConfiguredNetworks()
    {
        await using var model = new MainViewModel();
        var empty = new DaemonStatus(true, Networks: Summary());
        model.ApplyStatus(empty, 0);
        var platform = new HeadlessPlatform();
        using var icon = Program.LoadIcon();
        using var builder = AwAppBuilder.Create().UsePlatform(platform).UseSoftwareRenderer();
        using var timeout = new Timer(
            _ => platform.Exit(),
            null,
            TimeSpan.FromSeconds(15),
            Timeout.InfiniteTimeSpan
        );
        Exception? failure = null;
        bool done = false;
        builder.ConfigureMountedHost(
            (host, _) =>
                platform.Dispatcher.Post(() =>
                {
                    try
                    {
                        host.RunFrame();
                        var ui = new InputSession(host);
                        Assert.Equal(256, ((HeadlessWindow)host.Window).Icon!.Width);
                        Assert.Contains("尚未加入网络", ui.Content);
                        Assert.Contains("添加网络", ui.Content);
                        Assert.DoesNotContain("网络 1", ui.Content);
                        ui.Click("network-picker");
                        Assert.Contains("保存并加入", ui.Content);
                        Assert.True(ui.Find("save-network").IsDisabled);
                        ui.Click("cancel");
                        Assert.Same(empty, model.Status);
                        ui.Click("nav-1");
                        Assert.DoesNotContain("--network", ui.Content);
                        Assert.DoesNotContain("退出网络", ui.Content);
                        var sparse = empty with { Networks = Summary(2, 4) };
                        model.ApplyStatus(sparse, model.Generation);
                        var two = sparse with { NetworkId = 2, NetworkConfigured = true };
                        model.ApplyStatus(two, model.Generation);
                        ui.Click("nav-0");
                        model.LocalNode = "unsaved";
                        ui.Click("network-picker");
                        Assert.Contains("网络 2", ui.Content);
                        Assert.Contains("网络 4", ui.Content);
                        Assert.DoesNotContain("网络 1", ui.Content);
                        Assert.DoesNotContain("网络 3", ui.Content);
                        ui.Click("add-network");
                        Assert.Contains("保存并加入", ui.Content);
                        Assert.True(ui.Find("save-network").IsDisabled);
                        ui.Click("cancel");
                        Assert.Same(two, model.Status);
                        Assert.Equal("unsaved", model.LocalNode);
                        ui.Click("network-picker");
                        ui.Click("network-4");
                        ui.Click("discard");
                        Assert.Equal(4, model.NetworkId);
                        Assert.Null(model.Status);
                        Assert.Empty(model.Events);
                        model.ApplyStatus(empty with { NetworkId = 4 }, model.Generation);
                        ui.Click("nav-1");
                        Assert.Contains("尚未加入网络", ui.Content);
                        Assert.DoesNotContain("网络 4", ui.Content);
                        done = true;
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                    finally
                    {
                        platform.Exit();
                    }
                })
        );
        Assert.Equal(
            0,
            builder
                .UseStyleSheet(MainPage.Css)
                .Run(
                    [],
                    _ => new MainPage(model, false),
                    window =>
                    {
                        window.Size = new Size(800, 600);
                        window.Icon = icon;
                    }
                )
        );
        Assert.True(done, failure?.ToString());
    }

    /// <summary>切换和切回后拒绝旧代次, 清空路径草稿和旧记录.</summary>
    [Fact]
    public async Task SwitchingNetworksRejectsLateReplies()
    {
        var model = new MainViewModel();
        var oldGeneration = model.Generation;
        Assert.True(model.ApplyStatus(new DaemonStatus(true, NetworkId: 1), oldGeneration));
        model.LocalNode = "old";
        model.Draft.MinSamples = "99";
        model.Draft.Dirty = model.ConfirmLeave = true;
        model.SelectNetwork(2);
        Assert.Null(model.Status);
        Assert.Empty(model.Events);
        Assert.Empty(model.LocalNode);
        Assert.Empty(model.Draft.MinSamples);
        Assert.False(model.EditingNetwork || model.ConfirmLeave || model.HasDraft);
        Assert.False(model.ApplyStatus(new DaemonStatus(true, NetworkId: 1), model.Generation));
        Assert.False(model.ApplyStatus(new DaemonStatus(true, NetworkId: 1), oldGeneration));
        Assert.True(model.ApplyStatus(new DaemonStatus(true, NetworkId: 2), model.Generation));
        model.SelectNetwork(1);
        Assert.False(model.ApplyStatus(new DaemonStatus(true, NetworkId: 1), oldGeneration));
        await model.DisposeAsync();
    }

    /// <summary>按显式测试目录连接后台, 离屏读取状态并释放当前会话.</summary>
    [LiveBackendFact]
    public async Task LiveBackendWhenRequested()
    {
        var directory = Environment.GetEnvironmentVariable("VELA_DESKTOP_TEST_CLI")!;
        Assert.False((await DaemonClient.GetStatusAsync(directory)).Running);
        var model = new MainViewModel(directory);
        var platform = new HeadlessPlatform();
        using var builder = AwAppBuilder.Create().UsePlatform(platform).UseSoftwareRenderer();
        using var timeout = new Timer(
            _ => platform.Exit(),
            null,
            TimeSpan.FromSeconds(15),
            Timeout.InfiniteTimeSpan
        );
        string? content = null;
        using var tick = new Timer(
            _ =>
                platform.Dispatcher.Post(() =>
                {
                    if (model.Status?.Preview is not null)
                        platform.Exit();
                }),
            null,
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(100)
        );
        builder.ConfigureMountedHost(
            (host, _) =>
                platform.Dispatcher.Post(() =>
                {
                    host.RunFrame();
                    content = host.Root.RootElement!.TextContent;
                })
        );
        int? pid = null;
        string? mode = null;
        try
        {
            Assert.Equal(
                0,
                builder.UseStyleSheet(MainPage.Css).Run([], _ => new MainPage(model), _ => { })
            );
            Assert.True(model.Status?.Running, model.Message);
            Assert.NotNull(model.Status!.Preview);
            Assert.Equal(
                System.IO.Path.TrimEndingDirectorySeparator(directory),
                System.IO.Path.TrimEndingDirectorySeparator(model.Status.CliDirectory!)
            );
            Assert.Equal("desktop", model.Status.Mode);
            Assert.True(model.Background?.CanChange);
            Assert.True(model.Status.Pid > 0);
            Assert.Contains("选路预览", content);
            pid = model.Status.Pid;
            mode = model.Status.Mode;
        }
        finally
        {
            await model.DisposeAsync();
        }
        if (mode == "desktop")
        {
            var after = await DaemonClient.GetStatusAsync(directory);
            Assert.False(after.Running && after.Pid == pid);
        }
    }

    /// <summary>无编辑时同步远端; 编辑时保留草稿并阻止冲突更新.</summary>
    [Fact]
    public void PolicyRefreshPreservesDirtyDraftAndDetectsConflict()
    {
        var draft = new PolicyDraft();
        var first = new RoutePolicy();
        var external = first with { MinSamples = 30 };
        draft.Observe(first);
        draft.Observe(external);
        Assert.Equal("30", draft.MinSamples);
        draft.MinSamples = "40";
        draft.Dirty = true;
        draft.Observe(first);
        Assert.Equal("40", draft.MinSamples);
        Assert.True(draft.Conflict);
        Assert.Equal(external, draft.Baseline);
        draft.Observe(external);
        Assert.False(draft.Conflict);
        Assert.Equal("40", draft.MinSamples);
        draft.Load(first);
        Assert.False(draft.Dirty);
        Assert.Equal("20", draft.MinSamples);
    }

    /// <summary>有效草稿可解析, 非法及交叉字段约束被拒绝.</summary>
    [Fact]
    public void PolicyValidation()
    {
        var draft = new PolicyDraft();
        draft.Load(new RoutePolicy());
        Assert.Equal(new RoutePolicy(), draft.Parse());
        draft.MinSamples = "101";
        Assert.Throws<ArgumentOutOfRangeException>(() => draft.Parse());
        draft.MinSamples = "20";
        draft.IntervalMs = "11000";
        Assert.Throws<ArgumentException>(() => draft.Parse());
        draft.IntervalMs = "no";
        Assert.Throws<ArgumentException>(() => draft.Parse());
    }

    /// <summary>实际组件离屏挂载并绘制两个方向和模拟标识.</summary>
    [Fact]
    public async Task PageRendersOfflineAndPreview()
    {
        var model = new MainViewModel();
        model.Status = new DaemonStatus(
            true,
            42,
            Preview: new Simulation(new RoutePolicy()).Next(DateTimeOffset.UtcNow),
            Policy: new RoutePolicy(),
            Mode: "desktop"
        );
        model.Draft.Load(model.Status.Policy!);
        var platform = new HeadlessPlatform();
        using var builder = AwAppBuilder.Create().UsePlatform(platform).UseSoftwareRenderer();
        using var timeout = new Timer(
            _ => platform.Exit(),
            null,
            TimeSpan.FromSeconds(10),
            Timeout.InfiniteTimeSpan
        );
        string? content = null;
        builder.ConfigureMountedHost(
            (host, _) =>
                platform.Dispatcher.Post(() =>
                {
                    host.RunFrame();
                    var ui = new InputSession(host);
                    ui.Click("table");
                    content = ui.Content;
                    platform.Exit();
                })
        );
        Assert.Equal(
            0,
            builder.UseStyleSheet(MainPage.Css).Run([], _ => new MainPage(model, false), _ => { })
        );
        Assert.Contains("模拟预览", content);
        Assert.Contains("A → B", content);
        Assert.Contains("B → A", content);
        Assert.Contains("direct", content);
        Assert.Contains("relay-1", content);
        await model.DisposeAsync();
    }

    /// <summary>展示任意方向和缺失测量.</summary>
    [Fact]
    public async Task PageRendersRealArbitraryDirectionsAndMissingMetrics()
    {
        var model = new MainViewModel();
        model.Status = new DaemonStatus(
            true,
            42,
            Preview: new Preview(
                1,
                "live",
                DateTimeOffset.UtcNow,
                new[]
                {
                    new DirectionPreview(
                        "广州->上海",
                        "路径甲",
                        "可用",
                        [
                            new Candidate(
                                "路径甲",
                                null,
                                null,
                                null,
                                0,
                                null,
                                "insufficient",
                                12.5,
                                null
                            ),
                        ]
                    ),
                }
                    .Concat(
                        Enumerable
                            .Range(1, 15)
                            .Select(i => new DirectionPreview(
                                $"node-{i}->local",
                                $"path-{i}",
                                "ready",
                                [new Candidate($"path-{i}", null, 1, 0, 20, 1, "ready", 2, 0)]
                            ))
                    )
                    .ToArray(),
                false
            ),
            Policy: new RoutePolicy(),
            NetworkConfigured: true,
            DiscoveryEnabled: true,
            Suggestions:
            [
                new PeerSuggestion(
                    "0123456789abcdef0123456789abcdef0011223344556677",
                    "bridge-a",
                    "10.1.1.2:1234",
                    "10.1.1.3:1235",
                    "10.1.1.4:1235",
                    [
                        new PeerSuggestion(
                            "0123456789abcdef0123456789abcdef8899aabbccddeeff",
                            "bridge-b",
                            "10.2.1.2:1234",
                            "10.2.1.3:1235",
                            "10.2.1.4:1235"
                        ),
                    ]
                ),
            ]
        );
        var platform = new HeadlessPlatform();
        using var builder = AwAppBuilder.Create().UsePlatform(platform).UseSoftwareRenderer();
        using var timeout = new Timer(
            _ => platform.Exit(),
            null,
            TimeSpan.FromSeconds(10),
            Timeout.InfiniteTimeSpan
        );
        string? content = null;
        builder.ConfigureMountedHost(
            (host, _) =>
                platform.Dispatcher.Post(() =>
                {
                    host.RunFrame();
                    var ui = new InputSession(host);
                    ui.Click("table");
                    content = ui.Content;
                    foreach (string id in new[] { "nav-1", "nav-2", "nav-3" })
                    {
                        ui.Click(id);
                        if (id == "nav-1")
                        {
                            var scroll = ui.Find("choose-peer").GetScrollContainer()!;
                            scroll.JumpTo(0, scroll.MaxOffset.Y);
                            host.RunFrame();
                            ui.Click("choose-peer");
                            content += ui.Content;
                            ui.Click("nav-0"); // 遮罩关闭下拉, 不穿透到导航.
                        }
                        content += ui.Content;
                    }
                    platform.Exit();
                })
        );
        Assert.Equal(
            0,
            builder.UseStyleSheet(MainPage.Css).Run([], _ => new MainPage(model, false), _ => { })
        );
        Assert.Contains("广州 → 上海", content);
        Assert.Contains("路径甲", content);
        Assert.Contains("单向", content);
        Assert.Contains("—12.5ms", content);
        Assert.Contains("途经节点未上报", content);
        Assert.Contains($"node-15 → {model.MachineName}", content);
        Assert.DoesNotContain("→ local", content);
        Assert.Contains("path-15", content);
        Assert.Contains("注意: 1 条 UDP 方向候选路径不可用或数据不足", content);
        Assert.Contains("变化记录", content);
        Assert.Contains("策略参数", content);
        Assert.DoesNotContain("0123456789abcdef0123456789abcdef", content);
        Assert.Contains("通过 bridge-a 推荐", content);
        Assert.Contains("通过 bridge-b 推荐", content);
        Assert.Contains("10.2.1.4", content);
        Assert.Contains("选择推荐设备", content);
        Assert.DoesNotContain("模拟预览", content);
        await model.DisposeAsync();
    }

    /// <summary>用实际离屏窗口事件执行命中测试、悬停和按键释放.</summary>
    private sealed class InputSession(UIHost host)
    {
        private int _clock;

        /// <summary>当前组件树可见内容.</summary>
        internal string Content => host.Root.RootElement!.TextContent;

        /// <summary>查找当前帧的元素, 不跨帧持有已卸载引用.</summary>
        internal Element Find(string id)
        {
            static IEnumerable<Element> Walk(Element node) =>
                new[] { node }.Concat(node.Children.SelectMany(Walk));
            return Walk(host.Root.RootElement!).Single(e => e.Id == id);
        }

        /// <summary>向当前元素中心发送真实鼠标事件并完成渲染.</summary>
        private void Send(string id, RawPointerEventType type)
        {
            var rect = Find(id).GetBoundingClientRect();
            var point = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
            Assert.InRange(point.X, 0, host.Window.ClientSize.Width);
            Assert.InRange(point.Y, 0, host.Window.ClientSize.Height);
            var input = new RawPointerEvent(
                type,
                PointerType.Mouse,
                1,
                point,
                type == RawPointerEventType.Move ? PointerButtons.None : PointerButtons.Left,
                type == RawPointerEventType.Down ? PointerButtons.Left : PointerButtons.None,
                KeyModifiers.None,
                TimeSpan.FromMilliseconds(_clock += 100)
            );
            ((HeadlessWindow)host.Window).SendPointer(input);
            host.RunFrame();
        }

        /// <summary>移动至指定元素.</summary>
        internal void Hover(string id) => Send(id, RawPointerEventType.Move);

        /// <summary>完整单击操作, 包含移入、按下和释放.</summary>
        internal void Click(string id)
        {
            Hover(id);
            Send(id, RawPointerEventType.Down);
            Send(id, RawPointerEventType.Up);
        }
    }

    /// <summary>在默认和最小窗口执行真实导航、节点高亮、图表切换、示例退出和切网.</summary>
    [Theory]
    [InlineData(1100, 780)]
    [InlineData(800, 600)]
    public async Task InteractsWithTopology(int width, int height)
    {
        await using var model = new MainViewModel();
        var platform = new HeadlessPlatform();
        using var builder = AwAppBuilder.Create().UsePlatform(platform).UseSoftwareRenderer();
        using var timeout = new Timer(
            _ => platform.Exit(),
            null,
            TimeSpan.FromSeconds(20),
            Timeout.InfiniteTimeSpan
        );
        bool done = false;
        Exception? failure = null;
        builder.ConfigureMountedHost(
            (host, _) =>
                platform.Dispatcher.Post(() =>
                {
                    try
                    {
                        host.RunFrame();
                        var ui = new InputSession(host);
                        Assert.Contains("未连接", ui.Content);
                        Assert.DoesNotContain("模拟", ui.Content);
                        Assert.DoesNotContain("网络 2", ui.Content);
                        model.Background = new(
                            VelaService.Running,
                            true,
                            true,
                            42,
                            DateTimeOffset.UtcNow
                        );
                        ui.Click("nav-4");
                        Assert.Contains("已安装 · 运行中", ui.Content);
                        ui.Click("background-switch");
                        Assert.Contains("卸载服务会中断全部网络", ui.Content);
                        Assert.False(model.Switching);
                        ui.Click("cancel-stop");
                        Assert.False(model.ConfirmStop);
                        model.Background = new(VelaService.Unknown, null, false, null, null);
                        ui.Click("labels");
                        Assert.Contains("无法确认服务状态", ui.Content);
                        ui.Click("background-switch");
                        Assert.False(model.Switching);
                        ui.Click("example");
                        Assert.Contains("模拟示例", ui.Content);
                        Assert.Contains("4 条链路", ui.Content);
                        Assert.DoesNotContain("RTT", ui.Find("diagram").TextContent);
                        ui.Hover("node-2");
                        var diagram = ui.Find("diagram").TextContent;
                        Assert.Contains("direct-03", diagram);
                        Assert.Contains("fiber-01", diagram);
                        Assert.Contains("metro-04", diagram);
                        Assert.DoesNotContain("wan-02", diagram);
                        Assert.DoesNotContain("25.7", diagram);
                        var detail = ui.Find("detail");
                        Assert.Contains("去程  A → C", detail.TextContent);
                        Assert.Contains("回程  C → B → A", detail.TextContent);
                        Assert.Contains("RTT 18.2 ms", detail.TextContent);
                        Assert.Contains("RTT 25.7 ms", detail.TextContent);
                        var rect = detail.GetBoundingClientRect();
                        Assert.True(rect.Y + rect.Height <= height, rect.ToString());
                        ui.Click("node-2");
                        ui.Hover("table");
                        Assert.Contains("已锁定", ui.Content);
                        ui.Hover("node-1");
                        Assert.Contains("wan-02", ui.Find("diagram").TextContent);
                        Assert.Contains("fiber-01", ui.Find("diagram").TextContent);
                        ui.Click("table");
                        Assert.Contains("C → B → A", ui.Content);
                        Assert.Contains("25.7ms", ui.Content);
                        Assert.Contains("wan-02", ui.Content);
                        Assert.Empty(model.Events);
                        Assert.Null(model.Status);
                        ui.Click("graph");
                        ui.Click("exit-example");
                        Assert.DoesNotContain("direct-03", ui.Content);
                        Assert.Contains("后台未连接", ui.Content);
                        model.ApplyStatus(
                            new DaemonStatus(
                                true,
                                NetworkConfigured: true,
                                Networks: Summary(1, 2, 3, 4),
                                Policy: new RoutePolicy()
                            ),
                            model.Generation
                        );
                        ui.Click("nav-1");
                        Assert.Contains("开启自动发现", ui.Content);
                        ui.Click("nav-2");
                        model.Draft.Dirty = true;
                        model.Draft.MinSamples = "85";
                        ui.Click("network-picker");
                        Assert.Contains("网络 4", ui.Content);
                        Assert.DoesNotContain("添加网络", ui.Content);
                        ui.Click("network-2");
                        Assert.Equal(1, model.NetworkId);
                        ui.Click("cancel");
                        Assert.Equal("85", model.Draft.MinSamples);
                        ui.Click("network-picker");
                        ui.Click("network-2");
                        ui.Click("discard");
                        Assert.Equal(2, model.NetworkId);
                        Assert.Empty(model.Draft.MinSamples);
                        Assert.Contains("策略参数", ui.Content);
                        Assert.DoesNotContain("网络 4", ui.Content);
                        model.ApplyStatus(
                            new DaemonStatus(
                                true,
                                NetworkId: 2,
                                NetworkConfigured: true,
                                Networks: Summary(1, 2, 3, 4)
                            ),
                            model.Generation
                        );
                        ui.Click("nav-4");
                        ui.Click("example");
                        ui.Click("network-picker");
                        ui.Click("network-3");
                        Assert.Equal(3, model.NetworkId);
                        Assert.DoesNotContain("模拟示例", ui.Content);
                        Assert.DoesNotContain("direct-03", ui.Content);
                        done = true;
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                    finally
                    {
                        platform.Exit();
                    }
                })
        );
        Assert.Equal(
            0,
            builder
                .UseStyleSheet(MainPage.Css)
                .Run([], _ => new MainPage(model, false), w => w.Size = new Size(width, height))
        );
        Assert.True(done, failure?.ToString());
    }

    /// <summary>无逐跳报告时保持原有字节, 有报告时由实际源生成上下文往返.</summary>
    [Fact]
    public void OptionalHopsRoundTripWithoutChangingLegacyBytes()
    {
        var original = new DirectionPreview("X->Z", "relay", "ok", []);
        var info = VelaJson.Default.DirectionPreview;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(original, info);
        Assert.Equal(
            """{"direction":"X-\u003EZ","selectedPath":"relay","reason":"ok","candidates":[]}"""u8.ToArray(),
            bytes
        );
        Assert.Null(JsonSerializer.Deserialize(bytes, info)!.SelectedHops);
        var route = original with
        {
            SelectedHops = [new("X", "Y", "first"), new("Y", "Z", "next")],
        };
        var copy = JsonSerializer.Deserialize(
            JsonSerializer.SerializeToUtf8Bytes(route, info),
            info
        )!;
        Assert.Equal(route.SelectedHops, copy.SelectedHops);
    }

    /// <summary>不按名称猜测中继, 仅以完整的跳序列建立途经节点和相邻边.</summary>
    [Fact]
    public void UsesOnlyVerifiedHopsAndKnownLinks()
    {
        var row = new DirectionPreview(
            "X->Z",
            "relay-1",
            "ok",
            [new("relay-1", 7, 1, 0, 40, 3, "ready")]
        );
        Topology Map(params DirectionPreview[] rows) =>
            Topology.From(
                new DaemonStatus(
                    true,
                    Preview: new Preview(1, "live", DateTimeOffset.UnixEpoch, rows, false)
                )
            );
        var reverse = row with { Direction = "Z->X" };
        var pair = Map(row, reverse);
        Assert.Equal(2, pair.Nodes.Length);
        Assert.Equal(2, pair.Rows.Length);
        Assert.Single(pair.Links);
        Assert.Empty(pair.Rows[0].Hops);
        Assert.StartsWith("单向", pair.Rows[0].Latency);
        var transit = Map(row with { SelectedHops = [new("X", "Y", "one"), new("Y", "Z", "two")] });
        Assert.Equal("X → Y → Z", transit.Rows[0].Route(name => name));
        Assert.Equal(2, transit.Links.Length);
        Assert.All(transit.Links, link => Assert.Equal("待测", link.Latency));
        Assert.DoesNotContain(transit.Links, link => link.From == "X" && link.To == "Z");
        foreach (
            RouteHop[] invalid in new RouteHop[][]
            {
                [new("Z", "Y", "wrong"), new("Y", "Z", "two")],
                [new("X", "Y", "one"), new("B", "Z", "break")],
                [new("X", "Y", "one"), new("Y", "X", "cycle"), new("X", "Z", "last")],
                [new("X", "Y", "partial")],
            }
        )
            Assert.Empty(Map(row with { SelectedHops = invalid }).Rows[0].Hops);
        var peers = Map(
            Enumerable.Range(1, 8).Select(i => row with { Direction = $"X->Y{i}" }).ToArray()
        );
        Assert.Equal(9, peers.Nodes.Length);
        Assert.Equal(8, peers.Links.Length);
        Assert.All(peers.Links, r => Assert.Equal("X", r.From));
        var sample = Topology.Example();
        Assert.Equal(4, sample.Links.Length);
        Assert.Equal(2, sample.Links.Count(l => l.From == "A" && l.To == "B"));
        Assert.DoesNotContain(sample.Links, l => l.Name == "return-02");
    }

    /// <summary>同一节点对的去回程选中不同路径. 两个方向分别匹配, 分段数据不可反向挪用.</summary>
    [Fact]
    public void UsesDirectionalMeasurementsForEachHighlight()
    {
        static Candidate Value(string id, double rtt) => new(id, null, 1, 0, 30, 2, "ready", rtt);
        DirectionPreview forward = new(
            "office->edge",
            "primary",
            "ok",
            [Value("primary", 11), Value("relay-1", 22)]
        );
        DirectionPreview reverse = new(
            "edge->office",
            "relay-1",
            "ok",
            [Value("primary", 33), Value("relay-1", 44)]
        );
        Topology Project(DirectionPreview back) =>
            Topology.From(
                new DaemonStatus(
                    true,
                    Preview: new Preview(
                        1,
                        "live",
                        DateTimeOffset.UnixEpoch,
                        [forward, back],
                        false
                    ),
                    Paths: [new("office", "edge", "primary", "local", "remote")]
                )
            );
        var map = Project(reverse);
        var link = map.Links.Single(r => r.Name == "relay-1");
        Assert.Equal(2, map.Links.Length);
        Assert.Null(map.Resolve(map.Rows[0], link).Reading);
        var incoming = map.Resolve(map.Rows[3], link);
        Assert.Equal(44, incoming.Reading!.Sample!.RttMs);
        Assert.Null(incoming.Hop);
        Assert.Equal(11, map.Resolve(map.Rows[0], map.Links[0]).Reading!.Sample!.RttMs);
        var routed = Project(
            reverse with
            {
                SelectedHops = [new("edge", "hub", "hop"), new("hub", "office", "outside")],
            }
        );
        var missing = routed.Resolve(routed.Rows[3], routed.Links.Single(l => l.Name == "outside"));
        Assert.Equal("hub", missing.Hop!.From);
        Assert.Equal("待测", missing.Reading!.Latency);
        var wrongDirection = Project(
            reverse with
            {
                SelectedHops = [new("edge", "office", "primary")],
            }
        );
        var exact = wrongDirection.Resolve(wrongDirection.Rows[3], wrongDirection.Links[0]);
        Assert.Equal(33, exact.Reading!.Sample!.RttMs);
    }
}
