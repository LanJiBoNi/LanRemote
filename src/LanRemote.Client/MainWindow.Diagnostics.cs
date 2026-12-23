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
    // ─────────────────────────── 自动重连 / 会话诊断 ───────────────────────────

    /// <summary>重连中：画面中央浮层 + 状态栏显示进度；保留最后一帧，不切断线界面。</summary>
    private void OnReconnecting(int attempt, int max)
    {
        string progress = ReconnectPolicy.ProgressText(attempt, max);
        if (_reconnectOverlay != null)
        {
            _reconnectText!.Text = progress;
            _reconnectOverlay.Visibility = Visibility.Visible;
        }
        SetStatus(progress, "#F0B429");
        ClientDiag.Cut($"界面：重连中 {attempt}/{max}");
    }

    /// <summary>
    /// 成套清积压：丢会话队列排队包 + 催一个 IDR + 管线重对齐 + 清待绘 pts 与待绘帧。
    /// 重连恢复、回前台恢复、改分辨率失败回退共用；不重开解码器子进程（不调 RestartDecoder）。
    /// </summary>
    /// <param name="reason">触发原因，进诊断记录；不打乱既有日志正则。</param>
    private void ResetVideoBacklog(string reason)
    {
        var session = _session;
        if (session != null)
        {
            session.FlushVideoQueue();
            session.RequestKeyframe();
        }
        _pipeline?.ForceResync();
        _pipeline?.ClearPendingPts();

        // 待绘帧必须连同 ArrayPool 缓冲一起还回去（每帧 11MB 级别），
        // 而且要在 _frameLock 里清：收包线程可能正在往这个队列里塞。
        lock (_frameLock)
        {
            while (_pendingFrames.Count > 0)
            {
                ArrayPool<byte>.Shared.Return(_pendingFrames.Dequeue().Buffer);
            }
        }

        _lastBacklogFlushTicks = Environment.TickCount64;
        _e2eStat = default;
        ClientDiag.Cut($"界面：清积压（{reason}）");
    }

    /// <summary>重连成功：重建解码管线、请求关键帧、清保帧与丢帧计数，再提示用户。</summary>
    private void OnReconnected()
    {
        if (_reconnectOverlay != null)
            _reconnectOverlay.Visibility = Visibility.Collapsed;

        ResetVideoBacklog("重连恢复");

        // 重连=新链路：种子建屏指令与握手拓扑快照复位，重放最近一份 Ack 按首次握手采纳。
        _seedDisplaySent = false;
        _handshakeKey = null;

        // 清掉保帧与丢帧计数：重连后的帧率/丢包重新统计，不把旧账算到新链路上
        Interlocked.Exchange(ref _paintDropped, 0);
        _inputDropped = 0;
        _inputEchoSeq = 0;
        _statsBaseTicks = Environment.TickCount64;
        _statsBaseFrames = Interlocked.Read(ref _framesReceived);
        _statsBasePresented = Interlocked.Read(ref _framesPresented);
        _statsBaseTicksCount = Interlocked.Read(ref _renderTicks);
        _statsBasePackets = Interlocked.Read(ref _videoPackets);

        // 兜底重放：新一次 HandshakeCompleted 若被代次/时序丢弃，按最近一份 HelloAck 同口径回填
        // （能力位/显示器清单/缩放/尺寸/最近连接/闸门），不依赖新一次握手回调。
        // ApplyHandshake 内部保留 _pipeline == null 的早返回语义，这里空转也是安全的。
        var lastAck = _session?.LastAck;
        if (lastAck != null)
        {
            ClientDiag.Cut("界面：重连兜底，按最近 HelloAck 回填会话信息");
            ApplyHandshake(lastAck);
        }

        ShowToast("已重连");
        SetStatus($"已连接 {_connectedName}", "#3ED598");
        ClientDiag.Cut("界面：重连成功，已重建解码管线与关键帧");
    }

    /// <summary>诊断收尾：把断线原因写进会话结论，关掉采样节拍与会话日志。</summary>
    private void FinishSessionDiag(string reason)
    {
        ClientDiag.Cut($"界面：断线：{reason}");
        ClientDiag.Finish(_fpsShow, reason);
        StopDiagSampling();
    }

    private void StartDiagSampling()
    {
        if (_diagSampleTimer != null) return;
        _diagSampleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _diagSampleTimer.Tick += (_, _) => SampleDiag();
        _diagSampleTimer.Start();
    }

    private void StopDiagSampling()
    {
        _diagSampleTimer?.Stop();
        _diagSampleTimer = null;
    }

    private void SampleDiag()
    {
        var session = _session;
        if (session is not { IsConnected: true }) return;
        int inFlight = session.BufferedVideoFrames;
        long late = _pipeline?.TakeDroppedLate() ?? 0;
        long dupPts = _pipeline?.TakeDroppedDupPts() ?? 0;
        int kbps = session.SampleBitrateKbps();

        var p = _pipeline;
        // 编码流尺寸（协商）与渲染面尺寸分开记；解码在途 + 管线排队两段水位都落盘，便于分清网络积压还是本机解码慢。
        string sizes = p == null
            ? $"渲染={_videoWidth}×{_videoHeight}"
            : $"编码={p.StreamWidth}×{p.StreamHeight} 渲染={p.RenderWidth}×{p.RenderHeight}";
        long decInFlight = p?.DecoderInFlight ?? 0;
        int pipeQueued = p?.PipelineQueued ?? 0;
        int pending;
        lock (_frameLock) { pending = _pendingFrames.Count; }
        long kfReq = p?.KeyframeRequested ?? 0;
        long kfRcv = p?.KeyframeReceived ?? 0;
        bool resync = p?.Resyncing ?? false;

        // 延迟三态与状态栏同一口径（LatencyDisplay 纯策略）：Live/Stale/Unknown。
        long frameAge = Environment.TickCount64 - Interlocked.Read(ref _frameArriveTicks);
        var lat = LatencyDisplay.Decide(_videoLatencyMs, (int)Math.Clamp(frameAge, 0, int.MaxValue), _clockAligned);
        string latText = lat.State == LatencyState.Unknown
            ? "延迟=—"
            : $"延迟={lat.Value}ms({lat.State})";

        ClientDiag.Sample($"[显示] 解码 fps={_fpsRecv:F1} 上屏 fps={_fpsShow:F1} {sizes} 在途={inFlight} 解码在途={decInFlight} 管线排队={pipeQueued} 待绘={pending} 迟到丢={late} 渲染覆盖={Interlocked.Read(ref _paintDropped)} 重复pts={dupPts} 码率={kbps}kbps {latText} RTT={session.LatencyMs}ms 关键帧=请求{kfReq}/收到{kfRcv}{(resync ? " 等IDR" : "")} {p?.TakeBurstDiag()}");
    }

    /// <summary>导出诊断包：会话日志 + 主日志尾部 2000 行 + summary.txt，打成 diag\export-<时间戳>.zip。</summary>
    private void ExportDiagnostics()
    {
        try
        {
            string baseDir = AppContext.BaseDirectory;
            string diagDir = Path.Combine(baseDir, "diag");
            Directory.CreateDirectory(diagDir);
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string zipPath = Path.Combine(diagDir, $"export-{stamp}.zip");

            var summary = new StringBuilder();
            summary.AppendLine($"版本：{VersionStamp.Display}（{VersionStamp.Version}）");
            summary.AppendLine($"程序 SHA256：{CurrentExeSha256()}");
            summary.AppendLine($"导出时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            summary.AppendLine($"原生尺寸：{_nativeWidth}×{_nativeHeight}");
            var (encW, encH) = ActualEncodeSize();
            summary.AppendLine($"编码尺寸：{encW}×{encH}（协商值，无 SPS 实测回传）");
            summary.AppendLine($"渲染面：{_videoWidth}×{_videoHeight}");
            summary.AppendLine($"最近解码 fps：{_fpsRecv:F1}  显示 fps：{_fpsShow:F1}");
            summary.AppendLine($"撕裂/重建次数：{ClientDiag.TearCount}");
            summary.AppendLine($"会话日志：{ClientDiag.Path ?? "无"}");

            using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            // 正在写的这份会话日志被本进程以 FileShare.ReadWrite 持有：不能直接用 CreateEntryFromFile
            // （它以 FileShare.Read 打开会冲突，整个导出直接 IOException）。先共享读到临时文件再入包。
            foreach (var f in Directory.GetFiles(diagDir, "*-session.log"))
            {
                string tmp = Path.Combine(Path.GetTempPath(), $"lr-diag-{Guid.NewGuid():N}.log");
                if (SessionDiag.CopyFileShared(f, tmp) != null)
                {
                    zip.CreateEntryFromFile(tmp, Path.GetFileName(f));
                    try { File.Delete(tmp); } catch { /* 临时件删不掉无所谓 */ }
                }
                else
                {
                    ClientDiag.Note($"[诊断] FAIL：{Path.GetFileName(f)} 读不出来，未入包");
                }
            }

            string mainLog = Path.Combine(baseDir, "LanRemote.log");
            if (File.Exists(mainLog))
            {
                var tail = ReadTailLines(mainLog, 2000);
                var entry = zip.CreateEntry("LanRemote-tail.log");
                using (var sw = new StreamWriter(entry.Open()))
                    sw.Write(string.Join(Environment.NewLine, tail));
            }

            var se = zip.CreateEntry("summary.txt");
            using (var sw = new StreamWriter(se.Open()))
                sw.Write(summary.ToString());

            ShowToast($"诊断包已导出：{zipPath}");
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{zipPath}\"") { UseShellExecute = true });
            }
            catch { /* 目录打不开不影响包已导出 */ }
        }
        catch (Exception ex)
        {
            ShowToast($"诊断包导出失败：{ex.Message}");
            Log.Warn($"诊断包导出失败：{ex.Message}");
        }
    }

    private static List<string> ReadTailLines(string path, int maxLines)
    {
        var lines = new List<string>();
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                lines.Add(line);
                if (lines.Count > maxLines) lines.RemoveAt(0);
            }
        }
        catch { /* 读不到就只打包已有的 */ }
        return lines;
    }

    private static string CurrentExeSha256()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return "N/A";
            using var fs = File.OpenRead(exe);
            var hash = System.Security.Cryptography.SHA256.HashData(fs);
            return Convert.ToHexString(hash);
        }
        catch { return "N/A"; }
    }

    private void ApplyCapabilities()
    {
        _muteSwitch.IsEnabled = _agentSupportsMute;
        Find<Button>("QuitAgentButton").IsEnabled = _agentSupportsQuit;
        _muteSwitch.ToolTip = _agentSupportsMute ? null : "被控端已禁用音频控制";

        // 息屏开关只在被控端支持 MonitorPower 时可用；老被控端不支持时置灰并注明原因。
        _displayOffSwitch.IsEnabled = _agentSupportsSleep;
        _displayOffSwitch.ToolTip = _agentSupportsSleep ? null : "被控端不支持息屏";

        // 只有被控端把系统光标从画面里拿掉了，才轮得到我们自绘；
        // 老被控端还在画面里画光标，我们再画一个就是双光标。
        // 绝对模式下本地指针就是最准的那个指示器，也不再叠一层自绘。
        // 显隐口径统一走 RefreshCursorOverlay（含相对模式/锁定态/会话判定）。
        RefreshCursorOverlay();
    }

    private void StartGamepad()
    {
        if (_gamepad != null) return;

        var session = _session;
        if (session == null) return;

        var poller = new GamepadPoller(state =>
        {
            session.SendGamepad(state);
            return true;
        });
        poller.StateChanged += (connected, message) =>
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _gamepadText.Text = connected ? "手柄：已连接，按 A/摇杆直接操作远端" : "手柄：未检测到";
            }));
        poller.Start();
        _gamepad = poller;
        _gamepadText.Text = "手柄：检测中…";

        // 没人插手柄时也要给个明确结论，别一直挂着“检测中”
        var probe = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.6) };
        probe.Tick += (_, _) =>
        {
            probe.Stop();
            if (_gamepad == null) return;
            if (!_gamepad.IsConnected) _gamepadText.Text = "手柄：未检测到（插上后自动生效）";
        };
        probe.Start();
    }

    /// <summary>
    /// 断开 / 退出软件前，把被控端屏幕恢复回物理屏。
    /// 开着"关闭屏幕"时物理屏此刻是真没信号的（桌面在超级屏上），
    /// 如果就这么把 socket 拆了走人，用户回到机器前就是一块黑屏——所以先明确发一条点亮，
    /// 给链路一点时间，再把开关状态同步回来。被控端那边在 Teardown 里也有一道同样的兜底。
    /// </summary>
    private void RestoreRemoteScreenBeforeExit()
    {
        if (_displayOffSwitch.IsChecked != true && _outputMode != OutputMode.Custom) return;
        if (_session is not { IsConnected: true } session) return;

        try
        {
            session.SendControl(ControlAction.MonitorOn);
            Thread.Sleep(500);
        }
        catch
        {
            // 链路已经断了也没关系，被控端收尾时会自己退出超级屏
        }

        _syncingDisplayOff = true;
        _displayOffSwitch.IsChecked = false;
        _syncingDisplayOff = false;
    }

    private void Disconnect(string message)
    {
        _stallStage = 0;
        _connecting = false;
        // 代次作废：还在管道里的旧帧、旧回调从这一刻起一律不许再碰画面和状态
        _sessionGeneration++;
        // 断线才走断线 UI：诊断收尾写结论、停采样；重连期间不会走到这里
        FinishSessionDiag(message);
        _reconnectOverlay?.SetCurrentValue(VisibilityProperty, Visibility.Collapsed);
        GateOnDisconnected();   // 闸门跟着会话走，断开就收掉，别把"正在更新"留在屏幕上
        RestoreRemoteScreenBeforeExit();
        // 「安全 → 结束后锁定被控端」：先把锁屏发出去并给链路一点时间，再拆会话
        if (_ccLockOnExit && _session is { IsConnected: true })
        {
            try
            {
                _session.SendControl(ControlAction.LockSession);
                Thread.Sleep(150);
            }
            catch
            {
                // 锁不上也不该卡住断开
            }
        }

        // 断开时一定把输入还给本机，别让光标留在锁定状态
        ReleaseRemoteKeys();
        ReleaseLocalModifiers();
        UninstallKeyboardHook();   // 没连上就不该占用本机键盘
        // 断线先解开相对模式的 ClipCursor 锁定，再恢复本机光标（ExitRelativeLock 内部会兜底释放捕获/光标）
        ExitRelativeLock();
        // 断线停掉待摘防抖定时器并复位帧率虚拟屏状态，避免重连后残留旧拓扑意图。
        _virtualExitTimer?.Stop();
        _virtualForFps = false;
        _virtualForFpsEnteredTicks = 0;
        if (_inputReleased)
        {
            _inputReleased = false;
            UpdatePanicHint();
        }

        _gamepad?.Dispose();
        _gamepad = null;
        _fileClient?.Dispose();
        _fileClient = null;

        _session?.Dispose();
        _session = null;
        _pipeline?.Dispose();
        _pipeline = null;

        _bitmap = null;
        _image.Source = null;
        _videoWidth = _videoHeight = 0;

        if (_relativeMouse)
        {
            _relativeMouse = false;
            _relativeSwitch.IsChecked = false;
        }
        // 覆盖层随会话复位：退出锁定的 ShowCursor 配对已由 ExitRelativeLock 完成，
        // 这里不再无条件 ShowCursor(true)，避免全局光标计数多 +1。
        RefreshCursorOverlay();
        // 后端口径随会话复位，避免重连前副标题残留上一台机器的后端提示
        _agentInputBackend = InputBackendKind.Msg;
        UpdateRelativeHint();
        _connectButton.Content = "连接";
        _connectButton.IsEnabled = true;
        SetConnectAppearance(false);
        _monitorBox.IsEnabled = false;
        _monitorBox.Items.Clear();
        _connectedAtUtc = default;
        _placeholder.Visibility = Visibility.Visible;
        SetStatus(message, "#8B94A6");

        _resolutionText.Text = "—";
        _latencyText.Text = "—";
        _fpsText.Text = "—";
        _bitrateText.Text = "—";
        _codecText.Text = "—";
        _agentEncoderDetail = string.Empty;
        _qualityText.Text = "—";
        _gamepadText.Text = "手柄：未检测到";
        _displayOffSwitch.IsChecked = false;
        _muteSwitch.IsChecked = false;
        _fileList.Items.Clear();
        _fileList.Items.Add("未连接");
        _transfers.Clear();
        _transferList.Items.Clear();

        // 断开了就回设备页，用户下一次动作永远是"挑一台电脑连"
        ShowHome(true);
        RefreshDeviceList();
    }

    private void Shutdown()
    {
        _statusTimer.Stop();
        _clipboardTimer.Stop();
        _toastTimer.Stop();
        _qualityTimer.Stop();
        StopDiagSampling();
        // 关窗收尾：会话日志写结论并关闭（断线路径已 Finish，这里重复调用是安全的空操作）
        ClientDiag.Finish(_fpsShow, "关窗退出");
        _gamepad?.Dispose();
        _gamepad = null;
        _fileClient?.Dispose();
        _session?.Dispose();
        _session = null;
        _pipeline?.Dispose();
        _pipeline = null;
    }
}
