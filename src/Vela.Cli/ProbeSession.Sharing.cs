using System.Security.Cryptography;
using Vela.Core;

namespace Vela.Cli;

/// <summary>把共享严格限制在同网已登记设备的当前双向测量会话内.</summary>
internal sealed partial class ProbeSession
{
    private LinkSharing? _sharing;
    private Guid _node;
    private Guid _segment;
    private long _shareAfter;

    /// <summary>旧的读数和在途回执均不可用于新一轮授权.</summary>
    internal void ResetSharing(bool withdraw = false)
    {
        _sharing?.Clear(withdraw);
        Discovery.WithdrawReading(default);
        _shareAfter = _sent + 1;
    }

    /// <summary>按双向进展和当前发现许可验证已登记设备. 关闭推荐自动添加不影响已授权链路.</summary>
    private bool Authorized(long now, int maxAge) =>
        _pin is not null
        && _pin.Device == _remoteDevice
        && _roaming is not null
        && Discovery.Sharing
        && CanConfirm(now, maxAge);

    /// <summary>编辑后的第一个新回执到达之前, 不收发扩展, 只保留同会话的匿名撤回编号.</summary>
    private bool CanShare(long now, int maxAge) => Authorized(now, maxAge) && _ack >= _shareAfter;

    /// <summary>仅提取本机接收窗口. 对端身份绑定其公钥和本次启动时钟, 线路标记只关联一对随机会话.</summary>
    /// <param name="now">本地单调微秒.</param>
    /// <param name="policy">本网络当前策略.</param>
    /// <param name="reports">可选, 同时复制此会话收到的签名读数.</param>
    /// <returns>两向均就绪时返回本机直连读数, 否则为空值.</returns>
    internal LinkReading Reading(long now, RoutePolicy policy, List<LinkReading>? reports)
    {
        if (!Authorized(now, policy.MaxAgeSeconds))
        {
            _sharing?.Clear();
            return default;
        }
        if (_ack < _shareAfter)
            return default;
        var min = Math.Max(2, policy.MinSamples);
        var received = Sample(_path.Path, false, now, policy.MaxAgeSeconds, min);
        var sent = Sample(_path.Path, true, now, policy.MaxAgeSeconds, min);
        if (
            received.Samples < min
            || received.Samples - received.Lost < 2
            || sent.Samples < min
            || sent.Samples - sent.Lost < 2
            || received.JitterMs is not (>= 0 and <= 6553.5)
            || _rtt is not (>= 0 and <= 6553.5)
        )
        {
            _sharing?.Clear();
            return default;
        }
        if (_node == default)
        {
            _node = LinkReading.NodeId(_pin!, _peerClock);
            Span<byte> identity = stackalloc byte[32];
            Span<byte> hash = stackalloc byte[32];
            var first = _id.CompareTo(_peer) < 0;
            (first ? _id : _peer).TryWriteBytes(identity);
            (first ? _peer : _id).TryWriteBytes(identity[16..]);
            SHA256.HashData(identity[..32], hash);
            hash[12..16].Clear();
            _segment = new(hash[..16]);
        }
        _sharing?.Collect(reports, now, policy);
        return new(
            _node,
            _segment,
            (ushort)Math.Round(_rtt * 10),
            (ushort)Math.Round(received.JitterMs * 10),
            (byte)received.Samples,
            (byte)received.Lost,
            Math.Min(_acceptedAt, _reportAt)
        );
    }

    /// <summary>每轮只接收监测器刚采集的本机直连, 没有可用接收者时不保留任何待发数据.</summary>
    internal void Share(
        LinkReading recipient,
        ReadOnlySpan<LinkReading> local,
        long now,
        int maxAge
    )
    {
        if (!Authorized(now, maxAge))
        {
            _sharing?.Clear();
            return;
        }
        if (_ack < _shareAfter)
            return;
        if (recipient == default || recipient.Node != _node)
        {
            _sharing?.Clear(withdraw: true);
            return;
        }
        (_sharing ??= new()).Update(recipient.Node, local, now, maxAge);
    }
}
