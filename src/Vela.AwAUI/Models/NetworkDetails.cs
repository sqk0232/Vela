using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Vela.Core;

namespace Vela.AwAUI.Models;

/// <summary>单个已核对的本机网络显示信息. 仅名称常驻界面, 密码密文按需解开.</summary>
internal sealed class NetworkDetails
{
    private const int MaxBytes = 8192;
    private readonly byte[] _binding;
    private readonly byte[] _password;
    private readonly byte[]? _file;
    private readonly byte[]? _sessionKey;

    /// <summary>仅接收已核验的数据. 不使用自动输出成员值的记录类型.</summary>
    /// <param name="name">已验证的本机名称.</param>
    /// <param name="binding">本机凭据、文件位置及写入版本的绑定值.</param>
    /// <param name="password">受保护的密码.</param>
    /// <param name="file">本机保护文件, 仅在持久化成功时提供.</param>
    /// <param name="sessionKey">仅会话可用的临时密钥, 永不写入文件.</param>
    private NetworkDetails(
        string name,
        byte[] binding,
        byte[] password,
        byte[]? file,
        byte[]? sessionKey
    )
    {
        Name = name;
        _binding = binding;
        _password = password;
        _file = file;
        _sessionKey = sessionKey;
    }

    /// <summary>供本机界面显示的名称.</summary>
    internal string Name { get; }

    /// <summary>与已核对的网络绑定, 供本机显示信息的并发校验使用.</summary>
    internal ReadOnlySpan<byte> Identity => _binding;

    /// <summary>本机未提供持久化保护或写入失败时仅在本窗口有效.</summary>
    internal bool SessionOnly => _sessionKey is not null;

    /// <summary>凭据轮换时即使复用相同编号也不能取出旧信息. 不依赖随后台重启变化的修订号.</summary>
    /// <param name="path">已限制在实际后台目录的活动文件.</param>
    /// <param name="expected">保存时由输入派生的预期凭据.</param>
    /// <returns>与路径及活动凭据关联的附加熵, 文件不存在或不匹配时为空.</returns>
    internal static byte[]? Binding(string path, byte[]? expected = null) =>
        MachineAlias.Binding(path, expected);

    /// <summary>错误统一降级为无可用信息, 不向用户或日志转发文件内容与异常详情.</summary>
    /// <param name="error">本机文件或保护操作的异常.</param>
    /// <returns>是否可安全拒绝本次读写.</returns>
    internal static bool Unavailable(Exception error) => MachineAlias.Unavailable(error);

    /// <summary>轮询仅核对文件和绑定. 同一受保护文件复用名称, 从不为此解密密码.</summary>
    /// <param name="directory">后台报告的本机实际目录.</param>
    /// <param name="id">已配置的编号.</param>
    /// <param name="previous">上一帧缓存, 不跨身份复用.</param>
    /// <returns>可展示的已核验信息, 缺失、损坏或占用时为空.</returns>
    internal static NetworkDetails? Read(string directory, int id, NetworkDetails? previous)
    {
        try
        {
            var path = NetworkCredential.FilePath(directory, id);
            var binding = Binding(path);
            if (binding is null)
                return null;
            if (
                previous is not null
                && !CryptographicOperations.FixedTimeEquals(binding, previous._binding)
            )
                previous = null;
            if (previous?.SessionOnly == true)
                return previous;
            if (!OperatingSystem.IsWindows() || !File.Exists(path + ".desktop"))
                return null;
            var data = PrivateFileStore.ReadPrivate(path + ".desktop", MaxBytes);
            if (previous is not null && data.AsSpan().SequenceEqual(previous._file))
                return previous;
            if (data.Length <= sizeof(int))
                return null;
            var length = BinaryPrimitives.ReadInt32LittleEndian(data);
            if (length <= 0 || length >= data.Length - sizeof(int))
                return null;
            int split = sizeof(int) + length;
            var password = data[sizeof(int)..split];
            // 将密码密文也纳入名称的完整性校验, 防止替换两段或颠倒用途.
            var name = ProtectedData.Unprotect(
                data[split..],
                SHA256.HashData([.. binding, .. password]),
                DataProtectionScope.CurrentUser
            );
            try
            {
                var text = new UTF8Encoding(false, true).GetString(name);
                return text.Length is >= 1 and <= 64
                    ? new NetworkDetails(text, binding, password, data, null)
                    : null;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(name);
            }
        }
        catch (Exception error) when (Unavailable(error))
        {
            return null;
        }
    }

    /// <summary>仅在派生值与活动文件相符时保存. 避免旧表单覆盖新网络的显示信息.</summary>
    /// <param name="target">已经再次核实的后台快照.</param>
    /// <param name="name">本次输入的名称.</param>
    /// <param name="password">本次输入的密码.</param>
    /// <param name="token">关闭窗口时取消未开始的写入.</param>
    /// <returns>保存的显示信息. 不匹配返回空, 身份文件不可读时由调用方报告未确认.</returns>
    internal static NetworkDetails? Save(
        DaemonStatus target,
        char[] name,
        char[] password,
        CancellationToken token
    )
    {
        var path = NetworkCredential.FilePath(target.CliDirectory!, target.NetworkId);
        var key = NetworkCredential.Derive(name, password);
        try
        {
            token.ThrowIfCancellationRequested();
            // Windows 在身份比对和私有文件原子替换之间禁止更换活动文件.
            PrivateFileStore.CheckConfig(Path.GetDirectoryName(path)!, path);
            using var guard = File.OpenRead(path);
            var binding = Binding(path, key);
            if (binding is null)
                return null;
            var clear = Encoding.UTF8.GetBytes(password);
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    try
                    {
                        var cipher = ProtectedData.Protect(
                            clear,
                            binding,
                            DataProtectionScope.CurrentUser
                        );
                        var plainName = Encoding.UTF8.GetBytes(name);
                        byte[] protectedName;
                        try
                        {
                            protectedName = ProtectedData.Protect(
                                plainName,
                                SHA256.HashData([.. binding, .. cipher]),
                                DataProtectionScope.CurrentUser
                            );
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(plainName);
                        }
                        byte[] data = [0, 0, 0, 0, .. cipher, .. protectedName];
                        BinaryPrimitives.WriteInt32LittleEndian(data, cipher.Length);
                        var file = path + ".desktop";
                        if (File.Exists(file))
                            PrivateFileStore.ReadPrivate(file, MaxBytes);
                        token.ThrowIfCancellationRequested();
                        PrivateFileStore.Write(file, true, stream => stream.Write(data));
                        return new NetworkDetails(new string(name), binding, cipher, data, null);
                    }
                    catch (Exception error) when (Unavailable(error))
                    {
                        // 本机保护或持久化失败仍可使用网络, 界面明确提示仅本次窗口有效.
                    }
                }
                token.ThrowIfCancellationRequested();
                var sessionKey = RandomNumberGenerator.GetBytes(32);
                using var aes = new AesGcm(sessionKey, 16);
                var buffer = new byte[12 + 16 + clear.Length];
                RandomNumberGenerator.Fill(buffer.AsSpan(0, 12));
                aes.Encrypt(
                    buffer.AsSpan(0, 12),
                    clear,
                    buffer.AsSpan(28),
                    buffer.AsSpan(12, 16),
                    binding
                );
                return new NetworkDetails(new string(name), binding, buffer, null, sessionKey);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(clear);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>仅在用户点击且后台快照仍相符时调用. 再次核对本机活动文件和密文.</summary>
    /// <param name="status">当前网络详情.</param>
    /// <returns>交给只读控件的短期值, 失效时为空.</returns>
    internal string? Reveal(DaemonStatus status)
    {
        if (
            status
                is not {
                    Running: true,
                    NetworkConfigured: true,
                    Pid: > 0,
                    StartedAtUtc: not null,
                    CliDirectory: not null
                }
            || status.NetworkRevision == Guid.Empty
            || Read(status.CliDirectory, status.NetworkId, this) != this
        )
            return null;
        byte[] clear = [];
        try
        {
            if (_sessionKey is not null)
            {
                using var aes = new AesGcm(_sessionKey, 16);
                clear = new byte[_password.Length - 28];
                aes.Decrypt(
                    _password.AsSpan(0, 12),
                    _password.AsSpan(28),
                    _password.AsSpan(12, 16),
                    clear,
                    _binding
                );
            }
            else if (OperatingSystem.IsWindows())
                clear = ProtectedData.Unprotect(
                    _password,
                    _binding,
                    DataProtectionScope.CurrentUser
                );
            return clear.Length > 0 ? new UTF8Encoding(false, true).GetString(clear) : null;
        }
        catch (Exception error) when (Unavailable(error))
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    /// <summary>只在后台确认退出后移除与本次显示完全一致的私有记录, 不删除新配置.</summary>
    /// <param name="target">退出前确认过的身份.</param>
    /// <returns>本地记录已移除或无需移除.</returns>
    internal bool Forget(DaemonStatus target)
    {
        if (_file is null)
            return true;
        try
        {
            var path = NetworkCredential.FilePath(target.CliDirectory!, target.NetworkId);
            var file = path + ".desktop";
            if (
                File.Exists(file)
                && !File.Exists(path)
                && PrivateFileStore.ReadPrivate(file, MaxBytes).AsSpan().SequenceEqual(_file)
            )
                File.Delete(file);
            return true;
        }
        catch (Exception error) when (Unavailable(error))
        {
            return false;
        }
    }
}
