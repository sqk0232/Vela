using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Vela.Cli;

/// <summary>避免后台继承调用方重定向的控制台管道, 使父命令能及时收到 EOF.</summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsHandles
{
    /// <summary>仅在即将退出的启动器进程中清除已重定向句柄的继承位.</summary>
    internal static void DetachRedirects()
    {
        if (Console.IsInputRedirected)
        {
            Detach(-10);
        }
        if (Console.IsOutputRedirected)
        {
            Detach(-11);
        }
        if (Console.IsErrorRedirected)
        {
            Detach(-12);
        }
    }

    /// <summary>保留句柄本身及其余标志, 忽略宿主没有提供的标准句柄.</summary>
    /// <param name="id">Windows 标准句柄编号.</param>
    private static void Detach(int id)
    {
        var handle = GetStdHandle(id);
        if (handle != 0 && handle != -1 && SetHandleInformation(handle, 1, 0) == 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    /// <summary>取得进程标准句柄.</summary>
    /// <param name="id">标准句柄编号.</param>
    /// <returns>借用的原生句柄.</returns>
    [LibraryImport("kernel32.dll")]
    private static partial nint GetStdHandle(int id);

    /// <summary>按位更新句柄标志.</summary>
    /// <param name="handle">目标句柄.</param>
    /// <param name="mask">需要改变的位.</param>
    /// <param name="flags">新标志.</param>
    /// <returns>非零表示成功.</returns>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int SetHandleInformation(nint handle, uint mask, uint flags);
}
