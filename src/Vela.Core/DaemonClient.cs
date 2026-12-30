using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Vela.Core;

/// <summary>访问同一用户的单实例后台. 不启动进程或探测.</summary>
public static partial class DaemonClient
{
    /// <summary>服务入口绑定原窗口身份后才初始化单实例名称.</summary>
    static DaemonClient() { }

    internal static readonly string PipeName = GetName();
    internal static readonly string GateName = "Global\\" + PipeName;

    /// <summary>优先定位独立的 CLI 目录, 不把同名桌面程序当作后台启动.</summary>
    /// <returns>CLI 所在绝对目录, 可在文件缺失时借用已运行的后台.</returns>
    public static string FindCliDirectory() =>
        FindCliDirectory(AppContext.BaseDirectory, Environment.ProcessPath);

    /// <summary>解析桌面布局, 同名宿主缺失配套后台时仍使用 cli 子目录.</summary>
    /// <param name="root">应用根目录.</param>
    /// <param name="processPath">当前宿主路径.</param>
    /// <returns>配套 CLI 的绝对目录.</returns>
    internal static string FindCliDirectory(string root, string? processPath)
    {
        var name = OperatingSystem.IsWindows() ? "vela.exe" : "vela";
        if (
            string.Equals(Path.GetFileName(processPath), name, StringComparison.OrdinalIgnoreCase)
            || File.Exists(Path.Combine(root, "cli", name))
        )
        {
            return Path.Combine(root, "cli");
        }
#if DEBUG
        if (!File.Exists(Path.Combine(root, name)))
        {
            for (var folder = new DirectoryInfo(root); folder is not null; folder = folder.Parent)
            {
                if (
                    folder.Name == "Debug"
                    && folder.Parent?.Name == "bin"
                    && folder.Parent.Parent?.Name == "Vela.AwAUI"
                    && folder.Parent.Parent.Parent?.Name == "src"
                )
                {
                    var candidate = Path.GetFullPath(
                        Path.Combine(
                            folder.FullName,
                            "../../../Vela.Cli/bin",
                            folder.Name,
                            "net11.0"
                        )
                    );
                    if (File.Exists(Path.Combine(candidate, name)))
                    {
                        return candidate;
                    }
                }
            }
        }
#endif
        return root;
    }

    /// <summary>只读获取快照, 未启动时返回停止状态.</summary>
    /// <param name="cliBaseDirectory">CLI 所在绝对目录. 同一用户的服务跨安装目录共享.</param>
    /// <param name="cancellationToken">取消本次读取.</param>
    /// <returns>后台状态.</returns>
    public static Task<DaemonStatus> GetStatusAsync(
        string cliBaseDirectory,
        CancellationToken cancellationToken = default
    ) => RequestAsync(cliBaseDirectory, "S", cancellationToken);

    /// <summary>经后台再次校验并持久化配置, 成功后返回新快照.</summary>
    /// <param name="cliBaseDirectory">CLI 所在绝对目录.</param>
    /// <param name="policy">完整的新配置.</param>
    /// <param name="expected">编辑前读取到的配置, 不一致时拒绝写入.</param>
    /// <param name="cancellationToken">取消客户端等待, 已提交的写入不会回滚.</param>
    /// <returns>生效后的后台状态.</returns>
    public static Task<DaemonStatus> UpdatePolicyAsync(
        string cliBaseDirectory,
        RoutePolicy policy,
        RoutePolicy expected,
        CancellationToken cancellationToken = default
    )
    {
        policy.Validate();
        return RequestAsync(
            cliBaseDirectory,
            "U"
                + JsonSerializer.Serialize(
                    new PolicyUpdate(expected, policy),
                    VelaJson.Default.PolicyUpdate
                ),
            cancellationToken
        );
    }

    /// <summary>以用户标识隔离服务和手动实例. 访问权限由管道自身限制.</summary>
    /// <returns>跨目录、跨会话的单用户管道名.</returns>
    private static string GetName()
    {
        string user;
        if (OperatingSystem.IsWindows())
        {
            using var account = WindowsIdentity.GetCurrent();
            user =
                WindowsServicePackage.Active?.Owner.Value
                ?? account.User?.Value
                ?? throw new InvalidOperationException("无法确定当前用户.");
        }
        else
        {
            user = Environment.UserName;
        }
        return "vela-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user)))[..24];
    }

    /// <summary>检查单实例句柄是否存在, 不取得所有权.</summary>
    /// <returns>是否有后台正在启动或运行.</returns>
    internal static bool IsActive()
    {
        try
        {
            if (!Mutex.TryOpenExisting(GateName, out var gate))
                return false;
            gate.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            // 专用服务拥有跨会话互斥体. 不给其他账号修改权限, 拒绝访问同样禁止启动第二个进程.
            return true;
        }
    }

    /// <summary>等待上次读取的网络发生选路或配置变更, 无变化也约每秒更新. 旧后台和已满的等待队列走定时刷新.</summary>
    /// <param name="directory">CLI 绝对目录.</param>
    /// <param name="previous">已读取的网络状态.</param>
    /// <param name="cancellationToken">取消等待和后续查询.</param>
    /// <returns>经原有状态请求重新读取的结果, 提示本身不含状态.</returns>
    public static Task<DaemonStatus> WaitForChangeAsync(
        string directory,
        DaemonStatus previous,
        CancellationToken cancellationToken = default
    ) => WaitForChangeAsync(directory, previous, null, cancellationToken);

    /// <summary>收到等待登记确认后可通知调用方. 断开的等待连接不会重放管理命令.</summary>
    /// <param name="directory">CLI 绝对目录.</param>
    /// <param name="previous">上次读取的网络及轮次.</param>
    /// <param name="registered">收到后台登记确认时调用.</param>
    /// <param name="cancellationToken">取消等待和后续查询.</param>
    /// <returns>原有状态接口返回的最新状态.</returns>
    internal static async Task<DaemonStatus> WaitForChangeAsync(
        string directory,
        DaemonStatus previous,
        Action? registered,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(previous);
        var prefix = Prefix(previous.NetworkId);
        string? hint = null;
        if (previous is { Running: true, Preview.Round: > 0 })
        {
            var command = $"{prefix}W{previous.NetworkRevision:N}{previous.Preview.Round:D19}";
            try
            {
                hint = await ExchangeAsync(directory, command, cancellationToken, registered)
                    .ConfigureAwait(false);
            }
            catch (Exception error)
                when (!cancellationToken.IsCancellationRequested
                    && error is IOException or TimeoutException or OperationCanceledException
                )
            {
                // 仅等待连接的超时或中断可退回定时读取. 普通请求仍按原契约报告错误.
            }
        }
        if (hint is not ("R" or "T"))
        {
            await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
        }
        try
        {
            return previous.Transports is null
                ? await GetStatusAsync(directory, previous.NetworkId, cancellationToken)
                    .ConfigureAwait(false)
                : await GetTransportStatusAsync(directory, previous.NetworkId, cancellationToken)
                    .ConfigureAwait(false);
        }
        catch (IOException) when (!cancellationToken.IsCancellationRequested)
        {
            // 通知后可能刚好停机. 只确认实例标记, 不重放请求或掩盖仍在运行的后台错误.
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            if (IsActive())
            {
                throw;
            }
            return new(false);
        }
    }

    /// <summary>显式请求独立协议状态, 旧后台只在明确拒绝扩展命令时回退到原有状态帧.</summary>
    /// <param name="directory">CLI 绝对目录.</param>
    /// <param name="networkId">当前网络编号.</param>
    /// <param name="cancellationToken">取消本次读取.</param>
    /// <returns>指定网络的快照, 原版后台不含独立协议状态.</returns>
    internal static async Task<DaemonStatus> GetTransportStatusAsync(
        string directory,
        int networkId,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            return await RequestAsync(directory, Prefix(networkId) + "SXD", cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException error)
            when (error.Message.StartsWith("操作不支持.", StringComparison.Ordinal))
        {
            // 上一版支持独立协议状态, 没有推荐来源读数.
        }
        try
        {
            return await RequestAsync(directory, Prefix(networkId) + "SX", cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException error)
            when (error.Message.StartsWith("操作不支持.", StringComparison.Ordinal))
        {
            return await GetStatusAsync(directory, networkId, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>单次本地请求. 连接超时不等同于服务已停止.</summary>
    /// <param name="directory">CLI 绝对目录.</param>
    /// <param name="command">操作和可选配置.</param>
    /// <param name="cancellationToken">取消本次请求.</param>
    /// <returns>最新状态.</returns>
    internal static async Task<DaemonStatus> RequestAsync(
        string directory,
        string command,
        CancellationToken cancellationToken
    )
    {
        var response = await ExchangeAsync(directory, command, cancellationToken, null)
            .ConfigureAwait(false);
        if (response is null)
        {
            return new(false);
        }
        if (response.StartsWith('!'))
        {
            throw new InvalidOperationException(response[1..]);
        }
        return JsonSerializer.Deserialize(response, VelaJson.Default.DaemonStatus)
            ?? throw new InvalidDataException("后台返回空状态.");
    }

    /// <summary>使用同一账号限制和有界读写执行本机命令. 仅等待命令有额外的登记确认.</summary>
    /// <param name="directory">CLI 绝对目录.</param>
    /// <param name="command">单条本机控制帧.</param>
    /// <param name="cancellationToken">客户端取消.</param>
    /// <param name="registered">收到等待登记确认时调用.</param>
    /// <returns>原始响应行, 后台未启动时为空引用.</returns>
    private static async Task<string?> ExchangeAsync(
        string directory,
        string command,
        CancellationToken cancellationToken,
        Action? registered
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(directory))
        {
            throw new ArgumentException("请提供 CLI 所在的绝对目录.", nameof(directory));
        }
        using var client = OperatingSystem.IsWindows()
            ? new NamedPipeClientStream(
                ".",
                PipeName,
                PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
                PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification,
                HandleInheritability.None
            )
            : new NamedPipeClientStream(
                ".",
                PipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
            );
        try
        {
            await client.ConnectAsync(500, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException) when (!IsActive())
        {
            if (
                command[0] is 'U' or 'P' or 'N' or 'L'
                || command.Length > 1 && command[1] is not ('S' or 'W')
            )
            {
                throw new InvalidOperationException("请先启动后台.");
            }
            return null;
        }
        if (OperatingSystem.IsWindows())
            WindowsServiceControl.VerifyPipe(client, directory);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        var token = timeout.Token;
        var payload = Encoding.UTF8.GetBytes(command);
        await client.WriteAsync(BitConverter.GetBytes(payload.Length), token).ConfigureAwait(false);
        await client.WriteAsync(payload, token).ConfigureAwait(false);
        using var reader = new StreamReader(client, leaveOpen: true);
        var response =
            await reader.ReadLineAsync(token).ConfigureAwait(false)
            ?? throw new EndOfStreamException();
        if (response == "W" && command.Length > 1 && command[1] == 'W')
        {
            registered?.Invoke();
            response =
                await reader.ReadLineAsync(token).ConfigureAwait(false)
                ?? throw new EndOfStreamException();
        }
        if (response != "B")
        {
            await client.WriteAsync("A"u8.ToArray(), token).ConfigureAwait(false);
        }
        return response;
    }
}
