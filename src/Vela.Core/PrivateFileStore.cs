using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Vela.Core;

/// <summary>程序本地配置和凭据的私有文件操作.</summary>
internal static class PrivateFileStore
{
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateFolder = PrivateFile | UnixFileMode.UserExecute;

    /// <summary>在同目录以独占权限写入临时文件, 关闭后原子替换. 不修改已有目录权限.</summary>
    /// <param name="path">目标配置文件.</param>
    /// <param name="overwrite">是否替换.</param>
    /// <param name="write">写入私有内容.</param>
    internal static void Write(string path, bool overwrite, Action<FileStream> write)
    {
        var folder = Path.GetDirectoryName(path)!;
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (OperatingSystem.IsLinux())
        {
            Directory.CreateDirectory(folder, PrivateFolder);
            options.UnixCreateMode = PrivateFile;
        }
        else
        {
            Directory.CreateDirectory(folder);
        }
        CheckPath(folder, PrivateFolder);
        if (File.Exists(path) || new FileInfo(path).LinkTarget is not null)
        {
            CheckPath(path, PrivateFile);
        }
        var temp = Path.Combine(folder, Path.GetRandomFileName());
        var created = false;
        try
        {
            using (
                var stream = OperatingSystem.IsWindows()
                    ? CreatePrivate(temp, path)
                    : new FileStream(temp, options)
            )
            {
                created = true;
                CheckPath(temp, PrivateFile);
                write(stream);
            }
            File.Move(temp, path, overwrite);
        }
        finally
        {
            if (created)
            {
                File.Delete(temp);
            }
        }
    }

    /// <summary>创建时即保护文件, 临时文件也不继承上层共享 ACL.</summary>
    /// <param name="path">新文件路径.</param>
    /// <param name="destination">实际目标配置路径.</param>
    /// <returns>创建时即限定可访问主体的独占文件.</returns>
    [SupportedOSPlatform("windows")]
    private static FileStream CreatePrivate(string path, string destination)
    {
        using var account = WindowsIdentity.GetCurrent();
        var sid = account.User ?? throw new UnauthorizedAccessException("无法确定当前账号.");
        var security = WindowsServiceFiles.Security(destination, sid, WindowsServicePackage.Active);
        return new FileInfo(path).Create(
            FileMode.CreateNew,
            FileSystemRights.FullControl,
            FileShare.None,
            4096,
            FileOptions.None,
            security
        );
    }

    /// <summary>读取有长度上限的配对文件并拒绝链接或向其他用户开放的权限.</summary>
    /// <param name="path">固定文件路径.</param>
    /// <param name="limit">最大字节数.</param>
    /// <returns>读到的原始内容.</returns>
    internal static byte[] ReadPrivate(string path, int limit)
    {
        CheckPath(Path.GetDirectoryName(path)!, PrivateFolder);
        CheckPath(path, PrivateFile);
        if (OperatingSystem.IsWindows())
        {
            using var account = WindowsIdentity.GetCurrent();
            var acl = new FileInfo(path).GetAccessControl();
            var user = WindowsServicePackage.Active?.Owner ?? account.User;
            if (user is null || !WindowsServiceFiles.IsPrivate(acl, user, Path.GetFileName(path)))
                throw new UnauthorizedAccessException("配对文件权限不符合预期.");
        }
        using var stream = File.OpenRead(path);
        if (stream.Length > limit)
        {
            throw new InvalidDataException("配对文件超长.");
        }
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        return data;
    }

    /// <summary>检查既有策略文件和目录的归属边界.</summary>
    /// <param name="folder">程序配置目录.</param>
    /// <param name="file">策略文件.</param>
    internal static void CheckConfig(string folder, string file)
    {
        CheckPath(folder, PrivateFolder);
        CheckPath(file, PrivateFile);
    }

    /// <summary>拒绝配置链接和过宽的 Linux 权限, 不接管已有文件.</summary>
    /// <param name="path">需检查的路径.</param>
    /// <param name="mode">要求的 Unix 权限.</param>
    private static void CheckPath(string path, UnixFileMode mode)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new UnauthorizedAccessException($"配置路径不能是链接: {path}");
        }
        if (OperatingSystem.IsLinux() && File.GetUnixFileMode(path) != mode)
        {
            throw new UnauthorizedAccessException(
                $"请核实配置归属及权限, 目录须为 0700, 文件须为 0600: {path}"
            );
        }
    }
}
