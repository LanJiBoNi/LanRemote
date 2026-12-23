using System.Net;
using System.Text.Json;
using LanRemote.Agent;
using LanRemote.Client.Net;
using LanRemote.Shared.Roles;

namespace LanRemote.UnitTests;

/// <summary>T2 网络加固的纯策略契约：私网来源过滤 + client.json 连接码 DPAPI 保护（兼容旧明文）。</summary>
public static class SecurityHardeningTests
{
    public static int Run()
    {
        int failed = 0;

        void Check(string name, bool ok, string? detail = null)
        {
            if (ok)
            {
                Console.WriteLine($"  PASS  {name}");
                return;
            }

            failed++;
            Console.WriteLine($"  FAIL  {name}{(detail == null ? "" : $"  → {detail}")}");
        }

        // ── 私网来源（默认只允许私网/本机/组网，拒绝公网） ─────────────────────
        foreach (string ip in new[]
                 {
                     "127.0.0.1", "127.8.8.8", "10.0.0.5", "10.255.255.254",
                     "172.16.0.1", "172.31.255.254", "192.168.31.8", "169.254.1.2",
                     "100.64.0.1", "100.127.255.254", "::1", "fc00::1", "fd12:3456::1", "fe80::1",
                 })
        {
            Check($"私网来源放行：{ip}", SourceAddressPolicy.IsAllowed(IPAddress.Parse(ip)), ip);
        }

        foreach (string ip in new[]
                 {
                     "8.8.8.8", "1.1.1.1", "172.15.255.255", "172.32.0.1", "192.167.1.1",
                     "192.169.1.1", "100.63.255.255", "100.128.0.1", "169.253.1.1",
                     "2001:4860:4860::8888", "2400:cb00::1", "::ffff:8.8.8.8",
                 })
        {
            Check($"公网来源拒绝：{ip}", !SourceAddressPolicy.IsAllowed(IPAddress.Parse(ip)), ip);
        }

        Check("IPv4 映射私网地址放行（::ffff:192.168.1.5）",
            SourceAddressPolicy.IsAllowed(IPAddress.Parse("::ffff:192.168.1.5")));
        Check("空地址拒绝", !SourceAddressPolicy.IsAllowed(null));

        // ── 参数默认与开关 ──────────────────────────────────────────────
        var defaultOpts = AgentOptions.Parse(Array.Empty<string>());
        Check("默认拒绝公网来源（AllowPublicSource=false）", !defaultOpts.AllowPublicSource);
        var publicOpts = AgentOptions.Parse(new[] { "--allow-public-source" });
        Check("--allow-public-source 打开开关", publicOpts.AllowPublicSource);

        // ── client.json 连接码 DPAPI ─────────────────────────────────────
        const string token = "LAN2026";
        string protectedValue = ProtectedToken.Protect(token);
        Check("Protect 输出带 dpapi: 前缀（确实走了 DPAPI）",
            ProtectedToken.IsProtected(protectedValue), protectedValue);
        Check("Protect 不把明文留在密文字符串里",
            !protectedValue.Contains(token, StringComparison.Ordinal), protectedValue);
        Check("Unprotect 解出原连接码", ProtectedToken.Unprotect(protectedValue) == token,
            ProtectedToken.Unprotect(protectedValue));
        Check("空连接码保持为空", ProtectedToken.Protect("") == "" && ProtectedToken.Unprotect("") == "");
        Check("旧版明文兼容读取", ProtectedToken.Unprotect(token) == token);
        Check("损坏密文回退为空连接码",
            ProtectedToken.Unprotect("dpapi:not-valid-base64!!!") == string.Empty);

        var opts = new JsonSerializerOptions { WriteIndented = true };
        var settings = new ClientSettings();
        settings.Recent.Add(new RecentDevice { DeviceId = "d1", Name = "MENGYAN", Host = "192.168.31.8", Port = 8765, Token = token });
        string json = JsonSerializer.Serialize(settings, opts);
        Check("序列化后的 client.json 不含明文连接码",
            !json.Contains($"\"{token}\"", StringComparison.Ordinal), json);
        Check("序列化后的 client.json 连接码字段为 dpapi: 密文",
            json.Contains("\"Token\"", StringComparison.Ordinal) &&
            json.Contains("dpapi:", StringComparison.Ordinal), json);

        var roundTrip = JsonSerializer.Deserialize<ClientSettings>(json, opts);
        Check("反序列化后内存里恢复出可用连接码",
            roundTrip?.Recent.Count == 1 && roundTrip.Recent[0].Token == token,
            roundTrip?.Recent.FirstOrDefault()?.Token);

        const string legacyJson = """
        {
          "AutoConnectLast": true,
          "Recent": [
            { "DeviceId": "old", "Name": "OLD-PC", "Host": "192.168.31.9", "Port": 8765, "Token": "OLDTOKEN" }
          ]
        }
        """;
        var legacy = JsonSerializer.Deserialize<ClientSettings>(legacyJson, opts);
        Check("旧版明文 client.json 仍能读出连接码",
            legacy?.Recent.Count == 1 && legacy.Recent[0].Token == "OLDTOKEN",
            legacy?.Recent.FirstOrDefault()?.Token);
        string migrated = JsonSerializer.Serialize(legacy, opts);
        Check("旧版明文再次保存自动转成密文",
            !migrated.Contains("\"OLDTOKEN\"", StringComparison.Ordinal) &&
            migrated.Contains("dpapi:", StringComparison.Ordinal), migrated);

        return failed;
    }
}