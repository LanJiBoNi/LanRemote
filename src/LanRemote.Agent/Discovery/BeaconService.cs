using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using LanRemote.Agent.Capture;
using LanRemote.Shared;
using SharedDiscovery = LanRemote.Shared.Discovery;

namespace LanRemote.Agent.Discovery;

/// <summary>
/// 每隔 1 秒往局域网广播一个 UDP beacon，控制端因此能自动列出在线电脑。
/// 只发不收（不绑 8769），所以同一台机器同时跑多个被控端实例也不会端口冲突。
/// 注意：不能只往 255.255.255.255 发——那会走默认路由，装有 Hyper-V / VMware
/// 虚拟网卡的机器上默认路由可能指向虚拟网卡，广播根本到不了真实局域网，
/// 于是改成"每块网卡各发一次本网段的定向广播"。
/// </summary>
public sealed class BeaconService : IDisposable
{
    private readonly AgentOptions _options;
    private readonly string _name;
    private readonly Guid _deviceId;
    private readonly DateTime _startedAt = DateTime.UtcNow;
    private Thread? _thread;
    private volatile bool _running;
    private List<Sender> _senders = new();
    private DateTime _sendersAt = DateTime.MinValue;
    private string _sendersLog = "";
    private string _screenLabel = "0x0";

    /// <summary>一块网卡对应的发送通道：绑定该网卡地址的 socket + 该网段的广播地址。</summary>
    private sealed class Sender
    {
        public Sender(IPAddress local, UdpClient udp, IPEndPoint target)
        {
            Local = local;
            Udp = udp;
            Target = target;
        }

        public IPAddress Local { get; }
        public UdpClient Udp { get; }
        public IPEndPoint Target { get; }
    }

    public BeaconService(AgentOptions options)
    {
        _options = options;
        _name = string.IsNullOrWhiteSpace(options.DisplayName)
            ? SharedDiscovery.LocalMachineName()
            : options.DisplayName!.Trim();
        _deviceId = DeviceIdentity.Get();
    }

    public Guid DeviceId => _deviceId;

    public string Name => _name;

    public void Start()
    {
        if (_running) return;
        _running = true;

        _thread = new Thread(Loop) { IsBackground = true, Name = "discovery-beacon" };
        _thread.Start();
    }

    private void Loop()
    {
        _running = true;

        while (_running)
        {
            try
            {
                if ((DateTime.UtcNow - _sendersAt).TotalSeconds > 10) RefreshSenders();

                var (w, h) = CurrentScreenSize();
                _screenLabel = $"{w}x{h}";

                var payload = SharedDiscovery.Build(
                    _deviceId,
                    _name,
                    _options.Port,
                    _options.Fps,
                    Capabilities(),
                    w,
                    h,
                    (long)(DateTime.UtcNow - _startedAt).TotalSeconds);

                foreach (var sender in _senders)
                {
                    try
                    {
                        sender.Udp.Send(payload, payload.Length, sender.Target);
                    }
                    catch (Exception ex)
                    {
                        // 某块网卡断线/休眠唤醒时可能失败，其他网卡继续发，下一轮再试
                        Log.Debug($"广播失败（{sender.Target.Address}）：{ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"广播异常：{ex.Message}");
            }

            Thread.Sleep(1000);
        }
    }

    /// <summary>枚举当前所有 IPv4 网卡，为每块网卡建一条到本网段定向广播地址的通道。</summary>
    private void RefreshSenders()
    {
        var old = _senders;
        var next = new List<Sender>();

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                IPInterfaceProperties props;
                try { props = ni.GetIPProperties(); } catch { continue; }

                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var mask = ua.IPv4Mask;
                    if (mask is null) continue;

                    var ipBytes = ua.Address.GetAddressBytes();
                    var maskBytes = mask.GetAddressBytes();
                    if (ipBytes.Length != 4 || maskBytes.Length != 4) continue;

                    var bcast = new byte[4];
                    for (int i = 0; i < 4; i++) bcast[i] = (byte)(ipBytes[i] | (byte)~maskBytes[i]);

                    // 掩码 /32（点对点、部分 VPN）没有广播地址
                    if (bcast[0] == ipBytes[0] && bcast[1] == ipBytes[1] && bcast[2] == ipBytes[2] && bcast[3] == ipBytes[3]) continue;

                    try
                    {
                        var udp = new UdpClient(new IPEndPoint(ua.Address, 0)) { EnableBroadcast = true };
                        next.Add(new Sender(ua.Address, udp, new IPEndPoint(new IPAddress(bcast), SharedDiscovery.Port)));
                    }
                    catch (Exception ex)
                    {
                        Log.Debug($"网卡 {ua.Address} 广播通道建立失败：{ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"枚举网卡失败：{ex.Message}");
        }

        if (next.Count == 0)
        {
            // 兜底：退回全局广播（单网卡机器通常也能到）
            try
            {
                var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
                next.Add(new Sender(IPAddress.Any, udp, new IPEndPoint(IPAddress.Parse(SharedDiscovery.BroadcastAddress), SharedDiscovery.Port)));
            }
            catch (Exception ex)
            {
                Log.Warn($"局域网发现启动失败（不影响远控）：{ex.Message}");
            }
        }

        _senders = next;
        _sendersAt = DateTime.UtcNow;

        foreach (var s in old)
        {
            try { s.Udp.Dispose(); } catch { /* 忽略 */ }
        }

        if (next.Count > 0)
        {
            // 只在网卡集合真的变了才打日志：以前每 10 秒刷新一次通道就打一次，
            // 日志里全是"局域网发现已启动"，把真正有用的抓屏/输入日志挤掉了
            string summary = string.Join("、", next.Select(s => $"{s.Local}→{s.Target.Address}"));
            if (summary != _sendersLog)
            {
                _sendersLog = summary;
                Log.Info($"局域网发现已启动：{summary}");
            }
        }
    }

    private (int Width, int Height) CurrentScreenSize()
    {
        try
        {
            var monitors = Monitors.Enumerate();
            if (monitors.Count == 0) return (0, 0);

            int index = Math.Clamp(_options.MonitorIndex, 0, monitors.Count - 1);
            return (monitors[index].Width, monitors[index].Height);
        }
        catch
        {
            return (0, 0);
        }
    }

    private AgentCapabilities Capabilities()
    {
        var caps = AgentCapabilities.FileTransfer | AgentCapabilities.Gamepad | AgentCapabilities.OutputScaling
                   | AgentCapabilities.SelfDrawnCursor | AgentCapabilities.SelfUpdate
                   | AgentCapabilities.NormalizedMouse;
        if (_options.AllowMonitorPower) caps |= AgentCapabilities.MonitorPower;
        if (_options.AllowMute) caps |= AgentCapabilities.AudioMute;
        if (_options.AllowRemoteQuit) caps |= AgentCapabilities.RemoteQuit;
        return caps;
    }

    public string ScreenLabel => _screenLabel;

    public void Dispose()
    {
        _running = false;
        foreach (var s in _senders)
        {
            try { s.Udp.Dispose(); } catch { /* 忽略 */ }
        }
        _senders = new List<Sender>();
        try { _thread?.Join(600); } catch { /* 忽略 */ }
    }
}