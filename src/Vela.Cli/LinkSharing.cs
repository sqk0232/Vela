using System.Security.Cryptography;
using Vela.Core;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Vela.Cli;

/// <summary>仅表示本机实际接收的一个方向. 线上不含明文设备号, 端点, 名称或绝对时钟.</summary>
/// <param name="Node">对端在本网络本次启动中的身份摘要.</param>
/// <param name="Segment">双方随机会话号共同派生的 96 位链路标记.</param>
/// <param name="Rtt">往返时间, 单位 0.1 毫秒.</param>
/// <param name="Jitter">入向抖动, 单位 0.1 毫秒.</param>
/// <param name="Samples">入向窗口大小, 零表示撤回.</param>
/// <param name="Lost">入向缺失样本数.</param>
/// <param name="At">本机单调微秒轴上的保守测量时刻.</param>
internal readonly record struct LinkReading(
    Guid Node,
    Guid Segment,
    ushort Rtt,
    ushort Jitter,
    byte Samples,
    byte Lost,
    long At
)
{
    /// <summary>单条签名报告绑定的候选标记, 不作为身份验证证据.</summary>
    internal Guid Target { get; init; }

    /// <summary>一个样本只表示 TCP 签名往返. UDP 共享必须有至少两个实际收到的样本.</summary>
    internal bool Tcp => Samples == 1;

    /// <summary>所有协议按同一公钥、设备和启动时钟关联节点.</summary>
    /// <param name="peer">登记身份.</param>
    /// <param name="clock">签名或质量握手核对的对端时钟.</param>
    /// <returns>本次启动独有的匿名节点号.</returns>
    internal static Guid NodeId(RoamingPeer peer, Guid clock)
    {
        Span<byte> identity = stackalloc byte[32 + 91];
        Span<byte> hash = stackalloc byte[32];
        peer.Device.TryWriteBytes(identity);
        clock.TryWriteBytes(identity[16..]);
        peer.PublicKey.CopyTo(identity[32..]);
        SHA256.HashData(identity, hash);
        return new(hash[..16]);
    }

    /// <summary>关联同一介绍者的已授权设备与原始端点. 签名区剩余 15 字节, 旧版只读原记录.</summary>
    /// <param name="device">被推荐设备标识.</param>
    /// <param name="endpoint">介绍者的直接路径.</param>
    /// <returns>用于标注来源读数的摘要, 不允许用于建连.</returns>
    internal static Guid TargetId(Guid device, string endpoint)
    {
        Span<byte> data = stackalloc byte[22];
        device.TryWriteBytes(data);
        var address = PeerPath.Parse(endpoint);
        address.Address.TryWriteBytes(data[16..], out _);
        WriteUInt16LittleEndian(data[20..], (ushort)address.Port);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        hash[15] = 0;
        return new(hash[..16]);
    }

    /// <summary>由接收端给出对应方向的实测值, 不估算绝对单向延时或生成评分.</summary>
    internal Candidate Candidate(string path, double rttMs) =>
        Tcp
            ? new(path, null, null, null, 1, null, "tcp", Rtt / 10d)
            : new(path, null, Jitter / 10d, 100d * Lost / Samples, Samples, null, "ready", rttMs);
}

/// <summary>每条授权会话独立维护的单跳增量. 只写本机读数, 不把收到的数据加入待发集合.</summary>
internal sealed class LinkSharing
{
    // 一个 VDN1 扩展占 6 或 7 条零端口记录. 旧端会忽略未知事件, 不会当作可访问端点.
    private const int Header = 130;
    private const int Entry = 35;
    private const int Limit = 7;
    private static ReadOnlySpan<byte> Prefix => "VDN1\x09"u8;
    private readonly Dictionary<Guid, LinkReading> _local = [];
    private readonly Dictionary<Guid, (LinkReading Reading, long Sent)> _sent = [];
    private readonly Dictionary<Guid, LinkReading> _received = [];
    private long _sendAfter;
    private long _readAfter;
    private int _peerAge = 6;
    private bool _single;
    private long _negotiateAfter;
    private int _batch;

    /// <summary>接收方要求短于默认发送周期的刷新.</summary>
    internal bool ShortAge => _peerAge <= 2;

    /// <summary>在同一时效约束下提取已验证读数, TCP 不借用 UDP 样本阈值.</summary>
    /// <param name="reports">接收读数的列表.</param>
    /// <param name="now">当前单调时刻.</param>
    /// <param name="policy">本机当前测量策略.</param>
    internal void Collect(List<LinkReading>? reports, long now, RoutePolicy policy)
    {
        if (reports is null)
            return;
        foreach (var item in _received.Values)
            if (
                (item.Tcp || item.Samples >= Math.Max(2, policy.MinSamples))
                && now - item.At < Lifetime(policy.MaxAgeSeconds)
            )
                reports.Add(item);
    }

    /// <summary>本会话已验签读数. 只能在所属路径锁内复制.</summary>
    internal Dictionary<Guid, LinkReading>.ValueCollection Received => _received.Values;

    /// <summary>撤销授权或断线时清空所有读数. 仅本机编辑保留收件人已知的匿名编号, 用于发送撤回.</summary>
    internal void Clear(bool withdraw = false)
    {
        _local.Clear();
        if (withdraw)
        {
            foreach (var (id, old) in _sent)
                _sent[id] = (new(old.Reading.Node, id, 0, 0, 0, 0, 0), 0);
        }
        else
        {
            _sent.Clear();
            _peerAge = 6;
            _single = false;
            _negotiateAfter = 0;
        }
        _received.Clear();
    }

    /// <summary>已知对端发生变化时即时丢弃原有读数. 每个网络最多八条授权路径.</summary>
    /// <param name="recipient">本次接收设备.</param>
    /// <param name="local">仅本机已认证且同意共享的直接测量.</param>
    /// <param name="now">单调微秒.</param>
    /// <param name="maxAge">本地测量有效期, 秒.</param>
    internal void Update(Guid recipient, ReadOnlySpan<LinkReading> local, long now, int maxAge)
    {
        _local.Clear();
        foreach (var item in local)
            if (item.Node != default && item.Node != recipient && _local.Count < Limit)
                _local[item.Segment] = item;
        foreach (var (id, item) in _received)
            if (!Known(item.Node) || now - item.At >= Lifetime(maxAge))
                _received.Remove(id);
    }

    /// <summary>允许在本机对照的当前网络直连身份, 不接受第三方介绍的身份.</summary>
    private bool Known(Guid node)
    {
        foreach (var item in _local.Values)
            if (item.Node == node)
                return true;
        return false;
    }

    /// <summary>有效期遵循更严格的本地策略, 最长六秒.</summary>
    internal static long Lifetime(int maxAge) => Math.Min(6, maxAge) * 1_000_000L;

    /// <summary>优先发送撤回, 其次按最久未发排序. 未变化读数只在确有新测量后刷新.</summary>
    private int Select(Span<LinkReading> selected, long now, int maxAge)
    {
        var lifetime = Lifetime(Math.Min(maxAge, _peerAge));
        var refresh = lifetime == 1_000_000 ? 400_000 : lifetime / 2;
        int count = 0;
        foreach (var (segment, old) in _sent)
        {
            if (_local.ContainsKey(segment))
                continue;
            selected[count++] = new(old.Reading.Node, segment, 0, 0, 0, 0, now);
            _sent.Remove(segment);
            if (count == selected.Length)
                return count;
        }
        while (count < selected.Length)
        {
            long earliest = long.MaxValue;
            LinkReading next = default;
            foreach (var item in _local.Values)
            {
                var (previous, sent) = _sent.GetValueOrDefault(item.Segment);
                if (sent >= earliest || item.At <= previous.At || now - item.At >= lifetime)
                    continue;
                if (
                    previous.Samples != 0
                    && now - sent < refresh
                    && Math.Abs(item.Rtt - previous.Rtt) < 10
                    && Math.Abs(item.Jitter - previous.Jitter) < 10
                    && Math.Abs(
                        100d * item.Lost / item.Samples - 100d * previous.Lost / previous.Samples
                    ) < 1
                )
                    continue;
                earliest = sent;
                next = item;
            }
            if (next == default)
                break;
            selected[count++] = next;
            _sent[next.Segment] = (next, now);
        }
        return count;
    }

    /// <summary>空闲发现区最多每 400 毫秒捎带两条. 同时签署本次双向会话, 序号和回执, 防止同网重封.</summary>
    /// <param name="frame">本次已填好质量头的完整明文缓冲.</param>
    /// <param name="store">当前网络签名身份.</param>
    /// <param name="now">发送时刻, 单调微秒.</param>
    /// <param name="maxAge">测量有效期, 秒.</param>
    /// <param name="offers">当前会话是否有单跳推荐, 允许单邻居接收方声明刷新时限.</param>
    internal void Write(
        Span<byte> frame,
        RoamingStore store,
        long now,
        int maxAge,
        bool offers = false
    )
    {
        if (now < _sendAfter || frame[129] != 0)
            return;
        Span<LinkReading> selected = stackalloc LinkReading[2];
        // 单邻居接收方逐个获得带标记的报告. 其他接收者保留双条吞吐, 间隔发送单条以便关联新推荐.
        var tagged =
            _single
            || _local.Count > 1
                && (
                    ShortAge || maxAge <= 2
                        ? _sent.Count < _local.Count
                            && _local.Values.First().Node != _local.Values.Last().Node
                        : _batch % 4 == 3
                );
        var count = Select(tagged ? selected[..1] : selected, now, maxAge);
        if (count == 0)
        {
            if (!offers || _local.Count != 0 || now < _negotiateAfter)
                return;
            _negotiateAfter = now + 3_000_000;
        }
        else
            _batch++;
        _sendAfter = now + 400_000;
        frame[129] = (byte)(5 + count);
        Span<byte> buffer = stackalloc byte[Header + 140];
        var signed = buffer[..(Header + frame[129] * 20)];
        signed.Clear();
        frame[..Header].CopyTo(signed);
        var data = signed[Header..];
        Prefix.CopyTo(data);
        // 5 条零端口记录只传签名时限, 旧端会忽略. 无权创建推荐或读数.
        if (count == 0)
            data[5] = 1;
        for (var i = 0; i < count; i++)
        {
            var dest = data.Slice(5 + i * Entry, Entry);
            var item = selected[i];
            item.Node.TryWriteBytes(dest);
            item.Segment.TryWriteBytes(dest[16..]);
            WriteUInt16LittleEndian(dest[28..], item.Rtt);
            WriteUInt16LittleEndian(dest[30..], item.Jitter);
            dest[32] = item.Samples;
            dest[33] = item.Lost;
            dest[34] = (byte)((now - item.At + 49_999) / 50_000);
        }
        if (count == 1)
        {
            Span<byte> target = stackalloc byte[16];
            selected[0].Target.TryWriteBytes(target);
            target[..15].CopyTo(data[40..55]);
        }
        // 低半字节声明接收时限, 高半字节回显已采纳的对端时限. 双方可独立放宽或收紧策略.
        data[^65] = (byte)((_peerAge << 4) | Math.Min(6, maxAge));
        store.Sign(signed[..^64], signed[^64..]);
        for (var i = 0; i < frame[129]; i++)
            data.Slice(i * 20, 20).CopyTo(frame[(Header + i * 22)..]);
    }

    /// <summary>识别保留扩展, 不让未验签的字节走名称或邀请分支.</summary>
    internal static bool IsExtension(ReadOnlySpan<byte> body) =>
        body.Length >= 7 && body[1] > 0 && body[2..7].SequenceEqual(Prefix);

    /// <summary>只在外层通过双向认证及新鲜回执后处理. 全帧验证通过才更新, 撤回不要求原目标仍在线.</summary>
    /// <param name="frame">经认证的质量帧明文.</param>
    /// <param name="key">本对端已登记的签名公钥.</param>
    /// <param name="now">本地单调微秒.</param>
    /// <param name="confirmed">基于回执的远端发包单调时刻下界, 已计入签名帧内的回报等待.</param>
    /// <param name="maxAge">允许的最长年龄, 秒.</param>
    /// <param name="offers">仅用来标注当前介绍者已经发来的有效推荐.</param>
    internal void Read(
        ReadOnlySpan<byte> frame,
        byte[] key,
        long now,
        long confirmed,
        int maxAge,
        Discovery? offers = null
    )
    {
        if (now < _readAfter || frame[129] is not (5 or 6 or 7) || !IsExtension(frame[128..]))
            return;
        _readAfter = now + 150_000;
        Span<byte> buffer = stackalloc byte[Header + 140];
        var signed = buffer[..(Header + frame[129] * 20)];
        frame[..Header].CopyTo(signed);
        var data = signed[Header..];
        for (var i = 0; i < frame[129]; i++)
        {
            var record = frame.Slice(Header + i * 22, 22);
            if (ReadUInt16LittleEndian(record[20..]) != 0)
                return;
            record[..20].CopyTo(data[(i * 20)..]);
        }
        var requested = data[^65] & 15;
        var echoed = data[^65] >> 4;
        if (requested is < 1 or > 6 || echoed is < 1 or > 6 || !RoamingStore.Verify(key, signed))
            return;
        Span<LinkReading> updates = stackalloc LinkReading[2];
        int count = frame[129] - 5;
        if (count == 0)
        {
            if (data[5] == 1)
            {
                _single = true;
                _peerAge = requested;
            }
            return;
        }
        Span<byte> segment = stackalloc byte[16];
        segment.Clear();
        for (var i = 0; i < count; i++)
        {
            var record = data.Slice(5 + i * Entry, Entry);
            record[16..28].CopyTo(segment);
            var item = new LinkReading(
                new(record[..16]),
                new(segment),
                ReadUInt16LittleEndian(record[28..]),
                ReadUInt16LittleEndian(record[30..]),
                record[32],
                record[33],
                confirmed - record[34] * 50_000L
            );
            if (
                item.Node == default
                || item.Segment == default
                || item.Samples > ReceiveWindow.Capacity
                || item.Tcp && (item.Lost != 0 || item.Jitter != 0)
                || item.Samples > 1 && item.Samples - item.Lost < 2
                || item.Samples == 0
                    && (item.Lost != 0 || item.Rtt != 0 || item.Jitter != 0 || record[34] != 0)
                || i > 0 && updates[0].Segment == item.Segment
            )
                return;
            updates[i] = item;
        }
        _peerAge = requested;
        _single = false;
        foreach (var item in updates[..count])
        {
            if (item.Samples == 0)
            {
                _received.Remove(item.Segment);
                offers?.WithdrawReading(item.Segment);
            }
            else if (
                // 短时限端只接纳已按其节奏发送的数据. 首次协商早于完整介绍时不短暂展示旧节奏的读数.
                Math.Min(echoed, requested) <= maxAge
                && now - item.At < Lifetime(maxAge)
            )
            {
                if (
                    Known(item.Node)
                    && (_received.Count < Limit || _received.ContainsKey(item.Segment))
                )
                    _received[item.Segment] = item;
                else if (offers is not null)
                {
                    segment.Clear();
                    if (count == 1)
                        data[40..55].CopyTo(segment);
                    offers.Report(new Guid(segment), item, Lifetime(maxAge));
                }
            }
        }
    }
}
