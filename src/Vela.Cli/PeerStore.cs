using System.Text.Json;
using System.Text.Json.Serialization;
using Vela.Core;

namespace Vela.Cli;

/// <summary>持久化固定测量端点. 地址记录不含网络身份或凭据.</summary>
/// <param name="folder">CLI 配置目录.</param>
/// <param name="networkId">本机网络编号.</param>
internal sealed class PeerStore(string folder, int networkId = 1)
{
    private readonly string _file = Path.Combine(folder, $"peers-{networkId}.json");
    private readonly string _discovery = Path.Combine(folder, $"discovery-{networkId}.bin");

    /// <summary>安装目录首次启动时生成随机设备标识, 与会话和时钟标识无关.</summary>
    /// <returns>本机持久化 GUID, 文件损坏时拒绝生成替代值.</returns>
    internal Guid Device()
    {
        var file = Path.Combine(folder, "device.bin");
        if (!File.Exists(file))
        {
            PrivateFileStore.Write(
                file,
                false,
                stream => stream.Write(Guid.NewGuid().ToByteArray())
            );
        }
        var bytes = PrivateFileStore.ReadPrivate(file, 16);
        if (bytes.Length != 16 || new Guid(bytes) == Guid.Empty)
        {
            throw new InvalidDataException("设备标识损坏, 请核对配置.");
        }
        return new Guid(bytes);
    }

    /// <summary>保持旧版 0 和 1 的含义. 只有完整的 3 同时授权发现和自动添加.</summary>
    /// <returns>同一份私有文件快照中的两项许可, 缺失或未知值均关闭.</returns>
    internal (bool Discovery, bool AutoAdd) DiscoverySettings() =>
        File.Exists(_discovery)
            ? PrivateFileStore.ReadPrivate(_discovery, 1) switch
            {
                [1] => (true, false),
                [3] => (true, true),
                _ => default,
            }
            : default;

    /// <summary>读取手动推荐和入站邀请共用的发现许可.</summary>
    /// <returns>本机开关, 未配置即关闭.</returns>
    internal bool LoadDiscovery() => DiscoverySettings().Discovery;

    /// <summary>以一次原子替换更新两项授权. 关闭发现同时撤销自动添加.</summary>
    /// <param name="enabled">新的开关值.</param>
    /// <param name="autoAdd">是否已明确启用推荐自动添加.</param>
    internal void SaveDiscovery(bool enabled, bool autoAdd = false) =>
        PrivateFileStore.Write(
            _discovery,
            true,
            stream =>
                stream.WriteByte(
                    !enabled ? (byte)0
                    : autoAdd ? (byte)3
                    : (byte)1
                )
        );

    /// <summary>检查网络内或多个网络合并后的本机绑定和公网映射, 一个端点只能归属一条路径.</summary>
    /// <param name="paths">已经通过单条路径校验的路径集.</param>
    internal static void ValidateBindings(IEnumerable<PeerPath> paths)
    {
        var bindings = new HashSet<string>();
        foreach (var path in paths)
        {
            if (
                !bindings.Add(path.Bind)
                || path.LocalEndpoint != path.Bind && !bindings.Add(path.LocalEndpoint)
            )
            {
                throw new InvalidDataException("本地绑定或本机固定公网映射不能重复.");
            }
        }
    }

    /// <summary>限制总数并禁止路径名、绑定和固定映射冲突.</summary>
    /// <param name="paths">完整地址集.</param>
    internal static void Validate(PeerPath[] paths)
    {
        if (paths.Length > 8)
        {
            throw new InvalidDataException("每台最多启用 8 条测量路径.");
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (path is null)
            {
                throw new InvalidDataException("路径不能为空.");
            }
            path.Validate();
            if (path.Local != paths[0].Local || !names.Add(path.Path))
            {
                throw new InvalidDataException("本节点名须一致, 路径名不能重复.");
            }
        }
        ValidateBindings(paths);
    }

    /// <summary>没有地址时保持空闲, 非法配置禁止运行.</summary>
    /// <returns>完整地址列表.</returns>
    internal PeerPath[] Load() => Read().Paths;

    /// <summary>兼容旧数组. 撤销记录和未验证推荐的公钥约束与原授权路径原子替换.</summary>
    /// <returns>活动路径和拒绝再次自动添加的地址或设备.</returns>
    internal PeerFile Read()
    {
        if (
            !File.Exists(_file)
            && new FileInfo(_file).LinkTarget is null
            && !Directory.Exists(_file)
        )
        {
            return new([], []);
        }
        var bytes = PrivateFileStore.ReadPrivate(_file, 8192);
        var reader = new Utf8JsonReader(bytes);
        var state =
            reader.Read() && reader.TokenType == JsonTokenType.StartArray
                ? new PeerFile(
                    JsonSerializer.Deserialize(bytes, VelaJson.Default.PeerPathArray)
                        ?? throw new InvalidDataException("路径文件不能为空."),
                    []
                )
                : JsonSerializer.Deserialize(bytes, PeerFileJson.Default.PeerFile);
        if (
            state is not { Paths: not null, Removed.Length: <= 128 }
            || state.Removed.Any(item =>
                string.IsNullOrEmpty(item)
                || item != "*"
                    && !Guid.TryParseExact(item, "N", out _)
                    && !(
                        System.Net.IPAddress.TryParse(item, out var ip)
                        && ip.ToString() == item
                        && PeerPath.IsUnicast(ip)
                    )
            )
        )
            throw new InvalidDataException("路径或撤销记录无效.");
        Validate(state.Paths);
        if (
            state.Accepted?.Any(pair =>
                pair.Value == Guid.Empty || !state.Paths.Any(path => path.Peer == pair.Key)
            ) == true
        )
            throw new InvalidDataException("已接收的设备记录无效.");
        if (
            state.PendingKeys is { } pending
            && (
                pending.Count is < 1 or > 8
                || pending.Any(pair =>
                    pair.Value is not { Length: 91 }
                    || !state.Paths.Any(path =>
                        path.Path == pair.Key
                        && path.ExpectedId.HasValue
                        && RoamingStore.Supports(path)
                    )
                )
            )
        )
            throw new InvalidDataException("待验证推荐的公钥约束无效.");
        return state;
    }

    /// <summary>只在整组校验成功后替换许可列表.</summary>
    /// <param name="paths">新地址集.</param>
    internal void Save(PeerPath[] paths) => Write(new(paths, []));

    /// <summary>只有发生显式移除时累积防止重加的记录. 达到容量上限后拒绝全部自动入站, 手动操作仍可用.</summary>
    /// <param name="expected">编辑前的有效路径.</param>
    /// <param name="paths">本次完整路径.</param>
    /// <param name="direct">从仍活动的旧链路核对已认证设备.</param>
    /// <param name="inviter">本次新增的最后一条路径对应的已验证设备. 只用于去重和撤销.</param>
    /// <param name="pendingKey">本次手动确认的最后一条推荐须直接证明的公钥, 仅用于拒绝其他密钥.</param>
    internal void Update(
        PeerPath[] expected,
        PeerPath[] paths,
        Func<PeerPath, Guid> direct,
        Guid? inviter = null,
        byte[]? pendingKey = null
    )
    {
        var previous = Read();
        if (!previous.Paths.SequenceEqual(expected))
            throw new InvalidDataException("路径已变更, 请刷新后重试.");
        var removed = previous.Removed.ToHashSet(StringComparer.Ordinal);
        var accepted = previous.Accepted ?? [];
        var pending = previous.PendingKeys ?? [];
        foreach (var path in expected.Except(paths))
        {
            pending.Remove(path.Path);
            removed.Add(PeerPath.Parse(path.Peer).Address.ToString());
            if (accepted.Remove(path.Peer, out var original))
                removed.Add(original.ToString("N"));
            var id = path.ExpectedId ?? direct(path);
            if (id != Guid.Empty)
                removed.Add(id.ToString("N"));
        }
        if (inviter.HasValue)
            accepted.Add(paths[^1].Peer, inviter.Value);
        if (pendingKey is not null)
            pending.Add(paths[^1].Path, pendingKey);
        Write(
            new(
                paths,
                removed.Count > 128 || removed.Contains("*") ? ["*"] : [.. removed],
                accepted.Count == 0 ? null : accepted,
                pending.Count == 0 ? null : pending
            )
        );
    }

    /// <summary>更换网络时可恢复旧授权. 没有额外记录和待验证约束时保持原存档格式.</summary>
    /// <param name="state">本网络完整许可列表.</param>
    internal void Write(PeerFile state)
    {
        Validate(state.Paths);
        PrivateFileStore.Write(
            _file,
            true,
            stream =>
            {
                if (
                    state.Removed.Length == 0
                    && state.Accepted is null
                    && state.PendingKeys is null
                )
                    JsonSerializer.Serialize(stream, state.Paths, VelaJson.Default.PeerPathArray);
                else
                    JsonSerializer.Serialize(stream, state, PeerFileJson.Default.PeerFile);
                if (stream.Length > 8192 && state.Removed.Length > 1)
                {
                    // 删除优先, 不因历史撤销项过多阻止撤销或丢失拒绝策略.
                    stream.SetLength(0);
                    stream.Position = 0;
                    JsonSerializer.Serialize(
                        stream,
                        state with
                        {
                            Removed = ["*"],
                        },
                        PeerFileJson.Default.PeerFile
                    );
                }
                if (stream.Length > 8192)
                    throw new InvalidDataException("路径文件超长.");
            }
        );
    }
}

/// <summary>路径、撤销记录和签名介绍的待验证约束共用原有私有文件与权限边界.</summary>
/// <param name="Paths">仍授权的固定路径.</param>
/// <param name="Removed">已撤销的地址或身份, 单个星号表示拒绝所有自动添加.</param>
/// <param name="Accepted">自动保存的直连地址和已验证设备, 不改变关闭发现后测量帧的隐私语义.</param>
/// <param name="PendingKeys">按唯一授权路径名限制首次签名, 不表示已登记. 原授权变化即移除.</param>
internal sealed record PeerFile(
    PeerPath[] Paths,
    string[] Removed,
    Dictionary<string, Guid>? Accepted = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        Dictionary<string, byte[]>? PendingKeys = null
);

/// <summary>拒绝未知和重复字段, 兼容 Native AOT.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true
)]
[JsonSerializable(typeof(PeerFile))]
internal sealed partial class PeerFileJson : JsonSerializerContext;
