using System.Runtime.InteropServices;
using Vela.Cli;
using Xunit;

namespace Vela.Tests;

/// <summary>离线核对通知区域的原生布局与启动边界, 不调用用户桌面.</summary>
public sealed class WindowsTrayTests
{
    /// <summary>核对 Windows SDK 的 WNDCLASSW, MSG 和 NOTIFYICONDATAW, 包括指针对齐.</summary>
    [Fact]
    public void NativeLayoutsMatchWindowsSdk()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var x64 = Environment.Is64BitProcess;
        Assert.Equal(x64 ? 72 : 40, Marshal.SizeOf<WindowsTray.WindowClass>());
        Assert.Equal(x64 ? 48 : 28, Marshal.SizeOf<WindowsTray.Message>());
        Assert.Equal(x64 ? 976 : 956, Marshal.SizeOf<WindowsTray.IconData>());
        Assert.Equal(
            x64 ? 40 : 24,
            Marshal.OffsetOf<WindowsTray.IconData>(nameof(WindowsTray.IconData.Tip)).ToInt32()
        );
    }

    /// <summary>区分左键打开与右键菜单, 排除其他消息、按下和错误图标.</summary>
    [Fact]
    public void RoutesOnlyOwnIconNotifications()
    {
        if (!OperatingSystem.IsWindows())
            return;
        Assert.Equal(0x8003u, WindowsTray.Notification(0x8001, 1, 0x0203));
        Assert.Equal(0x8004u, WindowsTray.Notification(0x8001, 1, 0x0205));
        Assert.Equal(0x8004u, WindowsTray.Notification(0x8001, 1, 0x007B));
        Assert.Equal(0u, WindowsTray.Notification(0x8001, 1, 0x0201));
        Assert.Equal(0u, WindowsTray.Notification(0x8001, 1, 0x0204));
        Assert.Equal(0u, WindowsTray.Notification(0x8001, 2, 0x0205));
        Assert.Equal(0u, WindowsTray.Notification(0x8002, 1, 0x0203));
    }

    /// <summary>菜单取消、未知命令、打开均不退出. 只有退出项通知宿主并结束消息循环.</summary>
    [Fact]
    public void MenuOnlyExitsForExplicitChoice()
    {
        if (!OperatingSystem.IsWindows())
            return;
        Assert.Equal("退出", WindowsTray.ExitLabel);
        int opened = 0,
            exits = 0;
        bool Dispatch(int id) => WindowsTray.DispatchCommand(id, () => opened++, () => exits++);
        Assert.False(Dispatch(0));
        Assert.False(Dispatch(99));
        Assert.Equal(0, opened);
        Assert.False(Dispatch(1));
        Assert.Equal(1, opened);
        Assert.Equal(0, exits);
        Assert.True(Dispatch(2));
        Assert.Equal(1, exits);
        Assert.Equal(1, opened);
    }

    /// <summary>缺少配套桌面, 使用相对路径或将另一个 CLI 放到桌面位置均不得启动.</summary>
    [Fact]
    public void RejectsMissingOrMismatchedDesktop()
    {
        if (!OperatingSystem.IsWindows())
            return;
        Assert.Null(WindowsTray.FindDesktop(null));
        Assert.Null(WindowsTray.FindDesktop(@"cli\vela.exe"));
        Assert.Null(WindowsTray.FindDesktop(@"\\server\app\cli\vela.exe"));
        var root = Path.Combine(AppContext.BaseDirectory, "tray-" + Guid.NewGuid().ToString("N"));
        var cli = Path.Combine(root, "cli", "vela.exe");
        var desktop = Path.Combine(root, "Vela.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(cli)!);
        try
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "vela.exe"), cli);
            Assert.Null(WindowsTray.FindDesktop(cli));
            File.Copy(cli, desktop);
            Assert.Null(WindowsTray.FindDesktop(cli));
            Assert.Null(WindowsTray.FindDesktop(desktop));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
