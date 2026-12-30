using AwAUI.Desktop;
using AwAUI.Graphics;
using AwAUI.Imaging;
using Vela.AwAUI.ViewModels;
using Vela.AwAUI.Views;
using Vela.Core;

namespace Vela.AwAUI;

/// <summary>桌面应用入口, 窗口关闭后等待会话清理.</summary>
internal static class Program
{
    /// <summary>窗口与应用程序使用同一个内嵌的多尺寸图标.</summary>
    /// <returns>由窗口宿主在退出后释放的图标.</returns>
    internal static Bitmap LoadIcon()
    {
        using var stream = typeof(Program).Assembly.GetManifestResourceStream(
            "Vela.AwAUI.Vela.ico"
        )!;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return IcoCodec.Decode(bytes);
    }

    /// <summary>在主线程运行窗口, 随后清空输入并释放本次会话.</summary>
    /// <param name="args">窗口启动参数.</param>
    /// <returns>窗口退出码.</returns>
    [STAThread]
    private static async Task<int> Main(string[] args)
    {
        var maintenance = false;
        if (
            OperatingSystem.IsWindows()
            && args is [WindowsSetup.Install or WindowsSetup.Remove or WindowsSetup.Maintain, ..]
        )
        {
            // 维护窗口须留在原 STA 线程. 只有已验证的维护请求才继续进入应用.
            var result = WindowsSetup.RunAsync(args).GetAwaiter().GetResult();
            if (result != 0 || args[0] != WindowsSetup.Maintain)
                return result;
            args = [];
            maintenance = true;
        }
        using var icon = LoadIcon();
        using var app = AwAppBuilder.Create();
        await using var model = new MainViewModel(maintenance: maintenance);
        var page = new MainPage(model);
        ServiceTray? tray = null;
        if (OperatingSystem.IsWindows() && !maintenance && Environment.UserInteractive)
            app.ConfigureMountedHost(
                (host, _) =>
                {
                    if (
                        global::AwAUI.UI.Application.Current?.WindowManager?.MainWindow
                            is { } window
                        && window.Host == host
                        && OperatingSystem.IsWindows()
                    )
                        tray = ServiceTray.Attach(window, model, page.ConcealPasswords);
                }
            );
        try
        {
            return app.UseStyleSheet(MainPage.Css)
                .Run(
                    args,
                    _ => page,
                    window =>
                    {
                        window.Icon = icon;
                        window.Title = maintenance ? "Vela · 管理员维护" : "Vela";
                        window.Size = new(1100, 780);
                        window.MinWidth = 800;
                        window.MinHeight = 600;
                    }
                );
        }
        finally
        {
            tray?.Dispose();
            // 部分宿主结束消息循环时不会卸载根组件.
            page.ClearNetworkInputs();
        }
    }
}
