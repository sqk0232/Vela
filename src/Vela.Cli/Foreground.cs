using System.Runtime.InteropServices;

namespace Vela.Cli;

/// <summary>桥接前台信号和界面父进程的管道生命周期.</summary>
internal static class Foreground
{
    /// <summary>前台时响应 Ctrl+C 和 Linux SIGTERM, 窗口模式还接受联动断开和托盘退出.</summary>
    /// <param name="mode">运行方式.</param>
    /// <param name="requestTray">配套 Windows 窗口是否请求默认托盘.</param>
    /// <returns>已完成停机.</returns>
    internal static async Task RunAsync(string mode, bool requestTray = false)
    {
        using var stop = new CancellationTokenSource();
        using var signal = OperatingSystem.IsLinux()
            ? PosixSignalRegistration.Create(
                PosixSignal.SIGTERM,
                context =>
                {
                    context.Cancel = true;
                    stop.Cancel();
                }
            )
            : null;
        ConsoleCancelEventHandler cancel = (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            var daemon = new Daemon();
            var worker = daemon.RunAsync(mode, stop.Token, requestTray);
            if (mode == "desktop")
            {
                using var input = Console.OpenStandardInput();
                // Windows 标准输入可能同步阻塞. 先交给线程池, 驻留后由重连窗口接续所有权.
                _ = Task.Run(() => daemon.FollowWindowAsync(input, stop.Token));
                if (await Task.WhenAny(daemon.DesktopStop, worker) == daemon.DesktopStop)
                {
                    stop.Cancel();
                }
            }
            await worker;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }
}
