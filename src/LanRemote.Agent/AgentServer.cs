using System.Net;
using System.Net.Sockets;
using LanRemote.Shared;

namespace LanRemote.Agent;

/// <summary>TCP 监听与连接调度。同一时刻只允许一个控制端会话。</summary>
public sealed class AgentServer
{
    private readonly AgentOptions _options;
    private readonly string? _ffmpegPath;
    private TcpListener? _listener;
    private Thread? _acceptThread;
    private volatile bool _running;
    private AgentSession? _session;

    public AgentServer(AgentOptions options, string? ffmpegPath)
    {
        _options = options;
        _ffmpegPath = ffmpegPath;
    }

    public bool IsBusy => _session != null;

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Any, _options.Port);
        _listener.Start(4);
        _running = true;

        _acceptThread = new Thread(AcceptLoop)
        {
            IsBackground = true,
            Name = "accept",
        };
        _acceptThread.Start();
    }

    private void AcceptLoop()
    {
        // 接客线程死了就等于"被控端失联"，但进程还在——用户只能到机器前重启。
        // 任何非致命异常都只记一笔，然后接着接下一个连接。
        while (_running)
        {
            try
            {
                AcceptLoopCore();
                return;
            }
            catch (Exception ex)
            {
                if (!_running) return;
                Log.Error($"监听线程异常，1 秒后继续：{ex.GetType().Name} {ex.Message}");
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
                client = _listener!.AcceptTcpClient();
            }
            catch (SocketException ex)
            {
                if (!_running) return;
                Log.Warn($"接受连接失败：{ex.Message}");
                continue;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            bool allowStart = true;

            // 新连接优先：旧会话如果还挂着（对端其实已经掉线、但 TCP 还没超时），
            // 必须把它踢掉再放新连接进来。否则新连接会被判 Busy 拒掉，
            // 控制端就出现「显示已连接、画面 0 fps、点哪都没反应」的死状态。
            var previous = Volatile.Read(ref _session);
            if (previous != null)
            {
                Log.Warn($"有新控制端接入，先结束旧会话：{previous.RemoteEndPoint}");
                previous.RequestStop();

                // 最多等 1.2 秒让它把编码器/抓屏释放掉，避免两个 ffmpeg 抢同一块屏
                for (int i = 0; i < 24 && Volatile.Read(ref _session) != null; i++)
                {
                    Thread.Sleep(50);
                }
            }

            var session = new AgentSession(client, _options, _ffmpegPath, allowStart);
            Volatile.Write(ref _session, session);

            var thread = new Thread(() =>
            {
                try
                {
                    session.Run();
                }
                catch (Exception ex)
                {
                    Log.Error($"会话线程异常：{ex}");
                }
                finally
                {
                    Interlocked.CompareExchange(ref _session, null, session);
                }
            })
            {
                IsBackground = true,
                Name = "session",
            };

            thread.Start();
        }
    }

    public void Stop()
    {
        _running = false;
        try { _listener?.Stop(); } catch { /* 忽略 */ }
        _acceptThread?.Join(500);
    }
}