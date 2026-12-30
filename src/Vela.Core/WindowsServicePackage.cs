using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Vela.Core;

/// <summary>将服务映像与用户可修改的程序隔离. 目录由原 CLI 路径和安装用户唯一确定.</summary>
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsServicePackage
{
    internal const string Account = @"NT SERVICE\Vela";

    // 固定服务名对应的 Windows 服务 SID (sc.exe showsid Vela). 注册后再次向 LSA 核对.
    internal static readonly SecurityIdentifier Sid = new(
        "S-1-5-80-2265271533-3015803-3017651200-1975686183-3350233480"
    );
    private static readonly SecurityIdentifier Admin = new(
        WellKnownSidType.BuiltinAdministratorsSid,
        null
    );
    private static readonly SecurityIdentifier SystemUser = new(
        WellKnownSidType.LocalSystemSid,
        null
    );

    /// <summary>仅在 SCM 启动的专用虚拟账号进程中设置, 不从环境变量获取.</summary>
    internal static WindowsServicePackage? Active { get; private set; }

    /// <summary>发起窗口的用户 SID.</summary>
    internal SecurityIdentifier Owner { get; }

    /// <summary>原安装的 CLI 目录, 保留与普通 CLI 相同的末尾分隔符.</summary>
    internal string Source { get; }

    /// <summary>专用的服务程序目录. 不在可由用户替换的桌面目录下加载 DLL.</summary>
    internal string Root { get; }

    /// <summary>由本机路径和令牌生成固定命令. 不传递密码、密钥或任意命令行.</summary>
    internal string Command =>
        $"\"{Path.Combine(Root, "vela.exe")}\" service {Owner.Value} \"{Path.TrimEndingDirectorySeparator(Source)}\"";

    /// <summary>规范化调用方及配置位置, 只接受普通本地绝对路径.</summary>
    /// <param name="directory">配套 CLI 目录.</param>
    /// <param name="owner">已校验的发起者.</param>
    internal WindowsServicePackage(string directory, SecurityIdentifier owner)
    {
        if (
            !Path.IsPathFullyQualified(directory)
            || directory.StartsWith(@"\\", StringComparison.Ordinal)
            || directory.IndexOfAny(['%', '"', '\0']) >= 0
            || !owner.IsAccountSid()
        )
            throw new UnauthorizedAccessException();
        Owner = owner;
        Source =
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory))
            + Path.DirectorySeparatorChar;
        var id = SHA256.HashData(
            Encoding.UTF8.GetBytes(owner.Value + "|" + Source.ToUpperInvariant())
        );
        Root = Path.Combine(
            Path.GetPathRoot(Source)!,
            "Vela.Service-" + Convert.ToHexString(id.AsSpan(0, 16))
        );
    }

    /// <summary>在服务派发前核实真实进程账号、服务登录及程序位置, 拒绝普通用户冒充.</summary>
    /// <param name="owner">SCM 中固定的安装用户 SID.</param>
    /// <param name="directory">SCM 中固定的配置所属目录.</param>
    internal static void Bind(string owner, string directory)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var package = new WindowsServicePackage(directory, new SecurityIdentifier(owner));
        if (
            identity.User != Sid
            || !new WindowsPrincipal(identity).IsInRole(
                new SecurityIdentifier(WellKnownSidType.ServiceSid, null)
            )
            || !string.Equals(
                Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
                package.Root,
                StringComparison.OrdinalIgnoreCase
            )
            || Active is not null
        )
            throw new UnauthorizedAccessException();
        Active = package;
    }

    /// <summary>注册后由 Windows 再次确认固定服务 SID. 解析失败应回退新注册.</summary>
    internal static void VerifyAccount()
    {
        try
        {
            if (new NTAccount(Account).Translate(typeof(SecurityIdentifier)) != Sid)
                throw new UnauthorizedAccessException();
        }
        catch (SystemException error)
            when (error is IdentityNotMappedException || error.GetType() == typeof(SystemException))
        {
            throw new UnauthorizedAccessException("无法识别专用服务账号.", error);
        }
    }

    /// <summary>原子创建受保护的同盘目录. 读取源文件时使用原窗口令牌, 仅复制内嵌清单已批准的字节.</summary>
    /// <param name="caller">调用窗口身份.</param>
    /// <param name="hashes">当前桌面程序的内嵌清单.</param>
    internal void Create(WindowsIdentity caller, Dictionary<string, string> hashes)
    {
        CreateExclusive(Root, Protection());
        try
        {
            foreach (var (name, digest) in hashes)
            {
                var path = Path.Combine(Root, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var input = WindowsIdentity.RunImpersonated(
                    caller.AccessToken,
                    () => File.OpenRead(Path.Combine(Source, name))
                );
                using var output = new FileStream(
                    path,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None
                );
                input.CopyTo(output);
                output.Position = 0;
                if (Convert.ToHexString(SHA256.HashData(output)) != digest)
                    throw new IOException("配套程序已变化.");
            }
            File.WriteAllLines(
                Path.Combine(Root, "service-cli.txt"),
                hashes.Select(pair => $"{pair.Value} {pair.Key}")
            );
            SetAdministratorOwner(new DirectoryInfo(Root));
            Verify();
        }
        catch
        {
            // 只有成功独占创建且尚未交给 SCM 的目录可走这个清理分支.
            DeleteFiles(Root, hashes.Keys);
            throw;
        }
    }

    /// <summary>提升后的默认所有者可能仍是原用户, 必须在交给 SCM 前归属管理员组.</summary>
    /// <param name="folder">独占创建的受保护目录.</param>
    private static void SetAdministratorOwner(DirectoryInfo folder)
    {
        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("服务目录含链接.");
            if (entry is DirectoryInfo child)
            {
                var access = new DirectorySecurity();
                access.SetOwner(Admin);
                child.SetAccessControl(access);
                SetAdministratorOwner(child);
            }
            else if (entry is FileInfo file)
            {
                var access = new FileSecurity();
                access.SetOwner(Admin);
                file.SetAccessControl(access);
            }
        }
    }

    /// <summary>只有本机管理员和系统可写, 虚拟账号仅有读取执行权限.</summary>
    /// <returns>创建时即应用的权限.</returns>
    internal static DirectorySecurity Protection()
    {
        var security = new DirectorySecurity();
        security.SetOwner(Admin);
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { Admin, SystemUser, Sid })
            security.AddAccessRule(
                new FileSystemAccessRule(
                    sid,
                    sid == Sid ? FileSystemRights.ReadAndExecute : FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow
                )
            );
        return security;
    }

    /// <summary>拒绝预置目录, 在创建时指定不可继承上级写权限的 DACL.</summary>
    /// <param name="path">经验证卷根下的专用目录.</param>
    /// <param name="security">管理员控制的权限.</param>
    internal static unsafe void CreateExclusive(string path, DirectorySecurity security)
    {
        fixed (byte* descriptor = security.GetSecurityDescriptorBinaryForm())
        {
            var attributes = new Attributes { Length = sizeof(Attributes), Security = descriptor };
            if (CreateDirectoryW(path, &attributes) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    /// <summary>按受保护的本次服务清单核实文件, 不要求更新后的桌面包与旧服务二进制相同.</summary>
    /// <returns>可安全移除的服务文件名.</returns>
    internal IEnumerable<string> Verify()
    {
        var root = new DirectoryInfo(Root);
        ServiceRemoval.CheckDirectory(Root);
        var acl = root.GetAccessControl();
        if (!acl.AreAccessRulesProtected || acl.GetOwner(typeof(SecurityIdentifier)) != Admin)
            throw new UnauthorizedAccessException();
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Inspect(root);
        if (!files.Remove("service-cli.txt"))
            throw new InvalidDataException("缺少服务文件清单.");
        using var reader = File.OpenText(Path.Combine(Root, "service-cli.txt"));
        var expected = WindowsPackage.ReadHashes(reader);
        if (
            files.Count != expected.Count
            || files.Any(pair =>
                !expected.TryGetValue(pair.Key, out var hash) || hash != pair.Value
            )
        )
            throw new InvalidDataException("服务目录内容已变化.");
        return files.Keys;

        void Inspect(DirectoryInfo folder)
        {
            Check(folder.GetAccessControl());
            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("服务程序不能含链接.");
                if (entry is DirectoryInfo child)
                    Inspect(child);
                else if (entry is FileInfo file)
                {
                    Check(file.GetAccessControl());
                    using var stream = file.OpenRead();
                    if (!WindowsPackage.IsSingleLink(stream.SafeFileHandle))
                        throw new IOException("服务程序不能含硬链接.");
                    files.Add(
                        Path.GetRelativePath(Root, file.FullName),
                        Convert.ToHexString(SHA256.HashData(stream))
                    );
                }
            }
        }

        static void Check(FileSystemSecurity security)
        {
            var owner = security.GetOwner(typeof(SecurityIdentifier));
            if (owner != Admin && owner != SystemUser)
                throw new UnauthorizedAccessException();
            foreach (
                FileSystemAccessRule rule in security.GetAccessRules(
                    true,
                    true,
                    typeof(SecurityIdentifier)
                )
            )
                if (
                    rule.IdentityReference != Admin
                    && rule.IdentityReference != SystemUser
                    && (
                        rule.IdentityReference != Sid
                        || (
                            rule.FileSystemRights
                            & ~(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize)
                        ) != 0
                    )
                )
                    throw new UnauthorizedAccessException();
        }
    }

    /// <summary>服务停止并删除后仅移除清单内容, 遇到其他文件保留目录.</summary>
    internal void Remove()
    {
        var files = Verify();
        // 先在同卷原子改名, 即使文件释放有延迟也不会留下占用下次安装路径的半包.
        var retired = Root + ".retired-" + Guid.NewGuid().ToString("N");
        Directory.Move(Root, retired);
        DeleteFiles(retired, files);
    }

    /// <summary>清理固定目录下已核实的文件及空父目录, 不递归删除未知项.</summary>
    /// <param name="root">本轮独占创建或已安全改名的目录.</param>
    /// <param name="names">已核实的相对文件名.</param>
    private static void DeleteFiles(string root, IEnumerable<string> names)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names.Append("service-cli.txt"))
        {
            var path = Path.Combine(root, name);
            if (File.Exists(path))
                File.Delete(path);
            for (
                var parent = Path.GetDirectoryName(path)!;
                parent != root;
                parent = Path.GetDirectoryName(parent)!
            )
                folders.Add(parent);
        }
        foreach (var path in folders.OrderByDescending(path => path.Length))
            if (Directory.Exists(path))
                Directory.Delete(path);
        Directory.Delete(root);
    }

    /// <summary>Win32 SECURITY_ATTRIBUTES.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct Attributes
    {
        internal int Length;
        internal byte* Security;
        internal int Inherit;
    }

    /// <summary>只创建新的最后一级目录.</summary>
    [LibraryImport(
        "kernel32.dll",
        SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16
    )]
    private static unsafe partial int CreateDirectoryW(string path, Attributes* attributes);
}
