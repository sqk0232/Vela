using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Vela.Core;

/// <summary>在普通窗口和管理员进程两侧校验固定发布布局、配套文件、所有者及替换权限.</summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsPackage
{
    private const FileSystemRights Writes =
        FileSystemRights.Write
        | FileSystemRights.Delete
        | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.ChangePermissions
        | FileSystemRights.TakeOwnership;
    private static readonly SecurityIdentifier SystemSid = new(
        WellKnownSidType.LocalSystemSid,
        null
    );
    private static readonly SecurityIdentifier AdminSid = new(
        WellKnownSidType.BuiltinAdministratorsSid,
        null
    );

    /// <summary>仅允许同一发布包内的桌面入口及 cli 目录. 不接受网络盘或可展开的环境变量.</summary>
    /// <param name="directory">调用窗口使用的 CLI 目录.</param>
    /// <param name="protect">安装前是否允许保护本程序专用目录.</param>
    /// <returns>已核验的配套程序清单.</returns>
    internal static Dictionary<string, string> Verify(string directory, bool protect)
    {
        var desktop = Environment.ProcessPath ?? throw new IOException("无法核对桌面程序.");
        var root = Path.GetDirectoryName(desktop)!;
        if (
            !string.Equals(
                Path.GetFileName(desktop),
                "Vela.exe",
                StringComparison.OrdinalIgnoreCase
            )
            || !string.Equals(
                Path.Combine(root, "cli"),
                Path.TrimEndingDirectorySeparator(directory),
                StringComparison.OrdinalIgnoreCase
            )
            || !string.Equals(
                Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
                root,
                StringComparison.OrdinalIgnoreCase
            )
            || root.StartsWith(@"\\", StringComparison.Ordinal)
            || root.Contains('%')
            || new DriveInfo(Path.GetPathRoot(root)!).DriveType != DriveType.Fixed
        )
            throw new InstallationException("请从本地完整的 Vela 桌面安装包运行。");
        using var source =
            Assembly.GetEntryAssembly()?.GetManifestResourceStream("Vela.ServiceCli")
            ?? throw new InstallationException("请使用含配套后台校验信息的 Vela 桌面发行包。");
        using var reader = new StreamReader(source);
        var hashes = ReadHashes(reader);
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException();
        VerifyTree(new DirectoryInfo(root), user, hashes, protect);
        return hashes;
    }

    /// <summary>读取固定的程序清单, 禁止额外目录穿越、配置文件、设备路径和重复项.</summary>
    /// <param name="reader">嵌入清单或受保护的服务清单.</param>
    /// <returns>配套文件相对路径及其哈希.</returns>
    internal static Dictionary<string, string> ReadHashes(TextReader reader)
    {
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length <= 65 || line[64] != ' ' || !line[..64].All(char.IsAsciiHexDigit))
                throw new IOException("程序清单无效.");
            var name = line[65..];
            if (
                name.Split('\\')
                    .Any(part =>
                        part.Length == 0
                        || part.EndsWith('.')
                        || part.EndsWith(' ')
                        || part.Equals("Config", StringComparison.OrdinalIgnoreCase)
                        || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                    )
                || name.Equals("service-cli.txt", StringComparison.OrdinalIgnoreCase)
                || !hashes.TryAdd(name, line[..64])
            )
                throw new IOException("程序清单含无效路径.");
        }
        if (!hashes.ContainsKey("vela.exe"))
            throw new IOException("程序清单缺少后台入口.");
        return hashes;
    }

    /// <summary>只允许保护由当前账号持有、风险完全来自继承的专用目录. 拒绝陌生文件和额外链接.</summary>
    /// <param name="root">桌面根目录.</param>
    /// <param name="user">原窗口用户.</param>
    /// <param name="hashes">内置 CLI 清单.</param>
    /// <param name="protect">允许本次收紧根目录权限.</param>
    internal static void VerifyTree(
        DirectoryInfo root,
        SecurityIdentifier user,
        Dictionary<string, string> hashes,
        bool protect
    )
    {
        var cli = Path.Combine(root.FullName, "cli");
        ServiceRemoval.CheckInstallation(cli);
        ServiceRemoval.CheckFile(Path.Combine(root.FullName, "Vela.exe"));
        if (!hashes.ContainsKey("vela.exe") || root.Parent is null)
            throw new IOException("无法核对配套程序.");
        for (var ancestor = root.Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            // 上级只需防止移走或替换下一级. 卷根本身不能被删除.
            var required =
                FileSystemRights.DeleteSubdirectoriesAndFiles
                | FileSystemRights.ChangePermissions
                | FileSystemRights.TakeOwnership
                | (ancestor.Parent is null ? 0 : FileSystemRights.Delete);
            if (HasForeignWrite(ancestor.GetAccessControl(), user, required))
                throw new InstallationException(
                    "上级目录允许他人替换程序，请使用仅自己可写的本地目录。"
                );
        }
        var insecure = false;
        var remaining = new HashSet<string>(hashes.Keys, StringComparer.OrdinalIgnoreCase);
        CheckDirectory(root);
        if (remaining.Count != 0)
            throw new InstallationException("配套后台文件缺失，请重新解压完整的 Vela 安装包。");
        if (!insecure)
            return;
        if (!protect)
            throw new InstallationException("其他账号可改写本程序，请检查专用目录权限。");

        // 仅改变根目录的继承. 子项须由 Windows 自动继承, 受保护的私有配置文件不改 ACL.
        var original = root.GetAccessControl();
        var secured = ProtectDirectory(original, user);
        root.SetAccessControl(secured);
        try
        {
            VerifyTree(root, user, hashes, false);
        }
        catch
        {
            // 未完成目录保护时恢复本次改动, 不授予新权限, 不操作服务.
            var restore = root.GetAccessControl();
            restore.SetSecurityDescriptorBinaryForm(
                original.GetSecurityDescriptorBinaryForm(),
                AccessControlSections.Access
            );
            root.SetAccessControl(restore);
            throw new InstallationException(
                "目录保护未通过复核，已恢复原权限，请使用私有安装目录。"
            );
        }

        void CheckDirectory(DirectoryInfo folder)
        {
            var relative = Path.GetRelativePath(root.FullName, folder.FullName);
            var config = relative.Equals(@"cli\Config", StringComparison.OrdinalIgnoreCase);
            var folderAccess = folder.GetAccessControl();
            if (config && WindowsServiceFiles.HasGrant(folderAccess))
                folderAccess.PurgeAccessRules(WindowsServicePackage.Sid);
            CheckSecurity(folderAccess);
            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("安装目录不能含链接.");
                if (entry is DirectoryInfo child)
                {
                    var key = Path.GetRelativePath(cli, child.FullName);
                    if (
                        !config
                        && (
                            child.FullName == cli
                            || (relative == "." && child.Name == "licenses")
                            || key == "Config"
                            || hashes.Keys.Any(name =>
                                name.StartsWith(key + @"\", StringComparison.OrdinalIgnoreCase)
                            )
                        )
                    )
                        CheckDirectory(child);
                    else
                        throw new IOException("发现未识别的程序子目录.");
                    continue;
                }
                var file = (FileInfo)entry;
                var access = file.GetAccessControl();
                if (config)
                {
                    if (!WindowsServiceFiles.IsPrivate(access, user, file.Name))
                        throw new InstallationException("请核实配置文件的所有者和私有权限。");
                }
                else
                    CheckSecurity(access);
                using var stream = file.OpenRead();
                if (!IsSingleLink(stream.SafeFileHandle))
                    throw new IOException("安装目录不能含硬链接.");
                if (config)
                    continue;
                if (relative == "." || relative == "licenses")
                {
                    if (
                        (
                            relative == "."
                            && file.Name.Equals("Vela.exe", StringComparison.OrdinalIgnoreCase)
                        )
                        || file.Name
                            is "LICENSE.TXT"
                                or "LICENSE-AwAUI.txt"
                                or "THIRD-PARTY-NOTICES.TXT"
                                or "README.md"
                                or "VERSION"
                    )
                        continue;
                    throw new InstallationException(
                        "目录包含其他程序或文件，请使用独立的 Vela 发行包目录。"
                    );
                }
                var path = Path.GetRelativePath(cli, file.FullName);
                if (
                    !remaining.Remove(path)
                    || Convert.ToHexString(SHA256.HashData(stream)) != hashes[path]
                )
                    throw new InstallationException(
                        "后台文件与当前发行包不一致，请重新解压完整的 Vela 安装包。"
                    );
            }
        }

        void CheckSecurity(FileSystemSecurity acl)
        {
            if (!Trusted(acl.GetOwner(typeof(SecurityIdentifier)), user))
                throw new InstallationException("安装目录包含非本账号所有的文件。");
            if (!HasForeignWrite(acl, user, Writes))
                return;
            if (
                acl.GetOwner(typeof(SecurityIdentifier)) != user
                || acl.AreAccessRulesProtected
                || acl.GetAccessRules(true, false, typeof(SecurityIdentifier))
                    .Cast<FileSystemAccessRule>()
                    .Any(rule =>
                        rule.AccessControlType == AccessControlType.Allow
                        && !Trusted(rule.IdentityReference, user)
                    )
            )
                throw new InstallationException("目录含额外写入授权，请在私有目录使用完整发行包。");
            insecure = true;
        }
    }

    /// <summary>在内存中生成专用目录的安全描述符. 保留原可信主体的继承范围, 不修改输入描述符.</summary>
    /// <param name="original">已验证的原始目录权限.</param>
    /// <param name="user">用户授权时的目录所有者.</param>
    /// <returns>仅包含原可信授权及当前用户修改权限的描述符.</returns>
    internal static DirectorySecurity ProtectDirectory(
        DirectorySecurity original,
        SecurityIdentifier user
    )
    {
        if (original.GetOwner(typeof(SecurityIdentifier)) != user)
            throw new UnauthorizedAccessException();
        var secured = new DirectorySecurity();
        secured.SetAccessRuleProtection(true, false);
        foreach (
            FileSystemAccessRule rule in original.GetAccessRules(
                true,
                true,
                typeof(SecurityIdentifier)
            )
        )
        {
            if (rule.AccessControlType == AccessControlType.Deny)
                throw new InstallationException("目录有额外拒绝规则，请使用独立的私有目录。");
            if (Trusted(rule.IdentityReference, user))
                secured.AddAccessRule(rule);
        }
        secured.AddAccessRule(
            new FileSystemAccessRule(
                user,
                FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow
            )
        );
        return secured;
    }

    /// <summary>只允许当前用户、本机管理员组和系统拥有程序或替换其内容.</summary>
    private static bool Trusted(IdentityReference? sid, SecurityIdentifier user) =>
        sid == user || sid == SystemSid || sid == AdminSid;

    /// <summary>保守检查有效授权. 不以拒绝规则推断覆盖其他允许规则.</summary>
    internal static bool HasForeignWrite(
        FileSystemSecurity acl,
        SecurityIdentifier user,
        FileSystemRights mask
    )
    {
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier));
        return !Trusted(acl.GetOwner(typeof(SecurityIdentifier)), user)
            || rules.Count == 0
            || rules
                .Cast<FileSystemAccessRule>()
                .Any(rule =>
                    rule.AccessControlType == AccessControlType.Allow
                    && !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)
                    && !Trusted(rule.IdentityReference, user)
                    && (rule.FileSystemRights & mask) != 0
                );
    }

    /// <summary>查询 FILE_STANDARD_INFO 的链接计数, 读取失败也拒绝操作.</summary>
    internal static unsafe bool IsSingleLink(SafeFileHandle handle)
    {
        byte* data = stackalloc byte[24];
        return GetFileInformationByHandleEx(handle, 1, data, 24) != 0 && *(uint*)(data + 16) == 1;
    }

    /// <summary>按已打开的文件句柄查询文件标准信息.</summary>
    [LibraryImport("kernel32.dll")]
    private static unsafe partial int GetFileInformationByHandleEx(
        SafeFileHandle handle,
        int info,
        byte* data,
        uint size
    );
}
