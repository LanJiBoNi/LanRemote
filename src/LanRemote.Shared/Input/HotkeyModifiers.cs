namespace LanRemote.Shared.Input;

/// <summary>
/// 修饰键虚拟键归类（纯规则，无 UI 依赖，可单测）。
///
/// 必须同时认"通用码"和"左右专属码"：
/// - WH_KEYBOARD_LL 低级钩子在最底层上报的是左右专属码（VK_LCONTROL=0xA2 / VK_RCONTROL=0xA3、
///   VK_LMENU=0xA4 / VK_RMENU=0xA5、VK_LSHIFT=0xA0 / VK_RSHIFT=0xA1）；
/// - WM_KEYDOWN / WM_SYSKEYDOWN 等投递层消息会被系统合并成通用码（VK_CONTROL=0x11、
///   VK_MENU=0x12、VK_SHIFT=0x10）。
/// 只认其中一组，另一组路径下修饰状态就会一直停在 false，安全快捷键判定永不命中。
/// </summary>
public static class HotkeyModifiers
{
    /// <summary>是否为 Ctrl（通用 0x11 或左右 0xA2/0xA3）。</summary>
    public static bool IsCtrl(uint vk) => vk is 0x11 or 0xA2 or 0xA3;

    /// <summary>是否为 Alt（通用 0x12 或左右 0xA4/0xA5）。</summary>
    public static bool IsAlt(uint vk) => vk is 0x12 or 0xA4 or 0xA5;

    /// <summary>是否为 Shift（通用 0x10 或左右 0xA0/0xA1）。</summary>
    public static bool IsShift(uint vk) => vk is 0x10 or 0xA0 or 0xA1;
}
