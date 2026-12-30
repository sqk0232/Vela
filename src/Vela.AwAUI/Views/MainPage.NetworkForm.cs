using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Vela.AwAUI.Models;

namespace Vela.AwAUI.Views;

/// <summary>两项输入由窗口控件持有, 不将密码明文绑定到草稿或组件属性.</summary>
internal sealed partial class MainPage
{
    private readonly Ref<Element> _networkName = new();
    private readonly Ref<Element> _machineName = new();
    private readonly Ref<Element> _networkPassword = new();
    private readonly Ref<Element> _storedPassword = new();
    private bool _showPassword;
    private NetworkDetails? _revealed;
    private Guid _revealRevision;
    private int _revealRequest;
    private bool _checking;
    private bool _unavailable;
    private static readonly SvgDocument Eye = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24"><path d="M2 12 Q12 -2 22 12 Q12 26 2 12 Z M9 12 A3 3 0 1 0 15 12 A3 3 0 1 0 9 12" fill="none" stroke="#76ead7" stroke-width="1.8" stroke-linejoin="round"/></svg>"""
    );
    private static readonly SvgDocument EyeOff = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24"><path d="M3 3 L21 21 M9 6 Q16 4 22 12 L19 15 M15 18 Q8 20 2 12 L5 9" fill="none" stroke="#76ead7" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"/></svg>"""
    );

    /// <summary>退出菜单并固定表单对应的网络.</summary>
    /// <param name="addTo">待添加的空位, 留空表示更换当前网络.</param>
    /// <param name="complete">原网络校验补全入口.</param>
    private void OpenNetworkForm(int? addTo, bool complete = false)
    {
        HideStoredPassword();
        ClosePicker();
        model.OpenNetworkEditor(Root!.Host!.Dispatcher!, Invalidate, addTo, complete);
    }

    /// <summary>仅控件在用户要求时持有解密值. 通过程序替换只读内容, 不保存编辑历史.</summary>
    /// <param name="value">展开时的短期值, 收起时传空串.</param>
    private void SetStoredPassword(string value)
    {
        if (_storedPassword.Current is not InputElement field)
            return;
        field.ReplaceRange(0, field.Value.Length, value, preserveHistory: false);
        field.SetSelectionRange(0, 0);
    }

    /// <summary>切页、切网、关闭及收起时立即擦除控件内容并作废待处理的请求.</summary>
    private void HideStoredPassword()
    {
        _revealRequest++;
        if (_revealed is not null)
            SetStoredPassword("");
        _revealed = null;
        _checking = _unavailable = false;
    }

    /// <summary>先验证请求仍对应用户所见的网络, 仅成功后解密并填入控件.</summary>
    /// <param name="details">点击时的受保护记录.</param>
    private void ToggleStoredPassword(NetworkDetails details)
    {
        if (_revealed is not null)
        {
            HideStoredPassword();
            Invalidate();
            return;
        }
        _checking = true;
        int request = ++_revealRequest;
        model.CheckPasswordTarget(
            Root!.Host!.Dispatcher!,
            valid =>
            {
                if (request != _revealRequest)
                    return;
                _checking = false;
                var status = model.Status;
                var password =
                    valid
                    && status is not null
                    && _section == 1
                    && !_menu
                    && !model.EditingNetwork
                    && model.Details(model.NetworkId) == details
                    && _storedPassword.Current is not null
                        ? details.Reveal(status)
                        : null;
                _unavailable = password is null;
                if (password is not null)
                {
                    _revealed = details;
                    _revealRevision = status!.NetworkRevision;
                    SetStoredPassword(password);
                }
                Invalidate();
            }
        );
        Invalidate();
    }

    /// <summary>管理页显示完整名称. 无本地副本时提供无损补全入口.</summary>
    /// <param name="network">管理页容器.</param>
    private void NetworkInformation(Div network)
    {
        var details = model.Details(model.NetworkId);
        var busy = model.Configuring || model.Switching || model.Saving || model.Networks is null;
        if (details is null || _unavailable)
        {
            network.Children.Add(
                new TextBlock("本机没有可读取的完整信息。可用已知网络名和密码核对并补全。")
                {
                    Class = "hint",
                }
            );
            network.Children.Add(
                new Button("补全网络信息")
                {
                    Id = "complete-network",
                    Class = "secondary",
                    Disabled = busy,
                    OnClick = _ => OpenNetworkForm(null, true),
                }
            );
            return;
        }
        network.Children.Add(
            new Input
            {
                Id = "stored-name",
                Class = "input network-full",
                AriaLabel = "完整网络名",
                Value = details.Name,
                ReadOnly = true,
                IsSensitive = true,
                ShowSuggestions = false,
                AutoCorrect = "off",
                AutoCapitalize = "off",
            }
        );
        network.Children.Add(
            new Div
            {
                Class = "password-row",
                Children =
                {
                    new Input
                    {
                        Id = "stored-password",
                        Class = "input secret",
                        Ref = _storedPassword,
                        AriaLabel = "已保存的网络密码",
                        InputType = _revealed is null ? "password" : "text",
                        Placeholder = "••••••••",
                        ReadOnly = true,
                        IsSensitive = true,
                        ShowSuggestions = false,
                        AutoCorrect = "off",
                        AutoCapitalize = "off",
                        OnCopy = e => e.PreventDefault(),
                        OnCut = e => e.PreventDefault(),
                    },
                    new Button
                    {
                        Id = "view-password",
                        Class = "eye",
                        Disabled = busy || _checking,
                        AriaLabel =
                            _checking ? "正在核对密码"
                            : _revealed is null ? "查看已保存的密码"
                            : "隐藏已保存的密码",
                        Children =
                        {
                            new Svg(_revealed is null ? Eye : EyeOff) { Width = 20, Height = 20 },
                        },
                        OnClick = _ => ToggleStoredPassword(details),
                    },
                },
            }
        );
        network.Children.Add(
            new TextBlock(
                details.SessionOnly
                    ? "未能安全保存到本机，名称和密码仅本窗口可查看。"
                    : "已由 Windows 保护，使用此账号可查看密码。"
            )
            {
                Class = details.SessionOnly ? "offline" : "hint",
            }
        );
    }

    /// <summary>改名只写当前网络的私有显示记录, 不更改设备路径或系统用户名.</summary>
    /// <param name="network">网络管理区域.</param>
    private void MachineNameEditor(Div network)
    {
        bool busy = model.Configuring || model.Switching || model.Saving || model.Networks is null;
        var error = model.MachineError(model.MachineInput);
        network.Children.Add(
            new TextBlock(
                "机器名称 · 最多 32 个字符。开启发现后共享自定义名称，留空使用仅本机可见的系统用户名。"
            )
            {
                Class = "muted",
            }
        );
        network.Children.Add(
            new Div
            {
                Class = "machine-row",
                Children =
                {
                    new Input
                    {
                        Id = "machine-alias",
                        AriaLabel = "机器名称",
                        Class = error == "" ? "input" : "input invalid",
                        Value = model.MachineInput,
                        Disabled = busy,
                        ShowSuggestions = false,
                        AutoCorrect = "off",
                        AutoCapitalize = "off",
                        OnInput = e =>
                        {
                            if (e.Target is not InputElement { IsComposing: true })
                            {
                                model.MachineInput = e.Value;
                                Invalidate();
                            }
                        },
                        OnSubmit = _ => model.RenameMachine(Root!.Host!.Dispatcher!, Invalidate),
                    },
                    new Button("保存名称")
                    {
                        Id = "rename-machine",
                        Class = "secondary",
                        Disabled = busy || error != "",
                        OnClick = _ => model.RenameMachine(Root!.Host!.Dispatcher!, Invalidate),
                    },
                    new Button("重载")
                    {
                        Id = "reload-machine",
                        Class = "secondary",
                        Disabled = busy,
                        OnClick = _ =>
                        {
                            model.DiscardMachineDraft();
                            Invalidate();
                        },
                    },
                },
            }
        );
        if (error != "")
            network.Children.Add(
                new TextBlock(error)
                {
                    Id = "machine-alias-error",
                    Class = "field-error",
                    Role = Role.Status,
                }
            );
    }

    /// <summary>切换密码输入框的绘制方式, 保留输入、焦点与选区.</summary>
    private void TogglePassword()
    {
        if (_networkPassword.Current is not InputElement input)
            return;
        var start = input.SelectionAnchor;
        var end = input.SelectionFocus;
        _showPassword = !_showPassword;
        Invalidate();
        Root!.RequestAfterLayout(() =>
        {
            if (_networkPassword.Current == input)
            {
                input.Focus();
                input.SetSelectionRange(start, end);
            }
        });
    }

    /// <summary>隐藏窗口时收起已查看的密码并取消异步展开, 保留用户未提交的表单.</summary>
    internal void ConcealPasswords()
    {
        _showPassword = false;
        HideStoredPassword();
        Invalidate();
    }

    /// <summary>清空敏感输入和可撤销的编辑历史, 包括直接关闭窗口的情况.</summary>
    internal void ClearNetworkInputs()
    {
        static void Clear(Ref<Element> field)
        {
            if (field.Current is InputElement input)
            {
                if (input.IsComposing)
                    input.ResetTextInputComposition();
                input.ReplaceRange(0, input.Value.Length, "", preserveHistory: false);
            }
        }

        _showPassword = false;
        HideStoredPassword();
        Clear(_networkName);
        Clear(_networkPassword);
    }

    /// <summary>取消只丢弃本表单的输入, 不切换网络.</summary>
    private void CancelNetworkForm()
    {
        if (model.Configuring)
            return;
        ClearNetworkInputs();
        model.CancelNetworkEditor();
        Invalidate();
    }

    /// <summary>提交时才从控件读取输入, 成功后清空并解除模拟预览.</summary>
    private void SaveNetworkForm()
    {
        _showPassword = false;
        if (
            _networkName.Current is InputElement name
            && _networkPassword.Current is InputElement password
        )
            model.SaveNetwork(
                name.Value,
                password.Value,
                Root!.Host!.Dispatcher!,
                () =>
                {
                    if (!model.EditingNetwork)
                    {
                        ClearNetworkInputs();
                        _example = null;
                        _hover = _pinned = null;
                    }
                    Invalidate();
                }
            );
    }

    /// <summary>添加、更换和补全使用同一表单, 更换时另行确认将被清除的设置.</summary>
    /// <param name="editor">当前编辑状态, 含本机别名, 不含网络名和密码.</param>
    /// <returns>替代常规导航的窗口内容, 防止键盘访问下层控件.</returns>
    private Node NetworkForm(NetworkEditor editor)
    {
        if (editor.Stale)
            ClearNetworkInputs();
        bool locked = model.Configuring || editor.Stale || editor.Target is null;
        var machineError = model.MachineError(editor.MachineName);
        bool disabled = locked || editor.Replacing && !editor.Confirmed || machineError != "";
        var title =
            editor.Completing ? "补全网络信息"
            : !editor.Replacing ? "添加网络"
            : editor.Stale ? "更换网络"
            : $"更换「{model.NetworkLabel(editor.Id, 8)}」";
        var form = new Div
        {
            Class = "network-card",
            Id = "network-card",
            Role = Role.Dialog,
            AriaLabel = title,
            Children =
            {
                new Div
                {
                    Class = "network-title",
                    Children =
                    {
                        new Svg(Logo) { Width = 28, Height = 28 },
                        new TextBlock(title) { Class = "title" },
                        new TextBlock("Vela") { Class = "end accent" },
                    },
                },
                new TextBlock(
                    editor.Completing
                        ? "输入原网络名和密码，仅在本机核对，保留设备路径和自动发现。"
                        : "请在需要互联的设备上使用相同的网络名和密码。"
                )
                {
                    Class = "network-help",
                },
                new Div
                {
                    Class = "network-label",
                    Children =
                    {
                        new TextBlock("网络名"),
                        new TextBlock("1 至 64 个字符") { Class = "end hint" },
                    },
                },
                new Input
                {
                    Id = "network-name",
                    Ref = _networkName,
                    AriaLabel = "网络名",
                    Class = "input secret",
                    InputType = "text",
                    IsSensitive = true,
                    ShowSuggestions = false,
                    AutoCorrect = "off",
                    AutoCapitalize = "off",
                    Disabled = locked,
                    OnCopy = e => e.PreventDefault(),
                    OnCut = e => e.PreventDefault(),
                    OnSubmit = _ => _networkPassword.Current?.Focus(),
                },
                new Div
                {
                    Class = "network-label",
                    Children =
                    {
                        new TextBlock("密码"),
                        new TextBlock("12 至 128 个字符，至少 6 种不同字符") { Class = "end hint" },
                    },
                },
                new Div
                {
                    Class = "password-row",
                    Children =
                    {
                        new Input
                        {
                            Id = "network-password",
                            Ref = _networkPassword,
                            AriaLabel = "密码",
                            Class = "input secret",
                            InputType = _showPassword ? "text" : "password",
                            IsSensitive = true,
                            ShowSuggestions = false,
                            AutoCorrect = "off",
                            AutoCapitalize = "off",
                            Disabled = locked,
                            OnCopy = e => e.PreventDefault(),
                            OnCut = e => e.PreventDefault(),
                            OnSubmit = _ => _machineName.Current?.Focus(),
                        },
                        new Button
                        {
                            Id = "show-password",
                            Class = "eye",
                            Disabled = locked,
                            AriaLabel = _showPassword ? "隐藏密码" : "显示密码",
                            OnPointerDown = e => e.PreventDefault(),
                            OnClick = _ => TogglePassword(),
                            Children =
                            {
                                new Svg(_showPassword ? EyeOff : Eye) { Width = 20, Height = 20 },
                            },
                        },
                    },
                },
                new TextBlock(
                    OperatingSystem.IsWindows()
                        ? "区分大小写，首尾不留空白。保存后此 Windows 账号可查看密码。"
                        : "区分大小写，首尾不留空白。名称和密码仅本窗口可查看。"
                )
                {
                    Class = "muted",
                },
                new Div
                {
                    Class = "network-label",
                    Children =
                    {
                        new TextBlock("机器名称"),
                        new TextBlock("最多 32 个字符 · 发现时共享自定义名，默认用户名仅本机可见")
                        {
                            Class = "end hint",
                        },
                    },
                },
                new Input
                {
                    Id = "machine-name",
                    Ref = _machineName,
                    AriaLabel = "机器名称",
                    Class = machineError == "" ? "input secret" : "input secret invalid",
                    Value = editor.MachineName,
                    Disabled = locked,
                    ShowSuggestions = false,
                    AutoCorrect = "off",
                    AutoCapitalize = "off",
                    OnInput = e =>
                    {
                        if (e.Target is not InputElement { IsComposing: true })
                        {
                            editor.MachineName = e.Value;
                            editor.Error = "";
                            Invalidate();
                        }
                    },
                    OnSubmit = _ => SaveNetworkForm(),
                },
            },
        };
        if (machineError != "")
            form.Children.Add(
                new TextBlock(machineError)
                {
                    Id = "machine-name-error",
                    Class = "field-error",
                    Role = Role.Status,
                }
            );
        if (editor.Replacing && !editor.Stale)
        {
            form.Children.Add(
                new global::AwAUI.Controls.CheckBox
                {
                    Id = "acknowledge-replace",
                    Class = "replace-ack",
                    Disabled = locked,
                    IsChecked = editor.Confirmed,
                    IsCheckedChanged = value =>
                    {
                        editor.Confirmed = value == true;
                        Invalidate();
                    },
                    Children = new()
                    {
                        new TextBlock(
                            $"清除「{model.NetworkLabel(editor.Id, 7)}」的设备地址和推荐，关闭自动发现。"
                        )
                        {
                            Class = "offline",
                        },
                    },
                }
            );
        }
        form.Children.Add(
            new TextBlock(
                editor.Stale || editor.Target is not null ? editor.Error : "正在读取网络状态…"
            )
            {
                Id = "network-notice",
                Class = "network-notice",
                Role = Role.Status,
            }
        );
        form.Children.Add(
            new Div
            {
                Class = "network-actions",
                Children =
                {
                    new Button("取消")
                    {
                        Id = "cancel",
                        Class = "secondary",
                        Disabled = model.Configuring,
                        OnClick = _ => CancelNetworkForm(),
                    },
                    new Button(
                        model.Configuring ? "正在保存…"
                        : editor.Completing ? "核对并补全"
                        : editor.Replacing ? "确认更换"
                        : "保存并加入"
                    )
                    {
                        Id = "save-network",
                        Class = disabled ? "primary locked" : "primary",
                        Disabled = disabled,
                        OnClick = _ => SaveNetworkForm(),
                    },
                },
            }
        );
        if (!locked && _networkName.Current is null or { IsDisabled: true })
            Root!.RequestAfterLayout(() => _networkName.Current?.Focus());
        return new Div
        {
            Key = editor,
            Class = "page network-page",
            OnKeyDown = e =>
            {
                if (e.PhysicalKey == PhysicalKey.Escape && !e.IsComposing)
                {
                    e.PreventDefault();
                    CancelNetworkForm();
                }
            },
            Children = { form },
        };
    }
}
