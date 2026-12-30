using System.Text.Json;
using Vela.Cli;
using Vela.Core;
using Xunit;

namespace Vela.Tests;

/// <summary>离线验证添加前置条件和人读列表, 不访问任何实际网络与配置.</summary>
public sealed class NetworkCommandTests
{
    /// <summary>简写和完整命令共用校验, 线上身份和本机绑定分别持久化, 旧记录和未启用映射的控制帧不带新字段.</summary>
    [Fact]
    public void PublicPeerRoundTripsWithoutChangingLegacyFormat()
    {
        const string bind = "10.0.0.1:1024";
        const string peer = "8.8.8.8:65535";
        const string mapping = "1.1.1.1:41001";
        var original = NetworkCommands.ParsePeer(["peer", "add", bind, peer], []);
        var mapped = NetworkCommands.ParsePeer(
            ["peer", "add", bind, peer, "--advertise", mapping],
            []
        );
        Assert.Equal(original with { Advertise = mapping }, mapped);
        Assert.Equal(bind, mapped.Bind);
        Assert.Equal(mapping, mapped.LocalEndpoint);
        Assert.Equal(
            mapped,
            NetworkCommands.ParsePeer(
                [
                    "peer",
                    "add",
                    "local",
                    "peer-8-8-8-8",
                    "udp-1024",
                    bind,
                    peer,
                    "--advertise",
                    mapping,
                ],
                []
            )
        );
        var legacy = JsonSerializer.Serialize(new[] { original }, VelaJson.Default.PeerPathArray);
        Assert.DoesNotContain("advertise", legacy);
        Assert.Equal(
            original,
            Assert.Single(JsonSerializer.Deserialize(legacy, VelaJson.Default.PeerPathArray)!)
        );
        var request = JsonSerializer.Serialize(
            new PathUpdate([original], [mapped]),
            VelaJson.Default.PathUpdate
        );
        var decoded = JsonSerializer.Deserialize(request, VelaJson.Default.PathUpdate)!;
        Assert.Equal(mapped, Assert.Single(decoded.Paths));
        var status = new DaemonStatus(true, Paths: decoded.Paths);
        var response = JsonSerializer.Serialize(status, VelaJson.Default.DaemonStatus);
        Assert.Equal(
            mapped,
            Assert.Single(
                JsonSerializer.Deserialize(response, VelaJson.Default.DaemonStatus)!.Paths!
            )
        );
        var folder = Path.Combine(
            AppContext.BaseDirectory,
            "peers-" + Guid.NewGuid().ToString("N")
        );
        var store = new PeerStore(folder);
        try
        {
            store.Save(decoded.Paths);
            Assert.Equal(mapped, Assert.Single(store.Load()));
            foreach (
                var conflict in new[]
                {
                    mapped with
                    {
                        Path = "next",
                        Bind = "10.0.0.2:41001",
                    },
                    original with
                    {
                        Path = "next",
                        Bind = mapping,
                    },
                    mapped with
                    {
                        Path = "next",
                        Advertise = "1.1.1.1:41002",
                    },
                }
            )
            {
                Assert.Throws<InvalidDataException>(() => store.Save([mapped, conflict]));
                Assert.Throws<InvalidDataException>(() =>
                    PeerStore.ValidateBindings([conflict, mapped])
                );
            }
            Assert.Equal(mapped, Assert.Single(store.Load()));
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                File.Delete(Path.Combine(folder, "peers-1.json"));
                Directory.Delete(folder);
            }
        }
    }

    /// <summary>映射只能为固定公网端点, 不可与目标重合, 回环始终隔离.</summary>
    [Fact]
    public void RejectsAmbiguousMappingsAndLoopbackMixes()
    {
        var path = new PeerPath("A", "B", "primary", "10.1.2.3:43001", "8.8.8.8:43002");
        foreach (
            var bad in new[]
            {
                "",
                path.Peer,
                "127.0.0.1:43001",
                "192.168.1.2:43001",
                "100.64.0.1:43001",
                "172.31.1.1:43001",
                "169.254.1.2:43001",
                "9.9.9.9:80",
                "9.9.9.9",
            }
        )
        {
            Assert.Throws<InvalidDataException>(() =>
                NetworkCommands.ParsePeer(
                    ["peer", "add", path.Bind, path.Peer, "--advertise", bad],
                    []
                )
            );
        }
        Assert.Throws<ArgumentException>(() =>
            NetworkCommands.ParsePeer(["peer", "add", path.Bind, path.Peer, "--advertise"], [])
        );
        Assert.Throws<InvalidDataException>(() =>
            (path with { Bind = "127.0.0.1:43001" }).Validate()
        );
        Assert.Throws<InvalidDataException>(() =>
            (path with { Peer = "127.0.0.1:43001" }).Validate()
        );
        Assert.Throws<InvalidDataException>(() =>
            (
                path with
                {
                    Bind = "127.0.0.1:43001",
                    Peer = "127.0.0.1:43002",
                    Advertise = "1.1.1.1:43001",
                }
            ).Validate()
        );
    }

    /// <summary>拒绝占用、状态不明和编号错配, 保留空位版本供提交时再次校验.</summary>
    [Fact]
    public void AddingRequiresEmptySlotAndMatchingSnapshot()
    {
        var status = new DaemonStatus(
            true,
            Paths: [],
            NetworkId: 2,
            NetworkRevision: Guid.NewGuid()
        );
        Assert.Equal(status.NetworkRevision, NetworkCommands.EmptyNetworkRevision(status, 2));
        foreach (
            var invalid in new[]
            {
                status with
                {
                    NetworkConfigured = true,
                },
                status with
                {
                    NetworkId = 1,
                },
                status with
                {
                    NetworkRevision = Guid.Empty,
                },
                status with
                {
                    Paths = null,
                },
                status with
                {
                    Paths = [new PeerPath("a", "b", "c", "d", "e")],
                },
                status with
                {
                    DiscoveryEnabled = true,
                },
                status with
                {
                    Running = false,
                },
            }
        )
            Assert.Throws<InvalidOperationException>(() =>
                NetworkCommands.EmptyNetworkRevision(invalid, 2)
            );
    }

    /// <summary>列表只显示已配置项, 不以未知状态冒充空列表.</summary>
    [Fact]
    public void ListOmitsEmptySlots()
    {
        var entries = Enumerable
            .Range(1, 4)
            .Select(id => new NetworkSummary(id, false, 0, false))
            .ToArray();
        Assert.Equal("网络状态未知.", NetworkCommands.FormatNetworks(null));
        Assert.Equal("尚未加入网络.", NetworkCommands.FormatNetworks(entries));
        entries[1] = new(2, true, 3, false);
        entries[3] = new(4, true, 1, true);
        var lines = NetworkCommands.FormatNetworks(entries).Split(Environment.NewLine);
        Assert.Equal(2, lines.Length);
        Assert.StartsWith("2  已配置", lines[0]);
        Assert.StartsWith("4  已配置", lines[1]);
    }
}
