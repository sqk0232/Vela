using System.Runtime.Versioning;
using System.Security.Principal;
using AwAUI.Platform;
using AwAUI.UI;
using Vela.AwAUI.ViewModels;
using Vela.Cli;
using Vela.Core;

namespace Vela.AwAUI;

/// <summary>已安装系统服务时由普通交互桌面提供托盘. 所有窗口状态都只在界面线程修改.</summary>
internal sealed class ServiceTray : IDisposable
{
    private readonly Window _window;
    private readonly MainViewModel _model;
    private readonly Action _conceal;
    private readonly Func<Action, Action, Action, Action, IDisposable> _register;
    private IDisposable? _icon;
    private IDisposable? _exitListener;
    private Action? _notifyWindows;
    private bool _ready;
    private bool _hidden;
    private int _generation;

    /// <summary>排除管理员维护会话, 让托盘消息线程只向窗口调度器投递动作.</summary>
    /// <param name="window">当前桌面主窗口.</param>
    /// <param name="model">本窗口观察的后台.</param>
    /// <param name="conceal">隐藏密码并取消未完成的展开.</param>
    /// <returns>普通桌面的托盘生命周期, 无资格注册时为空.</returns>
    [SupportedOSPlatform("windows")]
    internal static ServiceTray? Attach(Window window, MainViewModel model, Action conceal)
    {
        try
        {
            using var account = WindowsIdentity.GetCurrent();
            if (new WindowsPrincipal(account).IsInRole(WindowsBuiltInRole.Administrator))
                return null;
        }
        catch (Exception error)
            when (error is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
        var dispatcher = window.Host!.Dispatcher!;
        var tray = new ServiceTray(
            window,
            model,
            conceal,
            (ready, open, exit, lost) =>
                new WindowsTray(
                    () => dispatcher.Post(exit),
                    _ => dispatcher.Post(open),
                    () => dispatcher.Post(ready),
                    () => dispatcher.Post(lost)
                )
        );
        var directory = DaemonClient.FindCliDirectory();
        tray._notifyWindows = () => WindowsTray.RequestDesktopExit(directory);
        try
        {
            tray._exitListener = new WindowsTray.ExitListener(
                directory,
                () => dispatcher.Post(tray.ExitWindow)
            );
        }
        catch (Exception error)
            when (error
                    is UnauthorizedAccessException
                        or IOException
                        or WaitHandleCannotBeOpenedException
            )
        {
            // 事件名称被占用或安全描述符不匹配时仍保留普通关窗, 不使用权限更宽的通知方式.
        }
        return tray;
    }

    /// <summary>根据当前服务状态建立或释放托盘, 离屏验证使用模拟的注册回执.</summary>
    /// <param name="window">当前主窗口.</param>
    /// <param name="model">当前窗口的后台状态.</param>
    /// <param name="conceal">隐藏窗口前收起敏感信息.</param>
    /// <param name="register">接收就绪、打开、退出、失效四种通知的注册入口.</param>
    internal ServiceTray(
        Window window,
        MainViewModel model,
        Action conceal,
        Func<Action, Action, Action, Action, IDisposable> register
    )
    {
        _window = window;
        _model = model;
        _conceal = conceal;
        _register = register;
        window.ClosingRequested += Closing;
        model.BackgroundChanged += Update;
        Update();
    }

    /// <summary>仅在服务已安装且没有临时托盘时注册. 代次屏蔽已释放图标的在途事件.</summary>
    private void Update()
    {
        if (
            _model.Background?.Service is not (VelaService.Running or VelaService.Stopped)
            || _model.Status?.Mode is "resident" or "resident-linked" or "desktop"
        )
        {
            Release();
            return;
        }
        if (_icon is not null)
            return;
        int generation = ++_generation;
        Action Current(Action action) =>
            () =>
            {
                if (generation == _generation && !_window.IsClosed)
                    action();
            };
        _icon = _register(
            Current(() => _ready = true),
            Current(Open),
            Current(() =>
            {
                _notifyWindows?.Invoke();
                ExitWindow();
            }),
            Current(Release)
        );
    }

    /// <summary>不经过用户关窗的隐藏分支. 本窗口只取消自身重连, 服务独立运行.</summary>
    internal void ExitWindow()
    {
        if (_window.IsClosed)
            return;
        _model.StopForTrayExit();
        _ready = false;
        _hidden = false;
        _window.Close();
    }

    /// <summary>只拦截用户关窗, 注册失败、退出、系统关机均按宿主默认规则关闭.</summary>
    /// <param name="args">宿主区分用户关窗与程序退出.</param>
    private void Closing(WindowClosingEventArgs args)
    {
        if (!_ready || args.Reason != WindowCloseReason.UserClosing)
            return;
        _conceal();
        args.Cancel = true;
        _hidden = true;
        _window.Hide();
    }

    /// <summary>恢复本窗口, 不启动第二个进程或请求服务重启.</summary>
    private void Open()
    {
        _hidden = false;
        if (!_window.IsVisible)
            _window.Show();
        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    /// <summary>失去托盘或服务被卸载时, 不让窗口隐藏在没有恢复入口的状态.</summary>
    private void Release()
    {
        ++_generation;
        _ready = false;
        _icon?.Dispose();
        _icon = null;
        if (_hidden && !_window.IsClosed)
            Open();
    }

    /// <summary>窗口退出只释放交互桌面的图标, 不控制服务.</summary>
    public void Dispose()
    {
        _exitListener?.Dispose();
        _model.BackgroundChanged -= Update;
        _window.ClosingRequested -= Closing;
        _hidden = false;
        Release();
    }
}
