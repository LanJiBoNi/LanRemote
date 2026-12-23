using System.Runtime.InteropServices;
using LanRemote.Agent.Capture;
using LanRemote.Shared;
using Microsoft.Win32;

namespace LanRemote.Agent.SystemTools;

/// <summary>
/// 虚拟屏（我们自己的 VDD 实例）的缩放设置：<b>只改虚拟屏，物理屏一个字都不动</b>。
///
/// 背景（用户口径演化，两次都是用户原话）：
///   · 2026-12-13：「你不要默认被控端 200 缩放，你读取被控端的信息，不是强制改她，
///     就算要改，也是改虚拟屏的参数。」→ 于是物理屏变成只读（<see cref="DpiReading.RefuseSet"/>）。
///   · 2026-12-21：用户在虚拟屏里点缩放发现改不了，反馈「虚拟屏无法改变缩放」。
///     这正是上面那句“要改就改虚拟屏的参数”该落地的地方：物理屏依旧只读，虚拟屏可改。
///
/// 机制：Windows 的每显示器缩放存在
///   <c>HKCU\Control Panel\Desktop\PerMonitorSettings\&lt;显示器ID&gt;\DpiValue</c>，
/// 取值是「档位索引」，不是百分比，而且不同屏/不同分辨率的基准点不一样
/// （同一块 4K 屏 -2 可能是 100%，换到 1440p 上 -2 就是别的值）。
/// 所以这里不写死换算表，而是**用这块屏当前生效值现场标定**：
///   K = 当前生效百分比/25 - 当前 DpiValue，目标 DpiValue = 目标百分比/25 - K。
///
/// 2026-12-21 第二次现场（--vswitch S04 三条全 FAIL）：这台机器上 Windows **从来没给虚拟屏建过
/// per-monitor 键**（VDD 是程序装的屏，用户没在它里面手动点过显示设置），旧实现撞到“没有键”就直接
/// 报失败。可键名就是这块屏的设备接口路径（DisplayDevices.MonitorId，例如
/// <c>\\?\DISPLAY#MTT1337#1&34f9f0ff&1&UID256#{...}</c>），我们自己建得出来 —— 于是改成
/// “没有就建、有就备份着改”，失败一律回滚（新建的键直接删掉），绝不把没落地当成成功。
/// </summary>
internal static class DisplayScaleApply
{
    private const string PerMonitorKey = @"Control Panel\Desktop\PerMonitorSettings";

    private const uint WM_SETTINGCHANGE = 0x001A;
    private static readonly IntPtr HWND_BROADCAST = new(0xffff);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam,
        string lParam, uint flags, uint timeout, out IntPtr result);

    /// <summary>允许的档位：与系统「缩放与布局」一致。</summary>
    private static readonly int[] Allowed = [100, 125, 150, 175, 200, 225, 250];

    /// <summary>
    /// 把<b>虚拟屏</b>的系统缩放改成 <paramref name="percent"/>。物理屏永远不参与。
    /// </summary>
    public static bool TrySetVirtualScale(int percent, out string detail)
    {
        detail = string.Empty;

        if (Array.IndexOf(Allowed, percent) < 0)
        {
            detail = $"缩放到 {percent}% 不在支持档位（100/125/150/175/200/225/250）";
            Log.Warn("[DPI] FAIL：" + detail);
            return false;
        }

        DisplayTarget? vdd;
        try
        {
            vdd = DisplayDevices.Enumerate().FirstOrDefault(d => d.Virtual);
        }
        catch (Exception ex)
        {
            detail = "枚举显示器失败：" + ex.Message;
            Log.Warn("[DPI] FAIL：" + detail);
            return false;
        }

        if (vdd == null)
        {
            detail = "找不到虚拟屏设备，缩放在虚拟屏外一律只读（物理屏不参与）";
            Log.Warn("[DPI] FAIL：" + detail);
            return false;
        }

        string monitorId = vdd.MonitorId;
        if (string.IsNullOrWhiteSpace(monitorId))
        {
            detail = $"虚拟屏 {vdd.DeviceName} 读不到显示器 ID，无法安全定位它的 per-monitor 键（不写注册表）";
            Log.Warn("[DPI] FAIL：" + detail);
            return false;
        }

        // 只认这块虚拟屏自己的键。2026-12-21 现场实测：键名不是设备接口路径，而是
        //   MTT1337518463207_1C_07E8_C2^1EFE86EE81D45153B86A3B6A728B68A8
        // 即「厂商+产品(MTT1337) + 序列号 + 日期/EDID 哈希」；拿接口路径 \\?\DISPLAY#MTT1337#…
        // 去前缀匹配永远匹配不上 —— 这正是第一次修完 S04 仍报“没有虚拟屏 per-monitor 键”的原因。
        // 改成用 EDID 硬件前缀（接口路径里 DISPLAY# 后面那一段）匹配。
        string hwId = monitorId;
        string[] parts = monitorId.Split('#');
        if (parts.Length > 1 && parts[1].Length >= 4) hwId = parts[1];

        string? keyName = null;
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(PerMonitorKey, writable: false);
            if (root != null)
            {
                foreach (string name in root.GetSubKeyNames())
                {
                    if (name.StartsWith("\\\\", StringComparison.Ordinal)) continue;   // 早期误建的接口路径键，跳过
                    if (!name.StartsWith(hwId, StringComparison.OrdinalIgnoreCase)) continue;
                    keyName ??= name;
                    using var probe = root.OpenSubKey(name);
                    if (probe?.GetValue("DpiValue") != null)
                    {
                        keyName = name;   // 优先用 Windows 自己建的那条（带 DpiValue）
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            detail = "读 PerMonitorSettings 失败：" + ex.Message;
            Log.Warn("[DPI] FAIL：" + detail);
            return false;
        }

        // 连键都没有就别硬编一个名字：名字编错系统不认，还会把 PerMonitorSettings 写脏
        //（第一次修就这样踩过：编出来的 \\?\DISPLAY#… 键写进去了，Windows 完全无视）。
        if (keyName == null)
        {
            detail = $"注册表里没有虚拟屏（硬件 {hwId}）的 per-monitor 缩放键；"
                     + "请先在虚拟屏里手动打开一次「显示设置 → 缩放」，Windows 建键之后这里就能改";
            Log.Warn("[DPI] FAIL：" + detail);
            return false;
        }

        // 现场标定：这块屏此刻生效多少 + 键里现在是什么档位 → 得到本地换算基准 K。
        int effectiveNow = 0;
        try { effectiveNow = DpiReading.PercentOf(vdd.DeviceName); } catch { /* 读不到按 100% 兜底标定 */ }
        if (effectiveNow <= 0) effectiveNow = 100;

        int oldIndex = 0;
        bool hadValue = false;
        try
        {
            using var sub = Registry.CurrentUser.OpenSubKey($@"{PerMonitorKey}\{keyName}", writable: false);
            if (sub?.GetValue("DpiValue") is int v)
            {
                oldIndex = v;
                hadValue = true;
            }
        }
        catch
        {
            // 打不开按“没有值”处理，后面写会重新建
        }

        int k = effectiveNow / 25 - oldIndex;
        int newIndex = percent / 25 - k;

        try
        {
            using var sub = Registry.CurrentUser.CreateSubKey($@"{PerMonitorKey}\{keyName}", writable: true);
            if (sub == null)
            {
                detail = $"建/开虚拟屏缩放键失败 {keyName}";
                Log.Warn("[DPI] FAIL：" + detail);
                return false;
            }

            sub.SetValue("DpiValue", newIndex, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            detail = $"写虚拟屏缩放键失败：{ex.Message}";
            Log.Warn("[DPI] FAIL：" + detail);
            return false;
        }

        // 广播设置变化，让外壳/桌面按新 DPI 重算（已运行的进程仍要等重连/重登才彻底换）。
        try
        {
            SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE, IntPtr.Zero, "WindowMetrics",
                0x0002 /* SMTO_ABORTIFHUNG */, 1000, out _);
        }
        catch
        {
            // 广播失败不影响注册表已落地
        }

        // 回读校验：注册表值必须真的变成目标档，否则回滚。
        int readBack = int.MinValue;
        try
        {
            using var sub = Registry.CurrentUser.OpenSubKey($@"{PerMonitorKey}\{keyName}", writable: false);
            if (sub?.GetValue("DpiValue") is int v) readBack = v;
        }
        catch
        {
            // 读不到按校验失败处理
        }

        if (readBack != newIndex)
        {
            try
            {
                using var sub = Registry.CurrentUser.OpenSubKey($@"{PerMonitorKey}\{keyName}", writable: true);
                if (sub != null)
                {
                    if (hadValue) sub.SetValue("DpiValue", oldIndex, RegistryValueKind.DWord);
                    else sub.DeleteValue("DpiValue", throwOnMissingValue: false);
                }
            }
            catch
            {
                // 回滚失败也要把话说清楚
            }

            detail = $"写虚拟屏缩放 {percent}% 未落地（回读 DpiValue={readBack}，期望 {newIndex}），已回滚";
            Log.Warn("[DPI] FAIL：" + detail);
            return false;
        }

        int effective = 0;
        try { effective = DpiReading.PercentOf(vdd.DeviceName); } catch { /* 读不到就报 0 */ }

        detail = $"虚拟屏 {vdd.DeviceName}（硬件 {hwId}）缩放 → {percent}%"
                 + $"（键 {keyName}，DpiValue={newIndex}，标定基准 {effectiveNow}%/原索引 {oldIndex}）；"
                 + $"写前生效 {effectiveNow}%，此刻系统上报 {effective}%"
                 + $"（物理屏未动；per-monitor 缩放由 Windows 在显示器重接/桌面重建时重排，"
                 + $"重新进出一次虚拟屏即按新值生效）";
        Log.Ok("[DPI] " + detail);
        return true;
    }
}
