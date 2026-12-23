using System.Net;
using System.Net.Sockets;
using LanRemote.Shared;
using LanRemote.Shared.Roles;

namespace LanRemote.Agent;

/// <summary>TCP 监听与连接调度。同一时刻只允许一个控制端会话。</summary>
public sealed class AgentServer
{
    /// <summary>同时存在的会话上限（含尚未通过鉴权的握手连接）；超过就直接关闭新连接，避免线程/连接被刷爆。</summary>
    private const int MaxConcurrentSessions = 8;

    private readonly AgentOptions _options;
    private readonly string? _ffmpegPath;
    private readonly AuthRateLimiter _authLimiter = new();
    private readonly object _gate = new();
    private readonly HashSet<AgentSession> _sessions = new();
    private TcpListener? _listener;
    private Thread? _acceptThread;
    private volatile bool _running;

    public AgentServer(AgentOptions options, string? ffmpegPath)
    {
        _options = options;
        _ffmpegPath = ffmpegPath;
    }

    public bool IsBusy
    {
        get
        {
            lock (_gate) return _sessions.Count > 0;
        }
    }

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

            // 来源加固：默认只接受私网/本机/组网来源，公网扫描连接直接关掉，不进入握手与会话统计。
            if (!_options.AllowPublicSource)
            {
                IPAddress? remoteAddress = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                if (!SourceAddressPolicy.IsAllowed(remoteAddress))
                {
                    Log.Warn($"拒绝非局域网来源连接：{client.Client.RemoteEndPoint}");
                    try { client.Close(); } catch { /* 忽略 */ }
                    continue;
                }
            }

            lock (_gate)
            {
                if (_sessions.Count >= MaxConcurrentSessions)
                {
                    Log.Warn($"并发连接已达上限 {MaxConcurrentSessions}，暂时拒绝新连接");
                    try { client.Close(); } catch { /* 忽略 */ }
                    continue;
                }
            }

            bool allowStart = true;
            var session = new AgentSession(client, _options, _ffmpegPath, allowStart, _authLimiter, OnSessionAuthenticated);
            lock (_gate)
            {
                _sessions.Add(session);
            }

            var newSession = session;
            var thread = new Thread(() =>
            {
                try
                {
                    newSession.Run();
                }
                catch (Exception ex)
                {
                    Log.Error($"会话线程异常：{ex}");
                }
                finally
                {
                    lock (_gate)
                    {
                        _sessions.Remove(newSession);
                    }
                    newSession.MarkExited();
                }
            })
            {
                IsBackground = true,
                Name = "session",
            };

            thread.Start();
        }
    }

    /// <summary>
    /// 先鉴权、再抢占：只有新连接完成 token 校验并拿到握手成功之后，才允许它收掉其它会话。
    /// 错码/扫描/超时连接不会影响在线会话（它们的清理只关自己的 socket）。
    /// 保留"新连接优先"的可用性：鉴权通过后旧的半死会话仍会被收干净，避免新连接被判 Busy。
    /// </summary>
    private void OnSessionAuthenticated(AgentSession current)
    {
        AgentSession[] others;
        lock (_gate)
        {
            others = _sessions.Where(s => !ReferenceEquals(s, current)).ToArray();
        }

        if (others.Length == 0) return;

        foreach (AgentSession old in others)
        {
            Log.Warn($"新控制端已通过鉴权，接管并结束旧会话：{old.RemoteEndPoint}");
            old.RequestStop();
        }

        // 最多等 1.2 秒让旧会话把编码器/抓屏释放掉，避免两个 ffmpeg 抢同一块屏。
        long deadline = Environment.TickCount64 + 1200;
        foreach (AgentSession old in others)
        {
            int remain = (int)Math.Max(0, deadline - Environment.TickCount64);
            if (!old.WaitExit(remain))
            {
                Log.Warn($"旧会话 {old.RemoteEndPoint} 在 1.2s 内未完全退出，由新会话接管逻辑兜底");
            }
        }
    }

    public void Stop()
    {
        _running = false;
        try { _listener?.Stop(); } catch { /* 忽略 */ }
        _acceptThread?.Join(500);
    }
}