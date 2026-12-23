using System.Net;
using System.Net.Sockets;

namespace LanRemote.Shared.Roles;

/// <summary>
/// 被控端来源地址策略：默认只接受局域网/本机/链路本地/组网工具（CGNAT）等私网来源，
/// 直接拒绝公网 IP 的 TCP 连接，减少把 8765 暴露到公网时的扫描面。
/// 纯策略、无平台依赖，便于单元测试。
/// </summary>
public static class SourceAddressPolicy
{
    public static bool IsAllowed(IPAddress? address)
    {
        if (address == null) return false;

        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            if (!address.TryWriteBytes(b, out int written) || written != 4) return false;

            byte a = b[0];
            byte c = b[1];
            if (a == 10) return true;                               // 10.0.0.0/8
            if (a == 172 && c >= 16 && c <= 31) return true;        // 172.16.0.0/12
            if (a == 192 && c == 168) return true;                  // 192.168.0.0/16
            if (a == 169 && c == 254) return true;                  // 169.254.0.0/16 链路本地
            if (a == 127) return true;                              // 127.0.0.0/8 本机
            if (a == 100 && c >= 64 && c <= 127) return true;       // 100.64.0.0/10 CGNAT（Tailscale 等组网）
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Loopback)) return true;
            if (address.Equals(IPAddress.IPv6Any)) return false;

            Span<byte> b = stackalloc byte[16];
            if (!address.TryWriteBytes(b, out int written) || written != 16) return false;

            if ((b[0] & 0xFE) == 0xFC) return true;                 // fc00::/7 唯一本地地址
            if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return true; // fe80::/10 链路本地
            return false;
        }

        return false;
    }
}