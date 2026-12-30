using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Vela.Core;
using ServiceBase = System.ServiceProcess.ServiceBase;

namespace Vela.Cli;

/// <summary>命令入口. 只预览选路, 不修改转发表.</summary>
internal static class Program
{
    private const string Usage = """
        vela [--network 1..4] <命令>          选择本机网络, network list 查看已配置网络
        vela config init | config check    创建或检查程序目录中的配置
        vela config set <字段> <值>          通过运行中的后台修改参数
        vela network add [--stdin]          仅加入空位, 不会更换已有网络
        vela network join [--stdin]         加入网络或更换凭据, 两项均不回显
        vela network status | network leave 查看网络配置状态或退出网络
        vela peer add <本端IP:端口> <对端IP:端口> [--advertise <本机固定公网IP:端口>]
        vela peer add <本节点> <对端> <路径名> <本端IP:端口> <对端IP:端口> [--advertise <本机固定公网IP:端口>]
            可用公网单播 IPv4. 本端填写实际绑定地址, 已有固定公网映射时才填写 --advertise.
        vela peer list | peer remove <路径名>
        vela discovery on | off | list     显式开关同网络单跳发现或查看建议
        vela --network 1 discovery auto-add status   查看自动添加推荐设备开关 (网络编号 1..4)
        vela --network 1 discovery auto-add on       开启, 须先开启该网络的发现, 双向认证后保存
        vela --network 1 discovery auto-add off      关闭, 保留已保存路径 (默认关闭)
        vela discovery accept <编号> [--advertise <本机固定公网IP:端口>]
        vela discovery ignore <编号>       忽略整台设备
        vela run | service                 前台或平台原生服务入口
        vela start | stop | restart        控制本地后台或已安装的用户服务
        vela status                        查看各路径的测量协议、TCP 备用 RTT 和 UDP 选路预览
        vela status --recovery             仅查看本机路径按保存顺序排列的恢复计数
        vela watch                         选路变化时刷新, 平时约每秒一次, Ctrl+C 退出
        vela status 或 watch 加 --json      保留原 JSON, 再加 --transport 可查看独立协议测量
        vela --version                     显示版本
        vela simulate [--json]             离线演示正反向劣化及恢复
        vela diagnose                      检查配置、后台与本机 UDP 回环
        未配对时空闲. 仅测量本人授权的固定对端, 不转发流量或修改系统路由.
        """;

    /// <summary>解析命令并将可预期的用户或环境错误报告到标准错误.</summary>
    /// <param name="args">命令参数.</param>
    /// <returns>成功为 0, 执行失败为 1, 语法错误为 2.</returns>
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            int? networkId = null;
            if (args is ["--network", var slot, ..] && slot is "1" or "2" or "3" or "4")
            {
                networkId = slot[0] - '0';
                args = args[2..];
                if (
                    args.Length == 0
                    || args[0] is not ("status" or "watch" or "network" or "peer" or "discovery")
                )
                {
                    throw new ArgumentException("该命令不支持按网络执行.");
                }
            }
            switch (args)
            {
                case [] or ["help"] or ["--help"] or ["-h"]:
                    Console.WriteLine(Usage);
                    break;
                case ["--version"] or ["version"]:
                    Console.WriteLine(
                        $"Vela {typeof(Program).Assembly.GetName().Version!.ToString(3)}"
                    );
                    break;
                case ["peer", ..] or ["network", ..] or ["discovery", ..]:
                    await NetworkCommands.ExecuteAsync(args, networkId);
                    break;
                case ["config", "init"]:
                    Configuration.Initialize();
                    Console.WriteLine($"已创建 {Configuration.FilePath}");
                    break;
                case ["config", "check"]:
                    NetworkCommands.Check();
                    break;
                case ["config", "set", var name, var value]:
                    await UpdateAsync(name, value);
                    break;
                case ["run"]:
                    if (await DesktopSession.IsInstalledAsync(default) == true)
                    {
                        throw new InvalidOperationException(
                            "Vela 服务已安装, 请通过服务管理器运行."
                        );
                    }
                    await Foreground.RunAsync("manual");
                    break;
                case ["service"] or ["service", _, _] when OperatingSystem.IsWindows():
                    if (args.Length == 3)
                        WindowsServicePackage.Bind(args[1], args[2]);
                    using (var service = new WindowsDaemon())
                    {
                        ServiceBase.Run(service);
                    }
                    break;
                case ["service"] when OperatingSystem.IsLinux():
                    await Foreground.RunAsync("systemd");
                    break;
                case ["_desktop"] or ["_desktop", "managed"]:
                    await Foreground.RunAsync("desktop");
                    break;
                case ["_desktop", "tray"] when OperatingSystem.IsWindows():
                    await Foreground.RunAsync("desktop", requestTray: true);
                    break;
                case ["_service", "start" or "stop"]:
                    if (!await SystemdControl.TryExecuteAsync(args[1]))
                    {
                        throw new InvalidOperationException("服务已移除, 未执行操作.");
                    }
                    break;
                case ["start"] or ["stop"] or ["restart"]:
                    if (!await SystemdControl.TryExecuteAsync(args[0]))
                    {
                        if (args[0] != "start")
                        {
                            await StopAsync();
                        }
                        if (args[0] != "stop")
                        {
                            await StartAsync();
                        }
                    }
                    break;
                case ["_daemon"]:
                    await Foreground.RunAsync("manual");
                    break;
                case ["watch"] or ["watch", "--json"] or ["watch", "--json", "--transport"]:
                    await WatchAsync(args, networkId ?? 1);
                    break;

                case ["status", "--recovery"]:
                    var recovery = await DaemonClient.RequestAsync(
                        AppContext.BaseDirectory,
                        $"{networkId ?? 1}SR",
                        default
                    );
                    if (!recovery.Running || recovery.Recovery is null)
                        throw new InvalidOperationException("后台未连接或不支持恢复诊断.");
                    Console.WriteLine(
                        JsonSerializer.Serialize(
                            recovery.Recovery,
                            typeof(RecoveryCounts[]),
                            VelaJson.Default
                        )
                    );
                    break;
                case ["status"] or ["status", "--json"] or ["status", "--json", "--transport"]:
                    var status = await ReadStatusAsync(args, networkId ?? 1, default);
                    if (args.Length >= 2)
                    {
                        Console.WriteLine(
                            JsonSerializer.Serialize(status, VelaJson.Default.DaemonStatus)
                        );
                    }
                    else
                    {
                        if (!status.Running && OperatingSystem.IsLinux())
                        {
                            Console.WriteLine(
                                (await DesktopSession.IsInstalledAsync(default)) switch
                                {
                                    true =>
                                        "systemd 用户单元已安装, 后台未连接. 请检查 systemctl --user status vela.service.",
                                    false => "未安装 systemd 用户单元.",
                                    null => "无法确定 systemd 用户单元状态.",
                                }
                            );
                        }
                        PrintStatus(status);
                    }
                    break;
                case ["simulate"] or ["simulate", "--json"]:
                    Simulate(args.Length == 2);
                    break;
                case ["diagnose"]:
                    NetworkCommands.Check();
                    PrintStatus(await DaemonClient.GetStatusAsync(AppContext.BaseDirectory));
                    await LoopbackProbe.RunAsync();
                    break;
                default:
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
            return 0;
        }
        catch (Exception error)
            when (error
                    is InvalidOperationException
                        or FormatException
                        or OverflowException
                        or IOException
                        or UnauthorizedAccessException
                        or InvalidDataException
                        or JsonException
                        or ArgumentException
                        or Win32Exception
                        or SocketException
                        or TimeoutException
                        or OperationCanceledException
            )
        {
            Console.Error.WriteLine($"执行失败: {error.Message}");
            return 1;
        }
    }

    /// <summary>以同一程序启动无窗口后台, 等待真实的状态响应.</summary>
    /// <returns>后台已就绪或启动失败.</returns>
    private static async Task StartAsync()
    {
        var directory = AppContext.BaseDirectory;
        var status = await DaemonClient.GetStatusAsync(directory);
        if (!status.Running)
        {
            if (
                OperatingSystem.IsWindows()
                && await DesktopSession.IsInstalledAsync(default) != false
            )
            {
                throw new InvalidOperationException(
                    "Vela 服务已安装或无法确认未安装, 请检查服务状态."
                );
            }
            Configuration.Load();
            var executable =
                Environment.ProcessPath
                ?? throw new FileNotFoundException("无法确定当前可执行文件.");
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = directory,
            };
            if (
                string.Equals(
                    Path.GetFileNameWithoutExtension(executable),
                    "dotnet",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                start.ArgumentList.Add(Path.Combine(directory, "vela.dll"));
            }
            start.ArgumentList.Add("_daemon");
            if (OperatingSystem.IsWindows())
            {
                WindowsHandles.DetachRedirects();
            }
            using var process = Process.Start(start) ?? throw new IOException("无法启动后台.");
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            do
            {
                await Task.Delay(50, startup.Token);
                status = await DaemonClient.GetStatusAsync(directory, startup.Token);
                if (!status.Running && process.HasExited)
                {
                    throw new IOException(
                        $"后台启动失败. {await process.StandardError.ReadToEndAsync(startup.Token)}"
                    );
                }
            } while (!status.Running);
        }
        Console.WriteLine($"后台运行中, PID {status.Pid}");
    }

    /// <summary>向本机后台请求退出, 等待释放实例锁. 不按 PID 强杀进程.</summary>
    /// <returns>实例已停止.</returns>
    private static async Task StopAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await DaemonClient.RequestAsync(AppContext.BaseDirectory, "Q", stop.Token);
        while (DaemonClient.IsActive())
        {
            await Task.Delay(25, stop.Token);
        }
        Console.WriteLine("后台已停止.");
    }

    /// <summary>更新当前运行实例上的一项配置.</summary>
    /// <param name="name">JSON 字段名.</param>
    /// <param name="value">新值.</param>
    /// <returns>更新完成.</returns>
    private static async Task UpdateAsync(string name, string value)
    {
        var directory = AppContext.BaseDirectory;
        var policy =
            (await DaemonClient.GetStatusAsync(directory)).Policy
            ?? throw new InvalidOperationException("请先启动后台.");
        var updated = name switch
        {
            "minSamples" => policy with
            {
                MinSamples = int.Parse(value, CultureInfo.InvariantCulture),
            },
            "maxAgeSeconds" => policy with
            {
                MaxAgeSeconds = int.Parse(value, CultureInfo.InvariantCulture),
            },
            "intervalMs" => policy with
            {
                IntervalMs = int.Parse(value, CultureInfo.InvariantCulture),
            },
            "confirmations" => policy with
            {
                Confirmations = int.Parse(value, CultureInfo.InvariantCulture),
            },
            "switchMargin" => policy with
            {
                SwitchMargin = double.Parse(
                    value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture
                ),
            },
            _ => throw new ArgumentException("未知配置字段."),
        };
        PrintStatus(await DaemonClient.UpdatePolicyAsync(directory, updated, policy));
    }

    /// <summary>离线执行完整周期, 最后一轮对齐当前时间.</summary>
    /// <param name="json">是否输出机器可读数组.</param>
    private static void Simulate(bool json)
    {
        var simulation = new Simulation(Configuration.Load());
        var end = DateTimeOffset.UtcNow;
        var frames = Enumerable
            .Range(1, simulation.CycleLength)
            .Select(i =>
                simulation.Next(
                    end.AddMilliseconds((i - simulation.CycleLength) * simulation.IntervalMs)
                )
            )
            .ToArray();
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(frames, VelaJson.Default.PreviewArray));
            return;
        }
        foreach (var preview in frames)
        {
            PrintPreview(preview);
        }
    }

    /// <summary>报告后台及其最新快照.</summary>
    /// <param name="status">本机后台状态.</param>
    private static void PrintStatus(DaemonStatus status)
    {
        Console.WriteLine(
            status.Running
                ? $"后台运行中, PID {status.Pid}, 启动于 {status.StartedAtUtc:O}"
                : "后台已停止."
        );
        if (status.Preview is { } preview)
        {
            Console.WriteLine(
                $"网络 {status.NetworkId} 凭据{(status.NetworkConfigured ? "已配置" : "未配置")}, 已保存 {status.Paths?.Length ?? 0} 条路径."
            );
            Console.WriteLine(
                NetworkCommands.FormatDiscovery(status)
                    + $" 可用 vela --network {status.NetworkId} discovery list 查看, discovery auto-add on 或 off 切换."
            );
            if (status.WaitingPaths > 0)
                Console.WriteLine(
                    $"本机地址不可用, {status.WaitingPaths} 条路径已暂停, 正在自动重试."
                );
            if (status.ReboundPaths > 0)
                Console.WriteLine($"{status.ReboundPaths} 条路径暂用当前本机地址, 已保存配置不变.");
            if (status.VerifiedEndpoints is not null)
                foreach (var (path, endpoint) in status.VerifiedEndpoints)
                    Console.WriteLine($"{path} 最近验证的对端地址 {endpoint}.");
            if (status.InvitationError is { } invitationError)
                Console.WriteLine(invitationError);
            Console.WriteLine(
                $"{status.Mode} {JsonSerializer.Serialize(status.Policy!, VelaJson.Default.RoutePolicy)}"
            );
            if (status.Transports is { Length: > 0 } transports)
            {
                foreach (var (index, transport) in transports.Index())
                    Console.WriteLine($"路径 {index + 1}  {FormatTransport(transport)}");
                Console.WriteLine("UDP 选路预览");
            }
            if (preview.Phase != "idle" || status.WaitingPaths == 0)
                PrintPreview(preview);
        }
    }

    /// <summary>区分未登记、正在验证和备用连通. 仅输出协议与独立测量.</summary>
    /// <param name="transport">当前授权路径的双向状态.</param>
    /// <returns>本机状态或连续观察中使用的文本.</returns>
    internal static string FormatTransport(TransportStatus transport)
    {
        var tcp = transport.TcpState switch
        {
            "unverified" => "未验证对端身份",
            "waiting" => "等待本机地址",
            "blocked" => "认证受限",
            "stopping" => "正在释放",
            "standby" => "待命",
            "probing" => "验证中",
            "ready" when transport.TcpRttMs is not null =>
                $"备用可用  RTT {Format(transport.TcpRttMs)}",
            _ => "不可用",
        };
        return $"当前测量 {transport.Selected ?? "无"}  UDP {(transport.UdpAvailable ? "可用" : "无双向响应")}  TCP {tcp}";
    }

    /// <summary>列出直连判定, 远端签名测量和待验证的两跳建议.</summary>
    /// <param name="preview">双向预览快照.</param>
    private static void PrintPreview(Preview preview)
    {
        if (preview.Phase == "idle")
        {
            Console.WriteLine("空闲. 使用 vela network join 和 vela peer add 配置授权端点.");
            return;
        }
        Console.WriteLine(
            $"第 {preview.Round} 轮 {preview.Phase} | {(preview.Synthetic ? "合成单向数据" : "认证链路测量")} | 仅预览"
        );
        foreach (var d in preview.Directions)
        {
            Console.WriteLine($"  {d.Direction}  {d.SelectedPath ?? "无"}  {d.Reason}");
            foreach (var c in d.Candidates)
            {
                var delay = preview.Synthetic
                    ? $"单向 {Format(c.DelayMs)}"
                    : $"相对额外延迟估计 {Format(c.RelativeDelayMs)}  RTT {Format(c.RttMs)}";
                Console.WriteLine(
                    $"    {c.Path, -8} {delay}  抖动 {Format(c.JitterMs)}  丢包 {Format(c.LossPercent, "%")}  样本 {c.Samples}  评分 {Format(c.Score, "")}  {c.State}"
                );
            }
        }
        foreach (var link in preview.RemoteLinks ?? [])
        {
            PrintRemote(link.From, link.To, link.Forward);
            PrintRemote(link.To, link.From, link.Reverse);
        }
        foreach (var plan in preview.RouteSuggestions ?? [])
            Console.WriteLine(
                $"  待端到端验证, 未切换 {plan.From}->{plan.To}  {string.Join(" + ", plan.Hops.Select(h => $"{h.From}->{h.To} ({h.Path})"))}  估算抖动 {Format(plan.EstimatedJitterMs)}  估算丢包 {Format(plan.EstimatedLossPercent, "%")}"
            );

        static void PrintRemote(string from, string to, Candidate sample) =>
            Console.WriteLine(
                sample.State == "tcp"
                    ? $"  远端实测 {from}->{to}  {sample.Path}  TCP RTT {Format(sample.RttMs)}"
                    : $"  远端实测 {from}->{to}  {sample.Path}  UDP RTT {Format(sample.RttMs)}  抖动 {Format(sample.JitterMs)}  丢包 {Format(sample.LossPercent, "%")}  样本 {sample.Samples}"
            );
    }

    /// <summary>区分缺测与数值零.</summary>
    /// <param name="value">指标值.</param>
    /// <param name="unit">单位.</param>
    /// <returns>用户可读文本.</returns>
    private static string Format(double? value, string unit = " ms") =>
        value is double number ? $"{number:F2}{unit}" : "—";

    /// <summary>只有文字和显式扩展 JSON 请求独立协议状态. 原 JSON 始终使用原读取命令.</summary>
    /// <param name="args">已校验的状态或观察参数.</param>
    /// <returns>是否请求独立测量扩展.</returns>
    internal static bool UseExtendedStatus(string[] args) =>
        args is [_] or [_, "--json", "--transport"];

    /// <summary>选择首轮读取协议, 后续观察沿用同一快照类型.</summary>
    /// <param name="args">已校验的状态或观察参数.</param>
    /// <param name="networkId">本机网络槽位.</param>
    /// <param name="token">读取取消信号.</param>
    /// <returns>本次查询及后续等待采用的同一种状态.</returns>
    private static Task<DaemonStatus> ReadStatusAsync(
        string[] args,
        int networkId,
        CancellationToken token
    ) =>
        UseExtendedStatus(args)
            ? DaemonClient.GetTransportStatusAsync(AppContext.BaseDirectory, networkId, token)
            : DaemonClient.GetStatusAsync(AppContext.BaseDirectory, networkId, token);

    /// <summary>只读监控同一后台, 不启动实例或增加测量频率.</summary>
    /// <param name="args">已校验的观察选项.</param>
    /// <param name="networkId">本机网络编号.</param>
    /// <returns>监控结束.</returns>
    private static async Task WatchAsync(string[] args, int networkId)
    {
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            var status = await ReadStatusAsync(args, networkId, stop.Token);
            while (!stop.IsCancellationRequested)
            {
                if (args.Length >= 2)
                {
                    Console.WriteLine(
                        JsonSerializer.Serialize(status, VelaJson.Default.DaemonStatus)
                    );
                }
                else
                {
                    PrintStatus(status);
                }
                if (!status.Running)
                {
                    break;
                }
                status = await DaemonClient.WaitForChangeAsync(
                    AppContext.BaseDirectory,
                    status,
                    stop.Token
                );
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // 用户停止监控, 不改变后台状态.
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }
}
