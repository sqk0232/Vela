using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Vela.Core;

namespace Vela.Cli;

/// <summary>本机 Windows 管道. ACL 拒绝网络登录, 服务端另行核对客户端令牌.</summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsPipe
{
    /// <summary>创建仅允许本地进程账号和服务发起者访问的显式 DACL, 禁止继承. 此重载若指定 CurrentUserOnly 会忽略自定义 ACL.</summary>
    /// <param name="first">首次创建时禁止加入其他进程预先建立的同名管道.</param>
    /// <returns>仅供本机当前账号连接, 管理请求和只读等待使用完全相同的权限.</returns>
    internal static NamedPipeServerStream Create(bool first = false)
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        var user = identity.User ?? throw new UnauthorizedAccessException("无法识别后台用户.");
        var security = CreateSecurity(user, WindowsServicePackage.Active);
        return NamedPipeServerStreamAcl.Create(
            DaemonClient.PipeName,
            PipeDirection.InOut,
            Daemon.MaxPipeInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : 0),
            0,
            0,
            security
        );
    }

    /// <summary>拒绝网络登录, 维护者只读写数据, 仅真正服务宿主可以创建额外实例.</summary>
    /// <param name="user">进程真实用户 SID.</param>
    /// <param name="service">专用服务绑定, 临时模式为空.</param>
    /// <returns>创建时生效的管道权限.</returns>
    internal static PipeSecurity CreateSecurity(
        SecurityIdentifier user,
        WindowsServicePackage? service
    )
    {
        var security = new PipeSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(
            new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Deny
            )
        );
        security.AddAccessRule(
            new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow)
        );
        if (service is not null)
        {
            if (user != WindowsServicePackage.Sid)
                throw new UnauthorizedAccessException();
            security.AddAccessRule(
                new PipeAccessRule(
                    service.Owner,
                    PipeAccessRights.ReadWrite,
                    AccessControlType.Allow
                )
            );
        }
        return security;
    }

    // Windows 8 / Server 2012 起, processthreadsapi.h 中的两个内联函数返回借用伪句柄.
    // 仅在冒充前允许有效令牌回退到进程. 回调内必须存在当前线程的冒充令牌.
    private const nint CurrentThreadEffectiveToken = -6;
    private const nint CurrentThreadToken = -5;

    /// <summary>只允许已确认未提升的交互式后台启动配套桌面.</summary>
    internal static bool IsUnelevated =>
        ReadIdentity(CurrentThreadEffectiveToken) is { Elevated: false };

    /// <summary>读取完整请求后逐次核对有效身份. 同步冒充期间只查询并比对令牌.</summary>
    /// <param name="server">已读到数据的服务端管道.</param>
    /// <returns>专用服务核对安装用户 SID, 普通实例还核对提升状态.</returns>
    internal static bool Accepts(NamedPipeServerStream server)
    {
        if (ReadIdentity(CurrentThreadEffectiveToken) is not { } owner)
        {
            return false;
        }
        var accepted = false;
        if (WindowsServicePackage.Active is { } service)
        {
            if (new SecurityIdentifier(owner.Sid, 0) != WindowsServicePackage.Sid)
                return false;
            server.RunAsClient(() =>
                accepted =
                    ReadIdentity(CurrentThreadToken) is { } caller
                    && new SecurityIdentifier(caller.Sid, 0) == service.Owner
            );
        }
        else
            server.RunAsClient(() => accepted = MatchesCaller(owner.Sid, owner.Elevated));
        return accepted;
    }

    /// <summary>仅使用当前线程的冒充令牌核对请求者. 缺少令牌或读取失败时拒绝.</summary>
    /// <param name="sid">冒充前取得的完整用户 SID.</param>
    /// <param name="elevated">冒充前的令牌提升状态.</param>
    /// <returns>请求者与预期身份一致时返回 true.</returns>
    internal static bool MatchesCaller(ReadOnlySpan<byte> sid, bool elevated) =>
        ReadIdentity(CurrentThreadToken) is { } caller
        && caller.Elevated == elevated
        && sid.SequenceEqual(caller.Sid);

    /// <summary>在同一线程上读取用户和提升标志. 返回独立 SID 副本, 不保留指向栈缓冲区的指针.</summary>
    /// <param name="token">本次查询借用的令牌伪句柄.</param>
    /// <returns>二进制 SID 和实际提升状态, 无法完整读取时返回 null.</returns>
    private static unsafe (byte[] Sid, bool Elevated)? ReadIdentity(nint token)
    {
        const int tokenUser = 1;
        const int tokenElevation = 20;
        // SDK 的 TOKEN_USER_MAX_SIZE. SID_AND_ATTRIBUTES 包含指针和按指针对齐的 DWORD.
        var header = 2 * sizeof(nint);
        var capacity = header + SecurityIdentifier.MaxBinaryLength;
        byte* buffer = stackalloc byte[capacity];
        if (
            GetTokenInformation(token, tokenUser, buffer, capacity, out var written) == 0
            || written < header + SecurityIdentifier.MinBinaryLength
            || written > capacity
        )
        {
            return null;
        }

        var sid = *(byte**)buffer;
        if (
            sid < buffer + header
            || sid > buffer + written - SecurityIdentifier.MinBinaryLength
            || IsValidSid(sid) == 0
        )
        {
            return null;
        }
        var length = GetLengthSid(sid);
        int elevated;
        if (
            length < SecurityIdentifier.MinBinaryLength
            || length > buffer + written - sid
            || GetTokenInformation(token, tokenElevation, &elevated, sizeof(int), out written) == 0
            || written != sizeof(int)
        )
        {
            return null;
        }
        return (new ReadOnlySpan<byte>(sid, length).ToArray(), elevated != 0);
    }

    /// <summary>读取 Windows 令牌的指定信息项.</summary>
    /// <param name="token">当前线程借用的令牌伪句柄.</param>
    /// <param name="informationClass">用户或提升状态.</param>
    /// <param name="buffer">本次调用的输出缓冲区.</param>
    /// <param name="length">缓冲区字节数.</param>
    /// <param name="written">成功时返回实际字节数.</param>
    /// <returns>成功返回非零.</returns>
    [LibraryImport("advapi32.dll")]
    private static unsafe partial int GetTokenInformation(
        nint token,
        int informationClass,
        void* buffer,
        int length,
        out int written
    );

    /// <summary>验证 SID 版本和子授权项数量.</summary>
    /// <param name="sid">已检查头部范围的 SID.</param>
    /// <returns>有效时返回非零.</returns>
    [LibraryImport("advapi32.dll")]
    private static unsafe partial int IsValidSid(byte* sid);

    /// <summary>查询已验证 SID 的二进制长度.</summary>
    /// <param name="sid">通过 IsValidSid 验证的 SID.</param>
    /// <returns>SID 所占字节数.</returns>
    [LibraryImport("advapi32.dll")]
    private static unsafe partial int GetLengthSid(byte* sid);
}
