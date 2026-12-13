using Microsoft.Win32;

namespace LanRemote.Agent.Audio;

/// <summary>
/// 读 Windows「单声道音频」辅助功能开关（设置 → 辅助功能 → 音频 → 单声道音频）。
///
/// 这不是我们自己写的键，而是系统设置：打开后 audiosrv 会把左右声道在混音阶段合成一路，
/// 控制端拿到的就不再是真立体声（听感会变窄、变"糊"）。键值改了要重启音频服务或重启电脑才生效，
/// 所以这里只负责"读出来 + 让控制端提示用户"，不去偷改系统设置。
/// </summary>
public static class MonoMixProbe
{
    private const string KeyPath = @"Software\Microsoft\Multimedia\Audio";
    private const string ValueName = "AccessibilityMonoMixState";

    /// <summary>
    /// true = 被控端开着单声道音频（立体声会被系统合并）。
    /// 读不到就当没开，不误报。
    /// </summary>
    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: false);
            if (key?.GetValue(ValueName) is not int state) return false;
            return state == 1;
        }
        catch
        {
            return false;
        }
    }
}