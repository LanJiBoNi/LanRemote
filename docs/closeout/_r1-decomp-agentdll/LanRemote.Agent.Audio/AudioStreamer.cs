using System;
using System.Collections.Generic;
using System.Threading;
using LanRemote.Shared;
using LanRemote.Shared.Audio;

namespace LanRemote.Agent.Audio;

public sealed class AudioStreamer : IDisposable
{
	private readonly Func<MessageType, byte[], bool> _write;

	private readonly Func<(long OffsetMs, bool Aligned)> _clock;

	private Thread? _captureThread;

	private Thread? _sendThread;

	private Thread? _statsThread;

	private volatile bool _running;

	private volatile bool _muted;

	private readonly JitterBuffer _ring = new JitterBuffer(12);

	private uint _seq;

	private long _capturedFrames;

	private long _sentFrames;

	private long _lastStatsTicks;

	public bool IsMuted => _muted;

	public AudioStreamer(Func<MessageType, byte[], bool> write, Func<(long OffsetMs, bool Aligned)> clock)
	{
		_write = write ?? throw new ArgumentNullException("write");
		_clock = clock ?? throw new ArgumentNullException("clock");
	}

	public void Start()
	{
		_running = true;
		_captureThread = new Thread(CaptureLoop)
		{
			IsBackground = true,
			Name = "audio-capture"
		};
		_sendThread = new Thread(SendLoop)
		{
			IsBackground = true,
			Name = "audio-send"
		};
		_statsThread = new Thread(StatsLoop)
		{
			IsBackground = true,
			Name = "audio-stats"
		};
		_captureThread.Start();
		_sendThread.Start();
		_statsThread.Start();
	}

	public void SetMuted(bool muted)
	{
		if (_muted != muted)
		{
			_muted = muted;
			Log.Info(muted ? "音频：静音 开（来源=控制端 MuteOn）" : "音频：静音 关（来源=控制端 MuteOff）");
		}
	}

	private ulong NowOnClientTimeline()
	{
		(long, bool) tuple = _clock();
		long item = tuple.Item1;
		bool item2 = tuple.Item2;
		long num = Environment.TickCount64;
		if (item2)
		{
			num += item;
		}
		if (num >= 0)
		{
			return (ulong)num;
		}
		return 0uL;
	}

	private void CaptureLoop()
	{
		using LoopbackCapture loopbackCapture = new LoopbackCapture();
		if (!loopbackCapture.Open(out string error))
		{
			Log.Warn("音频：loopback 采集未启动：" + error);
			return;
		}
		Log.Ok($"音频：loopback 已启动（{loopbackCapture.SampleRate}Hz/{loopbackCapture.Channels}ch/{loopbackCapture.BitsPerSample}bit{(loopbackCapture.IsFloat ? " float" : string.Empty)}）");
		PcmResampler pcmResampler = new PcmResampler(loopbackCapture.SampleRate, loopbackCapture.Channels);
		byte[] array = new byte[32768];
		short[] array2 = new short[16384];
		short[] array3 = new short[16384];
		List<short> list = new List<short>(3840);
		while (_running)
		{
			bool silence;
			int num = loopbackCapture.CopyNextPacket(array, out silence);
			if (num == 0)
			{
				Thread.Sleep(5);
			}
			else
			{
				if (_muted)
				{
					continue;
				}
				int num2 = SampleConverter.To16Bit(array.AsSpan(0, num), loopbackCapture.Channels, loopbackCapture.BitsPerSample, loopbackCapture.IsFloat, array2);
				if (num2 == 0)
				{
					continue;
				}
				int num3 = pcmResampler.Process(array2.AsSpan(0, num2), array3);
				if (num3 == 0)
				{
					continue;
				}
				Interlocked.Add(ref _capturedFrames, num3 / 2);
				for (int i = 0; i < num3; i++)
				{
					list.Add(array3[i]);
				}
				while (list.Count >= 1920)
				{
					byte[] array4 = new byte[3840];
					for (int j = 0; j < 1920; j++)
					{
						BitConverter.TryWriteBytes(array4.AsSpan(j * 2), list[j]);
					}
					list.RemoveRange(0, 1920);
					AudioFrame frame = new AudioFrame
					{
						Seq = ++_seq,
						TicksMs = NowOnClientTimeline(),
						Pcm = array4
					};
					_ring.Enqueue(frame);
				}
			}
		}
	}

	private void SendLoop()
	{
		AudioCtlMessage audioCtlMessage = new AudioCtlMessage
		{
			SampleRate = 48000,
			Channels = 2,
			FrameMs = 20,
			Seq = _seq
		};
		if (!_write(MessageType.AudioCtl, audioCtlMessage.Serialize()))
		{
			return;
		}
		while (_running)
		{
			if (!_ring.TryDequeue(out AudioFrame frame))
			{
				Thread.Sleep(3);
				continue;
			}
			byte[] arg = AudioFramePacket.Encode(frame.Seq, frame.TicksMs, frame.Pcm);
			if (!_write(MessageType.AudioFrame, arg))
			{
				_running = false;
				break;
			}
			Interlocked.Increment(ref _sentFrames);
		}
	}

	private void StatsLoop()
	{
		_lastStatsTicks = Environment.TickCount64;
		while (_running)
		{
			Thread.Sleep(1000);
			if (_running)
			{
				long tickCount = Environment.TickCount64;
				long num = tickCount - _lastStatsTicks;
				if (num >= 500)
				{
					long num2 = Interlocked.Exchange(ref _capturedFrames, 0L);
					long num3 = Interlocked.Exchange(ref _sentFrames, 0L);
					long value = _ring.TakeDroppedOldest();
					_lastStatsTicks = tickCount;
					double num4 = (double)num / 1000.0;
					int value2 = (int)Math.Round((double)num2 / 48000.0 * 1000.0 / num4);
					int value3 = (int)Math.Round((double)num3 / num4);
					Log.Info($"音频：采集 {value2} ms/s，发包 {value3}/s，丢帧 {value}");
				}
				continue;
			}
			break;
		}
	}

	public void Dispose()
	{
		_running = false;
		TryJoin(_captureThread);
		TryJoin(_sendThread);
		TryJoin(_statsThread);
		_ring.Clear();
	}

	private static void TryJoin(Thread? thread)
	{
		try
		{
			thread?.Join(500);
		}
		catch
		{
		}
	}
}
