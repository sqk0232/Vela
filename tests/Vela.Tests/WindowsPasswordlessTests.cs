using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Vela.Cli;
using Vela.Core;
using Xunit;

namespace Vela.Tests;

/// <summary>离线核验专用服务身份及本机配置边界. 不调用系统提权或注册服务.</summary>
public sealed partial class LifecycleTests
{
    /// <summary>注册严格绑定发起者 SID、原目录、同盘受保护副本及专用服务账号.</summary>
    [SupportedOSPlatform("windows")]
    [Fact]
    public void DedicatedRegistrationRequiresOriginalUserAndPackage()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var current = WindowsIdentity.GetCurrent();
        var package = new WindowsServicePackage(AppContext.BaseDirectory, current.User!);
        var account = WindowsServicePackage.Account;
        Assert.Equal(@"NT SERVICE\Vela", account);
        Assert.Equal(Path.GetPathRoot(package.Source), Path.GetPathRoot(package.Root));
        Assert.NotEqual(package.Source, package.Root);
        Assert.Contains(current.User!.Value, package.Command);
        Assert.True(WindowsServiceControl.MatchesDedicated(package, package.Command, account));
        Assert.False(
            WindowsServiceControl.MatchesDedicated(package, package.Command, current.Name)
        );
        Assert.False(
            WindowsServiceControl.MatchesDedicated(package, package.Command, "LocalSystem")
        );
        Assert.False(
            WindowsServiceControl.MatchesDedicated(package, package.Command + " extra", account)
        );
        Assert.False(
            WindowsServiceControl.MatchesDedicated(
                package,
                package.Command.Replace(current.User.Value, "S-1-5-18"),
                account
            )
        );
        Assert.False(
            WindowsServiceControl.MatchesDedicated(
                package,
                package.Command.Replace(package.Root, package.Source),
                account
            )
        );
        Assert.Throws<UnauthorizedAccessException>(() =>
            WindowsServicePackage.Bind(current.User.Value, package.Source)
        );
        Assert.Null(WindowsServicePackage.Active);
        var protection = WindowsServicePackage.Protection();
        Assert.True(protection.AreAccessRulesProtected);
        var rules = protection
            .GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToArray();
        Assert.Equal(3, rules.Length);
        Assert.DoesNotContain(rules, rule => rule.IdentityReference == current.User);
        var service = Assert.Single(
            rules,
            rule => rule.IdentityReference == WindowsServicePackage.Sid
        );
        Assert.Equal(
            FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize,
            service.FileSystemRights
        );
    }

    /// <summary>清单不能把配置、额外目录、重复项或数据流作为服务程序复制.</summary>
    [SupportedOSPlatform("windows")]
    [Theory]
    [InlineData(@"..\file.dll")]
    [InlineData(@"Config\network-1.bin")]
    [InlineData(@"c:\file.dll")]
    [InlineData(@"data:stream")]
    [InlineData(@"VELA.EXE")]
    [InlineData(@"service-cli.txt")]
    public void ServiceManifestRejectsUnsafeEntry(string name)
    {
        if (!OperatingSystem.IsWindows())
            return;
        var hash = new string('0', 64);
        using var reader = new StringReader($"{hash} vela.exe\n{hash} {name}");
        Assert.Throws<IOException>(() => WindowsPackage.ReadHashes(reader));
    }

    /// <summary>原地授权、网络暂存和回收不改变原数据. 只有已知后台文件可共享, 新建文件也必须遵守边界.</summary>
    [SupportedOSPlatform("windows")]
    [Fact]
    public void ServiceSharesOnlyNecessaryFilesAndPreservesDesktopSecrets()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var current = WindowsIdentity.GetCurrent();
        var root = Directory.CreateTempSubdirectory("vela-private-");
        var package = new WindowsServicePackage(root.FullName, current.User!);
        try
        {
            var config = Path.Combine(root.FullName, "Config");
            var folder = new DirectoryInfo(config);
            string[] names =
            [
                "device.bin",
                "network-1.bin",
                "network-4.bin",
                "discovery-2.bin",
                "peers-3.json",
                "vela.json",
                "network-1.bin.desktop",
                "network-1.bin.machine",
                "network-5.bin",
                "unrelated.bin",
            ];
            foreach (var name in names)
                PrivateFileStore.Write(
                    Path.Combine(config, name),
                    false,
                    stream => stream.Write("unchanged"u8)
                );
            var original = names.ToDictionary(
                name => name,
                name =>
                    new FileInfo(Path.Combine(config, name))
                        .GetAccessControl()
                        .GetSecurityDescriptorBinaryForm()
            );
            WindowsServiceFiles.Preflight(package);
            WindowsServiceFiles.Change(package, true);
            Assert.True(WindowsServiceFiles.HasGrant(folder.GetAccessControl()));
            Assert.Throws<UnauthorizedAccessException>(() =>
                WindowsServiceFiles.Preflight(package)
            );
            for (int index = 0; index < names.Length; index++)
            {
                var name = names[index];
                var path = Path.Combine(config, name);
                var access = new FileInfo(path).GetAccessControl();
                Assert.Equal(index < 6, HasService(access));
                Assert.Equal("unchanged"u8.ToArray(), PrivateFileStore.ReadPrivate(path, 128));
                if (index >= 6)
                {
                    Assert.Equal(original[name], access.GetSecurityDescriptorBinaryForm());
                    Assert.Throws<UnauthorizedAccessException>(() =>
                        WindowsServiceFiles.Security(path, WindowsServicePackage.Sid, package)
                    );
                }
                else
                {
                    var replacement = WindowsServiceFiles.Security(
                        path,
                        WindowsServicePackage.Sid,
                        package
                    );
                    Assert.True(WindowsServiceFiles.IsPrivate(replacement, current.User!, name));
                    Assert.Equal(
                        WindowsServicePackage.Sid,
                        replacement.GetOwner(typeof(SecurityIdentifier))
                    );
                    Assert.False(
                        WindowsServiceFiles.IsPrivate(replacement, current.User!, name + ".desktop")
                    );
                }
            }
            var pending = NetworkCredential.FilePath(root.FullName, 1, Guid.NewGuid());
            PrivateFileStore.Write(pending, false, stream => stream.Write("pending"u8));
            Assert.True(HasService(new FileInfo(pending).GetAccessControl()));
            WindowsServiceFiles.Change(package, false);
            Assert.False(WindowsServiceFiles.HasGrant(folder.GetAccessControl()));
            Assert.False(HasService(new FileInfo(pending).GetAccessControl()));
            foreach (var name in names)
            {
                var access = new FileInfo(Path.Combine(config, name)).GetAccessControl();
                // SetSecurityInfo 可标记 DACL_AUTO_INHERITED, 核实所有者、实际 ACE 和保护位.
                Assert.True(access.AreAccessRulesProtected);
                Assert.Equal(current.User, access.GetOwner(typeof(SecurityIdentifier)));
                var actual = new RawSecurityDescriptor(access.GetSecurityDescriptorBinaryForm(), 0);
                var baseline = new RawSecurityDescriptor(original[name], 0);
                Assert.Equal(
                    baseline.DiscretionaryAcl!.Cast<GenericAce>(),
                    actual.DiscretionaryAcl!.Cast<GenericAce>()
                );
            }
            WindowsServiceFiles.Preflight(package);
        }
        finally
        {
            root.Delete(true);
        }

        [SupportedOSPlatform("windows")]
        static bool HasService(FileSecurity security) =>
            security
                .GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Any(rule => rule.IdentityReference == WindowsServicePackage.Sid);
    }

    /// <summary>预检不接受缺失或不归发起者的配置目录, 其他文件无授权副作用.</summary>
    [SupportedOSPlatform("windows")]
    [Fact]
    public void ServicePreflightRejectsUnownedOrMissingConfigBeforeGrant()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var current = WindowsIdentity.GetCurrent();
        var root = Directory.CreateTempSubdirectory("vela-preflight-");
        try
        {
            var package = new WindowsServicePackage(root.FullName, current.User!);
            Assert.ThrowsAny<IOException>(() => WindowsServiceFiles.Preflight(package));
            var config = Directory.CreateDirectory(Path.Combine(root.FullName, "Config"));
            var original = config.GetAccessControl().GetSecurityDescriptorBinaryForm();
            var other = new WindowsServicePackage(
                root.FullName,
                new SecurityIdentifier("S-1-5-21-1-2-3-1001")
            );
            Assert.Throws<UnauthorizedAccessException>(() => WindowsServiceFiles.Preflight(other));
            File.WriteAllText(Path.Combine(config.FullName, "vela.json"), "{}");
            Assert.Throws<UnauthorizedAccessException>(() =>
                WindowsServiceFiles.Preflight(package)
            );
            Assert.Equal(original, config.GetAccessControl().GetSecurityDescriptorBinaryForm());
        }
        finally
        {
            root.Delete(true);
        }
    }

    /// <summary>服务管道禁止网络登录和维护用户创建实例, 以真实本机管道核实精确权限可用.</summary>
    [SupportedOSPlatform("windows")]
    [Fact]
    public async Task ServicePipeLimitsClientRightsAndAllowsIdentification()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var current = WindowsIdentity.GetCurrent();
        var package = new WindowsServicePackage(AppContext.BaseDirectory, current.User!);
        Assert.Throws<UnauthorizedAccessException>(() =>
            WindowsPipe.CreateSecurity(current.User!, package)
        );
        var acl = WindowsPipe.CreateSecurity(WindowsServicePackage.Sid, package);
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToArray();
        var clientRule = Assert.Single(rules, rule => rule.IdentityReference == current.User!);
        Assert.Equal(
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
            clientRule.PipeAccessRights
        );
        Assert.False(clientRule.PipeAccessRights.HasFlag(PipeAccessRights.CreateNewInstance));
        Assert.Contains(
            rules,
            rule =>
                rule.IdentityReference == new SecurityIdentifier(WellKnownSidType.NetworkSid, null)
                && rule.AccessControlType == AccessControlType.Deny
        );
        var name = "vela-private-" + Guid.NewGuid().ToString("N");
        // 测试进程只能创建自己所有的管道. 以维护者的最小 ACE 做真实创建与通信.
        var limited = new PipeSecurity();
        limited.SetOwner(current.User!);
        limited.SetAccessRuleProtection(true, false);
        limited.AddAccessRule(clientRule);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var server = NamedPipeServerStreamAcl.Create(
            name,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            0,
            0,
            limited
        );
        using var client = new NamedPipeClientStream(
            ".",
            name,
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
            PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification,
            HandleInheritability.None
        );
        var accept = server.WaitForConnectionAsync(timeout.Token);
        await client.ConnectAsync(timeout.Token);
        await accept;
        Assert.Equal(current.User, client.GetAccessControl().GetOwner(typeof(SecurityIdentifier)));
        var read = server.ReadExactlyAsync(new byte[1], timeout.Token);
        await client.WriteAsync("!"u8.ToArray(), timeout.Token);
        await read;
        Assert.True(WindowsPipe.Accepts(server));
    }

    /// <summary>拒绝预先占用的管道, 保持已认证服务端可以增加等待实例.</summary>
    [SupportedOSPlatform("windows")]
    [Fact]
    public void FirstServerRejectsExistingPipeName()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var first = WindowsPipe.Create(first: true);
        Assert.Throws<UnauthorizedAccessException>(() => WindowsPipe.Create(first: true));
        using var watcher = WindowsPipe.Create();
        Assert.False(watcher.IsConnected);
    }
}
