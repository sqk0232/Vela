using System.Security.Cryptography;
using Vela.Core;

namespace Vela.Cli;

/// <summary>本地无回显录入, 由当前后台按版本提交.</summary>
internal static class NetworkCommands
{
    /// <summary>只读检查本机配置和凭据, 不触发测量.</summary>
    internal static void Check()
    {
        Configuration.Load();
        var allPaths = new List<PeerPath>();
        for (int networkId = 1; networkId <= 4; networkId++)
        {
            var store = new PeerStore(Configuration.Folder, networkId);
            var paths = store.Load();
            allPaths.AddRange(paths);
            _ = store.LoadDiscovery();
            var key = NetworkCredential.Read(
                NetworkCredential.FilePath(AppContext.BaseDirectory, networkId)
            );
            if (key is not null)
            {
                CryptographicOperations.ZeroMemory(key);
            }
            Console.WriteLine(
                $"网络 {networkId} 配置有效, 网络凭据{(key is null ? "未配置" : "已配置")}, 已保存 {paths.Length} 条路径."
            );
        }
        PeerStore.ValidateBindings(allPaths);
    }

    /// <summary>只展示已配置网络, 缺失摘要与明确为空分别提示.</summary>
    /// <param name="networks">后台返回的网络摘要.</param>
    /// <returns>不含身份信息的列表文本.</returns>
    internal static string FormatNetworks(NetworkSummary[]? networks)
    {
        if (networks is not { Length: > 0 })
            return "网络状态未知.";
        var lines = networks
            .Where(item => item.Configured)
            .Select(item =>
                $"{item.Id}  已配置  路径 {item.PathCount}  发现{(item.DiscoveryEnabled ? "开" : "关")}  自动添加推荐设备{(item.AutoAddEnabled ? "开" : "关")}"
            );
        return string.Join(Environment.NewLine, lines.DefaultIfEmpty("尚未加入网络."));
    }

    /// <summary>统一显示所选网络的发现和推荐自动添加许可.</summary>
    /// <param name="status">后台当前状态.</param>
    /// <returns>包含实际开关和候选数量的提示.</returns>
    internal static string FormatDiscovery(DaemonStatus status) =>
        $"网络 {status.NetworkId} 自动发现{(status.DiscoveryEnabled ? "开" : "关")}, 自动添加推荐设备{(status.AutoAddEnabled ? "开" : "关")}, {status.Suggestions?.Length ?? 0} 台待处理.";

    /// <summary>只允许添加到无配置的目标. 录入后仍按此版本校验, 防止并发占用.</summary>
    /// <param name="status">录入前的实际后台快照.</param>
    /// <param name="networkId">明确选择的目标编号.</param>
    /// <returns>提交所需的原始空位版本.</returns>
    internal static Guid EmptyNetworkRevision(DaemonStatus status, int networkId)
    {
        if (
            !status.Running
            || status.NetworkId != networkId
            || status.NetworkConfigured
            || status.Paths is not { Length: 0 }
            || status.DiscoveryEnabled
            || status.NetworkRevision == Guid.Empty
        )
            throw new InvalidOperationException("该位置已使用或状态未知, 请刷新后重新添加.");
        return status.NetworkRevision;
    }

    /// <summary>解析手动路径的两种命令形式, 仅接受末尾明确提供的固定公网映射.</summary>
    /// <param name="args">包含 peer add 的完整子命令.</param>
    /// <param name="paths">当前网络已配置路径.</param>
    /// <returns>通过端点校验的新路径.</returns>
    internal static PeerPath ParsePeer(string[] args, PeerPath[] paths)
    {
        string? advertise = null;
        if (args is [.., "--advertise", var endpoint])
        {
            advertise = endpoint;
            args = args[..^2];
        }
        PeerPath path = args switch
        {
            ["peer", "add", var bind, var peer] => new(
                paths.FirstOrDefault()?.Local ?? "local",
                "peer-" + PeerPath.Parse(peer).Address.ToString().Replace('.', '-'),
                $"udp-{PeerPath.Parse(bind).Port}",
                bind,
                peer
            ),
            ["peer", "add", var local, var remote, var name, var bind, var peer] => new(
                local,
                remote,
                name,
                bind,
                peer
            ),
            _ => throw new ArgumentException("无效的手动路径参数, 请查看 vela help."),
        };
        path = path with { Advertise = advertise };
        path.Validate();
        return path;
    }

    /// <summary>获取实际后台目录及版本再变更配置.</summary>
    /// <param name="args">不含秘密的命令参数.</param>
    /// <param name="requested">明确选择的本机网络编号.</param>
    /// <returns>操作已完成.</returns>
    internal static async Task ExecuteAsync(string[] args, int? requested)
    {
        var networkId = requested ?? 1;
        var status = args is ["discovery", "list"]
            ? await DaemonClient.GetTransportStatusAsync(AppContext.BaseDirectory, networkId)
            : await DaemonClient.GetStatusAsync(AppContext.BaseDirectory, networkId);
        if (
            !status.Running
            || status.CliDirectory is not string directory
            || status.Paths is not { } paths
        )
        {
            throw new InvalidOperationException("请先启动本版本的后台.");
        }
        if (args is ["network", "list"])
        {
            Console.WriteLine(FormatNetworks(status.Networks));
            return;
        }
        if (
            requested is null
            && status.Networks?.Any(item =>
                item.Id != 1 && (item.Configured || item.PathCount > 0 || item.DiscoveryEnabled)
            ) == true
        )
        {
            throw new InvalidOperationException(
                "使用多个网络时请用 vela --network <编号> 指定网络."
            );
        }
        PeerPath[] next;
        switch (args)
        {
            case ["discovery", "auto-add", "status"]:
                Console.WriteLine(FormatDiscovery(status));
                return;
            case ["discovery", "auto-add", "on" or "off"]:
                var updated = await DaemonClient.SetAutoAddAsync(
                    directory,
                    args[2] == "on",
                    status.AutoAddEnabled,
                    networkId: networkId,
                    revision: status.NetworkRevision
                );
                Console.WriteLine(FormatDiscovery(updated));
                return;
            case ["discovery", "on" or "off"]:
                await DaemonClient.SetDiscoveryAsync(
                    directory,
                    args[1] == "on",
                    status.DiscoveryEnabled,
                    networkId: networkId,
                    revision: status.NetworkRevision
                );
                Console.WriteLine(
                    args[1] == "on"
                        ? "发现已开启, 仅在同一网络新增直连或重新认证时发布一次."
                        : "发现和自动添加推荐设备已关闭. 已保存路径保留."
                );
                return;
            case ["discovery", "accept", _] or ["discovery", "accept", _, "--advertise", _]:
                await DaemonClient.AcceptSuggestionAsync(
                    directory,
                    args[2],
                    networkId: networkId,
                    revision: status.NetworkRevision,
                    advertise: args.Length == 5 ? args[4] : null
                );
                Console.WriteLine(
                    "已保存独立直连路径. 同网双方开启发现时对方无需再确认, 仍须双向认证."
                );
                return;
            case ["discovery", "ignore", var id]:
                await DaemonClient.IgnoreSuggestionAsync(
                    directory,
                    id,
                    networkId: networkId,
                    revision: status.NetworkRevision
                );
                Console.WriteLine("本次发现期间已忽略此设备.");
                return;
            case ["discovery", "list"]:
                Console.WriteLine(FormatDiscovery(status));
                foreach (var item in status.Suggestions ?? [])
                {
                    foreach (var option in new[] { item }.Concat(item.Alternatives ?? []))
                    {
                        Console.WriteLine(
                            $"{option.Id} 经 {option.Via} 推荐 {option.Endpoint}, 确认后 {option.Bind} <-> {option.Peer}"
                                + (
                                    option.Advertise is null
                                        ? ""
                                        : $"  建议本机公网映射 {option.Advertise}"
                                )
                        );
                        if (option.SourceReading is { } report)
                            Console.WriteLine(
                                $"  推荐来源到目标实测 {report.Protocol} RTT {report.RttMs:0.0} ms"
                            );
                        if (option.Advertise is not null || PeerPath.IsPublicEndpoint(option.Peer))
                        {
                            Console.WriteLine(
                                "请核对新端口的固定映射, 公网端点须与对方看到的一致. 原映射不保证覆盖新端口."
                            );
                        }
                    }
                }
                return;
            case ["network", "add"] or ["network", "add", "--stdin"]:
                var revision = EmptyNetworkRevision(status, networkId);
                await JoinAsync(directory, revision, args.Length == 3, networkId);
                Console.WriteLine("网络已添加, 请通过 status 核对测量结果.");
                return;
            case ["network", "join"] or ["network", "join", "--stdin"]:
                Console.WriteLine("加入或更换凭据会清空本编号原有路径并关闭自动发现.");
                await JoinAsync(directory, status.NetworkRevision, args.Length == 3, networkId);
                Console.WriteLine("网络配置已更新, 请通过 status 核对测量结果.");
                return;
            case ["network", "leave"]:
                await DaemonClient.LeaveNetworkAsync(
                    directory,
                    status.NetworkRevision,
                    networkId: networkId
                );
                Console.WriteLine("已退出网络, 本网络地址与发现设置已清除.");
                return;
            case ["network", "status"]:
                Console.WriteLine(status.NetworkConfigured ? "网络凭据已配置." : "尚未加入网络.");
                return;
            case ["peer", "list"]:
                Console.WriteLine($"已保存 {paths.Length} 条路径.");
                foreach (var entry in paths)
                {
                    Console.WriteLine(
                        $"{entry.Path}  {entry.Local} {entry.Bind} <-> {entry.Remote} {entry.Peer}"
                            + (entry.Advertise is null ? "" : $"  本机公网映射 {entry.Advertise}")
                    );
                }
                return;
            case ["peer", "add", ..]:
                next = [.. paths, ParsePeer(args, paths)];
                break;
            case ["peer", "remove", var path]:
                next = paths.Where(p => p.Path != path).ToArray();
                if (paths.Length == next.Length)
                {
                    throw new InvalidOperationException("找不到该路径.");
                }
                break;
            default:
                throw new ArgumentException("无效命令, 请查看 vela help. 不接受网络名或密码参数.");
        }
        PeerStore.Validate(next);
        await DaemonClient.UpdatePathsAsync(
            directory,
            next,
            paths,
            networkId: networkId,
            revision: status.NetworkRevision
        );
        Console.WriteLine("路径已更新.");
    }

    /// <summary>输入临时保存在可擦除的字符数组.</summary>
    /// <param name="directory">运行目录.</param>
    /// <param name="expected">当前版本.</param>
    /// <param name="redirected">从重定向输入读取两行.</param>
    /// <param name="networkId">本机网络编号.</param>
    /// <returns>网络身份已更新.</returns>
    private static async Task JoinAsync(
        string directory,
        Guid expected,
        bool redirected,
        int networkId
    )
    {
        if (Console.IsInputRedirected != redirected)
        {
            throw new InvalidOperationException(
                "交互录入请使用终端. 仅受保护的重定向输入可使用 --stdin."
            );
        }
        var name = new char[64];
        var password = new char[128];
        try
        {
            var n = ReadSecret(name, "网络名", redirected);
            var p = ReadSecret(password, "密码", redirected);
            await DaemonClient.SetNetworkAsync(
                directory,
                name.AsMemory(0, n),
                password.AsMemory(0, p),
                expected,
                networkId: networkId
            );
        }
        finally
        {
            Array.Clear(name);
            Array.Clear(password);
        }
    }

    /// <summary>禁止终端回显, 限制长度, 输入流只读取所需行.</summary>
    /// <param name="buffer">调用者负责清除的缓冲.</param>
    /// <param name="prompt">提示词.</param>
    /// <param name="redirected">是否使用重定向输入.</param>
    /// <returns>有效字符数.</returns>
    private static int ReadSecret(char[] buffer, string prompt, bool redirected)
    {
        if (!redirected)
        {
            Console.Write($"{prompt} (不回显) ");
        }
        var count = 0;
        while (true)
        {
            var value = redirected ? Console.Read() : Console.ReadKey(true).KeyChar;
            if (value is -1 or '\n' || !redirected && value == '\r')
            {
                if (!redirected)
                {
                    Console.WriteLine();
                }
                return count;
            }
            if (redirected && value == '\r')
            {
                continue;
            }
            if (!redirected && value == '\b')
            {
                if (count > 0)
                {
                    buffer[--count] = '\0';
                }
                continue;
            }
            if (count == buffer.Length || char.IsControl((char)value))
            {
                throw new ArgumentException("输入过长或包含不支持的控制字符.");
            }
            buffer[count++] = (char)value;
        }
    }
}
