using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LanRemote.Agent.Audio;
using LanRemote.Agent.Capture;
using LanRemote.Agent.Desktop;
using LanRemote.Agent.Encoding;
using LanRemote.Agent.Input;
using LanRemote.Agent.Net;
using LanRemote.Agent.SystemTools;
using LanRemote.Shared;
using LanRemote.Shared.Diag;
using LanRemote.Shared.Video;

namespace LanRemote.Agent;

public sealed class AgentSession
{
	private readonly TcpClient _client;

	private readonly AgentOptions _options;

	private readonly string? _ffmpegPath;

	private readonly string _remote;

	private readonly bool _allowStart;

	private List<MonitorInfo> _monitors = new List<MonitorInfo>();

	private NativeSnapshot? _nativeSnapshot;

	private FramedConnection? _conn;

	private IScreenCapture? _capture;

	private IVideoEncoder? _encoder;

	private InputInjector? _injector;

	private InputDispatcher? _dispatcher;

	private GamepadInjector? _gamepad;

	private int _inputMonitorIndex = -1;

	private FileServe? _fileServe;

	private Thread? _captureThread;

	private Thread? _clipboardThread;

	private volatile bool _running;

	private int _monitorIndex;

	private int _maxFps;

	private int _switchRequest = -1;

	private int _qualityFpsRequest = -1;

	private int _qualityBitrateRequest;

	private volatile bool _rebuildRequested;

	private int _outputWidth;

	private int _outputHeight;

	private bool _encodeLocked;

	private int _encodeLockW;

	private int _encodeLockH;

	private int _modeRefreshHz;

	private long _lastGeometryCheck;

	private long _desktopVersion = -1L;

	private long _lastInputTicks;

	private long _lastPushTicks;

	private long _framesSent;

	private SessionDiag? _diag;

	private Thread? _diagThread;

	private volatile bool _diagRunning;

	private long _diagLastFrames;

	private long _diagLastBytes;

	private long _diagLastPushed;

	private long _diagLastTicks;

	private long _framesAtRebuild;

	private long _lastPacketTicks;

	private long _lastIdrTicks;

	private volatile bool _switchInFlight;

	private long _lastPipeAuditTicks;

	private long _encoderStartedTicks;

	private long _inputBlockedReported;

	private long _inputBlockedWarnTicks;

	private bool _clipboardEnabled;

	private string _lastClipboard = string.Empty;

	private bool _trueColor;

	private int _hevcAvailable = -1;

	private long _lastGdiHealTicks;

	private int _gdiHealAttempts;

	private long _hbTicks;

	private long _hbFrames;

	private long _pushFrameCount;

	private long _captureSumUs;

	private int _captureSamples;

	private long _encodeSumUs;

	private int _encodeSamples;

	private int _lastCaptureUs;

	private int _lastEncodeUs;

	private int _lastQueuedFrames;

	private bool _lastCapturePathMeasurable;

	private bool _lastEncodePathMeasurable;

	private int _lastCaptureSamples;

	private int _lastEncodeSamples;

	private readonly PerfRing _perfS1 = new PerfRing();

	private readonly PerfRing _perfS2 = new PerfRing();

	private readonly Queue<long> _perfS2Start = new Queue<long>();

	private readonly object _perfS2Lock = new object();

	private long _perfS2Lost;

	private VideoCodec? _codecOverride;

	private long _clockOffsetMs;

	private bool _clockAligned;

	private readonly object _keyLock = new object();

	private readonly Dictionary<long, long> _pressedKeys = new Dictionary<long, long>();

	private bool _leftDown;

	private bool _rightDown;

	private bool _middleDown;

	private long _leftDownAt;

	private long _rightDownAt;

	private long _middleDownAt;

	private long _lastLinkTicks;

	private static AgentSession? _active;

	private static readonly object _activeLock = new object();

	private readonly object _pipelineGate = new object();

	private long _clickDiagCount;

	private bool _monitorOff;

	private bool _displayModeChanged;

	private long _lastMonitorOffResend;

	private int _displayOffWatchdog;

	private static bool _exitCleanupHooked;

	private static bool _exitCleanupDone;

	public string RemoteEndPoint => _remote;

	public AgentSession(TcpClient client, AgentOptions options, string? ffmpegPath, bool allowStart)
	{
		_client = client;
		_options = options;
		_ffmpegPath = ffmpegPath;
		_allowStart = allowStart;
		_remote = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
	}

	public void RequestStop()
	{
		_running = false;
		try
		{
			_conn?.Dispose();
		}
		catch
		{
		}
		try
		{
			_client.Close();
		}
		catch
		{
		}
	}

	public void Run()
	{
		Log.Info("连接建立：" + _remote);
		DisplaySessionState.Acquire();
		try
		{
			_client.NoDelay = true;
			_client.SendBufferSize = 2097152;
			_client.ReceiveBufferSize = 262144;
			_client.ReceiveTimeout = 10000;
			if (!PerformHandshake())
			{
				return;
			}
			_client.ReceiveTimeout = 15000;
			_running = true;
			TakeoverPreviousSession();
			HookProcessExitCleanup();
			OpenSessionDiag();
			try
			{
				if (!DisplaySessionState.IsLastController || VirtualScreen.Active)
				{
					Log.Info($"[租约] 跳过启动自检摘虚拟屏（控制端数={DisplaySessionState.Count} 虚拟屏={VirtualScreen.Active}）");
				}
				else
				{
					string detail;
					bool flag = VirtualScreen.DetachVirtualIfAttached(out detail);
					if (!string.IsNullOrEmpty(detail))
					{
						Log.Info("启动自检：" + (flag ? "已清残留" : "未动") + " " + detail);
					}
				}
			}
			catch (Exception ex)
			{
				Log.Warn("启动自检摘虚拟屏异常：" + ex.Message);
			}
			try
			{
				DpiReading.NotifyResidualSnapshot(out string detail2);
				if (!string.IsNullOrEmpty(detail2))
				{
					Log.Info("启动自检：" + detail2);
				}
			}
			catch (Exception ex2)
			{
				Log.Warn("启动自检读取缩放异常（只读）：" + ex2.Message);
			}
			try
			{
				if (DisplaySessionState.IsLastController && !VirtualScreen.Active && VirtualScreen.RestoreIfStuck(out string detail3) && !string.IsNullOrEmpty(detail3))
				{
					Log.Info("启动自检：" + detail3);
					_monitors = Monitors.Enumerate();
					if (_monitors.Count > 0)
					{
						int num = _monitors.FindIndex((MonitorInfo m) => m.Primary);
						_monitorIndex = ((num >= 0) ? num : 0);
					}
					DxgiOutputs.Reset();
				}
			}
			catch (Exception ex3)
			{
				Log.Warn("启动自检异常：" + ex3.Message);
			}
			try
			{
				if (!VirtualScreen.Active && PowerControl.MonitorOn(out string detail4))
				{
					Log.Info("启动自检：" + detail4);
				}
			}
			catch (Exception ex4)
			{
				Log.Warn("点亮显示器失败：" + ex4.Message);
			}
			try
			{
				if (!VirtualScreen.Active)
				{
					_nativeSnapshot = NativeResolutionProbe.CapturePrimary();
					if ((object)_nativeSnapshot == null)
					{
						Log.Warn("原生分辨率快照：物理主输出读取失败，门控将按 native=unknown 保守走虚拟屏");
					}
					else
					{
						Log.Info($"原生分辨率快照：{_nativeSnapshot.DeviceName} {_nativeSnapshot.NativeW}×{_nativeSnapshot.NativeH}@{_nativeSnapshot.NativeRefreshHz}（来源 {_nativeSnapshot.Source}）");
					}
				}
			}
			catch (Exception ex5)
			{
				Log.Warn("原生分辨率快照采集异常：" + ex5.Message);
			}
			_modeRefreshHz = _nativeSnapshot?.NativeRefreshHz ?? 0;
			try
			{
				RestorePreferredDisplay();
			}
			catch (Exception ex6)
			{
				Log.Warn("[偏好] 恢复显示偏好异常：" + ex6.Message);
			}
			VirtualScreen.SafetyExpired -= OnVirtualSafetyExpired;
			VirtualScreen.SafetyExpired += OnVirtualSafetyExpired;
			PowerControl.BeginSession();
			_fileServe = new FileServe(() => _conn, _options.ResolveReceiveDir());
			StartPipeline(_monitorIndex);
			Interlocked.Exchange(ref _encoderStartedTicks, Environment.TickCount64);
			if (_trueColor && _encoder is H264Encoder { EffectiveTrueColor: false } h264Encoder)
			{
				_trueColor = false;
				Log.Warn("真彩 4:4:4 没有生效，已回到 4:2:0");
				SendControlAck(ControlAction.RestartVideo, ok: false, h264Encoder.ChromaNote ?? "这台被控端的显卡不支持 4:4:4 硬件编码，已自动回到 4:2:0（硬开会掉到 30fps、延迟越来越长）");
				SessionDiag.Current?.Cut("[色度] 4:4:4 未生效 → 已回 4:2:0：" + (h264Encoder.ChromaNote ?? "硬件不支持"));
			}
			if (_encoder is H264Encoder encoder)
			{
				SendControlAck(ControlAction.RestartVideo, ok: true, EncoderSummary(encoder));
			}
			if (_encoder != null && _encoder.Codec != PlanCodec())
			{
				SendHelloAck(HelloStatus.Ok, string.Empty);
			}
			_captureThread = new Thread(CaptureLoopGuarded)
			{
				IsBackground = true,
				Name = "capture"
			};
			_captureThread.Start();
			Thread thread = new Thread(CodecWatchdog);
			thread.IsBackground = true;
			thread.Name = "codec-watch";
			thread.Start();
			Thread thread2 = new Thread(VideoWatchdogLoop);
			thread2.IsBackground = true;
			thread2.Name = "video-watch";
			thread2.Start();
			Thread thread3 = new Thread(StuckKeyWatch);
			thread3.IsBackground = true;
			thread3.Name = "stuck-key";
			thread3.Start();
			if (_clipboardEnabled)
			{
				_clipboardThread = new Thread(ClipboardLoop)
				{
					IsBackground = true,
					Name = "clipboard"
				};
				_clipboardThread.Start();
			}
			Log.Ok($"会话就绪：{_monitors[_monitorIndex]} · {_encoder?.Name} · {_maxFps}fps");
			_diag?.Cut($"[会话] 就绪：屏={_monitors[_monitorIndex].Width}×{_monitors[_monitorIndex].Height} 编码器={_encoder?.Name ?? "无"} 请求fps={_maxFps} 真彩={_trueColor}");
			if (_encoder is H264Encoder h264Encoder2)
			{
				_diag?.Note($"[会话] 实际通道={h264Encoder2.ScalePath} 起流={h264Encoder2.EffectiveFps}fps 色度={(h264Encoder2.EffectiveTrueColor ? "4:4:4" : "nv12")}");
			}
			StartDiagSampling();
			if (!InputInjector.IsElevated)
			{
				Log.Warn("被控端不是以管理员运行：任务管理器、UAC 这类提权窗口里的输入会被系统拦下（远控其余功能不受影响）");
			}
			AudioSessionHook.Attach(() => _conn, () => (OffsetMs: _clockOffsetMs, Aligned: _clockAligned));
			ReceiveLoop();
		}
		catch (Exception value)
		{
			Log.Error($"会话异常：{value}");
		}
		finally
		{
			CloseSessionDiag(_running ? "控制端断开" : "被新连接接管/主动断开");
			PowerControl.EndSession();
			Teardown();
			ReleaseActiveSlot();
			Log.Info("连接结束：" + _remote);
		}
	}

	private void TakeoverPreviousSession()
	{
		AgentSession active;
		lock (_activeLock)
		{
			active = _active;
			_active = this;
		}
		H264Encoder.EmergencyGop = false;
		if (active == null || active == this)
		{
			return;
		}
		Log.Warn("[会话] 新连接接管：收掉旧会话（" + active._remote + "），保证同一时刻只有一条编码管道");
		try
		{
			active._running = false;
			active._conn?.Dispose();
		}
		catch (Exception ex)
		{
			Log.Warn("[会话] 接管旧会话异常：" + ex.Message);
		}
		for (int i = 0; i < 20; i++)
		{
			if (H264Encoder.LivePipelines.Count <= 0)
			{
				break;
			}
			Thread.Sleep(50);
		}
		if (H264Encoder.LivePipelines.Count > 0)
		{
			int[] values = H264Encoder.KillAllExcept(null);
			Log.Warn($"[会话] 旧会话 1s 内没收干净，已强收 ffmpeg pids={string.Join(",", values)}（剩 {H264Encoder.LivePipelines.Count} 条）");
		}
	}

	private void ReleaseActiveSlot()
	{
		lock (_activeLock)
		{
			if (_active == this)
			{
				_active = null;
			}
		}
	}

	private bool PerformHandshake()
	{
		_monitors = Monitors.Enumerate();
		NetworkStream stream = _client.GetStream();
		ChallengeMessage challengeMessage = new ChallengeMessage();
		RandomNumberGenerator.Fill(challengeMessage.Nonce);
		RandomNumberGenerator.Fill(challengeMessage.Salt);
		byte[] array;
		using (FramedConnection framedConnection = new FramedConnection(stream, null, leaveOpen: true))
		{
			if (!framedConnection.TryWrite(MessageType.Challenge, challengeMessage.Serialize()))
			{
				Log.Warn("握手失败：挑战发送中断");
				return false;
			}
			MessageBuffer messageBuffer = new MessageBuffer();
			if (!framedConnection.TryRead(messageBuffer))
			{
				Log.Warn("握手失败：等待客户端超时");
				return false;
			}
			if (messageBuffer.Type != MessageType.Hello)
			{
				Log.Warn($"握手失败：期望 Hello，实际收到 {messageBuffer.Type}");
				return false;
			}
			HelloMessage helloMessage;
			try
			{
				helloMessage = HelloMessage.Parse(messageBuffer.Span);
			}
			catch (ProtocolException ex)
			{
				Log.Warn("握手失败：报文格式错误（" + ex.Message + "）");
				return false;
			}
			if (helloMessage.Version != 1)
			{
				SendRawAck(framedConnection, HelloStatus.VersionMismatch, "协议版本不一致，请两端使用同一版本");
				return false;
			}
			array = Auth.DeriveKey(_options.Token, challengeMessage.Salt);
			if (!Auth.FixedEquals(Auth.ComputeResponse(array, challengeMessage.Nonce), helloMessage.Response))
			{
				SendRawAck(framedConnection, HelloStatus.BadToken, "连接码错误");
				Log.Warn("连接码校验失败：" + _remote);
				return false;
			}
			if (!string.IsNullOrEmpty(helloMessage.AppVersion) && !VersionStamp.Same(helloMessage.AppVersion, "1.1.11"))
			{
				Log.Warn($"控制端 {VersionStamp.DisplayOf(helloMessage.AppVersion)}，本机 {VersionStamp.Display}：版本不一致");
			}
			_monitorIndex = Math.Clamp(helloMessage.MonitorIndex, 0, _monitors.Count - 1);
			int value = ((helloMessage.MaxFps <= 0) ? _options.Fps : helloMessage.MaxFps);
			_maxFps = Math.Clamp(value, 5, 240);
			_clipboardEnabled = _options.ClipboardSync && (helloMessage.Flags & 1) != 0;
			if (helloMessage.ClientTicksMs > 0)
			{
				_clockOffsetMs = helloMessage.ClientTicksMs - Environment.TickCount64;
				_clockAligned = true;
				Log.Info($"已对齐控制端时钟：偏差 {_clockOffsetMs} ms");
			}
			if (!_allowStart)
			{
				SendRawAck(framedConnection, HelloStatus.Busy, "已有其他控制端正在连接这台电脑");
				return false;
			}
			VideoCodec value2 = PlanCodec();
			SendRawAck(framedConnection, HelloStatus.Ok, string.Empty, value2);
		}
		_conn = new FramedConnection(stream, _options.NoEncryption ? null : array);
		if (_options.NoEncryption)
		{
			Log.Warn("已按参数关闭加密（--no-encrypt）");
		}
		return true;
	}

	private VideoCodec PlanCodec()
	{
		VideoCodec? codecOverride = _codecOverride;
		if (codecOverride.HasValue)
		{
			return codecOverride.GetValueOrDefault();
		}
		if (_options.Codec == "raw")
		{
			return VideoCodec.RawBgra;
		}
		if (_ffmpegPath == null)
		{
			return VideoCodec.RawBgra;
		}
		string codec = _options.Codec;
		bool flag = ((codec == "hevc" || codec == "h265") ? true : false);
		bool flag2 = flag;
		flag = !flag2;
		if (flag)
		{
			codec = _options.Codec;
			bool flag3 = ((codec == "auto" || codec == "h264") ? true : false);
			flag = flag3;
		}
		if (flag && _options.Codec == "auto" && HevcAvailable())
		{
			flag2 = true;
		}
		if (!flag2)
		{
			return VideoCodec.H264;
		}
		return VideoCodec.H265;
	}

	private bool HevcAvailable()
	{
		if (_hevcAvailable >= 0)
		{
			return _hevcAvailable == 1;
		}
		try
		{
			HashSet<string> encoders = Ffmpeg.GetEncoders(_ffmpegPath);
			_hevcAvailable = ((encoders.Contains("hevc_nvenc") || encoders.Contains("hevc_qsv") || encoders.Contains("hevc_amf") || encoders.Contains("libx265")) ? 1 : 0);
		}
		catch
		{
			_hevcAvailable = 0;
		}
		return _hevcAvailable == 1;
	}

	private AgentCapabilities Capabilities()
	{
		AgentCapabilities agentCapabilities = AgentCapabilities.FileTransfer | AgentCapabilities.Gamepad | AgentCapabilities.OutputScaling | AgentCapabilities.SelfDrawnCursor | AgentCapabilities.SelfUpdate | AgentCapabilities.NormalizedMouse;
		if (_ffmpegPath != null && HevcAvailable())
		{
			agentCapabilities |= AgentCapabilities.Hevc;
		}
		if (_ffmpegPath != null && H264Encoder.HardwareSupportsTrueColor(_ffmpegPath, PlanCodec() == VideoCodec.H265))
		{
			agentCapabilities |= AgentCapabilities.TrueColor444;
		}
		if (_options.AllowMonitorPower)
		{
			agentCapabilities |= AgentCapabilities.MonitorPower;
		}
		if (_options.AllowMute)
		{
			agentCapabilities |= AgentCapabilities.AudioMute;
		}
		if (_options.AllowRemoteQuit)
		{
			agentCapabilities |= AgentCapabilities.RemoteQuit;
		}
		agentCapabilities |= AgentCapabilities.Audio;
		if (ClientPackage.Find(_options) != null)
		{
			agentCapabilities |= AgentCapabilities.ClientUpdate;
		}
		return agentCapabilities;
	}

	private void SendRawAck(FramedConnection conn, HelloStatus status, string message, VideoCodec? codec = null)
	{
		string text = ClientPackage.Find(_options);
		HelloAckMessage helloAckMessage = new HelloAckMessage
		{
			Status = status,
			Encrypted = !_options.NoEncryption,
			HostName = Environment.MachineName,
			Codec = (codec ?? PlanCodec()),
			ActiveMonitor = _monitorIndex,
			Fps = ((_maxFps <= 0) ? _options.Fps : _maxFps),
			Monitors = _monitors,
			Message = message,
			Capabilities = Capabilities(),
			DeviceId = DeviceIdentity.Get().ToString(),
			BuildTicksUtc = BuildStamp.TicksUtc,
			AppVersion = "1.1.11",
			ClientPackagePath = (text ?? string.Empty),
			ClientPackageSize = ClientPackage.SizeOf(text),
			ScalePercent = DpiReading.PercentOf((_monitors.Count > 0) ? _monitors[Math.Clamp(_monitorIndex, 0, _monitors.Count - 1)].Name : null),
			ClockAligned = _clockAligned,
			ClockOffsetMs = (int)_clockOffsetMs
		};
		conn.TryWrite(MessageType.HelloAck, helloAckMessage.Serialize());
	}

	private void SendHelloAck(HelloStatus status, string message)
	{
		FramedConnection conn = _conn;
		if (conn != null)
		{
			string text = ClientPackage.Find(_options);
			HelloAckMessage helloAckMessage = new HelloAckMessage
			{
				Status = status,
				Encrypted = !_options.NoEncryption,
				HostName = Environment.MachineName,
				Codec = (_encoder?.Codec ?? VideoCodec.RawBgra),
				ActiveMonitor = _monitorIndex,
				Fps = _maxFps,
				Monitors = _monitors,
				Message = message,
				Capabilities = Capabilities(),
				DeviceId = DeviceIdentity.Get().ToString(),
				BuildTicksUtc = BuildStamp.TicksUtc,
				AppVersion = "1.1.11",
				ClientPackagePath = (text ?? string.Empty),
				ClientPackageSize = ClientPackage.SizeOf(text),
				ScalePercent = DpiReading.PercentOf((_monitors.Count > 0) ? _monitors[Math.Clamp(_monitorIndex, 0, _monitors.Count - 1)].Name : null),
				ClockAligned = _clockAligned,
				ClockOffsetMs = (int)_clockOffsetMs
			};
			conn.TryWrite(MessageType.HelloAck, helloAckMessage.Serialize());
		}
	}

	private void RestorePreferredDisplay()
	{
		DisplaySessionState.Preference preference = DisplaySessionState.LoadPreference();
		if (preference == null)
		{
			return;
		}
		int num = _nativeSnapshot?.NativeW ?? 0;
		int num2 = _nativeSnapshot?.NativeH ?? 0;
		if (num > 0 && num2 > 0 && preference.Width == num && preference.Height == num2)
		{
			DisplaySessionState.ClearPreference();
			return;
		}
		int fps = Math.Max(30, _options.Fps);
		if (VirtualScreen.Active ? VirtualScreen.ApplyActiveMode(preference.Width, preference.Height, fps, out string detail) : VirtualScreen.TryEnter(preference.Width, preference.Height, fps, out detail))
		{
			PowerControl.SetScreenOff(off: true);
			_encodeLocked = true;
			_encodeLockW = VirtualScreen.LastModeWidth;
			_encodeLockH = VirtualScreen.LastModeHeight;
			_outputWidth = 0;
			_outputHeight = 0;
			if (VirtualScreen.LastModeHz > 0)
			{
				_modeRefreshHz = VirtualScreen.LastModeHz;
			}
			_monitors = Monitors.Enumerate();
			if (_monitors.Count > 0)
			{
				int num3 = _monitors.FindIndex((MonitorInfo m) => VirtualScreen.VirtualDeviceName != null && string.Equals(m.Name, VirtualScreen.VirtualDeviceName, StringComparison.OrdinalIgnoreCase));
				if (num3 >= 0)
				{
					_monitorIndex = num3;
				}
			}
			DxgiOutputs.Reset();
			Log.Info($"[偏好] 已恢复上次显示档 {VirtualScreen.LastModeWidth}×{VirtualScreen.LastModeHeight}@{VirtualScreen.LastModeHz}Hz（请求 {preference.Width}×{preference.Height}，偏好记录于 {preference.SavedAt}）");
			SessionDiag.Current?.Cut($"[偏好] 恢复 {preference.Width}×{preference.Height} → 读回 {VirtualScreen.LastModeWidth}×{VirtualScreen.LastModeHeight}@{VirtualScreen.LastModeHz}Hz");
		}
		else
		{
			Log.Error($"[偏好] 恢复上次显示档 {preference.Width}×{preference.Height} 失败：{detail}（按物理屏继续）");
			SessionDiag.Current?.FailTier($"偏好 {preference.Width}×{preference.Height}");
		}
	}

	private void StartPipeline(int monitorIndex)
	{
		monitorIndex = Math.Clamp(monitorIndex, 0, _monitors.Count - 1);
		_monitorIndex = monitorIndex;
		_desktopVersion = SecureDesktop.Version;
		MonitorInfo monitorInfo = _monitors[monitorIndex];
		int width = monitorInfo.Width;
		int height = monitorInfo.Height;
		if (_outputWidth > 0 || _outputHeight > 0)
		{
			Log.Error($"[编码尺寸] FAIL：收到缩放请求 {_outputWidth}×{_outputHeight}（屏实际 {monitorInfo.Width}×{monitorInfo.Height}）" + "→ 已忽略，按屏实际像素编码（改分辨率必须是真改显示模式，不是缩放）");
			SessionDiag.Current?.FailTier($"缩放请求 {_outputWidth}×{_outputHeight}");
			_outputWidth = 0;
			_outputHeight = 0;
		}
		int num = Math.Max(5, _maxFps);
		if (_modeRefreshHz > 0 && num > _modeRefreshHz)
		{
			Log.Warn($"[帧率] FAIL：请求 {num}fps 高于屏幕实际刷新率 {_modeRefreshHz}Hz → 按 {_modeRefreshHz}fps 起流" + "（界面按实际值显示，不把目标帧率当已达成）");
			SessionDiag.Current?.Note($"[帧率] 请求 {num}fps > 屏刷新 {_modeRefreshHz}Hz → 起流 {_modeRefreshHz}fps");
			num = _modeRefreshHz;
		}
		int bitrateKbps = ComputeBitrate(monitorInfo.Width, monitorInfo.Height, num);
		Log.Info($"[编码尺寸] 屏={monitorInfo.Width}×{monitorInfo.Height} → 编码={width}×{height}（锁定={_encodeLocked}，锁定档={_encodeLockW}×{_encodeLockH}，请求={_outputWidth}×{_outputHeight}，屏刷新={_modeRefreshHz}Hz，起流={num}fps）");
		SessionDiag.Current?.Cut($"[编码尺寸] 屏={monitorInfo.Width}×{monitorInfo.Height} → 编码={width}×{height} （锁定={_encodeLocked} 屏刷新={_modeRefreshHz}Hz 起流={num}fps）");
		EnsureInput(monitorInfo, monitorIndex, width, height);
		if (width != monitorInfo.Width || height != monitorInfo.Height)
		{
			Log.Error($"[编码尺寸] FAIL：编码 {width}×{height} ≠ 屏 {monitorInfo.Width}×{monitorInfo.Height}");
			SessionDiag.Current?.FailTier($"编码≠屏 {width}×{height}");
		}
		bool isSecure = SecureDesktop.IsSecure;
		bool isSecure2 = SecureDesktop.IsSecure;
		if (isSecure2)
		{
			Log.Info("当前在安全桌面（UAC/登录），改用 ffmpeg 直接在 Winlogon 上抓屏");
		}
		H264Encoder.PrepareDesktop = delegate
		{
			if (SecureDesktop.IsSecure)
			{
				SecureDesktop.Ensure();
			}
		};
		bool flag = !string.IsNullOrEmpty(VirtualScreen.VirtualDeviceName) && string.Equals(monitorInfo.Name, VirtualScreen.VirtualDeviceName, StringComparison.OrdinalIgnoreCase);
		bool flag2 = flag;
		if (flag2)
		{
			VideoCodec videoCodec = PlanCodec();
			bool flag3 = ((videoCodec == VideoCodec.H264 || videoCodec == VideoCodec.H265) ? true : false);
			flag2 = flag3;
		}
		if (flag2 && _ffmpegPath != null)
		{
			H264Encoder h264Encoder = new H264Encoder(_ffmpegPath)
			{
				ClockOffsetMs = _clockOffsetMs,
				ClockAligned = _clockAligned,
				ClockSource = () => (OffsetMs: _clockOffsetMs, Aligned: _clockAligned),
				Hevc = (PlanCodec() == VideoCodec.H265),
				TrueColor = _trueColor
			};
			try
			{
				long num2 = Interlocked.Read(ref _framesSent);
				long tickCount = Environment.TickCount64;
				h264Encoder.StartGdi(monitorInfo.X, monitorInfo.Y, monitorInfo.Width, monitorInfo.Height, num, bitrateKbps, OnPacket, _outputWidth, _outputHeight);
				bool flag4 = false;
				while (Environment.TickCount64 - tickCount < 800)
				{
					if (Interlocked.Read(ref _framesSent) - num2 >= 3)
					{
						flag4 = true;
						break;
					}
					if (!h264Encoder.IsAlive)
					{
						break;
					}
					Thread.Sleep(40);
				}
				if (!flag4)
				{
					try
					{
						h264Encoder.Dispose();
					}
					catch
					{
					}
					string lastStartError = h264Encoder.LastStartError;
					string text = ((lastStartError != null && lastStartError.Length > 0) ? lastStartError : "800ms 内没有出帧");
					throw new InvalidOperationException("虚拟屏 gdigrab 启动失败：" + text);
				}
				_encoder = h264Encoder;
				Log.Info($"抓屏后端：gdigrab 虚拟屏 {monitorInfo.Width}×{monitorInfo.Height} @({monitorInfo.X},{monitorInfo.Y})（避开 ddagrab 行跨距错位）");
			}
			catch (InvalidOperationException) when (_encoder == null)
			{
				throw;
			}
			catch (Exception ex2)
			{
				try
				{
					h264Encoder.Dispose();
				}
				catch
				{
				}
				Log.Error("虚拟屏 gdigrab 启动失败：" + ex2.Message);
				throw new InvalidOperationException("虚拟屏 gdigrab 启动失败：" + ex2.Message);
			}
		}
		flag2 = _encoder == null && !flag && !isSecure;
		if (flag2)
		{
			VideoCodec videoCodec = PlanCodec();
			bool flag3 = ((videoCodec == VideoCodec.H264 || videoCodec == VideoCodec.H265) ? true : false);
			flag2 = flag3;
		}
		if (flag2 && _ffmpegPath != null && _options.Capture != "gdi")
		{
			int num3 = DxgiOutputs.Resolve(_ffmpegPath, monitorInfo);
			if (num3 < 0 && isSecure2)
			{
				DxgiOutputs.Reset();
				num3 = 0;
				Match match = Regex.Match(monitorInfo.Name ?? string.Empty, "DISPLAY(\\d+)$");
				if (match.Success && int.TryParse(match.Groups[1].Value, out var result))
				{
					num3 = Math.Max(0, result - 1);
				}
				Log.Warn($"安全桌面下 DXGI 输出探测不可用，先按显示器序号 #{num3} 尝试");
			}
			if (num3 >= 0)
			{
				for (int i = 0; i < 12; i++)
				{
					H264Encoder h264Encoder2 = new H264Encoder(_ffmpegPath)
					{
						ClockOffsetMs = _clockOffsetMs,
						ClockAligned = _clockAligned,
						ClockSource = () => (OffsetMs: _clockOffsetMs, Aligned: _clockAligned),
						Hevc = (PlanCodec() == VideoCodec.H265),
						TrueColor = _trueColor
					};
					try
					{
						long num4 = Interlocked.Read(ref _framesSent);
						long tickCount2 = Environment.TickCount64;
						h264Encoder2.StartGrab(num3, monitorInfo.Width, monitorInfo.Height, num, bitrateKbps, OnPacket, _outputWidth, _outputHeight, _nativeSnapshot?.NativeRefreshHz ?? 0);
						bool flag5 = false;
						while (Environment.TickCount64 - tickCount2 < 2500)
						{
							if (Interlocked.Read(ref _framesSent) - num4 >= 3)
							{
								flag5 = true;
								break;
							}
							if (Environment.TickCount64 - tickCount2 > 900 && Interlocked.Read(ref _framesSent) - num4 >= 1)
							{
								flag5 = true;
								break;
							}
							if (!h264Encoder2.IsAlive)
							{
								break;
							}
							Thread.Sleep(40);
						}
						if (!flag5 && h264Encoder2.IsAlive)
						{
							long num5 = Interlocked.Read(ref _framesSent) - num4;
							if (num5 > 0)
							{
								flag5 = true;
								Log.Info($"DXGI 抓屏 2.5 秒出 {num5} 帧（静止桌面，按起流处理）");
							}
						}
						if (!flag5)
						{
							long value = Interlocked.Read(ref _framesSent) - num4;
							h264Encoder2.Dispose();
							if (i != 11)
							{
								Log.Warn($"DXGI 抓屏 2.5 秒只出 {value} 帧（输出还没稳定），重试");
								Thread.Sleep(700);
								continue;
							}
							Log.Error($"DXGI 抓屏 2.5 秒只出 {value} 帧，回退 GDI");
						}
						else
						{
							_encoder = h264Encoder2;
							Log.Info("抓屏后端：DXGI Desktop Duplication（GPU 内完成，不占 CPU）");
						}
					}
					catch (Exception ex3)
					{
						h264Encoder2.Dispose();
						switch (i)
						{
						case 11:
							Log.Error("DXGI 抓屏不可用，回退 GDI：" + ex3.Message);
							goto end_IL_0b3a;
						case 0:
							Log.Warn("DXGI 抓屏暂时占用，稍后重试：" + ex3.Message);
							break;
						}
						Thread.Sleep(500);
						continue;
						end_IL_0b3a:;
					}
					break;
				}
			}
			else if (_options.Capture == "dxgi")
			{
				Log.Warn("无法把所选显示器映射到 DXGI 输出，回退 GDI（多屏同分辨率时请用 --capture gdi）");
			}
		}
		flag2 = _encoder == null;
		if (flag2)
		{
			VideoCodec videoCodec = PlanCodec();
			bool flag3 = ((videoCodec == VideoCodec.H264 || videoCodec == VideoCodec.H265) ? true : false);
			flag2 = flag3;
		}
		if (flag2 && _ffmpegPath != null)
		{
			_capture = new GdiCaptureSource(monitorInfo);
			H264Encoder h264Encoder3 = new H264Encoder(_ffmpegPath)
			{
				ClockOffsetMs = _clockOffsetMs,
				ClockAligned = _clockAligned,
				ClockSource = () => (OffsetMs: _clockOffsetMs, Aligned: _clockAligned),
				Hevc = (PlanCodec() == VideoCodec.H265),
				TrueColor = _trueColor
			};
			try
			{
				h264Encoder3.Start(_capture.Width, _capture.Height, num, bitrateKbps, OnPacket);
				_encoder = h264Encoder3;
			}
			catch (Exception ex4)
			{
				Log.Error("H.264 硬件编码不可用，回退到原始差分：" + ex4.Message);
				h264Encoder3.Dispose();
			}
		}
		if (_encoder == null)
		{
			if (_capture == null)
			{
				_capture = new GdiCaptureSource(monitorInfo);
			}
			RawDiffEncoder rawDiffEncoder = new RawDiffEncoder();
			rawDiffEncoder.Start(_capture.Width, _capture.Height, num, bitrateKbps, OnPacket);
			_encoder = rawDiffEncoder;
			if (_options.Codec != "raw")
			{
				Log.Warn("当前使用未压缩差分通路，全屏动画会占用较多带宽（建议安装 ffmpeg 启用 H.264）");
			}
		}
		AuditPipelines("起管道");
	}

	private void EnsureInput(MonitorInfo monitor, int monitorIndex, int outWidth, int outHeight)
	{
		if (_injector == null || _inputMonitorIndex != monitorIndex)
		{
			InputDispatcher dispatcher = _dispatcher;
			InputInjector injector = _injector;
			_injector = new InputInjector(monitor);
			_inputMonitorIndex = monitorIndex;
			try
			{
				_injector.ReleaseSystemModifiers();
			}
			catch
			{
			}
			_dispatcher = new InputDispatcher(_injector);
			_dispatcher.ClickDiag += ReportClickDiag;
			_dispatcher.InputDead += delegate
			{
				Log.Error("输入通道失效，2 秒后重启被控端进程以恢复键鼠");
				Task.Run(async delegate
				{
					await Task.Delay(2000);
					Environment.Exit(3);
				});
			};
			_gamepad = new GamepadInjector(_injector);
			dispatcher?.Dispose();
			injector?.Dispose();
		}
		_injector.SetStreamSize(outWidth, outHeight);
		try
		{
			_injector.SetInputDpiPercent(DpiReading.PercentOf(monitor.Name));
		}
		catch
		{
		}
	}

	private void StopPipelineForModeSwitch()
	{
		try
		{
			if (_encoder is H264Encoder h264Encoder)
			{
				h264Encoder.DisposeImmediate();
			}
			else
			{
				_encoder?.Dispose();
			}
		}
		catch
		{
		}
		_encoder = null;
		try
		{
			_capture?.Dispose();
		}
		catch
		{
		}
		_capture = null;
		_rebuildRequested = false;
		_gdiHealAttempts = 0;
		Interlocked.Exchange(ref _lastGdiHealTicks, 0L);
		ResetStatsCounters();
	}

	private void ResetStatsCounters()
	{
		Interlocked.Exchange(ref _pushFrameCount, 0L);
		_captureSumUs = 0L;
		_captureSamples = 0;
		_encodeSumUs = 0L;
		_encodeSamples = 0;
		_lastCaptureUs = 0;
		_lastEncodeUs = 0;
		_lastQueuedFrames = 0;
		_lastCapturePathMeasurable = false;
		_lastEncodePathMeasurable = false;
		_lastCaptureSamples = 0;
		_lastEncodeSamples = 0;
		_perfS1.Clear();
		_perfS2.Clear();
		lock (_perfS2Lock)
		{
			_perfS2Start.Clear();
		}
		Interlocked.Exchange(ref _perfS2Lost, 0L);
	}

	private bool ApplyQualityWarm(int newFps, int newBitrate, out string detail)
	{
		detail = string.Empty;
		if (!(_encoder is H264Encoder { IsGrabMode: not false } h264Encoder) || _ffmpegPath == null || _monitorOff)
		{
			detail = "不是抓屏管道/关屏中，走整条重建";
			return false;
		}
		(int, int, int, int) @params = h264Encoder.Params;
		if (newFps == @params.Item3 && Math.Abs(newBitrate - @params.Item4) < 200)
		{
			detail = $"参数未变（{newFps}fps/{newBitrate}kbps 与当前一致），跳过重建";
			return true;
		}
		Stopwatch stopwatch = Stopwatch.StartNew();
		(int, int, int, int) params2 = h264Encoder.Params;
		long num = (long)params2.Item1 * (long)params2.Item2;
		int num2 = (int)Math.Clamp(700 + num / 12000, 700L, 2000L);
		List<(byte[] Data, bool Key)> pending = new List<(byte[], bool)>(24);
		bool overflow = false;
		int mode = 0;
		long firstIdrTicks = 0L;
		bool result;
		lock (_pipelineGate)
		{
			_switchInFlight = true;
			H264Encoder h264Encoder2 = null;
			try
			{
				h264Encoder.Mute();
				try
				{
					h264Encoder.DisposeImmediate();
				}
				catch
				{
				}
				AuditPipelines("切档先收旧管道");
				h264Encoder2 = StartGrabEncoderLike(h264Encoder, newFps, newBitrate, Sink, out string how);
				if (h264Encoder2 == null)
				{
					string how2;
					H264Encoder h264Encoder3 = StartGrabEncoderLike(h264Encoder, @params.Item3, @params.Item4, Sink, out how2);
					if (h264Encoder3 != null)
					{
						lock (pending)
						{
							mode = 1;
							pending.Clear();
						}
						_encoder = h264Encoder3;
						_maxFps = FpsPlan.ResolveWarmRollback(newFps, @params.Item3, recoveredOnOldParams: true, warmSucceeded: true);
						_encoderStartedTicks = Environment.TickCount64;
						AuditPipelines("切档失败已按旧参数恢复");
						detail = $"新管道起不来（{how}），已按旧参数 {@params.Item3}fps 恢复（{how2}）";
						result = true;
					}
					else
					{
						detail = $"预热起管道失败（{how}），旧管道已硬收且按旧参数恢复也失败（{how2}）";
						AuditPipelines("预热起管道失败");
						result = false;
					}
				}
				else
				{
					bool flag = false;
					while (stopwatch.ElapsedMilliseconds < num2)
					{
						if (Interlocked.Read(ref firstIdrTicks) != 0L)
						{
							flag = true;
							break;
						}
						if (!h264Encoder2.IsAlive)
						{
							break;
						}
						Thread.Sleep(10);
					}
					if (!flag)
					{
						lock (pending)
						{
							mode = 2;
							pending.Clear();
						}
						try
						{
							h264Encoder2.DisposeImmediate();
						}
						catch
						{
						}
						AuditPipelines("预热失败收新管道");
						string how3;
						H264Encoder h264Encoder4 = StartGrabEncoderLike(h264Encoder, @params.Item3, @params.Item4, Sink, out how3);
						if (h264Encoder4 != null)
						{
							lock (pending)
							{
								mode = 1;
								pending.Clear();
							}
							_encoder = h264Encoder4;
							_maxFps = FpsPlan.ResolveWarmRollback(newFps, @params.Item3, recoveredOnOldParams: true, warmSucceeded: true);
							_encoderStartedTicks = Environment.TickCount64;
							AuditPipelines("预热失败已按旧参数恢复");
							detail = $"预热 {stopwatch.ElapsedMilliseconds}ms 未拿到首帧 IDR（{how}），已退回旧参数 {@params.Item3}fps（{how3}）";
							result = true;
						}
						else
						{
							detail = $"预热 {stopwatch.ElapsedMilliseconds}ms 未拿到首帧 IDR（{how}），且按旧参数恢复也失败（{how3}）";
							AuditPipelines("预热失败且无法恢复");
							result = false;
						}
					}
					else
					{
						long tickCount;
						lock (pending)
						{
							foreach (var (array, keyframe) in pending)
							{
								WriteVideoPacket(array, keyframe);
							}
							pending.Clear();
							mode = 1;
							tickCount = Environment.TickCount64;
						}
						_encoder = h264Encoder2;
						_encoderStartedTicks = tickCount;
						_maxFps = newFps;
						(int Count, int[] Pids) livePipelines = H264Encoder.LivePipelines;
						int item = livePipelines.Count;
						int[] item2 = livePipelines.Pids;
						bool flag2 = AuditPipelines("预热切流");
						detail = $"预热成功 {how} @ {newFps}fps {newBitrate}kbps，切流用时 {stopwatch.ElapsedMilliseconds}ms（旧管道已硬收，ffmpeg={item} 条{(flag2 ? "，断言=1" : "，多的已点掉")}{((item > 0) ? (" pids=" + string.Join(",", item2)) : string.Empty)}）" + (overflow ? "（缓存曾溢出，尾部有丢包）" : string.Empty);
						result = true;
					}
				}
			}
			catch (Exception ex)
			{
				lock (pending)
				{
					mode = 2;
					pending.Clear();
				}
				try
				{
					h264Encoder2?.DisposeImmediate();
				}
				catch
				{
				}
				detail = "预热异常：" + ex.Message;
				AuditPipelines("预热异常");
				result = false;
			}
			finally
			{
				lock (pending)
				{
					if (mode == 0)
					{
						mode = 2;
					}
					pending.Clear();
				}
				_switchInFlight = false;
			}
		}
		return result;
		void Sink(EncodedPacket packet)
		{
			lock (pending)
			{
				if (mode != 2)
				{
					if (mode == 1)
					{
						WriteVideoPacket(packet.Span, packet.Keyframe);
					}
					else
					{
						if (packet.Keyframe)
						{
							Interlocked.Exchange(ref firstIdrTicks, Environment.TickCount64);
						}
						if (pending.Count >= 24)
						{
							overflow = true;
						}
						else
						{
							byte[] array2 = new byte[packet.Length];
							packet.Span.CopyTo(array2);
							pending.Add((array2, packet.Keyframe));
						}
					}
				}
			}
		}
	}

	private bool AuditPipelines(string reason)
	{
		H264Encoder h264Encoder = _encoder as H264Encoder;
		int value = h264Encoder?.ProcessId ?? 0;
		var (num, values) = H264Encoder.LivePipelines;
		if (num <= 1)
		{
			return true;
		}
		Log.Error($"[ERR] 双管道（{reason}）：ffmpeg {num} 条 pids={string.Join(",", values)}，当前管道 pid={value}，多余的点掉");
		int[] values2 = H264Encoder.KillAllExcept(h264Encoder);
		var (num2, values3) = H264Encoder.LivePipelines;
		Log.Warn($"[ERR] 双管道已收（{reason}）：kill pids={string.Join(",", values2)}，剩 {num2} 条{((num2 > 0) ? (" pids=" + string.Join(",", values3)) : string.Empty)}");
		return num2 <= 1;
	}

	private H264Encoder? StartGrabEncoderLike(H264Encoder template, int fps, int bitrate, Action<EncodedPacket> sink, out string how)
	{
		how = "unknown";
		if (_ffmpegPath == null)
		{
			return null;
		}
		MonitorInfo monitorInfo = _monitors[Math.Clamp(_monitorIndex, 0, _monitors.Count - 1)];
		H264Encoder h264Encoder = new H264Encoder(_ffmpegPath)
		{
			ClockOffsetMs = _clockOffsetMs,
			ClockAligned = _clockAligned,
			ClockSource = () => (OffsetMs: _clockOffsetMs, Aligned: _clockAligned),
			Hevc = (PlanCodec() == VideoCodec.H265),
			TrueColor = _trueColor
		};
		try
		{
			if (template.IsGdi)
			{
				var (x, y) = template.GdiOrigin;
				h264Encoder.StartGdi(x, y, monitorInfo.Width, monitorInfo.Height, fps, bitrate, sink, _outputWidth, _outputHeight);
				how = $"gdigrab {monitorInfo.Width}×{monitorInfo.Height}";
			}
			else
			{
				h264Encoder.StartGrab(template.GrabOutputIndex, monitorInfo.Width, monitorInfo.Height, fps, bitrate, sink, _outputWidth, _outputHeight, _nativeSnapshot?.NativeRefreshHz ?? 0);
				how = $"ddagrab #{template.GrabOutputIndex}";
			}
			return h264Encoder;
		}
		catch (Exception ex)
		{
			Log.Warn("[切档] 预热起管道失败：" + ex.Message);
			try
			{
				h264Encoder.Dispose();
			}
			catch
			{
			}
			return null;
		}
	}

	private void RebuildPipeline(int monitorIndex, int flowWaitMs = 1500)
	{
		lock (_pipelineGate)
		{
			RebuildPipelineLocked(monitorIndex, flowWaitMs);
		}
	}

	private void RebuildPipelineLocked(int monitorIndex, int flowWaitMs = 1500)
	{
		try
		{
			if (_encoder is H264Encoder h264Encoder)
			{
				h264Encoder.DisposeImmediate();
			}
			else
			{
				_encoder?.Dispose();
			}
		}
		catch
		{
		}
		_encoder = null;
		_capture?.Dispose();
		_capture = null;
		AuditPipelines("重建前拆旧管道");
		_framesAtRebuild = Interlocked.Read(ref _framesSent);
		_gdiHealAttempts = 0;
		Interlocked.Exchange(ref _lastGdiHealTicks, 0L);
		ResetStatsCounters();
		StartPipeline(monitorIndex);
		Interlocked.Exchange(ref _encoderStartedTicks, Environment.TickCount64);
		AuditPipelines("重建后起新管道");
		SendHelloAck(HelloStatus.Ok, string.Empty);
		if (_trueColor && _encoder is H264Encoder { EffectiveTrueColor: false } h264Encoder2)
		{
			_trueColor = false;
			Log.Warn("真彩 4:4:4 重建后仍未生效，已回到 4:2:0");
			SendControlAck(ControlAction.RestartVideo, ok: false, h264Encoder2.ChromaNote ?? "这台被控端的显卡不支持 4:4:4 硬件编码，已自动回到 4:2:0（硬开会掉到 30fps、延迟越来越长）");
			SessionDiag.Current?.Cut("[色度] 重建后 4:4:4 仍未生效 → 已回 4:2:0：" + (h264Encoder2.ChromaNote ?? "硬件不支持"));
		}
		else if (_encoder is H264Encoder encoder)
		{
			SendControlAck(ControlAction.RestartVideo, ok: true, EncoderSummary(encoder));
		}
		Log.Ok($"已切换显示器：{_monitors[_monitorIndex]}");
		if (VirtualScreen.Active)
		{
			if ((_encoder is H264Encoder h264Encoder3) ? h264Encoder3.WaitPackets(h264Encoder3.PacketsOut + 3, flowWaitMs) : WaitFrames(flowWaitMs, 3))
			{
				VirtualScreen.Confirm();
				Log.Info("虚拟屏模式已确认：" + VirtualScreen.VirtualDeviceName + "，物理输出已在拓扑里置为 inactive");
			}
			else
			{
				Log.Warn("虚拟屏管线 2.5 秒没出帧，保留 25 秒兜底：到点自动点亮物理屏并重建抓屏");
			}
		}
	}

	private void WaitForMonitorsReady(int timeoutMs)
	{
		long tickCount = Environment.TickCount64;
		while (Environment.TickCount64 - tickCount < timeoutMs)
		{
			try
			{
				List<MonitorInfo> list = Monitors.Enumerate();
				if (list.Count > 0 && list.Any((MonitorInfo m) => m.Width > 0 && m.Height > 0))
				{
					break;
				}
			}
			catch
			{
			}
			Thread.Sleep(50);
		}
	}

	private bool WaitFrames(int timeoutMs, int need)
	{
		long num = Interlocked.Read(ref _framesSent);
		long tickCount = Environment.TickCount64;
		while (Environment.TickCount64 - tickCount < timeoutMs)
		{
			if (Interlocked.Read(ref _framesSent) - num >= need)
			{
				return true;
			}
			Thread.Sleep(50);
		}
		return Interlocked.Read(ref _framesSent) - num >= need;
	}

	private void OnVirtualSafetyExpired()
	{
		if (!_running)
		{
			return;
		}
		try
		{
			PowerControl.SetScreenOff(off: false);
			_monitorOff = false;
			_monitors = Monitors.Enumerate();
			if (_monitors.Count > 0)
			{
				int num = _monitors.FindIndex((MonitorInfo m) => m.Primary);
				_monitorIndex = ((num >= 0) ? num : 0);
			}
			DxgiOutputs.Reset();
			_rebuildRequested = true;
			SendControlAck(ControlAction.MonitorOff, ok: false, "虚拟屏没出画面，已自动点亮物理屏并把画面接回来");
			Log.Warn("虚拟屏兜底已生效：物理屏重新点亮，管线重建到物理屏");
		}
		catch (Exception ex)
		{
			Log.Error("虚拟屏兜底恢复失败：" + ex.Message);
		}
	}

	private int ComputeBitrate(int width, int height, int fps)
	{
		if (_options.BitrateKbps > 0)
		{
			return _options.BitrateKbps;
		}
		return Math.Clamp((int)((double)width * (double)height * (double)fps * 0.08 / 1000.0), 6000, 60000);
	}

	private void PerfMarkEncodeStart()
	{
		lock (_perfS2Lock)
		{
			_perfS2Start.Enqueue(Stopwatch.GetTimestamp());
			while (_perfS2Start.Count > 256)
			{
				_perfS2Start.Dequeue();
			}
		}
	}

	private void PerfMarkPacketOut()
	{
		long num;
		lock (_perfS2Lock)
		{
			if (_perfS2Start.Count == 0)
			{
				Interlocked.Increment(ref _perfS2Lost);
				return;
			}
			num = _perfS2Start.Dequeue();
		}
		_perfS2.Add(PerfTrace.Us(Stopwatch.GetTimestamp() - num));
	}

	private void OnPacket(EncodedPacket packet)
	{
		WriteVideoPacket(packet.Span, packet.Keyframe);
	}

	private void WriteVideoPacket(ReadOnlySpan<byte> payload, bool keyframe)
	{
		FramedConnection conn = _conn;
		if (conn != null && _running && conn.TryWrite(MessageType.Video, payload))
		{
			if (PerfTrace.Enabled)
			{
				PerfMarkPacketOut();
			}
			Interlocked.Increment(ref _framesSent);
			Interlocked.Exchange(ref _lastPacketTicks, Environment.TickCount64);
			if (keyframe)
			{
				Interlocked.Exchange(ref _lastIdrTicks, Environment.TickCount64);
			}
			WarnIfInputBlocked(conn);
		}
	}

	private void ReportClickDiag(string diag)
	{
		long num = Interlocked.Increment(ref _clickDiagCount);
		if (num <= 8 || num % 20 == 0L)
		{
			Log.Info("[点击诊断] " + diag);
			_conn?.TryWrite(MessageType.ControlAck, new ControlAckMessage
			{
				Ok = true,
				Action = ControlAction.ClickDiag,
				Detail = "[点击诊断] " + diag
			}.Serialize());
		}
	}

	private void WarnIfInputBlocked(FramedConnection conn)
	{
		long num = _dispatcher?.Blocked ?? 0;
		if (num != 0L && num > Interlocked.Read(ref _inputBlockedReported))
		{
			long tickCount = Environment.TickCount64;
			if (tickCount - Interlocked.Read(ref _inputBlockedWarnTicks) >= 60000)
			{
				Interlocked.Exchange(ref _inputBlockedReported, num);
				Interlocked.Exchange(ref _inputBlockedWarnTicks, tickCount);
				string text = (InputInjector.IsElevated ? $"有 {num} 个输入事件被系统拒绝（目标窗口可能开启了更高完整性级别）" : $"有 {num} 个输入事件被系统吞掉：被控端不是管理员，点不动任务管理器/UAC 这类提权窗口");
				Log.Warn(text);
				conn.TryWrite(MessageType.ControlAck, new ControlAckMessage
				{
					Ok = false,
					Detail = text
				}.Serialize());
			}
		}
	}

	private void CodecWatchdog()
	{
		while (_running)
		{
			Thread.Sleep(1000);
			if (!_running || _codecOverride.HasValue || _switchInFlight)
			{
				continue;
			}
			IVideoEncoder encoder = _encoder;
			if (encoder != null && encoder.Codec == VideoCodec.H265)
			{
				long num = Interlocked.Read(ref _encoderStartedTicks);
				if (num != 0L && Environment.TickCount64 - num >= 4000 && Interlocked.Read(ref _lastPacketTicks) < num)
				{
					Log.Error("H.265 编码器 4 秒没有产出任何视频包，回退 H.264 并重建管道");
					_codecOverride = VideoCodec.H264;
					Interlocked.Exchange(ref _switchRequest, _monitorIndex);
				}
			}
		}
	}

	private void VideoWatchdogLoop()
	{
		int num = 0;
		long num2 = 0L;
		bool isAlive = default(bool);
		while (_running)
		{
			Thread.Sleep(400);
			if (!_running)
			{
				break;
			}
			try
			{
				long tickCount = Environment.TickCount64;
				if (tickCount - _lastPipeAuditTicks >= 2000)
				{
					_lastPipeAuditTicks = tickCount;
					if (!_switchInFlight)
					{
						AuditPipelines("看门狗2s");
						if (_encoder is H264Encoder { ProcessId: not 0, IsAlive: false } h264Encoder)
						{
							Log.Warn($"[管道体检] 当前管道 pid={h264Encoder.ProcessId} 已不存活（进程已退出），交给重建");
						}
					}
				}
				if (_switchInFlight || _monitorOff || _encoder == null)
				{
					continue;
				}
				if (_encoder is H264Encoder { KeyframeStarvedTicks: not 0L } h264Encoder2)
				{
					h264Encoder2.ClearKeyframeStarved();
					long tickCount2 = Environment.TickCount64;
					Log.Warn($"[视频自愈] 触发：控制端连催关键帧仍无 IDR（编码管道 pid={h264Encoder2.ProcessId}），开始受控重建");
					bool flag;
					try
					{
						RebuildPipeline(_monitorIndex);
						flag = WaitFrames(1500, 2);
					}
					catch (Exception ex)
					{
						flag = false;
						Log.Error("[视频自愈] FAIL：饿 IDR 受控重建失败：" + ex.Message);
					}
					Log.Ok($"[视频自愈] 饿 IDR 受控重建完成：结果={(flag ? "成功" : "失败")} 用时={Environment.TickCount64 - tickCount2}ms");
					if (!flag)
					{
						num++;
						num2 = Environment.TickCount64;
					}
					continue;
				}
				long num3 = Interlocked.Read(ref _lastPacketTicks);
				if (num3 == 0L)
				{
					continue;
				}
				long num4 = Environment.TickCount64 - num3;
				if (num4 < 2000)
				{
					if (num != 0 && (num2 == 0L || Environment.TickCount64 - num2 >= 2000))
					{
						num = 0;
						num2 = 0L;
					}
					continue;
				}
				long tickCount3 = Environment.TickCount64;
				DefaultInterpolatedStringHandler defaultInterpolatedStringHandler = new DefaultInterpolatedStringHandler(54, 2);
				defaultInterpolatedStringHandler.AppendLiteral("[视频自愈] 触发：");
				defaultInterpolatedStringHandler.AppendFormatted(num4);
				defaultInterpolatedStringHandler.AppendLiteral("ms 无新帧（会话仍在线、编码器进程 ");
				int num5;
				if (_encoder is H264Encoder h264Encoder3)
				{
					isAlive = h264Encoder3.IsAlive;
					num5 = 1;
				}
				else
				{
					num5 = 0;
				}
				defaultInterpolatedStringHandler.AppendFormatted((((uint)num5 & (isAlive ? 1u : 0u)) != 0) ? "在" : "已退出");
				defaultInterpolatedStringHandler.AppendLiteral(", 原因=视频通道不出帧），开始重建采集/编码管道");
				Log.Warn(defaultInterpolatedStringHandler.ToStringAndClear());
				_switchInFlight = true;
				bool flag2;
				long value;
				try
				{
					RebuildPipeline(_monitorIndex);
					flag2 = WaitFrames(2500, 3);
					value = Environment.TickCount64 - tickCount3;
				}
				finally
				{
					_switchInFlight = false;
				}
				if (flag2)
				{
					num = 0;
					Log.Ok($"[视频自愈] 完成：重建用时 {value}ms，管道已恢复出帧（画面继续，保帧未清）");
					Interlocked.Exchange(ref _lastPacketTicks, Environment.TickCount64);
					continue;
				}
				num++;
				num2 = Environment.TickCount64;
				Log.Error($"[视频自愈] 失败 {num}/{3}：重建后 {value}ms 内仍无新帧");
				if (num >= 3)
				{
					Log.Error($"[视频自愈] 连续 {num} 次失败，判定视频通道不可恢复，断开会话让控制端重连");
					try
					{
						SendControlAck(ControlAction.RestartVideo, ok: false, "画面中断，正在重连");
					}
					catch
					{
					}
					RequestStop();
					break;
				}
				Interlocked.Exchange(ref _lastPacketTicks, Environment.TickCount64);
			}
			catch (Exception ex2)
			{
				Log.Warn("[视频自愈] 看门狗异常：" + ex2.Message);
			}
		}
	}

	private void CaptureLoop()
	{
		ulong num = 0uL;
		long num2 = Environment.TickCount64;
		long num3 = 0L;
		long num4 = 0L;
		while (_running)
		{
			int num5 = Interlocked.Exchange(ref _switchRequest, -1);
			if (num5 >= 0)
			{
				if (_monitorOff)
				{
					Log.Warn("关屏状态下收到抓屏切换请求，已忽略（关屏期间重建会话必卡死）");
				}
				else
				{
					try
					{
						RebuildPipeline(num5);
						num = 0uL;
					}
					catch (Exception ex)
					{
						Log.Error("切换显示器失败：" + ex.Message);
					}
				}
			}
			int num6 = Interlocked.Exchange(ref _qualityFpsRequest, -1);
			if (num6 > 0)
			{
				int num7 = Math.Clamp(num6, 5, 240);
				int num8 = Interlocked.Exchange(ref _qualityBitrateRequest, 0);
				MonitorInfo monitorInfo = _monitors[_monitorIndex];
				int num9 = ((num8 > 0) ? num8 : ComputeBitrate(monitorInfo.Width, monitorInfo.Height, num7));
				int maxFps = _maxFps;
				if (num7 != _maxFps)
				{
					_maxFps = num7;
					Log.Info($"控制端请求帧率 {num7}fps");
				}
				if (_encoder is H264Encoder { IsGrabMode: not false } h264Encoder)
				{
					Stopwatch stopwatch = Stopwatch.StartNew();
					if (ApplyQualityWarm(num7, num9, out string detail))
					{
						string value = (detail.Contains("旧参数") ? "；请求未切成，旧档顶住" : string.Empty);
						Log.Ok($"[切档] 帧率 {maxFps}→{num7}fps 预热式切换完成：{detail}{value}（请求到切流 {stopwatch.ElapsedMilliseconds}ms，切换期无黑屏）");
					}
					else
					{
						Log.Warn($"[切档] 帧率 {maxFps}→{num7}fps 预热未成：{detail}，退回顺序切换");
						_switchInFlight = true;
						try
						{
							h264Encoder.TryUpdateQuality(num7, num9);
						}
						finally
						{
							_switchInFlight = false;
						}
						Log.Info($"[切档] 帧率 {num7}fps 顺序切换已提交（生效编码器 {h264Encoder.EffectiveFps}fps，请求 {num7}fps，总耗时 {stopwatch.ElapsedMilliseconds}ms）");
					}
				}
				else if (_encoder is H264Encoder h264Encoder2)
				{
					h264Encoder2.TryUpdateQuality(num7, num9);
				}
				else
				{
					_rebuildRequested = true;
				}
				num = 0uL;
			}
			if (_rebuildRequested)
			{
				_rebuildRequested = false;
				if (_monitorOff)
				{
					Log.Warn("关屏状态下需要重建管线，已推迟到点亮显示器之后");
				}
				else
				{
					try
					{
						RebuildPipeline(_monitorIndex);
						num = 0uL;
						Log.Ok("视频管线已按新参数重建");
					}
					catch (Exception ex2)
					{
						Log.Error("重建管线失败：" + ex2.Message);
					}
				}
			}
			long tickCount = Environment.TickCount64;
			long version = SecureDesktop.Version;
			if (version != _desktopVersion)
			{
				_desktopVersion = version;
				Log.Info("桌面变化（当前「" + SecureDesktop.CurrentName + "」），重建视频管线");
				_rebuildRequested = true;
				continue;
			}
			if (!_switchInFlight && tickCount - _lastGeometryCheck >= 2000)
			{
				_lastGeometryCheck = tickCount;
				try
				{
					List<MonitorInfo> list = Monitors.Enumerate();
					bool flag = list.Count != _monitors.Count;
					if (!flag && _monitorIndex < list.Count && _monitorIndex < _monitors.Count)
					{
						MonitorInfo monitorInfo2 = list[_monitorIndex];
						MonitorInfo monitorInfo3 = _monitors[_monitorIndex];
						flag = monitorInfo2.Width != monitorInfo3.Width || monitorInfo2.Height != monitorInfo3.Height || monitorInfo2.X != monitorInfo3.X || monitorInfo2.Y != monitorInfo3.Y;
						if (flag)
						{
							_monitors[_monitorIndex] = monitorInfo2;
							try
							{
								_injector?.SetMonitor(monitorInfo2);
							}
							catch
							{
							}
							Log.Info($"显示器分辨率变化：{monitorInfo3.Width}×{monitorInfo3.Height} → {monitorInfo2.Width}×{monitorInfo2.Height}");
						}
					}
					if (flag)
					{
						_monitors = list;
						_outputWidth = 0;
						_outputHeight = 0;
						_rebuildRequested = true;
						continue;
					}
				}
				catch
				{
				}
			}
			IScreenCapture capture = _capture;
			IVideoEncoder encoder = _encoder;
			if (encoder == null)
			{
				Thread.Sleep(20);
				continue;
			}
			if (capture == null)
			{
				Thread.Sleep(50);
			}
			else
			{
				long timestamp = Stopwatch.GetTimestamp();
				long timestamp2 = Stopwatch.GetTimestamp();
				ReadOnlySpan<byte> frame = capture.Capture();
				long num10 = Stopwatch.GetTimestamp() - timestamp2;
				_captureSumUs += (long)((double)num10 * 1000000.0 / (double)Stopwatch.Frequency);
				_captureSamples++;
				if (PerfTrace.Enabled)
				{
					_perfS1.Add(PerfTrace.Us(num10));
				}
				ulong num11 = SampleHash(frame);
				bool num12 = num11 != num;
				bool flag2 = Environment.TickCount64 - Interlocked.Read(ref _lastInputTicks) < 1500;
				if (num12 || flag2 || Environment.TickCount64 - Interlocked.Read(ref _lastPushTicks) >= 250)
				{
					try
					{
						long timestamp3 = Stopwatch.GetTimestamp();
						if (PerfTrace.Enabled)
						{
							PerfMarkEncodeStart();
						}
						encoder.PushFrame(capture.Bits, capture.Stride, capture.Width, capture.Height);
						long num13 = Stopwatch.GetTimestamp() - timestamp3;
						_encodeSumUs += (long)((double)num13 * 1000000.0 / (double)Stopwatch.Frequency);
						_encodeSamples++;
						Interlocked.Increment(ref _pushFrameCount);
						Interlocked.Exchange(ref _lastPushTicks, Environment.TickCount64);
					}
					catch (ObjectDisposedException)
					{
						break;
					}
				}
				num = num11;
				int num14 = Math.Max(5, _maxFps);
				double num15 = 1.0 / (double)num14;
				double num16 = (double)(Stopwatch.GetTimestamp() - timestamp) / (double)Stopwatch.Frequency;
				double num17 = num15 - num16;
				if (num17 > 0.003)
				{
					Thread.Sleep((int)(num17 * 1000.0));
				}
				else if (num17 > 0.0)
				{
					Thread.SpinWait(300);
				}
			}
			long tickCount2 = Environment.TickCount64;
			if (tickCount2 - _hbTicks >= 3000)
			{
				long num18 = Interlocked.Read(ref _framesSent);
				string value2 = ((_capture == null) ? "DXGI" : ((_capture is GdiCaptureSource) ? "GDI" : "其它"));
				string value3 = ((!_lastCapturePathMeasurable) ? "进程内不可测" : ((_lastCaptureSamples > 0) ? $"{_lastCaptureUs} μs" : "无样本"));
				string value4 = ((!_lastEncodePathMeasurable) ? "进程内不可测" : ((_lastEncodeSamples > 0) ? $"{_lastEncodeUs} μs" : "无样本"));
				Log.Info($"[心跳] 抓屏={value2} 3秒出帧={num18 - _hbFrames} 采集={value3} 编码={value4} 在途={_lastQueuedFrames} 输入桌面={SecureDesktop.CurrentName} 线程桌面={SecureDesktop.ThreadName()}");
				_hbTicks = tickCount2;
				_hbFrames = num18;
			}
			if (tickCount2 - num2 < 1000)
			{
				continue;
			}
			if (!SecureDesktop.IsSecure && _capture is GdiCaptureSource && _gdiHealAttempts < 40 && tickCount2 - Interlocked.Read(ref _lastGdiHealTicks) > 6000)
			{
				Interlocked.Exchange(ref _lastGdiHealTicks, tickCount2);
				if (((_monitorIndex >= 0 && _monitorIndex < _monitors.Count) ? DxgiOutputs.Resolve(_ffmpegPath, _monitors[_monitorIndex]) : (-1)) >= 0)
				{
					_gdiHealAttempts++;
					Log.Warn($"当前是 GDI 抓屏（约 29fps），DXGI 已可用，尝试重建第 {_gdiHealAttempts} 次");
					Interlocked.Exchange(ref _switchRequest, _monitorIndex);
				}
			}
			long num19 = Interlocked.Read(ref _framesSent);
			long num20 = _conn?.BytesSent ?? 0;
			double num21 = Math.Max(0.001, (double)(tickCount2 - num2) / 1000.0);
			int fps = (int)((double)(num19 - num3) / num21);
			bool flag3 = _capture != null;
			int num22 = (int)((_captureSamples > 0) ? (_captureSumUs / _captureSamples) : 0);
			int num23 = (int)((_encodeSamples > 0) ? (_encodeSumUs / _encodeSamples) : 0);
			long num24 = Math.Max(0L, Interlocked.Read(ref _pushFrameCount) - num19);
			StatsMessage statsMessage = default(StatsMessage);
			statsMessage.Fps = fps;
			statsMessage.BitrateKbps = (int)((double)((num20 - num4) * 8) / 1000.0 / num21);
			statsMessage.CaptureUs = num22;
			statsMessage.EncodeUs = num23;
			statsMessage.QueuedFrames = (int)Math.Min(65535L, num24);
			StatsMessage statsMessage2 = statsMessage;
			if (PerfTrace.Enabled)
			{
				PerfRing.Stat stat = _perfS1.TakeWindow();
				PerfRing.Stat stat2 = _perfS2.TakeWindow();
				int value5 = (int)Interlocked.Exchange(ref _perfS2Lost, 0L);
				string value6 = ((_capture == null) ? "DXGI" : ((_capture is GdiCaptureSource) ? "GDI" : "其它"));
				Log.Info($"[分段] 端=被控端 窗口={num21:F1}s 抓屏={value6} S1采集={stat.Text}us 样本={stat.Count} S2编码={stat2.Text}us 样本={stat2.Count} 配对失败={value5} 在途={num24}");
			}
			_conn?.TryWrite(MessageType.Stats, statsMessage2.Serialize());
			_lastCaptureUs = num22;
			_lastEncodeUs = num23;
			_lastQueuedFrames = (int)Math.Min(65535L, num24);
			_lastCapturePathMeasurable = flag3;
			_lastEncodePathMeasurable = flag3;
			_lastCaptureSamples = _captureSamples;
			_lastEncodeSamples = _encodeSamples;
			_captureSumUs = 0L;
			_captureSamples = 0;
			_encodeSumUs = 0L;
			_encodeSamples = 0;
			num3 = num19;
			num4 = num20;
			num2 = tickCount2;
		}
	}

	private void OpenSessionDiag()
	{
		try
		{
			string root = null;
			try
			{
				if (Directory.Exists("E:\\Agent"))
				{
					root = "E:\\Agent\\diag";
				}
			}
			catch
			{
				root = null;
			}
			_diag = SessionDiag.Open("agent", root) ?? SessionDiag.Open("agent");
			SessionDiag.Current = _diag;
			string text = _diag?.Path;
			if (text != null)
			{
				Log.Info("[诊断] 会话排障日志：" + text);
				_diag.Note($"[会话] 起始 模式表兜底=fps {_options.Fps} 允许关屏={_options.AllowMonitorPower} ffmpeg={_ffmpegPath ?? "未知"} 显示器数={_monitors.Count}");
			}
			else
			{
				Log.Warn("[诊断] 会话排障日志打不开（E:\\Agent 与 exe 目录都不可写），远控功能不受影响");
			}
		}
		catch (Exception ex)
		{
			Log.Warn("[诊断] 打开会话日志失败：" + ex.Message);
		}
	}

	private void StartDiagSampling()
	{
		if (_diag == null || _diagThread != null)
		{
			return;
		}
		_diagRunning = true;
		_diagLastTicks = Environment.TickCount64;
		_diagLastFrames = Interlocked.Read(ref _framesSent);
		_diagLastPushed = Interlocked.Read(ref _pushFrameCount);
		_diagLastBytes = _conn?.BytesSent ?? 0;
		_diagThread = new Thread((ThreadStart)delegate
		{
			while (_diagRunning && _running)
			{
				try
				{
					Thread.Sleep(200);
					SessionDiag diag = _diag;
					if (!_diagRunning || diag == null)
					{
						break;
					}
					long tickCount = Environment.TickCount64;
					long num = Interlocked.Read(ref _framesSent);
					long num2 = Interlocked.Read(ref _pushFrameCount);
					long num3 = _conn?.BytesSent ?? 0;
					double num4 = Math.Max(0.001, (double)(tickCount - _diagLastTicks) / 1000.0);
					int value = (int)((double)(num - _diagLastFrames) / num4);
					int value2 = (int)((double)(num2 - _diagLastPushed) / num4);
					long num5 = (long)((double)(num3 - _diagLastBytes) / num4);
					long value3 = Math.Max(0L, num2 - num);
					string value4 = ((_capture == null) ? "ffmpeg(DXGI/gdigrab 进程内)" : ((_capture is GdiCaptureSource) ? "GDI(.NET BitBlt)" : "其它"));
					string value5 = ((_encoder is H264Encoder h264Encoder) ? $"{h264Encoder.Name}/{(h264Encoder.EffectiveTrueColor ? "4:4:4" : "nv12")}/{h264Encoder.EffectiveFps}fps" : "无");
					diag.Sample($"[采样] 采集≈{value2}fps 编码={value}fps 发送={num5 / 1024}KB/s 在途={value3} 抓屏={value4} 编码器={value5} 请求={_maxFps}fps");
					_diagLastFrames = num;
					_diagLastPushed = num2;
					_diagLastBytes = num3;
					_diagLastTicks = tickCount;
				}
				catch
				{
				}
			}
		})
		{
			IsBackground = true,
			Name = "session-diag"
		};
		_diagThread.Start();
	}

	private void CloseSessionDiag(string why)
	{
		try
		{
			_diagRunning = false;
			SessionDiag diag = _diag;
			if (diag == null)
			{
				return;
			}
			double avgFps = 0.0;
			try
			{
				long num = Interlocked.Read(ref _encoderStartedTicks);
				if (num > 0)
				{
					double num2 = Math.Max(1.0, (double)(Environment.TickCount64 - num) / 1000.0);
					avgFps = (double)Interlocked.Read(ref _framesSent) / num2;
				}
			}
			catch
			{
			}
			string value = ((_encoder is H264Encoder h264Encoder) ? $"{h264Encoder.Name}/{h264Encoder.EffectiveFps}fps" : "无管道");
			diag.Summarize(avgFps, $"结束原因={why} 编码器={value} 请求fps={_maxFps} 真彩={_trueColor}");
			diag.Dispose();
			_diag = null;
			if (SessionDiag.Current == diag)
			{
				SessionDiag.Current = null;
			}
		}
		catch
		{
		}
	}

	private void CaptureLoopGuarded()
	{
		while (_running)
		{
			try
			{
				CaptureLoop();
				break;
			}
			catch (Exception ex)
			{
				Log.Error("抓屏线程异常，3 秒后重建：" + ex.GetType().Name + " " + ex.Message);
				try
				{
					_encoder?.Dispose();
				}
				catch
				{
				}
				try
				{
					_capture?.Dispose();
				}
				catch
				{
				}
				_encoder = null;
				_capture = null;
				ResetStatsCounters();
				Thread.Sleep(3000);
			}
		}
	}

	private static ulong SampleHash(ReadOnlySpan<byte> frame)
	{
		ulong num = 1469598103934665603uL;
		for (int i = 0; i + 4 <= frame.Length; i += 32)
		{
			num ^= BinaryPrimitives.ReadUInt32LittleEndian(frame.Slice(i, 4));
			num *= 1099511628211L;
		}
		return num;
	}

	private void ReceiveLoop()
	{
		FramedConnection conn = _conn;
		if (conn == null)
		{
			return;
		}
		Interlocked.Exchange(ref _lastLinkTicks, Environment.TickCount64);
		MessageBuffer messageBuffer = new MessageBuffer();
		while (_running)
		{
			try
			{
				if (!conn.TryRead(messageBuffer))
				{
					break;
				}
			}
			catch (ProtocolException ex)
			{
				Log.Warn("读取中断：" + ex.Message);
				break;
			}
			catch (Exception ex2)
			{
				Log.Warn("读取异常，按断线处理：" + ex2.Message);
				break;
			}
			Interlocked.Exchange(ref _lastLinkTicks, Environment.TickCount64);
			switch (messageBuffer.Type)
			{
			case MessageType.InputMouse:
			{
				Interlocked.Exchange(ref _lastInputTicks, Environment.TickCount64);
				MouseEvent mouseEvent = MouseEvent.Parse(messageBuffer.Span);
				TrackMouse(mouseEvent);
				_dispatcher?.EnqueueMouse(mouseEvent, mouseEvent.Seq, mouseEvent.ClientTicksMs, delegate(uint s, long t)
				{
					EchoInput(conn, s, t);
				});
				KeepMonitorOff();
				break;
			}
			case MessageType.InputKey:
			{
				Interlocked.Exchange(ref _lastInputTicks, Environment.TickCount64);
				KeyEvent keyEvent = KeyEvent.Parse(messageBuffer.Span);
				TrackKey(keyEvent);
				_dispatcher?.EnqueueKey(keyEvent, keyEvent.Seq, keyEvent.ClientTicksMs, delegate(uint s, long t)
				{
					EchoInput(conn, s, t);
				});
				KeepMonitorOff();
				break;
			}
			case MessageType.Ping:
				if (messageBuffer.Span.Length >= 8)
				{
					long num3 = BinaryPrimitives.ReadInt64LittleEndian(messageBuffer.Span) - Environment.TickCount64;
					if (!_clockAligned || Math.Abs(num3 - _clockOffsetMs) < 200)
					{
						_clockOffsetMs = num3;
						_clockAligned = true;
					}
				}
				conn.TryWrite(MessageType.Pong, messageBuffer.Span);
				break;
			case MessageType.RequestKeyframe:
				_encoder?.RequestKeyframe();
				break;
			case MessageType.SelectMonitor:
			{
				SpanReader spanReader = new SpanReader(messageBuffer.Span);
				Interlocked.Exchange(ref _switchRequest, spanReader.I32());
				break;
			}
			case MessageType.SetQuality:
			{
				SetQualityMessage setQualityMessage = SetQualityMessage.Parse(messageBuffer.Span);
				Interlocked.Exchange(ref _qualityBitrateRequest, setQualityMessage.BitrateKbps);
				Interlocked.Exchange(ref _qualityFpsRequest, setQualityMessage.Fps);
				if (setQualityMessage.TrueColor && _ffmpegPath != null && !H264Encoder.HardwareSupportsTrueColor(_ffmpegPath, PlanCodec() == VideoCodec.H265))
				{
					if (_trueColor)
					{
						_trueColor = false;
						_rebuildRequested = true;
					}
					SendControlAck(ControlAction.RestartVideo, ok: false, "这台被控端的显卡不支持 4:4:4 硬件编码，已保持 4:2:0");
				}
				else if (setQualityMessage.TrueColor != _trueColor)
				{
					_trueColor = setQualityMessage.TrueColor;
					_rebuildRequested = true;
					Log.Ok("真彩 4:4:4：" + (_trueColor ? "开（色度不抽样）" : "关（4:2:0）"));
				}
				break;
			}
			case MessageType.SetOutputSize:
			{
				SetOutputSizeMessage setOutputSizeMessage = SetOutputSizeMessage.Parse(messageBuffer.Span);
				int num = setOutputSizeMessage.Width & -2;
				int num2 = setOutputSizeMessage.Height & -2;
				if (num <= 0 || num2 <= 0)
				{
					if (_encodeLocked || _outputWidth != 0 || _outputHeight != 0)
					{
						_encodeLocked = false;
						_outputWidth = 0;
						_outputHeight = 0;
						_rebuildRequested = true;
						Log.Info("[尺寸] 编码解锁：跟随显示器真实尺寸（收到 SetOutputSize 0×0）");
					}
					break;
				}
				Log.Error($"[尺寸] FAIL：拒绝 SetOutputSize {num}×{num2} —— 编码尺寸只认屏实际像素（当前锁定={_encodeLocked} 锁定档={_encodeLockW}×{_encodeLockH}，虚拟屏={VirtualScreen.Active}）" + "；要改分辨率请发 SetDisplayMode（真改显示模式）");
				SessionDiag.Current?.FailTier($"拒绝缩放 {num}×{num2}");
				break;
			}
			case MessageType.SetDisplayMode:
			{
				DisplayModeMessage modeReq = DisplayModeMessage.Parse(messageBuffer.Span);
				ThreadPool.QueueUserWorkItem(delegate
				{
					ApplyDisplayMode(modeReq);
				});
				break;
			}
			case MessageType.Gamepad:
				Interlocked.Exchange(ref _lastInputTicks, Environment.TickCount64);
				_gamepad?.Apply(GamepadState.Parse(messageBuffer.Span));
				break;
			case MessageType.FileXfer:
				_fileServe?.Handle(messageBuffer.Span);
				break;
			case MessageType.Control:
				HandleControl(ControlMessage.Parse(messageBuffer.Span));
				break;
			case MessageType.QueryDisplay:
				ReplyDisplayInfo();
				break;
			case MessageType.Clipboard:
				NativeClipboard.SetText(_lastClipboard = ClipboardPayload.Parse(messageBuffer.Span));
				break;
			case MessageType.Bye:
				Log.Info("客户端主动断开");
				_running = false;
				break;
			}
		}
		_running = false;
	}

	private void ApplyDisplayMode(DisplayModeMessage req)
	{
		bool num = req.Width > 0 && req.Height > 0;
		int num2 = req.Width & -2;
		int num3 = req.Height & -2;
		int fps = Math.Max(30, _options.Fps);
		int num4 = _nativeSnapshot?.NativeW ?? 0;
		int num5 = _nativeSnapshot?.NativeH ?? 0;
		if ((num4 <= 0 || num5 <= 0) && _monitors.Count > 0)
		{
			MonitorInfo monitorInfo = _monitors[Math.Clamp(_monitorIndex, 0, _monitors.Count - 1)];
			num4 = monitorInfo.Width;
			num5 = monitorInfo.Height;
		}
		bool flag = num && num4 > 0 && num5 > 0 && num2 == num4 && num3 == num5;
		bool flag2 = num && !flag;
		Stopwatch stopwatch = Stopwatch.StartNew();
		SessionDiag.Current?.Cut($"[切档] 请求={req.Width}×{req.Height} 跟随={req.Follow} 虚拟屏={VirtualScreen.Active} 物理原生={num4}×{num5} 控制端数={DisplaySessionState.Count} 判定={(flag2 ? "走虚拟屏" : "回物理屏")}");
		_switchInFlight = true;
		Monitor.Enter(_pipelineGate);
		try
		{
			H264Encoder h264Encoder = _encoder as H264Encoder;
			string value = $"请求fps={_maxFps} 屏刷新={_modeRefreshHz}Hz 切换前编码器={((h264Encoder != null) ? (h264Encoder.EffectiveFps + "fps") : "无管道")}";
			StopPipelineForModeSwitch();
			string detail = string.Empty;
			bool flag3;
			bool flag4;
			if (flag2)
			{
				if (VirtualScreen.Active)
				{
					flag3 = VirtualScreen.ApplyActiveMode(num2, num3, fps, out detail);
				}
				else
				{
					flag3 = VirtualScreen.TryEnter(num2, num3, fps, out detail);
					if (flag3)
					{
						PowerControl.SetScreenOff(off: true);
						Log.Info($"[超级屏] 已自动切换到超级屏（原因：所选档 {num2}×{num3} 非物理原生 {num4}×{num5}）" + "→ 物理屏保持无信号（等价于自动打开「关闭屏幕」）");
						SendControlAck(ControlAction.MonitorOff, ok: true, $"已自动切换到超级屏（原因：所选档 {num2}×{num3} 非物理原生 {num4}×{num5}）");
					}
					else
					{
						Log.Error($"[切档] FAIL：进虚拟屏失败（{num2}×{num3}）：{detail}（{value}）");
						SessionDiag.Current?.FailTier($"切档 {num2}×{num3}");
					}
				}
				int lastModeWidth = VirtualScreen.LastModeWidth;
				int lastModeHeight = VirtualScreen.LastModeHeight;
				flag4 = flag3 && lastModeWidth == num2 && lastModeHeight == num3;
				if (flag3 && !flag4)
				{
					Log.Error($"[切档] FAIL：请求 {num2}×{num3}，实际 {lastModeWidth}×{lastModeHeight} —— {VirtualScreen.LastModeNote}" + "；保持虚拟屏与物理屏关闭，不还原物理屏，重试一次");
					Thread.Sleep(300);
					flag3 = (VirtualScreen.Active ? VirtualScreen.ApplyActiveMode(num2, num3, fps, out detail) : VirtualScreen.TryEnter(num2, num3, fps, out detail));
					lastModeWidth = VirtualScreen.LastModeWidth;
					lastModeHeight = VirtualScreen.LastModeHeight;
					flag4 = flag3 && lastModeWidth == num2 && lastModeHeight == num3;
					SessionDiag.Current?.Note($"[切档] 重试后 设模式 rc={VirtualScreen.LastSubmitRc} 读回={VirtualScreen.LastModeReadback} 模式存在={(VirtualScreen.LastModeExisted ? "是" : "否")}");
				}
				if (flag3 && lastModeWidth > 0 && lastModeHeight > 0)
				{
					_encodeLocked = true;
					_encodeLockW = lastModeWidth;
					_encodeLockH = lastModeHeight;
					_outputWidth = 0;
					_outputHeight = 0;
					if (VirtualScreen.LastModeHz > 0)
					{
						_modeRefreshHz = VirtualScreen.LastModeHz;
					}
					DisplaySessionState.SavePreference(lastModeWidth, lastModeHeight, req.Follow, _nativeSnapshot);
					SessionDiag.Current?.Cut($"[切档] 请求 {num2}×{num3} → 模式存在={(VirtualScreen.LastModeExisted ? "是" : "否")} → 设模式 rc={VirtualScreen.LastSubmitRc} → 读回 {VirtualScreen.LastModeReadback} → 拓扑只留 {VirtualScreen.VirtualDeviceName}（物理屏 inactive） → 编码 {lastModeWidth}×{lastModeHeight} → 结果={(flag4 ? "成功" : ("FAIL：" + VirtualScreen.LastModeNote))}");
					if (VirtualScreen.LastModeEnsureNote.Length > 0)
					{
						SessionDiag.Current?.Note("[补档] " + VirtualScreen.LastModeEnsureNote);
					}
					detail = (flag4 ? $"已切到 {lastModeWidth}×{lastModeHeight}@{VirtualScreen.LastModeHz}Hz（虚拟屏 {VirtualScreen.VirtualDeviceName}，物理屏已关）" : $"请求 {num2}×{num3} 未落下，实际 {lastModeWidth}×{lastModeHeight}（{VirtualScreen.LastModeNote}）；物理屏保持关闭");
				}
				else if (flag3)
				{
					flag3 = false;
					flag4 = false;
					detail = "设模式成功但读回失败（" + VirtualScreen.LastModeReadback + "），按失败上报";
				}
				else
				{
					flag4 = false;
				}
			}
			else
			{
				if (VirtualScreen.Active)
				{
					Log.Info($"[跟随] 切回物理原生（{num4}×{num5}）→ 退出虚拟屏、物理屏接回");
					flag3 = VirtualScreen.TryExit(out detail);
					if (flag3)
					{
						PowerControl.SetScreenOff(off: false);
						SendControlAck(ControlAction.MonitorOff, ok: false, "已自动还原物理屏（切回原生/跟随被控端）");
						Log.Info("[超级屏] 已自动还原物理屏（切回原生/跟随被控端）");
					}
				}
				else
				{
					flag3 = num4 <= 0 || num5 <= 0 || VirtualScreen.RestorePhysicalToNative(num4, num5, out detail);
					if (!flag3)
					{
						Log.Warn("[切档] 物理屏拉回原生失败：" + detail);
					}
				}
				ResetEncodeLockToPhysical();
				DisplaySessionState.ClearPreference();
				flag4 = true;
				detail = (flag3 ? $"已回到物理屏原生 {num4}×{num5}" : ("回原生失败：" + detail));
			}
			if (flag3)
			{
				WaitForMonitorsReady(flag2 ? 350 : 700);
			}
			try
			{
				List<MonitorInfo> list = Monitors.Enumerate();
				if (list.Count > 0)
				{
					_monitors = list;
					int num6 = (flag2 ? _monitors.FindIndex((MonitorInfo m) => VirtualScreen.VirtualDeviceName != null && string.Equals(m.Name, VirtualScreen.VirtualDeviceName, StringComparison.OrdinalIgnoreCase)) : _monitors.FindIndex((MonitorInfo m) => m.Primary));
					if (num6 >= 0)
					{
						_monitorIndex = num6;
					}
				}
			}
			catch
			{
			}
			DxgiOutputs.Reset();
			if (flag3)
			{
				_rebuildRequested = false;
				try
				{
					RebuildPipeline(_monitorIndex);
					if (_encoder is H264Encoder h264Encoder2)
					{
						SessionDiag.Current?.Note($"[切档] 抓屏后端={h264Encoder2.Name} gdi={h264Encoder2.IsGdi} 起流={h264Encoder2.EffectiveFps}fps（请求 {h264Encoder2.Params.Fps}） 色度={(h264Encoder2.EffectiveTrueColor ? "4:4:4" : "nv12")} 通道={h264Encoder2.ScalePath}");
					}
				}
				catch (Exception ex)
				{
					flag3 = false;
					flag4 = false;
					Log.Error($"[切档] FAIL：{num2}×{num3} 建屏后重建管线失败：{ex.Message}（{value}）");
					detail = "建屏后管线起不来：" + ex.Message;
					SessionDiag.Current?.FailTier($"管线 {num2}×{num3}");
					try
					{
						RebuildPipeline(_monitorIndex);
						flag3 = true;
					}
					catch (Exception ex2)
					{
						Log.Error($"[切档] FAIL 二次重建仍失败：{ex2.Message}；退回物理屏以避免黑屏（{value}）");
						if (VirtualScreen.Active && VirtualScreen.TryExit(out string detail2))
						{
							PowerControl.SetScreenOff(off: false);
							ResetEncodeLockToPhysical();
							_rebuildRequested = true;
							detail = detail + "；已退回物理屏（" + detail2 + "）";
						}
						else
						{
							ResetEncodeLockToPhysical();
							_rebuildRequested = true;
						}
					}
				}
			}
			else
			{
				ResetEncodeLockToPhysical();
				_rebuildRequested = true;
			}
			bool flag5 = flag3 && flag4;
			Log.Ok($"[切档] 分辨率 {req.Width}×{req.Height} → 用时 {stopwatch.ElapsedMilliseconds}ms （切换前管道={h264Encoder?.Name ?? "无"}，结果={(flag5 ? "成功" : "失败")}{(flag4 ? string.Empty : $"，实际 {VirtualScreen.LastModeWidth}×{VirtualScreen.LastModeHeight}")}{(flag2 ? $"，编码锁定 {_encodeLockW}×{_encodeLockH}，物理屏=关闭" : string.Empty)}，{value}）");
			SendControlAck(ControlAction.DisplayMode, flag5, detail);
			ReplyDisplayInfo();
		}
		finally
		{
			_switchInFlight = false;
			Monitor.Exit(_pipelineGate);
		}
	}

	private void ResetEncodeLockToPhysical()
	{
		_encodeLocked = false;
		_encodeLockW = 0;
		_encodeLockH = 0;
		_outputWidth = 0;
		_outputHeight = 0;
		_modeRefreshHz = _nativeSnapshot?.NativeRefreshHz ?? 0;
	}

	private void HandleControl(ControlMessage message)
	{
		bool flag;
		string detail;
		switch (message.Action)
		{
		case ControlAction.MonitorOff:
		{
			if (!_options.AllowMonitorPower)
			{
				flag = false;
				detail = "被控端已禁用显示器控制";
				break;
			}
			int num = ((_monitors.Count > 0 && _monitorIndex >= 0 && _monitorIndex < _monitors.Count) ? _monitors[_monitorIndex].Width : 0);
			int num2 = ((_monitors.Count > 0 && _monitorIndex >= 0 && _monitorIndex < _monitors.Count) ? _monitors[_monitorIndex].Height : 0);
			if (num <= 0 || num2 <= 0)
			{
				(int, int) tuple = VirtualScreen.CurrentMode();
				int num3;
				if (tuple.Item1 > 0)
				{
					(num3, _) = tuple;
				}
				else
				{
					num3 = 1920;
				}
				num = num3;
				num2 = ((tuple.Item2 > 0) ? tuple.Item2 : 1080);
				Log.Warn($"关闭屏幕：没有读到当前屏尺寸，退回超级屏模式 {num}×{num2}");
			}
			string reason;
			ResolutionGateResult resolutionGateResult = ResolutionGate.Classify(num, num2, _nativeSnapshot, VirtualScreen.Active, out reason);
			NativeSnapshot nativeSnapshot = _nativeSnapshot;
			string value = (((object)nativeSnapshot == null) ? "unknown" : $"{nativeSnapshot.NativeW}×{nativeSnapshot.NativeH}");
			string value2 = ((resolutionGateResult == ResolutionGateResult.VirtualRequired) ? "VirtualRequired" : $"VirtualRequired(覆盖{resolutionGateResult})");
			Log.Info($"[门控] native={value} target={num}×{num2} virtualActive={VirtualScreen.Active} gate={value2} path=TryEnter device={nativeSnapshot?.DeviceName ?? "unknown"} refresh={nativeSnapshot?.NativeRefreshHz ?? 0} elapsedMs=0 reason={reason}(关屏强制虚拟屏)");
			Log.Info($"关闭屏幕：准备进入超级屏 {num}×{num2}@{_options.Fps}");
			if (VirtualScreen.TryEnter(num, num2, _options.Fps, out string detail4))
			{
				SendControlAck(message.Action, ok: true, "已切到超级屏：" + detail4);
				Log.Info($"系统控制：{message.Action} → 超级屏：{detail4}");
				PowerControl.SetScreenOff(off: true);
				_monitorOff = false;
				_monitors = Monitors.Enumerate();
				if (_monitors.Count > 0)
				{
					int num4 = _monitors.FindIndex((MonitorInfo m) => m.Primary);
					_monitorIndex = ((num4 >= 0) ? num4 : 0);
				}
				DxgiOutputs.Reset();
				_rebuildRequested = true;
				StartDisplayOffWatchdog();
			}
			else
			{
				Log.Warn("关闭屏幕失败：超级屏没进去（" + detail4 + "），不退回熄屏");
				SendControlAck(message.Action, ok: false, "超级屏没进去：" + detail4);
			}
			return;
		}
		case ControlAction.MonitorOn:
			if (!_options.AllowMonitorPower)
			{
				flag = false;
				detail = "被控端已禁用显示器控制";
				break;
			}
			if (VirtualScreen.Active)
			{
				VirtualScreen.TryExit(out string detail3);
				SendControlAck(message.Action, ok: true, detail3);
				Log.Info($"系统控制：{message.Action} → 退出虚拟屏：{detail3}");
				PowerControl.SetScreenOff(off: false);
				_monitorOff = false;
				_monitors = Monitors.Enumerate();
				if (_monitors.Count > 0 && _monitorIndex >= _monitors.Count)
				{
					_monitorIndex = 0;
				}
				DxgiOutputs.Reset();
				_rebuildRequested = true;
				return;
			}
			SendControlAck(message.Action, ok: true, "正在点亮显示器");
			flag = PowerControl.MonitorOn(out detail);
			_monitorOff = false;
			PowerControl.SetScreenOff(off: false);
			if (!flag)
			{
				break;
			}
			Log.Info($"系统控制：{message.Action} → {detail}（保持抓屏会话）");
			return;
		case ControlAction.DisplayScale:
			flag = DpiReading.RefuseSet(message.Value, out detail);
			Log.Warn($"系统控制：{message.Action} {message.Value}% → 拒绝：{detail}");
			break;
		case ControlAction.MuteOn:
		case ControlAction.MuteOff:
			if (!_options.AllowMute)
			{
				flag = false;
				detail = "被控端已禁用音频控制";
			}
			else
			{
				flag = AudioControl.SetMute(message.Action == ControlAction.MuteOn, out detail);
				AudioSessionHook.SetMuted(message.Action == ControlAction.MuteOn);
			}
			break;
		case ControlAction.LockSession:
			flag = PowerControl.LockSession(out detail);
			break;
		case ControlAction.RestartVideo:
			if (_monitorOff && !VirtualScreen.Active)
			{
				flag = false;
				detail = "熄屏期间不能重建抓屏（会死锁），请先关闭「关闭显示屏」";
			}
			else
			{
				_rebuildRequested = true;
				flag = true;
				detail = "正在重建视频管线";
			}
			break;
		case ControlAction.QuitAgent:
			if (!_options.AllowRemoteQuit)
			{
				flag = false;
				detail = "被控端已禁用远程退出";
				break;
			}
			SendControlAck(message.Action, ok: true, "被控端即将退出");
			Log.Warn("控制端请求结束被控端进程：" + _remote);
			_running = false;
			PowerControl.QuitSelf(delegate
			{
				try
				{
					_encoder?.Dispose();
				}
				catch
				{
				}
				_fileServe?.CloseAll();
			});
			return;
		case ControlAction.InstallUpdate:
		{
			if (!SelfUpdater.TryBegin(_options, out string detail2))
			{
				flag = false;
				detail = detail2;
				break;
			}
			SendControlAck(message.Action, ok: true, detail2);
			Log.Warn("自更新：" + detail2);
			_running = false;
			_ = _options;
			Task.Run(async delegate
			{
				await Task.Delay(400);
				try
				{
					_encoder?.Dispose();
				}
				catch
				{
				}
				_fileServe?.CloseAll();
				PowerControl.QuitSelf(delegate
				{
				});
			});
			return;
		}
		default:
			flag = false;
			detail = $"不支持的控制动作：{message.Action}";
			break;
		}
		SendControlAck(message.Action, flag, detail);
		if (!flag)
		{
			Log.Warn($"系统控制失败（{message.Action}）：{detail}");
		}
		else
		{
			Log.Info($"系统控制：{message.Action} → {detail}");
		}
	}

	private void ReplyDisplayInfo()
	{
		List<MonitorInfo> list;
		try
		{
			list = Monitors.Enumerate();
			if (list.Count == 0)
			{
				list = _monitors;
			}
		}
		catch
		{
			list = _monitors;
		}
		int val = ((list.Count == 0) ? (-1) : Math.Clamp(_monitorIndex, 0, list.Count - 1));
		foreach (MonitorInfo item in list)
		{
			string text = ((item.ScalePercent > 0) ? $"[DPI] {item.Name} 实读 scale={item.ScalePercent}%（每屏 DPI={item.Dpi}，来源=GetDpiForMonitor/注册表）" : ("[DPI] FAIL：" + item.Name + " 缩放读不到"));
			Log.Info(text);
			SessionDiag.Current?.Note(text);
		}
		_conn?.TryWrite(MessageType.DisplayInfo, new DisplayInfoMessage
		{
			ActiveMonitor = Math.Max(val, 0),
			Monitors = list
		}.Serialize());
	}

	private string EncoderSummary(H264Encoder encoder)
	{
		string value = ((_capture is GdiCaptureSource) ? "GDI 抓屏（约 29fps 上限）" : "DXGI 抓屏（GPU 内）");
		string value2 = (encoder.EffectiveTrueColor ? "4:4:4" : "4:2:0");
		string text = string.Empty;
		if (!encoder.EffectiveTrueColor && encoder.ChromaNote != null)
		{
			text = text + "（" + encoder.ChromaNote + "）";
		}
		if (encoder.EffectiveFps > 0 && encoder.EffectiveFps < encoder.Params.Fps)
		{
			text += $"（帧率按实测可持续值 {encoder.EffectiveFps}fps，请求 {encoder.Params.Fps}fps）";
		}
		return $"{encoder.Name}{(encoder.IsSoftwareEncoder ? "（软件编码）" : "（硬件编码）")} · {value2} · {value}" + ((encoder.ScalePath.Length > 0) ? (" · " + encoder.ScalePath) : string.Empty) + text;
	}

	private void SendControlAck(ControlAction action, bool ok, string detail)
	{
		_conn?.TryWrite(MessageType.ControlAck, new ControlAckMessage
		{
			Action = action,
			Ok = ok,
			Detail = detail
		}.Serialize());
	}

	private static void EchoInput(FramedConnection conn, uint seq, long clientTicksMs)
	{
		if (seq != 0)
		{
			SpanWriter spanWriter = new SpanWriter(12);
			spanWriter.U32(seq);
			spanWriter.I64(clientTicksMs);
			conn.TryWrite(MessageType.InputEcho, spanWriter.Span);
		}
	}

	private void StartDisplayOffWatchdog()
	{
		if (Interlocked.CompareExchange(ref _displayOffWatchdog, 1, 0) != 0)
		{
			return;
		}
		Thread thread = new Thread((ThreadStart)delegate
		{
			try
			{
				long num = Interlocked.Read(ref _framesSent);
				Thread.Sleep(3500);
				long num2 = Interlocked.Read(ref _framesSent) - num;
				if (num2 < 5 && !VirtualScreen.Confirmed)
				{
					Log.Warn($"关屏兜底看门狗：关屏后 3.5 秒只出 {num2} 帧，这台机器关屏即停帧，自动点亮显示器并重建抓屏");
					PowerControl.MonitorOn(out string _);
					PowerControl.SetScreenOff(off: false);
					_monitorOff = false;
					Thread.Sleep(800);
					Interlocked.Exchange(ref _switchRequest, _monitorIndex);
				}
			}
			catch
			{
			}
			finally
			{
				Interlocked.Exchange(ref _displayOffWatchdog, 0);
			}
		});
		thread.IsBackground = true;
		thread.Name = "displayoff-watchdog";
		thread.Start();
	}

	private void KeepMonitorOff()
	{
		if (_monitorOff)
		{
			long tickCount = Environment.TickCount64;
			if (tickCount - _lastMonitorOffResend >= 1500)
			{
				_lastMonitorOffResend = tickCount;
				PowerControl.MonitorOff(out string _);
			}
		}
	}

	private void TrackMouse(MouseEvent mouse)
	{
		bool flag = mouse.Action == MouseAction.Down;
		bool flag2 = mouse.Action == MouseAction.Up;
		if (!flag && !flag2)
		{
			return;
		}
		long tickCount = Environment.TickCount64;
		switch (mouse.Button)
		{
		case MouseButton.Left:
			_leftDown = flag;
			if (flag)
			{
				_leftDownAt = tickCount;
			}
			break;
		case MouseButton.Right:
			_rightDown = flag;
			if (flag)
			{
				_rightDownAt = tickCount;
			}
			break;
		case MouseButton.Middle:
			_middleDown = flag;
			if (flag)
			{
				_middleDownAt = tickCount;
			}
			break;
		}
	}

	private void TrackKey(KeyEvent key)
	{
		long key2 = (uint)(key.ScanCode & 0xFFFF) | (key.Extended ? 4294967296L : 0);
		lock (_keyLock)
		{
			if (key.Down)
			{
				_pressedKeys[key2] = Environment.TickCount64;
			}
			else
			{
				_pressedKeys.Remove(key2);
			}
		}
	}

	private void StuckKeyWatch()
	{
		while (_running)
		{
			Thread.Sleep(1000);
			if (!_running)
			{
				break;
			}
			InputInjector injector = _injector;
			if (injector == null)
			{
				continue;
			}
			long tickCount = Environment.TickCount64;
			long num = tickCount - Interlocked.Read(ref _lastLinkTicks);
			if (num >= 4000)
			{
				int num2 = PressedInputCount();
				if (num2 > 0)
				{
					ReleaseAllInputs();
					Log.Warn($"[WRN] 断链释放：控制端 {num}ms 一条报文都没有（心跳已停，判定对端没了或网断了），已强制抬起 {num2} 个按键/鼠标键，不再等 up");
				}
				if (num >= 10000)
				{
					Log.Warn($"[WRN] 链路 {num}ms 无任何报文，判定为半开连接，主动收摊（Teardown 会还原虚拟屏与分辨率）");
					RequestStop();
				}
				continue;
			}
			long num3 = tickCount - Interlocked.Read(ref _lastInputTicks);
			if (num3 < 3000)
			{
				continue;
			}
			List<long> list = null;
			List<long> list2 = null;
			lock (_keyLock)
			{
				foreach (KeyValuePair<long, long> pressedKey in _pressedKeys)
				{
					pressedKey.Deconstruct(out var key, out var value);
					long num4 = key;
					long num5 = value;
					int scan = (int)(num4 & 0xFFFF);
					long num6 = tickCount - num5;
					if (IsModifierScan(scan))
					{
						if (num6 >= 8000)
						{
							(list ?? (list = new List<long>())).Add(num4);
						}
					}
					else if (num6 >= 20000 && num3 >= 10000)
					{
						(list2 ?? (list2 = new List<long>())).Add(num4);
					}
				}
			}
			bool flag = num3 >= 10000 && ((_leftDown && tickCount - _leftDownAt >= 20000) || (_rightDown && tickCount - _rightDownAt >= 20000) || (_middleDown && tickCount - _middleDownAt >= 20000));
			if (list == null && list2 == null && !flag)
			{
				continue;
			}
			foreach (long item in list ?? new List<long>())
			{
				KeyEvent evt = new KeyEvent
				{
					Down = false,
					ScanCode = (int)(item & 0xFFFF),
					Extended = ((item & 0x100000000L) != 0)
				};
				injector.InjectKey(in evt);
			}
			foreach (long item2 in list2 ?? new List<long>())
			{
				KeyEvent evt = new KeyEvent
				{
					Down = false,
					ScanCode = (int)(item2 & 0xFFFF),
					Extended = ((item2 & 0x100000000L) != 0)
				};
				injector.InjectKey(in evt);
			}
			ReleaseAllInputs();
			int value2 = (list?.Count ?? 0) + (list2?.Count ?? 0) + (flag ? 1 : 0);
			Log.Warn($"[WRN] 卡键释放：{value2} 个键/鼠标键按着太久（修饰键≥8s·普通键/鼠标键≥20s，控制端已 {num3}ms 无输入），已强制抬起");
		}
	}

	private int PressedInputCount()
	{
		lock (_keyLock)
		{
			int num = _pressedKeys.Count;
			if (_leftDown)
			{
				num++;
			}
			if (_rightDown)
			{
				num++;
			}
			if (_middleDown)
			{
				num++;
			}
			return num;
		}
	}

	private static bool IsModifierScan(int scan)
	{
		switch (scan)
		{
		case 29:
		case 42:
		case 54:
		case 56:
		case 91:
		case 92:
			return true;
		default:
			return false;
		}
	}

	private void ClipboardLoop()
	{
		while (_running)
		{
			Thread.Sleep(400);
			if (!_running)
			{
				continue;
			}
			try
			{
				string text = NativeClipboard.GetText();
				if (!string.IsNullOrEmpty(text) && text.Length <= 200000 && !(text == _lastClipboard))
				{
					_lastClipboard = text;
					_conn?.TryWrite(MessageType.Clipboard, ClipboardPayload.Serialize(text));
				}
			}
			catch
			{
			}
		}
	}

	private static void HookProcessExitCleanup()
	{
		if (_exitCleanupHooked)
		{
			return;
		}
		_exitCleanupHooked = true;
		try
		{
			AppDomain.CurrentDomain.ProcessExit += delegate
			{
				RunExitCleanup("进程退出");
			};
		}
		catch (Exception ex)
		{
			Log.Warn("挂退出兜底失败：" + ex.Message);
		}
	}

	internal static void RunExitCleanup(string reason)
	{
		if (_exitCleanupDone)
		{
			return;
		}
		_exitCleanupDone = true;
		try
		{
			if (VirtualScreen.Active)
			{
				VirtualScreen.TryExit(out string detail);
				Log.Info(reason + "兜底：退出虚拟屏 " + detail);
			}
			VirtualScreen.DetachVirtualIfAttached(out string detail2);
			if (!string.IsNullOrEmpty(detail2))
			{
				Log.Info(reason + "兜底：" + detail2);
			}
			if (PowerControl.MonitorOn(out string detail3))
			{
				Log.Info(reason + "兜底：" + detail3);
			}
			PowerControl.SetScreenOff(off: false);
			Log.Info(reason + "兜底：DPI 只读，不做任何缩放写入");
		}
		catch
		{
		}
	}

	private void Teardown()
	{
		_running = false;
		try
		{
			VirtualScreen.SafetyExpired -= OnVirtualSafetyExpired;
		}
		catch
		{
		}
		try
		{
			int num = PressedInputCount();
			ReleaseAllInputs();
			if (num > 0)
			{
				Log.Warn($"[WRN] Teardown 抬起 {num} 项残留输入（会话收摊，控制端未补 key-up）");
			}
			_injector?.ReleaseSystemModifiers();
		}
		catch
		{
		}
		try
		{
			_gamepad?.ReleaseAll();
		}
		catch
		{
		}
		_fileServe?.CloseAll();
		AudioSessionHook.Detach();
		if (_monitorOff && DisplaySessionState.IsLastController)
		{
			PowerControl.MonitorOn(out string _);
			PowerControl.SetScreenOff(off: false);
			_monitorOff = false;
		}
		if (VirtualScreen.Active && DisplaySessionState.IsLastController)
		{
			try
			{
				VirtualScreen.TryExit(out string detail2);
				Log.Info("断开会话：退出虚拟屏 " + detail2);
			}
			catch (Exception ex)
			{
				Log.Warn("退出虚拟屏异常：" + ex.Message);
			}
			PowerControl.SetScreenOff(off: false);
		}
		try
		{
			if (DisplaySessionState.IsLastController)
			{
				if (VirtualScreen.DetachVirtualIfAttached(out string detail3))
				{
					Log.Info("退出收尾：" + detail3);
				}
			}
			else
			{
				Log.Info($"[租约] 跳过摘虚拟屏（控制端数={DisplaySessionState.Count}，新控制端接管中）");
			}
		}
		catch (Exception ex2)
		{
			Log.Warn("退出收尾摘虚拟屏异常：" + ex2.Message);
		}
		if (_displayModeChanged && DisplaySessionState.IsLastController)
		{
			try
			{
				string deviceName = ((_monitors.Count > 0) ? _monitors[Math.Clamp(_monitorIndex, 0, _monitors.Count - 1)].Name : "\\\\.\\DISPLAY1");
				if (DisplayModeControl.HasPendingChange)
				{
					var (flag, text) = DisplayModeControl.Restore(deviceName);
					Log.Info("断开还原分辨率：" + (flag ? "成功" : "失败") + " · " + text);
				}
			}
			catch (Exception ex3)
			{
				Log.Warn("还原分辨率异常：" + ex3.Message);
			}
			_displayModeChanged = false;
		}
		try
		{
			Log.Info("[DPI] 断开时实读：" + DpiReading.DescribeAll().Replace(Environment.NewLine, " ｜ "));
		}
		catch
		{
		}
		try
		{
			if (_encoder is H264Encoder h264Encoder)
			{
				h264Encoder.DisposeImmediate();
			}
			else
			{
				_encoder?.Dispose();
			}
		}
		catch
		{
		}
		_encoder = null;
		int[] array = H264Encoder.KillAllExcept(null);
		if (array.Length != 0)
		{
			Log.Warn("[管道体检] 会话收尾点掉漏网管道 pids=" + string.Join(",", array));
		}
		_capture?.Dispose();
		_capture = null;
		try
		{
			int num2 = ChildProcessJob.SweepOrphans(_ffmpegPath);
			if (num2 > 0)
			{
				Log.Ok($"会话收尾：回收 {num2} 个残留 ffmpeg");
			}
			var (num3, values) = H264Encoder.LivePipelines;
			Log.Info($"会话收尾：ffmpeg 台账 {num3} 条{((num3 > 0) ? (" pids=" + string.Join(",", values)) : string.Empty)}");
		}
		catch (Exception ex4)
		{
			Log.Warn("会话收尾清理 ffmpeg 异常：" + ex4.Message);
		}
		_captureThread?.Join(500);
		_clipboardThread?.Join(500);
		try
		{
			_conn?.TryWrite(MessageType.Bye, ReadOnlySpan<byte>.Empty);
		}
		catch
		{
		}
		_conn?.Dispose();
		_conn = null;
		try
		{
			_client.Close();
		}
		catch
		{
		}
		DisplaySessionState.Release();
	}

	private void ReleaseAllInputs()
	{
		InputInjector injector = _injector;
		if (injector == null)
		{
			return;
		}
		lock (_keyLock)
		{
			foreach (long item in _pressedKeys.Keys.ToList())
			{
				KeyEvent evt = new KeyEvent
				{
					Down = false,
					ScanCode = (int)(item & 0xFFFF),
					Extended = ((item & 0x100000000L) != 0)
				};
				injector.InjectKey(in evt);
			}
			_pressedKeys.Clear();
		}
		if (_leftDown)
		{
			MouseEvent evt2 = new MouseEvent
			{
				Action = MouseAction.Up,
				Button = MouseButton.Left,
				X = -1,
				Y = -1
			};
			injector.InjectMouse(in evt2);
		}
		if (_rightDown)
		{
			MouseEvent evt2 = new MouseEvent
			{
				Action = MouseAction.Up,
				Button = MouseButton.Right,
				X = -1,
				Y = -1
			};
			injector.InjectMouse(in evt2);
		}
		if (_middleDown)
		{
			MouseEvent evt2 = new MouseEvent
			{
				Action = MouseAction.Up,
				Button = MouseButton.Middle,
				X = -1,
				Y = -1
			};
			injector.InjectMouse(in evt2);
		}
		_leftDown = (_rightDown = (_middleDown = false));
	}
}
