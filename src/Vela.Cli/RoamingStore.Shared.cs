using System.Net;
using System.Text.Json;
using Vela.Core;

namespace Vela.Cli;

/// <summary>共享端口提示单独存放, 不改变旧版严格解析的身份文件.</summary>
/// <param name="Owner">本机当前网络的签名公钥.</param>
/// <param name="Network">本地网络匹配值.</param>
/// <param name="Peers">已经重新认证的路径, 最多八条.</param>
internal sealed record SharedCache(byte[] Owner, byte[] Network, SharedEndpoint[] Peers);

/// <summary>只有完整授权和双方公钥仍然匹配时才可以用作候选.</summary>
/// <param name="Path">原授权.</param>
/// <param name="Device">已登记设备.</param>
/// <param name="PublicKey">该设备的固定签名公钥.</param>
/// <param name="Source">回程来源.</param>
/// <param name="Target">本机实际发往的端点.</param>
internal sealed record SharedEndpoint(
    PeerPath Path,
    Guid Device,
    byte[] PublicKey,
    string Source,
    string Target
);

/// <summary>共享端口只缓存经双向确认的端点. 缓存丢失或损坏不影响现有登记.</summary>
internal sealed partial class RoamingStore
{
    private readonly string _cacheFile;
    private readonly Dictionary<PeerPath, SharedEndpoint> _shared = [];
    private volatile bool _cacheDirty;
    private long _retryCache;

    /// <summary>在路径锁外加载并复核本机、网络、授权和公钥. 缓存不授予新路径.</summary>
    private void LoadShared()
    {
        if (!File.Exists(_cacheFile))
            return;
        try
        {
            var data = PrivateFileStore.ReadPrivate(_cacheFile, 16384);
            var saved = JsonSerializer.Deserialize(data, RoamingJson.Default.SharedCache);
            if (
                saved is null
                || saved.Peers.Length > 8
                || !saved.Owner.AsSpan().SequenceEqual(PublicKey)
                || !saved.Network.AsSpan().SequenceEqual(_network)
            )
                return;
            foreach (var item in saved.Peers)
            {
                if (
                    item is null
                    || Find(item.Path) is not { } peer
                    || peer.Device != item.Device
                    || !item.PublicKey.AsSpan().SequenceEqual(peer.PublicKey)
                )
                    continue;
                var original = PeerPath.Parse(item.Path.Peer);
                var source = PeerPath.Parse(item.Source);
                var target = PeerPath.Parse(item.Target);
                if (
                    IPAddress.IsLoopback(source.Address) == IPAddress.IsLoopback(original.Address)
                    && IPAddress.IsLoopback(target.Address)
                        == IPAddress.IsLoopback(original.Address)
                    && (
                        RoamingStore.Supports(item.Path, peer.Device)
                        || source.Address.Equals(original.Address)
                            && target.Address.Equals(original.Address)
                    )
                )
                    _shared[item.Path] = item;
            }
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or InvalidDataException
                        or JsonException
                        or UnauthorizedAccessException
                        or System.Security.SecurityException
            )
        {
            _shared.Clear();
        }
    }

    /// <summary>仅管理循环原子写入, 写入失败保留内存结果并限制重试.</summary>
    private void SaveShared()
    {
        SharedCache snapshot;
        lock (_sync)
        {
            snapshot = new(PublicKey, _network, [.. _shared.Values]);
            _cacheDirty = false;
        }
        try
        {
            PrivateFileStore.Write(
                _cacheFile,
                true,
                stream =>
                    JsonSerializer.Serialize(stream, snapshot, RoamingJson.Default.SharedCache)
            );
            _retryCache = 0;
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or System.Security.SecurityException
            )
        {
            _retryCache = PeerLink.Now + 60_000_000;
            _cacheDirty = true;
        }
    }

    /// <summary>只更新已固定身份且授权仍存在的共享端点.</summary>
    /// <param name="pin">当前会话所核实的公钥记录.</param>
    /// <param name="source">实际来源.</param>
    /// <param name="target">已验证目标.</param>
    internal void RememberShared(RoamingPeer pin, IPEndPoint source, IPEndPoint target)
    {
        lock (_sync)
        {
            if (
                !_peers.TryGetValue(pin.Path, out var current)
                || current.Device != pin.Device
                || !current.PublicKey.AsSpan().SequenceEqual(pin.PublicKey)
            )
                return;
            var original = PeerPath.Parse(pin.Path.Peer).Address;
            // 固定路径可以临时轮试同设备的其他授权, 不得把借来的地址写成独立授权.
            if (
                !Supports(pin.Path, pin.Device)
                && (!source.Address.Equals(original) || !target.Address.Equals(original))
            )
                return;
            var item = new SharedEndpoint(
                pin.Path,
                pin.Device,
                pin.PublicKey,
                source.ToString(),
                target.ToString()
            );
            if (_shared.GetValueOrDefault(pin.Path) != item)
            {
                _shared[pin.Path] = item;
                _cacheDirty = true;
            }
        }
    }

    /// <summary>获取该条授权的上次共享回程候选, 不能直接作为已验证来源.</summary>
    /// <param name="path">原授权.</param>
    /// <returns>已保存的来源和发送目标.</returns>
    internal (IPEndPoint Source, IPEndPoint Target)? Shared(PeerPath path)
    {
        lock (_sync)
            return _shared.TryGetValue(path, out var entry)
                ? (PeerPath.Parse(entry.Source), PeerPath.Parse(entry.Target))
                : null;
    }

    /// <summary>同一网络内仅复用设备编号和签名公钥同时匹配的其他授权地址, 不复制其测量或专口.</summary>
    /// <param name="pin">需要恢复的设备.</param>
    /// <returns>这些路径的共享端口候选.</returns>
    internal List<IPEndPoint> Alternates(RoamingPeer pin)
    {
        var result = new List<IPEndPoint>();
        lock (_sync)
            foreach (var other in _peers.Values)
            {
                if (
                    other.Path == pin.Path
                    || other.Device != pin.Device
                    || !other.PublicKey.AsSpan().SequenceEqual(pin.PublicKey)
                )
                    continue;
                result.Add(new(PeerPath.Parse(other.Path.Peer).Address, PeerInvitation.Port));
            }
        return result;
    }
}
