using System.Runtime.InteropServices;

namespace LanRemote.Agent.Input;

/// <summary>
/// 剪贴板文本读写（直接 P/Invoke，避免依赖 WinForms，也不需要消息循环）。
/// </summary>
public static class NativeClipboard
{
    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0042;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint format, IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr handle);

    public static string? GetText()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(15);
                continue;
            }

            try
            {
                IntPtr handle = GetClipboardData(CF_UNICODETEXT);
                if (handle == IntPtr.Zero) return null;

                IntPtr pointer = GlobalLock(handle);
                if (pointer == IntPtr.Zero) return null;

                try
                {
                    return Marshal.PtrToStringUni(pointer);
                }
                finally
                {
                    GlobalUnlock(handle);
                }
            }
            finally
            {
                CloseClipboard();
            }
        }

        return null;
    }

    public static bool SetText(string text)
    {
        if (text == null) return false;

        int bytes = (text.Length + 1) * 2;
        IntPtr memory = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
        if (memory == IntPtr.Zero) return false;

        IntPtr target = GlobalLock(memory);
        if (target == IntPtr.Zero)
        {
            GlobalFree(memory);
            return false;
        }

        try
        {
            // 逐字符写入并补结尾 \0
            var buffer = new char[text.Length + 1];
            text.CopyTo(0, buffer, 0, text.Length);
            buffer[text.Length] = '\0';
            Marshal.Copy(buffer, 0, target, buffer.Length);
        }
        finally
        {
            GlobalUnlock(memory);
        }

        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(15);
                continue;
            }

            try
            {
                if (!EmptyClipboard()) return false;
                if (SetClipboardData(CF_UNICODETEXT, memory) == IntPtr.Zero) return false;

                // 所有权已转移给系统，不能自己 GlobalFree
                return true;
            }
            finally
            {
                CloseClipboard();
            }
        }

        GlobalFree(memory);
        return false;
    }
}