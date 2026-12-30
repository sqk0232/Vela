using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Vela.Cli;

/// <summary>仅诊断本机回环数据收发, 不用于单向评分.</summary>
internal static class LoopbackProbe
{
    /// <summary>临时绑定两个回环端口, 逐次校验请求和回包内容.</summary>
    /// <returns>全部完成或限时失败.</returns>
    internal static async Task RunAsync()
    {
        using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var echo = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        echo.Connect((IPEndPoint)sender.Client.LocalEndPoint!);
        sender.Connect((IPEndPoint)echo.Client.LocalEndPoint!);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = timeout.Token;
        const int count = 10;
        double total = 0;
        for (var i = 0; i < count; i++)
        {
            var payload = BitConverter.GetBytes(i);
            var start = Stopwatch.GetTimestamp();
            await sender.SendAsync(payload, token);
            var request = await echo.ReceiveAsync(token);
            await echo.SendAsync(request.Buffer, token);
            var response = await sender.ReceiveAsync(token);
            total += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (!response.Buffer.AsSpan().SequenceEqual(payload))
            {
                throw new InvalidDataException("UDP 回环内容不匹配.");
            }
        }
        Console.WriteLine(
            $"实测 UDP 127.0.0.1 回环 {count}/{count}, 平均 RTT {total / count:F3} ms (含应用调度, 不代表单向延迟, 不参与选路)."
        );
    }
}
