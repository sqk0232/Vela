using System.Security.AccessControl;
using System.Security.Principal;
using AwAUI;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.UI;
using Vela.AwAUI.Models;
using Vela.AwAUI.ViewModels;
using Vela.Core;
using Xunit;

namespace Vela.AwAUI.Tests;

/// <summary>验证实际滚动范围、身份映射和系统服务桌面窗口的生命周期.</summary>
public sealed partial class DesktopTests
{
    /// <summary>同一网络的推荐、拓扑、表格、变化记录和路径展示真实设备名, 失败链路不再提示待测.</summary>
    /// <returns>无头页面与模型已释放.</returns>
    [Fact]
    public async Task AuthenticatedNamesAndFailedMeasurementsReachEveryPage()
    {
        await using var model = new MainViewModel(defaultMachineName: "办公机");
        const string remote = "node-1234567890abcdef";
        const string path = "auto-1234567890abcdef";
        const string sender = "peer-10-2-0-8";
        const string via = "in-21001";
        const string id = "1234567890abcdef000000000000000089abcdef12345678";
        var suggestion = new PeerSuggestion(
            id,
            via,
            "10.2.0.2:21000",
            "10.2.0.1:21002",
            "10.2.0.2:21002"
        )
        {
            DeviceName = "HK",
        };
        var failed = new Candidate(path, null, null, null, 0, null, "failed");
        var status = EmptyStatus() with
        {
            NetworkConfigured = true,
            DiscoveryEnabled = true,
            Networks = Summary(1),
            Paths =
            [
                new("local", remote, path, "10.2.0.1:21002", suggestion.Peer),
                new("local", sender, via, "10.2.0.1:21001", "10.2.0.8:21001"),
            ],
            DeviceNames = new() { [path] = "HK", [via] = "Server" },
            Preview = new Preview(
                1,
                "live",
                DateTimeOffset.UtcNow,
                [
                    new($"local->{remote}", null, "暂无路径", [failed]),
                    new($"{remote}->local", null, "暂无路径", [failed]),
                    new(
                        $"local->{sender}",
                        via,
                        $"{via} 连续领先 1/2",
                        [new(via, null, 1, 0, 3, 1, "ready", 12)]
                    ),
                ],
                false
            ),
        };
        model.ApplyStatus(status, 0);
        WithForm(
            model,
            (ui, host, _) =>
            {
                void CheckLabels()
                {
                    foreach (var code in new[] { "local", remote, path, sender, via })
                        Assert.DoesNotContain(code, ui.Content);
                }
                Assert.Equal("H", ui.Find("node-1").TextContent);
                Assert.Equal("S", ui.Find("node-2").TextContent);
                ui.Click("node-1");
                Assert.Contains("办公机 → HK", ui.Content);
                Assert.Contains("未连通", ui.Find("detail").TextContent);
                Assert.DoesNotContain("待测", ui.Find("detail").TextContent);
                CheckLabels();
                ui.Click("table");
                Assert.Contains("HK → 办公机", ui.Content);
                Assert.Contains("接收直连 连续领先", ui.Content);
                CheckLabels();
                ui.Click("nav-3");
                Assert.Contains("未连通", ui.Content);
                CheckLabels();
                ui.Click("nav-1");
                Assert.Contains("办公机 → HK · 推荐直连 · 未连通", ui.Content);
                Assert.Contains("办公机 → Server", ui.Content);
                CheckLabels();
                model.ApplyStatus(
                    status with
                    {
                        Paths = [status.Paths[1]],
                        Suggestions = [suggestion],
                        Preview = null,
                        DeviceNames = new() { [via] = "Server" },
                    },
                    model.Generation
                );
                ui.Click("nav-1");
                var scroll = ui.Find("choose-peer").GetScrollContainer()!;
                scroll.JumpTo(0, scroll.MaxOffset.Y);
                host.RunFrame();
                ui.Click("choose-peer");
                Assert.Contains("HK（由 Server 推荐）", ui.Content);
                CheckLabels();
                ui.Click("suggestion-" + id);
                Assert.Contains("HK（由 Server 推荐）", ui.Find("choose-peer").TextContent);
                Assert.Contains(suggestion.Peer, ui.Content);
                CheckLabels();
            }
        );
    }

    /// <summary>暂停路径在概览、表格和网络管理显示等待本机网络, 已绑定但失败的路径保持未连通.</summary>
    /// <param name="mixed">是否保留另一条真实失败的活动路径.</param>
    /// <returns>已释放无头页面和模型.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingLocalAddressIsDistinctFromFailedMeasurement(bool mixed)
    {
        await using var model = new MainViewModel(defaultMachineName: "办公机");
        var paused = new PeerPath("local", "A", "first", "10.1.1.1:31111", "10.1.1.2:31111");
        var active = new PeerPath("local", "B", "second", "10.1.1.1:31112", "10.1.1.3:31112");
        var failed = new Candidate(active.Path, null, null, null, 0, null, "failed");
        var status = EmptyStatus() with
        {
            NetworkConfigured = true,
            Networks = Summary(1),
            WaitingPaths = 1,
            Paths = mixed ? [paused, active] : [paused],
            Preview = new Preview(
                1,
                mixed ? "live" : "idle",
                DateTimeOffset.UtcNow,
                mixed
                    ? [new("local->B", null, "", [failed]), new("B->local", null, "", [failed])]
                    : [],
                false
            ),
        };
        model.ApplyStatus(status, 0);
        WithForm(
            model,
            (ui, _, _) =>
            {
                ui.Click("node-1");
                Assert.Contains("等待本机地址恢复", ui.Find("detail").TextContent);
                Assert.DoesNotContain("待测", ui.Find("detail").TextContent);
                ui.Click("table");
                Assert.Contains("等待本机地址恢复", ui.Content);
                Assert.DoesNotContain("待测", ui.Content);
                if (mixed)
                    Assert.Contains("未连通", ui.Content);
                ui.Click("nav-1");
                Assert.Contains("等待本机地址恢复", ui.Content);
                if (mixed)
                    Assert.Contains("未连通", ui.Content);
            }
        );
        var restored = status with { WaitingPaths = 0 };
        Assert.Equal(
            "待测",
            Topology.From(restored).Rows.Single(row => row.Name == paused.Path).Latency
        );
    }

    /// <summary>图上同一条线优先使用真实方向状态, 不能让配置占位遮住唯一的失败报告.</summary>
    [Fact]
    public void FailedReturnReadingIsNotMaskedByUnmeasuredOutgoingPath()
    {
        var candidate = new Candidate("p", 0, null, null, 0, null, "failed");
        var topology = Topology.From(
            EmptyStatus() with
            {
                Paths = [new("A", "B", "p", "10.2.0.1:20001", "10.2.0.2:20001")],
                Preview = new Preview(
                    1,
                    "live",
                    DateTimeOffset.UtcNow,
                    [new("B->A", null, "", [candidate])],
                    false
                ),
            }
        );
        var link = Assert.Single(topology.Links);
        Assert.Equal("未连通", link.Latency);
        Assert.Equal("—", link.Metric(candidate.DelayMs, "ms"));
        Assert.Equal("待测", topology.Rows.Single(row => row.From == "A").Latency);
    }

    /// <summary>缺名、重名、手动命名与多条路径均保留真实寻址依据.</summary>
    /// <returns>模型已释放.</returns>
    [Fact]
    public async Task MissingOrDuplicateDeviceNamesRemainDistinct()
    {
        await using var model = new MainViewModel(defaultMachineName: "本地");
        var a = new PeerPath(
            "local",
            "peer-10-2-0-2",
            "udp-21111",
            "10.2.0.1:21111",
            "10.2.0.2:21111"
        );
        var b = new PeerPath(
            "local",
            "node-1111222233334444",
            "auto-1111222233334444",
            "10.2.0.1:21112",
            "10.2.0.3:21112"
        );
        var status = EmptyStatus() with { NetworkConfigured = true, Paths = [a, b] };
        model.Status = status;
        Assert.Equal("10.2.0.2", model.DisplayNode(a.Remote));
        Assert.Equal("10.2.0.3", model.DisplayNode(b.Remote));
        Assert.Equal("node-1", model.DisplayNode("node-1"));
        Assert.Equal("auto-cafe", DeviceLabels.Path("auto-cafe"));
        Assert.Equal("peer-lab", model.DisplayNode("peer-lab"));
        Assert.Equal("待测", new PathReading(a.Local, a.Remote, a.Path, null, null).Latency);
        model.Status = status with
        {
            Paths =
            [
                a,
                b,
                a with
                {
                    Path = "backup",
                    Bind = "10.2.0.1:21113",
                    Peer = "10.2.0.2:21113",
                },
            ],
            DeviceNames = new() { ["backup"] = "HK", [b.Path] = "HK" },
        };
        Assert.Equal($"HK（{a.Peer}）", model.DisplayNode(a.Remote));
        Assert.Equal($"HK（{b.Peer}）", model.DisplayNode(b.Remote));
        model.Status = status with { DeviceNames = new() { [a.Path] = "合成机" } };
        Assert.Equal("合成机", model.DisplayNode(a.Remote));
        Assert.Equal("10.2.0.3", model.DisplayNode(b.Remote));
    }

    /// <summary>使用常驻滚动条平台和多条长路径, 验证滚轮、键盘、末项命中以及右边和底边的像素.</summary>
    /// <param name="width">客户区逻辑宽度.</param>
    /// <param name="height">客户区逻辑高度.</param>
    /// <param name="scale">窗口的实际渲染缩放.</param>
    /// <returns>无头窗口及模型已释放.</returns>
    [Theory]
    [InlineData(800, 600, 1)]
    [InlineData(800, 600, 2)]
    [InlineData(874, 735, 2)]
    [InlineData(1100, 780, 1.5)]
    public async Task NetworkScrollKeepsLastActionReachable(int width, int height, double scale)
    {
        await using var model = new MainViewModel(defaultMachineName: new string('测', 32));
        model.ApplyStatus(
            EmptyStatus() with
            {
                NetworkConfigured = true,
                DiscoveryEnabled = true,
                Networks = Summary(1),
                Paths = Enumerable
                    .Range(1, 8)
                    .Select(i => new PeerPath(
                        "local",
                        new string('w', 31) + i,
                        new string('p', 31) + i,
                        $"192.168.100.123:2000{i}",
                        $"192.168.100.14{i}:2000{i}"
                    ))
                    .ToArray(),
            },
            0
        );
        WithForm(
            model,
            (ui, host, _) =>
            {
                ui.Click("nav-1");
                var window = Assert.IsType<HeadlessWindow>(host.Window);
                Assert.Equal(scale, window.RenderScale);
                var area = ui.Find("content").GetBoundingClientRect();
                var scroll = ui.Find("toggle-advanced").GetScrollContainer()!;
                Assert.Equal(0, scroll.MaxOffset.X);
                Assert.True(scroll.MaxOffset.Y > 0);
                Assert.Equal(
                    global::AwAUI.Css.Values.CssScrollbarWidth.None,
                    ui.Find("content").ComputedStyle!.ScrollbarWidth
                );
                window.WheelNotches(new Point(area.X + 40, area.Y + 60), 2);
                host.RunFrame();
                Assert.True(scroll.Offset.Y > 0);
                void Key(PhysicalKey key)
                {
                    window.TypeKey(key, KeyModifiers.None);
                    host.RunFrame();
                }
                Key(PhysicalKey.Home);
                Assert.Equal(0, scroll.Offset.Y);
                Key(PhysicalKey.PageDown);
                Assert.True(scroll.Offset.Y > 0);
                Key(PhysicalKey.End);
                Assert.Equal(scroll.MaxOffset.Y, scroll.Offset.Y);
                ui.Click("toggle-advanced");
                Assert.True(ui.Find("toggle-advanced").IsFocused);
                Key(PhysicalKey.End);
                Assert.Equal(0, scroll.MaxOffset.X);
                Assert.Equal(scroll.MaxOffset.Y, scroll.Offset.Y);
                var last = ui.Find("add-path").GetBoundingClientRect();
                Assert.InRange(last.Y + last.Height, area.Y, area.Y + area.Height);
                Assert.InRange(last.X + last.Width, area.X, area.X + area.Width);
                var frame = window.Framebuffer!;
                Assert.Equal((int)(width * scale), frame.Width);
                int right = (int)((area.X + area.Width) * scale) - 4;
                int bottom = (int)((area.Y + area.Height) * scale) - 4;
                for (int y = (int)(area.Y * scale); y < bottom; y++)
                    Assert.True(frame.GetPixel(right, y).R < 120, $"right {right},{y}");
                for (int x = (int)(area.X * scale); x < right; x++)
                    Assert.True(frame.GetPixel(x, bottom).R < 120, $"bottom {x},{bottom}");
                Capture(host, $"network-bottom-{width}-{scale}");
                ui.Click("local-node");
                Assert.True(ui.Find("local-node").IsFocused);
            },
            width,
            height,
            scale: scale,
            classic: true
        );
    }

    /// <summary>同首字节点依原始标识选中, 逐跳、正向和反向统一使用本机名. 测量不混用方向或路径.</summary>
    /// <param name="machine">网络的本机显示名称.</param>
    /// <param name="initial">第一个文本元素.</param>
    /// <returns>无头窗口及模型已释放.</returns>
    [Theory]
    [InlineData("HK", "H")]
    [InlineData("上海", "上")]
    [InlineData("A\u0301lice", "A\u0301")]
    [InlineData("", "本")]
    public async Task NetworkNamesStaySeparateFromNodeIds(string machine, string initial)
    {
        await using var model = new MainViewModel(defaultMachineName: machine);
        var local = machine.Length == 0 ? "本机" : machine;
        var sample = new Candidate("p", null, 0, 0, 6, 1, "ready", 18, 0);
        var status = EmptyStatus() with
        {
            NetworkConfigured = true,
            Networks = Summary(1, 2),
            DiscoveryEnabled = true,
            Paths =
            [
                new("local", "Server", "p", "10.0.0.1:20001", "10.0.0.2:20001"),
                new("local", "Storage", "q", "10.0.0.1:20002", "10.0.0.3:20002"),
            ],
            Preview = new Preview(
                1,
                "live",
                DateTimeOffset.UtcNow,
                [
                    new("local->Server", "p", "ready", [sample], [new("local", "Server", "p")]),
                    new("Server->local", "p", "ready", [sample], [new("Server", "local", "p")]),
                    new("Storage->local", "q", "ready", [sample with { Path = "q" }]),
                ],
                false
            ),
        };
        model.ApplyStatus(status, 0);
        WithForm(
            model,
            (ui, host, _) =>
            {
                Assert.Equal(initial, ui.Find("node-0").TextContent);
                Assert.Equal("S", ui.Find("node-1").TextContent);
                Assert.Equal("S", ui.Find("node-2").TextContent);
                Assert.Equal("Server", ui.Find("node-label-1").TextContent);
                Assert.Equal("Storage", ui.Find("node-label-2").TextContent);
                Assert.DoesNotContain("local", ui.Content);
                Assert.Contains($"{local} → Server", ui.Content);
                ui.Click("node-2");
                Assert.Contains($"Storage → {local}", ui.Find("detail").TextContent);
                ui.Click("node-1");
                Assert.Contains($"Server → {local}", ui.Find("detail").TextContent);
                if (machine == "HK")
                    Capture(host, "topology-874-2");
                ui.Click("table");
                Assert.DoesNotContain("local", ui.Content);
                Assert.Contains($"Server → {local}", ui.Content);
                ui.Click("nav-3");
                Assert.DoesNotContain("local", ui.Content);
                ui.Click("nav-1");
                Assert.Contains("本机后台已启动", ui.Content);
                Assert.DoesNotContain("后台已连接", ui.Content);
                Assert.Contains($"{local} → Server · p · 双向连通", ui.Content);
                Assert.Contains($"{local} → Storage · q · 仅回程就绪", ui.Content);
                Assert.Contains("暂无可选", ui.Find("discovery-hint").TextContent);
                if (machine == "HK")
                    Capture(host, "network-874-2");
                model.Message = "已更新本网络的机器名称。";
                ui.Click("nav-1");
                Assert.Equal(model.Message, ui.Find("connection-message").TextContent);
                model.Message = "保存失败，请重试。";
                ui.Click("nav-1");
                Assert.Equal(model.Message, ui.Find("connection-message").TextContent);
                model.ApplyStatus(
                    status with
                    {
                        Preview = status.Preview! with { Synthetic = true },
                        InvitationError = "测试端口占用",
                    },
                    model.Generation
                );
                ui.Click("nav-1");
                Assert.Contains("测试端口占用", ui.Find("invitation-error").TextContent);
                Assert.Contains("已有路径仍可测量", ui.Content);
                Assert.DoesNotContain("· 双向连通", ui.Content);
                Assert.Contains("待认证", ui.Content);
                Assert.DoesNotContain("local", ui.Content);
                Assert.Equal("local", model.Status!.Paths![0].Local);
            },
            width: 874,
            height: 735,
            scale: 2,
            classic: true
        );
    }

    /// <summary>独立的合成文件验证改名后的下一帧与切网, 不连接后台也不读取工作配置.</summary>
    /// <returns>模拟文件和界面已释放.</returns>
    [Fact]
    public async Task NetworkAliasReloadsOnRenameAndSwitch()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var root = Directory.CreateTempSubdirectory("Vela-alias-");
        try
        {
            var folder = root.CreateSubdirectory("Config");
            var file = new FileInfo(Path.Combine(folder.FullName, "network-1.bin"));
            using var user = WindowsIdentity.GetCurrent();
            var acl = new FileSecurity();
            acl.SetOwner(user.User!);
            acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(
                new FileSystemAccessRule(
                    user.User!,
                    FileSystemRights.FullControl,
                    AccessControlType.Allow
                )
            );
            using (
                var output = file.Create(
                    FileMode.CreateNew,
                    FileSystemRights.FullControl,
                    FileShare.None,
                    4096,
                    FileOptions.None,
                    acl
                )
            )
                output.Write(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());
            await using var model = new MainViewModel(root.FullName, "默认名");
            var status = EmptyStatus() with
            {
                NetworkConfigured = true,
                Networks = Summary(1, 2),
                CliDirectory = root.FullName,
                Paths = [new("local", "Server", "p", "10.0.0.1:20001", "10.0.0.2:20001")],
            };
            var identity = MachineAlias.Identity(status);
            Assert.True(MachineAlias.Save(status, "", "HK", identity));
            model.ApplyStatus(status, 0);
            WithForm(
                model,
                (ui, host, _) =>
                {
                    Assert.Contains("HK → Server", ui.Content);
                    Assert.True(MachineAlias.Save(status, "HK", "新设备", identity));
                    model.ApplyStatus(status, 0);
                    ui.Click("nav-1");
                    Assert.Contains("新设备 → Server", ui.Content);
                    ui.Click("nav-0");
                    Assert.Equal("新", ui.Find("node-0").TextContent);
                    ui.Click("network-picker");
                    ui.Click("network-2");
                    model.ApplyStatus(
                        status with
                        {
                            NetworkId = 2,
                            NetworkRevision = Guid.NewGuid(),
                        },
                        model.Generation
                    );
                    ui.Click("nav-1");
                    Assert.Contains("默认名 → Server", ui.Content);
                    Assert.DoesNotContain("新设备", ui.Content);
                }
            );
        }
        finally
        {
            root.Delete(true);
        }
    }

    /// <summary>普通窗口只在服务已安装且图标注册成功后才隐藏, 失效、切换和退出不遗留隐藏窗口.</summary>
    /// <returns>窗口及模拟句柄已释放.</returns>
    [Fact]
    public async Task ServiceTrayOnlyHidesAfterRegistration()
    {
        await using var model = new MainViewModel();
        var service = new DesktopSwitch(
            VelaService.Running,
            true,
            false,
            42,
            DateTimeOffset.UnixEpoch
        );
        var temporary = new DesktopSwitch(
            VelaService.Missing,
            true,
            true,
            43,
            DateTimeOffset.UnixEpoch
        );
        WithForm(
            model,
            (_, host, platform) =>
            {
                var window = Application.Current!.WindowManager!.MainWindow!;
                Assert.Same(host, window.Host);
                var handles =
                    new List<(
                        Action Ready,
                        Action Open,
                        Action Exit,
                        Action Lost,
                        CancellationTokenSource Lease
                    )>();
                int concealed = 0;
                using var tray = new ServiceTray(
                    window,
                    model,
                    () => concealed++,
                    (ready, open, exit, lost) =>
                    {
                        var lease = new CancellationTokenSource();
                        handles.Add((ready, open, exit, lost, lease));
                        return lease;
                    }
                );
                model.ApplyStatus(EmptyStatus() with { Mode = "resident-linked" }, 0);
                model.ApplyBackground(temporary);
                model.ApplyBackground(service);
                Assert.Empty(handles);
                model.ApplyStatus(EmptyStatus() with { Mode = "windows" }, 0);
                model.ApplyBackground(service);
                model.ApplyBackground(service);
                var first = Assert.Single(handles);
                first.Ready();
                Assert.False(host.Window.Events!.OnCloseRequested());
                Assert.False(window.IsVisible);
                Assert.Equal(1, concealed);
                first.Open();
                Assert.True(window.IsVisible);
                Assert.False(host.Window.Events.OnCloseRequested());
                first.Lost();
                Assert.True(window.IsVisible);
                Assert.Throws<ObjectDisposedException>(() => first.Lease.Token);
                model.ApplyBackground(temporary);
                model.ApplyBackground(service);
                var second = handles[1];
                second.Ready();
                Assert.False(host.Window.Events.OnCloseRequested());
                model.ApplyBackground(temporary);
                Assert.True(window.IsVisible);
                second.Exit();
                Assert.False(window.IsClosed);
                model.ApplyBackground(service);
                var current = handles[2];
                current.Ready();
                Assert.False(host.Window.Events.OnCloseRequested());
                current.Exit();
                platform.RunFrame();
                Assert.True(window.IsClosed);
                Assert.Equal(service, model.Background);
                Assert.False(model.Switching);
            }
        );
    }

    /// <summary>系统仍未确认托盘注册时, 常规关窗必须直接放行.</summary>
    /// <returns>模拟句柄及窗口已释放.</returns>
    [Fact]
    public async Task MissingTrayDoesNotBlockClosing()
    {
        await using var model = new MainViewModel();
        model.ApplyBackground(new(VelaService.Running, true, false, 42, DateTimeOffset.UnixEpoch));
        WithForm(
            model,
            (_, host, _) =>
            {
                var window = Application.Current!.WindowManager!.MainWindow!;
                using var tray = new ServiceTray(
                    window,
                    model,
                    () => throw new InvalidOperationException(),
                    (_, _, _, _) => new CancellationTokenSource()
                );
                Assert.True(host.Window.Events!.OnCloseRequested());
            }
        );
    }
}
