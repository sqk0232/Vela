using System.Diagnostics;
using System.Text;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.UI;
using Vela.AwAUI.Models;
using Vela.AwAUI.ViewModels;
using Vela.AwAUI.Views;
using Vela.Core;
using Xunit;

namespace Vela.AwAUI.Tests;

/// <summary>验证敏感字段、表单有效期及本机后台提交.</summary>
public sealed partial class DesktopTests
{
    /// <summary>完整的离线空状态, 不向真实后台发请求.</summary>
    /// <returns>带实例和编辑版本的空网络快照.</returns>
    private static DaemonStatus EmptyStatus() =>
        new(
            true,
            42,
            DateTimeOffset.UnixEpoch,
            CliDirectory: AppContext.BaseDirectory,
            Paths: [],
            NetworkRevision: Guid.NewGuid(),
            Networks: Summary()
        );

    /// <summary>挂载无连接页面, 在无窗口平台执行操作并保证关闭时清空输入.</summary>
    /// <param name="model">待测窗口状态.</param>
    /// <param name="run">离屏交互与验证.</param>
    /// <param name="width">客户区宽度.</param>
    /// <param name="height">客户区高度.</param>
    /// <param name="prepare">挂载前准备页面.</param>
    /// <param name="route">模拟路由查询, 离屏测试不访问真实网络.</param>
    /// <param name="scale">模拟系统渲染缩放.</param>
    /// <param name="classic">模拟 Windows 常驻滚动条.</param>
    private static void WithForm(
        MainViewModel model,
        Action<InputSession, UIHost, HeadlessPlatform> run,
        int width = 800,
        int height = 600,
        Action<MainPage>? prepare = null,
        Func<System.Net.IPEndPoint, string?>? route = null,
        double scale = 1,
        bool classic = false
    )
    {
        var platform = new HeadlessPlatform();
        platform.DefaultScale = scale;
        if (classic)
            platform.DefaultScrollbarStyle = ScrollbarStyle.Classic;
        using var builder = AwAppBuilder.Create().UsePlatform(platform).UseSoftwareRenderer();
        var page = new MainPage(model, false, route ?? (_ => "10.20.0.1"));
        prepare?.Invoke(page);
        using var timeout = new Timer(
            _ => platform.Exit(),
            null,
            TimeSpan.FromSeconds(20),
            Timeout.InfiniteTimeSpan
        );
        Exception? failure = null;
        bool done = false;
        builder.ConfigureMountedHost(
            (host, _) =>
            {
                Assert.Same(host, Application.Current?.WindowManager?.MainWindow?.Host);
                platform.Dispatcher.Post(() =>
                {
                    try
                    {
                        host.RunFrame();
                        run(new InputSession(host), host, platform);
                        done = true;
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                    finally
                    {
                        platform.Exit();
                    }
                });
            }
        );
        try
        {
            Assert.Equal(
                0,
                builder
                    .UseStyleSheet(MainPage.Css)
                    .Run([], _ => page, w => w.Size = new Size(width, height))
            );
        }
        finally
        {
            page.ClearNetworkInputs();
        }
        Assert.True(done, failure?.ToString());
    }

    /// <summary>通过真实离屏键盘录入, 验证剪切和复制不能写出明文.</summary>
    /// <param name="ui">当前交互会话.</param>
    /// <param name="host">离屏宿主.</param>
    /// <param name="id">控件标识.</param>
    /// <param name="value">测试用合成值.</param>
    /// <returns>供验证清理结果的输入框.</returns>
    private static InputElement EnterSecret(InputSession ui, UIHost host, string id, string value)
    {
        var window = (HeadlessWindow)host.Window;
        var clipboard = Assert.IsType<HeadlessClipboard>(window.Clipboard);
        var count = clipboard.WriteCount;
        var input = Assert.IsType<InputElement>(ui.Find(id));
        Assert.Equal(id == "network-password", input.IsPassword);
        Assert.True(input.IsSensitive && !input.ShowSuggestions);
        ui.Click(id);
        Assert.True(input.IsFocused);
        window.SendText(value);
        host.RunFrame();
        input.SelectAll();
        window.TypeKey(PhysicalKey.KeyC, KeyModifiers.Control);
        window.TypeKey(PhysicalKey.KeyX, KeyModifiers.Control);
        host.RunFrame();
        Assert.Equal(count, clipboard.WriteCount);
        Assert.True(input.Value == value);
        Assert.DoesNotContain(value, ui.Content);
        return input;
    }

    /// <summary>比较实际像素, 判断同长度异文是否被遮挡.</summary>
    /// <param name="host">离屏绘制宿主.</param>
    /// <param name="input">仅含合成数据的密码输入控件.</param>
    /// <param name="masked">预期是否遮挡.</param>
    private static void AssertMaskedPixels(UIHost host, InputElement input, bool masked = true)
    {
        input.Blur();
        byte[] Pixels()
        {
            host.RunFrame();
            using var frame = input.CaptureSnapshot(null)!;
            return frame.ToRgbaUnpremultiplied();
        }
        string previous = input.Value;
        var first = Pixels();
        Assert.True(
            input.ReplaceRange(0, previous.Length, new string('W', previous.Length), false)
        );
        Assert.Equal(masked, Pixels().AsSpan().SequenceEqual(first));
        Assert.True(input.ReplaceRange(0, previous.Length, "", false));
        Assert.False(Pixels().AsSpan().SequenceEqual(first));
        Assert.True(input.ReplaceRange(0, 0, previous, false));
    }

    /// <summary>保留刷新中的输入, 取消、失效、关闭时不遗留输入或覆盖其他草稿.</summary>
    /// <param name="width">客户区宽度.</param>
    /// <param name="height">客户区高度.</param>
    /// <returns>窗口模型已释放.</returns>
    [Theory]
    [InlineData(1100, 780)]
    [InlineData(800, 600)]
    public async Task NetworkFormMasksInputAndRejectsStaleEdits(int width, int height)
    {
        await using var model = new MainViewModel();
        var empty = EmptyStatus();
        model.ApplyStatus(empty, model.Generation);
        model.Draft.Dirty = true;
        model.Draft.MinSamples = "78";
        InputElement? closed = null;
        WithForm(
            model,
            (ui, host, _) =>
            {
                ui.Click("network-picker");
                Assert.DoesNotContain("终端", ui.Content);
                Assert.DoesNotContain("网络 1", ui.Content);
                Assert.True(ui.Find("network-name").IsFocused);
                var account = Assert.IsType<InputElement>(ui.Find("machine-name"));
                Assert.True(account.Value == Environment.UserName);
                ui.Click("machine-name");
                account.SelectAll();
                ((HeadlessWindow)host.Window).SendText(new string('a', 33));
                host.RunFrame();
                Assert.True(ui.Find("save-network").IsDisabled);
                Assert.Contains("32", ui.Find("machine-name-error").TextContent);
                Assert.Equal(33, account.Value.Length);
                account.SelectAll();
                ((HeadlessWindow)host.Window).SendText("设备 甲");
                host.RunFrame();
                Assert.False(ui.Find("save-network").IsDisabled);
                var box = ui.Find("network-card").GetBoundingClientRect();
                Assert.True(box.Y >= 0 && box.Y + box.Height <= height);
                var name = EnterSecret(ui, host, "network-name", "测试组");
                var inputBounds = ui.Find("network-password").GetBoundingClientRect();
                var eyeBounds = ui.Find("show-password").GetBoundingClientRect();
                Assert.True(
                    eyeBounds.X > inputBounds.X
                        && eyeBounds.X + eyeBounds.Width <= inputBounds.X + inputBounds.Width
                );
                Assert.True(
                    eyeBounds.Y >= inputBounds.Y
                        && eyeBounds.Y + eyeBounds.Height <= inputBounds.Y + inputBounds.Height
                );
                var password = EnterSecret(ui, host, "network-password", "短文本");
                var previewDirectory = Environment.GetEnvironmentVariable("VELA_EYE_RENDER_OUTPUT");
                if (!string.IsNullOrEmpty(previewDirectory))
                {
                    password.Blur();
                    host.RunFrame();
                    using var maskedFrame = host.CaptureSnapshot(null)!;
                    PngCodec.Save(
                        maskedFrame,
                        Path.Combine(previewDirectory, $"add-masked-{width}x{height}.png")
                    );
                }
                var toggle = ui.Find("show-password");
                password.Focus();
                ((HeadlessWindow)host.Window).TypeKey(PhysicalKey.Tab, KeyModifiers.None);
                Assert.True(toggle.IsFocused);
                ((HeadlessWindow)host.Window).TypeKey(PhysicalKey.Enter, KeyModifiers.None);
                host.RunFrame();
                Assert.False(password.IsPassword);
                var screenshotDirectory = Environment.GetEnvironmentVariable(
                    "VELA_EYE_RENDER_OUTPUT"
                );
                if (!string.IsNullOrEmpty(screenshotDirectory))
                {
                    Assert.True(
                        password.ReplaceRange(0, password.Value.Length, new string('W', 128), false)
                    );
                    password.Blur();
                    host.RunFrame();
                    using var frame = host.CaptureSnapshot(null)!;
                    PngCodec.Save(
                        frame,
                        Path.Combine(screenshotDirectory, $"add-long-{width}x{height}.png")
                    );
                    var first = frame.ToRgbaUnpremultiplied();
                    Assert.True(
                        password.ReplaceRange(0, password.Value.Length, new string('i', 128), false)
                    );
                    host.RunFrame();
                    using var alternate = host.CaptureSnapshot(null)!;
                    var second = alternate.ToRgbaUnpremultiplied();
                    for (var y = (int)eyeBounds.Y; y < (int)(eyeBounds.Y + eyeBounds.Height); y++)
                    {
                        for (
                            var x = (int)eyeBounds.X;
                            x < (int)(eyeBounds.X + eyeBounds.Width);
                            x++
                        )
                        {
                            var offset = (y * width + x) * 4;
                            Assert.True(
                                first.AsSpan(offset, 4).SequenceEqual(second.AsSpan(offset, 4)),
                                $"text overlaps eye at {x},{y}"
                            );
                        }
                    }
                    Assert.True(password.ReplaceRange(0, password.Value.Length, "短文本", false));
                }
                toggle = ui.Find("show-password");
                password.Focus();
                ((HeadlessWindow)host.Window).TypeKey(PhysicalKey.Tab, KeyModifiers.None);
                Assert.True(toggle.IsFocused);
                ((HeadlessWindow)host.Window).TypeKey(PhysicalKey.Enter, KeyModifiers.None);
                host.RunFrame();
                Assert.True(password.IsPassword);
                AssertMaskedPixels(host, name, false);
                AssertMaskedPixels(host, password);
                ui.Click("network-password");
                password.SetSelectionRange(1, 2);
                ui.Click("show-password");
                Assert.Same(password, ui.Find("network-password"));
                Assert.True(password.IsFocused);
                Assert.Equal(1, password.SelectionStart);
                Assert.Equal(2, password.SelectionEnd);
                Assert.False(password.IsPassword);
                Assert.True(password.IsSensitive);
                Assert.True(password.Value == "短文本");
                var window = (HeadlessWindow)host.Window;
                var clipboard = Assert.IsType<HeadlessClipboard>(window.Clipboard);
                var count = clipboard.WriteCount;
                password.SelectAll();
                window.TypeKey(PhysicalKey.KeyC, KeyModifiers.Control);
                window.TypeKey(PhysicalKey.KeyX, KeyModifiers.Control);
                host.RunFrame();
                Assert.Equal(count, clipboard.WriteCount);
                Assert.True(password.Value == "短文本");
                AssertMaskedPixels(host, password, false);
                ui.Click("show-password");
                Assert.True(password.IsPassword);
                AssertMaskedPixels(host, password);
                ui.Click("save-network");
                Assert.Contains("密码须为", ui.Content);
                Assert.DoesNotContain("短文本", ui.Content);
                model.ApplyStatus(empty, model.Generation);
                ((HeadlessWindow)host.Window).Resize(new Size(width + 12, height + 8), 1);
                host.RunFrame();
                host.RunFrame();
                Assert.Same(name, ui.Find("network-name"));
                Assert.Equal("测试组", name.Value);
                Assert.True(password.Value == "短文本");
                ui.Click("show-password");
                Assert.False(password.IsPassword);
                ui.Click("cancel");
                Assert.Empty(name.Value);
                Assert.Empty(password.Value);
                Assert.Null(model.Editor);
                ui.Click("network-picker");
                Assert.Empty(((InputElement)ui.Find("network-name")).Value);
                Assert.True(((InputElement)ui.Find("network-password")).IsPassword);
                var changed = empty with { NetworkRevision = Guid.NewGuid() };
                model.ApplyStatus(changed, model.Generation);
                Assert.True(model.Editor!.Stale);
                model.ApplyStatus(empty, model.Generation);
                ((HeadlessWindow)host.Window).Resize(new Size(width, height), 1);
                host.RunFrame();
                host.RunFrame();
                Assert.True(ui.Find("save-network").IsDisabled);
                ui.Click("save-network");
                Assert.False(model.Configuring);
                Assert.Contains("网络状态已变化", ui.Content);
                ui.Click("cancel");
                Assert.Equal("78", model.Draft.MinSamples);
                Assert.Empty(model.Events);
                ui.Click("network-picker");
                closed = EnterSecret(ui, host, "network-name", "临时输入");
            },
            width,
            height
        );
        Assert.Empty(closed!.Value);
    }

    /// <summary>用合成记录验证管理页密码按钮位置和收起时清空, 不连接后台.</summary>
    /// <param name="width">客户区宽度.</param>
    /// <param name="height">客户区高度.</param>
    [Theory]
    [InlineData(800, 600)]
    [InlineData(1100, 780)]
    public async Task StoredPasswordEyeIsInsideAndHidesSyntheticValue(int width, int height)
    {
        await using var model = new MainViewModel();
        var status = EmptyStatus() with { NetworkConfigured = true, Networks = Summary(1) };
        var details = (NetworkDetails)
            Activator.CreateInstance(
                typeof(NetworkDetails),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                null,
                ["模拟网络", new byte[32], new byte[32], null, new byte[32]],
                null
            )!;
        var entries = new NetworkDetails?[5];
        entries[1] = details;
        model.ApplyStatus(status, model.Generation, entries);
        MainPage? page = null;
        WithForm(
            model,
            (ui, host, _) =>
            {
                ui.Click("nav-1");
                var alias = (InputElement)ui.Find("machine-alias");
                Assert.True(alias.ReplaceRange(0, alias.Value.Length, "模拟设备", false));
                host.RunFrame();
                var input = (InputElement)ui.Find("stored-password");
                var inputBounds = input.GetBoundingClientRect();
                var eye = ui.Find("view-password");
                var eyeBounds = eye.GetBoundingClientRect();
                Assert.True(
                    eyeBounds.X > inputBounds.X
                        && eyeBounds.X + eyeBounds.Width <= inputBounds.X + inputBounds.Width
                );
                Assert.True(
                    eyeBounds.Y >= inputBounds.Y
                        && eyeBounds.Y + eyeBounds.Height <= inputBounds.Y + inputBounds.Height
                );
                Assert.True(
                    input.IsPassword
                        && input.ReadOnly
                        && input.IsSensitive
                        && input.Value.Length == 0
                );
                var screenshotDirectory = Environment.GetEnvironmentVariable(
                    "VELA_EYE_RENDER_OUTPUT"
                );
                if (!string.IsNullOrEmpty(screenshotDirectory))
                {
                    using var frame = host.CaptureSnapshot(null)!;
                    PngCodec.Save(
                        frame,
                        Path.Combine(screenshotDirectory, $"stored-{width}x{height}.png")
                    );
                }
                typeof(MainPage)
                    .GetField(
                        "_revealed",
                        System.Reflection.BindingFlags.Instance
                            | System.Reflection.BindingFlags.NonPublic
                    )!
                    .SetValue(page, details);
                Assert.True(input.ReplaceRange(0, 0, "synthetic-password-only", false));
                ui.Click("view-password");
                Assert.Empty(input.Value);
                Assert.True(((InputElement)ui.Find("stored-password")).IsPassword);
            },
            width,
            height,
            value => page = value
        );
    }

    /// <summary>验证更换和补全网络共用输入框内的眼睛.</summary>
    /// <param name="width">客户区宽度.</param>
    /// <param name="height">客户区高度.</param>
    [Theory]
    [InlineData(800, 600)]
    [InlineData(1100, 780)]
    public async Task ReplaceAndCompleteUseInlinePasswordEye(int width, int height)
    {
        await using var model = new MainViewModel();
        var status = EmptyStatus() with { NetworkConfigured = true, Networks = Summary(1) };
        model.ApplyStatus(status, model.Generation, new NetworkDetails?[5]);
        WithForm(
            model,
            (ui, host, _) =>
            {
                ui.Click("nav-1");
                foreach (var action in new[] { "replace-network", "complete-network" })
                {
                    ui.Click(action);
                    var machine = (InputElement)ui.Find("machine-name");
                    Assert.True(machine.ReplaceRange(0, machine.Value.Length, "模拟设备", false));
                    host.RunFrame();
                    var input = ui.Find("network-password").GetBoundingClientRect();
                    var eye = ui.Find("show-password").GetBoundingClientRect();
                    Assert.True(eye.X > input.X && eye.X + eye.Width <= input.X + input.Width);
                    Assert.True(eye.Y >= input.Y && eye.Y + eye.Height <= input.Y + input.Height);
                    var screenshotDirectory = Environment.GetEnvironmentVariable(
                        "VELA_EYE_RENDER_OUTPUT"
                    );
                    if (!string.IsNullOrEmpty(screenshotDirectory))
                    {
                        using var frame = host.CaptureSnapshot(null)!;
                        PngCodec.Save(
                            frame,
                            Path.Combine(screenshotDirectory, $"{action}-{width}x{height}.png")
                        );
                    }
                    ui.Click("cancel");
                }
            },
            width,
            height
        );
    }

    /// <summary>验证支持中文、内部空格、默认值和无效输入的处理.</summary>
    [Fact]
    public void MachineNamesValidateWithoutChangingProtocolIdentifiers()
    {
        Assert.True(MachineAlias.Valid("测试 设备"));
        Assert.True(MachineAlias.Valid(""));
        Assert.True(MachineAlias.Valid(new string('a', 32)));
        Assert.False(MachineAlias.Valid(new string('a', 33)));
        Assert.False(MachineAlias.Valid("  "));
        Assert.False(MachineAlias.Valid("有空格 "));
        Assert.False(MachineAlias.Valid("换\n行"));
        Assert.False(MachineAlias.Valid("坏\uD801"));
    }

    /// <summary>无头实测路径字段的中文输入法提交、粘贴、纠正及机器名不同规则.</summary>
    /// <param name="width">窗口宽度.</param>
    /// <param name="height">窗口高度.</param>
    /// <returns>窗口模型已释放.</returns>
    [Theory]
    [InlineData(800, 600)]
    [InlineData(1100, 780)]
    public async Task ValidatesPathNamesOnInputAndPaste(int width, int height)
    {
        await using var model = new MainViewModel(defaultMachineName: "合成账号");
        var status = EmptyStatus() with { NetworkConfigured = true, Networks = Summary(1) };
        model.ApplyStatus(status, 0);
        WithForm(
            model,
            (ui, host, platform) =>
            {
                ui.Click("nav-1");
                var window = (HeadlessWindow)host.Window;
                var alias = Assert.IsType<InputElement>(ui.Find("machine-alias"));
                ui.Click("machine-alias");
                alias.SelectAll();
                window.SendText(" 空白");
                host.RunFrame();
                Assert.True(ui.Find("rename-machine").IsDisabled);
                Assert.Contains("首尾", ui.Find("machine-alias-error").TextContent);
                alias.SelectAll();
                window.SendText("新 设备");
                host.RunFrame();
                Assert.False(ui.Find("rename-machine").IsDisabled);
                Assert.DoesNotContain("首尾", ui.Content);
                var advancedScroll = ui.Find("toggle-advanced").GetScrollContainer()!;
                advancedScroll.JumpTo(0, advancedScroll.MaxOffset.Y);
                host.RunFrame();
                ui.Click("toggle-advanced");
                var scroll = ui.Find("local-node").GetScrollContainer()!;
                scroll.JumpTo(0, scroll.MaxOffset.Y);
                host.RunFrame();
                Assert.Contains("1–32", ui.Find("path-name-rules").TextContent);
                Assert.True(ui.Find("add-path").IsDisabled);
                ui.Click("local-node");
                window.HeadlessTextInput.Compose("jie", 3);
                host.RunFrame();
                Assert.Empty(model.LocalNode);
                window.HeadlessTextInput.CommitComposition("节点");
                host.RunFrame();
                Assert.Equal("节点", model.LocalNode);
                Assert.Contains("英文字母", ui.Find("local-node-error").TextContent);
                void Type(string id, string value)
                {
                    ui.Click(id);
                    var input = Assert.IsType<InputElement>(ui.Find(id));
                    input.SelectAll();
                    window.SendText(value);
                    host.RunFrame();
                    Assert.Equal(value, input.Value);
                }
                Type("local-node", "Node-A");
                Type("remote-node", "node-a");
                Assert.Contains("不同", ui.Find("remote-node-error").TextContent);
                Type("remote-node", "node_b");
                ui.Click("path-name");
                var clipboard = Assert.IsType<HeadlessClipboard>(window.Clipboard);
                clipboard.Text = new string('w', 33);
                window.TypeKey(PhysicalKey.KeyV, KeyModifiers.Control);
                platform.RunFrame();
                host.RunFrame();
                Assert.Equal(33, model.Path.Length);
                Assert.Contains("32", ui.Find("path-name-error").TextContent);
                Assert.True(ui.Find("add-path").IsDisabled);
                Type("path-name", "fiber/1");
                Assert.Contains("英文字母", ui.Find("path-name-error").TextContent);
                Type("path-name", "fiber_1");
                Assert.False(ui.Find("add-path").IsDisabled);
                Assert.DoesNotContain("仅限英文字母", ui.Content);
                Assert.True(model.MachineInput == "新 设备");
            },
            width,
            height
        );
    }

    /// <summary>在两种窗口尺寸验证简易输入、预览及高级表单继承.</summary>
    [Theory]
    [InlineData(800, 600)]
    [InlineData(1100, 780)]
    public async Task SimplePathPreviewsAndCarriesIntoAdvanced(int width, int height)
    {
        await using var model = new MainViewModel(defaultMachineName: "模拟账号");
        model.ApplyStatus(
            EmptyStatus() with
            {
                NetworkConfigured = true,
                Networks = Summary(1),
            },
            0
        );
        WithForm(
            model,
            (ui, host, _) =>
            {
                ui.Click("nav-1");
                var scroll = ui.Find("simple-peer").GetScrollContainer()!;
                scroll.JumpTo(0, scroll.MaxOffset.Y);
                host.RunFrame();
                Assert.Empty(model.SimpleLocal);
                Assert.DoesNotContain("网卡", ui.Content);
                var peerInput = Assert.IsType<InputElement>(ui.Find("simple-peer"));
                peerInput.Focus();
                ((HeadlessWindow)host.Window).TypeKey(PhysicalKey.Tab, KeyModifiers.None);
                Assert.True(ui.Find("toggle-advanced").IsFocused);
                ui.Click("simple-peer");
                ((HeadlessWindow)host.Window).SendText("10.20.0.2");
                host.RunFrame();
                Assert.Equal("10.20.0.2", model.SimplePeer);
                Assert.Contains("10.20.0.1:", ui.Find("simple-preview").TextContent);
                scroll.JumpTo(0, scroll.MaxOffset.Y);
                host.RunFrame();
                Capture(host, $"manual-{width}");
                ui.Click("toggle-advanced");
                host.RunFrame();
                Assert.Equal("local", model.LocalNode);
                Assert.Equal("peer-10-20-0-2", model.RemoteNode);
                Assert.StartsWith("10.20.0.1:", model.Bind);
                Assert.True(model.HasDraft);
                model.SelectNetwork(2, automatic: true);
                Assert.Equal(1, model.NetworkId);
            },
            width,
            height
        );
    }

    /// <summary>推荐先选择再确认, 消失后重新出现必须重新选择.</summary>
    [Fact]
    public async Task RecommendationRequiresFreshSelection()
    {
        await using var model = new MainViewModel(defaultMachineName: "模拟账号");
        const string id = "0123456789abcdef0123456789abcdef0011223344556677";
        var status = EmptyStatus() with
        {
            NetworkConfigured = true,
            Networks = Summary(1),
            DiscoveryEnabled = true,
            Suggestions =
            [
                new PeerSuggestion(
                    id,
                    "模拟来源",
                    "10.20.0.3:22000",
                    "10.20.0.1:22000",
                    "10.20.0.2:22000"
                ),
            ],
        };
        model.ApplyStatus(status, 0);
        WithForm(
            model,
            (ui, host, _) =>
            {
                ui.Click("nav-1");
                var button = ui.Find("choose-peer");
                var scroll = button.GetScrollContainer()!;
                scroll.JumpTo(0, scroll.MaxOffset.Y);
                host.RunFrame();
                Assert.DoesNotContain("设备 GUID", ui.Content);
                ui.Click("choose-peer");
                ui.Click("suggestion-" + id);
                Assert.Contains("设备 GUID", ui.Content);
                Assert.Contains("确认添加此来源", ui.Content);
                Assert.Contains("忽略", ui.Content);
                model.Status = status with { Suggestions = [] };
                ui.Click("nav-0");
                ui.Click("nav-1");
                Assert.DoesNotContain("确认添加此来源", ui.Content);
                model.Status = status;
                ui.Click("nav-0");
                ui.Click("nav-1");
                Assert.Contains("选择推荐设备", ui.Content);
                Assert.DoesNotContain("确认添加此来源", ui.Content);
            }
        );
    }

    /// <summary>切换网络应保护未保存的机器名, 确认切换或身份更新后不得带入其他网络.</summary>
    /// <returns>离屏交互验证完成.</returns>
    [Fact]
    public async Task MachineDraftNeedsSwitchConfirmation()
    {
        await using var model = new MainViewModel(defaultMachineName: "模拟账号");
        var first = EmptyStatus() with { NetworkConfigured = true, Networks = Summary(1, 2) };
        model.ApplyStatus(first, 0);
        model.MachineInput = "草稿甲";
        Assert.True(model.HasDraft);
        model.SelectNetwork(2, automatic: true);
        Assert.Equal(1, model.NetworkId);
        WithForm(
            model,
            (ui, host, _) =>
            {
                ui.Click("network-picker");
                ui.Click("network-2");
                ui.Click("cancel");
                Assert.True(model.MachineInput == "草稿甲");
                ui.Click("network-picker");
                ui.Click("network-2");
                ui.Click("discard");
                Assert.Equal(2, model.NetworkId);
                Assert.False(model.HasDraft);
                Assert.True(model.MachineInput == "模拟账号");
            }
        );
        var second = first with { NetworkId = 2, NetworkRevision = Guid.NewGuid() };
        model.ApplyStatus(second, model.Generation);
        model.MachineInput = "草稿乙";
        model.ApplyStatus(second with { NetworkRevision = Guid.NewGuid() }, model.Generation);
        Assert.False(model.HasDraft);
        Assert.True(model.MachineInput == "模拟账号");
    }

    /// <summary>空位占用、身份和地址变更、发现开关变化均不能用于旧表单.</summary>
    [Fact]
    public void NetworkEditorPinsIdentityAndConfiguration()
    {
        var empty = EmptyStatus();
        var add = new NetworkEditor(empty, 1, false);
        add.Begin(empty);
        var current = empty with { NetworkConfigured = true, Networks = Summary(1) };
        Assert.False(add.MatchesTarget(current));
        Assert.False(add.MatchesTarget(empty with { Paths = null }));
        Assert.False(add.MatchesTarget(empty with { DiscoveryEnabled = true }));
        Assert.False(add.MatchesTarget(empty with { NetworkId = 2 }));
        var replace = new NetworkEditor(current, 1, true);
        replace.Begin(current);
        Assert.True(replace.MatchesTarget(current));
        Assert.False(replace.MatchesTarget(current with { Pid = 43 }));
        Assert.False(replace.MatchesTarget(current with { StartedAtUtc = DateTimeOffset.UtcNow }));
        Assert.False(replace.MatchesTarget(current with { CliDirectory = null }));
        Assert.False(replace.MatchesTarget(current with { NetworkRevision = Guid.NewGuid() }));
        Assert.False(replace.MatchesTarget(current with { DiscoveryEnabled = true }));
        Assert.False(replace.MatchesTarget(current with { AutoAddEnabled = true }));
        Assert.False(
            replace.MatchesTarget(current with { Paths = [new("A", "B", "p", "b", "t")] })
        );
        Assert.False(replace.MatchesTarget(empty));
    }

    /// <summary>仅使用临时目录和自己持有的后台验证保存、更换及追加, 不加载既有配置.</summary>
    /// <returns>临时后台已退出并清理测试目录.</returns>
    [LiveBackendFact]
    public Task NetworkFormSavesThroughOwnedBackend() => WithTestCliAsync(ExerciseFormAsync);

    /// <summary>模拟服务重启后回读多个网络的私有名称. 不向未开启发现的网络同步, 也不混用别名或系统账号.</summary>
    /// <returns>测试后台和私有数据已释放.</returns>
    [LiveBackendFact]
    public Task RestoresExplicitAliasesOnEachDiscoveryNetwork() =>
        WithTestCliAsync(
            async (directory, lifetime) =>
            {
                var token = lifetime.Token;
                await using var session = await DesktopSession.OpenAsync(directory, token);
                Assert.True(session.OwnsProcess);
                for (int id = 1; id <= 3; id++)
                {
                    var initial = await DaemonClient.GetStatusAsync(directory, id, token);
                    var status = await DaemonClient.SetNetworkAsync(
                        directory,
                        $"设备网{id}".AsMemory(),
                        Guid.NewGuid().ToString("N").AsMemory(),
                        initial.NetworkRevision,
                        token,
                        id
                    );
                    if (id < 3)
                        status = await DaemonClient.SetDiscoveryAsync(
                            directory,
                            true,
                            false,
                            token,
                            id,
                            status.NetworkRevision
                        );
                    Assert.Null(status.SharedDeviceName);
                    Assert.True(
                        MachineAlias.Save(
                            status,
                            "",
                            $"测试设备{id}",
                            MachineAlias.Identity(status)
                        )
                    );
                }
                var selected = await DaemonClient.GetStatusAsync(directory, 1, token);
                selected = await MainViewModel.SyncDeviceNameAsync(selected, token);
                Assert.Equal("测试设备1", selected.SharedDeviceName);
                await MainViewModel.SyncOtherNetworksAsync(selected, token);
                Assert.Equal(
                    "测试设备2",
                    (await DaemonClient.GetStatusAsync(directory, 2, token)).SharedDeviceName
                );
                Assert.Null(
                    (await DaemonClient.GetStatusAsync(directory, 3, token)).SharedDeviceName
                );
                Assert.Equal(
                    "测试设备1",
                    (await DaemonClient.GetStatusAsync(directory, 1, token)).SharedDeviceName
                );
            }
        );

    /// <summary>离屏点击两个发现开关, 通过临时后台核对开关联动、重启保留和命令端回读.</summary>
    /// <returns>临时后台与测试目录均已释放.</returns>
    [LiveBackendFact]
    public Task AutoAddToggleUsesTheOwnedBackend() =>
        WithTestCliAsync(
            async (directory, lifetime) =>
            {
                var token = lifetime.Token;
                await using (var owner = await DesktopSession.OpenAsync(directory, token))
                {
                    Assert.True(owner.OwnsProcess);
                    var initial = await DaemonClient.GetStatusAsync(directory, token);
                    var joined = await DaemonClient.SetNetworkAsync(
                        directory,
                        "test-net".AsMemory(),
                        Guid.NewGuid().ToString("N").AsMemory(),
                        initial.NetworkRevision,
                        token
                    );
                    await using var model = new MainViewModel(
                        directory,
                        defaultMachineName: "模拟设备"
                    );
                    model.ApplyStatus(joined, 0);
                    WithForm(
                        model,
                        (ui, host, platform) =>
                        {
                            ui.Click("nav-1");
                            Assert.True(ui.Find("toggle-auto-add").IsDisabled);
                            void Toggle(string id)
                            {
                                var scroll = ui.Find(id).GetScrollContainer()!;
                                Assert.Equal(0, scroll.MaxOffset.X);
                                scroll.JumpTo(0, scroll.MaxOffset.Y);
                                host.RunFrame();
                                Assert.False(ui.Find(id).IsDisabled);
                                ui.Click(id);
                                while (model.Configuring)
                                {
                                    token.ThrowIfCancellationRequested();
                                    platform.RunFrame();
                                    Thread.Sleep(10);
                                }
                                host.RunFrame();
                            }
                            Toggle("toggle-discovery");
                            Assert.True(model.Status!.DiscoveryEnabled);
                            Assert.Null(model.Status.SharedDeviceName);
                            model.MachineInput = "测试机";
                            Toggle("rename-machine");
                            Assert.Equal("测试机", model.Status.SharedDeviceName);
                            model.MachineInput = "";
                            Toggle("rename-machine");
                            Assert.Null(model.Status.SharedDeviceName);
                            Assert.False(model.Status.AutoAddEnabled);
                            Toggle("toggle-auto-add");
                            Assert.Contains(
                                "关闭自动添加推荐设备",
                                ui.Find("toggle-auto-add").TextContent
                            );
                            Assert.True(model.Status!.AutoAddEnabled);
                            Toggle("toggle-auto-add");
                            Assert.False(model.Status!.AutoAddEnabled);
                            Assert.True(model.Status.DiscoveryEnabled);
                            Toggle("toggle-auto-add");
                            Toggle("toggle-discovery");
                            Assert.True(ui.Find("toggle-auto-add").IsDisabled);
                            Assert.False(model.Status!.AutoAddEnabled);
                            Toggle("toggle-discovery");
                            Assert.False(model.Status!.AutoAddEnabled);
                            Toggle("toggle-auto-add");
                            Assert.True(model.Status!.AutoAddEnabled);
                        }
                    );
                    Assert.True(
                        (await DaemonClient.GetStatusAsync(directory, token)).AutoAddEnabled
                    );
                    // 同一后台先由图形端开启, 再用独立的命令行进程回读并关闭.
                    async Task<string> CommandAsync(string action)
                    {
                        var start = new ProcessStartInfo(
                            Path.Combine(
                                directory,
                                OperatingSystem.IsWindows() ? "vela.exe" : "vela"
                            )
                        )
                        {
                            WorkingDirectory = directory,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            RedirectStandardOutput = true,
                            StandardOutputEncoding = Encoding.UTF8,
                            ArgumentList = { "--network", "1", "discovery", "auto-add", action },
                        };
                        using var command = Process.Start(start)!;
                        var output = await command.StandardOutput.ReadToEndAsync(token);
                        await command.WaitForExitAsync(token);
                        Assert.Equal(0, command.ExitCode);
                        return output;
                    }
                    Assert.Contains("自动添加推荐设备开", await CommandAsync("status"));
                    Assert.Contains("自动添加推荐设备关", await CommandAsync("off"));
                    var fromCli = await DaemonClient.GetStatusAsync(directory, token);
                    Assert.Equal(initial.Pid, fromCli.Pid);
                    Assert.Equal(initial.StartedAtUtc, fromCli.StartedAtUtc);
                    Assert.False(fromCli.AutoAddEnabled);
                    Assert.True(model.ApplyStatus(fromCli, model.Generation));
                    WithForm(
                        model,
                        (ui, _, _) =>
                        {
                            ui.Click("nav-1");
                            Assert.Contains(
                                "开启自动添加推荐设备",
                                ui.Find("toggle-auto-add").TextContent
                            );
                            Assert.False(ui.Find("toggle-auto-add").IsDisabled);
                        }
                    );
                    Assert.Contains("自动添加推荐设备开", await CommandAsync("on"));
                }
                await using var restarted = await DesktopSession.OpenAsync(directory, token);
                Assert.True(restarted.OwnsProcess);
                var current = await DaemonClient.GetStatusAsync(directory, token);
                Assert.True(current.AutoAddEnabled);
                Assert.True(current.Networks![0].AutoAddEnabled);
                Assert.False(current.Networks[1].AutoAddEnabled);
            }
        );

    /// <summary>新建测试目录, 只复制程序依赖, 不复制任何用户配置.</summary>
    /// <param name="run">使用临时程序目录的操作.</param>
    /// <returns>清理完毕.</returns>
    private static async Task WithTestCliAsync(Func<string, CancellationTokenSource, Task> run)
    {
        var source = Environment.GetEnvironmentVariable("VELA_DESKTOP_TEST_CLI")!;
        var folder = Directory.CreateTempSubdirectory("Vela-network-");
        try
        {
            foreach (
                var file in new[]
                {
                    "vela.exe",
                    "vela",
                    "vela.dll",
                    "vela.deps.json",
                    "vela.runtimeconfig.json",
                    "Vela.Core.dll",
                    "System.Diagnostics.EventLog.dll",
                    "System.ServiceProcess.ServiceController.dll",
                    "runtimes/win/lib/net11.0/System.ServiceProcess.ServiceController.dll",
                    "runtimes/win/lib/net11.0/System.Diagnostics.EventLog.dll",
                    "runtimes/win/lib/net11.0/System.Diagnostics.EventLog.Messages.dll",
                }
            )
            {
                var path = Path.Combine(source, file);
                if (File.Exists(path))
                {
                    var copy = Path.Combine(folder.FullName, file);
                    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                    File.Copy(path, copy);
                }
            }
            var directory = folder.FullName + Path.DirectorySeparatorChar;
            using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            Assert.False((await DaemonClient.GetStatusAsync(directory, lifetime.Token)).Running);
            await run(directory, lifetime);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>通过真实本机后台核验添加、更换、并发及只读密码控件.</summary>
    /// <param name="directory">本次独占的临时目录.</param>
    /// <param name="lifetime">测试等待上限.</param>
    /// <returns>后台已释放.</returns>
    private static async Task ExerciseFormAsync(string directory, CancellationTokenSource lifetime)
    {
        await using var session = await DesktopSession.OpenAsync(directory, lifetime.Token);
        Assert.True(session.OwnsProcess);
        var initial = await DaemonClient.GetStatusAsync(directory, lifetime.Token);
        void VerifyOwner(DaemonStatus status)
        {
            Assert.True(session.OwnsProcess);
            Assert.Equal(directory, status.CliDirectory);
            Assert.Equal("desktop", status.Mode);
            Assert.True(
                DesktopSwitch.Inspect(VelaService.Missing, status, session, directory).CanChange
            );
            Assert.All(status.Networks!, n => Assert.True(n.PathCount == 0 && !n.DiscoveryEnabled));
        }
        VerifyOwner(initial);
        Assert.All(initial.Networks!, n => Assert.False(n.Configured));
        await using var model = new MainViewModel(directory);
        model.ApplyStatus(initial, 0);
        WithForm(
            model,
            (ui, host, platform) =>
            {
                void PumpUntil(Func<bool> ready)
                {
                    while (!ready())
                    {
                        lifetime.Token.ThrowIfCancellationRequested();
                        platform.RunFrame();
                        Thread.Sleep(10);
                    }
                }
                var firstName = "测试组甲";
                var secondName = "测试组乙";
                var extraName = "仓库办公";
                var secret = Guid.NewGuid().ToString("N");
                void Save(string expectedName)
                {
                    VerifyOwner(model.Editor!.Target!);
                    var machine = Assert.IsType<InputElement>(ui.Find("machine-name"));
                    Assert.True(machine.Value == Environment.UserName);
                    ui.Click("machine-name");
                    machine.SelectAll();
                    ((HeadlessWindow)host.Window).SendText("设备 " + expectedName);
                    host.RunFrame();
                    var name = EnterSecret(ui, host, "network-name", expectedName);
                    var password = EnterSecret(ui, host, "network-password", secret);
                    ui.Click("save-network");
                    Assert.True(model.Configuring);
                    Assert.True(ui.Find("save-network").IsDisabled);
                    Assert.True(ui.Find("cancel").IsDisabled);
                    ui.Click("save-network");
                    PumpUntil(() => !model.Configuring);
                    Assert.Null(model.Editor);
                    Assert.Empty(name.Value);
                    Assert.Empty(password.Value);
                    VerifyOwner(model.Status!);
                    Assert.True(model.Status!.NetworkConfigured);
                    Assert.True(model.Details(model.NetworkId) is not null);
                    if (expectedName != extraName)
                        Assert.True(model.MachineName == "设备 " + expectedName);
                }
                ui.Click("network-picker");
                Save(firstName);
                Assert.Contains(firstName, ui.Find("network-picker").TextContent);
                var original = model.Status!.NetworkRevision;
                ui.Click("nav-1");
                Assert.DoesNotContain("--network", ui.Content);
                Assert.Contains(firstName, ui.Content);
                var display = Assert.IsType<InputElement>(ui.Find("stored-password"));
                Assert.True(
                    display.IsPassword
                        && display.ReadOnly
                        && display.IsSensitive
                        && display.Value.Length == 0
                );
                ui.Click("view-password");
                PumpUntil(() => !ui.Find("view-password").IsDisabled);
                Assert.True(display.ReadOnly && display.IsSensitive && !display.IsPassword);
                Assert.True(display.Value == secret);
                Assert.True(ui.Content.IndexOf(secret, StringComparison.Ordinal) < 0);
                ui.Click("view-password");
                Assert.True(display.IsPassword && display.Value.Length == 0);
                ui.Click("view-password");
                PumpUntil(() => !ui.Find("view-password").IsDisabled);
                Assert.True(display.Value == secret);
                ui.Click("nav-0");
                Assert.True(display.Value.Length == 0);
                ui.Click("nav-1");
                model.LocalNode = "draft";
                ui.Click("replace-network");
                Assert.Contains("关闭自动发现", ui.Content);
                Assert.True(ui.Find("save-network").IsDisabled);
                ui.Click("acknowledge-replace");
                Assert.False(ui.Find("save-network").IsDisabled);
                Save(secondName);
                Assert.Contains(secondName, ui.Find("network-picker").TextContent);
                Assert.DoesNotContain(firstName, ui.Content);
                Assert.NotEqual(original, model.Status!.NetworkRevision);
                Assert.True(model.StalePathDraft);
                model.MachineInput = "待保存的本机名";
                ui.Click("network-picker");
                ui.Click("add-network");
                PumpUntil(() => model.Editor!.Target is not null || model.Editor.Stale);
                Assert.Equal(2, model.Editor!.Id);
                Save(extraName);
                ui.Click("network-picker");
                Assert.Contains(secondName, ui.Find("network-1").TextContent);
                Assert.Contains(extraName, ui.Find("network-2").TextContent);
                Assert.DoesNotContain("网络 3", ui.Content);
                Assert.Equal("draft", model.LocalNode);
                Assert.True(model.MachineInput == "待保存的本机名");
                Assert.Equal(1, model.NetworkId);
                Assert.Equal(2, model.Networks!.Count(n => n.Configured));
            }
        );
        var result = await DaemonClient.GetStatusAsync(directory, 2, lifetime.Token);
        VerifyOwner(result);
        Assert.True(result.NetworkConfigured);
        Assert.True(MachineAlias.Read(result) == "设备 仓库办公");
        // 重现另一个窗口已占用目标, 本窗口轮询尚未到达的情况.
        var occupied = await DaemonClient.GetStatusAsync(directory, 1, lifetime.Token);
        VerifyOwner(occupied);
        Assert.True(occupied.NetworkConfigured);
        await using var late = new MainViewModel(directory);
        late.ApplyStatus(initial, 0);
        WithForm(
            late,
            (ui, host, platform) =>
            {
                ui.Click("network-picker");
                VerifyOwner(late.Editor!.Target!);
                EnterSecret(ui, host, "network-name", Guid.NewGuid().ToString("N"));
                EnterSecret(ui, host, "network-password", Guid.NewGuid().ToString("N"));
                ui.Click("save-network");
                while (late.Configuring)
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    platform.RunFrame();
                    Thread.Sleep(10);
                }
                Assert.True(late.Editor!.Stale);
                Assert.True(ui.Find("save-network").IsDisabled);
                ui.Click("cancel");
            }
        );
        var after = await DaemonClient.GetStatusAsync(directory, 1, lifetime.Token);
        VerifyOwner(after);
        Assert.Equal(occupied.NetworkRevision, after.NetworkRevision);
    }

    /// <summary>只在本次新建的后台继续读写合成数据.</summary>
    /// <param name="owner">测试持有的后台进程.</param>
    /// <param name="directory">测试独占目录.</param>
    /// <param name="current">实际状态.</param>
    private static void VerifyTestProcess(
        DesktopSession owner,
        string directory,
        DaemonStatus current
    )
    {
        Assert.True(owner.OwnsProcess);
        Assert.Equal(directory, current.CliDirectory);
        Assert.Equal("desktop", current.Mode);
        Assert.True(current.Pid > 0 && current.StartedAtUtc is not null);
        Assert.True(
            DesktopSwitch.Inspect(VelaService.Missing, current, owner, directory).CanChange
        );
    }

    /// <summary>验证旧网络原位补全、后台重启、其他实例换网和本机记录失效.</summary>
    /// <returns>本次测试数据已清除.</returns>
    [LiveBackendFact]
    public Task CompletesLegacyNetworkWithoutRotatingIdentity() =>
        WithTestCliAsync(
            async (directory, lifetime) =>
            {
                var token = lifetime.Token;
                var name = "离线测试组";
                var password = Guid.NewGuid().ToString("N");
                var config = Path.Combine(directory, "Config");
                var path = Path.Combine(config, "network-1.bin");
                var file = path + ".desktop";
                DaemonStatus legacy;
                await using (var owner = await DesktopSession.OpenAsync(directory, token))
                {
                    var empty = await DaemonClient.GetStatusAsync(directory, token);
                    VerifyTestProcess(owner, directory, empty);
                    Assert.False(empty.NetworkConfigured);
                    legacy = await DaemonClient.SetNetworkAsync(
                        directory,
                        name.AsMemory(),
                        password.AsMemory(),
                        empty.NetworkRevision,
                        token
                    );
                    VerifyTestProcess(owner, directory, legacy);
                    Assert.Empty(legacy.Paths!);
                    // 无任何链路的临时后台, 只验证开关不被重置.
                    legacy = await DaemonClient.SetDiscoveryAsync(
                        directory,
                        true,
                        false,
                        token,
                        1,
                        legacy.NetworkRevision
                    );
                    VerifyTestProcess(owner, directory, legacy);
                    Assert.True(legacy.DiscoveryEnabled);
                    var original = File.ReadAllBytes(path);
                    Assert.False(File.Exists(file));
                    await using var model = new MainViewModel(directory, "离线 用户");
                    model.ApplyStatus(legacy, model.Generation);
                    WithForm(
                        model,
                        (ui, host, platform) =>
                        {
                            void Submit()
                            {
                                VerifyTestProcess(owner, directory, model.Editor!.Target!);
                                ui.Click("save-network");
                                while (model.Configuring)
                                {
                                    token.ThrowIfCancellationRequested();
                                    platform.RunFrame();
                                    Thread.Sleep(10);
                                }
                                host.RunFrame();
                            }
                            ui.Click("nav-1");
                            Assert.Contains("待补全", ui.Content);
                            var machine = Assert.IsType<InputElement>(ui.Find("machine-alias"));
                            Assert.True(machine.Value == "离线 用户");
                            ui.Click("machine-alias");
                            machine.SelectAll();
                            ((HeadlessWindow)host.Window).SendText("办公 设备");
                            host.RunFrame();
                            model.ApplyStatus(legacy, model.Generation);
                            ((HeadlessWindow)host.Window).Resize(new Size(812, 612), 1);
                            host.RunFrame();
                            host.RunFrame();
                            Assert.True(machine.Value == "办公 设备");
                            ui.Click("rename-machine");
                            while (model.Configuring)
                            {
                                token.ThrowIfCancellationRequested();
                                platform.RunFrame();
                                Thread.Sleep(10);
                            }
                            Assert.True(model.MachineName == "办公 设备");
                            Assert.True(MachineAlias.Read(legacy) == "办公 设备");
                            Assert.False(
                                MachineAlias.Save(
                                    legacy,
                                    "",
                                    "过期修改",
                                    MachineAlias.Identity(legacy)
                                )
                            );
                            Assert.True(model.Status!.DiscoveryEnabled);
                            Assert.Equal(legacy.NetworkRevision, model.Status.NetworkRevision);
                            ui.Click("complete-network");
                            Assert.True(
                                ((InputElement)ui.Find("machine-name")).Value == "办公 设备"
                            );
                            Assert.DoesNotContain("确认更换", ui.Content);
                            EnterSecret(ui, host, "network-name", name);
                            var field = EnterSecret(
                                ui,
                                host,
                                "network-password",
                                Guid.NewGuid().ToString("N")
                            );
                            Submit();
                            Assert.Contains("不匹配", ui.Content);
                            Assert.False(File.Exists(file));
                            Assert.True(field.ReplaceRange(0, field.Value.Length, password, false));
                            Submit();
                            Assert.Null(model.Editor);
                            Assert.True(field.Value.Length == 0);
                            Assert.Contains(name, ui.Find("network-picker").TextContent);
                            Assert.Equal(legacy.NetworkRevision, model.Status!.NetworkRevision);
                            Assert.Equal(legacy.DiscoveryEnabled, model.Status.DiscoveryEnabled);
                            Assert.Equal(legacy.Paths, model.Status.Paths);
                            ui.Click("view-password");
                            while (ui.Find("view-password").IsDisabled)
                            {
                                token.ThrowIfCancellationRequested();
                                platform.RunFrame();
                                Thread.Sleep(10);
                            }
                            var shown = Assert.IsType<InputElement>(ui.Find("stored-password"));
                            Assert.True(shown.Value == password);
                            var window = (HeadlessWindow)host.Window;
                            var clipboard = Assert.IsType<HeadlessClipboard>(window.Clipboard);
                            var count = clipboard.WriteCount;
                            ui.Click("stored-password");
                            shown.SelectAll();
                            window.TypeKey(PhysicalKey.KeyC, KeyModifiers.Control);
                            window.TypeKey(PhysicalKey.KeyX, KeyModifiers.Control);
                            host.RunFrame();
                            Assert.Equal(count, clipboard.WriteCount);
                            Assert.True(shown.Value == password);
                            model.ApplyStatus(
                                legacy with
                                {
                                    NetworkRevision = Guid.NewGuid(),
                                },
                                model.Generation
                            );
                            window.Resize(new Size(810, 610), 1);
                            host.RunFrame();
                            host.RunFrame();
                            Assert.True(shown.Value.Length == 0);
                        }
                    );
                    Assert.True(File.ReadAllBytes(path).AsSpan().SequenceEqual(original));
                    foreach (var configFile in Directory.EnumerateFiles(config))
                    {
                        var bytes = File.ReadAllBytes(configFile);
                        foreach (
                            var encoding in new[]
                            {
                                System.Text.Encoding.UTF8,
                                System.Text.Encoding.Unicode,
                            }
                        )
                        {
                            Assert.True(bytes.AsSpan().IndexOf(encoding.GetBytes(password)) < 0);
                            Assert.True(bytes.AsSpan().IndexOf(encoding.GetBytes(name)) < 0);
                        }
                    }
                    Assert.Equal(OperatingSystem.IsWindows(), File.Exists(file));
                }

                Assert.False((await DaemonClient.GetStatusAsync(directory, token)).Running);
                await using var restarted = await DesktopSession.OpenAsync(directory, token);
                var current = await DaemonClient.GetStatusAsync(directory, token);
                VerifyTestProcess(restarted, directory, current);
                Assert.NotEqual(legacy.NetworkRevision, current.NetworkRevision);
                Assert.True(current.DiscoveryEnabled);
                await using var reopened = new MainViewModel(directory);
                reopened.ApplyStatus(current, 0);
                Assert.True(reopened.MachineName == "办公 设备");
                var protectedData = reopened.Details(1);
                if (OperatingSystem.IsWindows())
                {
                    Assert.NotNull(protectedData);
                    Assert.True(
                        protectedData.Name == name && protectedData.Reveal(current) == password
                    );
                    reopened.ApplyStatus(current, 0);
                    Assert.Same(protectedData, reopened.Details(1));
                    var original = File.ReadAllBytes(file);
                    using (
                        var blocked = File.Open(
                            file,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.None
                        )
                    )
                    {
                        reopened.ApplyStatus(current, 0);
                        Assert.Null(reopened.Details(1));
                        Assert.Null(protectedData.Reveal(current));
                        var temporary = NetworkDetails.Save(
                            current,
                            name.ToCharArray(),
                            password.ToCharArray(),
                            token
                        );
                        Assert.NotNull(temporary);
                        Assert.True(temporary.SessionOnly);
                        Assert.True(temporary.Reveal(current) == password);
                    }
                    Assert.True(File.ReadAllBytes(file).AsSpan().SequenceEqual(original));
                    var damaged = (byte[])original.Clone();
                    damaged[10] ^= 1;
                    File.WriteAllBytes(file, damaged);
                    reopened.ApplyStatus(current, 0);
                    Assert.Null(reopened.Details(1));
                    Assert.Null(protectedData.Reveal(current));
                    File.WriteAllBytes(file, [1, 2]);
                    Assert.Null(NetworkDetails.Read(directory, 1, null));
                    File.WriteAllBytes(file, original);
                    reopened.ApplyStatus(current, 0);
                    Assert.True(reopened.Details(1)?.Name == name);
                }
                else
                    Assert.Null(protectedData);

                VerifyTestProcess(restarted, directory, current);
                var changed = await DaemonClient.SetNetworkAsync(
                    directory,
                    "另一个组".AsMemory(),
                    Guid.NewGuid().ToString("N").AsMemory(),
                    current.NetworkRevision,
                    token
                );
                VerifyTestProcess(restarted, directory, changed);
                Assert.Null(protectedData?.Reveal(current));
                reopened.ApplyStatus(changed, 0);
                Assert.Null(reopened.Details(1));
                Assert.True(reopened.MachineName == Environment.UserName);
                Assert.DoesNotContain(name, reopened.NetworkLabel(1));
            }
        );

    /// <summary>长名称仅在选择器截断, 重名仍可区分. 退出其中一个不得影响其他网络.</summary>
    /// <returns>本次测试数据已清除.</returns>
    [LiveBackendFact]
    public Task DistinguishesLongNamesAndForgetsOnlyTheLeftNetwork() =>
        WithTestCliAsync(
            async (directory, lifetime) =>
            {
                var token = lifetime.Token;
                await using var owner = await DesktopSession.OpenAsync(directory, token);
                var prefix = new string('测', 63);
                var details = new NetworkDetails?[5];
                for (int id = 1; id <= 2; id++)
                {
                    var current = await DaemonClient.GetStatusAsync(directory, id, token);
                    VerifyTestProcess(owner, directory, current);
                    var name = prefix + id;
                    var password = Guid.NewGuid().ToString("N");
                    var saved = await DaemonClient.SetNetworkAsync(
                        directory,
                        name.AsMemory(),
                        password.AsMemory(),
                        current.NetworkRevision,
                        token,
                        id
                    );
                    VerifyTestProcess(owner, directory, saved);
                    details[id] = NetworkDetails.Save(
                        saved,
                        name.ToCharArray(),
                        password.ToCharArray(),
                        token
                    );
                    Assert.NotNull(details[id]);
                    Assert.True(
                        MachineAlias.Save(saved, "", $"合成终端{id}", details[id]!.Identity)
                    );
                }
                var first = await DaemonClient.GetStatusAsync(directory, 1, token);
                VerifyTestProcess(owner, directory, first);
                await using var model = new MainViewModel(directory);
                model.ApplyStatus(first, 0, details);
                Assert.True(model.MachineName == "合成终端1");
                Assert.NotEqual(model.NetworkLabel(1), model.NetworkLabel(2));
                WithForm(
                    model,
                    (ui, host, platform) =>
                    {
                        Assert.Contains("合成终端1", ui.Find("machine-caption").TextContent);
                        ui.Click("table");
                        Assert.Contains("合成终端1", ui.Find("machine-caption").TextContent);
                        ui.Click("network-picker");
                        Assert.Contains("…", ui.Find("network-1").TextContent);
                        Assert.NotEqual(
                            ui.Find("network-1").TextContent,
                            ui.Find("network-2").TextContent
                        );
                        ui.Click("network-1");
                        ui.Click("nav-1");
                        var full = Assert.IsType<InputElement>(ui.Find("stored-name"));
                        Assert.True(
                            full.Value == prefix + 1
                                && full.ReadOnly
                                && full.GetBoundingClientRect().Width < 600
                        );
                        ui.Click("stored-name");
                        ((HeadlessWindow)host.Window).TypeKey(PhysicalKey.End, KeyModifiers.None);
                        host.RunFrame();
                        Assert.Equal(full.Value.Length, full.SelectionFocus);
                        ui.Click("leave-network");
                        Assert.Contains(
                            model.NetworkLabel(1),
                            ui.Find("leave-network").TextContent
                        );
                        VerifyTestProcess(owner, directory, model.Status!);
                        ui.Click("leave-network");
                        while (model.Configuring)
                        {
                            token.ThrowIfCancellationRequested();
                            platform.RunFrame();
                            Thread.Sleep(10);
                        }
                    }
                );
                var second = await DaemonClient.GetStatusAsync(directory, 2, token);
                VerifyTestProcess(owner, directory, second);
                Assert.False(second.Networks!.Single(n => n.Id == 1).Configured);
                Assert.True(second.NetworkConfigured);
                Assert.True(MachineAlias.Read(second) == "合成终端2");
                Assert.Null(details[1]!.Reveal(first));
                Assert.False(
                    File.Exists(Path.Combine(directory, "Config", "network-1.bin.desktop"))
                );
                Assert.True(NetworkDetails.Read(directory, 2, details[2])?.Name == prefix + 2);
            }
        );
}
