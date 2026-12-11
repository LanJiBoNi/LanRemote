using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LanRemote.Shared;

namespace LanRemote.TestSuite;

/// <summary>
/// 局域网自动发现的自测：不连视频、不开窗口，只在 8769 上听广播，
/// 验证"控制端打开就能看到在线电脑"这条链路真的成立。
/// </summary>
internal static class DiscoveryTests
{
    public static List<(string Name, bool Ok, string Detail)> Run(int expectedPort, string token)
    {
        var results = new List<(string, bool, string)>();

        var udp = new UdpClient();
        List<(Discovery.Beacon Beacon, DateTime At)> beacons = new();
        var rawSizes = new List<int>();
        var rawSources = new List<string>();

        try
        {
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, Discovery.Port));
        }
        catch (Exception ex)
        {
            results.Add(("发现-监听端口", false, $"绑不上 UDP {Discovery.Port}：{ex.Message}"));
            return results;
        }

        var remote = new IPEndPoint(IPAddress.Any, 0);
        udp.Client.ReceiveTimeout = 700;

        // 只认本机发出来的 beacon：局域网里可能同时跑着别的被控端（端口/连接码都不一样），
        // 不筛的话会把别家的广播当成自己这台来断言，结果随机失败。
        var localIps = new HashSet<IPAddress>();
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork) localIps.Add(ua.Address);
                }
            }
        }
        catch { /* 枚举失败就不筛 */ }

        var deadline = DateTime.UtcNow.AddSeconds(6);
        byte[]? lastPayload = null;

        while (DateTime.UtcNow < deadline && beacons.Count < 6)
        {
            byte[] data;
            try
            {
                data = udp.Receive(ref remote);
            }
            catch (SocketException)
            {
                continue;
            }

            if (localIps.Count > 0 && !localIps.Contains(remote.Address)) continue;
            if (!Discovery.TryParse(data, out var beacon)) continue;

            lastPayload = data;
            rawSizes.Add(data.Length);
            rawSources.Add(remote.ToString());
            beacons.Add((beacon, DateTime.UtcNow));
        }

        udp.Dispose();

        results.Add(("发现-收到广播", beacons.Count > 0,
            beacons.Count > 0 ? $"6 秒内收到 {beacons.Count} 个 beacon" : "6 秒内一个 beacon 都没收到"));

        if (beacons.Count == 0) return results;

        var first = beacons[0].Beacon;

        results.Add(("发现-电脑名", !string.IsNullOrWhiteSpace(first.Name),
            string.IsNullOrWhiteSpace(first.Name) ? "beacon 里没有电脑名" : $"「{first.Name}」"));

        results.Add(("发现-端口正确", first.Port == expectedPort,
            $"beacon 里写的是 {first.Port}，实际监听 {expectedPort}"));

        results.Add(("发现-设备ID稳定", beacons.All(b => b.Beacon.DeviceId == first.DeviceId),
            $"DeviceId {first.DeviceId}"));

        results.Add(("发现-分辨率", first.ScreenWidth > 0 && first.ScreenHeight > 0,
            $"{first.ScreenWidth}×{first.ScreenHeight}"));

        results.Add(("发现-能力位", (first.Capabilities & AgentCapabilities.FileTransfer) != 0,
            first.Capabilities.ToString()));

        // 周期：同一块网卡发出来的相邻两个 beacon 应该接近 1 秒。
        // 一块机器有多块网卡时每秒会发多份（每份源端口不同），混在一起算间隔会出现 0 ms，
        // 所以按来源端点分组后再算。
        if (beacons.Count >= 2)
        {
            var groups = rawSources
                .Select((src, i) => (src, At: beacons[i].At))
                .GroupBy(x => x.src)
                .OrderByDescending(g => g.Count())
                .ToList();

            var best = groups[0].ToList();
            var gaps = new List<double>();
            for (int i = 1; i < best.Count; i++)
            {
                gaps.Add((best[i].At - best[i - 1].At).TotalMilliseconds);
            }

            double avg = gaps.Count > 0 ? gaps.Average() : 0;
            results.Add(("发现-1 秒周期", gaps.Count > 0 && avg is > 400 and < 2000,
                gaps.Count > 0
                    ? $"{groups.Count} 块网卡在发 · 平均间隔 {avg:0} ms（最小 {gaps.Min():0} / 最大 {gaps.Max():0}）"
                    : "同一来源只收到一个 beacon，算不出周期"));
        }

        // 广播里绝不能出现连接码（连接码是密钥，只存在控制端本地）
        bool leaksToken = false;
        if (lastPayload != null && !string.IsNullOrEmpty(token))
        {
            string text = Encoding.UTF8.GetString(lastPayload);
            string normalized = Auth.Normalize(token);
            leaksToken = text.Contains(normalized, StringComparison.OrdinalIgnoreCase)
                         || text.Contains(token, StringComparison.OrdinalIgnoreCase);
        }

        results.Add(("发现-不泄露连接码", !leaksToken,
            leaksToken ? "beacon 明文里出现了连接码！" : "报文里没有连接码"));

        var sw = Stopwatch.StartNew();
        sw.Stop();
        return results;
    }

    /// <summary>连接串解析：用户从聊天窗口粘过来的各种写法都要能认出来。</summary>
    public static List<(string Name, bool Ok, string Detail)> RunShareCodeParsing()
    {
        var results = new List<(string, bool, string)>();

        void Case(string name, string input, string expectHost, int expectPort, string expectToken)
        {
            var (host, port, token) = Discovery.ParseShareCode(input, "127.0.0.1", 8765);
            bool ok = host == expectHost && port == expectPort && token == expectToken;
            results.Add((name, ok, ok
                ? $"{host}:{port} / {token}"
                : $"得到 {host}:{port} / {token}，期望 {expectHost}:{expectPort} / {expectToken}"));
        }

        Case("连接串-完整", "192.168.1.20:8765/TEST7777", "192.168.1.20", 8765, "TEST7777");
        Case("连接串-无端口", "192.168.1.20/TEST7777", "192.168.1.20", 8765, "TEST7777");
        Case("连接串-令牌在前", "TEST7777@192.168.1.20:9000", "192.168.1.20", 9000, "TEST7777");
        Case("连接串-带协议头", "lanremote://10.0.0.5:8766/abcd-1234", "10.0.0.5", 8766, "ABCD1234");
        Case("连接串-小写带横杠", "192.168.1.20:8765/test-7777", "192.168.1.20", 8765, "TEST7777");
        Case("连接串-只有地址", "192.168.1.30", "192.168.1.30", 8765, "");
        Case("连接串-只有连接码", "TEST7777", "127.0.0.1", 8765, "TEST7777");

        return results;
    }
}