using AwAUI.Imaging;
using Vela.AwAUI.Models;
using Vela.AwAUI.ViewModels;
using Vela.Core;
using Xunit;

namespace Vela.AwAUI.Tests;

/// <summary>使用合成状态验证真实拓扑投影和离屏绘制, 不启动后台.</summary>
public sealed partial class DesktopTests
{
    /// <summary>双向行共享一条备用链路. 名称随状态刷新或撤销, 不影响 UDP 读数和远端拓扑.</summary>
    /// <returns>仅在内存中核对离屏图表, 不连接后台.</returns>
    [Fact]
    public async Task TcpBackupKeepsDirectionalUdpSamplesSeparate()
    {
        var status = Triangle();
        var failed = status.Paths![0].Path;
        var preview = status.Preview!;
        var directions = preview
            .Directions.Select(d =>
                d.SelectedPath == failed
                    ? d with
                    {
                        SelectedPath = null,
                        Candidates =
                        [
                            d.Candidates[0] with
                            {
                                State = "failed",
                                RttMs = null,
                                Samples = 0,
                            },
                        ],
                    }
                    : d
            )
            .ToArray();
        status = status with
        {
            Preview = preview with { Directions = directions },
            Transports = [new("TCP", false, "ready", 12.5), new("UDP", true, "standby", null)],
        };
        var map = Topology.From(status);
        Assert.Single(map.Links, link => link.TcpRttMs.HasValue);
        Assert.Equal(2, map.Rows.Count(row => row.TcpRttMs.HasValue));
        Assert.All(
            map.Rows.Where(row => row.TcpRttMs.HasValue),
            row =>
            {
                Assert.False(row.Recommended);
                Assert.Null(row.Sample!.RttMs);
                Assert.Equal("TCP 12.5 ms", row.Latency);
            }
        );
        var reordered = status with
        {
            Paths = [.. status.Paths.Reverse()],
            Transports = [.. status.Transports.Reverse()],
        };
        Assert.Equal(12.5, PathReading.BackupRtt(reordered, failed));
        Assert.Null(PathReading.BackupRtt(status with { Paths = [status.Paths[1]] }, failed));
        Assert.Null(PathReading.BackupRtt(status with { Transports = null }, failed));
        await using var model = new MainViewModel(defaultMachineName: "T");
        Assert.True(model.ApplyStatus(status, model.Generation));
        WithForm(
            model,
            (ui, _, _) =>
            {
                Assert.Contains("1 条链路使用 TCP 备用", ui.Content);
                Assert.Contains("UDP 双向尚未稳定", ui.Content);
                Assert.Contains("2 条 UDP 方向候选路径不可用或数据不足", ui.Content);
                Assert.Equal("HK", ui.Find("node-label-1").TextContent);
                Assert.True(
                    model.ApplyStatus(status with { DeviceNames = null }, model.Generation)
                );
                ui.Click("table");
                Assert.Contains("未命名设备", ui.Content);
                ui.Click("graph");
                Assert.StartsWith("未命名设备", ui.Find("node-label-1").TextContent);
                Assert.True(model.ApplyStatus(status, model.Generation));
                ui.Click("table");
                Assert.Contains("T → HK", ui.Content);
                Assert.Contains("TCP 备用 RTT 12.5 ms", ui.Content);
                Assert.Contains("UDP RTT", ui.Content);
            }
        );
    }

    /// <summary>拓扑只展示实测 TCP 往返, 不投影旧 UDP 建议或缺失指标. 介绍者读数单独显示.</summary>
    [Fact]
    public async Task SharedTcpReportsAreNeverScored()
    {
        var status = Triangle();
        var edge = Assert.Single(status.Preview!.RemoteLinks!);
        var tcp = new Candidate(edge.Path, null, null, null, 1, null, "tcp", 29.4);
        status = status with
        {
            Preview = status.Preview with
            {
                RemoteLinks = [edge with { Forward = tcp, Reverse = tcp with { RttMs = 28.5 } }],
            },
        };
        var map = Topology.From(status);
        Assert.Single(map.Links, r => r.SharedLabel != null);
        Assert.Empty(map.Suggestions);
        await using var model = new MainViewModel(defaultMachineName: "T");
        Assert.True(model.ApplyStatus(status, model.Generation));
        var suggestion = new PeerSuggestion("candidate", status.Paths![0].Path, "", "", "")
        {
            DeviceName = "LOS",
            SourceReading = new("TCP", 34.5),
        };
        Assert.Contains("来源到目标 TCP RTT 34.5 ms", model.SuggestionLabel(suggestion));
        WithForm(
            model,
            (ui, _, _) =>
            {
                Assert.Contains("TCP RTT 29.4 ms", ui.Find("diagram").TextContent);
                Assert.DoesNotContain("待验证", ui.Content);
                ui.Click("table");
                Assert.Contains("TCP 实测", ui.Content);
                Assert.Contains("29.4ms", ui.Content);
                Assert.Contains("28.5ms", ui.Content);
            }
        );
    }

    /// <summary>构造两条本机链路、一条共享链路及方向不同的两跳建议.</summary>
    /// <returns>与线上状态接口同形的独立测试快照.</returns>
    private static DaemonStatus Triangle()
    {
        const string h = "node-1234567890abcdef";
        const string s = "peer-10-0-0-3";
        const string a = "auto-1234567890abcdef";
        const string b = "in-21002";
        const string c = "anonymous-path";
        var hk = new Candidate(a, null, 1, 2, 100, 1, "ready", 14);
        var server = hk with { Path = b, RttMs = 23 };
        var forward = new Candidate(c, null, 1.3, 0.2, 500, null, "ready", 37.5);
        var reverse = forward with { JitterMs = 2.7, LossPercent = 0.8 };
        return EmptyStatus() with
        {
            NetworkConfigured = true,
            DiscoveryEnabled = true,
            Networks = Summary(1),
            Paths =
            [
                new("local", h, a, "10.0.0.1:21001", "10.0.0.2:21001"),
                new("local", s, b, "10.0.0.1:21002", "10.0.0.3:21002"),
            ],
            DeviceNames = new() { [a] = "HK", [b] = "Server" },
            Preview = new Preview(
                1,
                "live",
                DateTimeOffset.UtcNow,
                [
                    new($"local->{h}", a, "", [hk]),
                    new($"{h}->local", a, "", [hk with { LossPercent = 4, JitterMs = 6 }]),
                    new($"local->{s}", b, "", [server with { LossPercent = 4, JitterMs = 6 }]),
                    new($"{s}->local", b, "", [server]),
                ],
                false
            )
            {
                RemoteLinks = [new(h, s, c, forward, reverse)],
                RouteSuggestions =
                [
                    new("local", s, [new("local", h, a), new(h, s, c)], 2.2, 2.3),
                    new(h, "local", [new(h, s, c), new(s, "local", b)], 2.2, 2.3),
                ],
            },
        };
    }

    /// <summary>交换报告端点不能重复计数, 不同路径仍保留各自的双向样本. 建议不能替代选中路径.</summary>
    [Fact]
    public void SharedTopologyKeepsParallelMeasurementsAndLocalSelectionsSeparate()
    {
        var status = Triangle();
        var preview = status.Preview!;
        var link = Assert.Single(preview.RemoteLinks!);
        var other = new RemoteLink(
            link.From,
            link.To,
            "second",
            link.Forward with
            {
                Path = "second",
                RttMs = 61,
            },
            link.Reverse with
            {
                Path = "second",
                RttMs = 61,
            }
        );
        var map = Topology.From(
            status with
            {
                Preview = preview with
                {
                    RemoteLinks =
                    [
                        link,
                        other,
                        new(link.To, link.From, link.Path, link.Reverse, link.Forward),
                    ],
                },
            }
        );
        Assert.Equal(3, map.Nodes.Length);
        Assert.Equal(4, map.Links.Length);
        Assert.Equal(8, map.Rows.Length);
        Assert.Equal(2, map.Suggestions.Length);
        var shared = map.Links.Where(row => row.SharedLabel != null).ToArray();
        Assert.Equal(["共享直连 1", "共享直连 2"], shared.Select(row => row.Label));
        Assert.Equal([37.5, 61.0], shared.Select(row => row.Sample!.RttMs!.Value));
        Assert.All(
            shared,
            row =>
            {
                Assert.False(row.Recommended);
                Assert.Null(row.Direction);
                Assert.Empty(row.Hops);
                Assert.All(
                    map.Rows.Where(r => r.Recommended),
                    route => Assert.Null(map.Resolve(route, row).Reading)
                );
            }
        );
    }

    /// <summary>没有有效报告、未知设备、状态失效或授权被撤回时, 本机两条链路不能推导出第三条.</summary>
    [Fact]
    public void SharedTopologyDropsUnconfirmedLinksAndUnsupportedSuggestions()
    {
        var status = Triangle();
        var preview = status.Preview!;
        var link = Assert.Single(preview.RemoteLinks!);
        static void Check(DaemonStatus snapshot)
        {
            var map = Topology.From(snapshot);
            Assert.Equal(2, map.Links.Length);
            Assert.Empty(map.Suggestions);
            Assert.DoesNotContain(map.Rows, row => row.SharedLabel != null);
        }
        Check(status with { Running = false });
        Check(status with { DiscoveryEnabled = false });
        Check(status with { NetworkConfigured = false });
        Check(status with { Paths = [status.Paths![0]] });
        Check(status with { Preview = preview with { Synthetic = true } });
        Check(status with { Preview = preview with { Phase = "idle" } });
        Check(status with { Preview = preview with { RemoteLinks = null } });
        void Reject(RemoteLink invalid) =>
            Check(status with { Preview = preview with { RemoteLinks = [invalid] } });
        Reject(link with { To = "unknown" });
        Reject(link with { From = "local" });
        Reject(link with { From = link.To });
        Reject(link with { Forward = link.Forward with { State = "stale" } });
        Reject(link with { Reverse = link.Reverse with { RttMs = null } });
    }

    /// <summary>重名或缺名不合并设备, 也不使图表回退到地址和匿名路径标记.</summary>
    /// <returns>已释放离屏窗口.</returns>
    [Fact]
    public async Task SharedTopologyKeepsDuplicateAliasesDistinct()
    {
        await using var model = new MainViewModel(defaultMachineName: "T");
        var status = Triangle();
        status.DeviceNames![status.Paths![1].Path] = "HK";
        Assert.True(model.ApplyStatus(status, model.Generation));
        WithForm(
            model,
            (ui, _, _) =>
            {
                var first = ui.Find("node-label-1").TextContent;
                var second = ui.Find("node-label-2").TextContent;
                Assert.StartsWith("HK", first);
                Assert.StartsWith("HK", second);
                Assert.NotEqual(first, second);
                Assert.DoesNotContain("10.0.0.", ui.Content);
                ui.Click("table");
                Assert.Contains($"{first} → {second}     ·     设备共享测量", ui.Content);
                Assert.Contains($"{second} → {first}     ·     设备共享测量", ui.Content);
                Assert.DoesNotContain("10.0.0.", ui.Content);
                Assert.True(
                    model.ApplyStatus(status with { DeviceNames = null }, model.Generation)
                );
                ui.Click("graph");
                Assert.Contains("未命名设备", ui.Content);
                Assert.DoesNotContain("10.0.0.", ui.Content);
                Assert.Contains("3 条链路", ui.Content);
            }
        );
    }

    /// <summary>检查实际离屏横线、标签、两向读数和悬浮锁定, 同轮撤回时即使设备仍在线也移除横线.</summary>
    /// <param name="width">离屏客户区宽度.</param>
    /// <param name="height">离屏客户区高度.</param>
    /// <returns>页面与模型已释放.</returns>
    [Theory]
    [InlineData(800, 600)]
    [InlineData(1100, 780)]
    public async Task SharedTopologyRendersAndWithdrawsTriangle(int width, int height)
    {
        await using var model = new MainViewModel(defaultMachineName: "T");
        var status = Triangle();
        // 与现有离屏表单测试一致, 在内存构造网络显示名, 不读写实际凭据.
        var entries = new NetworkDetails?[5];
        entries[1] = (NetworkDetails)
            Activator.CreateInstance(
                typeof(NetworkDetails),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                null,
                ["演示网络", new byte[32], new byte[32], null, new byte[32]],
                null
            )!;
        Assert.True(model.ApplyStatus(status, model.Generation, entries));
        WithForm(
            model,
            (ui, host, _) =>
            {
                bool HasHorizontalLine()
                {
                    var left = ui.Find("node-1").GetBoundingClientRect();
                    var right = ui.Find("node-2").GetBoundingClientRect();
                    Assert.Equal(left.Y, right.Y);
                    int y = (int)(left.Y + left.Height / 2);
                    using var frame = host.CaptureSnapshot(null)!;
                    var pixels = frame.ToRgbaUnpremultiplied();
                    bool HasStroke(double fraction)
                    {
                        int x = (int)(left.X + left.Width / 2 + (right.X - left.X) * fraction);
                        return Enumerable
                            .Range(y - 2, 5)
                            .Any(i => pixels[(i * width + x) * 4 + 1] > 150);
                    }
                    return HasStroke(.25) && HasStroke(.75);
                }
                void CheckPrivacy()
                {
                    foreach (
                        var marker in new[]
                        {
                            "peer-",
                            "auto-",
                            "node-",
                            "anonymous-path",
                            "10.0.0.",
                            "in-21002",
                        }
                    )
                        Assert.DoesNotContain(marker, ui.Content);
                }
                Assert.Contains("演示网络", ui.Content);
                Assert.Equal("H", ui.Find("node-1").TextContent);
                Assert.Equal("S", ui.Find("node-2").TextContent);
                Assert.Contains("3 条链路", ui.Content);
                Assert.Contains("RTT 37.5 ms", ui.Find("diagram").TextContent);
                Capture(host, $"shared-triangle-{width}");
                Assert.True(HasHorizontalLine());
                var content = ui.Find("content").GetBoundingClientRect();
                foreach (
                    var row in ui.Find("detail")
                        .Children.Where(c => c.TextContent.StartsWith("共享直连"))
                )
                {
                    var bounds = row.GetBoundingClientRect();
                    Assert.True(
                        bounds.X + bounds.Width <= content.X + content.Width,
                        bounds.ToString()
                    );
                    Assert.True(
                        bounds.Y + bounds.Height <= content.Y + content.Height,
                        bounds.ToString()
                    );
                }
                var tag = ui.Find("diagram").Children.Single(c => c.TextContent == "RTT 37.5 ms");
                var capsule = tag.GetBoundingClientRect();
                var text = tag.Children.Single().GetBoundingClientRect();
                Assert.True(
                    text.X >= capsule.X && text.X + text.Width <= capsule.X + capsule.Width
                );
                Assert.True(
                    text.Y >= capsule.Y && text.Y + text.Height <= capsule.Y + capsule.Height
                );
                Assert.Contains(
                    "共享直连  HK → Server    RTT 37.5 ms    抖动 1.3 ms    丢包 0.2%",
                    ui.Content
                );
                Assert.Contains(
                    "共享直连  Server → HK    RTT 37.5 ms    抖动 2.7 ms    丢包 0.8%",
                    ui.Content
                );
                CheckPrivacy();
                ui.Hover("node-2");
                Assert.Contains("去程  T → Server", ui.Content);
                Assert.Contains("回程  Server → T", ui.Content);
                Assert.Contains("建议 · 待验证    T → HK → Server", ui.Content);
                Assert.DoesNotContain("去程  T → HK → Server", ui.Content);
                Assert.DoesNotContain("HK → Server → T", ui.Content);
                ui.Click("node-1");
                ui.Hover("table");
                Assert.Contains("已锁定", ui.Content);
                Assert.Contains("建议 · 待验证    HK → Server → T", ui.Content);
                ui.Click("table");
                Assert.Contains("HK → Server     ·     设备共享测量", ui.Content);
                Assert.Contains("Server → HK     ·     设备共享测量", ui.Content);
                Assert.Contains("1.3ms0.2%", ui.Content);
                Assert.Contains("2.7ms0.8%", ui.Content);
                Assert.Contains("预计丢包 2.2%    预计抖动 2.3 ms", ui.Content);
                CheckPrivacy();
                ui.Click("graph");
                ui.Click("node-0");
                Assert.True(
                    model.ApplyStatus(
                        status with
                        {
                            Preview = status.Preview! with { RemoteLinks = null },
                        },
                        model.Generation
                    )
                );
                ui.Hover("node-2");
                ui.Hover("graph");
                Assert.Contains("2 条链路", ui.Content);
                Assert.DoesNotContain("37.5", ui.Content);
                Assert.DoesNotContain("待验证", ui.Content);
                Assert.False(HasHorizontalLine());
            },
            width,
            height
        );
    }
}
