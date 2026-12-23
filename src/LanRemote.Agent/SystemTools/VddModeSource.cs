using LanRemote.Shared;
using LanRemote.Shared.Video;

namespace LanRemote.Agent.SystemTools;

/// <summary>
/// 虚拟屏（MTT Virtual Display Driver）的模式表来源。
///
/// 参考 RustDesk 的做法（src/virtual_display_manager.rs + libs/hbb_common/src/virtual_display.rs）：
/// 切分辨率之前必须先确认"这个模式在驱动模式表里"，不存在就先 <b>加模式再切</b>，
/// 绝不是静默降级成别的档。我们的驱动是 MTT VDD，模式表来自 vdd_settings.xml，
/// 加了模式要重启驱动实例（Disable/Enable 该 PnP 设备）才会被 EnumDisplaySettings 读出来。
///
/// 这里只做三件可验证的事，不做任何"猜"：
///   1) 读 XML 判断目标档是否存在；
///   2) 不存在就克隆同族节点、改宽高刷新率、原子写回（先备份）；
///   3) 重启 PnP 设备实例，等它重新枚举，再把结果如实返回（成功/需要管理员/文件不可写）。
/// </summary>
public static class VddModeSource
{
    /// <summary>MTT VDD 的配置文件（现场固定位置；也可用 LR_VDD_CONFIG 覆盖做验证）。</summary>
    public const string DefaultConfigPath = @"C:\VirtualDisplayDriver\vdd_settings.xml";

    /// <summary>虚拟屏 PnP 实例（现场：ROOT\DISPLAY\0005）。可用 LR_VDD_INSTANCE 覆盖。</summary>
    public const string DefaultInstanceId = @"ROOT\DISPLAY\0005";

    private static readonly object Gate = new();

    private static string ConfigPath
    {
        get
        {
            string? env = Environment.GetEnvironmentVariable("LR_VDD_CONFIG");
            return string.IsNullOrWhiteSpace(env) ? DefaultConfigPath : env!;
        }
    }

    private static string InstanceId
    {
        get
        {
            string? env = Environment.GetEnvironmentVariable("LR_VDD_INSTANCE");
            return string.IsNullOrWhiteSpace(env) ? DefaultInstanceId : env!;
        }
    }

    /// <summary>XML 里登记的宽高清单（读不到就空）。解析逻辑在 Shared.VddConfigXml（有单测覆盖）。</summary>
    public static List<(int W, int H, int Hz)> Parse(string path, out string detail)
    {
        try
        {
            if (!File.Exists(path))
            {
                detail = $"配置文件不存在：{path}";
                return new List<(int, int, int)>();
            }

            string xml = File.ReadAllText(path);
            var list = VddConfigXml.Parse(xml, out string d);
            detail = $"{path} {d}";
            return list;
        }
        catch (Exception ex)
        {
            detail = $"读取 {path} 失败：{ex.Message}";
            return new List<(int, int, int)>();
        }
    }

    /// <summary>XML 里是否已经有这一档（只看宽高，刷新率由驱动自己兜）。</summary>
    public static bool Contains(int width, int height, out string detail)
    {
        var modes = Parse(ConfigPath, out detail);
        foreach (var m in modes)
        {
            if (m.W == width && m.H == height) return true;
        }

        detail += $"；未找到 {width}×{height}";
        return false;
    }

    /// <summary>
    /// 确保表里有 (宽,高,刷新率) 三元组；只改文件，不重启驱动（重启由 VddProvisioner 统一做一次）。
    /// added=true 表示这次真的往表里补了一条。
    /// </summary>
    public static bool EnsureExact(int width, int height, int hz, out bool added, out bool reloadOk, out string detail)
    {
        lock (Gate)
        {
            added = false;
            reloadOk = false;
            width &= ~1;
            height &= ~1;
            if (width <= 0 || height <= 0 || hz <= 0)
            {
                detail = "非法尺寸/刷新率";
                return false;
            }

            string path = ConfigPath;
            if (!File.Exists(path))
            {
                detail = $"配置文件不存在：{path}";
                return false;
            }

            try
            {
                string xml = File.ReadAllText(path);
                string? updated = VddConfigXml.EnsureModeHz(xml, width, height, hz, out bool didAdd, out string note);
                if (updated == null)
                {
                    detail = $"改写失败：{note}";
                    Log.Warn("[VDD] " + detail);
                    return false;
                }

                if (!didAdd)
                {
                    detail = note;
                    return true;
                }

                string backup = $"{path}.bak-{DateTime.Now:yyyyMMdd-HHmmss}";
                try { File.Copy(path, backup, overwrite: true); } catch { /* 备份失败不挡主线 */ }

                string tmp = path + ".tmp";
                File.WriteAllText(tmp, updated, new System.Text.UTF8Encoding(false));
                File.Copy(tmp, path, overwrite: true);
                try { File.Delete(tmp); } catch { /* 忽略 */ }

                added = true;
                detail = $"{note}（备份 {System.IO.Path.GetFileName(backup)}）";
                Log.Info("[VDD] " + detail);
                return true;
            }
            catch (Exception ex)
            {
                detail = $"改写 {path} 失败：{ex.Message}（多为只读/无权限）";
                Log.Warn("[VDD] " + detail);
                return false;
            }
        }
    }

    /// <summary>
    /// 确保 XML 里有这一档：有 → 什么都不做（返回 true）；没有 → 加进去并重启驱动。
    /// added=true 表示本次真的改了文件。reloadOk=false 表示文件改了但驱动没重载成功
    /// （多为没有管理员权限），调用方必须把它当失败如实上报，不能以为模式已经可用。
    /// </summary>
    public static bool Ensure(int width, int height, int hz, out bool added, out bool reloadOk, out string detail)
    {
        lock (Gate)
        {
            added = false;
            reloadOk = false;
            width &= ~1;
            height &= ~1;
            if (width <= 0 || height <= 0)
            {
                detail = "非法尺寸";
                return false;
            }

            string path = ConfigPath;
            var modes = Parse(path, out string parseDetail);

            if (!File.Exists(path))
            {
                detail = parseDetail.Length > 0 ? parseDetail : $"配置文件不存在：{path}";
                return false;
            }

            bool present = false;
            foreach (var m in modes)
            {
                if (m.W == width && m.H == height) { present = true; break; }
            }

            if (present)
            {
                detail = $"模式已存在：{width}×{height}（{parseDetail}）";
                return true;
            }

            if (!TryAddMode(path, width, height, hz <= 0 ? 60 : hz, out string addDetail))
            {
                detail = addDetail;
                return false;
            }

            added = true;
            detail = addDetail;

            reloadOk = ReloadDriver(out string reloadDetail);
            detail += "；" + reloadDetail;
            return true;
        }
    }

    /// <summary>把模式节点克隆一份写回 XML（先备份，原子替换）。结构判定在 Shared.VddConfigXml。</summary>
    private static bool TryAddMode(string path, int width, int height, int hz, out string detail)
    {
        try
        {
            string xml = File.ReadAllText(path);
            string? updated = VddConfigXml.EnsureMode(xml, width, height, hz, out bool added, out string note);
            if (updated == null)
            {
                detail = $"改写 {path} 失败：{note}";
                Log.Warn("[VDD] " + detail);
                return false;
            }

            if (!added)
            {
                detail = note;
                return true;
            }

            string backup = $"{path}.bak-{DateTime.Now:yyyyMMdd-HHmmss}";
            try { File.Copy(path, backup, overwrite: false); } catch { /* 备份失败不挡主线 */ }

            string tmp = path + ".tmp";
            File.WriteAllText(tmp, updated);
            File.Copy(tmp, path, overwrite: true);
            try { File.Delete(tmp); } catch { /* 忽略 */ }

            detail = $"{note}（{path}，备份 {System.IO.Path.GetFileName(backup)}）";
            Log.Info("[VDD] " + detail);
            return true;
        }
        catch (Exception ex)
        {
            detail = $"改写 {path} 失败：{ex.Message}（多为文件只读/无权限）";
            Log.Warn("[VDD] " + detail);
            return false;
        }
    }

    /// <summary>重启虚拟屏设备实例，让新加的模式表被驱动真正载入。与 ReplugFull 共用 Gate，避免并发重插同一实例。</summary>
    public static bool ReloadDriver(out string detail)
    {
        lock (Gate)
        {
            var sb = new System.Text.StringBuilder();

            var (code, output) = Run("pnputil.exe", $"/restart-device \"{InstanceId}\"");
            sb.Append($"restart-device → exit={code} {Trim(output)}");
            bool ok = code == 0;

            if (!ok)
            {
                // 有些系统对 IddCx 设备不接受 restart，退回 disable + enable
                var (c1, o1) = Run("pnputil.exe", $"/disable-device \"{InstanceId}\" /force");
                sb.Append($"；disable-device → exit={c1} {Trim(o1)}");
                var (c2, o2) = Run("pnputil.exe", $"/enable-device \"{InstanceId}\"");
                sb.Append($"；enable-device → exit={c2} {Trim(o2)}");
                ok = c1 == 0 && c2 == 0;
            }

            if (!ok)
            {
                detail = $"驱动没重启成功（需要管理员权限，或实例号 {InstanceId} 不对）：{sb}";
                Log.Warn("[VDD] " + detail);
                return false;
            }

            // 给驱动一点时间把新表挂上去；之后由调用方用 EnumDisplaySettings 轮询"模式真的出现了"才算数
            Thread.Sleep(1200);
            detail = $"驱动已重启（{sb}）";
            Log.Info("[VDD] " + detail);
            return true;
        }
    }

    /// <summary>
    /// 完整重插虚拟屏实例：直接 disable→enable（不先走 restart-device）。
    /// 用于实例已被禁用（Code 22）或 IddCx 会话退化、restart 拉不活的场景。
    /// disable 失败不阻塞（设备可能本就处于禁用态），以 enable 退出码为准；
    /// 调用方需具备 LocalSystem / 管理员身份，否则两步都会被拒绝。
    /// </summary>
    public static bool ReplugFull(out string detail)
    {
        lock (Gate)
        {
            var sb = new System.Text.StringBuilder();

            var (c1, o1) = Run("pnputil.exe", $"/disable-device \"{InstanceId}\" /force");
            sb.Append($"disable-device → exit={c1} {Trim(o1)}");
            Thread.Sleep(800);

            var (c2, o2) = Run("pnputil.exe", $"/enable-device \"{InstanceId}\"");
            sb.Append($"；enable-device → exit={c2} {Trim(o2)}");

            bool ok = c2 == 0;
            if (!ok)
            {
                detail = $"虚拟屏完整重插失败（需要 LocalSystem/管理员，或实例号 {InstanceId} 不对）：{sb}";
                Log.Warn("[VDD] " + detail);
                return false;
            }

            // 等 IddCx 会话重新挂桌面；之后由调用方用 CCD/GDI 探针复核模式表是否回来。
            Thread.Sleep(1200);
            detail = $"虚拟屏已完整重插（{sb}）";
            Log.Info("[VDD] " + detail);
            return true;
        }
    }

    private static (int Code, string Output) Run(string exe, string args)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            var p = System.Diagnostics.Process.Start(psi);
            if (p == null) return (-1, "启动失败");
            string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            if (!p.WaitForExit(15_000))
            {
                try { p.Kill(); } catch { /* 忽略 */ }
                return (-2, "超时");
            }

            return (p.ExitCode, output);
        }
        catch (Exception ex)
        {
            return (-3, ex.Message);
        }
    }

    private static string Trim(string s)
    {
        s = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length > 160 ? s[..160] : s;
    }
}
