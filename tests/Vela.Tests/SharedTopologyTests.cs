using System.Security.Cryptography;
using System.Text.Json;
using Vela.Cli;
using Vela.Core;
using Xunit;

namespace Vela.Tests;

public sealed partial class InvitationTests
{
    /// <summary>本机一秒有效期, 对端十秒. 稳定时跨过默认三秒刷新边界仍可分别看到两条平行链路.</summary>
    [Fact]
    public async Task SharedTopologyRespectsShortestAgeAndParallelSessions()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        await using var a = new Node(A, key);
        await using var b = new Node(B, key);
        await using var c = new Node(C, key);
        var b1 = Simple(B, C, "Station") with { Path = "first-b" };
        var c1 = Simple(C, B, "Relay") with { Path = "first-c" };
        var b2 = b1 with { Path = "next-b", Bind = $"{B}:55042", Peer = $"{C}:55043" };
        var c2 = c1 with { Path = "next-c", Bind = b2.Peer, Peer = b2.Bind };
        a.Store.Save([Simple(A, B, "HK"), Simple(A, C, "Server")]);
        b.Store.Save([Simple(B, A, "Desk"), b1, b2]);
        c.Store.Save([Simple(C, A, "PC"), c1, c2]);
        Node[] nodes = [a, b, c];
        foreach (var node in nodes)
            await node.StartAsync();
        a.Main.Reset(new(MinSamples: 2, MaxAgeSeconds: 1, IntervalMs: 200));
        await PumpAsync(() => a.Main.Status.Preview?.RemoteLinks is { Length: 2 }, nodes);
        var paths = a.Main.Status.Preview!.RemoteLinks!.Select(e => e.Path).ToHashSet();
        Assert.Equal(2, paths.Count);
        var until = PeerLink.Now + 4_200_000;
        while (PeerLink.Now < until)
        {
            foreach (var node in nodes)
                node.Main.Tick();
            Assert.True(
                a.Main.Status.Preview?.RemoteLinks is { Length: 2 } links
                    && paths.SetEquals(links.Select(e => e.Path))
            );
            await Task.Delay(50);
        }
        await b.EditAsync([b.Main.Paths[0], b1]);
        await PumpAsync(() => a.Main.Status.Preview?.RemoteLinks is { Length: 1 }, nodes);
        Assert.Contains(Assert.Single(a.Main.Status.Preview!.RemoteLinks!).Path, paths);
    }

    /// <summary>三个独立后台用真实 UDP 配对. 另一槽, 断链, 发现撤销和重启均不可复用旧证据.</summary>
    [Fact]
    public async Task SharedTopologyRequiresTwoSignedReceiversAndExpiresOnRevocation()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        await using var a = new Node(A, key, RandomNumberGenerator.GetBytes(32));
        await using var b = new Node(B, key);
        await using var c = new Node(C, key);
        var ab = Simple(A, B, "HK");
        var ac = Simple(A, C, "Server");
        var ba = Simple(B, A, "Desk");
        var ca = Simple(C, A, "Work");
        var bc = Simple(B, C, "Station") with { Path = "fixed-b" };
        var cb = Simple(C, B, "Relay") with { Path = "fixed-c" };
        a.Store.Save([ab, ac]);
        b.Store.Save([ba, bc]);
        c.Store.Save([ca, cb]);
        Node[] nodes = [a, b, c];
        foreach (var node in nodes)
            await node.StartAsync();
        bool Ready() => nodes.All(n => n.Main.Status.Preview?.RemoteLinks?.Length == 1);
        await PumpAsync(Ready, nodes);
        foreach (var node in nodes)
        {
            var status = node.Main.Status;
            Assert.False(status.AutoAddEnabled);
            Assert.Equal(4, status.Preview!.Directions.Length);
            Assert.All(status.Preview.Directions, d => Assert.Null(d.SelectedHops));
            var edge = Assert.Single(status.Preview.RemoteLinks!);
            Assert.Equal(node.Main.Paths[0].Remote, edge.From);
            Assert.Equal(node.Main.Paths[1].Remote, edge.To);
            Assert.StartsWith("link-", edge.Path);
            foreach (var sample in new[] { edge.Forward, edge.Reverse })
            {
                Assert.Equal(edge.Path, sample.Path);
                Assert.Equal("ready", sample.State);
                Assert.True(sample.RttMs >= 0 && sample.JitterMs >= 0);
                Assert.True(sample.LossPercent >= 0 && sample.Samples >= 2);
                Assert.Null(sample.DelayMs);
            }
            var json = JsonSerializer.Serialize(status, VelaJson.Default.DaemonStatus);
            var decoded = JsonSerializer.Deserialize(json, VelaJson.Default.DaemonStatus);
            Assert.Equal(edge, Assert.Single(decoded!.Preview!.RemoteLinks!));
        }
        Assert.Null(a.Slots[1].Status.Preview!.RemoteLinks);
        var before = Assert.Single(a.Main.Status.Preview!.RemoteLinks!);
        await PumpAsync(
            () =>
                a.Main.Status.Preview?.RemoteLinks is [var update]
                && update.Path == before.Path
                && update.Forward.Samples > before.Forward.Samples,
            nodes
        );
        await c.DiscoveryAsync(false);
        Assert.Null(c.Main.Status.Preview!.RemoteLinks);
        await PumpAsync(() => nodes.All(n => n.Main.Status.Preview!.RemoteLinks is null), nodes);
        Assert.All(nodes, n => Assert.True(n.Connected));
        await c.DiscoveryAsync(true);
        await PumpAsync(Ready, nodes);
        await b.RestartAsync();
        Assert.Null(b.Main.Status.Preview!.RemoteLinks);
        await PumpAsync(
            () => Ready() && a.Main.Status.Preview!.RemoteLinks![0].Path != before.Path,
            nodes
        );
        await b.EditAsync([ba]);
        Assert.Null(b.Main.Status.Preview!.RemoteLinks);
        await PumpAsync(() => nodes.All(n => n.Main.Status.Preview!.RemoteLinks is null), nodes);
        Assert.Equal(4, a.Main.Status.Preview!.Directions.Length);
        Assert.Null(a.Main.Status.Preview!.RouteSuggestions);
    }
}
