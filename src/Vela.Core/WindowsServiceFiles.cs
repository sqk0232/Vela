using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Vela.Core;

/// <summary>只共享后台确需的配置, 桌面密码及显示信息继续由原用户独占.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsServiceFiles
{
    private const FileSystemRights FolderRights =
        FileSystemRights.ReadAndExecute | FileSystemRights.CreateFiles;
    private const FileSystemRights FileRights = FileSystemRights.Read | FileSystemRights.Delete;
    private static SecurityIdentifier Service => WindowsServicePackage.Sid;

    /// <summary>限定可授权的后台文件名, 不包含桌面显示信息、未知文件或任意后缀.</summary>
    /// <param name="name">不含目录的文件名.</param>
    /// <returns>是否由已有后台协议使用.</returns>
    internal static bool Shared(string name)
    {
        if (name is "vela.json" or "device.bin")
            return true;
        for (var slot = 1; slot <= 4; slot++)
            if (
                name == $"network-{slot}.bin"
                || name == $"peers-{slot}.json"
                || name == $"discovery-{slot}.bin"
                || name == $"roaming-{slot}.json"
                || name == $"shared-{slot}.json"
            )
                return true;
        return false;
    }

    /// <summary>临时网络更新仅由原用户创建, 服务只能读取准确命名的暂存文件.</summary>
    /// <param name="name">待验证的文件名.</param>
    private static bool Pending(string name) =>
        name.Length == 50
        && name.StartsWith("network-", StringComparison.Ordinal)
        && name[8] is >= '1' and <= '4'
        && name[9] == '-'
        && Guid.TryParseExact(name.AsSpan(10, 32), "N", out _)
        && name.EndsWith(".pending", StringComparison.Ordinal);

    /// <summary>只识别本包生成的两方私有 ACL. 不信任陌生文件所有者和继承授权.</summary>
    /// <param name="acl">文件访问控制.</param>
    /// <param name="user">安装发起者.</param>
    /// <param name="name">配置文件名.</param>
    /// <returns>是否为私有文件或本服务的共享文件.</returns>
    internal static bool IsPrivate(FileSecurity acl, SecurityIdentifier user, string name)
    {
        var owner = acl.GetOwner(typeof(SecurityIdentifier));
        var shared = Shared(name);
        if (!acl.AreAccessRulesProtected || (owner != user && !(shared && owner == Service)))
            return false;
        bool foundUser = false;
        foreach (
            FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier))
        )
        {
            if (rule.AccessControlType != AccessControlType.Allow)
                return false;
            if (rule.IdentityReference == user)
                foundUser = true;
            else if (rule.IdentityReference != Service || !(shared || Pending(name)))
                return false;
        }
        return foundUser;
    }

    /// <summary>在临时文件创建时指定最终权限, 原子替换后用户仍可读写和收回所有权.</summary>
    /// <param name="path">最终目标, 不能根据随机临时文件名决定权限.</param>
    /// <param name="writer">实际写入令牌.</param>
    /// <param name="active">仅服务进程持有的来源.</param>
    /// <returns>不继承目录权限的私有描述符.</returns>
    internal static FileSecurity Security(
        string path,
        SecurityIdentifier writer,
        WindowsServicePackage? active
    )
    {
        var name = Path.GetFileName(path);
        var user = active?.Owner ?? writer;
        var security = new FileSecurity();
        security.SetOwner(writer);
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(
            new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow)
        );
        if (active is not null)
        {
            if (
                writer != Service
                || !Shared(name)
                || !string.Equals(
                    Path.GetDirectoryName(path),
                    Path.Combine(active.Source, "Config"),
                    StringComparison.OrdinalIgnoreCase
                )
            )
                throw new UnauthorizedAccessException();
            security.AddAccessRule(
                new FileSystemAccessRule(
                    Service,
                    FileSystemRights.FullControl,
                    AccessControlType.Allow
                )
            );
        }
        else if (
            Pending(name)
            && HasGrant(new DirectoryInfo(Path.GetDirectoryName(path)!).GetAccessControl())
        )
            security.AddAccessRule(
                new FileSystemAccessRule(Service, FileSystemRights.Read, AccessControlType.Allow)
            );
        return security;
    }

    /// <summary>仅认可本次明确添加的、不向子项继承的服务权限.</summary>
    /// <param name="acl">原配置目录的访问控制.</param>
    internal static bool HasGrant(DirectorySecurity acl) =>
        acl.GetAccessRules(true, false, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Any(rule =>
                rule.IdentityReference == Service
                && rule.AccessControlType == AccessControlType.Allow
                && rule.InheritanceFlags == InheritanceFlags.None
                && rule.FileSystemRights == (FolderRights | FileSystemRights.Synchronize)
            );

    /// <summary>在部署和注册前逐个核对原用户所有权与服务授权状态, 不改动文件.</summary>
    /// <param name="package">本次安装.</param>
    internal static void Preflight(WindowsServicePackage package)
    {
        var folder = Config(package);
        if (HasGrant(folder.GetAccessControl()))
            throw new UnauthorizedAccessException("配置目录已有服务授权.");
        foreach (var file in folder.EnumerateFiles().Where(file => Shared(file.Name)))
        {
            using var stream = OpenChecked(file, package.Owner, out var access);
            if (
                access.GetOwner(typeof(SecurityIdentifier)) != package.Owner
                || access
                    .GetAccessRules(true, true, typeof(SecurityIdentifier))
                    .Cast<FileSystemAccessRule>()
                    .Any(rule => rule.IdentityReference != package.Owner)
            )
                throw new UnauthorizedAccessException("配置文件已有额外授权.");
        }
    }

    /// <summary>配置目录必须由实际发起者拥有, 仅以该用户身份修改权限.</summary>
    private static DirectoryInfo Config(WindowsServicePackage package)
    {
        using var current = WindowsIdentity.GetCurrent();
        var folder = new DirectoryInfo(Path.Combine(package.Source, "Config"));
        ServiceRemoval.CheckDirectory(folder.FullName);
        if (
            current.User != package.Owner
            || folder.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) != package.Owner
        )
            throw new UnauthorizedAccessException();
        return folder;
    }

    /// <summary>核实文件类型、链接数及描述符后保持只读占用, 避免授权期间被替换.</summary>
    private static FileStream OpenChecked(
        FileInfo file,
        SecurityIdentifier user,
        out FileSecurity access
    )
    {
        ServiceRemoval.CheckFile(file.FullName);
        var stream = file.OpenRead();
        try
        {
            access = file.GetAccessControl();
            if (
                !WindowsPackage.IsSingleLink(stream.SafeFileHandle)
                || !IsPrivate(access, user, file.Name)
            )
                throw new UnauthorizedAccessException();
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>只改变授权, 不改内容. 先占用并验证所有文件, 中途失败只恢复本轮已写入的 ACL.</summary>
    /// <param name="package">安装发起者及配置位置.</param>
    /// <param name="grant">安装时授权, 卸载及失败回退时撤销.</param>
    internal static void Change(WindowsServicePackage package, bool grant)
    {
        var folder = Config(package);
        var acl = folder.GetAccessControl();
        var rule = new FileSystemAccessRule(Service, FolderRights, AccessControlType.Allow);
        if (grant)
            acl.AddAccessRule(rule);
        else
            acl.RemoveAccessRuleSpecific(rule);
        var files =
            new List<(FileInfo File, FileStream Guard, FileSecurity Access, byte[] Original)>();
        int written = 0;
        try
        {
            foreach (var file in folder.EnumerateFiles())
            {
                if (!Shared(file.Name) && !(Pending(file.Name) && !grant))
                    continue;
                var guard = OpenChecked(file, package.Owner, out var access);
                files.Add((file, guard, access, access.GetSecurityDescriptorBinaryForm()));
                if (grant)
                    access.AddAccessRule(
                        new FileSystemAccessRule(Service, FileRights, AccessControlType.Allow)
                    );
                else
                {
                    if (access.GetOwner(typeof(SecurityIdentifier)) == Service)
                        access.SetOwner(package.Owner);
                    access.RemoveAccessRuleAll(
                        new FileSystemAccessRule(
                            Service,
                            FileSystemRights.FullControl,
                            AccessControlType.Allow
                        )
                    );
                }
            }
            foreach (var item in files)
            {
                item.File.SetAccessControl(item.Access);
                written++;
            }
            folder.SetAccessControl(acl);
        }
        catch
        {
            // 原身份不能把文件所有权转给服务. 失败后已转归原用户的文件保留用户所有权, 只恢复访问规则.
            var incomplete = false;
            for (var index = written - 1; index >= 0; index--)
            {
                var item = files[index];
                try
                {
                    item.Access.SetSecurityDescriptorBinaryForm(
                        item.Original,
                        AccessControlSections.Access
                    );
                    item.File.SetAccessControl(item.Access);
                }
                catch (Exception error) when (ServiceInstallation.IsExpected(error))
                {
                    incomplete = true;
                }
            }
            if (incomplete)
                throw new System.ComponentModel.Win32Exception(WindowsSetup.Incomplete);
            throw;
        }
        finally
        {
            foreach (var item in files)
                item.Guard.Dispose();
        }
    }
}
