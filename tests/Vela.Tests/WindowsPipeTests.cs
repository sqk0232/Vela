using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Vela.Cli;
using Vela.Core;
using Xunit;

namespace Vela.Tests;

/// <summary>Windows 管道逐次校验, 与其他后台生命周期用例串行执行.</summary>
public sealed partial class LifecycleTests
{
    /// <summary>与后台伪句柄路径独立, 用真实令牌句柄查询提升标志作为对照.</summary>
    /// <param name="token">测试用户的真实访问令牌.</param>
    /// <param name="informationClass">TokenElevation.</param>
    /// <param name="elevation">实际提升标志.</param>
    /// <param name="length">缓冲区大小.</param>
    /// <param name="written">返回字节数.</param>
    /// <returns>成功时返回非零.</returns>
    [DllImport("advapi32.dll")]
    private static extern int GetTokenInformation(
        SafeAccessTokenHandle token,
        int informationClass,
        out int elevation,
        int length,
        out int written
    );

    /// <summary>同一用户的两个提升值仅允许实际值, 不同 SID 和无冒充令牌均拒绝.</summary>
    [SupportedOSPlatform("windows")]
    [Fact]
    public void RequiresImpersonationAndMatchingSidAndElevation()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var account = WindowsIdentity.GetCurrent(
            TokenAccessLevels.Query | TokenAccessLevels.Duplicate
        );
        var user = account.User!;
        var sid = new byte[user.BinaryLength];
        user.GetBinaryForm(sid, 0);
        var other = (byte[])sid.Clone();
        other[^1] ^= 1;
        const int tokenElevation = 20;
        Assert.NotEqual(
            0,
            GetTokenInformation(
                account.AccessToken,
                tokenElevation,
                out var flag,
                sizeof(int),
                out var written
            )
        );
        Assert.Equal(sizeof(int), written);
        var elevated = flag != 0;
        using var original = WindowsIdentity.GetCurrent(true);
        Assert.Null(original);
        Assert.False(WindowsPipe.MatchesCaller(sid, false));
        Assert.False(WindowsPipe.MatchesCaller(sid, true));

        WindowsIdentity.RunImpersonated(
            account.AccessToken,
            () =>
            {
                Assert.True(WindowsPipe.MatchesCaller(sid, elevated));
                Assert.False(WindowsPipe.MatchesCaller(sid, !elevated));
                Assert.False(WindowsPipe.MatchesCaller(other, false));
                Assert.False(WindowsPipe.MatchesCaller(other, true));
            }
        );

        Assert.False(WindowsPipe.MatchesCaller(sid, false));
        Assert.False(WindowsPipe.MatchesCaller(sid, true));
    }

    /// <summary>同一后台先响应正常查询, 拒绝匿名令牌的完整请求, 再次接受已授权用户.</summary>
    /// <returns>后台未泄露匿名响应且已退出.</returns>
    [Fact]
    public async Task RejectsAnonymousRequestBetweenAuthorizedQueries()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = AppContext.BaseDirectory;
        Assert.False(DaemonClient.IsActive());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await using (
            var session = await DesktopSession.OpenAsync(
                directory,
                _ => Task.FromResult<bool?>(false),
                token
            )
        )
        {
            Assert.True(session.OwnsProcess);
            var first = await DaemonClient.GetStatusAsync(directory, token);
            Assert.True(first.Running);
            using var client = new NamedPipeClientStream(
                ".",
                DaemonClient.PipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                TokenImpersonationLevel.Anonymous
            );
            await client.ConnectAsync(2000, token);
            await client.WriteAsync(BitConverter.GetBytes(1), token);
            await client.WriteAsync("S"u8.ToArray(), token);
            Assert.Equal(0, await client.ReadAsync(new byte[1], token));
            Assert.Equal(first.Pid, (await DaemonClient.GetStatusAsync(directory, token)).Pid);
        }
        Assert.False(DaemonClient.IsActive());
    }
}
