using Vela.Core;

namespace Vela.Cli;

/// <summary>一条已协商 TCP 连接的收发区. 复用现有发现和签名共享编码, 不接触路径配置或推荐决策.</summary>
/// <param name="identity">当前网络的签名身份.</param>
/// <param name="peer">直连已登记的对端.</param>
/// <param name="clock">对端当前启动时钟.</param>
/// <param name="segment">本条连接的共同标记.</param>
/// <param name="sync">所属路径锁.</param>
/// <param name="introductions">对端已在本轮签名名称帧中声明支持公钥介绍.</param>
internal sealed class TcpDiscovery(
    RoamingStore identity,
    RoamingPeer peer,
    Guid clock,
    Guid segment,
    Lock sync,
    bool introductions = false
)
{
    private const int Region = 2 + 22 * 7;
    internal const int Size = 2 * Region;
    private readonly LinkSharing _sharing = new();
    private readonly byte[] _incoming = new byte[Size + 12];
    private readonly Guid _node = LinkReading.NodeId(peer, clock);
    private bool _received;
    private int _age = 6;
    private long _epoch;
    private long _receivedEpoch;

    /// <summary>仅本轮许可下复用的发现会话.</summary>
    internal Discovery Discovery { get; } = new(reliable: true, introductions: introductions);

    /// <summary>双方协商短有效期时共同加快刷新. 名称和队列变化不单独缩短一端的节拍.</summary>
    internal int Interval => _age <= 2 || _sharing.ShortAge ? 600 : 1000;

    /// <summary>撤销本条连接的发现和在途读数.</summary>
    internal void Clear()
    {
        Discovery.Update(false, []);
        ResetSharing(false);
    }

    /// <summary>策略变化后旧读数失效. 仍在同一连接时可发匿名撤回.</summary>
    /// <param name="withdraw">是否发送原链路的撤回.</param>
    internal void ResetSharing(bool withdraw = true)
    {
        _sharing.Clear(withdraw);
        Discovery.WithdrawReading(default);
        _epoch++;
    }

    /// <summary>仅向当前已登记接收者发送本机直连读数.</summary>
    /// <param name="recipient">本轮与接收方之间的测量.</param>
    /// <param name="local">本网络的本地测量.</param>
    /// <param name="now">本机单调时刻.</param>
    /// <param name="maxAge">策略有效期秒数.</param>
    internal void Share(
        LinkReading recipient,
        ReadOnlySpan<LinkReading> local,
        long now,
        int maxAge
    )
    {
        _age = maxAge;
        if (recipient.Node == _node && recipient.Segment == segment)
            _sharing.Update(_node, local, now, maxAge);
        else
            _sharing.Clear(true);
    }

    /// <summary>只输出已验证的往返时间. 远端报告不作为本地新测量发送.</summary>
    /// <param name="at">本次测量完成时刻.</param>
    /// <param name="rtt">签名回程微秒数.</param>
    /// <param name="policy">当前策略.</param>
    /// <param name="reports">接收本连接有效的远端报告.</param>
    /// <returns>真实 TCP 读数, 无丢包和抖动.</returns>
    internal LinkReading Reading(long at, long rtt, RoutePolicy policy, List<LinkReading>? reports)
    {
        _age = policy.MaxAgeSeconds;
        _sharing.Collect(reports, PeerLink.Now, policy);
        return new(_node, segment, (ushort)Math.Round(rtt / 100d), 0, 1, 0, at);
    }

    /// <summary>固定长度的认证回复内捎带发现及共享区, 匿名读数的签名也绑定本轮挑战.</summary>
    /// <param name="payload">已清零的独占发送区.</param>
    /// <param name="nonce">本轮签名挑战.</param>
    internal void Write(Span<byte> payload, ReadOnlySpan<byte> nonce)
    {
        lock (sync)
        {
            if (!Discovery.Sharing)
                return;
            Discovery.Write(payload[..Region]);
            Span<byte> frame = stackalloc byte[128 + Region];
            frame.Clear();
            nonce.CopyTo(frame);
            frame[128] = 1;
            _sharing.Write(frame, identity, PeerLink.Now, _age, Discovery.HasOffers);
            frame[128..].CopyTo(payload[Region..]);
        }
    }

    /// <summary>仅暂存已验签的控制区, 直到完整挑战循环完成才可消费.</summary>
    /// <param name="payload">已解密的固定载荷.</param>
    /// <param name="nonce">对方本轮挑战.</param>
    internal void Receive(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> nonce)
    {
        lock (sync)
        {
            payload.CopyTo(_incoming);
            nonce.CopyTo(_incoming.AsSpan(Size));
            _receivedEpoch = _epoch;
            _received = true;
        }
    }

    /// <summary>完整认证并选中本连接后, 在路径锁内提交一次新报告.</summary>
    /// <param name="now">测量完成时刻.</param>
    /// <param name="rtt">本次实测往返微秒.</param>
    /// <returns>交给网络管理器的同网事件.</returns>
    internal Discovery.Signal? Commit(long now, long rtt)
    {
        if (!_received)
            return null;
        _received = false;
        var signal = Discovery.Read(_incoming.AsSpan(0, Region));
        if (Discovery.Sharing && _receivedEpoch == _epoch && _incoming[Region + 1] != 0)
        {
            Span<byte> frame = stackalloc byte[128 + Region];
            frame.Clear();
            _incoming.AsSpan(Size).CopyTo(frame);
            _incoming.AsSpan(Region, Region).CopyTo(frame[128..]);
            _sharing.Read(frame, peer.PublicKey, now, now - rtt, _age, Discovery);
        }
        return signal;
    }
}
