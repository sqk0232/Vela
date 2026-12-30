namespace Vela.Core;

/// <summary>相对同一模拟时钟的接收记录.</summary>
/// <param name="Sequence">窗口内从零开始的发送序号.</param>
/// <param name="ReceivedMs">相对于首次发送的到达时间, 单位毫秒.</param>
public readonly record struct Arrival(int Sequence, double ReceivedMs);
