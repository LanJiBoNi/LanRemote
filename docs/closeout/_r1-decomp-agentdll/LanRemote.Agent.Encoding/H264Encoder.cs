using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using LanRemote.Shared;
using LanRemote.Shared.Diag;
using LanRemote.Shared.Video;

namespace LanRemote.Agent.Encoding;

public sealed class H264Encoder : IVideoEncoder, IDisposable
{
	private static readonly string[] H264Candidates = new string[4] { "h264_nvenc", "h264_qsv", "h264_amf", "libx264" };

	private static readonly string[] HevcCandidates = new string[4] { "hevc_nvenc", "hevc_qsv", "hevc_amf", "libx265" };

	private readonly string _ffmpegPath;

	private readonly object _gate = new object();

	private readonly AnnexBSplitter _splitter = new AnnexBSplitter();

	private Action<EncodedPacket>? _onPacket;

	private Process? _proc;

	private nint _job;

	private Stream? _stdin;

	private Thread? _stdoutThread;

	private Thread? _stderrThread;

	private volatile bool _running;

	private string _encoderName = "h264";

	private int _width;

	private int _height;

	private int _fps;

	private int _bitrateKbps;

	private int _grabOutputIndex = -1;

	private bool _gdi;

	private int _gdiX;

	private int _gdiY;

	private int _outWidth;

	private int _outHeight;

	private long _lastStartTicks;

	private readonly StringBuilder _stderrTail = new StringBuilder();

	private const double BudgetGpuScale = 600.0;

	private const double BudgetCpuNv12 = 600.0;

	private const double BudgetCpu444 = 300.0;

	private const double BudgetGdiNv12 = 600.0;

	private const double BudgetGdi444 = 300.0;

	private int _captureCapHz;

	private int _effFps;

	private bool _effectiveTrueColor;

	private static readonly Dictionary<string, bool> TrueColorProbe = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

	private static readonly object ProbeGate = new object();

	private static readonly ConcurrentDictionary<int, H264Encoder> LivePipes = new ConcurrentDictionary<int, H264Encoder>();

	private int _pid;

	private long _packetsOut;

	public static Action? PrepareDesktop;

	private long _keyframeStarvedTicks;

	private long _lastKeyframeOutTicks;

	private long _pipeStartTicks;

	private long _firstPacketTicks;

	private long _idrWantTicks;

	private bool _fastGop;

	private long _lastKeyframeRequestTicks;

	private int _keyframeRequestBurst;

	public int EffectiveFps => _effFps;

	public string ScalePath { get; private set; } = string.Empty;


	public string? ScaleNote { get; private set; }

	public string? ChromaNote { get; private set; }

	public VideoCodec Codec
	{
		get
		{
			if (!Hevc)
			{
				return VideoCodec.H264;
			}
			return VideoCodec.H265;
		}
	}

	public bool Hevc { get; init; }

	public bool TrueColor { get; init; }

	public bool EffectiveTrueColor => _effectiveTrueColor;

	public string Name => _encoderName;

	public bool IsSoftwareEncoder => _encoderName.StartsWith("lib", StringComparison.Ordinal);

	public long ClockOffsetMs { get; init; }

	public bool ClockAligned { get; init; }

	public Func<(long OffsetMs, bool Aligned)>? ClockSource { get; init; }

	public bool IsGrabMode => _grabOutputIndex >= 0;

	public bool IsAlive
	{
		get
		{
			if (_running)
			{
				return ProcAlive(_proc);
			}
			return false;
		}
	}

	public bool IsGdi => _gdi;

	public int GrabOutputIndex => _grabOutputIndex;

	public (int X, int Y) GdiOrigin => (X: _gdiX, Y: _gdiY);

	public (int Width, int Height, int Fps, int BitrateKbps) Params => (Width: _width, Height: _height, Fps: _fps, BitrateKbps: _bitrateKbps);

	public int ProcessId => Volatile.Read(ref _pid);

	public static (int Count, int[] Pids) LivePipelines
	{
		get
		{
			int[] array = LivePipes.Keys.ToArray();
			return (Count: array.Length, Pids: array);
		}
	}

	public long PacketsOut => Interlocked.Read(ref _packetsOut);

	public long KeyframeStarvedTicks => Interlocked.Read(ref _keyframeStarvedTicks);

	public static bool EmergencyGop { get; set; }

	private bool FastGopActive
	{
		get
		{
			if (!_fastGop)
			{
				return EmergencyGop;
			}
			return true;
		}
	}

	private int StreamFps
	{
		get
		{
			if (_effFps <= 0)
			{
				return _fps;
			}
			return _effFps;
		}
	}

	private int CurrentGop => Math.Max(8, FastGopActive ? (StreamFps / 5) : StreamFps);

	public string? LastStartError { get; private set; }

	public H264Encoder(string ffmpegPath)
	{
		_ffmpegPath = ffmpegPath;
	}

	public static bool HardwareSupportsTrueColor(string? ffmpegPath, bool hevc)
	{
		if (string.IsNullOrEmpty(ffmpegPath))
		{
			return false;
		}
		string key = (hevc ? "hevc" : "h264");
		lock (ProbeGate)
		{
			if (TrueColorProbe.TryGetValue(key, out var value))
			{
				return value;
			}
		}
		string[] obj = ((!hevc) ? new string[3] { "h264_nvenc", "h264_qsv", "h264_amf" } : new string[3] { "hevc_nvenc", "hevc_qsv", "hevc_amf" });
		bool flag = false;
		string[] array = obj;
		foreach (string encoder in array)
		{
			if (ProbeEncoder(ffmpegPath, encoder))
			{
				flag = true;
				break;
			}
		}
		lock (ProbeGate)
		{
			TrueColorProbe[key] = flag;
		}
		Log.Info($"真彩 4:4:4 {(flag ? "可用" : "不可用")}：{(hevc ? "HEVC" : "H.264")} 硬件编码器{(flag ? "支持" : "不支持")} yuv444p");
		return flag;
	}

	private static bool ProbeEncoder(string ffmpegPath, string encoder)
	{
		try
		{
			ProcessStartInfo processStartInfo = new ProcessStartInfo(ffmpegPath)
			{
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardError = true,
				RedirectStandardOutput = true
			};
			string[] array = new string[15]
			{
				"-hide_banner", "-loglevel", "error", "-nostdin", "-f", "lavfi", "-i", "color=c=black:s=320x240:r=30:d=0.1", "-c:v", encoder,
				"-pix_fmt", "yuv444p", "-f", "null", "-"
			};
			foreach (string item in array)
			{
				processStartInfo.ArgumentList.Add(item);
			}
			using Process process = Process.Start(processStartInfo);
			if (process == null)
			{
				return false;
			}
			process.StandardError.ReadToEnd();
			process.StandardOutput.ReadToEnd();
			if (!process.WaitForExit(8000))
			{
				try
				{
					process.Kill(entireProcessTree: true);
				}
				catch
				{
				}
				return false;
			}
			return process.ExitCode == 0;
		}
		catch
		{
			return false;
		}
	}

	private static bool ProcAlive(Process? p)
	{
		if (p == null)
		{
			return false;
		}
		try
		{
			return !p.HasExited;
		}
		catch
		{
			return false;
		}
	}

	public static int[] KillAllExcept(H264Encoder? keep)
	{
		List<int> list = new List<int>();
		foreach (KeyValuePair<int, H264Encoder> livePipe in LivePipes)
		{
			if (livePipe.Value != keep || !livePipe.Value.IsAlive)
			{
				try
				{
					livePipe.Value.DisposeImmediate();
				}
				catch
				{
				}
				LivePipes.TryRemove(livePipe.Key, out H264Encoder _);
				list.Add(livePipe.Key);
			}
		}
		return list.ToArray();
	}

	public bool WaitPackets(long target, int timeoutMs)
	{
		long tickCount = Environment.TickCount64;
		while (Environment.TickCount64 - tickCount < timeoutMs)
		{
			if (Interlocked.Read(ref _packetsOut) >= target)
			{
				return true;
			}
			if (!ProcAlive(_proc))
			{
				return false;
			}
			Thread.Sleep(20);
		}
		return Interlocked.Read(ref _packetsOut) >= target;
	}

	public void Start(int width, int height, int fps, int bitrateKbps, Action<EncodedPacket> onPacket)
	{
		lock (_gate)
		{
			_grabOutputIndex = -1;
			_gdi = false;
			_width = width;
			_height = height;
			_fps = Math.Clamp(fps, 5, 240);
			_bitrateKbps = Math.Clamp(bitrateKbps, 500, 200000);
			_onPacket = onPacket;
			StartProcessLocked();
		}
	}

	public void StartGrab(int outputIndex, int width, int height, int fps, int bitrateKbps, Action<EncodedPacket> onPacket, int outWidth = 0, int outHeight = 0, int captureCapHz = 0)
	{
		lock (_gate)
		{
			_gdi = false;
			_grabOutputIndex = Math.Max(0, outputIndex);
			_width = width;
			_height = height;
			_fps = Math.Clamp(fps, 5, 240);
			_captureCapHz = Math.Clamp(captureCapHz, 0, 240);
			_bitrateKbps = Math.Clamp(bitrateKbps, 500, 200000);
			_onPacket = onPacket;
			_outWidth = ((outWidth > 0 && outWidth != width) ? (outWidth & -2) : 0);
			_outHeight = ((_outWidth > 0 && outHeight > 0) ? (outHeight & -2) : 0);
			StartProcessLocked();
		}
	}

	public void StartGdi(int x, int y, int width, int height, int fps, int bitrateKbps, Action<EncodedPacket> onPacket, int outWidth = 0, int outHeight = 0)
	{
		lock (_gate)
		{
			_gdi = true;
			_gdiX = x;
			_gdiY = y;
			_grabOutputIndex = 0;
			_width = width;
			_height = height;
			_fps = Math.Clamp(fps, 5, 240);
			_bitrateKbps = Math.Clamp(bitrateKbps, 500, 200000);
			_onPacket = onPacket;
			_outWidth = ((outWidth > 0 && outWidth != width) ? (outWidth & -2) : 0);
			_outHeight = ((_outWidth > 0 && outHeight > 0) ? (outHeight & -2) : 0);
			StartProcessLocked();
		}
	}

	public bool TryUpdateQuality(int fps, int bitrateKbps)
	{
		lock (_gate)
		{
			if (!_running)
			{
				return false;
			}
			int num = Math.Clamp(fps, 5, 240);
			int num2 = Math.Clamp(bitrateKbps, 500, 200000);
			if (num == _fps && Math.Abs(num2 - _bitrateKbps) < 200)
			{
				return false;
			}
			_fps = num;
			_bitrateKbps = num2;
			StopProcessLocked(force: true);
			StartProcessLocked();
			Log.Info($"画质已调整：{_fps}fps / {_bitrateKbps}kbps");
			return true;
		}
	}

	public void RequestKeyframe()
	{
		lock (_gate)
		{
			if (!_running || _onPacket == null)
			{
				return;
			}
			long tickCount = Environment.TickCount64;
			long num = Interlocked.Read(ref _lastKeyframeOutTicks);
			Interlocked.Exchange(ref _idrWantTicks, tickCount);
			if (num != 0L && tickCount - num < 2500)
			{
				Log.Info($"[关键帧] 请求已收到（距上次真IDR {tickCount - num}ms，gop={CurrentGop}，自然 IDR 会覆盖这次请求）");
				return;
			}
			if (!_fastGop)
			{
				_fastGop = true;
				EmergencyGop = true;
				Log.Warn($"[关键帧] 应急 GOP {Math.Max(8, StreamFps / 5)} 已生效（gop={CurrentGop}，目标：请求 ≤200ms 出 IDR；下次重建应用）");
				Interlocked.Exchange(ref _keyframeStarvedTicks, tickCount);
				_keyframeRequestBurst = 0;
				return;
			}
			if (tickCount - _lastKeyframeRequestTicks > 6000)
			{
				_keyframeRequestBurst = 0;
			}
			_lastKeyframeRequestTicks = tickCount;
			_keyframeRequestBurst++;
			if (_keyframeRequestBurst < 3)
			{
				Log.Warn($"[关键帧] 2.5s 内无真 IDR，已催 {_keyframeRequestBurst}/3（gop={CurrentGop}）");
			}
			else
			{
				_keyframeRequestBurst = 0;
				Interlocked.Exchange(ref _keyframeStarvedTicks, tickCount);
				Log.Warn("控制端连续请求关键帧仍无 IDR：只留档交给看门狗做受控重建（不再在收包线程里重启编码管道）");
			}
		}
	}

	public void ClearKeyframeStarved()
	{
		Interlocked.Exchange(ref _keyframeStarvedTicks, 0L);
	}

	public void Mute()
	{
		_onPacket = null;
	}

	private void StartProcessLocked()
	{
		LastStartError = null;
		ChromaNote = null;
		ScalePath = "CPU 回读（hwdownload + CPU scale）";
		_effectiveTrueColor = false;
		bool flag = _grabOutputIndex >= 0 && !_gdi;
		if (flag)
		{
			if (Ffmpeg.CanDeriveCudaFromD3d11())
			{
				_effFps = CapFps(_fps, 600.0);
				if (TryStartCandidates(TrueColor, gpuScale: true))
				{
					_effectiveTrueColor = TrueColor;
					ScalePath = "GPU（ddagrab → scale_cuda → NVENC，无 CPU 回读）";
					ReportBudget("GPU scale_cuda");
					return;
				}
				ScaleNote = "GPU scale_cuda 路径起不来（scale_cuda 不支持该色度或驱动拒绝）→ 改走 CPU 回读";
				Log.Warn("[缩放] FAIL：" + ScaleNote);
				SessionDiag.Current?.Cut("[缩放] FAIL：" + ScaleNote);
			}
			else
			{
				ScaleNote = "本机 ffmpeg 不支持 d3d11→cuda 派生（hwmap=derive_device=cuda 返回 -40），GPU 内缩放/色度转换不可用 → 走 CPU 回读并按实测吞吐封顶（不是无限硬跑）";
				Log.Warn("[缩放] " + ScaleNote);
				SessionDiag.Current?.Cut("[缩放] " + ScaleNote);
			}
		}
		else
		{
			_effFps = CapFps(_fps, TrueColor ? 300.0 : 600.0);
		}
		if (TrueColor)
		{
			double num = (flag ? 300.0 : 300.0);
			double num2 = (flag ? 600.0 : 600.0);
			if (WorthTrueColor(_width, _height, _fps, num, num2))
			{
				_effFps = CapFps(_fps, num);
				if (TryStartCandidates(trueColor: true))
				{
					_effectiveTrueColor = true;
					ScalePath = (flag ? "CPU 回读（GPU 路径不可用，仅低像素吞吐）" : "gdigrab 直采（CPU 转 yuv444p）");
					ReportBudget(flag ? "CPU 回读 4:4:4" : "gdigrab 4:4:4");
					return;
				}
			}
			else
			{
				double value = FpsForBudget(_width, _height, num);
				double value2 = FpsForBudget(_width, _height, num2);
				ChromaNote = $"真彩 4:4:4 在 {_width}×{_height}@{_fps}fps 下无法持续（预算只够 {value:F0}fps，nv12 能到 {value2:F0}fps）→ 本次按 nv12 传输，" + "界面上的「真彩 4:4:4」会被收回";
				Log.Warn("[色度] FAIL：" + ChromaNote);
				SessionDiag.Current?.Cut("[色度] FAIL：" + ChromaNote);
			}
		}
		_effFps = CapFps(_fps, flag ? 600.0 : 600.0);
		if (TryStartCandidates(trueColor: false))
		{
			_effectiveTrueColor = false;
			ScalePath = (flag ? "CPU 回读（nv12）" : "gdigrab 直采（nv12）");
			ReportBudget(flag ? "CPU 回读 nv12" : "gdigrab nv12");
			return;
		}
		throw new InvalidOperationException("所有 " + (Hevc ? "H.265" : "H.264") + " 编码器均启动失败，请检查 ffmpeg 安装");
	}

	private int CapFps(int want, double budgetMps)
	{
		int num = PixelBudget.Sustainable(Math.Max(1, _width), Math.Max(1, _height), want, budgetMps);
		if (_grabOutputIndex >= 0 && !_gdi && _captureCapHz > 0 && num > _captureCapHz)
		{
			Log.Warn($"[帧率] FAIL：物理屏实测 {_captureCapHz}Hz，{want}fps 抓不上来（ddagrab 只能按屏刷新出帧）→ 按 {_captureCapHz}fps 起流，界面按实际 fps 显示");
			SessionDiag.Current?.Cut($"[帧率] FAIL：屏 {_captureCapHz}Hz < 请求 {want}fps → 起流 {_captureCapHz}fps");
			num = Math.Max(15, _captureCapHz);
		}
		return num;
	}

	public static bool WorthTrueColor(int w, int h, int want, double budget444, double budgetNv12)
	{
		return PixelBudget.WorthTrueColor(w, h, want, budget444, budgetNv12);
	}

	private static double FpsForBudget(int w, int h, double budgetMps)
	{
		return PixelBudget.FpsFor(w, h, budgetMps);
	}

	private void ReportBudget(string path)
	{
		if (_effFps < _fps)
		{
			string text = $"[帧率] FAIL：请求 {_fps}fps 超过像素吞吐预算（{path}，{_width}×{_height}） → 按 {_effFps}fps 起流（这是可持续值，不是把目标当真）";
			Log.Warn(text);
			SessionDiag.Current?.Cut(text);
		}
		else
		{
			SessionDiag.Current?.Note($"[帧率] 请求 {_fps}fps 在预算内（{path}，{_width}×{_height}）");
		}
	}

	private bool TryStartCandidates(bool trueColor, bool gpuScale = false)
	{
		HashSet<string> available = Ffmpeg.GetEncoders(_ffmpegPath);
		List<string> list = (Hevc ? HevcCandidates : H264Candidates).Where((string c) => available.Count == 0 || available.Contains(c)).ToList();
		if (list.Count == 0)
		{
			list.Add(Hevc ? "libx265" : "libx264");
		}
		if (gpuScale && !list.Any(IsNvenc))
		{
			Log.Warn("[缩放] 没有可用的 NVENC，GPU scale_cuda 路径不成立 → 改走 CPU 回读");
			gpuScale = false;
		}
		foreach (string item in list)
		{
			if (trueColor && item.StartsWith("lib", StringComparison.Ordinal))
			{
				Log.Warn("真彩 4:4:4 跳过软件编码器 " + item + "（跑不动 60fps，会把画面拖成幻灯片）");
				continue;
			}
			bool gpuScale2 = gpuScale && IsNvenc(item);
			if (TryStartProcess(item, trueColor, gpuScale2, out string error))
			{
				_encoderName = item;
				_lastStartTicks = Environment.TickCount64;
				string value = (Hevc ? "H.265" : "H.264");
				string value2 = (trueColor ? " 4:4:4" : string.Empty);
				if (_gdi)
				{
					Log.Ok($"{value}{value2} 编码器已启动：{item} · gdigrab {_width}×{_height} 采集{Math.Min(_effFps, 60)}Hz → 输出 {_effFps}fps {_bitrateKbps}kbps pid={ProcessId}");
					if (_effFps > 60)
					{
						Log.Warn($"[帧率] gdigrab 采集上限 60Hz，{_effFps}fps 档按目标帧率补帧输出（真实运动信息 60Hz，非静默降级）");
					}
				}
				else if (_grabOutputIndex >= 0)
				{
					Log.Ok($"{value}{value2} 编码器已启动：{item} · DXGI 输出 #{_grabOutputIndex} @ {_effFps}fps {_bitrateKbps}kbps pid={ProcessId} · 缩放通道={ScalePath}");
				}
				else
				{
					Log.Ok($"{value}{value2} 编码器已启动：{item} @ {_width}x{_height} {_effFps}fps {_bitrateKbps}kbps pid={ProcessId}");
				}
				return true;
			}
			Log.Warn("编码器 " + item + " 启动失败：" + error);
			LastStartError = item + " 启动失败：" + error;
		}
		return false;
	}

	private static bool IsNvenc(string encoder)
	{
		if (!encoder.Equals("h264_nvenc", StringComparison.OrdinalIgnoreCase))
		{
			return encoder.Equals("hevc_nvenc", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private bool TryStartProcess(string encoder, bool trueColor, bool gpuScale, out string error)
	{
		error = string.Empty;
		string text = BuildArguments(encoder, Hevc, trueColor, _width, _height, _effFps, _bitrateKbps, _grabOutputIndex, _outWidth, _outHeight, _gdi, _gdiX, _gdiY, FastGopActive, gpuScale);
		ProcessStartInfo startInfo = new ProcessStartInfo(_ffmpegPath, text)
		{
			RedirectStandardInput = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true,
			StandardOutputEncoding = System.Text.Encoding.UTF8
		};
		Process proc = null;
		try
		{
			try
			{
				PrepareDesktop?.Invoke();
			}
			catch (Exception ex)
			{
				Log.Warn("切换 ffmpeg 启动桌面失败：" + ex.Message);
			}
			proc = Process.Start(startInfo);
			if (proc == null)
			{
				error = "无法创建进程";
				return false;
			}
			_proc = proc;
			Volatile.Write(ref _pid, proc.Id);
			LivePipes[proc.Id] = this;
			_job = ChildProcessJob.Attach(proc);
			_stdin = proc.StandardInput.BaseStream;
			proc.StandardInput.AutoFlush = true;
			_stderrTail.Clear();
			_splitter.Reset();
			Interlocked.Exchange(ref _lastKeyframeOutTicks, 0L);
			Interlocked.Exchange(ref _keyframeStarvedTicks, 0L);
			_splitter.ClockOffsetMs = ClockOffsetMs;
			_splitter.ClockAligned = ClockAligned;
			_splitter.Clock = ClockSource;
			_splitter.Hevc = Hevc;
			_running = true;
			Interlocked.Exchange(ref _pipeStartTicks, Environment.TickCount64);
			Interlocked.Exchange(ref _firstPacketTicks, 0L);
			Interlocked.Exchange(ref _idrWantTicks, 0L);
			Log.Info("[编码] argv：" + text);
			SessionDiag.Current?.Note("[编码] argv（原样）：" + text);
			SessionDiag.Current?.Note($"[编码] 通道={ScalePath} 起流={_effFps}fps（请求 {_fps}fps） 色度={(trueColor ? "4:4:4" : "nv12/4:2:0")} 编码器={encoder}");
			_stderrThread = new Thread((ThreadStart)delegate
			{
				DrainStderr(proc);
			})
			{
				IsBackground = true,
				Name = "h264-stderr"
			};
			_stderrThread.Start();
			_stdoutThread = new Thread((ThreadStart)delegate
			{
				ReadLoop(proc);
			})
			{
				IsBackground = true,
				Name = "h264-stdout"
			};
			_stdoutThread.Start();
			bool flag;
			try
			{
				flag = proc.WaitForExit(300);
			}
			catch
			{
				flag = true;
			}
			if (flag)
			{
				_running = false;
				error = ((_stderrTail.Length > 0) ? _stderrTail.ToString() : "进程提前退出（或被其他路径收掉）");
				CleanupProcess(proc);
				return false;
			}
			return true;
		}
		catch (Exception ex2)
		{
			error = ex2.Message;
			if (proc != null)
			{
				CleanupProcess(proc);
			}
			return false;
		}
	}

	private static string BuildArguments(string encoder, bool hevc, bool trueColor, int width, int height, int fps, int kbps, int grabIndex = -1, int outWidth = 0, int outHeight = 0, bool gdi = false, int gdiX = 0, int gdiY = 0, bool fastGop = false, bool gpuScale = false)
	{
		int value = Math.Max(8, fastGop ? (fps / 5) : fps);
		int num = Math.Min(fps, 60);
		bool flag = gdi && fps > num;
		int value2 = Math.Max(96, kbps / 4);
		bool flag2 = outWidth > 0 && outHeight > 0;
		string value3 = ((!trueColor) ? "nv12" : (hevc ? "yuv444p" : "yuv444p"));
		string text = (trueColor ? "yuv444p" : "yuv420p");
		bool flag3 = !trueColor;
		if (flag3)
		{
			bool flag4 = ((encoder == "h264_nvenc" || encoder == "hevc_nvenc") ? true : false);
			flag3 = flag4;
		}
		bool flag5 = flag3;
		StringBuilder stringBuilder = new StringBuilder(360);
		stringBuilder.Append("-hide_banner -loglevel error -nostdin ");
		if (gdi)
		{
			StringBuilder stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder3 = stringBuilder2;
			StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(84, 5, stringBuilder2);
			handler.AppendLiteral("-f gdigrab -framerate ");
			handler.AppendFormatted(num);
			handler.AppendLiteral(" -draw_mouse 0 -offset_x ");
			handler.AppendFormatted(gdiX);
			handler.AppendLiteral(" -offset_y ");
			handler.AppendFormatted(gdiY);
			handler.AppendLiteral(" -video_size ");
			handler.AppendFormatted(width);
			handler.AppendLiteral("x");
			handler.AppendFormatted(height);
			handler.AppendLiteral(" -i desktop ");
			stringBuilder3.Append(ref handler);
		}
		else if (grabIndex >= 0)
		{
			StringBuilder stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder4 = stringBuilder2;
			StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(56, 2, stringBuilder2);
			handler.AppendLiteral("-f lavfi -i ddagrab=framerate=");
			handler.AppendFormatted(fps);
			handler.AppendLiteral(":output_idx=");
			handler.AppendFormatted(grabIndex);
			handler.AppendLiteral(":draw_mouse=0 ");
			stringBuilder4.Append(ref handler);
		}
		else
		{
			StringBuilder stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder5 = stringBuilder2;
			StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(45, 3, stringBuilder2);
			handler.AppendLiteral("-f rawvideo -pix_fmt bgra -s ");
			handler.AppendFormatted(width);
			handler.AppendLiteral("x");
			handler.AppendFormatted(height);
			handler.AppendLiteral(" -r ");
			handler.AppendFormatted(fps);
			handler.AppendLiteral(" -i pipe:0 ");
			stringBuilder5.Append(ref handler);
		}
		stringBuilder.Append("-an ");
		if (grabIndex >= 0 && !gdi)
		{
			int value4 = (flag2 ? outWidth : width);
			int value5 = (flag2 ? outHeight : height);
			if (gpuScale)
			{
				StringBuilder stringBuilder2 = stringBuilder;
				StringBuilder stringBuilder6 = stringBuilder2;
				StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(70, 3, stringBuilder2);
				handler.AppendLiteral("-vf hwmap=derive_device=cuda,scale_cuda=");
				handler.AppendFormatted(value4);
				handler.AppendLiteral(":");
				handler.AppendFormatted(value5);
				handler.AppendLiteral(":interp_algo=bicubic:format=");
				handler.AppendFormatted(value3);
				handler.AppendLiteral(" ");
				stringBuilder6.Append(ref handler);
			}
			else if (flag2)
			{
				StringBuilder stringBuilder2 = stringBuilder;
				StringBuilder stringBuilder7 = stringBuilder2;
				StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(57, 3, stringBuilder2);
				handler.AppendLiteral("-vf hwdownload,format=bgra,scale=");
				handler.AppendFormatted(outWidth);
				handler.AppendLiteral(":");
				handler.AppendFormatted(outHeight);
				handler.AppendLiteral(":flags=bicubic,format=");
				handler.AppendFormatted(value3);
				handler.AppendLiteral(" ");
				stringBuilder7.Append(ref handler);
			}
			else if (!flag5)
			{
				StringBuilder stringBuilder2 = stringBuilder;
				StringBuilder stringBuilder8 = stringBuilder2;
				StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(35, 1, stringBuilder2);
				handler.AppendLiteral("-vf hwdownload,format=bgra,format=");
				handler.AppendFormatted(value3);
				handler.AppendLiteral(" ");
				stringBuilder8.Append(ref handler);
			}
		}
		else
		{
			string value6 = (flag ? $"fps={fps}," : string.Empty);
			stringBuilder.Append(flag2 ? $"-vf {value6}scale={outWidth}:{outHeight}:flags=bicubic,format={text} " : $"-vf {value6}format={text} ");
		}
		switch (encoder)
		{
		case "h264_nvenc":
		{
			stringBuilder.Append("-c:v h264_nvenc -preset p1 -tune ll -rc vbr -cq 19 -spatial_aq 1 -aq-strength 8 ");
			StringBuilder stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder13 = stringBuilder2;
			StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(29, 3, stringBuilder2);
			handler.AppendLiteral("-b:v ");
			handler.AppendFormatted(kbps);
			handler.AppendLiteral("k -maxrate ");
			handler.AppendFormatted(kbps);
			handler.AppendLiteral("k -bufsize ");
			handler.AppendFormatted(value2);
			handler.AppendLiteral("k ");
			stringBuilder13.Append(ref handler);
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder14 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(45, 2, stringBuilder2);
			handler.AppendLiteral("-g ");
			handler.AppendFormatted(value);
			handler.AppendLiteral(" -bf 0 -delay 0 -forced-idr 1 -profile:v ");
			handler.AppendFormatted(trueColor ? "high444p" : "high");
			handler.AppendLiteral(" ");
			stringBuilder14.Append(ref handler);
			stringBuilder.Append("-rc-lookahead 0 -zerolatency 1 ");
			stringBuilder.Append("-slices 4 ");
			break;
		}
		case "hevc_nvenc":
		{
			stringBuilder.Append("-c:v hevc_nvenc -preset p1 -tune ll -rc vbr -cq 20 -spatial_aq 1 -aq-strength 8 ");
			StringBuilder stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder11 = stringBuilder2;
			StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(29, 3, stringBuilder2);
			handler.AppendLiteral("-b:v ");
			handler.AppendFormatted(kbps);
			handler.AppendLiteral("k -maxrate ");
			handler.AppendFormatted(kbps);
			handler.AppendLiteral("k -bufsize ");
			handler.AppendFormatted(value2);
			handler.AppendLiteral("k ");
			stringBuilder11.Append(ref handler);
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder12 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(33, 1, stringBuilder2);
			handler.AppendLiteral("-g ");
			handler.AppendFormatted(value);
			handler.AppendLiteral(" -bf 0 -delay 0 -forced-idr 1 ");
			stringBuilder12.Append(ref handler);
			stringBuilder.Append("-rc-lookahead 0 -zerolatency 1 -slices 4 ");
			break;
		}
		case "hevc_qsv":
		{
			StringBuilder stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder15 = stringBuilder2;
			StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(60, 3, stringBuilder2);
			handler.AppendLiteral("-c:v hevc_qsv -preset veryfast -b:v ");
			handler.AppendFormatted(kbps);
			handler.AppendLiteral("k -maxrate ");
			handler.AppendFormatted(kbps);
			handler.AppendLiteral("k -bufsize ");
			handler.AppendFormatted(value2);
			handler.AppendLiteral("k ");
			stringBuilder15.Append(ref handler);
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder16 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(23, 1, stringBuilder2);
			handler.AppendLiteral("-g ");
			handler.AppendFormatted(value);
			handler.AppendLiteral(" -bf 0 -low_power 0 ");
			stringBuilder16.Append(ref handler);
			break;
		}
		case "hevc_amf":
		{
			StringBuilder stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder23 = stringBuilder2;
			StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(71, 3, stringBuilder2);
			handler.AppendLiteral("-c:v hevc_amf -quality speed -rc vbr_peak -b:v ");
			handler.AppendFormatted(kbps);
			handler.AppendLiteral("k -maxrate ");
			handler.AppendFormatted(kbps);
			handler.AppendLiteral("k -bufsize ");
			handler.AppendFormatted(value2);
			handler.AppendLiteral("k ");
			stringBuilder23.Append(ref handler);
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder24 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(10, 1, stringBuilder2);
			handler.AppendLiteral("-g ");
			handler.AppendFormatted(value);
			handler.AppendLiteral(" -bf 0 ");
			stringBuilder24.Append(ref handler);
			break;
		}
		case "h264_qsv":
		{
			StringBuilder stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder21 = stringBuilder2;
			StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(60, 3, stringBuilder2);
			handler.AppendLiteral("-c:v h264_qsv -preset veryfast -b:v ");
			handler.AppendFormatted(kbps);
			handler.AppendLiteral("k -maxrate ");
			handler.AppendFormatted(kbps);
			handler.AppendLiteral("k -bufsize ");
			handler.AppendFormatted(value2);
			handler.AppendLiteral("k ");
			stringBuilder21.Append(ref handler);
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder22 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(39, 1, stringBuilder2);
			handler.AppendLiteral("-g ");
			handler.AppendFormatted(value);
			handler.AppendLiteral(" -bf 0 -look_ahead 0 -async_depth 1 ");
			stringBuilder22.Append(ref handler);
			break;
		}
		case "h264_amf":
		{
			StringBuilder stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder19 = stringBuilder2;
			StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(71, 3, stringBuilder2);
			handler.AppendLiteral("-c:v h264_amf -quality speed -rc vbr_peak -b:v ");
			handler.AppendFormatted(kbps);
			handler.AppendLiteral("k -maxrate ");
			handler.AppendFormatted(kbps);
			handler.AppendLiteral("k -bufsize ");
			handler.AppendFormatted(value2);
			handler.AppendLiteral("k ");
			stringBuilder19.Append(ref handler);
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder20 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(10, 1, stringBuilder2);
			handler.AppendLiteral("-g ");
			handler.AppendFormatted(value);
			handler.AppendLiteral(" -bf 0 ");
			stringBuilder20.Append(ref handler);
			break;
		}
		case "libx265":
		{
			stringBuilder.Append("-c:v libx265 -preset ultrafast -tune zerolatency -pix_fmt " + text + " ");
			StringBuilder stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder17 = stringBuilder2;
			StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(29, 3, stringBuilder2);
			handler.AppendLiteral("-b:v ");
			handler.AppendFormatted(kbps);
			handler.AppendLiteral("k -maxrate ");
			handler.AppendFormatted(kbps);
			handler.AppendLiteral("k -bufsize ");
			handler.AppendFormatted(value2);
			handler.AppendLiteral("k ");
			stringBuilder17.Append(ref handler);
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder18 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(99, 1, stringBuilder2);
			handler.AppendLiteral("-x265-params log-level=error:bframes=0:rc-lookahead=0:sync-lookahead=0:scenecut=0:slices=4:keyint=");
			handler.AppendFormatted(value);
			handler.AppendLiteral(" ");
			stringBuilder18.Append(ref handler);
			break;
		}
		default:
		{
			stringBuilder.Append("-c:v libx264 -preset superfast -tune zerolatency ");
			StringBuilder stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder9 = stringBuilder2;
			StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(12, 1, stringBuilder2);
			handler.AppendLiteral("-profile:v ");
			handler.AppendFormatted(trueColor ? "high444" : "high");
			handler.AppendLiteral(" ");
			stringBuilder9.Append(ref handler);
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder10 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(39, 4, stringBuilder2);
			handler.AppendLiteral("-bf 0 -g ");
			handler.AppendFormatted(value);
			handler.AppendLiteral(" -b:v ");
			handler.AppendFormatted(kbps);
			handler.AppendLiteral("k -maxrate ");
			handler.AppendFormatted(kbps);
			handler.AppendLiteral("k -bufsize ");
			handler.AppendFormatted(value2);
			handler.AppendLiteral("k ");
			stringBuilder10.Append(ref handler);
			stringBuilder.Append("-x264-params sync-lookahead=0:rc-lookahead=0:scenecut=0:slices=4 ");
			break;
		}
		}
		stringBuilder.Append(hevc ? "-f hevc -flush_packets 1 pipe:1" : "-f h264 -flush_packets 1 pipe:1");
		return stringBuilder.ToString();
	}

	private void ReadLoop(Process proc)
	{
		Stream baseStream = proc.StandardOutput.BaseStream;
		byte[] array = ArrayPool<byte>.Shared.Rent(262144);
		try
		{
			while (_running)
			{
				int num = baseStream.Read(array, 0, array.Length);
				if (num > 0)
				{
					_splitter.Feed(array.AsSpan(0, num), EmitPacket);
					continue;
				}
				break;
			}
		}
		catch (Exception ex) when (((ex is IOException || ex is ObjectDisposedException) ? 1 : 0) != 0)
		{
		}
		catch (Exception ex2)
		{
			Log.Error("H.264 读取线程异常：" + ex2.Message);
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(array);
		}
	}

	private void EmitPacket(byte[] buffer, int length, bool keyframe)
	{
		Action<EncodedPacket> onPacket = _onPacket;
		if (onPacket == null)
		{
			ArrayPool<byte>.Shared.Return(buffer);
			return;
		}
		long tickCount = Environment.TickCount64;
		bool flag = Interlocked.CompareExchange(ref _firstPacketTicks, tickCount, 0L) == 0;
		EncodedPacket encodedPacket = new EncodedPacket(buffer, length, keyframe, VideoCodec.H264);
		Interlocked.Increment(ref _packetsOut);
		if (keyframe)
		{
			long num = Interlocked.Exchange(ref _lastKeyframeOutTicks, tickCount);
			long num2 = Interlocked.Read(ref _pipeStartTicks);
			long num3 = Interlocked.Exchange(ref _idrWantTicks, 0L);
			int currentGop = CurrentGop;
			if (num == 0L)
			{
				Log.Ok($"[关键帧] 首帧=IDR（gop={currentGop} 管道启动后 {tickCount - num2}ms pid={ProcessId}）");
			}
			if (num3 != 0L)
			{
				long num4 = tickCount - num3;
				string value = ((num2 != 0L && num3 - num2 < 800) ? "重建" : "自然GOP");
				if (num4 <= 200)
				{
					Log.Ok($"[关键帧] 请求→IDR 已下发（gop={currentGop} t={num4}ms 方式={value}）");
					SessionDiag.Current?.Note($"[关键帧] 请求→IDR 已下发 gop={currentGop} t={num4}ms 方式={value}");
				}
				else
				{
					Log.Warn($"[关键帧] 请求→IDR 慢（gop={currentGop} t={num4}ms > 200ms 方式={value}）");
					SessionDiag.Current?.Note($"[关键帧] 请求→IDR 慢 gop={currentGop} t={num4}ms 方式={value}");
				}
			}
		}
		else if (flag)
		{
			Log.Error($"[关键帧] FAIL：管道首个出包不是 IDR（gop={CurrentGop} 首包 {length}B）");
		}
		try
		{
			onPacket(encodedPacket);
		}
		finally
		{
			encodedPacket.Dispose();
		}
	}

	private void DrainStderr(Process proc)
	{
		try
		{
			StreamReader standardError = proc.StandardError;
			while (true)
			{
				string text = standardError.ReadLine();
				if (text == null)
				{
					break;
				}
				if (text.Length == 0)
				{
					continue;
				}
				lock (_stderrTail)
				{
					if (_stderrTail.Length > 4096)
					{
						_stderrTail.Remove(0, _stderrTail.Length - 2048);
					}
					_stderrTail.AppendLine(text);
				}
			}
		}
		catch
		{
		}
	}

	public unsafe void PushFrame(nint bits, int stride, int width, int height)
	{
		if (_grabOutputIndex >= 0)
		{
			return;
		}
		Stream stdin = _stdin;
		if (stdin == null || !_running)
		{
			return;
		}
		int length = stride * height;
		ReadOnlySpan<byte> buffer = new ReadOnlySpan<byte>((void*)bits, length);
		try
		{
			stdin.Write(buffer);
			stdin.Flush();
		}
		catch (Exception ex) when (((ex is IOException || ex is ObjectDisposedException) ? 1 : 0) != 0)
		{
			_running = false;
			Log.Warn("H.264 编码进程写入失败，可能已退出");
		}
	}

	private void DrainStderrIfAny()
	{
		lock (_stderrTail)
		{
			if (_stderrTail.Length > 0)
			{
				Log.Error("ffmpeg: " + _stderrTail.ToString().Trim());
				_stderrTail.Clear();
			}
		}
	}

	private void CleanupProcess(Process proc, bool force = false)
	{
		int num = 0;
		bool flag = _proc == proc;
		if (flag)
		{
			num = Volatile.Read(ref _pid);
		}
		if (num == 0)
		{
			try
			{
				num = proc.Id;
			}
			catch
			{
			}
		}
		try
		{
			try
			{
				if (!proc.HasExited)
				{
					try
					{
						proc.StandardInput.BaseStream.Close();
					}
					catch
					{
					}
					if (force || !proc.WaitForExit(force ? 150 : 1500))
					{
						try
						{
							proc.Kill(entireProcessTree: true);
						}
						catch
						{
						}
						if (!proc.WaitForExit(2500))
						{
							Log.Warn($"ffmpeg pid={num} 强杀后 2.5 秒仍未退出，交给 Job Object 收尸");
						}
					}
				}
			}
			catch (Exception ex)
			{
				Log.Warn($"收编码管道 pid={num} 时遇到异常（已忽略，Job Object 兜底）：{ex.GetType().Name}: {ex.Message}");
			}
			try
			{
				proc.Dispose();
			}
			catch
			{
			}
			if (num != 0)
			{
				LivePipes.TryRemove(num, out H264Encoder _);
			}
			if (flag)
			{
				_proc = null;
				Volatile.Write(ref _pid, 0);
				if (_job != IntPtr.Zero)
				{
					ChildProcessJob.Release(_job);
					_job = IntPtr.Zero;
				}
			}
			_stdin = null;
		}
		catch (Exception ex2)
		{
			Log.Warn($"收编码管道 pid={num} 后段异常（已忽略）：{ex2.GetType().Name}: {ex2.Message}");
		}
	}

	private void StopProcessLocked(bool force = false)
	{
		_running = false;
		Process proc = _proc;
		Stream stdin = _stdin;
		_stdin = null;
		try
		{
			stdin?.Close();
		}
		catch
		{
		}
		if (proc != null)
		{
			CleanupProcess(proc, force);
		}
		_stdoutThread?.Join(300);
		_stderrThread?.Join(300);
		_stdoutThread = null;
		_stderrThread = null;
		DrainStderrIfAny();
	}

	public void DisposeImmediate()
	{
		lock (_gate)
		{
			StopProcessLocked(force: true);
			if (_job != IntPtr.Zero)
			{
				ChildProcessJob.Release(_job);
				_job = IntPtr.Zero;
			}
		}
	}

	public void Dispose()
	{
		lock (_gate)
		{
			StopProcessLocked();
			if (_job != IntPtr.Zero)
			{
				ChildProcessJob.Release(_job);
				_job = IntPtr.Zero;
			}
		}
	}
}
