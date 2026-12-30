using System.ComponentModel;
using System.Diagnostics;

namespace Vela.Cli;

/// <summary>临时后台负责核对桌面程序的路径与进程, 不向桌面应用引入启动权限.</summary>
internal sealed unsafe partial class WindowsTray
{
    /// <summary>纯 CLI, 非交互会话和提升后的进程不拥有托盘.</summary>
    /// <param name="requestExit">普通驻留进程的停机回调.</param>
    /// <returns>适用时返回跟随驻留生命周期释放的图标.</returns>
    internal static WindowsTray? TryStart(Action requestExit) =>
        Environment.UserInteractive
        && WindowsPipe.IsUnelevated
        && FindDesktop(Environment.ProcessPath) is not null
            ? new WindowsTray(
                () =>
                {
                    try
                    {
                        RequestDesktopExit(AppContext.BaseDirectory);
                    }
                    finally
                    {
                        requestExit();
                    }
                },
                tray => tray.OpenDesktop(),
                lost: requestExit
            )
            : null;

    /// <summary>仅认可本地安装根下与 cli\vela.exe 配套的 Vela.exe. 不跟随文件或目录链接.</summary>
    /// <param name="processPath">当前 CLI 进程的映像路径.</param>
    /// <returns>已核对安装布局与产品信息的桌面程序路径, 不匹配时返回空.</returns>
    internal static string? FindDesktop(string? processPath)
    {
        if (
            processPath is null
            || !Path.IsPathFullyQualified(processPath)
            || processPath.StartsWith(@"\\")
        )
            return null;
        var cli = new FileInfo(processPath);
        if (
            !cli.Name.Equals("vela.exe", StringComparison.OrdinalIgnoreCase)
            || cli.Directory is not { Parent: { } root } directory
            || !directory.Name.Equals("cli", StringComparison.OrdinalIgnoreCase)
        )
            return null;
        var desktop = new FileInfo(Path.Combine(root.FullName, "Vela.exe"));
        if (!desktop.Exists || !cli.Exists)
            return null;
        try
        {
            if (((desktop.Attributes | cli.Attributes) & FileAttributes.ReparsePoint) != 0)
                return null;
            for (var folder = directory; folder is not null; folder = folder.Parent)
                if ((folder.Attributes & FileAttributes.ReparsePoint) != 0)
                    return null;
            return
                FileVersionInfo.GetVersionInfo(desktop.FullName)
                    is { OriginalFilename: "Vela.AwAUI.dll", ProductName: "Vela" }
                ? desktop.FullName
                : null;
        }
        catch (Exception error)
            when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return null;
        }
    }

    /// <summary>仅在用户选择打开时恢复同一会话的配套窗口, 没有对应窗口进程时才启动.</summary>
    private void OpenDesktop()
    {
        try
        {
            if (FindDesktop(Environment.ProcessPath) is not { } path)
                return;
            using var current = Process.GetCurrentProcess();
            var instances = Process.GetProcessesByName("Vela");
            try
            {
                foreach (var instance in instances)
                {
                    if (
                        instance.Id != current.Id
                        && instance.SessionId == current.SessionId
                        && path.Equals(
                            instance.MainModule?.FileName,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    {
                        var window = instance.MainWindowHandle;
                        if (!_stopping && window != 0 && !instance.HasExited)
                        {
                            if (IsIconic(window) != 0)
                                ShowWindowAsync(window, 9); // SW_RESTORE
                            SetForegroundWindow(window);
                        }
                        return;
                    }
                }
            }
            finally
            {
                foreach (var instance in instances)
                    instance.Dispose();
            }
            // 与启动前的最后一次核对共用只读占用, 避免路径在两者之间被替换.
            using var image = File.OpenRead(path);
            if (_stopping || FindDesktop(Environment.ProcessPath) != path)
                return;
            using var desktop = Process.Start(
                new ProcessStartInfo(path)
                {
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(path)!,
                }
            );
        }
        catch (Exception error)
            when (error
                    is IOException
                        or UnauthorizedAccessException
                        or Win32Exception
                        or InvalidOperationException
            )
        {
            // 进程或文件在核对期间变化, 留待用户下次双击重试.
        }
    }
}
