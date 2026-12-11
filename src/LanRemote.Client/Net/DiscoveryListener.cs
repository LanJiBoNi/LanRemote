using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using LanRemote.Shared;

namespace LanRemote.Client.Net;

/// <summary>
/// 监听被控端的广播，维护"当前在线的电脑"列表。
/// 只收不发；3 秒收不到 beacon 就认为这台离线（被控端每 1 秒发一次）。
/// </summary>
public sealed class DiscoveryListener : IDisposable
{
    /// <summary>超过这个时间没有 beacon 就判定离线。</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(3.5);

    private readonly Dictionary<Guid, Entry> _entries = new();
    private readonly object _lock = new();
    private readonly Thread _thread;
    private UdpClient? _udp;
    private volatile bool _running = true;

    /// <summary>在线列表发生变化（新增/掉线/信息更新）。</summary>
    public event Action? Changed;

    public sealed class Entry
    {
        public Discovery.Beacon Beacon { get; init; } = new();
        public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
        public bool IsLocal { get; set; }
    }

    public DiscoveryListener()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "discovery-listener" };
        _thread.Start();
    }

    private void Loop()
    {
        while (_running)
        {
            try
            {
                var udp = new UdpClient();
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, Discovery.Port));
                _udp = udp;

                var remote = new IPEndPoint(IPAddress.Any, 0);
                while (_running)
                {
                    // 1 秒超时，顺便用来做过期扫描
                    udp.Client.ReceiveTimeout = 1000;
                    byte[] data;
                    try
                    {
                        data = udp.Receive(ref remote);
                    }
                    catch (SocketException)
                    {
                        Prune();
                        continue;
                    }

                    if (Discovery.TryParse(data, out var beacon))
                    {
                        Accept(beacon, remote.Address.ToString());
                    }
                }
            }
            catch (Exception ex)
            {
                // 端口被别的程序占了、网卡切换……都等 2 秒再重绑
                Log.Debug($"发现服务重绑：{ex.Message}");
                try { _udp?.Dispose(); } catch { /* 忽略 */ }
                _udp = null;
                Thread.Sleep(2000);
            }
        }
    }

    private void Accept(Discovery.Beacon beacon, string address)
    {
        beacon.Address = address;

        bool changed;
        lock (_lock)
        {
            bool isNew = !_entries.ContainsKey(beacon.DeviceId);
            bool wasOffline = isNew || (DateTime.UtcNow - _entries[beacon.DeviceId].LastSeenUtc) > StaleAfter;

            _entries[beacon.DeviceId] = new Entry
            {
                Beacon = beacon,
                LastSeenUtc = DateTime.UtcNow,
                IsLocal = IsLocalAddress(address),
            };

            changed = isNew || wasOffline;
        }

        if (changed) Changed?.Invoke();
    }

    private void Prune()
    {
        bool changed;
        lock (_lock)
        {
            var dead = _entries
                .Where(kv => DateTime.UtcNow - kv.Value.LastSeenUtc > StaleAfter)
                .Select(kv => kv.Key)
                .ToList();

            foreach (var id in dead) _entries.Remove(id);
            changed = dead.Count > 0;
        }

        if (changed) Changed?.Invoke();
    }

    /// <summary>当前在线设备快照（按名字排序，本机排最后）。</summary>
    public List<Entry> Snapshot()
    {
        lock (_lock)
        {
            return _entries.Values
                .OrderBy(e => e.IsLocal)
                .ThenBy(e => e.Beacon.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
    }

    private static bool IsLocalAddress(string address)
    {
        if (address is "127.0.0.1" or "::1") return true;

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (var info in nic.GetIPProperties().UnicastAddresses)
                {
                    if (info.Address.ToString() == address) return true;
                }
            }
        }
        catch
        {
            // 取不到网卡就当作非本机
        }

        return false;
    }

    public void Dispose()
    {
        _running = false;
        try { _udp?.Dispose(); } catch { /* 忽略 */ }
        try { _thread.Join(800); } catch { /* 忽略 */ }
    }
}