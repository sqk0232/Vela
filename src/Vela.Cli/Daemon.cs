using System.Buffers;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Vela.Core;

namespace Vela.Cli;

/// <summary>单用户后台, 以同一事件循环串行处理窗口和参数替换.</summary>
internal sealed class Daemon
{
    private DaemonStatus _status = new(false);
    private NetworkSlot[] _slots = [];

    /// <summary>四个有界只读等待, 一个重连窗口和一个管理入口.</summary>
    internal const int MaxPipeInstances = 6;
    private readonly TaskCompletionSource _desktopStop = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private volatile string _mode = "";
    private IDisposable? _tray;
    private Task? _window;
    private Task[]? _watchers;
    private ArrayBufferWriter<byte>? _statusBuffer;

    // 只由串行管理循环持有. 通知任务独立读写自己的连接和确认字节.
    private readonly byte[] _header = new byte[4];
    private readonly byte[] _oneByte = new byte[1];
    private readonly byte[] _twoBytes = new byte[2];
    private (NetworkSlot? Slot, Preview? Preview, string? Mode) _lastRead;

    /// <summary>联动窗口断开或本实例的托盘明确退出时通知宿主, 不控制系统服务.</summary>
    internal Task DesktopStop => _desktopStop.Task;

    /// <summary>唯一所有者通过原始父管道或已核验的重连管道控制驻留与托盘. 断开后保留驻留图标.</summary>
    /// <param name="input">随窗口销毁自动关闭的管道.</param>
    /// <param name="token">宿主取消信号.</param>
    /// <returns>所有者已断开.</returns>
    internal async Task FollowWindowAsync(Stream input, CancellationToken token)
    {
        using (input)
        {
            var signal = new byte[1];
            try
            {
                while (await input.ReadAsync(signal, token) != 0)
                {
                    if (signal[0] > 1)
                        break;
                    if (OperatingSystem.IsWindows() && signal[0] == 1)
                    {
                        _tray ??= WindowsTray.TryStart(() => _desktopStop.TrySetResult());
                    }
                    else if (_tray is not null)
                    {
                        _tray.Dispose();
                        _tray = null;
                    }
                    _mode = signal[0] == 1 ? "resident-linked" : "desktop";
                }
            }
            catch (IOException)
            {
                // 窗口异常退出也按断开处理.
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
        if (_mode == "resident-linked")
            _mode = "resident";
        else
            _desktopStop.TrySetResult();
    }

    /// <summary>占有跨会话实例标记, 启动本机管道和已授权的测量, 退出时先移除驻留图标.</summary>
    /// <param name="mode">手动、界面或服务托管模式.</param>
    /// <param name="token">宿主停止信号.</param>
    /// <param name="requestTray">仅配套窗口启动的临时后台尝试默认驻留.</param>
    /// <returns>后台已退出.</returns>
    internal async Task RunAsync(string mode, CancellationToken token, bool requestTray = false)
    {
        using var gate = new Mutex(false, DaemonClient.GateName, out var first);
        if (!first)
        {
            throw new IOException("当前用户已有 Vela 后台.");
        }
        if (mode == "desktop" && !File.Exists(Configuration.FilePath))
        {
            Configuration.Initialize();
        }

        _mode = mode;
        _status = new(
            true,
            Environment.ProcessId,
            DateTimeOffset.UtcNow,
            Mode: mode,
            CliDirectory: Configuration.DirectoryPath
        );
        var policy = Configuration.Load();
        var device = new PeerStore(Configuration.Folder).Device();
        _slots = Enumerable
            .Range(1, 4)
            .Select(i => new NetworkSlot(i, device, () => _slots))
            .ToArray();
        try
        {
            foreach (var slot in _slots)
            {
                await slot.StartAsync(_status, policy);
            }
            _status = _status with { Policy = policy };
            if (requestTray && mode == "desktop" && OperatingSystem.IsWindows())
            {
                var tray = WindowsTray.TryStart(() => _desktopStop.TrySetResult());
                if (tray is not null)
                {
                    _tray = tray;
                    try
                    {
                        if (await tray.Ready.WaitAsync(TimeSpan.FromSeconds(2), token))
                            _mode = "resident-linked";
                    }
                    catch (TimeoutException)
                    {
                        // Explorer 无响应, 不延长整个窗口启动期限.
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        // 图标注册完成前窗口就已关闭. 仍由 finally 释放托盘和测量资源.
                        return;
                    }
                    if (_mode == "desktop")
                    {
                        tray.Dispose();
                        _tray = null;
                    }
                }
            }
            await ServeAsync(token);
        }
        finally
        {
            _tray?.Dispose();
            await Task.WhenAll(_slots.Select(slot => slot.DisposeAsync().AsTask()));
        }
    }

    /// <summary>所有接收实例共用同名管道和同一账号限制.</summary>
    /// <param name="first">是否为当前进程首个管道实例.</param>
    /// <returns>当前管理入口.</returns>
    private static NamedPipeServerStream CreateServer(bool first = false) =>
        OperatingSystem.IsWindows()
            ? WindowsPipe.Create(first)
            : new NamedPipeServerStream(
                DaemonClient.PipeName,
                PipeDirection.InOut,
                MaxPipeInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
            );

    /// <summary>同一事件循环管理所有网络, 仅已授权的只读等待可以移交连接.</summary>
    /// <param name="token">停机信号.</param>
    /// <returns>管理入口与全部等待均已关闭.</returns>
    private async Task ServeAsync(CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        PeriodicTimer? clock = null;
        Task? timer = null;
        var server = CreateServer(true);
        await using var invitations = new InvitationInbox(_slots);
        try
        {
            await invitations.RefreshAsync();
            await invitations.CheckBindingsAsync();
            Task? connection = null;
            while (!token.IsCancellationRequested)
            {
                // 本地管理和邀请提升都可激活空闲槽. 不重复登记同一管道的等待.
                if (Array.Exists(_slots, static slot => slot.IsLive))
                {
                    clock ??= new PeriodicTimer(
                        TimeSpan.FromMilliseconds(_status.Policy!.IntervalMs)
                    );
                    timer ??= clock.WaitForNextTickAsync(token).AsTask();
                }
                else if (clock is not null)
                {
                    clock.Dispose();
                    clock = null;
                    timer = null;
                }
                connection ??= server.WaitForConnectionAsync(token);
                var ready = invitations.Ready;
                var activity = ready is null
                    ? timer is null
                        ? connection
                        : await Task.WhenAny(connection, timer)
                    : timer is null
                        ? await Task.WhenAny(connection, ready)
                        : await Task.WhenAny(connection, timer, ready);
                if (activity == ready)
                {
                    _lastRead = default;
                    await invitations.ProcessAsync();
                    continue;
                }
                if (activity == timer)
                {
                    await timer!;
                    // 活动槽即将生成新快照, 即使此后没有请求也不要保留上一轮的候选列表.
                    _lastRead = default;
                    foreach (var slot in _slots)
                    {
                        slot.Tick();
                    }
                    timer = clock!.WaitForNextTickAsync(token).AsTask();
                    continue;
                }
                await connection;
                connection = null;
                var previous = _status.Policy;
                var (quit, replacement) = await HandleAsync(server, invitations, stop.Token);
                if (quit)
                {
                    return;
                }
                if (replacement is null)
                {
                    server.Disconnect();
                }
                else
                {
                    server = replacement;
                }
                if (clock is not null && _status.Policy != previous)
                {
                    clock.Period = TimeSpan.FromMilliseconds(_status.Policy!.IntervalMs);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 宿主请求正常停机.
        }
        finally
        {
            clock?.Dispose();
            stop.Cancel();
            server.Dispose();
            if (_window is not null)
                await _window;
            if (_watchers is not null)
            {
                await Task.WhenAll(_watchers);
            }
        }
    }

    /// <summary>参数生效时清空旧的连续领先计数.</summary>
    /// <param name="policy">校验通过的参数.</param>
    private void Reset(RoutePolicy policy)
    {
        _status = _status with { Policy = policy };
        foreach (var slot in _slots)
        {
            slot.Reset(policy);
        }
    }

    /// <summary>限制每次请求的长度与处理时间, 响应完成后等待读取确认.</summary>
    /// <param name="server">已连接的本地管道.</param>
    /// <param name="invitations">当前进程的单个邀请入口.</param>
    /// <param name="stop">后台停止信号.</param>
    /// <returns>退出标记和已移交当前连接时启用的新入口.</returns>
    private async Task<(bool Quit, NamedPipeServerStream? Replacement)> HandleAsync(
        NamedPipeServerStream server,
        InvitationInbox invitations,
        CancellationToken stop
    )
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        var token = timeout.Token;
        // 任意管理操作均可能改变其他槽的摘要. 仅在连续两次成功的同槽只读请求间复用编码.
        var previous = _lastRead;
        _lastRead = default;
        var quit = false;
        try
        {
            var header = _header;
            await server.ReadExactlyAsync(header, token);
            var length = BitConverter.ToInt32(header);
            if (length is < 1 or > 8192)
            {
                return default;
            }
            var command = length switch
            {
                1 => _oneByte,
                2 => _twoBytes,
                _ => new byte[length],
            };
            await server.ReadExactlyAsync(command, token);
            if (OperatingSystem.IsWindows() && !WindowsPipe.Accepts(server))
            {
                return default;
            }
            quit = command.AsSpan().SequenceEqual("Q"u8) && _mode is "manual" or "resident";
            // 串行入口只允许重连已释放的驻留实例. 确认前断开仍保留驻留.
            if (
                _mode == "resident"
                && command[0] == 'R'
                && command.AsSpan().SequenceEqual(DesktopSession.AttachRequest(_status))
            )
            {
                await server.WriteAsync("R"u8.ToArray(), token);
                var next = CreateServer();
                _mode = "resident-linked";
                _window = FollowWindowAsync(server, stop);
                return (false, next);
            }
            var index = 0;
            var numbered = command.Length > 1 && command[0] is >= 49 and <= 52;
            if (numbered)
            {
                index = command[0] - 49;
                if (length == 2)
                {
                    _oneByte[0] = command[1];
                    command = _oneByte;
                }
                else
                {
                    command = command[1..];
                }
            }
            var slot = _slots[index];
            string? response;
            var recovery = numbered && command.AsSpan().SequenceEqual("SR"u8);
            var detailed = numbered && command.AsSpan().SequenceEqual("SXD"u8);
            var transports = detailed || numbered && command.AsSpan().SequenceEqual("SX"u8);
            if (recovery || transports)
                response = null;
            else if (
                numbered
                && command[0] == 'W'
                && TryParseWait(command, out var revision, out var round)
            )
            {
                _watchers ??= Enumerable.Repeat(Task.CompletedTask, MaxPipeInstances - 2).ToArray();
                var free = Array.FindIndex(_watchers, task => task.IsCompleted);
                if (free >= 0)
                {
                    var changed = slot.WhenChanged(revision, round);
                    // 先成功创建下一个入口再交出当前连接. 等待任务不读写管理状态.
                    var next = CreateServer();
                    _watchers[free] = NotifyAsync(server, changed, stop);
                    return (false, next);
                }
                // 满额时不等待读取确认, 即使客户端没有读到提示也会按常规间隔刷新.
                await server.WriteAsync("B\n"u8.ToArray(), token);
                return default;
            }
            else
            {
                if (
                    command[0]
                    is (byte)'N'
                        or (byte)'M'
                        or (byte)'L'
                        or (byte)'P'
                        or (byte)'D'
                        or (byte)'T'
                        or (byte)'A'
                        or (byte)'I'
                )
                {
                    if (command[0] is (byte)'P' or (byte)'A' or (byte)'L' or (byte)'N')
                        await invitations.ReleaseSuggestionsAsync(slot);
                    response = await slot.UpdateNetworkAsync(command, invitations.ReleaseListener);
                    if (command[0] != 'M')
                        await invitations.RefreshAsync(
                            response is null && command[0] != 'T' ? slot : null
                        );
                }
                else
                    response = Respond(command, quit);
            }
            // 仅串行管理循环使用此缓冲. 发现推荐可独立于判定轮次过期, 必须每次重新生成.
            ReadOnlyMemory<byte> frame;
            var read = command.AsSpan().SequenceEqual("S"u8);
            var mode = _mode;
            (NetworkSlot? Slot, Preview? Preview, string? Mode) current = default;
            if (
                read
                && previous.Mode == mode
                && previous.Slot == slot
                && previous.Preview is not null
                && ReferenceEquals(previous.Preview, slot.ReusablePreview)
            )
            {
                current = previous;
                frame = _statusBuffer!.WrittenMemory;
            }
            else if (response is null)
            {
                var status =
                    recovery ? slot.RecoveryStatus
                    : quit ? new DaemonStatus(false)
                    : slot.ReadStatus(detailed) with
                    {
                        Mode = mode,
                        Transports = transports ? slot.Measurements.Transports() : null,
                        Networks = _slots.Select(value => value.Summary).ToArray(),
                    };
                frame = EncodeStatus(_statusBuffer ??= new(4096), status);
                if (read && !status.DiscoveryEnabled)
                {
                    current = (slot, status.Preview, mode);
                }
            }
            else
            {
                frame = Encoding.UTF8.GetBytes(response + "\n");
            }
            await server.WriteAsync(frame, token);
            await server.ReadExactlyAsync(header.AsMemory(0, 1), token);
            _lastRead = current;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            // 客户端超时仅释放当前连接.
        }
        catch (IOException)
        {
            // 对端可在收到快照之前退出.
        }
        catch (Exception error)
            when (error
                    is System.ComponentModel.Win32Exception
                        or UnauthorizedAccessException
                        or System.Security.SecurityException
            )
        {
            // 无法识别客户端时拒绝请求, 关闭本次连接.
            return default;
        }
        return (quit, null);
    }

    /// <summary>将完整状态直接编码为一行 UTF-8, 保持原来的源生成契约和换行符.</summary>
    /// <param name="buffer">本后台独占的可扩容响应缓冲.</param>
    /// <param name="status">已完成权限检查的状态快照.</param>
    /// <returns>仅在下次复用缓冲前有效的完整响应.</returns>
    internal static ReadOnlyMemory<byte> EncodeStatus(
        ArrayBufferWriter<byte> buffer,
        DaemonStatus status
    )
    {
        buffer.Clear();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            JsonSerializer.Serialize(writer, status, VelaJson.Default.DaemonStatus);
        }
        buffer.GetSpan(1)[0] = (byte)'\n';
        buffer.Advance(1);
        return buffer.WrittenMemory;
    }

    /// <summary>只接受 W 后接 32 位网络版本及 19 位正整数轮次.</summary>
    /// <param name="command">已剥离网络编号的请求.</param>
    /// <param name="revision">客户端读到的网络版本.</param>
    /// <param name="round">客户端读到的预览轮次.</param>
    /// <returns>是否为合法等待请求.</returns>
    private static bool TryParseWait(byte[] command, out Guid revision, out long round)
    {
        revision = default;
        round = 0;
        if (command.Length != 52)
        {
            return false;
        }
        for (int i = 1; i < command.Length; i++)
        {
            if (
                command[i] is not (>= 48 and <= 57)
                && (i >= 33 || command[i] is not (>= 65 and <= 70 or >= 97 and <= 102))
            )
            {
                return false;
            }
        }
        return Guid.TryParseExact(Encoding.ASCII.GetString(command, 1, 32), "N", out revision)
            && long.TryParse(command.AsSpan(33), out round)
            && round > 0;
    }

    /// <summary>独占已验证的等待连接. 登记后只发短提示, 断开提前释放, 读写总计最多两秒.</summary>
    /// <param name="server">已从管理循环移交的连接.</param>
    /// <param name="changed">锁内登记的本网络信号.</param>
    /// <param name="stop">宿主退出或管理循环结束.</param>
    /// <returns>等待连接已释放.</returns>
    private static async Task NotifyAsync(
        NamedPipeServerStream server,
        Task changed,
        CancellationToken stop
    )
    {
        using (server)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var token = timeout.Token;
            try
            {
                await server.WriteAsync("W\n"u8.ToArray(), token);
                var closed = server.ReadAsync(new byte[1], token).AsTask();
                var refresh = Task.Delay(1000, token);
                var ready = await Task.WhenAny(changed, closed, refresh);
                if (ready != closed)
                {
                    await server.WriteAsync(
                        ready == changed ? "R\n"u8.ToArray() : "T\n"u8.ToArray(),
                        token
                    );
                }
                await closed;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                // 停机或慢客户端超时.
            }
            catch (IOException)
            {
                // 读者可以随时取消等待并关闭连接.
            }
            finally
            {
                timeout.Cancel();
            }
        }
    }

    /// <summary>执行请求, 配置先持久化再切换内存状态.</summary>
    /// <param name="command">操作字节及可选 JSON.</param>
    /// <param name="quit">当前宿主是否允许退出.</param>
    /// <returns>成功返回空值, 失败返回以感叹号开头的单行错误.</returns>
    private string? Respond(ReadOnlySpan<byte> command, bool quit)
    {
        if (command[0] == 'U')
        {
            try
            {
                var update =
                    JsonSerializer.Deserialize(command[1..], VelaJson.Default.PolicyUpdate)
                    ?? throw new InvalidDataException("参数不能为空.");
                if (update.Policy is null || update.Expected is null)
                {
                    return "!配置与编辑基准不能为空.";
                }
                if (update.Expected != _status.Policy || Configuration.Load() != update.Expected)
                {
                    return "!配置已被其他客户端修改, 请刷新后重试.";
                }
                Configuration.Save(update.Policy, true);
                Reset(update.Policy);
            }
            catch (Exception error)
                when (error
                        is IOException
                            or UnauthorizedAccessException
                            or ArgumentException
                            or JsonException
                            or InvalidDataException
                )
            {
                return "!更新失败, 原配置保留. " + error.Message.ReplaceLineEndings(" ");
            }
        }
        else if (!quit && !command.SequenceEqual("S"u8))
        {
            return "!操作不支持. 服务或临时后台由对应宿主停止.";
        }
        return null;
    }
}
