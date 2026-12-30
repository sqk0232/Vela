#if VELA_MEASURE
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Vela.Cli;
using Vela.Core;
using Xunit;
using Xunit.Abstractions;
using NetworkCredential = Vela.Core.NetworkCredential;

namespace Vela.Tests;

/// <summary>显式启用的 Windows 发行版测量. 不连接现网, 不操作系统服务.</summary>
/// <param name="log">仅输出计数和资源数据.</param>
public sealed class CliMeasurement(ITestOutputHelper log)
{
    /// <summary>本次独立测试实例的判定配置, 仅频率对照用例覆盖默认值.</summary>
    private RoutePolicy Policy { get; set; } = new(IntervalMs: 400);
    private const string CliHash =
        "57E0290D588F0CC04A0751DBB88D5EBDD609191856B10F628705B7728A9648EE";
    private long _lastPrimaryRequest;
    private long _line0Checks;
    private long _confirm;
    private long _echo;
    private bool _hot;
    private bool _staggered;
    private int _windows = 3;
    private int _pollMs = 50;
    private bool _preciseObserver;
    private bool _events;
    private bool _subscribed;
    private bool _periodicObserver;
    private bool _firstRequest;
#if VELA_INTERNAL_AOT
    private int _queryCount;
    private int _queryIntervalMs;
#endif
    private bool _fixedStream;
    private int _trial;
    private CancellationToken _primaryToken;
    private volatile bool _silent;
    private volatile TaskCompletionSource? _phase;
    private long _received;
    private long _sent;
    private readonly TaskCompletionSource<long> _primaryProbe = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    /// <summary>以主路收到首个质量帧为错峰起点, 排除启动耗时. 此前只启动了主路回环对端.</summary>
    /// <returns>主路已先行探测至少一秒.</returns>
    private async Task StaggerAsync()
    {
        var first = await _primaryProbe.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(TimeSpan.FromSeconds(1));
        log.WriteLine(
            $"primary_probe_head_start_ms={Stopwatch.GetElapsedTime(first).TotalMilliseconds:F2}"
        );
    }

    /// <summary>仅从指定的本地发行包提取已核对的 CLI, 每档重新启动.</summary>
    /// <returns>完成全部测量并关闭本次拥有的进程.</returns>
    [Fact]
    public Task MeasurePublishedCli() => RunAsync([0, 1, 4, 8]);

    /// <summary>单独测量三条邻接路径, 采样后断开并恢复第一条路径.</summary>
    /// <returns>三路径测量和恢复验证均已完成.</returns>
    [Fact]
    public Task MeasureThreePeersAndRecovery() => RunAsync([3]);

    /// <summary>限定本机后台和归档中的程序版本.</summary>
    /// <param name="counts">依次测量的路径数.</param>
    /// <returns>全部档位完成.</returns>
    private async Task RunAsync(int[] counts)
    {
        Assert.True(OperatingSystem.IsWindows());
        Assert.False(DaemonClient.IsActive());
        var root = Path.GetFullPath("../../../../../", AppContext.BaseDirectory);
        var package = Path.Combine(root, "out/0.1.0/vela-0.1.0-win-x64-cli.zip");
        using var archive = ZipFile.OpenRead(package);
        var entry = archive.Entries.Single(e => e.FullName == "vela.exe");
        using var input = entry.Open();
        Assert.Equal(CliHash, Convert.ToHexString(SHA256.HashData(input)));
        foreach (var count in counts)
        {
            await MeasureAsync(path => entry.ExtractToFile(path), NetworkTests.Pairs(count));
        }
    }

#if VELA_INTERNAL_AOT
    /// <summary>读取 Windows 进程累计周期数, 独立于 CPU 时间计数. 不用周期数换算时间.</summary>
    /// <param name="process">被测进程的借用句柄.</param>
    /// <param name="cycles">进程累计周期.</param>
    /// <returns>非零表示读取成功.</returns>
    [DllImport("kernel32.dll")]
    private static extern int QueryProcessCycleTime(nint process, out ulong cycles);

    /// <summary>单独运行, 以虚拟时间连续执行双端完整认证请求与回复. 不含套接字和等待, 不作为后台实测值.</summary>
    [Fact]
    public void MeasureSessionCost()
    {
        var path = NetworkTests.Pairs(1)[0];
        var reverse = new PeerPath(path.Remote, path.Local, path.Path, path.Peer, path.Bind);
        var key = RandomNumberGenerator.GetBytes(32);
        using var a = new ProbeSession(path, key, 0, Guid.NewGuid(), Guid.NewGuid());
        using var b = new ProbeSession(reverse, key, 0, Guid.NewGuid(), Guid.NewGuid());
        CryptographicOperations.ZeroMemory(key);
        var now = FastProbeTests.Warm(a, b);
        var frame = new byte[ProbeSession.FrameSize];
        using var process = Process.GetCurrentProcess();
        const int pairs = 20_000;
        for (int round = 0; round < 4; round++)
        {
            int verified = 0;
            Assert.NotEqual(0, QueryProcessCycleTime(process.Handle, out var start));
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < pairs; i++)
            {
                now += 15_625;
                if (i % 13 == 0)
                {
                    // 短帧序号须严格晚于对端已接收的最近一个质量时间戳.
                    var qualityAt = now - 1_000;
                    b.Accept(frame.AsSpan(0, a.Write(frame, qualityAt, 10)), qualityAt, 10);
                    a.Accept(frame.AsSpan(0, b.Write(frame, qualityAt, 10)), qualityAt, 10);
                }
                var packet = frame.AsSpan(0, ProbeSession.ConfirmSize);
                if (a.Fast.Check(now, true).Failed || !a.WriteConfirm(packet, now, 10))
                {
                    break;
                }
                var sequence = b.AcceptConfirm(packet, now + 100, 10);
                if (sequence != now || !b.WriteConfirm(packet, now + 100, 10, sequence))
                {
                    break;
                }
                a.AcceptConfirm(packet, now + 200, 10);
                if (a.Verified(now, now + 200))
                {
                    verified++;
                }
            }
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.NotEqual(0, QueryProcessCycleTime(process.Handle, out var end));
            Assert.Equal(pairs, verified);
            log.WriteLine(
                $"round={round} verified={verified} both_ends_cycles_per_pair={(end - start) / (double)pairs:F1} allocated_B={allocated}"
            );
        }
    }

    /// <summary>隔离测量已连接 UDP 的短帧收发完成方式. 本地连续发送, 不包含认证和定时等待.</summary>
    /// <param name="sequential">为真时在单线程依次收发, 否则两端预挂异步接收.</param>
    /// <returns>收发序号均已核实, 两端套接字已释放.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MeasureLoopbackCompletion(bool sequential)
    {
        var path = NetworkTests.Pairs(1)[0];
        using var sender = new Socket(
            AddressFamily.InterNetwork,
            SocketType.Dgram,
            ProtocolType.Udp
        );
        using var receiver = new Socket(
            AddressFamily.InterNetwork,
            SocketType.Dgram,
            ProtocolType.Udp
        );
        sender.Bind(PeerPath.Parse(path.Bind));
        receiver.Bind(PeerPath.Parse(path.Peer));
        sender.Connect(receiver.LocalEndPoint!);
        receiver.Connect(sender.LocalEndPoint!);
        sender.SendTimeout = receiver.SendTimeout = 2000;
        sender.ReceiveTimeout = receiver.ReceiveTimeout = 2000;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var process = Process.GetCurrentProcess();
        var packet = new byte[ProbeSession.ConfirmSize];
        var reply = new byte[packet.Length];
        var relay = new byte[packet.Length];
        const int pairs = 5000;
        for (int round = 0; round < 3; round++)
        {
            int completed = 0,
                echoed = 0;
            Assert.NotEqual(0, QueryProcessCycleTime(process.Handle, out var start));
            for (int i = 0; i < pairs; i++)
            {
                packet[0] = (byte)i;
                if (sequential)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    Assert.Equal(packet.Length, sender.Send(packet));
                    Assert.Equal(packet.Length, receiver.Receive(relay));
                    Assert.Equal(packet.Length, receiver.Send(relay));
                    Assert.Equal(packet.Length, sender.Receive(reply));
                    Assert.Equal((byte)i, reply[0]);
                    continue;
                }
                var received = sender.ReceiveAsync(reply, SocketFlags.None, stop.Token);
                var inbound = receiver.ReceiveAsync(relay, SocketFlags.None, stop.Token);
                var send = sender.SendAsync(packet, SocketFlags.None, stop.Token);
                completed += send.IsCompletedSuccessfully ? 1 : 0;
                Assert.Equal(packet.Length, await send);
                Assert.Equal(packet.Length, await inbound);
                var echo = receiver.SendAsync(relay, SocketFlags.None, stop.Token);
                echoed += echo.IsCompletedSuccessfully ? 1 : 0;
                Assert.Equal(packet.Length, await echo);
                Assert.Equal(packet.Length, await received);
                Assert.Equal((byte)i, reply[0]);
            }
            Assert.NotEqual(0, QueryProcessCycleTime(process.Handle, out var end));
            log.WriteLine(
                $"sequential={sequential} round={round} pairs={pairs} immediate_async_send={completed} immediate_async_echo={echoed} both_ends_cycles_per_pair={(end - start) / (double)pairs:F1}"
            );
        }
    }

    /// <summary>测量不同到期粒度下的实际唤醒间隔, 不调整系统计时设置.</summary>
    /// <returns>每档记录实际等待分布.</returns>
    [Fact]
    public async Task MeasureDeadlineGranularity()
    {
        using var alarm = new SemaphoreSlim(0, 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        foreach (var delay in new[] { 1, 3, 6, 12, 13, 14, 15 })
        {
            var elapsed = new double[64];
            for (int i = 0; i < elapsed.Length; i++)
            {
                var start = Stopwatch.GetTimestamp();
                Assert.False(await alarm.WaitAsync(delay, timeout.Token));
                elapsed[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            Array.Sort(elapsed);
            log.WriteLine(
                $"wait_ms={delay} count={elapsed.Length} min_ms={elapsed[0]:F3} p50_ms={(elapsed[31] + elapsed[32]) / 2:F3} p95_ms={elapsed[60]:F3} max_ms={elapsed[^1]:F3}"
            );
        }
    }

    /// <summary>实测单次高精度等待, 包含句柄注册和资源回收.</summary>
    /// <returns>各档已完成.</returns>
    [Fact]
    public async Task MeasureOneShotAlarm()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        foreach (var delay in new[] { 1, 3, 6, 15 })
        {
            var elapsed = new double[64];
            for (int i = 0; i < elapsed.Length; i++)
            {
                var start = Stopwatch.GetTimestamp();
                Assert.True(await WindowsAlarm.TryWaitAsync(delay * 1000, timeout.Token));
                elapsed[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            Array.Sort(elapsed);
            log.WriteLine(
                $"alarm_ms={delay} count={elapsed.Length} min_ms={elapsed[0]:F3} p50_ms={(elapsed[31] + elapsed[32]) / 2:F3} p95_ms={elapsed[60]:F3} max_ms={elapsed[^1]:F3}"
            );
        }
    }

    /// <summary>仅降低判定频率以分离选路计算与定频收发. 保持预热结束前有一轮足量样本.</summary>
    /// <returns>八路对照采样结束.</returns>
    [Fact]
    public Task MeasureReducedDecisions()
    {
        Policy = Policy with { IntervalMs = 5_000 };
        return MeasureInternalAsync(8);
    }

    /// <summary>用同一双路应用测试核验固定哈希原归档.</summary>
    /// <returns>原归档双路试验已结束.</returns>
    [Fact]
    public Task MeasureTwoBaseline() => RunAsync([2]);

    /// <summary>单独核验原归档八路基线, 仍执行相同哈希校验.</summary>
    /// <returns>原归档八路采样结束.</returns>
    [Fact]
    public Task MeasureEightBaseline() => RunAsync([8]);

    /// <summary>仅测量工作树内编译的 Windows 原生程序, 不读取或替换原始归档.</summary>
    /// <param name="count">回环路径数. 两路时连接同一目标, 其余各自独立.</param>
    /// <returns>内部程序测量和清理均已结束.</returns>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(8)]
    public Task MeasureInternalAot(int count) => MeasureInternalAsync(count);

    /// <summary>按原观测节拍重复关闭主路端点, 每轮独立启动.</summary>
    /// <returns>所有独立进程均已退出.</returns>
    [Fact]
    public async Task MeasureLegacyCadence()
    {
        for (int repeat = 0; repeat < 3; repeat++)
        {
            await MeasureInternalAsync(2);
        }
    }

    /// <summary>双路热备保持健康, 独立记录质量与确认帧开销.</summary>
    /// <returns>资源样本已记录且进程已退出.</returns>
    [Fact]
    public Task MeasureHotPair()
    {
        _hot = true;
        return MeasureInternalAsync(2);
    }

    /// <summary>主路先启动 1 秒, 双路预热后确认两向均选主路, 分离双向选中不同路径导致的额外流量.</summary>
    /// <returns>受控热备资源样本已记录且进程已退出.</returns>
    [Fact]
    public Task MeasureStaggeredPair()
    {
        _staggered = _hot = true;
        return MeasureInternalAsync(2);
    }

    /// <summary>相同热主备下维持一个正常等待和刷新状态的客户端, 记录额外查询成本.</summary>
    /// <returns>已结束等待并收尾.</returns>
    [Fact]
    public Task MeasureSubscribedPair()
    {
        _staggered = _hot = _subscribed = true;
        return MeasureInternalAsync(2);
    }

    /// <summary>在相同热主备下每秒普通读取一次, 分离通知连接与常规状态查询的后台成本.</summary>
    /// <returns>读取任务和测试进程均已回收.</returns>
    [Fact]
    public Task MeasurePeriodicPair()
    {
        _staggered = _hot = _periodicObserver = true;
        return MeasureInternalAsync(2);
    }

    /// <summary>保持每秒一次普通查询, 连续记录两分钟的热主备进程计数.</summary>
    /// <returns>十二个累计样本已记录, 客户端和后台均已退出.</returns>
    [Fact]
    public Task MeasureExtendedPeriodicPair()
    {
        _windows = 12;
        _staggered = _hot = _periodicObserver = true;
        return MeasureInternalAsync(2);
    }

    /// <summary>按受控热备条件连续测量两分钟, 区分初次加载和持续增长.</summary>
    /// <returns>记录十二个累计样本并回收进程.</returns>
    [Fact]
    public Task MeasureExtendedPair()
    {
        _staggered = _hot = true;
        _windows = 12;
        return MeasureInternalAsync(2);
    }

    /// <summary>模拟单客户端连续刷新. 首查预热后固定请求总数, 便于观察多次回收前后的工作集.</summary>
    /// <param name="count">预热后的成功查询次数.</param>
    /// <param name="intervalMs">查询起点的目标间隔, 零表示连续查询.</param>
    /// <returns>主备均已通过预检, 全部状态响应均已核对, 测试后台已退出.</returns>
    [Theory]
    [InlineData(1200, 100)]
    [InlineData(40000, 0)]
    public Task MeasureQueryLoad(int count, int intervalMs)
    {
        _queryCount = count;
        _queryIntervalMs = intervalMs;
        _firstRequest = _staggered = _hot = true;
        return MeasureInternalAsync(2);
    }

    /// <summary>经正常客户端逐次建连并读取状态. 查询延迟包含反序列化, 进程资源只统计后台.</summary>
    /// <param name="process">本次已预热的后台进程.</param>
    /// <param name="first">首查确认的后台目录和初始判定轮次.</param>
    /// <returns>全部请求已成功完成.</returns>
    private async Task MeasureQueriesAsync(Process process, DaemonStatus first)
    {
        var count = _queryCount;
        var times = new double[count];
        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(160));
        var probes = Interlocked.Read(ref _received);
        var replies = Interlocked.Read(ref _sent);
        var checks = Interlocked.Read(ref _confirm);
        var echoes = Interlocked.Read(ref _echo);
        var cpu = process.TotalProcessorTime;
        Assert.NotEqual(0, QueryProcessCycleTime(process.Handle, out var initialCycles));
        var start = Stopwatch.GetTimestamp();
        for (var j = 1; j <= count; j++)
        {
            if (_queryIntervalMs > 0)
            {
                var delay =
                    TimeSpan.FromMilliseconds(j * _queryIntervalMs)
                    - Stopwatch.GetElapsedTime(start);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, end.Token);
                }
            }
            var at = Stopwatch.GetTimestamp();
            var current = await DaemonClient.GetStatusAsync(first.CliDirectory!, end.Token);
            times[j - 1] = Stopwatch.GetElapsedTime(at).TotalMicroseconds;
            Assert.Equal(first.Pid, current.Pid);
            Assert.Equal(2, current.Preview!.Directions.Length);
            Assert.All(
                current.Preview.Directions,
                direction => Assert.Equal("line0", direction.SelectedPath)
            );
            if (j % (count / 10) == 0 || j is 119 or 500 or 1000)
            {
                if (j == count)
                {
                    Assert.True(current.Preview.Round > first.Preview!.Round);
                }
                process.Refresh();
                Assert.NotEqual(0, QueryProcessCycleTime(process.Handle, out var cycles));
                log.WriteLine(
                    $"q={j} s={Stopwatch.GetElapsedTime(start).TotalSeconds:F3} rounds={current.Preview.Round - first.Preview!.Round} ws_KiB={process.WorkingSet64 / 1024} peak_KiB={process.PeakWorkingSet64 / 1024} commit_KiB={process.PrivateMemorySize64 / 1024} cycles={cycles - initialCycles} cpu_ms={(process.TotalProcessorTime - cpu).TotalMilliseconds:F2} checks={Interlocked.Read(ref _confirm) - checks} echoes={Interlocked.Read(ref _echo) - echoes} probes={Interlocked.Read(ref _received) - probes} replies={Interlocked.Read(ref _sent) - replies}"
                );
            }
        }
        Array.Sort(times);
        log.WriteLine(
            $"latency_us p50={times[count / 2 - 1]:F1} p95={times[count * 95 / 100 - 1]:F1} p99={times[count * 99 / 100 - 1]:F1} p999={times[(count * 999 + 999) / 1000 - 1]:F1} max={times[^1]:F1}"
        );
    }

    /// <summary>不使用会主动查询的启动助手, 在首个状态请求前后分别读取进程计数.</summary>
    /// <param name="count">空配置为零, 错峰热主备为二.</param>
    /// <returns>本次临时后台已停止.</returns>
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public Task MeasureFirstRequest(int count)
    {
        _firstRequest = true;
        _staggered = _hot = count == 2;
        return MeasureInternalAsync(count);
    }

    /// <summary>维持主路套接字绑定, 在不同相位停止回复, 实测静默故障和首个备用回包.</summary>
    /// <returns>所有独立进程已退出.</returns>
    [Fact]
    public Task MeasureSilentFailover() => MeasurePhasesAsync();

    /// <summary>仅改变测试客户端两次请求间的等待方式, 其余条件与静默试验一致.</summary>
    /// <returns>所有独立进程已退出.</returns>
    [Fact]
    public Task MeasurePreciseObserver()
    {
        _preciseObserver = true;
        return MeasurePhasesAsync();
    }

    /// <summary>静默故障前确认登记, 收到提示后通过普通状态入口复核, 再发送实际业务包.</summary>
    /// <returns>回环对端和测试进程均已回收.</returns>
    [Fact]
    public Task MeasureEventObserver()
    {
        _events = true;
        return MeasurePhasesAsync();
    }

    /// <summary>每个故障相位两次独立启动, 交替测试先后, 业务时钟不依赖查询完成.</summary>
    /// <returns>两种管理接口的定频回环已结束.</returns>
    [Fact]
    public async Task MeasureFixedStream()
    {
        _fixedStream = true;
        for (_trial = 1; _trial <= 8; _trial++)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                _events = (_trial + pass) % 2 == 0;
                _pollMs = _events ? 0 : 1;
                _silent = false;
                await MeasureInternalAsync(2);
            }
        }
    }

    /// <summary>不同故障相位下的独立启动和回环试验.</summary>
    /// <returns>已收齐备用回包并回收进程.</returns>
    private async Task MeasurePhasesAsync()
    {
        _pollMs = _events ? 0 : 1;
        for (_trial = 1; _trial <= 24; _trial++)
        {
            _silent = false;
            await MeasureInternalAsync(2);
        }
    }

    /// <summary>锁定本机 AOT 编译目标并记录其哈希.</summary>
    /// <param name="count">独立回环路径计数.</param>
    /// <returns>本轮独立进程完成测试并退出.</returns>
    private async Task MeasureInternalAsync(int count)
    {
        Assert.True(OperatingSystem.IsWindows());
        Assert.False(DaemonClient.IsActive());
        var cli = Path.GetFullPath(
            "../../../../../src/Vela.Cli/bin/Release/net11.0/win-x64/native/vela.exe",
            AppContext.BaseDirectory
        );
        using var input = File.OpenRead(cli);
        log.WriteLine($"internal_win_x64_sha256={Convert.ToHexString(SHA256.HashData(input))}");
        await MeasureAsync(path => File.Copy(cli, path), NetworkTests.Pairs(count));
    }
#endif

    /// <summary>模拟已配对的独立对端. 对每个实际收到的探测帧生成一帧认证报告.</summary>
    /// <param name="path">本次分配的固定回环路径.</param>
    /// <param name="key">本次随机网络的联合凭据.</param>
    /// <param name="device">对端重启前后保持一致的设备标识.</param>
    /// <param name="token">停止对端.</param>
    /// <param name="clock">同一目标的多条链路共用同一个测量时钟.</param>
    /// <returns>对端已关闭.</returns>
    private async Task ReplyAsync(
        PeerPath path,
        byte[] key,
        Guid device,
        CancellationToken token,
        Guid? clock = null
    )
    {
        var reverse = new PeerPath(path.Remote, path.Local, path.Path, path.Peer, path.Bind);
        using var peer = new UdpClient(PeerPath.Parse(reverse.Bind));
        peer.Connect(PeerPath.Parse(reverse.Peer));
        using var session = new ProbeSession(
            reverse,
            key,
            PeerLink.Now,
            clock ?? Guid.NewGuid(),
            device
        );
        var buffer = new byte[ProbeSession.FrameSize];
        try
        {
            while (true)
            {
                var packet = await peer.ReceiveAsync(token);
                if (_silent && token == _primaryToken)
                {
                    continue;
                }
                if (packet.Buffer.Length == ProbeSession.ConfirmSize)
                {
                    var receivedAt = Stopwatch.GetTimestamp();
                    Interlocked.Increment(ref _confirm);
                    if (token == _primaryToken)
                    {
                        Interlocked.Increment(ref _line0Checks);
                    }
                    var request = session.AcceptConfirm(
                        packet.Buffer,
                        PeerLink.Now,
                        Policy.MaxAgeSeconds
                    );
                    if (
                        request > 0
                        && session.WriteConfirm(buffer, PeerLink.Now, Policy.MaxAgeSeconds, request)
                    )
                    {
                        Assert.Equal(
                            ProbeSession.ConfirmSize,
                            await peer.SendAsync(
                                buffer.AsMemory(0, ProbeSession.ConfirmSize),
                                token
                            )
                        );
                        Interlocked.Increment(ref _echo);
                        if (token == _primaryToken)
                        {
                            Interlocked.Exchange(ref _lastPrimaryRequest, receivedAt);
                            _phase?.TrySetResult();
                        }
                    }
                    continue;
                }
                Assert.Equal(ProbeSession.BaseSize, packet.Buffer.Length);
                if (Interlocked.Increment(ref _received) == 1 && _staggered)
                {
                    _primaryProbe.TrySetResult(Stopwatch.GetTimestamp());
                }
                session.Accept(packet.Buffer, PeerLink.Now, Policy.MaxAgeSeconds);
                var length = session.Write(buffer, PeerLink.Now, Policy.MaxAgeSeconds);
                Assert.Equal(
                    ProbeSession.BaseSize,
                    await peer.SendAsync(buffer.AsMemory(0, length), token)
                );
                Interlocked.Increment(ref _sent);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 仅在本档采样完成或失败后取消.
        }
    }

    /// <summary>确认活动实例、真实双向样本和配置. 空闲时必须无候选.</summary>
    /// <param name="directory">本档独占的 CLI 目录.</param>
    /// <param name="count">路径数, 每条对应一个对端.</param>
    /// <returns>已验证的后台快照.</returns>
    private async Task<DaemonStatus> CheckAsync(string directory, int count)
    {
        var status = await DaemonClient.GetStatusAsync(directory);
        Assert.True(status.Running);
        Assert.Equal(directory, status.CliDirectory);
        Assert.Equal(Policy, status.Policy);
        Assert.False(status.DiscoveryEnabled);
        Assert.Equal(count, status.Paths!.Length);
        Assert.False(status.Preview!.Synthetic);
        Assert.Equal(count == 0 ? "idle" : "live", status.Preview.Phase);
        Assert.Equal(_hot ? 2 : 2 * count, status.Preview.Directions.Length);
        foreach (var direction in status.Preview.Directions)
        {
            if (_hot)
            {
                Assert.All(
                    direction.Candidates,
                    candidate => Assert.Equal("ready", candidate.State)
                );
                Assert.Contains(
                    direction.Candidates,
                    candidate => candidate.Path == direction.SelectedPath
                );
                if (_staggered)
                {
                    Assert.Equal(status.Paths[0].Path, direction.SelectedPath);
                }
                continue;
            }
            var candidate = Assert.Single(direction.Candidates);
            Assert.Equal("ready", candidate.State);
            Assert.Equal(candidate.Path, direction.SelectedPath);
        }
        return status;
    }

    /// <summary>轮询第一条路径的双向快照, 同时确认其余两条路径保持可用.</summary>
    /// <param name="first">断开前的后台快照.</param>
    /// <param name="path">被测路径名.</param>
    /// <param name="ready">等待可用或等待不可用.</param>
    /// <param name="start">单调计时起点.</param>
    /// <returns>首次看到目标状态时结束.</returns>
    private async Task ObserveAsync(DaemonStatus first, string path, bool ready, long start)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        double previous = 0;
        while (true)
        {
            var snapshot = await DaemonClient.GetStatusAsync(first.CliDirectory!, timeout.Token);
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Assert.Equal(first.Pid, snapshot.Pid);
            var directions = snapshot.Preview!.Directions;
            Assert.Equal(6, directions.Length);
            var target = directions.Where(d => d.Candidates.Single().Path == path).ToArray();
            Assert.Equal(2, target.Length);
            foreach (var other in directions.Except(target))
            {
                Assert.Equal("ready", other.Candidates.Single().State);
                Assert.Equal(other.Candidates.Single().Path, other.SelectedPath);
            }
            if (
                target.All(d =>
                    ready
                        ? d.SelectedPath == path && d.Candidates.Single().State == "ready"
                        : d.SelectedPath is null
                            && d.Candidates.Single().State is "stale" or "failed"
                )
            )
            {
                log.WriteLine(
                    $"ready={ready} previous_poll_ms={previous:F1} observed_ms={elapsed:F1} states={string.Join(",", target.Select(d => d.Candidates.Single().State))}"
                );
                return;
            }
            previous = elapsed;
            await Task.Delay(50, timeout.Token);
        }
    }

    /// <summary>独立回环应用流. 服务端核对来源和序号, 故障端静默丢弃, 正常端原样回送.</summary>
    /// <param name="client">应用发送端.</param>
    /// <param name="server">本次预览选中的应用服务端.</param>
    /// <param name="sequence">唯一应用序号.</param>
    /// <param name="drop">该服务端是否已停止回送.</param>
    /// <param name="token">测试限时.</param>
    /// <returns>服务端是否已回送且客户端验证成功.</returns>
    private static async Task<bool> ExchangeAsync(
        UdpClient client,
        UdpClient server,
        int sequence,
        bool drop,
        CancellationToken token
    )
    {
        var packet = BitConverter.GetBytes(sequence);
        var target = (IPEndPoint)server.Client.LocalEndPoint!;
        Assert.Equal(packet.Length, await client.SendAsync(packet, target, token));
        var request = await server.ReceiveAsync(token);
        Assert.Equal(client.Client.LocalEndPoint, request.RemoteEndPoint);
        Assert.Equal(packet, request.Buffer);
        if (drop)
        {
            return false;
        }
        Assert.Equal(
            packet.Length,
            await server.SendAsync(request.Buffer, request.RemoteEndPoint, token)
        );
        var reply = await client.ReceiveAsync(token);
        Assert.Equal(target, reply.RemoteEndPoint);
        Assert.Equal(packet, reply.Buffer);
        return true;
    }

    /// <summary>两路均就绪后停止主路探测回复和应用回显. 客户端仅按实际出向预览选择应用端点.</summary>
    /// <param name="directory">独占的后台目录.</param>
    /// <param name="paths">先启动主路, 再启动备用.</param>
    /// <param name="disconnect">仅取消主路的信号.</param>
    /// <param name="primary">主路回环对端.</param>
    /// <returns>两向均已选中备用路径.</returns>
    private async Task ObserveFailoverAsync(
        string directory,
        PeerPath[] paths,
        CancellationTokenSource disconnect,
        Task primary
    )
    {
        var first = await DaemonClient.GetStatusAsync(directory);
        Assert.Equal(directory, first.CliDirectory);
        Assert.Equal(Policy, first.Policy);
        Assert.False(first.Preview!.Synthetic);
        Assert.Equal(2, first.Preview.Directions.Length);
        foreach (var direction in first.Preview.Directions)
        {
            Assert.Equal(paths[0].Path, direction.SelectedPath);
            Assert.Equal(2, direction.Candidates.Length);
            Assert.All(direction.Candidates, item => Assert.Equal("ready", item.State));
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var main = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var alternate = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var outgoing = $"{paths[0].Local}->{paths[0].Remote}";
        Assert.Contains(first.Preview.Directions, direction => direction.Direction == outgoing);
        Assert.True(await ExchangeAsync(client, main, 0, false, timeout.Token));
        log.WriteLine(
            $"client={client.Client.LocalEndPoint} primary={main.Client.LocalEndPoint} backup={alternate.Client.LocalEndPoint} preflight_seq=0 trial={_trial} precise_observer={_preciseObserver} poll_delay_ms={_pollMs} probe_ms={ProbeSession.IntervalMs} decision_ms={Policy.IntervalMs}"
        );
        if (_trial > 0)
        {
            _phase = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await _phase.Task.WaitAsync(timeout.Token);
            _phase = null;
            // 改变预检业务包数, 避免定时器分辨率使停报总是落在同一相位.
            var count = (_trial - 1) * 389 % 1889;
            for (int i = 1; i <= count; i++)
            {
                Assert.True(await ExchangeAsync(client, main, -i, false, timeout.Token));
            }
        }
        int registrations = 0;
        int queries = 0;
        Task<DaemonStatus>? waiting = null;
        if (_events)
        {
            var ready = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            waiting = DaemonClient.WaitForChangeAsync(
                directory,
                first,
                () => ready.TrySetResult(),
                timeout.Token
            );
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(2), timeout.Token);
            Assert.False(waiting.IsCompleted);
            registrations++;
        }
        var wallStart = DateTimeOffset.UtcNow;
        var start = Stopwatch.GetTimestamp();
        if (_trial == 0)
        {
            disconnect.Cancel();
            await primary;
        }
        else
        {
            _silent = true;
            var previousRequest = Interlocked.Read(ref _lastPrimaryRequest);
            log.WriteLine(
                $"last_primary_request_age_ms={Stopwatch.GetElapsedTime(previousRequest, start).TotalMilliseconds:F3}"
            );
        }
        int sent = 0;
        int received = 0;
        double previous = 0;
        var switched = new HashSet<string>();
        int useBackup = 0;
        var stream = _fixedStream
            ? SendStreamAsync(
                client,
                main,
                alternate,
                start,
                () => Volatile.Read(ref useBackup) != 0,
                timeout.Token
            )
            : null;
        try
        {
            while (switched.Count < 2)
            {
                var status = await (
                    waiting ?? DaemonClient.GetStatusAsync(directory, timeout.Token)
                );
                queries++;
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Assert.Equal(first.Pid, status.Pid);
                Assert.Equal(2, status.Preview!.Directions.Length);
                foreach (var direction in status.Preview.Directions)
                {
                    var active = Assert.Single(
                        direction.Candidates,
                        item => item.Path == paths[0].Path
                    );
                    var backup = Assert.Single(
                        direction.Candidates,
                        item => item.Path == paths[1].Path
                    );
                    Assert.Equal("ready", backup.State);
                    if (active.State == "ready")
                    {
                        Assert.DoesNotContain(direction.Direction, switched);
                        Assert.Equal(active.Path, direction.SelectedPath);
                        continue;
                    }
                    Assert.Equal("stale", active.State);
                    Assert.Equal(backup.Path, direction.SelectedPath);
                    if (switched.Add(direction.Direction))
                    {
                        log.WriteLine(
                            $"direction={direction.Direction} previous_poll_ms={previous:F1} switched_ms={elapsed:F1} sampled_wall_ms={(status.Preview.SampledAtUtc - wallStart).TotalMilliseconds:F2} clock_delta_ms={(DateTimeOffset.UtcNow - wallStart).TotalMilliseconds - elapsed:F2} selected={backup.Path}"
                        );
                    }
                }
                var selected = Assert
                    .Single(status.Preview.Directions, direction => direction.Direction == outgoing)
                    .SelectedPath;
                var target = selected == paths[0].Path ? main : alternate;
                if (_fixedStream)
                {
                    Volatile.Write(ref useBackup, target == alternate ? 1 : 0);
                }
                else if (await ExchangeAsync(client, target, ++sent, target == main, timeout.Token))
                {
                    if (++received == 1)
                    {
                        var replyMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        log.WriteLine(
                            $"first_backup_ms={replyMs:F1} sent={sent} received={received} dropped={sent - received} reply_seq={sent} source={target.Client.LocalEndPoint} mean_poll_ms={elapsed / sent:F1}"
                        );
                    }
                }
                previous = elapsed;
                if (_events)
                {
                    if (switched.Count < 2)
                    {
                        waiting = DaemonClient.WaitForChangeAsync(directory, status, timeout.Token);
                        registrations++;
                    }
                }
                else if (_preciseObserver)
                {
                    Assert.True(await WindowsAlarm.TryWaitAsync(_pollMs * 1000, timeout.Token));
                }
                else
                {
                    await Task.Delay(_pollMs, timeout.Token);
                }
            }
        }
        finally
        {
            if (stream is not null)
            {
                (sent, received) = await stream;
            }
        }
        log.WriteLine(
            $"wait_requests={registrations} status_queries={queries} business_packets={sent} event_observer={_events}"
        );
        Assert.True(received > 0);
        if (!_events)
        {
            Assert.True(sent > received);
        }
    }

    /// <summary>故障后按同样的单调时钟发送 32 个有序业务包, 只读取当前出向建议. 延误时不突发补发.</summary>
    /// <param name="client">独立业务客户端.</param>
    /// <param name="main">停止回显的主端点.</param>
    /// <param name="alternate">持续回显的备用端点.</param>
    /// <param name="start">故障开始时间.</param>
    /// <param name="useBackup">管理任务最后一次核对的选路.</param>
    /// <param name="token">本轮限时.</param>
    /// <returns>请求数和成功回显数.</returns>
    private async Task<(int Sent, int Received)> SendStreamAsync(
        UdpClient client,
        UdpClient main,
        UdpClient alternate,
        long start,
        Func<bool> useBackup,
        CancellationToken token
    )
    {
        const int packets = 32;
        var intervals = new double[packets];
        int received = 0;
        double previous = 0;
        double due = 5;
        for (int i = 1; i <= packets; i++)
        {
            var remaining = due - Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Assert.True(
                await WindowsAlarm.TryWaitAsync(Math.Max(1, (long)(remaining * 1000)), token)
            );
            var backup = useBackup();
            var at = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            intervals[i - 1] = at - previous;
            previous = at;
            due = Math.Max(due + 5, at + 4);
            if (await ExchangeAsync(client, backup ? alternate : main, i, !backup, token))
            {
                if (++received == 1)
                {
                    var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    log.WriteLine(
                        $"fixed_event={_events} first_backup_ms={elapsed:F2} reply_seq={i} source={alternate.Client.LocalEndPoint}"
                    );
                }
            }
        }
        log.WriteLine(
            $"fixed_event={_events} sent={packets} dropped={packets - received} received={received} send_intervals_ms={string.Join(",", intervals.Select(n => n.ToString("F3")))}"
        );
        return (packets, received);
    }

    /// <summary>两路可测切换或热备, 资源档预热后连续取十秒样本, 仅在首尾读取后台状态.</summary>
    /// <param name="copyCli">将本轮已确认来源的程序写入独占目录.</param>
    /// <param name="paths">独立回环端点组.</param>
    /// <returns>进程、套接字与测试文件均已释放.</returns>
    private async Task MeasureAsync(Action<string> copyCli, PeerPath[] paths)
    {
        var directory =
            Path.Combine(AppContext.BaseDirectory, "measure-" + Guid.NewGuid().ToString("N"))
            + Path.DirectorySeparatorChar;
        var config = Path.Combine(directory, "Config");
        var executable = Path.Combine(directory, "vela.exe");
        var key = NetworkCredential.Derive(
            Guid.NewGuid().ToString("N"),
            Guid.NewGuid().ToString("N")
        );
        using var stop = new CancellationTokenSource();
        using var disconnect = new CancellationTokenSource();
        var device = Guid.NewGuid();
        var peers = new List<Task>();
        var clock = Guid.NewGuid();
        try
        {
            Directory.CreateDirectory(directory);
            copyCli(executable);
            PrivateFileStore.Write(
                Path.Combine(config, "vela.json"),
                false,
                stream => JsonSerializer.Serialize(stream, Policy, VelaJson.Default.RoutePolicy)
            );
            if (paths.Length > 0)
            {
                if (paths.Length == 2)
                {
                    paths[1] = paths[1] with { Remote = paths[0].Remote };
                }
                NetworkCredential.Save(NetworkCredential.FilePath(directory, 1), key, false);
                new PeerStore(config).Save(paths);
                if (paths.Length == 2)
                {
                    _primaryToken = disconnect.Token;
                    peers.Add(ReplyAsync(paths[0], key, device, disconnect.Token, clock));
                    if (_hot && !_staggered)
                    {
                        peers.Add(ReplyAsync(paths[1], key, device, stop.Token, clock));
                    }
                    else if (!_hot)
                    {
                        await using var session = await DesktopSession.OpenAsync(directory);
                        Assert.True(session.OwnsProcess);
                        await Task.Delay(TimeSpan.FromSeconds(1));
                        peers.Add(ReplyAsync(paths[1], key, device, stop.Token, clock));
                        await Task.Delay(TimeSpan.FromSeconds(6));
                        await ObserveFailoverAsync(directory, paths, disconnect, peers[0]);
                        return;
                    }
                }
                else
                {
                    peers.Add(ReplyAsync(paths[0], key, device, disconnect.Token));
                    peers.AddRange(
                        paths
                            .Skip(1)
                            .Select(path => ReplyAsync(path, key, Guid.NewGuid(), stop.Token))
                    );
                }
            }
            if (_firstRequest)
            {
                Assert.False(await DesktopSession.IsInstalledAsync(default));
                using var child = Process.Start(
                    new ProcessStartInfo(executable)
                    {
                        WorkingDirectory = directory,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        ArgumentList = { "_desktop" },
                    }
                )!;
                try
                {
                    if (_staggered)
                    {
                        await StaggerAsync();
                        peers.Add(ReplyAsync(paths[1], key, device, stop.Token, clock));
                    }
                    await Task.Delay(TimeSpan.FromSeconds(6));
#if VELA_INTERNAL_AOT
                    if (_queryCount != 0)
                    {
                        var firstReply = await CheckAsync(directory, paths.Length);
                        Assert.Equal(child.Id, firstReply.Pid);
                        child.Refresh();
                        await MeasureQueriesAsync(child, firstReply);
                        Assert.All(peers, peer => Assert.False(peer.IsCompleted));
                        return;
                    }
#endif
                    foreach (var requests in new[] { 0, 1, 2 })
                    {
                        if (requests > 0)
                        {
                            var snapshot = await CheckAsync(directory, paths.Length);
                            Assert.Equal(child.Id, snapshot.Pid);
                        }
                        child.Refresh();
                        log.WriteLine(
                            $"paths={paths.Length} queries={requests} ws_KiB={child.WorkingSet64 / 1024} peak_KiB={child.PeakWorkingSet64 / 1024} private_KiB={child.PrivateMemorySize64 / 1024} threads={child.Threads.Count}"
                        );
                    }
                }
                finally
                {
                    // 先停止回环回复, 避免后台退出后仍向已关闭的 UDP 端口回包.
                    try
                    {
                        disconnect.Cancel();
                        stop.Cancel();
                        await Task.WhenAll(peers);
                    }
                    finally
                    {
                        child.StandardInput.Close();
                        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                        Assert.Equal(0, child.ExitCode);
                    }
                }
                return;
            }
            await using var owner = await DesktopSession.OpenAsync(directory);
            Assert.True(owner.OwnsProcess);
            if (_staggered)
            {
                await StaggerAsync();
                peers.Add(ReplyAsync(paths[1], key, device, stop.Token, clock));
            }
            await Task.Delay(TimeSpan.FromSeconds(6));
            var first = await CheckAsync(directory, paths.Length);
            using var process = Process.GetProcessById(first.Pid!.Value);
#if VELA_INTERNAL_AOT
            Assert.NotEqual(0, QueryProcessCycleTime(process.Handle, out var initialCycles));
#endif
            var line0 = Interlocked.Read(ref _line0Checks);
            var confirm = Interlocked.Read(ref _confirm);
            var echo = Interlocked.Read(ref _echo);
            var cpu = process.TotalProcessorTime;
            var received = Interlocked.Read(ref _received);
            var sent = Interlocked.Read(ref _sent);
            var start = Stopwatch.GetTimestamp();
            using var observing = new CancellationTokenSource();
            var observer =
                _subscribed || _periodicObserver
                    ? ObserveHealthyAsync(directory, first, observing.Token)
                    : null;
            try
            {
                for (var i = 1; i <= _windows; i++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(10));
                    process.Refresh();
                    var elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
                    var milliseconds = (process.TotalProcessorTime - cpu).TotalMilliseconds;
                    var probes = Interlocked.Read(ref _received) - received;
                    var replies = Interlocked.Read(ref _sent) - sent;
                    var checks = Interlocked.Read(ref _confirm) - confirm;
                    var primaryChecks = Interlocked.Read(ref _line0Checks) - line0;
                    if (_hot)
                    {
                        log.WriteLine(
                            $"selected={string.Join(",", first.Preview!.Directions.Select(d => d.SelectedPath))} line0_confirms={primaryChecks} line1_confirms={checks - primaryChecks}"
                        );
                    }
                    var echoes = Interlocked.Read(ref _echo) - echo;
                    log.WriteLine(
                        $"confirm={checks} echoes={echoes} confirm_Bps={(checks + echoes) * ProbeSession.ConfirmSize / elapsed:F1}"
                    );
#if VELA_INTERNAL_AOT
                    Assert.NotEqual(0, QueryProcessCycleTime(process.Handle, out var cycles));
                    log.WriteLine(
                        $"interval_ms={Policy.IntervalMs} cycles={cycles - initialCycles} cycles_per_request={(cycles - initialCycles) / (double)Math.Max(1, probes + checks):F1} cycles_per_probe={(cycles - initialCycles) / (double)Math.Max(1, probes):F1}"
                    );
#endif
                    log.WriteLine(
                        $"paths={paths.Length} elapsed_s={elapsed:F4} cpu_ms={milliseconds:F4} single_core_pct={milliseconds / (elapsed * 10):F3} end_KiB={process.WorkingSet64 / 1024} peak_KiB={process.PeakWorkingSet64 / 1024} private_KiB={process.PrivateMemorySize64 / 1024} probes={probes} replies={replies} frame_B={ProbeSession.BaseSize} payload_Bps={(probes + replies) * ProbeSession.BaseSize / elapsed:F1}"
                    );
                }
            }
            finally
            {
                if (observer is not null)
                {
                    observing.Cancel();
                    var counts = await observer;
                    Assert.True(counts.Queries > 0);
                    Assert.True(
                        _periodicObserver ? counts.Waits == 0 : counts.Waits >= counts.Queries
                    );
                    log.WriteLine(
                        $"registered_waits={counts.Waits} completed_queries={counts.Queries}"
                    );
                }
            }
            var last = await CheckAsync(directory, paths.Length);
            if (_hot)
            {
                Assert.Equal(
                    first.Preview!.Directions.Select(d => d.SelectedPath),
                    last.Preview!.Directions.Select(d => d.SelectedPath)
                );
            }
            log.WriteLine($"decision_rounds={last.Preview!.Round - first.Preview!.Round}");
            Assert.Equal(first.Pid, last.Pid);
            if (paths.Length > 0)
            {
                Assert.True(last.Preview!.Round > first.Preview!.Round);
                Assert.All(peers, peer => Assert.False(peer.IsCompleted));
            }
            if (paths.Length == 3)
            {
                disconnect.Cancel();
                await peers[0];
                await ObserveAsync(last, paths[0].Path, false, Stopwatch.GetTimestamp());
                var resume = Stopwatch.GetTimestamp();
                peers.Add(ReplyAsync(paths[0], key, device, stop.Token));
                await ObserveAsync(last, paths[0].Path, true, resume);
            }
        }
        finally
        {
            disconnect.Cancel();
            stop.Cancel();
            CryptographicOperations.ZeroMemory(key);
            try
            {
                await Task.WhenAll(peers);
            }
            finally
            {
                if (Directory.Exists(config))
                {
                    foreach (var file in Directory.GetFiles(config))
                    {
                        File.Delete(file);
                    }
                    Directory.Delete(config);
                }
                File.Delete(executable);
                Directory.Delete(directory);
            }
        }
    }

    /// <summary>单客户端按正常变更提示或超时刷新, 只核对实际运行的主路径.</summary>
    /// <param name="directory">测试实例目录.</param>
    /// <param name="status">初始稳定快照.</param>
    /// <param name="token">采样结束信号.</param>
    /// <returns>已登记的等待和已完成的状态请求数.</returns>
    private async Task<(int Waits, int Queries)> ObserveHealthyAsync(
        string directory,
        DaemonStatus status,
        CancellationToken token
    )
    {
        int waits = 0,
            queries = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (_periodicObserver)
                {
                    await Task.Delay(1000, token);
                    status = await DaemonClient.GetStatusAsync(directory, token);
                }
                else
                {
                    status = await DaemonClient.WaitForChangeAsync(
                        directory,
                        status,
                        () => waits++,
                        token
                    );
                }
                queries++;
                Assert.All(
                    status.Preview!.Directions,
                    direction => Assert.Equal("line0", direction.SelectedPath)
                );
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 采样结束后取消尚未到期的等待.
        }
        return (waits, queries);
    }
}
#endif
