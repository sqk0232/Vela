using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vela.Cli;
using Vela.Core;
using Xunit;
using NetworkCredential = Vela.Core.NetworkCredential;

namespace Vela.Tests;

/// <summary>独立私有目录和 IPv4 回环, 不读取实际配置或打开外部接口.</summary>
public sealed partial class InvitationTests
{
    private static readonly IPAddress A = IPAddress.Parse("127.51.1.11");
    private static readonly IPAddress B = IPAddress.Parse("127.51.1.12");
    private static readonly IPAddress C = IPAddress.Parse("127.51.1.13");

    /// <summary>只有显式授权的本槽启用自动添加. 开关跨重启保存, 发现关闭及换网彻底撤销.</summary>
    /// <returns>所有测试槽已释放.</returns>
    [Fact]
    public async Task AutoAddIsOptInPerNetworkAndFailsClosed()
    {
        await using var a = new Node(
            A,
            RandomNumberGenerator.GetBytes(32),
            RandomNumberGenerator.GetBytes(32)
        );
        await a.StartAsync();
        Assert.False(a.Main.Status.AutoAddEnabled);
        var original = a.Main.Status;
        await a.AutoAddAsync(true);
        Assert.True(a.Main.Status.AutoAddEnabled);
        Assert.True(a.Main.Summary.AutoAddEnabled);
        Assert.False(a.Slots[1].Summary.AutoAddEnabled);
        Assert.True(a.Main.Status.Preview!.Round > original.Preview!.Round);
        Assert.Equal(original.Preview.SampledAtUtc, a.Main.Status.Preview.SampledAtUtc);
        Assert.NotNull(
            await a.Main.UpdateNetworkAsync(
                Encoding.ASCII.GetBytes($"T{original.NetworkRevision:N}01")
            )
        );
        await a.RestartAsync();
        Assert.True(a.Main.Status.AutoAddEnabled);
        Assert.True(a.Main.Status.DiscoveryEnabled);
        Assert.NotNull(
            await a.Main.UpdateNetworkAsync(
                Encoding.ASCII.GetBytes($"T{original.NetworkRevision:N}10")
            )
        );
        await a.AutoAddAsync(false);
        await a.RestartAsync();
        Assert.False(a.Main.Status.AutoAddEnabled);
        Assert.True(a.Main.Status.DiscoveryEnabled);
        await a.AutoAddAsync(true);
        var file = Path.Combine(Path.GetDirectoryName(a.PeerFile)!, "discovery-1.bin");
        Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(file));
        await a.DiscoveryAsync(false);
        Assert.Equal(new byte[] { 0 }, File.ReadAllBytes(file));
        Assert.False(a.Main.Status.AutoAddEnabled);
        Assert.NotNull(
            await a.Main.UpdateNetworkAsync(
                Encoding.ASCII.GetBytes($"T{a.Main.Status.NetworkRevision:N}01")
            )
        );
        await a.DiscoveryAsync(true);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(file));
        Assert.False(a.Main.Status.AutoAddEnabled);
        await a.AutoAddAsync(true);
        await a.ChangeAsync((byte)'L', []);
        Assert.False(a.Main.Status.AutoAddEnabled);
        Assert.False(a.Main.Status.DiscoveryEnabled);
        foreach (var invalid in new byte[] { 2, 4, 7, 255 })
        {
            PrivateFileStore.Write(file, true, stream => stream.WriteByte(invalid));
            Assert.Equal((false, false), a.Store.DiscoverySettings());
        }
        PrivateFileStore.Write(file, true, stream => stream.Write([3, 1]));
        Assert.Throws<InvalidDataException>(() => a.Store.DiscoverySettings());
    }

    /// <summary>三端真实 UDP: 自动处理新到或已在列表内的推荐. 对侧也可以保留手工确认.</summary>
    /// <param name="manual">对侧是否手动确认.</param>
    /// <returns>验证重启后双方双向可用, 删除后不因重新推荐而加回.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutoAddVerifiesBothEndsAndSurvivesRestart(bool manual)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        await using var a = new Node(A, key);
        await using var b = new Node(B, key);
        await using var c = new Node(C, key);
        await a.StartAsync();
        await b.StartAsync();
        await c.StartAsync();
        if (!manual)
        {
            await a.AutoAddAsync(true);
            await c.AutoAddAsync(true);
        }
        var ab = Simple(A, B, "Server");
        await b.EditAsync([Simple(B, C, "HK")]);
        await PumpAsync(() => b.Connected && c.Connected, a, b, c);
        await a.EditAsync([ab]);
        if (manual)
        {
            await PumpAsync(
                () =>
                    a.Main.Status.Suggestions!.Length == 1
                    && c.Main.Status.Suggestions!.Length == 1,
                a,
                b,
                c
            );
            var choice = Assert.Single(c.Main.Status.Suggestions!);
            await a.AutoAddAsync(true);
            await PumpAsync(() => a.Inbox.PendingCount == 1, a, b, c);
            Assert.Equal(ab, Assert.Single(a.Store.Load()));
            Assert.Equal(2, a.Main.Status.Preview!.Directions.Length);
            await c.ChangeAsync((byte)'A', Encoding.ASCII.GetBytes(choice.Id));
        }
        bool BothReady() =>
            a.Main.Paths.Length == 2 && c.Main.Paths.Length == 2 && a.Connected && c.Connected;
        await PumpAsync(BothReady, a, b, c);
        var ac = Assert.Single(a.Store.Load(), path => path.ExpectedId == c.Id);
        var ca = Assert.Single(c.Store.Load(), path => path.ExpectedId == a.Id);
        Assert.Equal(ac.Bind, ca.Peer);
        Assert.Equal(ac.Peer, ca.Bind);
        Assert.False(PeerInvitation.Eligible(ac));
        Assert.Empty(a.Main.Status.Suggestions!);
        Assert.Empty(c.Main.Status.Suggestions!);
        await a.AutoAddAsync(false);
        Assert.Contains(ac, a.Store.Load());
        // 简易路径, 被动邀请和自动推荐的路径名各不相同, 以签名设备和会话关联.
        await PumpAsync(
            () =>
                a.Main.Status.Preview?.RemoteLinks is { Length: 1 }
                && b.Main.Status.Preview?.RemoteLinks is { Length: 1 }
                && c.Main.Status.Preview?.RemoteLinks is { Length: 1 },
            a,
            b,
            c
        );
        await a.RestartAsync();
        await c.RestartAsync();
        await PumpAsync(BothReady, a, b, c);
        Assert.False(a.Main.Status.AutoAddEnabled);
        Assert.Equal(!manual, c.Main.Status.AutoAddEnabled);
        Assert.Equal(2, a.Main.Status.Preview!.Directions.Count(d => d.SelectedPath == ac.Path));
        Assert.Equal(2, c.Main.Status.Preview!.Directions.Count(d => d.SelectedPath == ca.Path));
        await a.AutoAddAsync(true);
        await a.EditAsync([ab]);
        await a.RestartAsync();
        await PumpAsync(() => a.Main.Status.Suggestions!.Length == 1, a, b, c);
        var renewed = Assert.Single(a.Main.Status.Suggestions!);
        Assert.Null(a.Main.BeginInvitation(ac, c.Id, renewed.Id));
        Assert.Contains(c.Id.ToString("N"), a.Store.Read().Removed);
        await Task.Delay(1100);
        await a.Inbox.ProcessAsync();
        Assert.Equal(0, a.Inbox.PendingCount);
        Assert.Equal(ab, Assert.Single(a.Store.Load()));
    }

    /// <summary>未认证不落盘, 忽略、撤销、离网和端口冲突不产生半条路径或继续占用临时端口.</summary>
    /// <param name="operation">验证过程中执行的操作.</param>
    /// <returns>测试节点和临时验证已释放.</returns>
    [Theory]
    [InlineData("ignore")]
    [InlineData("off")]
    [InlineData("leave")]
    [InlineData("conflict")]
    public async Task AutoAddNeverCommitsUnverifiedOrRevokedSuggestions(string operation)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        await using var a = new Node(A, key);
        await using var b = new Node(B, key);
        await using var c = new Node(C, key);
        await a.StartAsync();
        await b.StartAsync();
        await c.StartAsync();
        var ab = Simple(A, B, "Server");
        await b.EditAsync([Simple(B, C, "HK")]);
        await PumpAsync(() => b.Connected && c.Connected, a, b, c);
        await a.EditAsync([ab]);
        await PumpAsync(() => a.Main.Status.Suggestions!.Length == 1, a, b, c);
        var item = Assert.Single(a.Main.Status.Suggestions!);
        var path = item.ToPath(ab.Local);
        using var occupied =
            operation == "conflict" ? new UdpClient(PeerPath.Parse(path.Bind)) : null;
        await a.AutoAddAsync(true);
        Assert.Null(a.Main.BeginInvitation(path, c.Id, item.Id + "0"));
        Assert.Null(
            a.Main.BeginInvitation(path with { ExpectedId = Guid.NewGuid() }, c.Id, item.Id)
        );
        await PumpAsync(() => a.Inbox.PendingCount == 1, a, b, c);
        Assert.Equal(ab, Assert.Single(a.Store.Load()));
        Assert.Equal(2, a.Main.Status.Preview!.Directions.Length);
        switch (operation)
        {
            case "ignore":
                await a.ChangeAsync((byte)'I', Encoding.ASCII.GetBytes(item.Id));
                Assert.Empty(a.Main.Status.Suggestions!);
                break;
            case "off":
                await a.AutoAddAsync(false);
                Assert.Single(a.Main.Status.Suggestions!);
                break;
            case "leave":
                await a.ChangeAsync((byte)'L', []);
                Assert.Empty(a.Store.Load());
                break;
            case "conflict":
                await PumpAsync(() => a.Inbox.PendingCount == 0, a, b, c);
                occupied!.Dispose();
                break;
        }
        Assert.Equal(0, a.Inbox.PendingCount);
        using var released = new UdpClient(PeerPath.Parse(path.Bind));
        if (operation != "leave")
            Assert.Equal(ab, Assert.Single(a.Store.Load()));
        Assert.Null(a.Main.Status.InvitationError);
    }

    /// <summary>模拟桌面已保存的简易路径, 特意使用自定义别名.</summary>
    /// <param name="from">本机地址.</param>
    /// <param name="to">对端地址.</param>
    /// <param name="label">用户别名.</param>
    /// <returns>简易端口配对.</returns>
    private static PeerPath Simple(IPAddress from, IPAddress to, string label)
    {
        var port = PeerPath.SimplePort(from, to);
        return new("local", label, $"udp-{port}", $"{from}:{port}", $"{to}:{port}");
    }

    /// <summary>只有一侧写入的两段真实 UDP 链路, B 在同一后台还运行另一网络. A 收到 C 仍须确认.</summary>
    [Fact]
    public async Task OneSidedAddsPersistAndIntroduceOnlyConsentingNeighbors()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        await using var a = new Node(A, key);
        await using var b = new Node(B, key, second: RandomNumberGenerator.GetBytes(32));
        await using var c = new Node(C, key);
        await c.StartAsync();
        await b.StartAsync();
        await a.StartAsync();
        var bc = Simple(B, C, "HK");
        var ab = Simple(A, B, "Server");
        await b.EditAsync([bc]);
        await PumpAsync(() => c.Connected && b.Connected, a, b, c);
        Assert.Empty(a.Main.Paths);
        await a.EditAsync([ab]);
        await PumpAsync(
            () =>
                b.Main.Paths.Length == 2
                && b.Connected
                && a.Connected
                && a.Main.Status.Suggestions?.Length == 1,
            a,
            b,
            c
        );
        var item = Assert.Single(a.Main.Status.Suggestions!);
        Assert.StartsWith(c.Id.ToString("N"), item.Id);
        Assert.Equal(bc.Peer, item.Endpoint);
        Assert.Equal(ab, Assert.Single(a.Main.Paths));
        var learned = Assert.Single(b.Main.Paths, path => path.Peer == ab.Bind);
        Assert.Equal(ab.Peer, learned.Bind);
        Assert.False(PeerInvitation.Eligible(learned));
        Assert.Equal(b.Main.Paths, b.Store.Load());
        Assert.Equal(a.Id, b.Store.Read().Accepted![ab.Bind]);
        Assert.Empty(b.Slots[1].Paths);
        Assert.Equal(4, b.Main.Status.Preview!.Directions.Length);
        await a.DiscoveryAsync(false);
        await b.DiscoveryAsync(false);
        await b.RestartAsync();
        Assert.Equal(2, b.Main.Paths.Length);
        Assert.Empty(b.Main.Status.Suggestions!);
        await PumpAsync(() => a.Connected && b.Connected && c.Connected, a, b, c);
        await a.DiscoveryAsync(true);
        await b.DiscoveryAsync(true);
        await a.RestartAsync();
        await PumpAsync(() => a.Connected && b.Connected, a, b, c);
        Assert.Equal(2, b.Store.Load().Length);
        await b.EditAsync([bc]);
        await b.RestartAsync();
        await a.RestartAsync();
        await PumpAsync(() => b.Connected && c.Connected, a, b, c);
        Assert.Equal(bc, Assert.Single(b.Store.Load()));
        Assert.Contains(a.Id.ToString("N"), b.Store.Read().Removed);
        Assert.Equal(0, b.Inbox.PendingCount);
        Assert.Empty(b.Slots[1].Paths);
    }

    /// <summary>错名、错密码、篡改、地址替换、旧帧及不合格的路径不能进入专属端口验证.</summary>
    [Fact]
    public void AuthenticatesBothAddressesAndRejectsStaleOrIneligiblePaths()
    {
        var key = NetworkCredential.Derive("test-net", "LongTestSecret!7");
        var other = NetworkCredential.Derive("test-net", "WrongTestSecret!7");
        var wrongNetwork = NetworkCredential.Derive("test-net-2", "LongTestSecret!7");
        var id = Guid.NewGuid();
        const long now = 23000;
        var packet = PeerInvitation.Create(key, id, A, B, now);
        Assert.Equal(id, PeerInvitation.Open(key, packet, A, B, now));
        Assert.Equal(Guid.Empty, PeerInvitation.Open(other, packet, A, B, now));
        Assert.Equal(Guid.Empty, PeerInvitation.Open(wrongNetwork, packet, A, B, now));
        Assert.Equal(Guid.Empty, PeerInvitation.Open(key, packet, C, B, now));
        Assert.Equal(Guid.Empty, PeerInvitation.Open(key, packet, A, C, now));
        Assert.Equal(Guid.Empty, PeerInvitation.Open(key, packet, A, B, now + 61));
        Assert.Equal(Guid.Empty, PeerInvitation.Open(key, packet, A, B, now - 61));
        Assert.Equal(Guid.Empty, PeerInvitation.Open(key, packet.AsSpan(1), A, B, now));
        packet[^1] ^= 1;
        Assert.Equal(Guid.Empty, PeerInvitation.Open(key, packet, A, B, now));
        var path = Simple(A, B, "Server");
        Assert.True(PeerInvitation.Eligible(path));
        Assert.Equal(PeerPath.SimplePort(A, B), PeerPath.SimplePort(B, A));
        Assert.False(PeerInvitation.Eligible(path with { ExpectedId = id }));
        Assert.False(PeerInvitation.Eligible(path with { Path = "manual" }));
        Assert.False(PeerInvitation.Eligible(path with { Advertise = "8.8.8.8:41001" }));
        Assert.False(PeerInvitation.Eligible(path with { Bind = $"{A}:60000" }));
    }

    /// <summary>伪包不占用临时连接. 有效邀请缺少专属端口双向确认也不能保存, 关闭和重放不复活旧任务.</summary>
    [Fact]
    public async Task NoWritesForWrongKeyReplayNoProofOrRevokedDiscovery()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        await using var b = new Node(B, key);
        await b.StartAsync();
        var id = Guid.NewGuid();
        using var source = new UdpClient(new IPEndPoint(A, 0));
        var target = new IPEndPoint(B, PeerInvitation.Port);
        var packet = PeerInvitation.Create(
            b.Main.InvitationKey!,
            id,
            A,
            B,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        );
        async Task Deliver(byte[] buffer)
        {
            await source.SendAsync(buffer, target);
            await b.Inbox.Ready!.WaitAsync(TimeSpan.FromSeconds(2));
            await b.Inbox.ProcessAsync();
        }
        await Deliver(new byte[PeerInvitation.Size]);
        await Deliver(
            PeerInvitation.Create(
                RandomNumberGenerator.GetBytes(32),
                id,
                A,
                B,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            )
        );
        Assert.Equal(0, b.Inbox.PendingCount);
        await Deliver(packet);
        Assert.Equal(1, b.Inbox.PendingCount);
        Assert.Empty(b.Main.Paths);
        Assert.False(b.Main.IsLive);
        await b.DiscoveryAsync(false);
        Assert.Null(b.Inbox.Ready);
        Assert.Equal(0, b.Inbox.PendingCount);
        await b.DiscoveryAsync(true);
        await Deliver(packet);
        Assert.Equal(0, b.Inbox.PendingCount);
        await Deliver(
            PeerInvitation.Create(
                b.Main.InvitationKey!,
                id,
                A,
                B,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            )
        );
        Assert.Equal(1, b.Inbox.PendingCount);
        await PumpAsync(() => b.Inbox.PendingCount == 0, b);
        Assert.Empty(b.Store.Load());
        Assert.False(File.Exists(b.PeerFile));
    }

    /// <summary>重复凭据不猜槽位, 监听冲突保留原发现和测量, 关闭不会占用已有程序端口.</summary>
    [Fact]
    public async Task DuplicateNetworksOrOccupiedPortCannotHijackBindings()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        await using var duplicate = new Node(B, key, second: key);
        await duplicate.StartAsync();
        Assert.Null(duplicate.Inbox.Ready);
        Assert.All(duplicate.Slots, slot => Assert.NotNull(slot.Status.InvitationError));
        using var occupied = new UdpClient(new IPEndPoint(B, PeerInvitation.Port));
        await duplicate.DiscoveryAsync(false);
        Assert.Contains(PeerInvitation.Port.ToString(), duplicate.Slots[1].Status.InvitationError);
        Assert.True(duplicate.Slots[1].Status.DiscoveryEnabled);
        Assert.Null(duplicate.Main.Status.InvitationError);
        Assert.Empty(duplicate.Store.Load());
    }

    /// <summary>真实固定端口收到同网报告也必须匹配邀请中的 GUID 和本次发现许可.</summary>
    /// <param name="consent">对方同意时故意使用错误的邀请身份, 否则使用正确身份但关闭其发现.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RequiresMatchingDeviceAndDiscoveryConsent(bool consent)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var actual = Guid.NewGuid();
        await using var b = new Node(B, key);
        await b.StartAsync();
        await using var peer = new LivePreview(actual);
        peer.SetDiscovery(consent);
        await peer.ApplyAsync([Simple(A, B, "Server")], key, false, new(), () => { });
        await DeliverAsync(b, A, b.Main, consent ? Guid.NewGuid() : actual);
        Assert.Equal(1, b.Inbox.PendingCount);
        await PumpAsync(() => b.Inbox.PendingCount == 0, b);
        Assert.False(File.Exists(b.PeerFile));
        Assert.Empty(b.Main.Paths);
        Assert.False(b.Main.IsLive);
    }

    /// <summary>已经收到邀请后磁盘配置发生变化, 提升必须失败并释放预绑定, 文件不被覆盖.</summary>
    [Fact]
    public async Task DoesNotOverwriteDamagedConfigurationOrLeaveAHalfOpenPath()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var id = Guid.NewGuid();
        await using var b = new Node(B, key);
        await b.StartAsync();
        await using var peer = new LivePreview(id);
        peer.SetDiscovery(true);
        var ab = Simple(A, B, "Server");
        await peer.ApplyAsync([ab], key, false, new(), () => { });
        await DeliverAsync(b, A, b.Main, id);
        Assert.Equal(1, b.Inbox.PendingCount);
        PrivateFileStore.Write(b.PeerFile, false, file => file.Write("broken"u8));
        await PumpAsync(() => b.Inbox.PendingCount == 0, b);
        Assert.Equal("broken", File.ReadAllText(b.PeerFile));
        Assert.NotNull(b.Main.Status.InvitationError);
        Assert.Empty(b.Main.Paths);
        Assert.False(b.Main.IsLive);
        using var released = new UdpClient(PeerPath.Parse(ab.Peer));
    }

    /// <summary>Windows 只读占用阻止原子替换, 即便专属端口已认证, 也不能保留半条记录.</summary>
    [Fact]
    public async Task RefusedAtomicReplaceRollsBackPreboundSocket()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var key = RandomNumberGenerator.GetBytes(32);
        var id = Guid.NewGuid();
        await using var b = new Node(B, key);
        b.Store.Save([]);
        await b.StartAsync();
        using var guard = File.OpenRead(b.PeerFile);
        await using var peer = new LivePreview(id);
        peer.SetDiscovery(true);
        var ab = Simple(A, B, "Server");
        await peer.ApplyAsync([ab], key, false, new(), () => { });
        await DeliverAsync(b, A, b.Main, id);
        Assert.Equal(1, b.Inbox.PendingCount);
        await PumpAsync(() => b.Inbox.PendingCount == 0, b);
        Assert.Equal("[]", File.ReadAllText(b.PeerFile));
        Assert.NotNull(b.Main.Status.InvitationError);
        Assert.Empty(b.Main.Paths);
        Assert.False(b.Main.IsLive);
        using var released = new UdpClient(PeerPath.Parse(ab.Peer));
    }

    /// <summary>同一入口按槽限制并发, 即使第一槽临时握手已满也不占用第二槽预算.</summary>
    [Fact]
    public async Task BoundsPendingProbesPerNetworkAndCancelsOnlyTheRevokedSlot()
    {
        await using var b = new Node(
            B,
            RandomNumberGenerator.GetBytes(32),
            RandomNumberGenerator.GetBytes(32)
        );
        await b.StartAsync();
        for (int i = 0; i < 10; i++)
            await DeliverAsync(b, IPAddress.Parse($"127.51.1.{31 + i}"), b.Main, Guid.NewGuid());
        Assert.Equal(8, b.Inbox.PendingCount);
        await DeliverAsync(b, A, b.Slots[1], Guid.NewGuid());
        Assert.Equal(9, b.Inbox.PendingCount);
        await b.DiscoveryAsync(false);
        Assert.Equal(1, b.Inbox.PendingCount);
        Assert.All(b.Slots, slot => Assert.Empty(slot.Paths));
        Assert.False(File.Exists(b.PeerFile));
    }

    /// <summary>撤销超过容量时仍能删除, 不因历史过长而重新允许未知设备. 退出只清本槽.</summary>
    [Fact]
    public async Task ExcessRemovalHistoryFailsClosedUntilNetworkReplacement()
    {
        await using var b = new Node(B, RandomNumberGenerator.GetBytes(32));
        var bc = Simple(B, C, "HK");
        b.Store.Write(
            new([bc], Enumerable.Range(0, 128).Select(_ => Guid.NewGuid().ToString("N")).ToArray())
        );
        await b.StartAsync();
        await b.EditAsync([]);
        var state = b.Store.Read();
        Assert.Empty(state.Paths);
        Assert.Equal("*", Assert.Single(state.Removed));
        Assert.Null(b.Main.BeginInvitation(b.Main.Reverse(B, A), Guid.NewGuid()));
        Assert.Null(
            await b.Main.UpdateNetworkAsync(
                Encoding.ASCII.GetBytes($"L{b.Main.Status.NetworkRevision:N}")
            )
        );
        await b.Inbox.RefreshAsync(b.Main);
        Assert.Empty(b.Store.Read().Removed);
        Assert.False(b.Main.Status.NetworkConfigured);
        Assert.Null(b.Inbox.Ready);
    }

    /// <summary>按指定网络生成一次真实回环邀请, 串行等待接收一次.</summary>
    /// <param name="node">接收后台.</param>
    /// <param name="from">回环发送源.</param>
    /// <param name="slot">邀请使用的网络.</param>
    /// <param name="id">邀请身份.</param>
    private static async Task DeliverAsync(Node node, IPAddress from, NetworkSlot slot, Guid id)
    {
        using var sender = new UdpClient(new IPEndPoint(from, 0));
        var packet = PeerInvitation.Create(
            slot.InvitationKey!,
            id,
            from,
            B,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        );
        await sender.SendAsync(packet, new IPEndPoint(B, PeerInvitation.Port));
        await node.Inbox.Ready!.WaitAsync(TimeSpan.FromSeconds(2));
        await node.Inbox.ProcessAsync();
    }

    /// <summary>驱动隔离后台的同一串行接口, 不在收包回调直接提交.</summary>
    /// <param name="done">达成预期状态.</param>
    /// <param name="nodes">参与模拟的后台.</param>
    /// <returns>预期状态已达成.</returns>
    private static async Task PumpAsync(Func<bool> done, params Node[] nodes)
    {
        var until = PeerLink.Now + 10_000_000;
        while (!done())
        {
            foreach (var node in nodes)
            {
                if (node.Inbox.Ready?.IsCompleted == true)
                    await node.Inbox.ProcessAsync();
                foreach (var slot in node.Slots)
                    slot.Tick();
            }
            Assert.True(
                PeerLink.Now < until,
                string.Join(
                    " | ",
                    nodes.Select(n =>
                        $"{n.Main.Paths.Length} paths, {n.Inbox.PendingCount} pending, {n.Main.Status.Suggestions?.Length} suggestions, {n.Main.Status.InvitationError}, names={n.Main.Status.DeviceNames?.Count}, labels={n.Main.Status.Suggestions?.Count(s => s.DeviceName is not null)}"
                    )
                )
            );
            await Task.Delay(25);
        }
    }

    /// <summary>每个模拟后台独享私有目录、随机设备和真实回环监听.</summary>
    private sealed class Node : IAsyncDisposable
    {
        private readonly string _directory = Path.Combine(
            AppContext.BaseDirectory,
            "invitation-" + Guid.NewGuid().ToString("N")
        );
        private readonly IPAddress _address;
        private readonly int _count;

        /// <summary>本机的独立网络.</summary>
        internal NetworkSlot[] Slots { get; private set; } = [];

        /// <summary>当前操作的第一槽.</summary>
        internal NetworkSlot Main => Slots[0];

        /// <summary>当前后台唯一入口.</summary>
        internal InvitationInbox Inbox { get; private set; } = null!;

        /// <summary>测试目录内的第一槽存储.</summary>
        internal PeerStore Store => new(Path.Combine(_directory, "Config"));

        /// <summary>第一槽私有配置路径.</summary>
        internal string PeerFile => Path.Combine(_directory, "Config", "peers-1.json");

        /// <summary>跨重启保留的测试设备标识.</summary>
        internal Guid Id => Store.Device();

        /// <summary>所有正式路径双向都有可用预览.</summary>
        internal bool Connected =>
            Main.IsLive && Main.Status.Preview!.Directions.All(d => d.SelectedPath is not null);

        /// <summary>建立独立测试目录, 所有已配置网络默认明确启用发现.</summary>
        /// <param name="address">回环地址.</param>
        /// <param name="key">第一槽派生值.</param>
        /// <param name="second">可选第二槽派生值.</param>
        internal Node(IPAddress address, byte[] key, byte[]? second = null)
        {
            _address = address;
            _count = second is null ? 1 : 2;
            for (int i = 1; i <= _count; i++)
            {
                NetworkCredential.Save(
                    NetworkCredential.FilePath(_directory, i),
                    i == 1 ? key : second!,
                    false
                );
                new PeerStore(Path.Combine(_directory, "Config"), i).SaveDiscovery(true);
            }
        }

        /// <summary>从本机测试配置启动各槽及共享入口.</summary>
        /// <param name="loopbackGateway">可选的专口模拟网关, 用于隔离回环测试.</param>
        /// <param name="busyPort">本组回环实例保留的冲突端口.</param>
        internal async Task StartAsync(IPAddress? loopbackGateway = null, int? busyPort = null)
        {
            Slots = Enumerable
                .Range(1, _count)
                .Select(i => new NetworkSlot(i, Id, () => Slots, _directory, loopbackGateway))
                .ToArray();
            foreach (var slot in Slots)
                await slot.StartAsync(new(true), new(MinSamples: 2, IntervalMs: 200));
            Inbox = new(Slots, _address, busyPort);
            await Inbox.RefreshAsync();
        }

        /// <summary>释放全部会话后从磁盘恢复.</summary>
        /// <param name="gateway">仅本组回环网关.</param>
        /// <param name="busyPort">本组占用的测试共享端口.</param>
        internal async Task RestartAsync(IPAddress? gateway = null, int? busyPort = null)
        {
            await CloseAsync();
            await StartAsync(gateway, busyPort);
        }

        /// <summary>通过后台开关命令切换发现.</summary>
        internal Task DiscoveryAsync(bool enabled) =>
            ChangeAsync((byte)'D', enabled ? "01"u8.ToArray() : "10"u8.ToArray());

        /// <summary>通过同一控制协议开关推荐自动添加.</summary>
        /// <param name="enabled">新许可.</param>
        /// <returns>后台已确认.</returns>
        internal Task AutoAddAsync(bool enabled) =>
            ChangeAsync((byte)'T', enabled ? "01"u8.ToArray() : "10"u8.ToArray());

        /// <summary>使用完整路径比较更新第一槽.</summary>
        internal Task EditAsync(PeerPath[] paths) =>
            ChangeAsync(
                (byte)'P',
                JsonSerializer.SerializeToUtf8Bytes(
                    new PathUpdate(Main.Paths, paths),
                    VelaJson.Default.PathUpdate
                )
            );

        /// <summary>按后台管理顺序提交带版本号的更新并刷新监听.</summary>
        internal async Task ChangeAsync(byte command, byte[] body)
        {
            if (command is (byte)'P' or (byte)'A')
                await Inbox.ReleaseSuggestionsAsync(Main);
            Assert.Null(
                await Main.UpdateNetworkAsync(
                    [
                        command,
                        .. Encoding.ASCII.GetBytes(Main.Status.NetworkRevision.ToString("N")),
                        .. body,
                    ],
                    Inbox.ReleaseListener
                )
            );
            if (command != 'M')
                await Inbox.RefreshAsync(command == 'T' ? null : Main);
        }

        /// <summary>先取消临时握手再关闭正式会话.</summary>
        private async Task CloseAsync()
        {
            if (Inbox is not null)
                await Inbox.DisposeAsync();
            foreach (var slot in Slots)
                await slot.DisposeAsync();
        }

        /// <summary>清理本次创建的独立测试目录.</summary>
        public async ValueTask DisposeAsync()
        {
            await CloseAsync();
            Directory.Delete(_directory, true);
        }
    }
}
