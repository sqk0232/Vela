using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Vela.Cli;

/// <summary>交互会话中由临时后台或服务配套桌面独占图标. 消息线程阻塞等待, 不轮询后台状态.</summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WindowsTray : IDisposable
{
    private const uint Callback = 0x8001;
    private const uint Recreate = 0x8002;
    private const uint Open = 0x8003;
    private const uint ShowMenu = 0x8004;
    private const int OpenCommand = 1;
    private const int ExitCommand = 2;
    internal const string ExitLabel = "退出";
    private const uint IconId = 1;
    private const uint AddIcon = 0;
    private const uint DeleteIcon = 2;

    [ThreadStatic]
    private static uint _taskbarCreated;
    private readonly Thread _thread;
    private readonly Action _requestExit;
    private readonly Action<WindowsTray> _open;
    private readonly Action? _registered;
    private readonly Action _lost;
    private readonly TaskCompletionSource<bool> _ready = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private nint _window;
    private volatile bool _stopping;

    /// <summary>仅在确认图标已注册后允许窗口后台驻留.</summary>
    internal Task<bool> Ready => _ready.Task;

    /// <summary>退出仅通知同一账号和登录会话内, 从同一配套目录启动的普通窗口.</summary>
    private static readonly NamedWaitHandleOptions ExitOptions = new()
    {
        CurrentUserOnly = true,
        CurrentSessionOnly = true,
    };

    /// <summary>按配套路径和每个桌面进程隔离. 重新打开的窗口不继承上一批的退出信号.</summary>
    /// <param name="directory">配套 CLI 的绝对目录.</param>
    /// <param name="pid">接收进程号.</param>
    /// <returns>当前用户会话内的事件名.</returns>
    private static string ExitName(string directory, int pid)
    {
        var location = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory))
            .ToUpperInvariant();
        return $"Vela.Exit.{pid}."
            + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(location)));
    }

    /// <summary>监听本进程普通桌面窗口的退出请求. 生命周期随宿主, 不轮询也不控制进程.</summary>
    internal sealed class ExitListener : IDisposable
    {
        private readonly EventWaitHandle _signal;
        private readonly RegisteredWaitHandle _wait;
        private volatile bool _disposed;

        /// <summary>同一进程的多窗口均可收到一次请求, 由窗口调度器决定何时关闭.</summary>
        /// <param name="directory">配套 CLI 目录.</param>
        /// <param name="request">只向自己窗口投递关窗通知.</param>
        internal ExitListener(string directory, Action request)
        {
            _signal = new EventWaitHandle(
                false,
                EventResetMode.ManualReset,
                ExitName(directory, Environment.ProcessId),
                ExitOptions
            );
            _wait = ThreadPool.RegisterWaitForSingleObject(
                _signal,
                (_, _) =>
                {
                    if (!_disposed)
                        request();
                },
                null,
                Timeout.Infinite,
                executeOnlyOnce: true
            );
        }

        /// <summary>先解除等待, 再释放属于当前窗口的事件句柄.</summary>
        public void Dispose()
        {
            _disposed = true;
            _wait.Unregister(null);
            _signal.Dispose();
        }
    }

    /// <summary>仅向已主动监听的窗口广播退出, 不打开进程控制句柄, 不通知服务或其他安装.</summary>
    /// <param name="directory">本托盘所属 CLI 目录.</param>
    internal static void RequestDesktopExit(string directory)
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName("Vela");
        }
        catch (Exception error)
            when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // 无法枚举桌面进程时仍须执行本托盘的退出逻辑.
            return;
        }
        foreach (var process in processes)
        {
            using (process)
            {
                SignalDesktop(directory, process.Id);
            }
        }
    }

    /// <summary>只有窗口已注册且属于当前用户和会话时才发信号, 不创建可残留的事件.</summary>
    /// <param name="directory">配套 CLI 目录.</param>
    /// <param name="pid">候选窗口进程.</param>
    internal static void SignalDesktop(string directory, int pid)
    {
        try
        {
            if (
                EventWaitHandle.TryOpenExisting(
                    ExitName(directory, pid),
                    ExitOptions,
                    out var signal
                )
            )
            {
                using (signal)
                    signal.Set();
            }
        }
        catch (Exception error)
            when (error
                    is UnauthorizedAccessException
                        or IOException
                        or WaitHandleCannotBeOpenedException
            )
        {
            // 其他用户、权限不匹配或目标已退出, 不影响其余窗口和本托盘的正常退出.
        }
    }

    /// <summary>仅为普通桌面会话创建消息线程.</summary>
    /// <param name="requestExit">通知托盘所属进程退出.</param>
    /// <param name="open">由所属进程恢复或打开窗口.</param>
    /// <param name="registered">系统已确认图标注册.</param>
    /// <param name="lost">意外失去图标时恢复窗口, 临时后台默认正常退出.</param>
    internal WindowsTray(
        Action requestExit,
        Action<WindowsTray> open,
        Action? registered = null,
        Action? lost = null
    )
    {
        _requestExit = requestExit;
        _open = open;
        _registered = registered;
        _lost = lost ?? requestExit;
        _thread = new Thread(Run) { IsBackground = true, Name = "Vela.Tray" };
        _thread.Start();
    }

    /// <summary>使用隐藏顶层窗口接收 Explorer 的广播. 所有窗口资源都在创建线程释放.</summary>
    private void Run()
    {
        try
        {
            using var guard = new Mutex(false, @"Local\Vela.Tray", out var first);
            if (!first)
                return;
            var module = GetModuleHandleW(null);
            // C# ApplicationIcon 生成的首个图标组. LoadIconW 返回系统共享句柄.
            var icon = LoadIconW(module, 32512);
            _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
            if (module == 0 || icon == 0 || _taskbarCreated == 0 || _stopping)
                return;
            fixed (char* name = "Vela.Resident.Tray")
            {
                var type = new WindowClass
                {
                    Name = name,
                    Instance = module,
                    Procedure = &WindowProc,
                };
                if (RegisterClassW(&type) == 0)
                    return;
                try
                {
                    var window = CreateWindowExW(
                        0,
                        name,
                        null,
                        0x80000000,
                        0,
                        0,
                        0,
                        0,
                        0,
                        0,
                        module,
                        0
                    );
                    if (window == 0)
                        return;
                    Volatile.Write(ref _window, window);
                    try
                    {
                        Pump(window, icon);
                    }
                    finally
                    {
                        Volatile.Write(ref _window, 0);
                        DestroyWindow(window);
                    }
                }
                finally
                {
                    UnregisterClassW(name, module);
                }
            }
        }
        catch (Exception error)
            when (error
                    is DllNotFoundException
                        or EntryPointNotFoundException
                        or UnauthorizedAccessException
                        or WaitHandleCannotBeOpenedException
                        or IOException
            )
        {
            // 缺少桌面组件时由窗口联动管理.
        }
        finally
        {
            if (!_ready.TrySetResult(false) && !_stopping)
                _lost();
        }
    }

    /// <summary>先确认图标可用, 再串行处理双击、右键菜单和任务栏重建.</summary>
    /// <param name="window">本线程拥有的不可见窗口.</param>
    /// <param name="icon">借用的程序图标.</param>
    private void Pump(nint window, nint icon)
    {
        var data = new IconData
        {
            Size = (uint)sizeof(IconData),
            Window = window,
            Id = IconId,
            Flags = 1 | 2 | 4, // NIF_MESSAGE | NIF_ICON | NIF_TIP
            CallbackMessage = Callback,
            Icon = icon,
        };
        "Vela".AsSpan().CopyTo(new Span<char>(data.Tip, 128));
        if (_stopping || Shell_NotifyIconW(AddIcon, &data) == 0)
            return;
        try
        {
            _ready.TrySetResult(true);
            _registered?.Invoke();
            Message message;
            while (!_stopping && GetMessageW(&message, 0, 0, 0) > 0)
            {
                if (message.Window == window && message.Id == Recreate)
                {
                    // Explorer 重启后若无法恢复图标, 不留下无退出入口的驻留进程.
                    if (Shell_NotifyIconW(AddIcon, &data) == 0 && Shell_NotifyIconW(1, &data) == 0)
                        break;
                }
                else if (message.Window == window && message.Id is Open or ShowMenu)
                {
                    var command = message.Id == Open ? OpenCommand : TrackMenu(window);
                    if (_stopping || DispatchCommand(command, () => _open(this), _requestExit))
                    {
                        _stopping = true;
                        break;
                    }
                }
                else
                    DispatchMessageW(&message);
            }
        }
        finally
        {
            Shell_NotifyIconW(DeleteIcon, &data);
        }
    }

    /// <summary>原生回调只投递固定消息, 不在回调栈内启动进程或读取文件.</summary>
    /// <param name="window">本线程的隐藏窗口.</param>
    /// <param name="message">系统消息号.</param>
    /// <param name="wParam">默认通知协议中的图标编号.</param>
    /// <param name="lParam">默认通知协议中的鼠标消息.</param>
    /// <returns>窗口过程的处理结果.</returns>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WindowProc(nint window, uint message, nuint wParam, nint lParam)
    {
        if (message == _taskbarCreated)
            PostMessageW(window, Recreate, 0, 0);
        else if (Notification(message, wParam, lParam) is var action && action != 0)
            PostMessageW(window, action, 0, 0);
        else if (message != 0x0010) // WM_CLOSE 不能越过后台生命周期销毁窗口.
            return DefWindowProcW(window, message, wParam, lParam);
        return 0;
    }

    /// <summary>使用默认通知协议, 只接受本图标的左键双击和右键释放.</summary>
    /// <param name="message">系统消息号.</param>
    /// <param name="icon">图标编号.</param>
    /// <param name="action">鼠标消息.</param>
    /// <returns>要投递的消息, 零表示忽略.</returns>
    internal static uint Notification(uint message, nuint icon, nint action) =>
        message != Callback || icon != IconId
            ? 0u
            : action switch
            {
                0x0203 => Open, // WM_LBUTTONDBLCLK
                0x0205 or 0x007B => ShowMenu, // WM_RBUTTONUP, WM_CONTEXTMENU
                _ => 0,
            };

    /// <summary>只接受同步菜单返回的选择或左键打开, 不接受外部 WM_COMMAND 停机.</summary>
    /// <param name="command">菜单项编号, 取消或失败为零.</param>
    /// <param name="open">恢复或启动配套窗口.</param>
    /// <param name="exit">通知本实例停止.</param>
    /// <returns>是否应结束消息循环并移除图标.</returns>
    internal static bool DispatchCommand(int command, Action open, Action exit)
    {
        if (command == ExitCommand)
        {
            exit();
            return true;
        }
        if (command == OpenCommand)
            open();
        return false;
    }

    /// <summary>在托盘线程跟踪一次原生菜单. 返回后按通知区域约定投递空消息.</summary>
    /// <param name="window">托盘所属的隐藏顶层窗口.</param>
    /// <returns>选中的命令, 取消或失败为零.</returns>
    private static int TrackMenu(nint window)
    {
        if (GetCursorPos(out var point) == 0)
            return 0;
        var menu = CreatePopupMenu();
        if (menu == 0)
            return 0;
        try
        {
            if (
                AppendMenuW(menu, 0, OpenCommand, "打开 Vela") == 0
                || AppendMenuW(menu, 0, ExitCommand, ExitLabel) == 0
            )
                return 0;
            const uint flags = 0x0002 | 0x0080 | 0x0100; // TPM_RIGHTBUTTON | NONOTIFY | RETURNCMD
            SetForegroundWindow(window);
            return TrackPopupMenu(menu, flags, point.X, point.Y, 0, window, 0);
        }
        finally
        {
            PostMessageW(window, 0, 0, 0);
            DestroyMenu(menu);
        }
    }

    /// <summary>唤醒阻塞中的消息线程. Explorer 无响应时不无限阻塞后台退出.</summary>
    public void Dispose()
    {
        _stopping = true;
        var window = Volatile.Read(ref _window);
        if (window != 0)
            PostMessageW(window, 0x001F, 0, 0); // WM_CANCELMODE 同时取消活动菜单.
        _thread.Join(TimeSpan.FromSeconds(1));
    }

    /// <summary>以有符号屏幕坐标支持位于主屏左方的副屏.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X,
            Y;
    }

    /// <summary>读取鼠标的屏幕位置.</summary>
    [LibraryImport("user32.dll")]
    private static partial int GetCursorPos(out Point point);

    /// <summary>创建当前线程负责销毁的菜单.</summary>
    [LibraryImport("user32.dll")]
    private static partial nint CreatePopupMenu();

    /// <summary>追加文本菜单项.</summary>
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int AppendMenuW(nint menu, uint flags, nuint id, string text);

    /// <summary>同步取得用户所选菜单项.</summary>
    [LibraryImport("user32.dll")]
    private static partial int TrackPopupMenu(
        nint menu,
        uint flags,
        int x,
        int y,
        int reserved,
        nint owner,
        nint bounds
    );

    /// <summary>销毁未附加到窗口的菜单.</summary>
    [LibraryImport("user32.dll")]
    private static partial int DestroyMenu(nint menu);

    /// <summary>按用户操作激活菜单所有者或目标窗口.</summary>
    [LibraryImport("user32.dll")]
    private static partial int SetForegroundWindow(nint window);

    /// <summary>查询窗口是否处于最小化状态.</summary>
    [LibraryImport("user32.dll")]
    private static partial int IsIconic(nint window);

    /// <summary>请求目标窗口线程异步恢复窗口.</summary>
    [LibraryImport("user32.dll")]
    private static partial int ShowWindowAsync(nint window, int command);

    /// <summary>WinUser.h 的 WNDCLASSW, 指针只在窗口类注册期间有效.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct WindowClass
    {
        public uint Style;
        public delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint> Procedure;
        public int ClassExtra,
            WindowExtra;
        public nint Instance,
            Icon,
            Cursor,
            Background;
        public char* Menu;
        public char* Name;
    }

    /// <summary>WinUser.h 的 MSG. Windows 上 POINT 为两个 32 位整数.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X,
            Y;
    }

    /// <summary>Shellapi.h 的 NOTIFYICONDATAW. 保留未使用的气泡及 GUID 字段以匹配系统布局.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct IconData
    {
        public uint Size;
        public nint Window;
        public uint Id,
            Flags,
            CallbackMessage;
        public nint Icon;
        public fixed char Tip[128];
        public uint State,
            StateMask;
        public fixed char Info[256];
        public uint Version;
        public fixed char Title[64];
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    /// <summary>借用当前进程的主模块.</summary>
    [LibraryImport("kernel32.dll")]
    private static partial nint GetModuleHandleW(char* name);

    /// <summary>按数字资源编号加载共享图标.</summary>
    [LibraryImport("user32.dll")]
    private static partial nint LoadIconW(nint module, nint id);

    /// <summary>取得 Explorer 广播使用的消息编号.</summary>
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessageW(string name);

    /// <summary>注册当前进程私有的窗口类.</summary>
    [LibraryImport("user32.dll")]
    private static partial ushort RegisterClassW(WindowClass* type);

    /// <summary>在窗口销毁后注销类.</summary>
    [LibraryImport("user32.dll")]
    private static partial int UnregisterClassW(char* name, nint module);

    /// <summary>创建无父级, 不可见, 不激活的托盘消息窗口.</summary>
    [LibraryImport("user32.dll")]
    private static partial nint CreateWindowExW(
        uint extra,
        char* type,
        char* title,
        uint style,
        int x,
        int y,
        int width,
        int height,
        nint parent,
        nint menu,
        nint module,
        nint parameter
    );

    /// <summary>在窗口所属线程销毁句柄.</summary>
    [LibraryImport("user32.dll")]
    private static partial int DestroyWindow(nint window);

    /// <summary>让系统处理与图标无关的窗口消息.</summary>
    [LibraryImport("user32.dll")]
    private static partial nint DefWindowProcW(
        nint window,
        uint message,
        nuint wParam,
        nint lParam
    );

    /// <summary>阻塞读取线程消息, 返回非正值时退出.</summary>
    [LibraryImport("user32.dll")]
    private static partial int GetMessageW(Message* message, nint window, uint min, uint max);

    /// <summary>在当前线程分派已读取的窗口消息.</summary>
    [LibraryImport("user32.dll")]
    private static partial nint DispatchMessageW(Message* message);

    /// <summary>投递消息而不等待窗口线程处理.</summary>
    [LibraryImport("user32.dll")]
    private static partial int PostMessageW(nint window, uint message, nuint wParam, nint lParam);

    /// <summary>向当前用户的通知区域注册或移除指定图标.</summary>
    [LibraryImport("shell32.dll")]
    private static partial int Shell_NotifyIconW(uint operation, IconData* data);
}
