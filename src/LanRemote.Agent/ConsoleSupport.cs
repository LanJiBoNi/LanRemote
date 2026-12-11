using System.Runtime.InteropServices;
using System.Text;

namespace LanRemote.Agent;

/// <summary>
/// 单 exe 双角色带来的新问题：LanRemote.exe 是 GUI 子系统（WPF），没有控制台，
/// 而被控端要靠控制台把"连接码、本机地址、连接串"告诉操作者。
/// 这里在需要时把父进程的控制台接过来；父进程已重定向 stdout（脚本抓日志）时什么都不做，
/// 否则会把 run-bench 这类脚本的日志抢走。
/// </summary>
internal static class ConsoleSupport
{
    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    public static void Ensure()
    {
        try
        {
            if (Console.IsOutputRedirected) return;
            if (GetConsoleWindow() != IntPtr.Zero) return;

            if (!AttachConsole(AttachParentProcess) && !AllocConsole()) return;
            Rebind();
        }
        catch
        {
            // 拿不到控制台就只写日志，功能不受影响
        }
    }

    private static void Rebind()
    {
        var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false))
        {
            AutoFlush = true,
        };
        Console.SetOut(writer);
    }
}