using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LanRemote.Client.Net;

/// <summary>
/// client.json 里连接码的本地保护：Windows DPAPI（当前用户范围）加密后以 <c>dpapi:</c> 前缀保存。
/// 旧版本留下的明文值仍可读取（下一次保存自动转成密文）；DPAPI 不可用时回退明文，
/// 宁可保持“能连上”也不让记住的设备全部失效。
/// </summary>
public static class ProtectedToken
{
    private const string Prefix = "dpapi:";

    // 固定熵：绑定本应用的用途，别的程序即使同一用户拿到密文也不能直接解开。
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LanRemote.Client.Token.v1");

    public static bool IsProtected(string? value)
        => !string.IsNullOrEmpty(value) && value.StartsWith(Prefix, StringComparison.Ordinal);

    public static string Protect(string? plain)
    {
        if (string.IsNullOrEmpty(plain)) return string.Empty;
        if (IsProtected(plain)) return plain!;

        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(plain);
            byte[] protectedBytes = ProtectBytes(bytes, Entropy);
            return Prefix + Convert.ToBase64String(protectedBytes);
        }
        catch
        {
            return plain!;
        }
    }

    public static string Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return string.Empty;
        if (!IsProtected(stored)) return stored!; // 旧版明文，直接兼容

        try
        {
            byte[] raw = Convert.FromBase64String(stored![Prefix.Length..]);
            byte[] plain = UnprotectBytes(raw, Entropy);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            // 密文损坏 / 换了 Windows 用户：当作没有保存连接码，让用户重新输入
            return string.Empty;
        }
    }

    private static byte[] ProtectBytes(byte[] plain, byte[] entropy)
    {
        DataBlob input = default;
        DataBlob entropyBlob = default;
        DataBlob output = default;
        try
        {
            input = AllocBlob(plain);
            entropyBlob = AllocBlob(entropy);

            if (!CryptProtectData(ref input, "LanRemote token", ref entropyBlob, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out output))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            return CopyBlob(output);
        }
        finally
        {
            FreeInputBlob(ref input);
            FreeInputBlob(ref entropyBlob);
            FreeOutputBlob(ref output);
        }
    }

    private static byte[] UnprotectBytes(byte[] protectedBytes, byte[] entropy)
    {
        DataBlob input = default;
        DataBlob entropyBlob = default;
        DataBlob output = default;
        try
        {
            input = AllocBlob(protectedBytes);
            entropyBlob = AllocBlob(entropy);

            if (!CryptUnprotectData(ref input, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out output))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            return CopyBlob(output);
        }
        finally
        {
            FreeInputBlob(ref input);
            FreeInputBlob(ref entropyBlob);
            FreeOutputBlob(ref output);
        }
    }

    private static DataBlob AllocBlob(byte[] data)
    {
        IntPtr buffer = Marshal.AllocHGlobal(data.Length);
        Marshal.Copy(data, 0, buffer, data.Length);
        return new DataBlob { cbData = data.Length, pbData = buffer };
    }

    private static byte[] CopyBlob(DataBlob blob)
    {
        if (blob.cbData <= 0 || blob.pbData == IntPtr.Zero) return Array.Empty<byte>();
        byte[] result = new byte[blob.cbData];
        Marshal.Copy(blob.pbData, result, 0, blob.cbData);
        return result;
    }

    private static void FreeInputBlob(ref DataBlob blob)
    {
        if (blob.pbData != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(blob.pbData);
            blob.pbData = IntPtr.Zero;
            blob.cbData = 0;
        }
    }

    private static void FreeOutputBlob(ref DataBlob blob)
    {
        if (blob.pbData != IntPtr.Zero)
        {
            LocalFree(blob.pbData); // DPAPI 的输出内存由 LocalAlloc 分配，必须用 LocalFree 归还
            blob.pbData = IntPtr.Zero;
            blob.cbData = 0;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn, string? szDataDescr, ref DataBlob pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn, IntPtr ppszDataDescr, ref DataBlob pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);
}

/// <summary>client.json 中 Token 字段的序列化转换器：读明文兼容旧配置，写磁盘一律 DPAPI 加密。</summary>
public sealed class ProtectedTokenConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.TokenType == JsonTokenType.String
            ? ProtectedToken.Unprotect(reader.GetString())
            : string.Empty;

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        => writer.WriteStringValue(ProtectedToken.Protect(value));
}