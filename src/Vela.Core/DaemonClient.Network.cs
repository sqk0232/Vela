using System.Security.Cryptography;
using System.Text.Json;

namespace Vela.Core;

/// <summary>当前账号下的网络和路径管理, 不经控制管道传输任何凭据.</summary>
public static partial class DaemonClient
{
    /// <summary>将已核对的显式机器别名同步至同一网络会话. 空串撤销分享, 不传账号或凭据.</summary>
    /// <param name="status">桌面已核对的网络和后台快照.</param>
    /// <param name="alias">本机自定义值.</param>
    /// <param name="cancellationToken">取消请求.</param>
    /// <returns>操作后的本网络状态.</returns>
    internal static Task<DaemonStatus> SetDeviceNameAsync(
        DaemonStatus status,
        string alias,
        CancellationToken cancellationToken = default
    )
    {
        if (!status.DiscoveryEnabled || status.CliDirectory is null || !MachineAlias.Valid(alias))
            throw new ArgumentException("请核对机器别名和发现许可.");
        return RequestAsync(
            status.CliDirectory,
            Prefix(status.NetworkId) + $"M{status.NetworkRevision:N}|" + alias,
            cancellationToken
        );
    }

    /// <summary>按本机编号选择网络, 不把本机编号发送到测量网络.</summary>
    /// <param name="networkId">网络槽位.</param>
    /// <returns>本机控制命令前缀.</returns>
    private static string Prefix(int networkId) =>
        networkId is >= 1 and <= 4
            ? $"{networkId}"
            : throw new ArgumentOutOfRangeException(nameof(networkId));

    /// <summary>读取一个网络及其他网络的简要状态.</summary>
    /// <param name="cliBaseDirectory">运行目录.</param>
    /// <param name="networkId">本机网络编号.</param>
    /// <param name="cancellationToken">取消等待.</param>
    /// <returns>后台状态.</returns>
    public static Task<DaemonStatus> GetStatusAsync(
        string cliBaseDirectory,
        int networkId,
        CancellationToken cancellationToken = default
    ) => RequestAsync(cliBaseDirectory, Prefix(networkId) + "S", cancellationToken);

    /// <summary>确认实际运行目录及版本后在本地派生, 管道仅发送操作和随机文件编号.</summary>
    /// <param name="cliBaseDirectory">后台报告的实际程序目录.</param>
    /// <param name="networkName">本机输入的网络名, 调用者须在完成后清除.</param>
    /// <param name="password">本机输入的口令, 调用者须在完成后清除.</param>
    /// <param name="expected">编辑前状态中的版本.</param>
    /// <param name="cancellationToken">取消等待, 已提交的变更不回滚.</param>
    /// <param name="networkId">本机网络编号.</param>
    /// <returns>新后台状态.</returns>
    public static async Task<DaemonStatus> SetNetworkAsync(
        string cliBaseDirectory,
        ReadOnlyMemory<char> networkName,
        ReadOnlyMemory<char> password,
        Guid expected,
        CancellationToken cancellationToken = default,
        int networkId = 1
    )
    {
        var status = await GetStatusAsync(cliBaseDirectory, networkId, cancellationToken)
            .ConfigureAwait(false);
        if (
            !status.Running
            || status.NetworkRevision != expected
            || status.CliDirectory != cliBaseDirectory
        )
        {
            throw new InvalidOperationException("后台目录或网络版本已变化, 请刷新.");
        }
        var request = Guid.NewGuid();
        var file = NetworkCredential.FilePath(cliBaseDirectory, networkId, request);
        var key = await Task.Run(
                () => NetworkCredential.Derive(networkName.Span, password.Span),
                cancellationToken
            )
            .ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            NetworkCredential.Save(file, key, false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
        try
        {
            return await RequestAsync(
                    cliBaseDirectory,
                    Prefix(networkId) + $"N{expected:N}{request:N}",
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>退出当前网络, 清除活动凭据和测量会话, 同时移除旧网络的地址和发现设置.</summary>
    /// <param name="cliBaseDirectory">运行目录.</param>
    /// <param name="expected">编辑前网络版本.</param>
    /// <param name="cancellationToken">取消等待.</param>
    /// <param name="networkId">本机网络编号.</param>
    /// <returns>已退出的后台状态.</returns>
    public static Task<DaemonStatus> LeaveNetworkAsync(
        string cliBaseDirectory,
        Guid expected,
        CancellationToken cancellationToken = default,
        int networkId = 1
    ) => RequestAsync(cliBaseDirectory, Prefix(networkId) + $"L{expected:N}", cancellationToken);

    /// <summary>按当前列表提交完整的固定路径变更, 旧基准被拒绝.</summary>
    /// <param name="cliBaseDirectory">运行目录.</param>
    /// <param name="paths">新路径集.</param>
    /// <param name="expected">编辑前路径集.</param>
    /// <param name="cancellationToken">取消等待.</param>
    /// <param name="networkId">本机网络编号.</param>
    /// <param name="revision">目标网络编辑版本, 旧版本拒绝提交.</param>
    /// <returns>提交后的状态.</returns>
    public static Task<DaemonStatus> UpdatePathsAsync(
        string cliBaseDirectory,
        PeerPath[] paths,
        PeerPath[] expected,
        CancellationToken cancellationToken = default,
        int networkId = 1,
        Guid revision = default
    ) =>
        RequestAsync(
            cliBaseDirectory,
            Prefix(networkId)
                + $"P{revision:N}"
                + JsonSerializer.Serialize(
                    new PathUpdate(expected, paths),
                    VelaJson.Default.PathUpdate
                ),
            cancellationToken
        );

    /// <summary>显式开关单跳发现, 默认不参与.</summary>
    /// <param name="cliBaseDirectory">运行目录.</param>
    /// <param name="enabled">期望状态.</param>
    /// <param name="expected">编辑前状态.</param>
    /// <param name="cancellationToken">取消等待.</param>
    /// <param name="networkId">本机网络编号.</param>
    /// <param name="revision">目标网络编辑版本, 旧版本拒绝提交.</param>
    /// <returns>提交后的状态.</returns>
    public static Task<DaemonStatus> SetDiscoveryAsync(
        string cliBaseDirectory,
        bool enabled,
        bool expected,
        CancellationToken cancellationToken = default,
        int networkId = 1,
        Guid revision = default
    ) =>
        RequestAsync(
            cliBaseDirectory,
            Prefix(networkId) + $"D{revision:N}{(expected ? 1 : 0)}{(enabled ? 1 : 0)}",
            cancellationToken
        );

    /// <summary>单独修改当前网络的推荐自动添加许可, 不能借此开启发现.</summary>
    /// <param name="cliBaseDirectory">运行目录.</param>
    /// <param name="enabled">期望状态.</param>
    /// <param name="expected">编辑前状态.</param>
    /// <param name="cancellationToken">取消等待.</param>
    /// <param name="networkId">本机网络编号.</param>
    /// <param name="revision">目标网络编辑版本.</param>
    /// <returns>后台实际提交后的状态.</returns>
    public static Task<DaemonStatus> SetAutoAddAsync(
        string cliBaseDirectory,
        bool enabled,
        bool expected,
        CancellationToken cancellationToken = default,
        int networkId = 1,
        Guid revision = default
    ) =>
        RequestAsync(
            cliBaseDirectory,
            Prefix(networkId) + $"T{revision:N}{(expected ? 1 : 0)}{(enabled ? 1 : 0)}",
            cancellationToken
        );

    /// <summary>接受一条仍然有效的推荐并独立尝试认证, 可明确指定本机固定映射.</summary>
    /// <param name="cliBaseDirectory">运行目录.</param>
    /// <param name="id">后台返回的推荐编号.</param>
    /// <param name="cancellationToken">取消等待.</param>
    /// <param name="networkId">本机网络编号.</param>
    /// <param name="revision">目标网络编辑版本, 旧版本拒绝提交.</param>
    /// <param name="advertise">本机固定公网端点, 省略时采用推荐中的本机身份.</param>
    /// <returns>提交后的状态.</returns>
    public static Task<DaemonStatus> AcceptSuggestionAsync(
        string cliBaseDirectory,
        string id,
        CancellationToken cancellationToken = default,
        int networkId = 1,
        Guid revision = default,
        string? advertise = null
    )
    {
        if (
            id.Length != 48
            || !id.All(char.IsAsciiHexDigit)
            || advertise is not null && !PeerPath.IsPublicEndpoint(advertise)
        )
        {
            throw new ArgumentException("请使用完整推荐编号和有效的固定公网映射.");
        }
        return RequestAsync(
            cliBaseDirectory,
            Prefix(networkId) + $"A{revision:N}" + id + (advertise is null ? "" : "|" + advertise),
            cancellationToken
        );
    }

    /// <summary>本次发现期间忽略推荐.</summary>
    /// <param name="cliBaseDirectory">运行目录.</param>
    /// <param name="id">后台返回的推荐编号.</param>
    /// <param name="cancellationToken">取消等待.</param>
    /// <param name="networkId">本机网络编号.</param>
    /// <param name="revision">目标网络编辑版本, 旧版本拒绝提交.</param>
    /// <returns>提交后的状态.</returns>
    public static Task<DaemonStatus> IgnoreSuggestionAsync(
        string cliBaseDirectory,
        string id,
        CancellationToken cancellationToken = default,
        int networkId = 1,
        Guid revision = default
    ) =>
        RequestAsync(
            cliBaseDirectory,
            Prefix(networkId) + $"I{revision:N}" + id,
            cancellationToken
        );
}
