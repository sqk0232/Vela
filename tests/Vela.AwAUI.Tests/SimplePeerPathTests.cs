using Vela.AwAUI.Models;
using Vela.Core;
using Xunit;

namespace Vela.AwAUI.Tests;

/// <summary>简易路径的双端一致性和冲突防护.</summary>
public sealed class SimplePeerPathTests
{
    /// <summary>交换两端时名称、端口一致, 地址方向相反.</summary>
    [Fact]
    public void ReversedAddressesProduceMatchingEndpoints()
    {
        var a = SimplePeerPath.Create("10.20.0.1", "10.20.0.2", []);
        var b = SimplePeerPath.Create("10.20.0.2", "10.20.0.1", []);
        Assert.Equal(a.Path, b.Path);
        Assert.Equal(a.Bind, b.Peer);
        Assert.Equal(a.Peer, b.Bind);
        Assert.Equal("peer-10-20-0-2", a.Remote);
        Assert.Equal("local", a.Local);
        Assert.InRange(int.Parse(a.Path[4..]), 20000, 47999);
        Assert.Equal(a, SimplePeerPath.Create("10.20.0.1", "10.20.0.2", []));
    }

    /// <summary>过滤不允许的地址, 禁止重复及同端口冲突.</summary>
    [Fact]
    public void RejectsBadAddressesAndConflictingPaths()
    {
        foreach (var ip in new[] { "127.0.0.1", "169.254.1.1", "224.0.0.1", "10.0.0.0", "invalid" })
            Assert.False(SimplePeerPath.IsAllowed(ip));
        Assert.True(SimplePeerPath.IsAllowed("100.64.0.1"));
        Assert.True(SimplePeerPath.IsAllowed("8.8.8.8"));
        var external = SimplePeerPath.Create("8.8.8.8", "1.1.1.1", []);
        var reverse = SimplePeerPath.Create("1.1.1.1", "8.8.8.8", []);
        Assert.Equal(external.Bind, reverse.Peer);
        Assert.Equal(external.Peer, reverse.Bind);
        Assert.Throws<InvalidDataException>(() =>
            SimplePeerPath.Create("10.0.0.1", "10.0.0.1", [])
        );
        var path = SimplePeerPath.Create("10.0.0.1", "10.0.0.2", []);
        Assert.Throws<InvalidDataException>(() =>
            SimplePeerPath.Create("10.0.0.1", "10.0.0.2", [path])
        );
        var next = SimplePeerPath.Create("10.0.0.1", "10.0.0.3", []);
        var conflict = path with { Path = next.Path };
        Assert.Throws<InvalidDataException>(() =>
            SimplePeerPath.Create("10.0.0.1", "10.0.0.3", [conflict])
        );
        var localAlias = path with { Local = "peer-10-0-0-3" };
        Assert.False(SimplePeerPath.TryCreate("10.0.0.1", "10.0.0.3", [localAlias], out _, out _));
        var eight = Enumerable.Repeat(path, 8).ToArray();
        Assert.Throws<InvalidDataException>(() =>
            SimplePeerPath.Create("10.0.0.1", "10.0.0.3", eight)
        );
    }
}
