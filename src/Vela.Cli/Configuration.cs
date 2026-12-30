using System.Text.Json;
using Vela.Core;

namespace Vela.Cli;

/// <summary>程序目录下的私有配置. 不修改已有文件的权限.</summary>
internal static class Configuration
{
    /// <summary>专用服务读取原安装配置, 其他模式继续使用本地程序目录.</summary>
    internal static string DirectoryPath =>
        OperatingSystem.IsWindows() && WindowsServicePackage.Active is { } service
            ? service.Source
            : AppContext.BaseDirectory;
    internal static string Folder => Path.Combine(DirectoryPath, "Config");
    internal static string FilePath => Path.Combine(Folder, "vela.json");

    /// <summary>在同一目录原子创建初始配置, 不覆盖已有内容.</summary>
    internal static void Initialize() => Save(new(), false);

    /// <summary>按同目录替换写入, 失败保留原配置.</summary>
    /// <param name="policy">待保存的选路参数.</param>
    /// <param name="overwrite">是否允许更新现有文件.</param>
    internal static void Save(RoutePolicy policy, bool overwrite)
    {
        policy.Validate();
        PrivateFileStore.Write(
            FilePath,
            overwrite,
            stream => JsonSerializer.Serialize(stream, policy, VelaJson.Default.RoutePolicy)
        );
    }

    /// <summary>读取并校验当前配置, 不写入默认值.</summary>
    /// <returns>经范围检查的阈值.</returns>
    internal static RoutePolicy Load()
    {
        if (!File.Exists(FilePath))
        {
            throw new FileNotFoundException($"请先执行 vela config init, 缺少 {FilePath}");
        }
        PrivateFileStore.CheckConfig(Folder, FilePath);

        var policy =
            JsonSerializer.Deserialize(File.ReadAllBytes(FilePath), VelaJson.Default.RoutePolicy)
            ?? throw new InvalidDataException("配置不能为空.");
        policy.Validate();
        return policy;
    }
}
