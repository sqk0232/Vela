using System.Runtime.Versioning;
using System.ServiceProcess;

namespace Vela.Cli;

/// <summary>由 Windows 服务控制管理器托管同一后台.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsDaemon : ServiceBase
{
    private readonly CancellationTokenSource _stop = new();
    private Task? _worker;

    /// <summary>使用固定服务名并关闭自动事件日志注册.</summary>
    internal WindowsDaemon()
    {
        ServiceName = "Vela";
        AutoLog = false;
        CanShutdown = true;
    }

    /// <summary>配置校验和单实例检查在首次异步等待前完成.</summary>
    /// <param name="args">服务启动参数.</param>
    protected override void OnStart(string[] args)
    {
        _worker = new Daemon().RunAsync("windows", _stop.Token);
        if (_worker.IsCompleted)
        {
            _worker.GetAwaiter().GetResult();
        }
        _ = StopOnFailureAsync(_worker);
    }

    /// <summary>后台意外退出时通知 SCM, 避免将已故障实例显示为运行中.</summary>
    /// <param name="worker">被跟踪的后台任务.</param>
    /// <returns>已处理退出.</returns>
    private async Task StopOnFailureAsync(Task worker)
    {
        try
        {
            await worker.ConfigureAwait(false);
        }
        catch (Exception) when (worker.IsFaulted)
        {
            ExitCode = 1064;
            Stop();
        }
    }

    /// <summary>SCM 同步回调等待后台释放管道, 最多等待五秒.</summary>
    protected override void OnStop()
    {
        _stop.Cancel();
        if (_worker is { IsCompleted: false })
        {
            _worker.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
    }

    /// <summary>系统关机同样触发有界退出.</summary>
    protected override void OnShutdown() => OnStop();

    /// <summary>释放服务及取消源.</summary>
    /// <param name="disposing">是否显式释放.</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _stop.Dispose();
        }
        base.Dispose(disposing);
    }
}
