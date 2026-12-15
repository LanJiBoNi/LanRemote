using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using LanRemote.Shared;

namespace LanRemote.Agent;

public sealed class AgentServer
{
	private readonly AgentOptions _options;

	private readonly string? _ffmpegPath;

	private TcpListener? _listener;

	private Thread? _acceptThread;

	private volatile bool _running;

	private AgentSession? _session;

	public bool IsBusy => _session != null;

	public AgentServer(AgentOptions options, string? ffmpegPath)
	{
		_options = options;
		_ffmpegPath = ffmpegPath;
	}

	public void Start()
	{
		_listener = new TcpListener(IPAddress.Any, _options.Port);
		_listener.Start(4);
		_running = true;
		_acceptThread = new Thread(AcceptLoop)
		{
			IsBackground = true,
			Name = "accept"
		};
		_acceptThread.Start();
	}

	private void AcceptLoop()
	{
		while (_running)
		{
			try
			{
				AcceptLoopCore();
				break;
			}
			catch (Exception ex)
			{
				if (!_running)
				{
					break;
				}
				Log.Error("监听线程异常，1 秒后继续：" + ex.GetType().Name + " " + ex.Message);
				Thread.Sleep(1000);
			}
		}
	}

	private void AcceptLoopCore()
	{
		while (_running)
		{
			TcpClient client;
			try
			{
				client = _listener.AcceptTcpClient();
			}
			catch (SocketException ex)
			{
				if (!_running)
				{
					break;
				}
				Log.Warn("接受连接失败：" + ex.Message);
				continue;
			}
			catch (ObjectDisposedException)
			{
				break;
			}
			bool allowStart = true;
			AgentSession agentSession = Volatile.Read(ref _session);
			if (agentSession != null)
			{
				Log.Warn("有新控制端接入，先结束旧会话：" + agentSession.RemoteEndPoint);
				agentSession.RequestStop();
				for (int i = 0; i < 24; i++)
				{
					if (Volatile.Read(ref _session) == null)
					{
						break;
					}
					Thread.Sleep(50);
				}
			}
			AgentSession session = new AgentSession(client, _options, _ffmpegPath, allowStart);
			Volatile.Write(ref _session, session);
			Thread thread = new Thread((ThreadStart)delegate
			{
				try
				{
					session.Run();
				}
				catch (Exception value)
				{
					Log.Error($"会话线程异常：{value}");
				}
				finally
				{
					Interlocked.CompareExchange(ref _session, null, session);
				}
			});
			thread.IsBackground = true;
			thread.Name = "session";
			thread.Start();
		}
	}

	public void Stop()
	{
		_running = false;
		try
		{
			_listener?.Stop();
		}
		catch
		{
		}
		_acceptThread?.Join(500);
	}
}
