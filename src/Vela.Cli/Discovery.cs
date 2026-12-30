using System.Net;
using System.Security.Cryptography;
using System.Text;
using Vela.Core;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Vela.Cli;

/// <summary>单跳发现只介绍直接邻居. 仅双向签名并协商支持的 TCP 连接可传递该邻居的固定公钥.</summary>
/// <param name="reliable">有序可靠的连接已有自己的名称协商, 同一事件只发送一次.</param>
/// <param name="introductions">在已签名 TCP 控制区中允许携带设备公钥的介绍.</param>
internal sealed partial class Discovery(bool reliable = false, bool introductions = false)
{
    /// <summary>直接邻居或其推荐的临时标识和固定地址.</summary>
    /// <param name="Id">持久化设备标识.</param>
    /// <param name="Endpoint">原始直连地址.</param>
    /// <param name="Name">直接邻居确认的显示名.</param>
    /// <param name="Requested">对方已明确请求本次验证.</param>
    /// <param name="RecoveryExpired">已保存路径的额外恢复期也已到期, 此后只可读取显示名.</param>
    /// <param name="Target">标记介绍者的签名测量与具体推荐的对应关系.</param>
    /// <param name="Report">仅供推荐列表显示的来源读数.</param>
    /// <param name="Until">来源读数的过期时刻.</param>
    /// <param name="Key">只由签名介绍传递的固定公钥, 不写入状态或直接登记.</param>
    internal readonly record struct Neighbor(
        Guid Id,
        string Endpoint,
        string? Name = null,
        bool Requested = false,
        bool RecoveryExpired = false,
        Guid Target = default,
        LinkReading Report = default,
        long Until = 0,
        byte[]? Key = null
    );

    /// <summary>仅支持新协议的可靠签名通道允许使用设备公钥介绍.</summary>
    internal bool Introductions => reliable && introductions;

    /// <summary>当前双向认证状态. 只有直接邻居可被介绍给其他直连伙伴.</summary>
    /// <param name="Direct">直接相邻的设备标识.</param>
    /// <param name="Consent">其本人是否允许推荐.</param>
    /// <param name="Offers">该邻居发来的单跳推荐, 永不转发.</param>
    /// <param name="Name">同一会话的直连设备显示名.</param>
    internal readonly record struct View(
        Guid Direct,
        bool Consent,
        Neighbor[] Offers,
        string? Name = null
    );

    private bool _enabled;
    private bool _consent;

    /// <summary>每次关闭或替换会话都使旧的临时授权失效.</summary>
    internal long Generation { get; private set; }

    /// <summary>仅当前双向发现同意时允许附加链路读数.</summary>
    internal bool Sharing => _enabled && _consent;

    /// <summary>已有单跳推荐时, 没有其他授权路径的接收者也能协商报告时效.</summary>
    internal bool HasOffers => _inbound.Count > 0;

    /// <summary>使用本次完整签名测量已核实的双方许可和名称.</summary>
    /// <param name="name">已明确允许分享的名称, 空串表示撤回.</param>
    /// <returns>当前别名是否发生变化.</returns>
    internal bool Authorize(string? name)
    {
        _enabled = _consent = true;
        var before = _remoteName;
        _remoteName = string.IsNullOrEmpty(name) ? null : name;
        return before != _remoteName;
    }

    /// <summary>只标注匹配的现有推荐. 收到额外测量不创建或延长推荐.</summary>
    /// <param name="target">同一签名报告中的设备和端点摘要.</param>
    /// <param name="reading">已核验介绍者的实测报告.</param>
    /// <param name="lifetime">本地允许展示的最大时长.</param>
    internal void Report(Guid target, LinkReading reading, long lifetime)
    {
        foreach (var (id, entry) in _inbound)
            if (
                target != default
                    ? entry.Item.Target == target
                    : entry.Item.Report.Segment == reading.Segment
                        && entry.Item.Report.Node == reading.Node
            )
            {
                _inbound[id] = (
                    entry.Item with
                    {
                        Report = reading,
                        Until = reading.At + lifetime,
                    },
                    entry.At
                );
                return;
            }
    }

    /// <summary>撤回只影响读数, 不生成新的介绍.</summary>
    /// <param name="segment">当前来源撤回的链路标记.</param>
    internal void WithdrawReading(Guid segment)
    {
        foreach (var (id, entry) in _inbound)
            if (entry.Item.Report.Segment == segment || segment == default)
                _inbound[id] = (entry.Item with { Report = default, Until = 0 }, entry.At);
    }

    private Neighbor[] _outbound = [];
    private bool _repeat;
    private readonly Dictionary<Guid, (Neighbor Item, long At)> _inbound = [];

    /// <summary>签名介绍和普通推荐分开发送, 关闭时立即清除对方许可和双方待发信息.</summary>
    /// <param name="enabled">本机明确同意.</param>
    /// <param name="offers">可推荐的直接伙伴.</param>
    internal void Update(bool enabled, Neighbor[] offers)
    {
        _enabled = enabled;
        if (enabled && offers.Length > 0)
        {
            // 第一份介绍可能早于对方的双向报告. 仅在下一个质量周期补一次, 不因读取状态重发.
            _repeat = true;
            _outbound = offers
                .Concat(_outbound)
                .DistinctBy(item => item.Id)
                .Where(item => item.Key is null)
                .Take(7)
                .ToArray();
            foreach (var item in offers)
            {
                if (item.Key is not null)
                    Queue(new(Kind.KeyOffer, item.Id, Endpoint: item.Endpoint, Key: item.Key));
                if (item.Name is not null)
                    Queue(new(Kind.Label, item.Id, item.Name));
            }
        }
        if (!enabled)
        {
            Clear();
        }
    }

    /// <summary>会话断开时清空来自该会话的所有信息.</summary>
    internal void Clear()
    {
        Generation++;
        _consent = false;
        _inbound.Clear();
        _earlyNames.Clear();
        _outbound = [];
        _repeat = false;
        _signals.Clear();
        _remoteName = null;
        _nameDue = 0;
        _forwarded.Clear();
    }

    /// <summary>获取直接邻居的本轮意愿及推荐.</summary>
    /// <param name="id">已双向认证的设备标识.</param>
    /// <param name="saved">已保存设备在原认证会话内可额外重试 15 秒并保留名称, 不能恢复过期的添加许可.</param>
    /// <param name="at">可注入单调时刻, 用于边界验证.</param>
    /// <returns>只读视图.</returns>
    internal View Snapshot(Guid id, bool saved = false, long? at = null) =>
        new(
            id,
            _consent,
            _inbound.Count == 0
                ? []
                : _inbound
                    .Values.Where(item => saved || (at ?? PeerLink.Now) - item.At < 60_000_000)
                    .Select(item =>
                        item.Item with
                        {
                            Target = default,
                            Report =
                                (at ?? PeerLink.Now) < item.Item.Until ? item.Item.Report : default,
                            Requested =
                                item.Item.Requested && (at ?? PeerLink.Now) - item.At < 8_000_000,
                            RecoveryExpired = (at ?? PeerLink.Now) - item.At >= 75_000_000,
                        }
                    )
                    .ToArray(),
            _remoteName
        );

    /// <summary>固定长度的加密区, 关闭时不写任何推荐或同意标记.</summary>
    /// <param name="frame">清零后的载荷尾部.</param>
    /// <param name="advancing">回执前进时才可消耗一次性事件. 否则只表明当前许可.</param>
    internal void Write(Span<byte> frame, bool advancing = true)
    {
        if (!_enabled)
        {
            return;
        }
        frame[0] = 1;
        if (!_consent || !advancing)
        {
            return;
        }
        if (_outbound.Length == 0)
        {
            WriteSignal(frame);
            return;
        }
        frame[1] = (byte)_outbound.Length;
        foreach (var item in _outbound)
        {
            item.Id.TryWriteBytes(frame[2..18]);
            var endpoint = PeerPath.Parse(item.Endpoint);
            endpoint.Address.TryWriteBytes(frame[18..22], out _);
            WriteUInt16LittleEndian(frame[22..], (ushort)endpoint.Port);
            frame = frame[22..];
        }
        if (reliable || !_repeat)
            _outbound = [];
        _repeat = false;
    }

    /// <summary>只读取已认证且为新的双向帧, 不解析未获双方授权的推荐.</summary>
    /// <param name="frame">定长认证载荷.</param>
    /// <returns>仅供本机介绍者处理的请求或改名事件.</returns>
    internal Signal? Read(ReadOnlySpan<byte> frame)
    {
        if (
            !_enabled
            || frame.Length < 2
            || frame[0] != 1
            || frame[1] > 7
            || frame.Length < 2 + 22 * frame[1]
        )
        {
            Clear();
            return null;
        }
        _consent = true;
        var count = frame[1];
        if (
            count > 0
            && frame[2..6].SequenceEqual("VDN1"u8)
            && ReadUInt16LittleEndian(frame[22..]) == 0
        )
            return LinkSharing.IsExtension(frame) ? null : ReadSignal(frame);
        for (int i = 0; i < count; i++)
        {
            var id = new Guid(frame[2..18]);
            var endpoint = new IPEndPoint(
                new IPAddress(frame[18..22]),
                ReadUInt16LittleEndian(frame[22..])
            );
            frame = frame[22..];
            if (id == Guid.Empty || endpoint.Port < 1024 || !PeerPath.IsUnicast(endpoint.Address))
            {
                continue;
            }
            Remember(new(id, endpoint.ToString()));
        }
        return null;
    }

    /// <summary>每条链路只保留七个介绍对象. 同一目标的刷新不延长正在验证的请求, 保留现有名称.</summary>
    /// <param name="item">来自本次认证链路的单跳推荐.</param>
    private void Remember(Neighbor item)
    {
        if (_inbound.Count >= 7 && !_inbound.ContainsKey(item.Id))
            _inbound.Remove(_inbound.MinBy(entry => entry.Value.At).Key);
        if (_inbound.TryGetValue(item.Id, out var old) && old.Item.Endpoint == item.Endpoint)
        {
            var age = PeerLink.Now - old.At;
            var sameKey = item.Key.AsSpan().SequenceEqual(old.Item.Key);
            if (
                old.Item.Requested
                && age < 8_000_000
                && sameKey
                && (!item.Requested || item.Key is not null)
            )
                return;
            item = item with
            {
                Name = item.Name ?? old.Item.Name,
                // 同一公钥的普通刷新不能中断在途验证. 过期、换钥后不得复用上次许可.
                Key =
                    sameKey && age < (old.Item.Requested ? 8_000_000 : 60_000_000)
                        ? old.Item.Key
                        : item.Key,
            };
        }
        var now = PeerLink.Now;
        if (_earlyNames.Remove(item.Id, out var early) && early.Until >= now && !item.Requested)
            item = item with { Name = early.Name };
        _inbound[item.Id] = (
            item with
            {
                Target = LinkReading.TargetId(item.Id, item.Endpoint),
            },
            now
        );
    }

    /// <summary>按设备标识生成独立端口. 沿用本机绑定和映射地址, 编号锁定来源、映射及目标.</summary>
    /// <param name="via">介绍者的直连配置.</param>
    /// <param name="target">推荐的原始地址.</param>
    /// <param name="self">本机设备标识.</param>
    /// <param name="context">由本网络独立派生的端口选择上下文.</param>
    /// <returns>仅供明确确认的地址对.</returns>
    /// <param name="detailed">新版状态可附上介绍者本轮的实际读数.</param>
    internal static PeerSuggestion Suggest(
        PeerPath via,
        Neighbor target,
        Guid self,
        ReadOnlySpan<byte> context,
        bool detailed = false
    )
    {
        var local = PeerPath.Parse(via.Bind);
        var remote = PeerPath.Parse(target.Endpoint);
        var left = self.CompareTo(target.Id) < 0;
        var pair = left ? $"{self:N}|{target.Id:N}" : $"{target.Id:N}|{self:N}";
        var digest = HMACSHA256.HashData(context, Encoding.ASCII.GetBytes("Vela/direct/1|" + pair));
        var port = 20000 + ReadUInt16LittleEndian(digest) % 14000 * 2;
        local.Port = port + (left ? 0 : 1);
        remote.Port = port + (left ? 1 : 0);
        var mapping = via.Advertise is null ? null : PeerPath.Parse(via.Advertise);
        if (mapping is not null)
        {
            // 只建议新端口, 不假定原有公网映射已覆盖此端口.
            mapping.Port = local.Port;
        }
        var id =
            target.Id.ToString("N")
            + Convert.ToHexString(
                SHA256.HashData(
                    Encoding.ASCII.GetBytes(
                        $"{self:N}|{via.Path}|{via.Bind}|{via.Peer}|{target.Endpoint}|{via.Advertise}|{local.Port}"
                    )
                )
            )[..16];
        return new(id, via.Path, target.Endpoint, local.ToString(), remote.ToString())
        {
            Advertise = mapping?.ToString(),
            DeviceName = target.Name,
            Requested = target.Requested,
            SourceReading =
                detailed && target.Report != default
                    ? new(target.Report.Tcp ? "TCP" : "UDP", target.Report.Rtt / 10d)
                    : null,
        };
    }
}
