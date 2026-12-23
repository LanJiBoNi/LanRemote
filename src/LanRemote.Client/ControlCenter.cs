using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using LanRemote.Client.Net;
using LanRemote.Shared;

namespace LanRemote.Client;

/// <summary>
/// 「控制中心」下拉：左列一级项、右列二级项，会话里改画质 / 虚拟屏 / 声音 / 安全都在这一处，
/// 不再让一堆看不懂的下拉散在侧栏里。
/// </summary>
public sealed partial class MainWindow
{
    private sealed class CcItem
    {
        public string Text = string.Empty;
        public string? Hint;
        /// <summary>动态提示：打开菜单/重画时按当前状态求值；优先于固定 <see cref="Hint"/>。</summary>
        public Func<string?>? HintGetter;
        public Func<bool>? Checked;
        public Action? Invoke;
        public bool Enabled = true;
    }

    private sealed class CcGroup
    {
        public string Text = string.Empty;
        public string? Icon = null;
        public List<CcItem> Items = new();
    }

    private static readonly Brush CcBg = new SolidColorBrush(Color.FromRgb(0x12, 0x18, 0x21));
    private static readonly Brush CcHover = new SolidColorBrush(Color.FromRgb(0x1B, 0x24, 0x31));
    private static readonly Brush CcStroke = new SolidColorBrush(Color.FromRgb(0x26, 0x30, 0x3F));
    private static readonly Brush CcText = new SolidColorBrush(Color.FromRgb(0xDC, 0xE4, 0xF0));
    private static readonly Brush CcMuted = new SolidColorBrush(Color.FromRgb(0x7E, 0x8A, 0x9C));
    private static readonly Brush CcAccent = new SolidColorBrush(Color.FromRgb(0x5E, 0x9B, 0xFF));

    private Popup? _ccPopup;
    private StackPanel? _ccRight;
    private Border? _ccRightBox;
    private CcGroup? _ccCurrentGroup;
    private readonly List<Border> _ccRows = new();

    /// <summary>菜单里的常驻状态（还没接进协议的先在本机记住，默认全关）。</summary>
    private bool _ccLockOnExit;

    /// <summary>防止侧栏下拉与隐藏配置源互相触发（A 改 B、B 又改 A 的死循环）。</summary>
    private bool _syncingOutputMode;

    private void BuildControlCenter()
    {
        var groups = new List<CcGroup>
        {
            new()
            {
                Text = "分辨率 / 虚拟屏",
                Items =
                {
                    new CcItem
                    {
                        Text = "跟随当前显示屏",
                        Hint = "按本机屏尺寸建虚拟屏（物理屏无信号）",
                        Checked = () => _outputMode == OutputMode.ClientScreen,
                        Invoke = () => SetOutputMode(0),
                    },
                    new CcItem
                    {
                        Text = "跟随被控端（原始分辨率）",
                        Hint = "退出虚拟屏，恢复被控端物理屏",
                        Checked = () => _outputMode == OutputMode.Native,
                        Invoke = () => SetOutputMode(1),
                    },
                    new CcItem
                    {
                        Text = "其他分辨率",
                        Hint = "选清晰度档位（自动建虚拟屏）",
                        Checked = () => _outputMode == OutputMode.Custom,
                        Invoke = () => SetOutputMode(2),
                    },
                },
            },
            new()
            {
                Text = "画质",
                Items =
                {
                    new CcItem
                    {
                        Text = "自动（推荐）",
                        Hint = "按当前链路延迟自动挑帧率",
                        Checked = () => _autoQualitySwitch.IsChecked == true,
                        Invoke = ToggleAutoQuality,
                    },
                    MakeFpsItem("144 帧", 144),
                    MakeFpsItem("90 帧", 90),
                    MakeFpsItem("120 帧", 120),
                    MakeFpsItem("60 帧", 60),
                    MakeFpsItem("30 帧（省电）", 30),
                },
            },
            new()
            {
                Text = "窗口",
                Items =
                {
                    new CcItem { Text = "全屏", Hint = "F11 / Ctrl+Alt+F", Checked = () => _fullscreen, Invoke = ToggleFullscreen },
                    new CcItem
                    {
                        Text = "面板显示 / 隐藏",
                        Hint = "右侧控制台侧栏",
                        Invoke = ToggleSidebar,
                    },
                    new CcItem
                    {
                        Text = "回到设备列表",
                        Invoke = () => ShowHome(true),
                    },
                },
            },
            new()
            {
                Text = "声音",
                Items =
                {
                    new CcItem
                    {
                        Text = "静音被控端",
                        Hint = "被控端喇叭不出声，麦克风不受影响",
                        Checked = () => _muteSwitch.IsChecked == true,
                        Invoke = () => SetSwitch(_muteSwitch, true, ToggleMute),
                    },
                    new CcItem
                    {
                        Text = "恢复被控端声音",
                        Checked = () => _muteSwitch.IsChecked != true,
                        Invoke = () => SetSwitch(_muteSwitch, false, ToggleMute),
                    },
                },
            },
            new()
            {
                Text = "安全",
                Items =
                {
                    new CcItem
                    {
                        Text = "远控结束后锁定被控端",
                        Hint = "断开时顺手锁屏，别把桌面留给别人",
                        Checked = () => _ccLockOnExit,
                        Invoke = () => { _ccLockOnExit = !_ccLockOnExit; },
                    },
                    new CcItem
                    {
                        Text = "锁定被控端（立刻）",
                        Invoke = () => SendControl(ControlAction.LockSession, "已发出锁屏"),
                    },
                },
            },
            new()
            {
                Text = "外设",
                Items =
                {
                    new CcItem
                    {
                        Text = "相对鼠标",
                        HintGetter = RelativeHint,
                        Checked = () => _relativeSwitch.IsChecked == true,
                        Invoke = () => SetSwitch(_relativeSwitch, _relativeSwitch.IsChecked != true, ApplyRelativeMouse),
                    },
                    new CcItem
                    {
                        Text = "手柄",
                        Hint = "插上 Xbox 手柄自动接管",
                        Enabled = false,
                    },
                },
            },
            new()
            {
                Text = "工具",
                Items =
                {
                    new CcItem
                    {
                        Text = "画面信息面板",
                        Hint = "时长 / 帧率 / 码率 / 延迟",
                        Checked = () => _infoSwitch.IsChecked == true,
                        Invoke = () => SetSwitch(_infoSwitch, _infoSwitch.IsChecked != true, UpdateOverlayVisibility),
                    },
                    new CcItem { Text = "文本直送", Hint = "中文输入打不进去时用", Invoke = FocusTextPanel },
                    new CcItem { Text = "打开配置文件目录", Invoke = OpenConfigFolder },
                },
            },
        };

        var border = new Border
        {
            Background = CcBg,
            BorderBrush = CcStroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(6),
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Width = 200 };
        Grid.SetColumn(left, 0);

        _ccRight = new StackPanel { Width = 262 };
        _ccRightBox = new Border
        {
            Child = _ccRight,
            Margin = new Thickness(6, 0, 0, 0),
            Padding = new Thickness(4),
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromRgb(0x0E, 0x14, 0x1D)),
            BorderBrush = CcStroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Visibility = Visibility.Collapsed,
        };
        Grid.SetColumn(_ccRightBox, 1);

        _ccRows.Clear();
        foreach (var group in groups)
        {
            var row = MakeRow(group.Text, chevron: true, null);
            var captured = group;
            row.MouseEnter += (_, _) =>
            {
                HighlightRow(row);
                ShowGroup(captured);
            };
            left.Children.Add(row);
            _ccRows.Add(row);
        }

        left.Children.Add(new Border
        {
            Height = 1,
            Background = CcStroke,
            Margin = new Thickness(8, 5, 8, 5),
        });

        var fullRow = MakeRow("全屏", chevron: false, () => { CloseControlCenter(); ToggleFullscreen(); });
        fullRow.MouseEnter += (_, _) => { HighlightRow(fullRow); HideGroup(); };
        left.Children.Add(fullRow);
        _ccRows.Add(fullRow);

        var exitRow = MakeRow("退出远控", chevron: false, () =>
        {
            CloseControlCenter();
            if (_session != null) Disconnect("已断开");
        });
        exitRow.MouseEnter += (_, _) => { HighlightRow(exitRow); HideGroup(); };
        left.Children.Add(exitRow);
        _ccRows.Add(exitRow);

        grid.Children.Add(left);
        grid.Children.Add(_ccRightBox);
        border.Child = grid;

        _ccPopup = new Popup
        {
            Child = border,
            Placement = PlacementMode.Bottom,
            PlacementTarget = _controlCenterButton,
            VerticalOffset = 6,
            HorizontalOffset = -180,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
        };

        _controlCenterButton.Click += (_, _) => OpenConsoleControls();
    }

    // ─────────── 侧栏「控制台」里的远控控制：控制中心的全部内容都搬到这里 ───────────

    /// <summary>控制中心的下拉项与隐藏配置源共用同一份选项（Tag 就是 OutputMode 的名字）。</summary>
    private void BuildConsolePanelControls()
    {
        _outputModeBox.Items.Clear();
        foreach (var src in _outputBox.Items.OfType<ComboBoxItem>())
        {
            _outputModeBox.Items.Add(new ComboBoxItem { Content = src.Content, Tag = src.Tag });
        }

        _syncingOutputMode = true;
        _outputModeBox.SelectedIndex = _outputBox.SelectedIndex;
        _syncingOutputMode = false;

        _outputModeBox.SelectionChanged += (_, _) =>
        {
            if (_syncingOutputMode) return;
            int index = _outputModeBox.SelectedIndex;
            if (index < 0 || index >= _outputBox.Items.Count) return;

            // 走原有链路：重算编码尺寸 → 通知被控端重建编码器 → 刷新状态行
            _outputBox.SelectedIndex = index;
        };

        _lockOnExitSwitch.IsChecked = _ccLockOnExit;
        _lockOnExitSwitch.Click += (_, _) =>
        {
            _ccLockOnExit = _lockOnExitSwitch.IsChecked == true;
            ShowToast(_ccLockOnExit ? "断开时锁定被控端：开" : "断开时锁定被控端：关");
        };

        _lockNowButton.Click += (_, _) => SendControl(ControlAction.LockSession, "已发出锁屏");
        _configFolderButton.Click += (_, _) => OpenConfigFolder();
        // 手动「更新被控端」入口已删：更新统一走版本闸门（GateCheck → 点一次确认 → 自动推包/自替换）
    }


    /// <summary>
    /// 新版被控端：只送包 + 发一条 InstallUpdate。
    /// 它自己备份、覆盖同一路径、用原参数重启、连不上就回滚——控制端不碰键盘，
    /// 所以不会再有"防火墙弹窗把注入全吃掉"的问题。
    /// </summary>
    private async Task SelfUpdateRemoteAsync(ClientSession session)
    {
        var fileClient = _fileClient;
        if (fileClient == null)
        {
            ShowToast("文件通道还没准备好");
            return;
        }

        string? local = PickAgentPackage();
        if (local == null) return;

        // 固定名字：被控端只挑"接收目录里最新那个 LanRemote.Agent*.exe"，
        // 重名会被它自动加 (1)，一样能被挑到。所以本地临时文件必须叫这个名字，
        // 否则传上去落地成 agent-xxxx.exe，被控端抢不到。
        string remoteName = "LanRemote.Agent.exe";
        string stage = Path.Combine(Path.GetTempPath(), "lanremote_push");
        Directory.CreateDirectory(stage);
        string temp = Path.Combine(stage, remoteName);
        try
        {
            File.Copy(local, temp, true);
        }
        catch (Exception ex)
        {
            ShowToast($"复制更新包失败：{ex.Message}");
            return;
        }

        long sizeMb = new FileInfo(temp).Length / 1024 / 1024;
        ShowToast($"正在上传被控端（{sizeMb} MB）…这个不用你动手");

        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnProgress(TransferProgress p)
        {
            if (!string.Equals(p.Name, remoteName, StringComparison.OrdinalIgnoreCase)) return;
            if (p.Finished) done.TrySetResult(!p.Failed);
        }

        fileClient.Progress += OnProgress;
        bool ok;
        try
        {
            fileClient.Upload(temp);

            var finished = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromMinutes(5)));
            ok = finished == done.Task && done.Task.Result;
        }
        finally
        {
            fileClient.Progress -= OnProgress;
            try { File.Delete(temp); } catch { /* 忽略 */ }
        }

        if (!ok)
        {
            // 上传没成功就没动过被控端：闸门那边会让人看到原因并点重试
            Log.Warn("自更新：更新包上传失败，被控端没有被改动");
            ShowToast("上传失败，没敢动被控端");
            return;
        }

        session.SendControl(ControlAction.InstallUpdate);
        Log.Info($"自更新：已上传 {sizeMb} MB，已通知被控端原地替换并重启");
        ShowToast("已发出自更新：它正在原地替换自己，断一下会自动连回来");
        await AutoReconnectAfterUpdateAsync(verifyUpdate: true);
    }

    /// <summary>
    /// 被控端换完自己会短暂掉线，这里替用户把连接接回去，并核对它真的换成了新版。
    /// 必须串行：一次只允许一条连接在飞，否则会同时开两条 TCP，
    /// 被控端只认第一条，第二条被拒后画面就永远不来了。
    /// </summary>
    private async Task AutoReconnectAfterUpdateAsync(bool verifyUpdate = false)
    {
        string host = _connectedHost;
        int port = _connectedPort;
        string token = _connectedToken;
        string name = _connectedName;
        string deviceId = _connectedDeviceId;
        int fps = _targetFps;

        long buildBefore = _agentBuildTicksUtc;
        bool everConnected = false;

        for (int i = 0; i < 40; i++)
        {
            await Task.Delay(1000);

            if (_session is { IsConnected: true })
            {
                // 回来的可能是新版，能力位会重新握手，这里只需要给个提示
                if (everConnected && i > 2) ShowToast($"{host} 已回到新版被控端");

                if (verifyUpdate)
                {
                    // 连接刚恢复时握手可能还没完成，多等两拍再核对版本
                    for (int w = 0; w < 4 && _agentBuildTicksUtc == buildBefore; w++) await Task.Delay(500);
                    ReportUpdateResult(buildBefore);
                }

                return;
            }

            if (_connecting) continue;      // 上一次尝试还没结束
            if (i % 2 != 1) continue;       // 每两秒试一次，别把对端打满

            try
            {
                _connecting = false;
                ConnectTo(host, port, token, fps, deviceId, name);
                everConnected = true;
            }
            catch (Exception ex)
            {
                Log.Info($"更新后重连失败，继续等：{ex.Message}");
            }
        }

        Log.Warn("自更新：被控端 40 秒内没有回来");
        ShowToast("被控端没回来：去那台机器看 %TEMP%\\lanremote_update_*.ps1 有没有留下回滚日志");
    }

    /// <summary>把"更新到底成没成"说清楚：成了报新版本，没成就明说还是旧版本。</summary>
    private void ReportUpdateResult(long buildBefore)
    {
        long now = _agentBuildTicksUtc;
        string version = now > 0
            ? DateTime.FromFileTimeUtc(now).ToLocalTime().ToString("MM-dd HH:mm")
            : "未知";

        string? local = LocalAgentPackage();
        long localTicks = BuildStamp.TicksOf(local);

        if (now > 0 && localTicks > 0 && now >= localTicks - TimeSpan.FromMinutes(1).Ticks)
        {
            Log.Info($"自更新成功：被控端现在是 {version} 的版本");
            ShowToast($"被控端已更新到 {version} 的版本");
        }
        else
        {
            string before = buildBefore > 0
                ? DateTime.FromFileTimeUtc(buildBefore).ToLocalTime().ToString("MM-dd HH:mm")
                : "未知";
            Log.Warn($"自更新没有生效：被控端仍是 {version} 的版本（更新前 {before}，手边的包 {localTicks}）");
            ShowToast($"被控端没有换成新版，仍是 {version} 的版本，可以点重试");
        }
    }

    /// <summary>控制端目录里自带的那份被控端包，没有就返回 null（不去弹对话框）。</summary>
    private static string? LocalAgentPackage()
    {
        string beside = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LanRemote.Agent.exe");
        return File.Exists(beside) ? beside : null;
    }

    // 原来的"全自动更新"（手边包更新就不问自取地推过去）已经删掉：
    // 换程序必然要断线重启，这种事必须有人点头。现在统一走 VersionGate——
    // 版本不一致 → 拦一次 → 人点"立即更新" → 之后的上传/替换/重启/回连/核对全自动。

    private string? PickAgentPackage()
    {
        // 自动更新只认控制端旁边那份包，绝不能弹文件对话框——用户没点任何按钮
        string? auto = LocalAgentPackage();
        if (auto != null) return auto;

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择被控端程序（LanRemote.Agent.exe）",
            Filter = "被控端程序|*.exe",
            InitialDirectory = AppDomain.CurrentDomain.BaseDirectory,
            CheckFileExists = true,
        };

        return dlg.ShowDialog(this) == true ? dlg.FileName : null;
    }

    /// <summary>
    /// 在被控端执行一条命令：Win+R 叫出运行框 → 剪贴板粘贴 → 回车。
    /// 用剪贴板而不是逐键注入，是为了中文路径、引号、百分号都能原样过去。
    /// </summary>
    private async void RunOnRemote(string command, string label)
    {
        var session = _session;
        if (session is not { IsConnected: true })
        {
            ShowToast("还没连上被控端");
            return;
        }

        _lastClipboard = command;                       // 别让剪贴板轮询把命令又推一遍
        session.SendClipboard(command);
        try { Clipboard.SetText(command); } catch { /* 剪贴板被占用就算了 */ }

        await Task.Delay(240);                          // 等被控端把文本写进剪贴板

        SendScan(0x5B, true, true);                     // Win ↓
        SendScan(0x13, false, true);                    // R ↓
        SendScan(0x13, false, false);                   // R ↑
        SendScan(0x5B, true, false);                    // Win ↑
        await Task.Delay(700);                          // 运行框起来

        SendScan(0x1D, false, true);                    // Ctrl ↓
        SendScan(0x2F, false, true);                    // V ↓
        SendScan(0x2F, false, false);                   // V ↑
        SendScan(0x1D, false, false);                   // Ctrl ↑
        await Task.Delay(260);

        SendScan(0x1C, false, true);                    // Enter ↓
        SendScan(0x1C, false, false);                   // Enter ↑

        ShowToast(label);
    }

    /// <summary>顶栏「控制中心」按钮：展开侧栏并翻到远控控制卡片，不再弹浮层。</summary>
    private void OpenConsoleControls()
    {
        ShowHome(false);
        _sidebarVisible = true;
        _sidebar.Visibility = Visibility.Visible;
        SelectTab(false);
        _remoteControlCard.BringIntoView();
        RefreshControlCenterChecks();
    }

    private void OpenControlCenterWithVirtualScreen()
    {
        if (_ccPopup == null) return;
        RefreshControlCenterChecks();
        _ccPopup.IsOpen = true;
        if (_ccRight == null) return;
        var first = _ccRows.Count > 0 ? _ccRows[0] : null;
        if (first != null) HighlightRow(first);
        ShowGroup(new CcGroup
        {
            Text = "分辨率 / 虚拟屏",
            Items =
            {
                new CcItem { Text = "跟随当前显示屏", Hint = "按本机屏尺寸建虚拟屏", Checked = () => _outputMode == OutputMode.ClientScreen, Invoke = () => SetOutputMode(0) },
                new CcItem { Text = "跟随被控端（原始分辨率）", Hint = "退出虚拟屏，恢复物理屏", Checked = () => _outputMode == OutputMode.Native, Invoke = () => SetOutputMode(1) },
                new CcItem { Text = "其他分辨率（在侧栏挑）", Hint = "自动建虚拟屏", Checked = () => _outputMode == OutputMode.Custom, Invoke = () => SetOutputMode(2) },
            },
        });
    }

    private void CloseControlCenter()
    {
        if (_ccPopup != null) _ccPopup.IsOpen = false;
    }

    private void HideGroup()
    {
        if (_ccRightBox != null) _ccRightBox.Visibility = Visibility.Collapsed;
    }

    private void HighlightRow(Border row)
    {
        foreach (var r in _ccRows) r.Background = Brushes.Transparent;
        row.Background = CcHover;
    }

    private void ShowGroup(CcGroup group)
    {
        if (_ccRight == null || _ccRightBox == null) return;

        _ccCurrentGroup = group;
        _ccRight.Children.Clear();
        foreach (var item in group.Items)
        {
            _ccRight.Children.Add(MakeSubRow(item));
        }

        _ccRightBox.Visibility = Visibility.Visible;
    }

    private Border MakeRow(string text, bool chevron, Action? click)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dot = new Border
        {
            Width = 3,
            Height = 12,
            CornerRadius = new CornerRadius(2),
            Background = CcAccent,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.9,
        };
        Grid.SetColumn(dot, 0);

        var label = new TextBlock
        {
            Text = text,
            Foreground = CcText,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(label, 1);
        label.Margin = new Thickness(10, 0, 0, 0);

        grid.Children.Add(dot);
        grid.Children.Add(label);

        if (chevron)
        {
            var arrow = new TextBlock
            {
                Text = "›",
                Foreground = CcMuted,
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 4, 0),
            };
            Grid.SetColumn(arrow, 2);
            grid.Children.Add(arrow);
        }

        var row = new Border
        {
            Child = grid,
            Height = 34,
            CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent,
            Cursor = System.Windows.Input.Cursors.Hand,
        };

        if (click != null)
        {
            row.MouseLeftButtonUp += (_, _) => click();
        }

        return row;
    }

    private Border MakeSubRow(CcItem item)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        bool isChecked = item.Checked?.Invoke() ?? false;

        var check = new TextBlock
        {
            Text = isChecked ? "✓" : string.Empty,
            Foreground = CcAccent,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        Grid.SetColumn(check, 0);

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new TextBlock
        {
            Text = item.Text,
            Foreground = item.Enabled ? CcText : CcMuted,
            FontSize = 13,
        });

        var hint = item.HintGetter != null ? item.HintGetter() : item.Hint;
        if (!string.IsNullOrEmpty(hint))
        {
            stack.Children.Add(new TextBlock
            {
                Text = hint,
                Foreground = CcMuted,
                FontSize = 10.5,
                Margin = new Thickness(0, 2, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        Grid.SetColumn(stack, 1);
        grid.Children.Add(check);
        grid.Children.Add(stack);

        var row = new Border
        {
            Child = grid,
            MinHeight = 32,
            Padding = new Thickness(4, 6, 10, 6),
            CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent,
            Cursor = item.Enabled ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow,
        };

        if (item.Enabled && item.Invoke != null)
        {
            row.MouseEnter += (_, _) => row.Background = CcHover;
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += (_, _) =>
            {
                item.Invoke();

                // 点完原样重画一遍，勾选状态立刻跟真实值对齐（菜单不关，方便连着调）
                if (_ccCurrentGroup != null) ShowGroup(_ccCurrentGroup);
            };
        }

        return row;
    }

    /// <summary>每次打开都对一遍勾选状态：菜单里的值必须跟真实状态一致。</summary>
    private void RefreshControlCenterChecks()
    {
        if (_ccCurrentGroup != null) ShowGroup(_ccCurrentGroup);
    }

    private void SetOutputMode(int index)
    {
        if (index < 0 || index >= _outputBox.Items.Count) return;
        _outputBox.SelectedIndex = index;
        ShowToast($"输出画面：{((ComboBoxItem)_outputBox.Items[index]).Content}");
    }

    /// <summary>帧率菜单项：先按当前已知的被控屏刷新率决定能不能点，拉到手再刷一遍（RefreshCcFpsItems）。</summary>
    private readonly List<(CcItem Item, string Label, int Fps)> _ccFpsItems = new();

    private CcItem MakeFpsItem(string label, int fps)
    {
        var item = new CcItem
        {
            Text = label,
            Checked = () => _autoQualitySwitch.IsChecked != true && _targetFps == fps,
            Invoke = () => SetFps(fps),
        };
        _ccFpsItems.Add((item, label, fps));
        ApplyFpsItemCap(item, label, fps);
        return item;
    }

    private void ApplyFpsItemCap(CcItem item, string label, int fps)
    {
        int cap = _remoteHz;
        bool over = cap > 0 && fps > cap;
        // 2026-12-18 口径：面板 Hz 做不到的帧率不再禁用，而是"点它 = 按同分辨率开虚拟屏跑这个帧率"。
        // 禁用只能让用户明白"做不到"，他真正要的是"做到"，被控端本来就有这块虚拟屏。
        item.Enabled = true;
        item.Text = over ? $"{label}（开虚拟屏 {fps}Hz）" : label;
        item.Hint = over
            ? $"被控端面板只有 {cap}Hz：选它会把虚拟屏按 {fps}Hz 建起来（同分辨率），物理屏断开、画面改由虚拟屏输出"
            : null;
    }

    private void RefreshCcFpsItems()
    {
        foreach (var (item, label, fps) in _ccFpsItems) ApplyFpsItemCap(item, label, fps);
    }

    private void SetFps(int fps)
    {
        for (int i = 0; i < _fpsBox.Items.Count; i++)
        {
            // 下拉项文字会被 RefreshFpsLabels 改写成 "60 fps（...）"；按 Tag 里的数值匹配，不能按 Content 字符串。
            // 超过面板 Hz 的档位也照常选中：由 OnFpsChanged 走"开虚拟屏"那条路（不再在这里拦下来）。
            if (_fpsBox.Items[i] is ComboBoxItem item && item.Tag is int v && v == fps)
            {
                _fpsBox.SelectedIndex = i;
                ShowToast(_remoteHz > 0 && fps > _remoteHz
                    ? $"帧率：{fps} fps（面板 {_remoteHz}Hz 不够 → 开虚拟屏）"
                    : $"帧率：{fps}");
                return;
            }
        }
    }

    private void ToggleAutoQuality()
    {
        _autoQualitySwitch.IsChecked = _autoQualitySwitch.IsChecked != true;
        ShowToast(_autoQualitySwitch.IsChecked == true ? "自适应画质：开" : "自适应画质：关");
    }

    private static void SetSwitch(ToggleButton toggle, bool value, Action apply)
    {
        if (toggle.IsChecked == value) return;
        toggle.IsChecked = value;
        apply();
    }

    private void FocusTextPanel()
    {
        CloseControlCenter();
        ShowHome(false);
        _sidebar.Visibility = Visibility.Visible;
        Find<TextBox>("TextSendBox")?.Focus();
    }

    private void OpenConfigFolder()
    {
        CloseControlCenter();
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{DeviceStore.FilePath}\"")
            {
                UseShellExecute = true,
            });
        }
        catch
        {
            ShowToast("打不开配置目录");
        }
    }
}
