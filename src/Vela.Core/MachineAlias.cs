using System.Security.Cryptography;
using System.Text;

namespace Vela.Core;

/// <summary>每网显式设备别名. 发现仅分享自定义值, 不分享本机默认用户名, 不参与寻址和认证.</summary>
internal static class MachineAlias
{
    private static readonly UTF8Encoding Text = new(false, true);

    /// <summary>凭据轮换时即使复用相同编号也不能取出旧信息. 不依赖随后台重启变化的修订号.</summary>
    /// <param name="path">已限制在实际后台目录的活动文件.</param>
    /// <param name="expected">保存时由输入派生的预期凭据.</param>
    /// <returns>与路径及活动凭据关联的附加熵, 文件不存在或不匹配时为空.</returns>
    internal static byte[]? Binding(string path, byte[]? expected = null)
    {
        var key = NetworkCredential.Read(path);
        if (key is null)
            return null;
        try
        {
            if (expected is not null && !CryptographicOperations.FixedTimeEquals(key, expected))
                return null;
            var stamp = File.GetLastWriteTimeUtc(path).Ticks;
            var location = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
            return HMACSHA256.HashData(
                key,
                Encoding.UTF8.GetBytes(
                    FormattableString.Invariant($"Vela/desktop/v1/{location}/{stamp}")
                )
            );
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>错误统一降级为无可用信息, 不向用户或日志转发文件内容与异常详情.</summary>
    /// <param name="error">本机文件或保护操作的异常.</param>
    /// <returns>是否可安全拒绝本次读写.</returns>
    internal static bool Unavailable(Exception error) =>
        error
            is IOException
                or InvalidDataException
                or UnauthorizedAccessException
                or CryptographicException
                or System.Security.SecurityException
                or ArgumentException
                or NotSupportedException;

    /// <summary>空字符串选择动态系统用户名. 自定义名称允许中文和内部空格.</summary>
    /// <param name="value">已将默认值转换为空串的输入.</param>
    /// <returns>是否可作为机器名称保存.</returns>
    internal static bool Valid(string value)
    {
        if (
            value.Length > 32
            || value.Length != value.Trim().Length
            || value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')
        )
            return false;
        try
        {
            return Text.GetByteCount(value) <= 128;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>读取私有别名. 旧版没有此文件或活动凭据已更换时使用默认值.</summary>
    /// <param name="status">实际后台快照.</param>
    /// <returns>自定义值, 空串表示默认, 无法访问时为空引用.</returns>
    internal static string? Read(DaemonStatus status)
    {
        if (
            status
                is not {
                    Running: true,
                    NetworkConfigured: true,
                    CliDirectory: not null,
                    Pid: > 0,
                    StartedAtUtc: not null
                }
            || status.NetworkRevision == Guid.Empty
        )
            return null;
        try
        {
            var path = NetworkCredential.FilePath(status.CliDirectory, status.NetworkId);
            var file = path + ".machine";
            if (!File.Exists(file))
                return "";
            var binding = Binding(path);
            if (binding is null)
                return null;
            var bytes = PrivateFileStore.ReadPrivate(file, 256);
            if (bytes.Length < 28)
                return null;
            using var aes = new AesGcm(
                HMACSHA256.HashData(binding, "Vela/desktop/machine/v1"u8),
                16
            );
            var clear = new byte[bytes.Length - 28];
            aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), clear);
            var text = Text.GetString(clear);
            return Valid(text) ? text : null;
        }
        catch (AuthenticationTagMismatchException)
        {
            // CLI 重新加入同一编号时可能留下旧版显示文件.
            return "";
        }
        catch (Exception error) when (Unavailable(error))
        {
            return null;
        }
    }

    /// <summary>固定待改名的本机身份, 旧网络也适用.</summary>
    /// <param name="status">编辑时的目标网络.</param>
    /// <returns>供写入时核对的标记, 无法确认时为空.</returns>
    internal static byte[]? Identity(DaemonStatus status)
    {
        try
        {
            return Binding(NetworkCredential.FilePath(status.CliDirectory!, status.NetworkId));
        }
        catch (Exception error) when (Unavailable(error))
        {
            return null;
        }
    }

    /// <summary>在短临界区内核对原值后原子更新私有别名, 不覆盖其他窗口刚保存的改名.</summary>
    /// <param name="status">操作前重新确认的实际后台及身份.</param>
    /// <param name="expected">开始编辑时的原始自定义值.</param>
    /// <param name="value">新自定义值, 留空恢复系统用户名.</param>
    /// <returns>写入并核实成功.</returns>
    /// <param name="identity">本次编辑对应的真实凭据标记.</param>
    internal static bool Save(
        DaemonStatus status,
        string? expected,
        string value,
        ReadOnlySpan<byte> identity
    )
    {
        if (expected is null || !Valid(value))
            return false;
        try
        {
            var path = NetworkCredential.FilePath(status.CliDirectory!, status.NetworkId);
            PrivateFileStore.CheckConfig(Path.GetDirectoryName(path)!, path);
            using var guard = File.OpenRead(path);
            var binding = Binding(path);
            if (binding is null || !CryptographicOperations.FixedTimeEquals(binding, identity))
                return false;
            var gateName =
                (OperatingSystem.IsWindows() ? @"Global\" : "")
                + "Vela-alias-"
                + Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant()))
                )[..24];
            using var gate = new Mutex(false, gateName);
            try
            {
                if (!gate.WaitOne(0))
                    return false;
            }
            catch (AbandonedMutexException)
            {
                // 已获得互斥量. 仍以实际私有文件为准.
            }
            try
            {
                if (Read(status) != expected)
                    return false;
                if (value == expected)
                    return true;
                var bytes = new byte[28 + Text.GetByteCount(value)];
                RandomNumberGenerator.Fill(bytes.AsSpan(0, 12));
                using var aes = new AesGcm(
                    HMACSHA256.HashData(binding, "Vela/desktop/machine/v1"u8),
                    16
                );
                aes.Encrypt(
                    bytes.AsSpan(0, 12),
                    Text.GetBytes(value),
                    bytes.AsSpan(28),
                    bytes.AsSpan(12, 16)
                );
                PrivateFileStore.Write(path + ".machine", true, stream => stream.Write(bytes));
                return Read(status) == value;
            }
            finally
            {
                gate.ReleaseMutex();
            }
        }
        catch (Exception error)
            when (Unavailable(error) || error is WaitHandleCannotBeOpenedException)
        {
            return false;
        }
    }
}
