using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using LanRemote.Client.Audio;
using LanRemote.Client.Diag;
using LanRemote.Shared.Diag;
using LanRemote.Client.Net;
using LanRemote.Client.Ui;
using LanRemote.Shared;
using LanRemote.Shared.Net;
using LanRemote.Shared.Video;
using RButton = LanRemote.Shared.MouseButton;
using RAction = LanRemote.Shared.MouseAction;
using WpfMouseButton = System.Windows.Input.MouseButton;

namespace LanRemote.Client;

public sealed partial class MainWindow
{
    // ─────────────────────────── 设备页（在线电脑 / 上次连接 / 连接串） ───────────────────────────

    private void InitDevicePage()
    {
        _autoConnectSwitch.IsChecked = _settings.AutoConnectLast;
        _autoConnectSwitch.Click += (_, _) => SaveAutoConnectPreference();

        var autoRow = Find<Grid>("AutoConnectRow");
        autoRow.MouseLeftButtonUp += (_, e) =>
        {
            if (_autoConnectSwitch.IsMouseOver) return;
            _autoConnectSwitch.IsChecked = _autoConnectSwitch.IsChecked != true;
            SaveAutoConnectPreference();
            e.Handled = true;
        };

        _quickConnectButton.Click += (_, _) => ConnectFromQuickCode();
        _quickCodeBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            ConnectFromQuickCode();
            e.Handled = true;
        };

        _reconnectButton.Click += (_, _) => ConnectRecent(_settings.Recent.FirstOrDefault());
        _copyCodeButton.Click += (_, _) =>
        {
            var last = _settings.Recent.FirstOrDefault();
            if (last == null) return;

            try
            {
                Clipboard.SetText(Discovery.BuildShareCode(last.Host, last.Port, last.Token));
                ShowToast("连接串已复制，发给对方粘贴就能连");
            }
            catch (Exception ex)
            {
                ShowToast($"复制失败：{ex.Message}");
            }
        };

        _deviceList.MouseDoubleClick += (_, _) => ConnectDevice(_deviceList.SelectedItem as DeviceRow);
        _recentList.MouseDoubleClick += (_, _) => ConnectRecent(_recentList.SelectedItem as RecentDevice);

        _devicesButton.Click += (_, _) =>
        {
            // 连着的时候这个按钮是"返回画面"，断开状态就是回设备页
            if (_homeVisible && _session != null) ShowHome(false);
            else ShowHome(true);
        };

        StartDiscovery();
        RefreshRecentUi();
        RefreshDeviceList();
        ShowHome(true);

        Loaded += (_, _) => Dispatcher.BeginInvoke(new Action(TryAutoConnectLast), DispatcherPriority.Background);
    }

    private void SaveAutoConnectPreference()
    {
        _settings.AutoConnectLast = _autoConnectSwitch.IsChecked == true;
        DeviceStore.Save(_settings);
    }

    private void StartDiscovery()
    {
        try
        {
            _discovery = new DiscoveryListener();
            _discovery.Changed += () => Dispatcher.BeginInvoke(new Action(RefreshDeviceList));
            _discoverText.Text = "正在搜索局域网…";
        }
        catch (Exception ex)
        {
            _discoverText.Text = "自动发现不可用";
            ShowToast($"局域网发现启动失败：{ex.Message}");
        }
    }

    private void RefreshDeviceList()
    {
        var entries = _discovery?.Snapshot() ?? new List<DiscoveryListener.Entry>();
        var rows = new List<DeviceRow>(entries.Count);

        foreach (var entry in entries)
        {
            var beacon = entry.Beacon;
            var known = DeviceStore.Find(_settings, beacon.DeviceId)
                        ?? DeviceStore.Find(_settings, beacon.Address, beacon.Port);

            string size = beacon.ScreenWidth > 0 ? $" · {beacon.ScreenWidth}×{beacon.ScreenHeight}" : string.Empty;
            string name = string.IsNullOrWhiteSpace(beacon.Name) ? "另一台电脑" : beacon.Name;

            rows.Add(new DeviceRow
            {
                Name = entry.IsLocal ? $"{name}（本机）" : name,
                // 列表里不显示 IP:端口，只讲清"同网段 · 什么状态"
                Detail = $"局域网{size}",
                Tags = known != null ? (string.IsNullOrEmpty(known.Token) ? "需要连接码" : "已配对") : "双击连接",
                Address = beacon.Address,
                Port = beacon.Port,
                DeviceId = beacon.DeviceId,
                Token = known?.Token ?? string.Empty,
                IsLocal = entry.IsLocal,
            });
        }

        _deviceList.ItemsSource = rows;
        _deviceEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _heroOnlineText.Text = $"{rows.Count} 台";

        _discoverText.Text = rows.Count == 0
            ? "正在搜索局域网…（被控端启动后会自动出现）"
            : $"{rows.Count} 台在线 · 每 1 秒自动刷新";
    }

    private void RefreshRecentUi()
    {
        var last = _settings.Recent.FirstOrDefault();

        _recentList.ItemsSource = null;
        _recentList.ItemsSource = _settings.Recent.ToList();
        _heroPairedText.Text = $"{_settings.Recent.Count(r => !string.IsNullOrEmpty(r.Token))} 台";
        RefreshTargetPill();

        if (last == null)
        {
            _lastDeviceName.Text = "还没连过电脑";
            _lastDeviceInfo.Text = "连一次之后这里会出现「一键连接」";
            _reconnectButton.IsEnabled = false;
            _copyCodeButton.IsEnabled = false;
            return;
        }

        _lastDeviceName.Text = last.Title;
        _lastDeviceInfo.Text = $"{last.Detail} · {last.TimeText}";
        _reconnectButton.IsEnabled = true;
        _copyCodeButton.IsEnabled = true;
    }

    private void ShowHome(bool show)
    {
        _homeVisible = show;
        _homePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _devicesButton.Content = show && _session != null ? "返回画面" : "设备";
        UpdateOverlayVisibility();

        if (!show) return;

        RefreshDeviceList();
        _deviceList.Focus();
    }

    private void TryAutoConnectLast()
    {
        if (SuppressAutoConnect) return;
        if (!_settings.AutoConnectLast) return;
        if (_session != null) return;

        // 命令行已经指定了目标（Prefill 会自己连），别抢方向盘
        if (!string.IsNullOrWhiteSpace(_tokenBox.Text)) return;

        var last = _settings.Recent.FirstOrDefault();
        if (last == null || string.IsNullOrEmpty(last.Token)) return;

        ConnectTo(last.Host, last.Port, last.Token, CurrentFpsSelection(),
            string.IsNullOrEmpty(last.DeviceId) ? null : last.DeviceId, last.Name);
    }

    private void ConnectRecent(RecentDevice? device)
    {
        if (device == null)
        {
            ShowToast("先选一台电脑");
            return;
        }

        ConnectTo(device.Host, device.Port, device.Token, CurrentFpsSelection(),
            string.IsNullOrEmpty(device.DeviceId) ? null : device.DeviceId, device.Name);
    }

    private void ConnectDevice(DeviceRow? row)
    {
        if (row == null) return;

        string token = row.Token;
        if (string.IsNullOrEmpty(token))
        {
            token = DeviceStore.Find(_settings, row.Address, row.Port)?.Token ?? string.Empty;
        }

        if (string.IsNullOrEmpty(token))
        {
            // 第一次连这台：把地址填好、焦点给连接码，别让用户自己拼
            _hostBox.Text = row.Address;
            _portBox.Text = row.Port.ToString();
            _tokenBox.Text = string.Empty;
            ShowHome(false);
            _tokenBox.Focus();
            ShowToast($"第一次连「{row.Name}」，填一下它的连接码");
            return;
        }

        ConnectTo(row.Address, row.Port, token, CurrentFpsSelection(), row.DeviceId.ToString(), row.Name);
    }

    private void ConnectFromQuickCode()
    {
        string text = _quickCodeBox.Text.Trim();
        if (text.Length == 0)
        {
            ShowToast("粘贴连接串，或者只粘连接码");
            return;
        }

        var last = _settings.Recent.FirstOrDefault();
        string fallbackHost = last?.Host ?? _hostBox.Text.Trim();
        int fallbackPort = last?.Port ?? (int.TryParse(_portBox.Text.Trim(), out int p) ? p : 8765);

        var (host, port, token) = Discovery.ParseShareCode(text, fallbackHost, fallbackPort);

        if (token.Length == 0)
        {
            token = DeviceStore.Find(_settings, host, port)?.Token ?? string.Empty;
        }

        if (token.Length == 0)
        {
            _hostBox.Text = host;
            _portBox.Text = port.ToString();
            ShowHome(false);
            _tokenBox.Focus();
            ShowToast("这段里没有连接码，请补一下");
            return;
        }

        ConnectTo(host, port, token, CurrentFpsSelection(), null, host);
    }
}
