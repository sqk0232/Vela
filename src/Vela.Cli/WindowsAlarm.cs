using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Vela.Cli;

/// <summary>Windows 支持的单次高精度等待. 复用本机匿名句柄, 不更改系统计时设置.</summary>
internal sealed partial class WindowsAlarm : WaitHandle
{
    /// <summary>仅申请设置和等待本进程匿名计时器所需权限.</summary>
    internal WindowsAlarm() => SafeWaitHandle = CreateWaitableTimerExW(0, 0, 2, 0x00100002);

    /// <summary>用相对微秒数重新设置本次等待. 只由拥有该计时器的调度循环调用.</summary>
    /// <param name="microseconds">正的相对等待微秒数.</param>
    /// <returns>不支持高精度或设置失败时返回假.</returns>
    internal bool Arm(long microseconds)
    {
        long due = -10 * microseconds;
        return !SafeWaitHandle.IsInvalid
            && SetWaitableTimer(SafeWaitHandle, in due, 0, 0, 0, 0) != 0;
    }

    /// <summary>等待单次截止. 不支持高精度或创建失败时由调用者使用原来的普通到期检查.</summary>
    /// <param name="microseconds">相对等待微秒数.</param>
    /// <param name="token">调度循环停止信号.</param>
    /// <returns>是否收到一次高精度通知.</returns>
    internal static async Task<bool> TryWaitAsync(long microseconds, CancellationToken token)
    {
        using var timer = new WindowsAlarm();
        if (!timer.Arm(microseconds))
        {
            return false;
        }
        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var registration = ThreadPool.RegisterWaitForSingleObject(
            timer,
            static (state, timeout) => ((TaskCompletionSource<bool>)state!).TrySetResult(!timeout),
            completion,
            50,
            true
        );
        try
        {
            return await completion.Task.WaitAsync(token);
        }
        finally
        {
            registration.Unregister(null);
        }
    }

    /// <summary>创建自动复位的高精度计时器.</summary>
    /// <param name="attributes">默认安全属性.</param>
    /// <param name="name">空名称.</param>
    /// <param name="flags">高精度标志.</param>
    /// <param name="access">同步及修改计时状态权限.</param>
    /// <returns>独占的本机句柄.</returns>
    [LibraryImport("kernel32.dll")]
    private static partial SafeWaitHandle CreateWaitableTimerExW(
        nint attributes,
        nint name,
        uint flags,
        uint access
    );

    /// <summary>设置单次相对截止, 不唤醒休眠系统.</summary>
    /// <param name="timer">计时器句柄.</param>
    /// <param name="due">负的相对时间, 单位为 100 ns.</param>
    /// <param name="period">零表示单次.</param>
    /// <param name="callback">无 APC 回调.</param>
    /// <param name="state">无用户数据.</param>
    /// <param name="resume">不唤醒休眠设备.</param>
    /// <returns>非零表示成功.</returns>
    [LibraryImport("kernel32.dll")]
    private static partial int SetWaitableTimer(
        SafeWaitHandle timer,
        in long due,
        int period,
        nint callback,
        nint state,
        int resume
    );
}
