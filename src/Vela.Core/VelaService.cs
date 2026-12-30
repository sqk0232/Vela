namespace Vela.Core;

/// <summary>本机服务管理器的只读查询结果. 仅 Missing 允许启动窗口进程.</summary>
public enum VelaService
{
    Unknown,
    Missing,
    Stopped,
    Running,
    Unavailable,
}
