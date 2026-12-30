using System.Security.Cryptography;
using System.Text;

namespace Vela.Core;

/// <summary>只在本地设置时进行高成本派生. 文件只含联合派生值, 不保留输入或网络名摘要.</summary>
internal static class NetworkCredential
{
    /// <summary>由两项无回显输入派生网络凭据. 名称作为带版本域的盐, 密码不可复用网络名.</summary>
    /// <param name="name">网络名.</param>
    /// <param name="password">共享口令.</param>
    /// <returns>需按密钥保护和擦除的派生值.</returns>
    internal static byte[] Derive(ReadOnlySpan<char> name, ReadOnlySpan<char> password)
    {
        if (
            name.Length is < 1 or > 64
            || name.Trim().Length != name.Length
            || password.Length is < 12 or > 128
            || password.Trim().Length != password.Length
            || name.SequenceEqual(password)
        )
        {
            throw new ArgumentException(
                "网络名须 1 至 64 字符, 密码须 12 至 128 字符, 两者须不同且首尾不能留空白."
            );
        }
        var distinct = 0;
        for (int i = 0; i < password.Length; i++)
        {
            if (char.IsControl(password[i]))
            {
                throw new ArgumentException("密码不能包含控制字符.");
            }
            if (!password[..i].Contains(password[i]))
            {
                distinct++;
            }
        }
        if (distinct < 6)
        {
            throw new ArgumentException("请使用包含至少六种不同字符的高强度密码.");
        }
        foreach (var c in name)
        {
            if (char.IsControl(c))
            {
                throw new ArgumentException("网络名不能包含控制字符.");
            }
        }
        Span<byte> salt = stackalloc byte[256];
        try
        {
            ReadOnlySpan<byte> prefix = "Vela/v1/network/"u8;
            prefix.CopyTo(salt);
            var length = new UTF8Encoding(false, true).GetBytes(name, salt[prefix.Length..]);
            return Rfc2898DeriveBytes.Pbkdf2(
                password,
                salt[..(prefix.Length + length)],
                600_000,
                HashAlgorithmName.SHA256,
                32
            );
        }
        catch (EncoderFallbackException)
        {
            throw new ArgumentException("输入不是有效的 Unicode 文本.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(salt);
        }
    }

    /// <summary>固定活动文件和本机私有暂存文件, 不接受来自 IPC 的路径.</summary>
    /// <param name="directory">实际 CLI 目录.</param>
    /// <param name="request">本次更新标识, 空值表示活动凭据.</param>
    /// <param name="networkId">本机编号.</param>
    /// <returns>受限绝对路径.</returns>
    internal static string FilePath(string directory, int networkId, Guid? request = null)
    {
        if (
            !Path.IsPathFullyQualified(directory)
            || OperatingSystem.IsWindows() && directory.StartsWith(@"\\", StringComparison.Ordinal)
        )
        {
            throw new ArgumentException("请使用本机 CLI 目录.");
        }
        return Path.Combine(
            directory,
            "Config",
            request is null
                ? $"network-{networkId}.bin"
                : $"network-{networkId}-{request:N}.pending"
        );
    }

    /// <summary>按私有权限写入已派生值, 无覆盖时用于客户端暂存.</summary>
    /// <param name="path">私有文件路径.</param>
    /// <param name="key">待保存的联合凭据.</param>
    /// <param name="overwrite">是否替换已有值.</param>
    internal static void Save(string path, byte[] key, bool overwrite) =>
        PrivateFileStore.Write(path, overwrite, stream => stream.Write(key));

    /// <summary>校验文件权限和长度, 未加入时返回空.</summary>
    /// <param name="path">活动凭据或暂存文件.</param>
    /// <returns>调用者须清除的派生值.</returns>
    internal static byte[]? Read(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path) && new FileInfo(path).LinkTarget is null)
        {
            return null;
        }
        var key = PrivateFileStore.ReadPrivate(path, 32);
        if (key.Length != 32 || key.AsSpan().IndexOfAnyExcept(key[0]) < 0)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new InvalidDataException("网络凭据文件无效.");
        }
        return key;
    }
}
