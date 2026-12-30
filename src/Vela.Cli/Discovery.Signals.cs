using System.Net;
using System.Text;
using Vela.Core;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Vela.Cli;

/// <summary>复用认证质量帧的推荐区. 扩展记录端口全为零, 旧端会忽略, 不能将名字误当作可访问地址.</summary>
internal sealed partial class Discovery
{
    /// <summary>本人名称, 对既有推荐的改名, 定向请求和邀请. 带公钥的事件只用于协商过的签名 TCP 通道.</summary>
    internal enum Kind : byte
    {
        Name = 1,
        Label,
        Request,
        Invite,
        LocalAddress,
        ObservedAddress,
        LanAddress,
        RequestAddress,

        // 9 已由 LinkSharing 的 VDN1 读数扩展占用.
        KeyOffer = 10,
        KeyRequest,
        KeyInvite,
    }

    /// <summary>不包含路由或用户载荷. 带公钥的请求必须与介绍者自己的直连授权完全匹配.</summary>
    /// <param name="Type">消息用途.</param>
    /// <param name="Id">目标设备, 本人声明使用空标识.</param>
    /// <param name="Name">显示名.</param>
    /// <param name="Endpoint">介绍者原授权的固定端点.</param>
    /// <param name="Key">仅签名 TCP 介绍允许传输的目标公钥.</param>
    internal readonly record struct Signal(
        Kind Type,
        Guid Id,
        string? Name = null,
        string? Endpoint = null,
        byte[]? Key = null
    );

    /// <summary>漫游可使用已核实的 UDP 来源或当前设备自报的地址, 不使用 TCP 的临时源端口.</summary>
    /// <param name="type">控制事件类型.</param>
    /// <returns>是否依赖 UDP 专有的地址回程能力.</returns>
    internal static bool AddressHint(Kind type) =>
        type is Kind.LocalAddress or Kind.LanAddress or Kind.ObservedAddress or Kind.RequestAddress;

    private static readonly UTF8Encoding Text = new(false, true);
    private readonly List<(Signal Item, long Until, bool Repeat)> _signals = [];
    private readonly Dictionary<Guid, long> _forwarded = [];
    private readonly Dictionary<Guid, (string? Name, long Until)> _earlyNames = [];
    private string? _localName;
    private string? _remoteName;
    private long _nameDue;

    /// <summary>只登记当前网络自己的显示名. 等待对方同意后才发送, 包括清除旧名的通知.</summary>
    /// <param name="name">空值代表撤销显示名.</param>
    internal void SetName(string? name)
    {
        if (_localName == name)
            return;
        _localName = name;
        _nameDue = 0;
    }

    /// <summary>合并重复消息. 为七个邻居的签名介绍和标签预留空间, 同一来源的邀请至少间隔两秒.</summary>
    /// <param name="signal">已核实的本机事件.</param>
    /// <returns>本次事件已经成功排队.</returns>
    internal bool Queue(Signal signal)
    {
        if (!_enabled || !_consent)
            return false;
        if (
            signal.Type is Kind.KeyOffer or Kind.KeyRequest or Kind.KeyInvite
            && (!Introductions || signal.Key is not { Length: 91 } || signal.Endpoint is null)
        )
            return false;
        if (signal.Type is Kind.Invite or Kind.KeyInvite)
        {
            var now = PeerLink.Now;
            if (_forwarded.GetValueOrDefault(signal.Id) > now)
                return false;
            if (_forwarded.Count >= 7)
                _forwarded.Remove(_forwarded.MinBy(item => item.Value).Key);
            _forwarded[signal.Id] = now + 2_000_000;
        }
        _signals.RemoveAll(entry => entry.Item.Type == signal.Type && entry.Item.Id == signal.Id);
        if (_signals.Count < (Introductions ? 28 : 14))
        {
            var entry = (
                signal,
                PeerLink.Now
                    + (
                        reliable && signal.Type is Kind.Label or Kind.KeyOffer
                            ? 15_000_000
                            : 4_000_000
                    ),
                true
            );
            if (!reliable)
            {
                if (signal.Type == Kind.Label)
                    _signals.Add(entry);
                else
                    _signals.Insert(0, entry);
                return true;
            }
            if (signal.Type is Kind.Request or Kind.Invite or Kind.KeyRequest or Kind.KeyInvite)
                _signals.Insert(0, entry);
            else if (signal.Type is Kind.Label or Kind.KeyOffer)
                _signals.Insert(
                    _signals
                        .TakeWhile(item =>
                            item.Item.Type
                                is Kind.Request
                                    or Kind.Invite
                                    or Kind.KeyRequest
                                    or Kind.KeyInvite
                                    or Kind.KeyOffer
                            || signal.Type == Kind.Label && item.Item.Type == Kind.Label
                        )
                        .Count(),
                    entry
                );
            else
                _signals.Add(entry);
            return true;
        }
        return false;
    }

    /// <summary>一帧一个事件, 名称和公钥分帧传输. 每个记录前 20 字节承载数据, 末两字节保留零端口.</summary>
    /// <param name="frame">清零后的原发现区.</param>
    private void WriteSignal(Span<byte> frame)
    {
        Signal signal;
        var now = PeerLink.Now;
        while (_signals.Count > 0 && _signals[0].Until <= now)
            _signals.RemoveAt(0);
        if (_signals.Count > 0)
        {
            var entry = _signals[0];
            signal = entry.Item;
            _signals.RemoveAt(0);
            if (!reliable && entry.Repeat)
                _signals.Add((signal, entry.Until, false));
        }
        else
        {
            if (reliable || now < _nameDue)
                return;
            signal = new(Kind.Name, Guid.Empty, _localName);
            _nameDue = now + (_nameDue == 0 ? 1_000_000 : 30_000_000);
        }
        // 最多 32 个 UTF-16 码元, 在 UTF-8 中不超过 96 字节.
        Span<byte> data = stackalloc byte[140];
        data.Clear();
        "VDN1"u8.CopyTo(data);
        data[4] = (byte)signal.Type;
        signal.Id.TryWriteBytes(data[5..]);
        if (signal.Endpoint is { } address)
        {
            var endpoint = PeerPath.Parse(address);
            endpoint.Address.TryWriteBytes(data[21..25], out _);
            WriteUInt16LittleEndian(data[25..], (ushort)endpoint.Port);
        }
        if (signal.Key is { } key)
        {
            data[27] = (byte)key.Length;
            key.CopyTo(data[28..]);
        }
        else
            data[27] = (byte)Text.GetBytes(signal.Name.AsSpan(), data[28..]);
        frame[1] = (byte)((28 + data[27] + 19) / 20);
        for (int i = 0; i < frame[1]; i++)
            data.Slice(i * 20, 20).CopyTo(frame[(2 + i * 22)..]);
    }

    /// <summary>只消费认证且前进的报告. 仅签名 TCP 介绍可以附加固定公钥, 改名不能刷新时限.</summary>
    /// <param name="frame">已核对长度和记录数的发现区.</param>
    /// <returns>需交给同一网络内直连管理器的事件.</returns>
    private Signal? ReadSignal(ReadOnlySpan<byte> frame)
    {
        Span<byte> data = stackalloc byte[140];
        if (frame[1] < 2)
            return null;
        for (int i = 0; i < frame[1]; i++)
        {
            var record = frame.Slice(2 + i * 22, 22);
            if (ReadUInt16LittleEndian(record[20..]) != 0)
                return null;
            record[..20].CopyTo(data[(i * 20)..]);
        }
        var type = (Kind)data[4];
        var id = new Guid(data[5..21]);
        if (frame[1] != (28 + data[27] + 19) / 20 || (id == Guid.Empty) != (type == Kind.Name))
            return null;
        if (type is Kind.KeyOffer or Kind.KeyRequest or Kind.KeyInvite)
        {
            if (!Introductions || data[27] != 91)
                return null;
            var address = new IPAddress(data[21..25]);
            var service = ReadUInt16LittleEndian(data[25..]);
            if (service < 1024 || !PeerPath.IsUnicast(address))
                return null;
            var endpoint = new IPEndPoint(address, service).ToString();
            var key = data.Slice(28, 91).ToArray();
            if (type == Kind.KeyRequest)
                return new(type, id, Endpoint: endpoint, Key: key);
            Remember(new(id, endpoint, Requested: type == Kind.KeyInvite, Key: key));
            return null;
        }
        string? name = null;
        if (data[27] != 0)
        {
            try
            {
                name = Text.GetString(data.Slice(28, data[27]));
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
            if (!MachineAlias.Valid(name))
                return null;
        }
        switch (type)
        {
            case Kind.Name when _remoteName != name:
                _remoteName = name;
                return new(type, id, name);
            case Kind.Label when _inbound.TryGetValue(id, out var old):
                _inbound[id] = (old.Item with { Name = name }, old.At);
                break;
            case Kind.Label:
                // 不先创建推荐. 只等同一介绍者的有效端点, 防止丢帧或乱序造成名称永久缺失.
                if (_earlyNames.Count >= 7)
                    _earlyNames.Remove(_earlyNames.MinBy(entry => entry.Value.Until).Key);
                _earlyNames[id] = (name, PeerLink.Now + 4_000_000);
                break;
            case Kind.Request or Kind.RequestAddress when name is null:
                return new(type, id);
            case Kind.LocalAddress or Kind.ObservedAddress or Kind.LanAddress when name is null:
                var candidate = new IPEndPoint(
                    new IPAddress(data[21..25]),
                    ReadUInt16LittleEndian(data[25..])
                );
                if (candidate.Port >= 1024 && PeerPath.IsUnicast(candidate.Address))
                    return new(type, id, Endpoint: candidate.ToString());
                break;
            case Kind.Invite:
                var ip = new IPAddress(data[21..25]);
                var port = ReadUInt16LittleEndian(data[25..]);
                if (port >= 1024 && PeerPath.IsUnicast(ip))
                    Remember(new(id, new IPEndPoint(ip, port).ToString(), name, true));
                break;
        }
        return null;
    }
}
