using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vela.Core;

namespace Vela.Cli;

/// <summary>仅与原授权记录完全匹配的设备公钥和最近一次完成认证的实际端点.</summary>
internal sealed record RoamingPeer(PeerPath Path, Guid Device, byte[] PublicKey, string? Endpoint);

/// <summary>每个本地网络单独持有一把设备签名私钥. 不包含网络口令, 不随状态或推荐导出.</summary>
internal sealed record RoamingFile(
    Guid Owner,
    byte[] Network,
    byte[] Identity,
    RoamingPeer[] Peers
);

/// <summary>与原路径文件独立, 旧程序可忽略此文件.</summary>
[JsonSourceGenerationOptions(
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true
)]
[JsonSerializable(typeof(RoamingFile))]
[JsonSerializable(typeof(SharedCache))]
internal sealed partial class RoamingJson : JsonSerializerContext;

/// <summary>仅在已认证会话固定设备公钥. 收包线程只更新内存, 管理线程合并并原子写入私有文件.</summary>
internal sealed partial class RoamingStore : IDisposable
{
    private readonly string _file;
    private readonly Guid _device;
    private readonly byte[] _network;
    private readonly Func<PeerPath, bool>? _tcpAllowed;
    private PeerPath[] _authorized;
    private readonly ECDsa _identity = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly Lock _sync = new();
    private readonly Dictionary<PeerPath, RoamingPeer> _peers = [];
    private readonly Dictionary<PeerPath, byte[]> _expectedKeys = [];
    private volatile bool _dirty;
    private long _retry;

    /// <summary>本网络唯一的 P-256 公钥.</summary>
    internal byte[] PublicKey { get; }

    /// <summary>只加载当前安装、当前网络和仍在磁盘授权的路径.</summary>
    /// <param name="folder">私有配置目录.</param>
    /// <param name="slot">本机网络编号.</param>
    /// <param name="device">本机持久设备编号.</param>
    /// <param name="key">当前网络派生凭据.</param>
    /// <param name="saved">本机原授权路径.</param>
    /// <param name="tcpAllowed">网络槽在 TCP 登记前核对活动凭据和磁盘许可.</param>
    internal RoamingStore(
        string folder,
        int slot,
        Guid device,
        ReadOnlySpan<byte> key,
        PeerPath[] saved,
        Func<PeerPath, bool>? tcpAllowed = null
    )
    {
        _file = Path.Combine(folder, $"roaming-{slot}.json");
        _cacheFile = Path.Combine(folder, $"shared-{slot}.json");
        _device = device;
        _tcpAllowed = tcpAllowed;
        _authorized = saved;
        _network = HMACSHA256.HashData(key, "Vela/roaming/1"u8);
        try
        {
            bool loaded = false;
            if (File.Exists(_file))
            {
                var data = PrivateFileStore.ReadPrivate(_file, 16384);
                RoamingFile? state = null;
                try
                {
                    state = JsonSerializer.Deserialize(data, RoamingJson.Default.RoamingFile);
                    if (state is null || state.Peers.Length > 8)
                        throw new InvalidDataException("迁移记录无效.");
                    if (state.Owner == device && state.Network.AsSpan().SequenceEqual(_network))
                    {
                        _identity.ImportPkcs8PrivateKey(state.Identity, out var used);
                        loaded = true;
                        if (used != state.Identity.Length || _identity.KeySize != 256)
                            throw new InvalidDataException("设备签名配置无效.");
                        foreach (var peer in state.Peers)
                        {
                            if (
                                peer is null
                                || !saved.Contains(peer.Path)
                                || peer.Device == Guid.Empty
                                || peer.Device == device
                                || peer.Path.ExpectedId is Guid expected && expected != peer.Device
                                || peer.PublicKey.Length != 91
                            )
                                continue;
                            if (peer.Endpoint is string endpoint)
                            {
                                var actual = PeerPath.Parse(endpoint);
                                if (
                                    IPAddress.IsLoopback(actual.Address)
                                    != IPAddress.IsLoopback(PeerPath.Parse(peer.Path.Peer).Address)
                                )
                                    continue;
                            }
                            _peers.Add(peer.Path, peer);
                        }
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(data);
                    if (state is not null)
                        CryptographicOperations.ZeroMemory(state.Identity);
                }
            }
            PublicKey = _identity.ExportSubjectPublicKeyInfo();
            if (loaded)
                LoadShared();
            if (!loaded)
            {
                _dirty = true;
                Flush(true);
                if (_dirty)
                    throw new IOException("无法持久保存设备签名身份.");
                var check = PrivateFileStore.ReadPrivate(_file, 16384);
                RoamingFile? written = null;
                try
                {
                    written = JsonSerializer.Deserialize(check, RoamingJson.Default.RoamingFile);
                    using var verify = ECDsa.Create();
                    if (
                        written is null
                        || written.Owner != device
                        || !written.Network.AsSpan().SequenceEqual(_network)
                    )
                        throw new InvalidDataException("本机签名配置回读不一致.");
                    verify.ImportPkcs8PrivateKey(written.Identity, out var used);
                    if (
                        used != written.Identity.Length
                        || !verify.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(PublicKey)
                    )
                        throw new InvalidDataException("本机签名身份回读不一致.");
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(check);
                    if (written is not null)
                        CryptographicOperations.ZeroMemory(written.Identity);
                }
            }
        }
        catch
        {
            _identity.Dispose();
            throw;
        }
    }

    /// <summary>只有原简易直连、已保存的反向邀请和已知设备推荐可以协商换址.</summary>
    internal static bool Supports(PeerPath path, Guid? inviter = null)
    {
        if (path.ExpectedId is Guid expected)
            return expected != Guid.Empty && path.Path == "auto-" + expected.ToString("N")[..16];
        if (PeerInvitation.Eligible(path))
            return true;
        var local = PeerPath.Parse(path.Bind);
        var peer = PeerPath.Parse(path.Peer);
        return path.Advertise is null
            && inviter.HasValue
            && inviter != Guid.Empty
            && path.Path == $"in-{local.Port}"
            && local.Port == peer.Port
            && local.Port == PeerPath.SimplePort(local.Address, peer.Address);
    }

    /// <summary>保留完整原路径作为索引, 手动地址或设备变化时不继承旧授权.</summary>
    internal RoamingPeer? Find(PeerPath path)
    {
        lock (_sync)
            return _peers.GetValueOrDefault(path);
    }

    /// <summary>已固定的设备不能作为全新邻居再次添加.</summary>
    internal bool HasPeer(Guid id)
    {
        lock (_sync)
            return _peers.Values.Any(peer => peer.Device == id);
    }

    /// <summary>首配应答前和提交前检查当前网络和签名存档. 配置失效、损坏或存在冲突时不以本次声明覆盖.</summary>
    /// <param name="candidate">已完成挑战的对端身份.</param>
    /// <returns>本网络的原签名身份及磁盘许可仍有效.</returns>
    internal bool CanRegisterTcp(RoamingPeer candidate)
    {
        try
        {
            return (_tcpAllowed?.Invoke(candidate.Path) ?? true) && ValidSigningFile(candidate);
        }
        catch (Exception error) when (MachineAlias.Unavailable(error) || error is JsonException)
        {
            return false;
        }
    }

    /// <summary>核对签名存档. 推荐临时验证的路径和许可由管理循环单独核实.</summary>
    /// <param name="candidate">等待双向确认的设备.</param>
    /// <returns>同一网络签名存档中没有冲突.</returns>
    internal bool ValidSigningFile(RoamingPeer candidate)
    {
        RoamingFile? saved = null;
        byte[]? data = null;
        try
        {
            data = PrivateFileStore.ReadPrivate(_file, 16384);
            saved = JsonSerializer.Deserialize(data, RoamingJson.Default.RoamingFile);
            if (
                saved is null
                || saved.Owner != _device
                || !saved.Network.AsSpan().SequenceEqual(_network)
                || saved.Peers.Length > 8
            )
                return false;
            // 文件可能在运行中由备份恢复. 允许尚未落盘的内存登记, 拒绝覆盖未加载的有效身份.
            lock (_sync)
            {
                foreach (var disk in saved.Peers)
                {
                    if (disk is null)
                        return false;
                    if (disk.Path != candidate.Path && !_authorized.Contains(disk.Path))
                        continue;
                    if (
                        !_peers.TryGetValue(disk.Path, out var current)
                        || current.Device != disk.Device
                        || !current.PublicKey.AsSpan().SequenceEqual(disk.PublicKey)
                    )
                        return false;
                }
            }
            using var verify = ECDsa.Create();
            verify.ImportPkcs8PrivateKey(saved.Identity, out var used);
            return used == saved.Identity.Length
                && verify.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(PublicKey);
        }
        catch (Exception error)
            when (error
                    is IOException
                        or InvalidDataException
                        or JsonException
                        or CryptographicException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or System.Security.SecurityException
            )
        {
            return false;
        }
        finally
        {
            if (data is not null)
                CryptographicOperations.ZeroMemory(data);
            if (saved is not null)
                CryptographicOperations.ZeroMemory(saved.Identity);
        }
    }

    /// <summary>在同一网络锁内核对签名介绍和所有路径. 同一设备不能换钥, 同一公钥不能换设备编号.</summary>
    /// <param name="candidate">经 TCP 验证的设备及公钥.</param>
    /// <param name="commit">预检时不修改任何状态, 最终确认时原子执行相同检查和登记.</param>
    /// <returns>身份一致且允许继续.</returns>
    internal bool RegisterTcp(RoamingPeer candidate, bool commit)
    {
        lock (_sync)
        {
            return Compatible(candidate.Path, candidate.Device, candidate.PublicKey)
                && (!commit || Pin(candidate.Path, candidate.Device, candidate.PublicKey));
        }
    }

    /// <summary>在登记锁内统一核对 TCP 和签名推荐的 UDP 首次登记, 平行路径不得替换已知设备或公钥.</summary>
    /// <param name="path">当前授权.</param>
    /// <param name="device">直接验签的设备.</param>
    /// <param name="key">直接验签的公钥.</param>
    /// <returns>与签名介绍和现有登记一致.</returns>
    private bool Compatible(PeerPath path, Guid device, ReadOnlySpan<byte> key)
    {
        if (
            _expectedKeys.TryGetValue(path, out var expected)
            && (
                device != path.ExpectedId
                || key.SequenceEqual(PublicKey)
                || !key.SequenceEqual(expected)
            )
        )
            return false;
        foreach (var known in _peers.Values)
            if (
                known.Path == path && known.Device != device
                || (known.Device == device) != key.SequenceEqual(known.PublicKey)
            )
                return false;
        return true;
    }

    /// <summary>管理线程持签名锁复核唯一性. 只有路径提交成功才固定已直接验签的推荐设备.</summary>
    /// <param name="peer">由专口的完整签名挑战确认的对端.</param>
    /// <param name="persist">保存新授权, 已保存的推荐只需核实.</param>
    internal void AcceptRecommendation(RoamingPeer peer, Action persist)
    {
        lock (_sync)
        {
            if (
                peer.Path.ExpectedId != peer.Device
                || HasPeer(peer.Device)
                || !RegisterTcp(peer, false)
            )
                throw new InvalidDataException("推荐身份已变化.");
            persist();
            Pin(peer.Path, peer.Device, peer.PublicKey);
        }
    }

    /// <summary>两种 UDP 入口必须各自验证当前会话的签名, 不能继承另一入口刚完成的登记.</summary>
    /// <param name="path">原授权路径.</param>
    /// <returns>本次加载的路径是否有签名介绍限制.</returns>
    internal bool RequiresProof(PeerPath path)
    {
        lock (_sync)
            return _expectedKeys.ContainsKey(path);
    }

    /// <summary>只有已持久化的同一设备和公钥才可清除路径文件中的限制.</summary>
    /// <param name="path">原授权路径.</param>
    /// <param name="key">待核对的介绍公钥.</param>
    /// <returns>管理循环已成功写入该设备登记.</returns>
    internal bool Persisted(PeerPath path, byte[] key)
    {
        lock (_sync)
            return !_dirty
                && _peers.TryGetValue(path, out var peer)
                && peer.Device == path.ExpectedId
                && key.AsSpan().SequenceEqual(peer.PublicKey);
    }

    /// <summary>正式公钥和路径文件均提交后, 新握手恢复已登记语义. 各入口自行保留未验签的旧会话限制.</summary>
    /// <param name="path">管理循环已确认落盘的路径.</param>
    internal void FinishIntroduction(PeerPath path)
    {
        lock (_sync)
            if (
                _expectedKeys.TryGetValue(path, out var key)
                && _peers.TryGetValue(path, out var peer)
                && peer.Device == path.ExpectedId
                && key.AsSpan().SequenceEqual(peer.PublicKey)
            )
                _expectedKeys.Remove(path);
    }

    /// <summary>已保存推荐收到签名介绍后, 为两种协议加上同一公钥限制. 仅用于拒绝冒名, 不登记或授予换址.</summary>
    /// <param name="path">本机已保存的明确推荐路径.</param>
    /// <param name="key">本次有效签名介绍中的固定公钥.</param>
    /// <returns>与该路径已知的密钥一致.</returns>
    internal bool ExpectKey(PeerPath path, byte[] key)
    {
        lock (_sync)
        {
            if (_peers.TryGetValue(path, out var peer))
                return key.AsSpan().SequenceEqual(peer.PublicKey);
            if (_expectedKeys.TryGetValue(path, out var expected))
                return key.AsSpan().SequenceEqual(expected);
            _expectedKeys.Add(path, key);
            return true;
        }
    }

    /// <summary>直接双向认证后才固定设备. 不能用不同公钥替换当前登记或已保存推荐的密钥约束.</summary>
    /// <param name="path">授权路径.</param>
    /// <param name="device">直接认证的设备.</param>
    /// <param name="publicKey">该设备的签名公钥.</param>
    /// <returns>与签名介绍和已有登记均一致.</returns>
    internal bool Pin(PeerPath path, Guid device, ReadOnlySpan<byte> publicKey)
    {
        lock (_sync)
        {
            if (_peers.TryGetValue(path, out var peer))
                return peer.Device == device && publicKey.SequenceEqual(peer.PublicKey);
            if (_expectedKeys.ContainsKey(path) && !Compatible(path, device, publicKey))
                return false;
            _peers.Add(path, new(path, device, publicKey.ToArray(), null));
            _dirty = true;
            return true;
        }
    }

    /// <summary>只有已签名回程提升后同一会话的有效双向报告才能更新下次联系端点.</summary>
    internal void Remember(PeerPath path, Guid device, IPEndPoint endpoint)
    {
        lock (_sync)
        {
            if (!_peers.TryGetValue(path, out var peer) || peer.Device != device)
                return;
            string? value = endpoint.ToString();
            if (value == path.Peer)
                value = null;
            if (value == peer.Endpoint)
                return;
            _peers[path] = peer with { Endpoint = value };
            _dirty = true;
        }
    }

    /// <summary>仅签署由当前会话封装的登记或回程帧. 标准 P-256 固定长度签名.</summary>
    internal void Sign(ReadOnlySpan<byte> packet, Span<byte> signature)
    {
        lock (_sync)
            _identity.SignData(
                packet,
                signature,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation
            );
    }

    /// <summary>只导入标准 P-256 公钥, 非法输入拒绝本次控制帧.</summary>
    internal static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> frame)
    {
        try
        {
            using var peer = ECDsa.Create();
            peer.ImportSubjectPublicKeyInfo(publicKey, out var used);
            return used == 91
                && peer.ExportParameters(false).Curve.Oid.Value
                    == ECCurve.NamedCurves.nistP256.Oid.Value
                && peer.VerifyData(
                    frame[..^64],
                    frame[^64..],
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation
                );
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>删除已撤销的信任和未完成首配的公钥限制, 关闭的路径不能再提交收件结果.</summary>
    /// <param name="saved">当前仍授权的路径.</param>
    internal void Retain(PeerPath[] saved)
    {
        lock (_sync)
        {
            _authorized = saved;
            foreach (var path in _expectedKeys.Keys.Except(saved).ToArray())
                _expectedKeys.Remove(path);
            foreach (var path in _peers.Keys.Except(saved).ToArray())
            {
                _peers.Remove(path);
                _cacheDirty |= _shared.Remove(path);
                _dirty = true;
            }
        }
        Flush(true);
    }

    /// <summary>有变化才写入, 权限或磁盘错误保留原始授权和内存状态, 至多每分钟重试一次.</summary>
    internal void Flush(bool force = false)
    {
        if (_cacheDirty && (force || PeerLink.Now >= _retryCache))
            SaveShared();
        if (!_dirty || !force && PeerLink.Now < _retry)
            return;
        RoamingFile state;
        lock (_sync)
        {
            state = new(_device, _network, _identity.ExportPkcs8PrivateKey(), [.. _peers.Values]);
            _dirty = false;
        }
        try
        {
            PrivateFileStore.Write(
                _file,
                true,
                stream => JsonSerializer.Serialize(stream, state, RoamingJson.Default.RoamingFile)
            );
            _retry = 0;
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or System.Security.SecurityException
            )
        {
            _retry = PeerLink.Now + 60_000_000;
            _dirty = true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(state.Identity);
        }
    }

    /// <summary>所有路径停止后落盘最后一次变动并释放签名对象.</summary>
    public void Dispose()
    {
        try
        {
            Flush(true);
        }
        finally
        {
            _identity.Dispose();
            CryptographicOperations.ZeroMemory(_network);
        }
    }
}
