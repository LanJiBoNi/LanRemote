using LanRemote.Shared;
using LanRemote.Shared.Audio;
using LanRemote.Shared.Input;
using LanRemote.Shared.Roles;
using LanRemote.Shared.Video;
using LanRemote.Shared.Net;
using LanRemote.Shared.Diag;
using LanRemote.Agent.SystemTools;
using LanRemote.Agent.Diag;
using LanRemote.UnitTests;

// 纯策略单元测试：不引第三方框架（构建机可能没外网），退出码 = 失败数。
// 只测"给定输入必须给确定输出"的东西：档位规则、角色解析、身份档案。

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

var t = new Tests();

// ───────────────── 帧率档位（QualityLadder） ─────────────────

Console.WriteLine("QualityLadder");

// 契约 1：降档只降一档，绝不跨档。原实现 60→30 的腰斩就是靠这条挡住。
foreach (var (from, to) in new[] { (60, 50), (50, 45), (45, 40), (40, 30), (240, 165) })
{
    Check($"{from} 降一档得到 {to}", QualityLadder.NextLower(from) == to, $"实际 {QualityLadder.NextLower(from)}");
}

// 契约 2：升档同理，且不能被降档再升档"吃掉"档位（往返不漂移）。
foreach (var (low, high) in new[] { (50, 60), (30, 40), (120, 144), (165, 240) })
{
    Check($"{low} 升一档得到 {high}", QualityLadder.NextHigher(low) == high, $"实际 {QualityLadder.NextHigher(low)}");
    Check($"{low} 升档后降档回到原档", QualityLadder.NextLower(QualityLadder.NextHigher(low)) == low);
}

// 契约 3：边界不越界、不返回非法值。
Check("最低档再降仍是 30", QualityLadder.NextLower(30) == 30, $"实际 {QualityLadder.NextLower(30)}");
Check("最高档再升仍是 240", QualityLadder.NextHigher(240) == 240, $"实际 {QualityLadder.NextHigher(240)}");

// 契约 4：表外帧率（例如用户手填 75）也要落到合法档位。
Check("75 降档落到 60", QualityLadder.NextLower(75) == 60, $"实际 {QualityLadder.NextLower(75)}");
Check("75 升档落到 90", QualityLadder.NextHigher(75) == 90, $"实际 {QualityLadder.NextHigher(75)}");
Check("75 夹取得到 60", QualityLadder.Clamp(75) == 60, $"实际 {QualityLadder.Clamp(75)}");
Check("10 夹取得到 30", QualityLadder.Clamp(10) == 30, $"实际 {QualityLadder.Clamp(10)}");
Check("999 夹取得到 240", QualityLadder.Clamp(999) == 240, $"实际 {QualityLadder.Clamp(999)}");

// 契约 5：表必须严格递增且无重复（否则 NextHigher/NextLower 会死循环或跳档）。
Check("档位表严格递增", t.IsStrictlyIncreasing(QualityLadder.Fps));
Check("默认帧率在表内", QualityLadder.IsValid(QualityLadder.DefaultFps));

// ───────────────── 角色解析（PeerRoles） ─────────────────

Console.WriteLine("PeerRoles");

Check("controller → 主控", PeerRoles.TryParse("controller", out var r1) && r1 == PeerRole.Controller);
Check("Controller 大小写不敏感", PeerRoles.TryParse("Controller", out var r2) && r2 == PeerRole.Controller);
Check("主控端 → 主控", PeerRoles.TryParse("主控端", out var r3) && r3 == PeerRole.Controller);
Check("controlled → 被控", PeerRoles.TryParse("controlled", out var r4) && r4 == PeerRole.Controlled);
Check("被控端 → 被控", PeerRoles.TryParse("被控端", out var r5) && r5 == PeerRole.Controlled);
Check("空值返回 false", !PeerRoles.TryParse("", out _));
Check("垃圾值返回 false 而不是默认主控", !PeerRoles.TryParse("controll", out _));
Check("往返：主控 → 文本 → 主控",
    PeerRoles.TryParse(PeerRoles.ToArgument(PeerRole.Controller), out var r6) && r6 == PeerRole.Controller);

// 命令行两写法都要认，否则脚本里写哪种全看运气。
Check("--role=controller", PeerRoles.ReadFromArguments(new[] { "--role=controller" }) == "controller");
Check("--role controlled", PeerRoles.ReadFromArguments(new[] { "--role", "controlled" }) == "controlled");
Check("没有 --role 时返回 null", PeerRoles.ReadFromArguments(new[] { "--port", "8765" }) == null);

// ───────────────── 尺寸策略（RenderSizePolicy） ─────────────────

Console.WriteLine("RenderSizePolicy");

// 契约 1：原生模式下编码尺寸 = 被控端分辨率，且渲染不超过上限。
var native = RenderSizePolicy.Resolve(3440, 1440, OutputSizeMode.Native, 100, 0, 0);
Check("原生：编码宽 = 3440", native.EncW == 3440, native.EncW.ToString());
Check("原生：渲染宽被压到 2560", native.RenW == 2560, native.RenW.ToString());
Check("原生：渲染等比不失真", Math.Abs(native.RenH - 1072) <= 2, native.RenH.ToString());

// 契约 2（2026-12-13 口径重写）：编码尺寸恒等于被控端屏的实际像素——
// 不管用户选的是「跟随当前显示屏」还是「其他分辨率」，encode 都只跟 nativeW/nativeH 走，
// 不再按本机屏 contain-fit、不再乘百分比、不再卡 3840。百分比只影响本机渲染像素。
var upscaleCase = RenderSizePolicy.Resolve(3440, 1440, OutputSizeMode.ClientScreen, 100, 3840, 2160);
Check("编码尺寸只认被控端实际像素（本机屏更大也不放大编码）",
    upscaleCase.EncW == 3440 && upscaleCase.EncH == 1440, $"{upscaleCase.EncW}x{upscaleCase.EncH}");

var upscaleCap = RenderSizePolicy.Resolve(5120, 2880, OutputSizeMode.Custom, 100, 0, 0);
Check("5K 档编码原样 5120×2880（不再被 3840 上限缩掉）",
    upscaleCap.EncW == 5120 && upscaleCap.EncH == 2880, $"{upscaleCap.EncW}x{upscaleCap.EncH}");

var fitScreen = RenderSizePolicy.Resolve(2560, 1600, OutputSizeMode.ClientScreen, 100, 3440, 1440);
Check("本机屏 3440×1440 + 被控端 2560×1600 → 编码仍是 2560×1600（不再是 2304×1440）",
    fitScreen.EncW == 2560 && fitScreen.EncH == 1600, $"{fitScreen.EncW}x{fitScreen.EncH}");

// 契约 4：宽高必须偶数（4:2:0 编码器的硬要求，奇数会直接起不来）。
var odd = RenderSizePolicy.Resolve(3441, 1441, OutputSizeMode.Native, 100, 0, 0);
Check("奇数输入被抹成偶数", odd.EncW % 2 == 0 && odd.EncH % 2 == 0 && odd.RenW % 2 == 0 && odd.RenH % 2 == 0,
    $"{odd.EncW}x{odd.EncH} / {odd.RenW}x{odd.RenH}");

// 契约 5：百分比只缩"本机渲染"，编码尺寸一个字都不许动。
var wide = RenderSizePolicy.Resolve(5120, 2880, OutputSizeMode.Native, 100, 0, 0);
Check("超宽屏编码宽不被缩（5120 原样）", wide.EncW == 5120, wide.EncW.ToString());
var half = RenderSizePolicy.Resolve(1920, 1080, OutputSizeMode.Native, 50, 0, 0);
Check("50% 只缩渲染：编码仍 1920×1080、渲染 960×540",
    half.EncW == 1920 && half.EncH == 1080 && half.RenW == 960 && half.RenH == 540,
    $"enc {half.EncW}x{half.EncH} / ren {half.RenW}x{half.RenH}");

// 契约 6：非法输入必须返回 0（调用方据此跳过启动，而不是拿 0 尺寸去开编码器）。
var invalid = RenderSizePolicy.Resolve(0, 0, OutputSizeMode.Native, 100, 0, 0);
Check("非法分辨率返回 0", invalid.EncW == 0 && invalid.RenW == 0);

// ───────────────── 身份档案（RoleProfile） ─────────────────

Console.WriteLine("RoleProfile");

string temp = Path.Combine(Path.GetTempPath(), $"lr-role-{Guid.NewGuid():N}.json");

var saved = new RoleProfile { Role = PeerRole.Controlled, Name = "MENGYAN", Port = 8765, LastHost = "192.168.31.8" };
Check("保存成功", saved.Save(temp));

var loaded = RoleProfile.Load(temp, out string? loadError);
Check("读取无错误", loadError == null, loadError);
Check("角色往返一致", loaded.Role == PeerRole.Controlled, loaded.Role.ToString());
Check("名称往返一致", loaded.Name == "MENGYAN");
Check("端口往返一致", loaded.Port == 8765);

// 命令行优先于档案：这是"临时切角色不污染配置"的前提。
var fromArgs = RoleProfile.Resolve(new[] { "--role=controller" }, out _);
Check("--role 覆盖档案", fromArgs.Role == PeerRole.Controller, fromArgs.Role.ToString());

// 档案损坏不能拦住启动：退回默认值 + 给出原因。
File.WriteAllText(temp, "{ this is not json");
var broken = RoleProfile.Load(temp, out string? brokenError);
Check("坏档案退回默认角色", broken.Role == PeerRole.Controller);
Check("坏档案给出错误说明", !string.IsNullOrEmpty(brokenError));

File.Delete(temp);

// ───────────────── 版本闸门（VersionStamp） ─────────────────

Console.WriteLine("VersionStamp");

Check("同版本判为一致", VersionStamp.Same("1.1.0", "1.1.0"));
Check("v 前缀不影响判定", VersionStamp.Same("v1.1.0", "1.1.0"));
Check("空版本绝不算一致（老程序不能被当成同版本）", !VersionStamp.Same("", "1.1.0"));
Check("1.1.0 比 1.0.9 新", VersionStamp.Compare("1.1.0", "1.0.9") > 0);
Check("1.0.9 比 1.1.0 旧", VersionStamp.Compare("1.0.9", "1.1.0") < 0);
Check("1.10.0 比 1.9.0 新（不能退化成字符串比较）", VersionStamp.Compare("1.10.0", "1.9.0") > 0);
Check("未知版本有可读文案", VersionStamp.DisplayOf("") == "未知版本");
Check("垃圾版本号不抛异常", VersionStamp.Compare("abc", "1.0.0") != 0);

// ───────────────── 握手里的版本字段 ─────────────────

Console.WriteLine("VersionHandshake");

var hello = new HelloMessage { AppVersion = VersionStamp.Version, ClientTicksMs = 12345 };
var helloBack = HelloMessage.Parse(hello.Serialize());
Check("Hello 版本号往返", helloBack.AppVersion == VersionStamp.Version, helloBack.AppVersion);
Check("Hello 时钟字段不被版本号挤掉", helloBack.ClientTicksMs == 12345, helloBack.ClientTicksMs.ToString());

var ack = new HelloAckMessage
{
    Status = HelloStatus.Ok,
    HostName = "MENGYAN",
    DeviceId = "abc",
    BuildTicksUtc = 123,
    AppVersion = VersionStamp.Version,
    ClientPackagePath = @"E:\Agent\LanRemote.Client.exe",
    ClientPackageSize = 33_000_000,
};
var ackBack = HelloAckMessage.Parse(ack.Serialize());
Check("HelloAck 版本号往返", ackBack.AppVersion == VersionStamp.Version, ackBack.AppVersion);
Check("HelloAck 控制端包路径往返", ackBack.ClientPackagePath.EndsWith("LanRemote.Client.exe"), ackBack.ClientPackagePath);
Check("HelloAck 控制端包大小往返", ackBack.ClientPackageSize == 33_000_000, ackBack.ClientPackageSize.ToString());
Check("HelloAck 老字段没被挤坏", ackBack.HostName == "MENGYAN" && ackBack.DeviceId == "abc" && ackBack.BuildTicksUtc == 123);

// 老程序的包（没有版本号那几段）必须还能解析：否则一升级就连不上旧机器。
var legacyAck = new SpanWriter(64);
legacyAck.U8((byte)HelloStatus.Ok);
legacyAck.U8(1);
legacyAck.Str("OLD");
legacyAck.U8(0);
legacyAck.U8(0);
legacyAck.U8(60);
legacyAck.U8(0);
legacyAck.Str("");
legacyAck.U16(0);
legacyAck.Str("");
legacyAck.I64(0);
var legacyParsed = HelloAckMessage.Parse(legacyAck.ToArray());
Check("老格式 HelloAck 解析不崩", legacyParsed.Status == HelloStatus.Ok);
Check("老格式 HelloAck 版本号为空", legacyParsed.AppVersion.Length == 0, legacyParsed.AppVersion);
Check("老格式 HelloAck 没有控制端包", legacyParsed.ClientPackagePath.Length == 0);

// ───────────────── 对齐字段尾追兼容（D2） ─────────────────
// 新字段只在尾部追加：旧版本短 payload 必须仍能解析（不抛异常、HasClockAlignment=false），
// 新版本往返时 ClockAligned/ClockOffsetMs/HasClockAlignment 回填一致。
Console.WriteLine("HelloAck 时钟对齐字段");

var alignedAck = new HelloAckMessage
{
    Status = HelloStatus.Ok,
    HostName = "MENGYAN",
    DeviceId = "abc",
    BuildTicksUtc = 123,
    AppVersion = VersionStamp.Version,
    ClockAligned = true,
    ClockOffsetMs = -37,
};
var alignedBack = HelloAckMessage.Parse(alignedAck.Serialize());
Check("对齐标记 ClockAligned 往返一致", alignedBack.ClockAligned, alignedBack.ClockAligned.ToString());
Check("对齐偏移 ClockOffsetMs 往返一致", alignedBack.ClockOffsetMs == -37, alignedBack.ClockOffsetMs.ToString());
Check("带回对齐标记 HasClockAlignment=true", alignedBack.HasClockAlignment, alignedBack.HasClockAlignment.ToString());

// 截掉尾部 6 字节（1 U8 对齐位 + 4 I32 偏移 + 1 U8 后端字节），模拟旧版本只写到 ScalePercent 的短 payload。
var alignedBytes = alignedAck.Serialize();
var legacyTailPayload = alignedBytes[..^6];
HelloAckMessage legacyAlign;
try
{
    legacyAlign = HelloAckMessage.Parse(legacyTailPayload);
    Check("截断 payload 解析不抛异常", true);
}
catch (Exception ex)
{
    legacyAlign = new HelloAckMessage();
    Check("截断 payload 解析不抛异常", false, ex.Message);
}
Check("截断 payload 缺省 HasClockAlignment=false", !legacyAlign.HasClockAlignment);
Check("截断 payload 对齐位缺省 false", !legacyAlign.ClockAligned);
Check("截断 payload 偏移缺省 0", legacyAlign.ClockOffsetMs == 0, legacyAlign.ClockOffsetMs.ToString());

// ───────────────── 显示器记录旧线顺序兼容（紧急阻断修复） ─────────────────
// 记录前缀严格保持旧顺序：I32 X, I32 Y, U16 W, U16 H, U8 Primary, Str Name；
// Hz/ScalePercent/Dpi 走消息级并行尾段，旧短载荷解析三字段缺省 0，不得把 Name 长度前缀误读成 U16。
Console.WriteLine("MonitorInfo 旧线顺序兼容");

// ① 手工按旧布局写一条记录，Read 必须把几何/主/名字读对，三新字段缺省 0。
var legacyMon = new SpanWriter(32);
legacyMon.I32(-1920);
legacyMon.I32(0);
legacyMon.U16(1920);
legacyMon.U16(1080);
legacyMon.U8(1);
legacyMon.Str("\\\\.\\DISPLAY1");
var legacyMonReader = new SpanReader(legacyMon.ToArray());
var legacyMonInfo = MonitorInfo.Read(ref legacyMonReader);
Check("旧布局记录：几何/主显/名字读对",
    legacyMonInfo.X == -1920 && legacyMonInfo.Y == 0 && legacyMonInfo.Width == 1920
    && legacyMonInfo.Height == 1080 && legacyMonInfo.Primary && legacyMonInfo.Name == @"\\.\DISPLAY1",
    $"{legacyMonInfo.Name} {legacyMonInfo.Width}x{legacyMonInfo.Height}");
Check("旧布局记录：Hz/Scale/Dpi 缺省 0",
    legacyMonInfo.Hz == 0 && legacyMonInfo.ScalePercent == 0 && legacyMonInfo.Dpi == 0);

// ② 新布局往返：两台显示器，尾段按索引对齐，Hz/Scale/Dpi 不串屏。
var rtMonitors = new List<MonitorInfo>
{
    new() { X = 0, Y = 0, Width = 2560, Height = 1600, Primary = true, Hz = 120, ScalePercent = 200, Dpi = 192, Name = @"\\.\DISPLAY1" },
    new() { X = 2560, Y = 0, Width = 1920, Height = 1080, Primary = false, Hz = 60, ScalePercent = 100, Dpi = 96, Name = @"\\.\DISPLAY2" },
};
var rtAck = new HelloAckMessage { Status = HelloStatus.Ok, HostName = "MENGYAN", Monitors = rtMonitors };
var rtAckBack = HelloAckMessage.Parse(rtAck.Serialize());
Check("新布局往返：两台显示器数量一致", rtAckBack.Monitors.Count == 2, rtAckBack.Monitors.Count.ToString());
if (rtAckBack.Monitors.Count == 2)
{
    var m1 = rtAckBack.Monitors[0];
    var m2 = rtAckBack.Monitors[1];
    Check("新布局往返：首台 Hz/Scale/Dpi 一致且不串屏",
        m1.Hz == 120 && m1.ScalePercent == 200 && m1.Dpi == 192 && m1.Name == @"\\.\DISPLAY1",
        $"{m1.Name} {m1.Hz}/{m1.ScalePercent}/{m1.Dpi}");
    Check("新布局往返：次台 Hz/Scale/Dpi 一致且不串屏",
        m2.Hz == 60 && m2.ScalePercent == 100 && m2.Dpi == 96 && m2.Name == @"\\.\DISPLAY2",
        $"{m2.Name} {m2.Hz}/{m2.ScalePercent}/{m2.Dpi}");
}

// ③ 截掉尾段（count×6 显示器字节 + 1 后端字节）模拟旧被控端：解析不抛异常，三字段缺省 0，其余字段正确。
var rtBytes = rtAck.Serialize();
var tailLen = rtMonitors.Count * 6 + 1;
HelloAckMessage strippedAck;
try
{
    strippedAck = HelloAckMessage.Parse(rtBytes[..^tailLen]);
    Check("截尾段 HelloAck 解析不抛异常", true);
}
catch (Exception ex)
{
    strippedAck = new HelloAckMessage();
    Check("截尾段 HelloAck 解析不抛异常", false, ex.Message);
}
Check("截尾段：显示器数量与几何保留",
    strippedAck.Monitors.Count == 2 && strippedAck.Monitors[0].Width == 2560 && strippedAck.Monitors[1].Name == @"\\.\DISPLAY2");
Check("截尾段：Hz/Scale/Dpi 缺省 0",
    strippedAck.Monitors.All(m => m.Hz == 0 && m.ScalePercent == 0 && m.Dpi == 0));

// ───────────────── 输入后端尾段字节（E1） ─────────────────
// 新字段在消息最末追加：往返回填一致；旧短载荷缺省 MSG（0），不抛异常。
Console.WriteLine("HelloAck 输入后端字节");

var backendAck = new HelloAckMessage { Status = HelloStatus.Ok, HostName = "MENGYAN", InputBackend = InputBackendKind.Vhid };
var backendBack = HelloAckMessage.Parse(backendAck.Serialize());
Check("输入后端 VHID 往返一致", backendBack.InputBackend == InputBackendKind.Vhid, backendBack.InputBackend.ToString());

// 截掉最末 1 字节（后端字节）：模拟旧被控端没带这段，缺省 MSG。
var backendBytes = backendAck.Serialize();
HelloAckMessage noBackend;
try
{
    noBackend = HelloAckMessage.Parse(backendBytes[..^1]);
    Check("缺后端字节 payload 解析不抛异常", true);
}
catch (Exception ex)
{
    noBackend = new HelloAckMessage();
    Check("缺后端字节 payload 解析不抛异常", false, ex.Message);
}
Check("缺后端字节缺省 MSG", noBackend.InputBackend == InputBackendKind.Msg, noBackend.InputBackend.ToString());
Check("完全旧格式 HelloAck 缺省 MSG", legacyParsed.InputBackend == InputBackendKind.Msg, legacyParsed.InputBackend.ToString());

// ④ DisplayInfoMessage 同口径：新往返一致；截尾段旧载荷三字段缺省 0。
var diMsg = new DisplayInfoMessage { ActiveMonitor = 1, Monitors = rtMonitors };
var diBack = DisplayInfoMessage.Parse(diMsg.Serialize());
Check("DisplayInfo 往返：Hz/Scale/Dpi 一致",
    diBack.Monitors.Count == 2 && diBack.Monitors[0].Hz == 120 && diBack.Monitors[1].Dpi == 96,
    $"{diBack.Monitors.Count} 台");
var diBytes = diMsg.Serialize();
var diTailLen = rtMonitors.Count * 6;
DisplayInfoMessage diStripped;
try
{
    diStripped = DisplayInfoMessage.Parse(diBytes[..^diTailLen]);
    Check("DisplayInfo 截尾段解析不抛异常", true);
}
catch (Exception ex)
{
    diStripped = new DisplayInfoMessage();
    Check("DisplayInfo 截尾段解析不抛异常", false, ex.Message);
}
Check("DisplayInfo 截尾段：三字段缺省 0",
    diStripped.Monitors.All(m => m.Hz == 0 && m.ScalePercent == 0 && m.Dpi == 0));

// ───────────────── 记录内 2 字节旧中间态双布局回退（紧急阻断第二轮） ─────────────────
// 线上未提交中间态：Primary 与 Name 之间写过 2 字节记录内 Hz；新端必须能回退解析，不抛越界。
Console.WriteLine("MonitorInfo 记录内 Hz 双布局回退");

// ① 候选 A：记录内 U16 Hz=60 + Str Name。
var legacyA = new SpanWriter(32);
legacyA.I32(0);
legacyA.I32(0);
legacyA.U16(2560);
legacyA.U16(1600);
legacyA.U8(1);
legacyA.U16(60);
legacyA.Str(@"\\.\DISPLAY1");
var legacyARead = new SpanReader(legacyA.ToArray());
var legacyAInfo = MonitorInfo.Read(ref legacyARead);
Check("旧中间态A：几何/主显/名字读对",
    legacyAInfo.X == 0 && legacyAInfo.Y == 0 && legacyAInfo.Width == 2560 && legacyAInfo.Height == 1600
    && legacyAInfo.Primary && legacyAInfo.Name == @"\\.\DISPLAY1",
    legacyAInfo.Name);
Check("旧中间态A：Hz=60、Scale/Dpi 缺省 0",
    legacyAInfo.Hz == 60 && legacyAInfo.ScalePercent == 0 && legacyAInfo.Dpi == 0, legacyAInfo.Hz.ToString());

// ② 候选 B：记录内 U8 Hz=60 + 保留 U8=00。
var legacyB = new SpanWriter(32);
legacyB.I32(0);
legacyB.I32(0);
legacyB.U16(1920);
legacyB.U16(1080);
legacyB.U8(0);
legacyB.U8(60);
legacyB.U8(00);
legacyB.Str(@"\\.\DISPLAY2");
var legacyBRead = new SpanReader(legacyB.ToArray());
var legacyBInfo = MonitorInfo.Read(ref legacyBRead);
Check("旧中间态B：Hz=首字节 60", legacyBInfo.Hz == 60 && legacyBInfo.Name == @"\\.\DISPLAY2", legacyBInfo.Hz.ToString());

// ③ 候选 B 保留字节非 0：Hz 不得被第二字节放大。
var legacyB2 = new SpanWriter(32);
legacyB2.I32(0);
legacyB2.I32(0);
legacyB2.U16(1920);
legacyB2.U16(1080);
legacyB2.U8(0);
legacyB2.U8(60);
legacyB2.U8(0x07);
legacyB2.Str(@"\\.\DISPLAY2");
var legacyB2Read = new SpanReader(legacyB2.ToArray());
var legacyB2Info = MonitorInfo.Read(ref legacyB2Read);
Check("旧中间态B：非0保留字节不放大 Hz", legacyB2Info.Hz == 60 && legacyB2Info.Hz != 0x073C, legacyB2Info.Hz.ToString());

// ④ 基线 114 字节口径手工构造 HelloAck（记录内 2 字节 Hz，尾段无并行尾段、无时钟对齐块）。
var baselineAck = new SpanWriter(128);
baselineAck.U8(0); // Status Ok
baselineAck.U8(1); // Encrypted
baselineAck.Str("MENGYAN");
baselineAck.U8((byte)VideoCodec.H265);
baselineAck.U8(0); // ActiveMonitor
baselineAck.U8(60); // Fps
baselineAck.U8(1); // count
baselineAck.I32(0);
baselineAck.I32(0);
baselineAck.U16(2560);
baselineAck.U16(1600);
baselineAck.U8(1);
baselineAck.U16(60);
baselineAck.Str(@"\\.\DISPLAY1");
baselineAck.Str(""); // Message
baselineAck.U16(0x2BFF); // Capabilities
baselineAck.Str("46c7f6bd-1234-4567-89ab-cdef000000f3"); // DeviceId
baselineAck.I64(0); // BuildTicksUtc
baselineAck.Str("1.1.11"); // AppVersion
baselineAck.Str(""); // ClientPackagePath
baselineAck.I64(0); // ClientPackageSize
baselineAck.U16(200); // ScalePercent
var baselineParsed = HelloAckMessage.Parse(baselineAck.ToArray());
Check("基线报文：HostName/Codec/Fps 读对",
    baselineParsed.HostName == "MENGYAN" && baselineParsed.Codec == VideoCodec.H265 && baselineParsed.Fps == 60,
    $"{baselineParsed.HostName} {baselineParsed.Codec} {baselineParsed.Fps}");
Check("基线报文：记录内 Hz=60、消息级 ScalePercent=200",
    baselineParsed.Monitors.Count == 1 && baselineParsed.Monitors[0].Hz == 60
    && baselineParsed.ScalePercent == 200 && baselineParsed.Monitors[0].Name == @"\\.\DISPLAY1",
    $"{baselineParsed.Monitors[0].Hz}/{baselineParsed.ScalePercent}");
Check("基线报文：时钟对齐缺省 false、并行尾段缺省 0",
    !baselineParsed.HasClockAlignment && baselineParsed.Monitors[0].ScalePercent == 0 && baselineParsed.Monitors[0].Dpi == 0);

// ⑤ 两台旧中间态记录：尾段缺省下按索引对齐，不串位。
var twoLegacy = new SpanWriter(128);
twoLegacy.U8(0);
twoLegacy.U8(1);
twoLegacy.Str("MENGYAN");
twoLegacy.U8((byte)VideoCodec.H265);
twoLegacy.U8(0);
twoLegacy.U8(60);
twoLegacy.U8(2);
twoLegacy.I32(0); twoLegacy.I32(0); twoLegacy.U16(2560); twoLegacy.U16(1600); twoLegacy.U8(1); twoLegacy.U16(60); twoLegacy.Str(@"\\.\DISPLAY1");
twoLegacy.I32(2560); twoLegacy.I32(0); twoLegacy.U16(1920); twoLegacy.U16(1080); twoLegacy.U8(0); twoLegacy.U16(144); twoLegacy.Str(@"\\.\DISPLAY2");
twoLegacy.Str("");
var twoLegacyParsed = HelloAckMessage.Parse(twoLegacy.ToArray());
Check("两台旧记录：数量与索引对齐",
    twoLegacyParsed.Monitors.Count == 2
    && twoLegacyParsed.Monitors[0].Name == @"\\.\DISPLAY1" && twoLegacyParsed.Monitors[0].Hz == 60
    && twoLegacyParsed.Monitors[1].Name == @"\\.\DISPLAY2" && twoLegacyParsed.Monitors[1].Hz == 144,
    $"{twoLegacyParsed.Monitors.Count} 台");

// ⑥ DisplayInfo 旧中间态记录回退。
var legacyDi = new SpanWriter(64);
legacyDi.U8(1); // ActiveMonitor
legacyDi.U8(1); // count
legacyDi.I32(0); legacyDi.I32(0); legacyDi.U16(2560); legacyDi.U16(1600); legacyDi.U8(1); legacyDi.U16(60); legacyDi.Str(@"\\.\DISPLAY1");
var legacyDiParsed = DisplayInfoMessage.Parse(legacyDi.ToArray());
Check("DisplayInfo 旧中间态：记录几何/名字/Hz 正确",
    legacyDiParsed.ActiveMonitor == 1 && legacyDiParsed.Monitors.Count == 1
    && legacyDiParsed.Monitors[0].Name == @"\\.\DISPLAY1" && legacyDiParsed.Monitors[0].Hz == 60,
    legacyDiParsed.Monitors[0].Name);

// ⑦ 坏数据回退：直读与回退都不合法 → 抛既有 ProtocolException，窥探阶段不越界抛。
void AssertThrowsProtocolException(byte[] payload, string label)
{
    try
    {
        var probe = new SpanReader(payload);
        MonitorInfo.Read(ref probe);
        Check(label, false, "未抛异常");
    }
    catch (ProtocolException)
    {
        Check(label, true);
    }
    catch (Exception ex)
    {
        Check(label, false, ex.GetType().Name);
    }
}

// 长度前缀越界（65535），回退后仍无合法 Name。
var badOverflow = new SpanWriter(16);
badOverflow.I32(0); badOverflow.I32(0); badOverflow.U16(2560); badOverflow.U16(1600); badOverflow.U8(1);
badOverflow.U16(0xFFFF);
AssertThrowsProtocolException(badOverflow.ToArray(), "坏数据：长度越界回退后抛协议异常");

// 名字字节含 NUL/控制字符，不可打印。
var badPrintable = new SpanWriter(16);
badPrintable.I32(0); badPrintable.I32(0); badPrintable.U16(2560); badPrintable.U16(1600); badPrintable.U8(1);
badPrintable.U16(2); badPrintable.Bytes(new byte[] { 0x00, 0x01 });
AssertThrowsProtocolException(badPrintable.ToArray(), "坏数据：不可打印名字被拒绝");

// 非法 UTF-8 序列。
var badUtf8 = new SpanWriter(16);
badUtf8.I32(0); badUtf8.I32(0); badUtf8.U16(2560); badUtf8.U16(1600); badUtf8.U8(1);
badUtf8.U16(2); badUtf8.Bytes(new byte[] { 0xFF, 0xFE });
AssertThrowsProtocolException(badUtf8.ToArray(), "坏数据：非法 UTF-8 被拒绝");

// 记录前缀截断：窥探不抛越界，最终按既有协议异常上抛。
var badTruncated = new SpanWriter(10);
badTruncated.I32(0); badTruncated.I32(0);
AssertThrowsProtocolException(badTruncated.ToArray(), "坏数据：截断记录抛协议异常");

var legacyHello = new SpanWriter(48);
legacyHello.U16(ProtocolInfo.Version);
legacyHello.U8(0);
legacyHello.U8(1);
legacyHello.U8(60);
legacyHello.U8(1);
legacyHello.Bytes(new byte[ProtocolInfo.ResponseSize]);
var legacyHelloParsed = HelloMessage.Parse(legacyHello.ToArray());
Check("老格式 Hello（无版本号）解析为空", legacyHelloParsed.AppVersion.Length == 0, legacyHelloParsed.AppVersion);

// ───────────────── FramedConnection 可靠通道往返（写路径重构回归） ─────────────────

Console.WriteLine("FramedConnection");

var roundTrip = new byte[16];
for (int i = 0; i < roundTrip.Length; i++) roundTrip[i] = (byte)i;
var ms = new MemoryStream();
using (var fc = new FramedConnection(ms, null, leaveOpen: true))
{
    Check("可靠通道写入成功", fc.TryWrite(MessageType.Ping, roundTrip));
    // 可靠通道是同步写：写完即可读回，不依赖排空线程。
    ms.Position = 0;
    var rbuf = new MessageBuffer();
    Check("可靠通道读回类型正确", fc.TryRead(rbuf) && rbuf.Type == MessageType.Ping);
    Check("可靠通道载荷往返一致", rbuf.Span.SequenceEqual(roundTrip));
}

// 可丢流通道：满队挤帧 / IDR 保护 / FIFO / 分类计数，用测试闸门把排空线程钉在写锁之外，
// 让入队与挤帧策略在无并发消费的前提下确定可断言。
var gate = new ManualResetEventSlim(false);
var park = new ParkingStream();
int gateArrived = 0;
using (var fc3 = new FramedConnection(park, null, leaveOpen: true, streamQueueCapacity: 2, streamWriteTimeoutMs: 30))
{
    fc3.TestDrainGate = () => { Interlocked.Increment(ref gateArrived); gate.Wait(); };
    fc3.TryWriteStream(MessageType.Video, new byte[] { 10 }, keyframe: false); // A(P)，排空线程停靠在闸门
    for (int i = 0; i < 50 && gateArrived == 0; i++) Thread.Sleep(20);
    Check("排空线程已停靠首帧", gateArrived == 1, gateArrived.ToString());

    fc3.TryWriteStream(MessageType.Video, new byte[] { 20 }, keyframe: true);  // B(IDR)
    fc3.TryWriteStream(MessageType.Video, new byte[] { 30 }, keyframe: false); // C(P)
    fc3.TryWriteStream(MessageType.Video, new byte[] { 40 }, keyframe: false); // D(P)：满，挤最旧 C(P)
    fc3.TryWriteStream(MessageType.Video, new byte[] { 50 }, keyframe: true);   // E(IDR)：满，挤 D(P)，保 B(IDR)
    fc3.TryWriteStream(MessageType.Video, new byte[] { 60 }, keyframe: false); // F(P)：只剩 IDR，拒 F

    long qFull = fc3.TakeDroppedQueueFull();
    long tmo = fc3.TakeDroppedWriteTimeout();
    long kfTmo = fc3.TakeDroppedKeyframeTimeout();
    long rejected = fc3.TakeDroppedRejected();
    Check("队列满计数=3（两次挤 P + 一次拒新来 P）", qFull == 3, qFull.ToString());
    Check("P 帧写超时计数=0", tmo == 0, tmo.ToString());
    Check("关键帧超时计数=0", kfTmo == 0, kfTmo.ToString());
    Check("入队前拒绝计数=0", rejected == 0, rejected.ToString());
    Check("两条 IDR 都在队列里（未被挤掉）", fc3.StreamQueuedKeyframes == 2, fc3.StreamQueuedKeyframes.ToString());
    Check("队列容量=2", fc3.StreamQueuedCount == 2, fc3.StreamQueuedCount.ToString());

    // 放行：幸存者应按 FIFO 写出 A,B,E（C/D 被挤、F 被拒），不乱序。
    gate.Set();
    Thread.Sleep(300);
    var labels = FrameLabelExtractor.Extract(park.Written);
    Check("幸存者按 FIFO 写出 A,B,E", labels.SequenceEqual(new[] { 10, 20, 50 }), string.Join(",", labels));
}

// Dispose 收尾：排空线程被 Join，之后入队直接拒绝并计入分类，不挂起、不重复归还缓冲。
var fc4 = new FramedConnection(new ParkingStream(), null, leaveOpen: true, 2, 30);
fc4.TryWriteStream(MessageType.Video, new byte[] { 1 }, keyframe: false);
Thread.Sleep(100);
fc4.Dispose();
Check("Dispose 后入队被拒绝", !fc4.TryWriteStream(MessageType.Video, new byte[] { 2 }, keyframe: false));
Check("Dispose 后拒绝计入通道拒绝分类", fc4.TakeDroppedRejected() == 1, fc4.TakeDroppedRejected().ToString());



// ───────────────── 可丢流通道跑真 socket（NetworkStream 写超时恢复回归） ─────────────────
// 内存流（含上面的 ParkingStream）不实现 WriteTimeout 语义，赋 0 不抛；线上却是 NetworkStream：
// 赋 0 会抛 ArgumentOutOfRangeException，且抛出点在 finally 里，会盖掉 return 并杀死排空线程，
// 真机表现就是握手瞬间断链、画面 0 fps、客户端反复重连。这里用 127.0.0.1 真连接把这条路走一遍。
Console.WriteLine("FramedConnection·NetworkStream");
{
    var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    listener.Start();
    int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    using var peer = new System.Net.Sockets.TcpClient();
    peer.Connect(System.Net.IPAddress.Loopback, port);
    using var accepted = listener.AcceptTcpClient();
    listener.Stop();

    var peerStream = peer.GetStream();
    peerStream.ReadTimeout = 400;

    using (var fcNet = new FramedConnection(accepted.GetStream(), null, leaveOpen: true, 8, 30))
    {
        bool a = fcNet.TryWriteStream(MessageType.Video, new byte[] { 0xA1, 0xA2, 0xA3 }, keyframe: true);
        Thread.Sleep(60);
        bool b = fcNet.TryWriteStream(MessageType.Video, new byte[] { 0xB1, 0xB2, 0xB3 }, keyframe: false);
        Thread.Sleep(250);

        int got = 0;
        try
        {
            var rbuf = new byte[1024];
            got = peerStream.Read(rbuf, 0, rbuf.Length);
        }
        catch (IOException)
        {
            got = 0; // 读超时：下面按 0 字节判定失败
        }

        Check("真 socket：两帧都成功入队", a && b);
        Check("真 socket：排空线程写完后未被写超时恢复打死（通道未判死）", !fcNet.IsStreamBroken);
        Check("真 socket：队列已排空", fcNet.StreamQueuedCount == 0, fcNet.StreamQueuedCount.ToString());
        Check("真 socket：对端确实收到字节", got > 0, got.ToString());
        Check("真 socket：没有写超时丢弃", fcNet.TakeDroppedWriteTimeout() == 0, fcNet.TakeDroppedWriteTimeout().ToString());
    }
}




// 契约 1：采集/编码 μs 与在途帧数正常往返（D9 真值入口用的就是这几个字段）。
var stats = new StatsMessage
{
    Fps = 58,
    BitrateKbps = 8000,
    CaptureUs = 312,
    EncodeUs = 1880,
    QueuedFrames = 3,
};
var statsBack = StatsMessage.Parse(stats.Serialize());
Check("Stats 采集 μs 往返", statsBack.CaptureUs == 312, statsBack.CaptureUs.ToString());
Check("Stats 编码 μs 往返", statsBack.EncodeUs == 1880, statsBack.EncodeUs.ToString());
Check("Stats 在途帧数往返", statsBack.QueuedFrames == 3, statsBack.QueuedFrames.ToString());
Check("Stats 帧率/码率往返", statsBack.Fps == 58 && statsBack.BitrateKbps == 8000,
    $"{statsBack.Fps}/{statsBack.BitrateKbps}");

// 契约 2：在途帧是 U16 字段，超范围夹到 65535；负积压夹到 0（Agent 侧用 max(0, 推送-回包) 兜底）。
var queuedOverflow = new StatsMessage { QueuedFrames = 70_000 };
Check("在途帧超 65535 被夹到 65535", StatsMessage.Parse(queuedOverflow.Serialize()).QueuedFrames == 65535,
    StatsMessage.Parse(queuedOverflow.Serialize()).QueuedFrames.ToString());
var queuedNegative = new StatsMessage { QueuedFrames = -5 };
Check("在途帧负值线上夹到 0", StatsMessage.Parse(queuedNegative.Serialize()).QueuedFrames == 0);

// 契约 3：μs 字段是 U32，负值线上夹到 0（不可测路径不上负哨兵，由日志/UI 标注）。
var usNegative = new StatsMessage { CaptureUs = -1, EncodeUs = -1 };
var usNegativeBack = StatsMessage.Parse(usNegative.Serialize());
Check("采集/编码负值线上夹到 0", usNegativeBack.CaptureUs == 0 && usNegativeBack.EncodeUs == 0,
    $"{usNegativeBack.CaptureUs}/{usNegativeBack.EncodeUs}");

// ───────────────── 分辨率门控（ResolutionGate） ─────────────────

Console.WriteLine("ResolutionGate");

var nativeSnap = new NativeSnapshot(2560, 1600, 60, "\\.\\DISPLAY1", "registry", 0);

// 契约 1：目标严格等于原生像素尺寸 → DirectPhysical。
Check("等于原生 → DirectPhysical",
    ResolutionGate.Classify(2560, 1600, nativeSnap, false, out _) == ResolutionGateResult.DirectPhysical);

// 契约 2：等比但不等于原生（1920×1200 @ 2560×1600，比例 1.60000）必须 VirtualRequired，不能软化成直采。
Check("等比非原生 → VirtualRequired",
    ResolutionGate.Classify(1920, 1200, nativeSnap, false, out _) == ResolutionGateResult.VirtualRequired);
Check("其它非原生尺寸 → VirtualRequired",
    ResolutionGate.Classify(1280, 800, nativeSnap, false, out _) == ResolutionGateResult.VirtualRequired);

// 契约 3：无快照 → NativeUnknown，走保守虚拟屏路径。
Check("无快照 → NativeUnknown",
    ResolutionGate.Classify(1920, 1080, null, false, out _) == ResolutionGateResult.NativeUnknown);

// 契约 4：宽高任一不等都不算直采（禁止比例容差）。
Check("宽等高不等 → VirtualRequired",
    ResolutionGate.Classify(2560, 1080, nativeSnap, false, out _) == ResolutionGateResult.VirtualRequired);
Check("高等宽不等 → VirtualRequired",
    ResolutionGate.Classify(1920, 1600, nativeSnap, false, out _) == ResolutionGateResult.VirtualRequired);

// 契约 5（P1-D）：放大档同样是 VirtualRequired，但 reason 必须标出"放大档"，
// 否则日志里"缩小档"和"放大档"混在一起，事后分不清这次到底是缩还是撑。
string upReason = string.Empty;
var upGate = ResolutionGate.Classify(3840, 2160, nativeSnap, false, out upReason);
Check("放大档 → VirtualRequired", upGate == ResolutionGateResult.VirtualRequired, upGate.ToString());
Check("放大档 reason 标注", upReason.Contains("放大档", StringComparison.Ordinal), upReason);
string downReason = string.Empty;
ResolutionGate.Classify(1920, 1200, nativeSnap, false, out downReason);
Check("缩小档 reason 标注", downReason.Contains("缩小档", StringComparison.Ordinal), downReason);

// ───────────────── 超级屏模式梯子（VirtualModeLadder，P1-D） ─────────────────

Console.WriteLine("VirtualModeLadder");

// MENGYAN 上 MTT VDD 的实测模式表（\\.\DISPLAY46，25 档，最大 3840×2160）。
// 放大档 3440×1440 / 5120×2880 / 7680×4320 都不在里面——这是降级链要覆盖的真实场景。
var vddModes = new List<DisplayModeEntry>
{
    new(1920, 1080, 60), new(1920, 1080, 120), new(1920, 1200, 60),
    new(2560, 1440, 60), new(2560, 1440, 120), new(2560, 1600, 60),
    new(3840, 2160, 60), new(3840, 2160, 120),
};

// 契约 1：驱动里有目标档 → 直接用，不算降级（防"明明支持却退档"）。
var exact4k = VirtualModeLadder.Pick(3840, 2160, 60, vddModes);
Check("4K 档精确命中", !exact4k.Degraded && exact4k.Width == 3840 && exact4k.Height == 2160,
    $"{exact4k.Width}x{exact4k.Height} degraded={exact4k.Degraded}");

// 契约 2：3440×1440 驱动没有 → 退到 2560×1440（同高度，面积不大于请求），并给出链路与原因。
var pick3440 = VirtualModeLadder.Pick(3440, 1440, 60, vddModes);
Check("3440×1440 降级到 2560×1440", pick3440.Degraded && pick3440.Width == 2560 && pick3440.Height == 1440,
    $"{pick3440.Width}x{pick3440.Height}");
Check("3440 降级链含请求档", pick3440.Chain.Contains("3440×1440", StringComparison.Ordinal), pick3440.Chain);
Check("3440 降级给原因", !string.IsNullOrWhiteSpace(pick3440.Reason), pick3440.Reason);

// 契约 3：8K 请求必须走完整降级链，且绝不"偷偷放大"到比请求更大的一档。
var pick8k = VirtualModeLadder.Pick(7680, 4320, 60, vddModes);
Check("8K 降级不超请求面积", pick8k.Degraded && (long)pick8k.Width * pick8k.Height <= 7680L * 4320,
    $"{pick8k.Width}x{pick8k.Height}");
Check("8K 降级链依次经过 5K/4K", pick8k.Chain.Contains("5120×2880", StringComparison.Ordinal)
                                   && pick8k.Chain.Contains("3840×2160", StringComparison.Ordinal), pick8k.Chain);

// 契约 4：同尺寸不同帧率 → 用同尺寸（帧率降级要写进 Reason，不能静默改刷新率）。
var hzFallback = VirtualModeLadder.Pick(1920, 1080, 90, vddModes);
Check("90Hz 无档 → 同尺寸 1920×1080", !hzFallback.Degraded && hzFallback.Width == 1920 && hzFallback.Height == 1080,
    $"{hzFallback.Width}x{hzFallback.Height}@{hzFallback.Hz}");
Check("帧率降级有说明", hzFallback.Reason.Contains("Hz", StringComparison.Ordinal), hzFallback.Reason);

// 契约 5：放大档判定（面积比较，不做比例容差）。
Check("4K 相对 2560×1600 是放大档", VirtualModeLadder.IsUpscale(3840, 2160, 2560, 1600));
Check("1920×1200 相对 2560×1600 不是放大档", !VirtualModeLadder.IsUpscale(1920, 1200, 2560, 1600));

// ───────────────── 改分辨率指令的 follow 字段（P1-E） ─────────────────

Console.WriteLine("DisplayModeMessage.Follow");

// 契约 1：控制端选「跟随当前显示屏」时，follow=1 必须往返保住（被控端靠它把两条路径分开记）。
var dmClient = DisplayModeMessage.Parse(new DisplayModeMessage { Width = 3440, Height = 1440, Follow = 1 }.Serialize());
Check("follow=1 往返", dmClient.Follow == 1 && dmClient.Width == 3440 && dmClient.Height == 1440,
    $"follow={dmClient.Follow} {dmClient.Width}x{dmClient.Height}");

// 契约 2：旧控制端只发 4 字节（没有 follow）时必须按 0 解析，不能抛异常。
var legacyW = new SpanWriter(8);
legacyW.U16(0);
legacyW.U16(0);
var dmLegacy = DisplayModeMessage.Parse(legacyW.ToArray());
Check("老格式（无 follow）按 0 处理", dmLegacy.Follow == 0 && dmLegacy.Width == 0);

// ───────────────── 虚拟屏识别（VirtualScreenMatcher） ─────────────────

Console.WriteLine("VirtualScreenMatcher");

// 契约 1：MTT/VDD 是虚拟屏（MENGYAN 实测 ID 含 DISPLAY\MTT1337、描述 "Virtual Display Driver"）。
Check("MTT 设备 ID → 是虚拟屏",
    VirtualScreenMatcher.IsVirtual(@"\\DISPLAY\MTT1337\5&1f9c2b3c&0&UID4353", "Generic Monitor (VDD by MTT)"));
Check("Virtual Display Driver 描述 → 是虚拟屏",
    VirtualScreenMatcher.IsVirtual(@"\\DISPLAY\MTT1337\5&1f9c2b3c&0&UID256", "Virtual Display Driver"));

// 契约 2：第三方虚拟显示适配器不得误命中（这台机器上有 Oray ×5 / MuMu ×10 / GameViewer ×20）。
Check("MuMu 虚拟显示 → 不是虚拟屏",
    !VirtualScreenMatcher.IsVirtual(@"\\DISPLAY\MU9536\4&2e1e0d3e&0&UID4352", "MuMu Virtual Display Adapter"));
Check("GameViewer 虚拟显示 → 不是虚拟屏",
    !VirtualScreenMatcher.IsVirtual(@"\\DISPLAY\NV0009\5&2b1e0d3e&0&UID200", "GameViewer Virtual Display Adapter"));
Check("裸 Virtual Display（不是 Driver 命名）→ 不是虚拟屏",
    !VirtualScreenMatcher.IsVirtual(@"\\DISPLAY\VDX01\5&2b1e0d3e&0&UID201", "Virtual Display"));

// ───────────────── 渲染面等比 letterbox（RenderSizePolicy.FitInto） ─────────────────
// 现场坏法：编码 2560×1440 的帧被宽高各自 Math.Min 夹进 1448×904 的窗口盒，
// 渲染面变成 1448×904（16:9 → 16:10），用户看到的就是"改分辨率变成拉宽高比"。
// 下面这些契约锁住"渲染面比例 = 编码帧比例（误差 <0.5%）"和"装得下就 1:1"。

Console.WriteLine("RenderSizePolicy.FitInto");

void CheckFit(string name, int fw, int fh, int aw, int ah, int expectW, int expectH)
{
    var (w, h) = RenderSizePolicy.FitInto(fw, fh, aw, ah);
    double srcRatio = (double)fw / fh;
    double fitRatio = h > 0 ? (double)w / h : 0;
    double err = fitRatio > 0 ? Math.Abs(fitRatio - srcRatio) / srcRatio * 100 : 100;
    bool ok = w == expectW && h == expectH && err < 0.5 && w <= aw && h <= ah;
    Check($"{name}：{fw}×{fh} → {w}×{h}（比例误差 {err:F2}%）", ok,
        $"期望 {expectW}×{expectH}，实际 {w}×{h}，误差 {err:F2}%");
}

// 装不下：按同一个 k 等比缩，装得下的那一维留黑边（不得逐轴夹）
CheckFit("2560×1440 装进 1448×904 窗口盒", 2560, 1440, 1448, 904, 1448, 814);
CheckFit("3440×1440 装进 1448×904 窗口盒", 3440, 1440, 1448, 904, 1448, 606);
CheckFit("3840×2160 装进 1448×904 窗口盒", 3840, 2160, 1448, 904, 1448, 814);
CheckFit("2560×1600 原生装进 1448×904 窗口盒", 2560, 1600, 1448, 904, 1446, 904);

// 装得下：1:1 不缩放（清晰度靠这一条，二次缩放会把细字糊掉）
Check("2560×1440 装进 2560×1600 → 1:1", RenderSizePolicy.FitInto(2560, 1440, 2560, 1600) == (2560, 1440));
Check("1920×1080 装进 2560×1600 → 1:1", RenderSizePolicy.FitInto(1920, 1080, 2560, 1600) == (1920, 1080));

// 画面区域还没布局出来：先按 1:1，别算出 0 宽
Check("画面区域未就绪（0×0）→ 保持原尺寸", RenderSizePolicy.FitInto(2560, 1440, 0, 0) == (2560, 1440));

// ───────────────── 像素对齐落点（RenderSizePolicy.FitDisplay） ─────────────────
// 现场坏法：画面尺寸对了，但控件被 WPF 等比拉伸到 1448.4 这种非整数尺寸、居中偏移又是 0.5 像素，
// 整幅画面每帧被重采样一次 —— 文字发虚、细线变灰。契约：宽高偶数、落点整数、永不越界。
Console.WriteLine("RenderSizePolicy.FitDisplay（像素对齐落点）");

void CheckDisplay(string name, int fw, int fh, int aw, int ah, int exW, int exH, int exX, int exY)
{
    var r = RenderSizePolicy.FitDisplay(fw, fh, aw, ah);
    bool inBounds = r.X >= 0 && r.Y >= 0 && r.W <= aw && r.H <= ah
                    && r.X + r.W <= aw && r.Y + r.H <= ah;
    bool even = (r.W & 1) == 0 && (r.H & 1) == 0;
    bool centered = Math.Abs(r.X * 2 + r.W - aw) <= 2 && Math.Abs(r.Y * 2 + r.H - ah) <= 2;
    double srcRatio = (double)fw / fh;
    double err = Math.Abs((double)r.W / r.H - srcRatio) / srcRatio * 100;
    bool ok = r.W == exW && r.H == exH && r.X == exX && r.Y == exY
              && inBounds && even && centered && err < 0.5;
    Check($"{name}：{fw}×{fh} → {r.W}×{r.H} @({r.X},{r.Y})", ok,
        $"期望 {exW}×{exH} @({exX},{exY})，实际 {r.W}×{r.H} @({r.X},{r.Y})，比例误差 {err:F2}%");
}

// 1:1 装得下：居中、整数偏移（1448-1920 为负 → 这里换成能装下的一例）
CheckDisplay("1920×1080 装进 2560×1600（1:1 居中）", 1920, 1080, 2560, 1600, 1920, 1080, 320, 260);
CheckDisplay("1280×720 装进 3440×1440（1:1 居中）", 1280, 720, 3440, 1440, 1280, 720, 1080, 360);
// 2560×1600 的帧宽高都偶数时，偏移自然是整数；奇数区域要向下取整，不能四舍五入到半像素
CheckDisplay("1440×900 装进 1447×905（奇数区域，偏移仍取整）", 1440, 900, 1447, 905, 1440, 900, 3, 2);
// 装不下：等比收 + 偶数宽高 + 不越界
CheckDisplay("2560×1440 装进 1448×904", 2560, 1440, 1448, 904, 1448, 814, 0, 45);
CheckDisplay("3440×1440 装进 1448×904", 3440, 1440, 1448, 904, 1448, 606, 0, 149);
CheckDisplay("3840×2160 装进 3440×1440（4K 全屏到 21:9）", 3840, 2160, 3440, 1440, 2560, 1440, 440, 0);
// 极端窄条：偶数取整后不得比区域多出 2px（否则会被 ClipToBounds 切掉一条）
CheckDisplay("2560×1600 装进 1000×300（极端条）", 2560, 1600, 1000, 300, 480, 300, 260, 0);
// 宽高 1:1 与 21:9 都不许改比例
Check("FitDisplay 不改比例：3440×1440 收进 1448×904",
    Math.Abs((double)RenderSizePolicy.FitDisplay(3440, 1440, 1448, 904).W
             / RenderSizePolicy.FitDisplay(3440, 1440, 1448, 904).H - 3440.0 / 1440) < 0.01);

// ───────────────── 「改了分辨率没变化」的第一根因（RenderSizePolicy.ClientScreen） ─────────────────
// 现场（2026-12-12 22:28 MENGYAN）：被控端原生 2560×1600，控制端本机屏 3440×1440，
// 选「跟随当前显示屏（3440×1440）」后，旧实现用 contain-fit：min(3440/2560, 1440/1600)=0.9，
// 于是编码尺寸算成 2560×1600×0.9 = 2304×1440 —— 界面上写着「1440P」，状态栏写
// 「2560×1600 → 2304×1440」，三处数字互相打架，用户看到的就是"改了没变化、还变糊了"。
// 现在基线直接取本机屏像素，下面这几条锁死"跟随当前显示屏 = 按本机屏尺寸给像素"。
Console.WriteLine("RenderSizePolicy.ClientScreen（现场回归）");

var cs3440 = RenderSizePolicy.Resolve(2560, 1600, OutputSizeMode.ClientScreen, 100, 3440, 1440);
Check("编码跟被控端实际像素走：原生 2560×1600 时就是 2560×1600（不再拿本机屏 3440 冒充）",
    cs3440.EncW == 2560 && cs3440.EncH == 1600, $"{cs3440.EncW}x{cs3440.EncH}");
Check("渲染面保持编码帧的宽高比（16:10），不失比例",
    Math.Abs((double)cs3440.RenW / cs3440.RenH - 2560.0 / 1600.0) / (2560.0 / 1600.0) < 0.005,
    $"{cs3440.RenW}x{cs3440.RenH}");

// 超级屏真的按 3440×1440 建好之后（native 变成 3440×1440）：编码必须 1:1 给足，不许二次重采样。
var cs3440Native = RenderSizePolicy.Resolve(3440, 1440, OutputSizeMode.ClientScreen, 100, 3440, 1440);
Check("虚拟屏已是 3440×1440 → 编码 1:1 3440×1440",
    cs3440Native.EncW == 3440 && cs3440Native.EncH == 1440, $"{cs3440Native.EncW}x{cs3440Native.EncH}");

// 本机屏是 16:10（2560×1600）、被控端切到 5120×2880：编码必须 5120×2880（不许被本机屏尺寸带走）。
var cs5120 = RenderSizePolicy.Resolve(5120, 2880, OutputSizeMode.ClientScreen, 100, 2560, 1600);
Check("虚拟屏 5120×2880 → 编码 5120×2880（不被本机屏 2560×1600 带走）",
    cs5120.EncW == 5120 && cs5120.EncH == 2880, $"{cs5120.EncW}x{cs5120.EncH}");

// ───────────────── 驱动补档之后：3440×1440 必须精确命中，不再走降级链 ─────────────────
// 前提：MainAgent 已在 `C:\VirtualDisplayDriver\vdd_settings.xml` 追加
// 3440×1440 / 3840×1600 / 5120×2880 / 7680×4320 并重载驱动。这里用"补档后的模式表"模拟，
// 锁死"只要驱动报出该档，梯子就必须精确命中、Degraded 必须为 false"——
// 否则代码侧会自己把 3440×1440 判成降级，看起来又像"驱动没生效"。
Console.WriteLine("VirtualModeLadder（补档后）");

var vddModesWithTiers = new List<DisplayModeEntry>(vddModes);
foreach (var (tw, th) in VirtualModeLadder.UpscaleTiers)
{
    foreach (int hz in new[] { 30, 50, 60, 120, 144, 240 })
    {
        vddModesWithTiers.Add(new DisplayModeEntry(tw, th, hz));
    }
}

Check("补档后模式表含 3440×1440", vddModesWithTiers.Any(m => m.Width == 3440 && m.Height == 1440));
Check("补档后模式表档数 ≥ 26+16", vddModesWithTiers.Count >= vddModes.Count + 16, vddModesWithTiers.Count.ToString());

var exact3440 = VirtualModeLadder.Pick(3440, 1440, 60, vddModesWithTiers);
Check("补档后 3440×1440@60 精确命中（不降级）",
    !exact3440.Degraded && exact3440.Width == 3440 && exact3440.Height == 1440 && exact3440.Hz == 60,
    $"{exact3440.Width}x{exact3440.Height}@{exact3440.Hz} degraded={exact3440.Degraded}");

var exact8k = VirtualModeLadder.Pick(7680, 4320, 60, vddModesWithTiers);
Check("补档后 7680×4320@60 精确命中（不降级）",
    !exact8k.Degraded && exact8k.Width == 7680 && exact8k.Height == 4320,
    $"{exact8k.Width}x{exact8k.Height} degraded={exact8k.Degraded}");

// 驱动确实没有该档时，Reason 必须能一眼看出"不支持"，这是 [切档] FAIL 日志里带出去的那句话。
var stillMissing = VirtualModeLadder.Pick(5120, 2880, 60, vddModes);
Check("缺档时 Reason 写明是哪一档没支撑",
    stillMissing.Degraded && !string.IsNullOrWhiteSpace(stillMissing.Reason)
    && stillMissing.Reason.Contains("5120×2880", StringComparison.Ordinal), stillMissing.Reason);
Check("缺档时绝不放大到比请求更大的档",
    stillMissing.Degraded && (long)stillMissing.Width * stillMissing.Height <= 5120L * 2880,
    $"{stillMissing.Width}x{stillMissing.Height}");

// ───────────────── 分辨率链路（R2）：缺档不拉扁 + VDD 模式表补档 ─────────────────
// 用户口径：改分辨率 = 真改显示模式；切档失败/落下的模式≠请求值时，不许回滚物理屏，
// 只允许"在虚拟屏上重试一次，仍不对就退到同宽高比最接近的档"，并如实回执。
Console.WriteLine("VirtualModeLadder.PickSameAspect（缺档不拉扁）");

var sameAspectPool = new List<DisplayModeEntry>
{
    new(2560, 1600, 60),   // 16:10
    new(2560, 1080, 60),   // 21:9 附近（2560/1080=2.370，与 3440/1440=2.389 差 0.8%）
    new(1920, 810, 60),    // 21:9
    new(1280, 800, 60),    // 16:10
};

var sa3440 = VirtualModeLadder.PickSameAspect(3440, 1440, 60, sameAspectPool);
Check("3440×1440（21:9）缺档 → 退同宽高比面积最大的 2560×1080（不拉成 16:10）",
    sa3440.Width == 2560 && sa3440.Height == 1080, $"{sa3440.Width}x{sa3440.Height}");
Check("同宽高比降级必须标 Degraded", sa3440.Degraded);

var saOnly16x10 = VirtualModeLadder.PickSameAspect(3440, 1440, 60,
    new List<DisplayModeEntry> { new(2560, 1600, 60), new(1920, 1200, 60) });
Check("整张表没有同宽高比档 → 如实标「比例已变」",
    saOnly16x10.Degraded && saOnly16x10.Reason.Contains("比例已变", StringComparison.Ordinal), saOnly16x10.Reason);
Check("没有同比例档时也不放大到比请求更大的档",
    (long)saOnly16x10.Width * saOnly16x10.Height <= 3440L * 1440, $"{saOnly16x10.Width}x{saOnly16x10.Height}");

var sa5120 = VirtualModeLadder.PickSameAspect(5120, 2880, 60, sameAspectPool);
Check("5120×2880（16:9）缺档 → 池里没有 16:9 ≤ 请求面积，如实标比例已变",
    sa5120.Degraded && (long)sa5120.Width * sa5120.Height <= 5120L * 2880,
    $"{sa5120.Width}x{sa5120.Height} {sa5120.Reason}");

var saPresent = VirtualModeLadder.PickSameAspect(2560, 1080, 60, sameAspectPool);
Check("同比例池里正好有该档 → 精确命中且不降级",
    !saPresent.Degraded && saPresent.Width == 2560 && saPresent.Height == 1080,
    $"{saPresent.Width}x{saPresent.Height} degraded={saPresent.Degraded}");

// VDD 模式表 XML：结构认错 = 改了文件驱动读不出 = 现场又是"选了没真变"。
Console.WriteLine("VddConfigXml（模式表补档）");

const string vddXml = """
<?xml version="1.0" encoding="utf-8"?>
<settings>
  <monitors>
    <monitor>
      <name>Virtual Display</name>
      <resolutions>
        <resolution width="1920" height="1080" refresh_rate="60" />
        <resolution width="2560" height="1600" refresh_rate="60" />
      </resolutions>
    </monitor>
  </monitors>
</settings>
""";

var parsedModes = VddConfigXml.Parse(vddXml, out _);
Check("解析出 2 条模式（不把 <monitor>/<resolutions> 误当模式）", parsedModes.Count == 2, parsedModes.Count.ToString());
Check("解析结果仍带刷新率",
    parsedModes.Any(m => m.W == 2560 && m.H == 1600 && m.Hz == 60),
    string.Join(",", parsedModes.Select(m => $"{m.W}x{m.H}@{m.Hz}")));

string? upgraded = VddConfigXml.EnsureMode(vddXml, 3440, 1440, 60, out bool xmlAdded, out string xmlNote);
Check("3440×1440 不在表里 → 返回新 XML 且 added=true", upgraded != null && xmlAdded, xmlNote);
Check("补档后新 XML 里能解析出 3440×1440",
    upgraded != null && VddConfigXml.Contains(upgraded, 3440, 1440));
Check("补档只加一条，不破坏原有条目",
    upgraded != null && VddConfigXml.Parse(upgraded, out _).Count == 3,
    upgraded == null ? "null" : VddConfigXml.Parse(upgraded, out _).Count.ToString());
Check("补档节点挂在 <resolutions> 下（不是挂到 <settings> 根上）",
    upgraded != null && upgraded.Contains("<resolutions>", StringComparison.Ordinal)
    && upgraded.LastIndexOf("<resolution ", StringComparison.Ordinal)
       < upgraded.LastIndexOf("</resolutions>", StringComparison.Ordinal));

string? noChange = VddConfigXml.EnsureMode(vddXml, 2560, 1600, 60, out bool xmlAdded2, out _);
Check("已有档 → 不重复追加（added=false、XML 原样）",
    noChange != null && !xmlAdded2 && VddConfigXml.Parse(noChange, out _).Count == 2);

Check("非法尺寸不写文件", VddConfigXml.EnsureMode(vddXml, 0, 0, 60, out _, out _) == null);
Check("认不出模式节点时如实失败（不猜结构）",
    VddConfigXml.EnsureMode("<settings><monitors><monitor/></monitors></settings>", 3440, 1440, 60, out _, out _) == null);

// 子元素形态的宽高也要认（不同发行版写法不一）
string subElementXml = """
<settings><monitors><monitor><resolutions>
  <resolution><width>1920</width><height>1080</height><refresh_rate>60</refresh_rate></resolution>
</resolutions></monitor></monitors></settings>
""";
Check("宽高写成子元素也能解析", VddConfigXml.Contains(subElementXml, 1920, 1080));

// ───────────────── 全屏黑边（RemoteInputMath.Letterbox） ─────────────────
// 现场：全屏后画面下方留一条空白。旧实现逐轴 Math.Min 夹尺寸，宿主底色又不是纯黑，
// 于是"装不下的那一维"露出来就是一条浅色空条。下面的契约锁死"等比铺满 + 对称黑边 + 几何闭合"。

Console.WriteLine("RemoteInputMath.Letterbox");

// 16:10 帧 2560×1600 装进 1920×1080（16:9）：高先撑满，左右留对称黑边
var lb = RemoteInputMath.Letterbox(2560, 1600, 1920, 1080);
Check("2560×1600 装进 1920×1080：绘制 1728×1080", lb.DrawW == 1728 && lb.DrawH == 1080,
    $"实际 {lb.DrawW}×{lb.DrawH}");
Check("左右黑边对称：各 96px", lb.BarX == 96 && lb.BarW == 192 && lb.BarY == 0 && lb.BarH == 0,
    $"Bar=({lb.BarX},{lb.BarY},{lb.BarW},{lb.BarH})");
Check("黑边几何闭合：2×BarX+DrawW=1920，2×BarY+DrawH=1080",
    lb.BarX * 2 + lb.DrawW == 1920 && lb.BarY * 2 + lb.DrawH == 1080);

// 9:16 竖帧装进宽屏：左右对称黑边，绘制区撑满高度
var lb2 = RemoteInputMath.Letterbox(1080, 1920, 1920, 1080);
Check("1080×1920 竖帧装进 1920×1080：绘制 608×1080", lb2.DrawW == 608 && lb2.DrawH == 1080,
    $"实际 {lb2.DrawW}×{lb2.DrawH}");
Check("竖帧左右黑边对称", lb2.BarX == 656 && lb2.BarW == 1312 && lb2.BarY == 0 && lb2.BarH == 0,
    $"Bar=({lb2.BarX},{lb2.BarY},{lb2.BarW},{lb2.BarH})");

// 画面区域未就绪：整块按黑边处理，不抛异常
var lb0 = RemoteInputMath.Letterbox(2560, 1600, 0, 0);
Check("区域 0×0 → 整块黑边", lb0.DrawW == 0 && lb0.DrawH == 0 && lb0.BarW == 0 && lb0.BarH == 0);

// ───────────────── 相对鼠标增量换算（RemoteInputMath） ─────────────────

Console.WriteLine("RemoteInputMath 相对鼠标换算");

// 舞台 1448×904，远端原生 2560×1600：手上划 100 个舞台像素 → 远端原生 177px
var rel = RemoteInputMath.ToNativeDelta(100, 0, 1448, 904, 2560, 1600);
Check("舞台 100px → 远端原生 177px", rel.Dx == 177 && rel.Dy == 0, $"实际 ({rel.Dx},{rel.Dy})");

// 100% DPI：原生 177px → 屏上位移 177px
var p100 = RemoteInputMath.ToScreenPhysical(177, 0, 2560, 1600, 2560, 1600, 100);
Check("DPI 100%：位移 177px", p100.Ax == 177 && p100.Ay == 0, $"实际 ({p100.Ax},{p100.Ay})");

// 125% DPI：相对位移单位是物理鼠标计数，不随系统缩放折算，仍为 177px（3D 游戏手感不再慢 1.25 倍）
var p125 = RemoteInputMath.ToScreenPhysical(177, 0, 2560, 1600, 2560, 1600, 125);
Check("DPI 125%：相对位移仍 177px（不除 DPI）", p125.Ax == 177 && p125.Ay == 0, $"实际 ({p125.Ax},{p125.Ay})");

// 150% 同样不折算
var p150 = RemoteInputMath.ToScreenPhysical(177, 0, 2560, 1600, 2560, 1600, 150);
Check("DPI 150%：相对位移仍 177px（不除 DPI）", p150.Ax == 177 && p150.Ay == 0, $"实际 ({p150.Ax},{p150.Ay})");

// 屏尺寸与原生基线不一致时按比例折算：原生 2560 宽 → 实际屏 3440 宽，177px → 238px
var ps = RemoteInputMath.ToScreenPhysical(177, 0, 3440, 1440, 2560, 1600, 100);
Check("屏 3440×1440 按比例折算", ps.Ax == 238 && ps.Ay == 0, $"实际 ({ps.Ax},{ps.Ay})");

// ───────────────── 音频帧编解码（AudioFramePacket / AudioCtlMessage） ─────────────────
// 现场：控制端完全听不到声音。整条链路（采集/发送/播放）原来是空的，本节锁死帧格式与编解码往返。

Console.WriteLine("AudioFramePacket");

var probePcm = new byte[AudioFormat.BytesPerFrame];
for (int i = 0; i < probePcm.Length; i++) probePcm[i] = (byte)(i & 0xFF);
var probePacket = AudioFramePacket.Encode(7, 123456789UL, probePcm);
Check("音频帧头长 = 14", probePacket.Length == AudioFramePacket.HeaderSize + probePcm.Length,
    probePacket.Length.ToString());
Check("音频帧解包往返",
    AudioFramePacket.TryDecode(probePacket, out var probeSeq, out var probeTicks, out var probeBack)
    && probeSeq == 7 && probeTicks == 123456789UL && probeBack.SequenceEqual(probePcm));

Check("残缺头解包失败", !AudioFramePacket.TryDecode(probePacket.AsSpan(0, 10), out _, out _, out _));
var probeBadLen = new SpanWriter(AudioFramePacket.HeaderSize + 4);
probeBadLen.U32(1);
probeBadLen.U64(2);
probeBadLen.U16(999);
probeBadLen.Bytes(new byte[4]);
Check("长度不符解包失败", !AudioFramePacket.TryDecode(probeBadLen.ToArray(), out _, out _, out _));

var probeCtl = new AudioCtlMessage { SampleRate = 48000, Channels = 2, FrameMs = 20, Seq = 9 };
var probeCtlBack = AudioCtlMessage.Parse(probeCtl.Serialize());
Check("音频协商包往返", probeCtlBack.SampleRate == 48000 && probeCtlBack.Channels == 2
    && probeCtlBack.FrameMs == 20 && probeCtlBack.Seq == 9);

// 帧格式必须由采样率/帧长/位深推导，禁止写死采样数或字节数（现场踩过 40ms 帧被标成 20ms）。
Check("帧格式常量自洽推导",
    AudioFormat.SamplesPerChannel == AudioFormat.SampleRate * AudioFormat.FrameMs / 1000
    && AudioFormat.SamplesPerFrame == AudioFormat.SamplesPerChannel * AudioFormat.Channels
    && AudioFormat.BytesPerFrame == AudioFormat.SamplesPerFrame * AudioFormat.BitsPerSample / 8
    && AudioFormat.FrameMs == 20);

// ───────────────── 重采样（PcmResampler） ─────────────────

Console.WriteLine("PcmResampler");

// 48k 立体声直通：输出帧数 == 输入帧数，采样值保持。
var passthrough = new short[AudioFormat.SamplesPerFrame * 2];
for (int i = 0; i < passthrough.Length; i++) passthrough[i] = (short)(i % 1000 - 500);
var directResampler = new PcmResampler(48000, 2);
var directOut = new short[passthrough.Length];
int directShorts = directResampler.Process(passthrough, directOut);
Check("48k 立体声直通帧数一致", directShorts == passthrough.Length, $"{directShorts}/{passthrough.Length}");
Check("直通采样值保持", directOut.AsSpan(0, directShorts).SequenceEqual(passthrough));

// 单声道上混立体声：左右相等且等于原值。
var mono = new short[AudioFormat.SamplesPerFrame];
for (int i = 0; i < mono.Length; i++) mono[i] = (short)(i % 2000 - 1000);
var monoResampler = new PcmResampler(48000, 1);
var monoOut = new short[mono.Length * 2];
int monoShorts = monoResampler.Process(mono, monoOut);
bool upmixOk = monoShorts == mono.Length * 2;
for (int i = 0; i < mono.Length && upmixOk; i++)
{
    upmixOk &= monoOut[i * 2] == mono[i] && monoOut[i * 2 + 1] == mono[i];
}
Check("单声道上混立体声", upmixOk);

// 44100 → 48000：输出帧数 ≈ 输入帧数 × 48000/44100（允许 1.5 帧误差）。
var cdInput = new short[44100 * 2 / 5];
var cdResampler = new PcmResampler(44100, 2);
var cdOut = new short[48000 * 2 / 5 + 64];
int cdShorts = cdResampler.Process(cdInput, cdOut);
double expectFrames = cdInput.Length / 2.0 * 48000.0 / 44100.0;
Check("44.1k→48k 帧数比例", Math.Abs(cdShorts / 2.0 - expectFrames) <= 1.5,
    $"{cdShorts / 2} vs {expectFrames:F1}");

// 静音块重采样后仍为 0，不出直流偏移。
var silenceInput = new short[AudioFormat.SamplesPerFrame];
var silenceResampler = new PcmResampler(44100, 2);
var silenceOut = new short[AudioFormat.SamplesPerFrame + 64];
int silenceShorts = silenceResampler.Process(silenceInput, silenceOut);
bool silenceOk = silenceShorts > 0;
for (int i = 0; i < silenceShorts; i++) silenceOk &= silenceOut[i] == 0;
Check("静音重采样不出直流", silenceOk);

// ───────────────── 抖动缓冲（JitterBuffer） ─────────────────

Console.WriteLine("JitterBuffer");

var jitter = new JitterBuffer(4);
for (uint i = 0; i < 6; i++)
{
    jitter.Enqueue(new AudioFrame { Seq = i, Pcm = new byte[1] });
}
Check("满容量只留 4 帧", jitter.Count == 4, jitter.Count.ToString());
Check("丢旧计数 = 2", jitter.TakeDroppedOldest() == 2);
Check("FIFO 先出最旧（seq=2）", jitter.TryDequeue(out var jf) && jf.Seq == 2, jf?.Seq.ToString());
jitter.Clear();
Check("清空后队列空", jitter.Count == 0);

// ───────────────── A2 像素吞吐预算（4K/带鱼屏 120fps 撕裂的判据） ─────────────────
// 现场 2026-12-13 00:23：2560×1600 请求 120fps、走 CPU 回读 4:4:4，配对失败 122/s → 整屏横条。
Console.WriteLine("A2 像素吞吐预算");

// 预算 → 可持续帧率：2560×1600（4.096M px）在 CPU 4:4:4 预算 300MP/s 下只够 73fps。
// 实测口径（RTX 5070，3440×1440，合成源 120fps）：444 缩放链 266fps / nv12 259fps /
// 无缩放 444 236fps / 无缩放 nv12 288fps；ddagrab 真实抓屏同尺寸只有 63~65fps
// —— 瓶颈在抓屏与屏刷新，预算取"留一倍余量的可持续值"。
Check("1440p 请求 120fps + CPU 4:4:4 封顶 73fps",
    PixelBudget.Sustainable(2560, 1600, 120, PixelBudget.Cpu444Mps) == 73,
    PixelBudget.Sustainable(2560, 1600, 120, PixelBudget.Cpu444Mps).ToString());
// 同尺寸走 nv12（600MP/s）能原样跑 120fps：不许无脑降到 24。
Check("1440p 请求 120fps + nv12 不降档",
    PixelBudget.Sustainable(2560, 1600, 120, PixelBudget.CpuNv12Mps) == 120,
    PixelBudget.Sustainable(2560, 1600, 120, PixelBudget.CpuNv12Mps).ToString());
// 4K（8.294M px）nv12 预算 600 → 72fps：请求 120 必须降到 72，不许把目标当真。
Check("4K 请求 120fps + nv12 封顶 72fps",
    PixelBudget.Sustainable(3840, 2160, 120, PixelBudget.CpuNv12Mps) == 72,
    PixelBudget.Sustainable(3840, 2160, 120, PixelBudget.CpuNv12Mps).ToString());
// 1080p 请求 60fps 在 gdigrab nv12 预算内原样放行（不该无脑降档）。
Check("1080p 请求 60fps 不降档",
    PixelBudget.Sustainable(1920, 1080, 60, PixelBudget.GdiNv12Mps) == 60);
// 预算再紧也不许低于 15fps（极低档位保住"能动"）。
Check("极低预算下限 15fps",
    PixelBudget.Sustainable(7680, 4320, 30, PixelBudget.Cpu444Mps) == 15,
    PixelBudget.Sustainable(7680, 4320, 30, PixelBudget.Cpu444Mps).ToString());

// 裸流管道（进程内抓屏 → stdin）按字节吞吐封顶：1440p@120（737MB/s）必须原样放行，
// 4K 的 72fps（896MB/s）必须降到管道上限以内（实测这条路 4K 只能产 38~50fps）。
Check("管道预算：1440p@120 不降档",
    PixelBudget.SustainableByBytes(2560, 1600, 120, PixelBudget.PipeNv12MBps) == 120,
    PixelBudget.SustainableByBytes(2560, 1600, 120, PixelBudget.PipeNv12MBps).ToString());
Check("管道预算：4K@72 降到 ≤64fps",
    PixelBudget.SustainableByBytes(3840, 2160, 72, PixelBudget.PipeNv12MBps) is > 55 and <= 64,
    PixelBudget.SustainableByBytes(3840, 2160, 72, PixelBudget.PipeNv12MBps).ToString());

// 真彩 4:4:4 是否值得保留：4K@120 下 4:4:4 只够 36fps、nv12 有 72fps → 降到 nv12（帧率优先）。
Check("4K 4:4:4 让路给 nv12", !PixelBudget.WorthTrueColor(3840, 2160, 120, PixelBudget.Gdi444Mps, PixelBudget.GdiNv12Mps));
// 1080p@60 两者都装得下 → 保留 4:4:4（画质优先）。
Check("1080p 4:4:4 保留", PixelBudget.WorthTrueColor(1920, 1080, 60, PixelBudget.Gdi444Mps, PixelBudget.GdiNv12Mps));
// 1440p@60：4:4:4 预算 73fps ≥ 60 → 保留 4:4:4 且不降档。
Check("1440p@60 保留 4:4:4 不降档",
    PixelBudget.WorthTrueColor(2560, 1600, 60, PixelBudget.Gdi444Mps, PixelBudget.GdiNv12Mps)
    && PixelBudget.Sustainable(2560, 1600, 60, PixelBudget.Gdi444Mps) == 60,
    PixelBudget.Sustainable(2560, 1600, 60, PixelBudget.Gdi444Mps).ToString());

// 急救入口分级（2026-12-18 定策）：判据先看"物理屏在不在活动拓扑"，再看有没有活跃会话。
// 现场事故就是 b 分支缺失：急救把在线会话的虚拟屏抽走 → 会话退 GDI+软编 → 采屏整条垮掉。
Console.WriteLine("显示急救分级");
Check("分级：无物理屏 → a 无条件恢复（有会话也照摘）",
    DisplaySelfHeal.DecideBranch(false, true, 3, false) == "a", DisplaySelfHeal.DecideBranch(false, true, 3, false));
Check("分级：无物理屏 + --force → 仍是 a",
    DisplaySelfHeal.DecideBranch(false, false, 0, true) == "a", DisplaySelfHeal.DecideBranch(false, false, 0, true));
Check("分级：物理屏正常 + 有会话用虚拟屏 → b 跳过",
    DisplaySelfHeal.DecideBranch(true, true, 1, false) == "b", DisplaySelfHeal.DecideBranch(true, true, 1, false));
Check("分级：b 现场加 --force → c 强制",
    DisplaySelfHeal.DecideBranch(true, true, 1, true) == "c", DisplaySelfHeal.DecideBranch(true, true, 1, true));
Check("分级：物理屏正常 + 无会话 → d 只清残留",
    DisplaySelfHeal.DecideBranch(true, true, 0, false) == "d", DisplaySelfHeal.DecideBranch(true, true, 0, false));
Check("分级：物理屏正常 + 无虚拟屏（无会话）→ d",
    DisplaySelfHeal.DecideBranch(true, false, 0, false) == "d");
Check("分级：物理屏正常 + 无虚拟屏（有会话）→ d 不动拓扑",
    DisplaySelfHeal.DecideBranch(true, false, 2, false) == "d");

// ───────────────── A3 断链重连策略（1s/2s/4s/8s，最多 8 次） ─────────────────
Console.WriteLine("A3 重连策略");

Check("第 1 次退避 1000ms", ReconnectPolicy.DelayMs(1) == 1000, ReconnectPolicy.DelayMs(1).ToString());
Check("第 2 次退避 2000ms", ReconnectPolicy.DelayMs(2) == 2000, ReconnectPolicy.DelayMs(2).ToString());
Check("第 3 次退避 4000ms", ReconnectPolicy.DelayMs(3) == 4000, ReconnectPolicy.DelayMs(3).ToString());
Check("第 4 次退避 8000ms", ReconnectPolicy.DelayMs(4) == 8000);
Check("第 8 次仍封顶 8000ms", ReconnectPolicy.DelayMs(8) == 8000, ReconnectPolicy.DelayMs(8).ToString());
Check("次数上限 8", ReconnectPolicy.MaxAttempts == 8);
Check("界面文案 = 重连中 3/8", ReconnectPolicy.ProgressText(3) == "重连中 3/8", ReconnectPolicy.ProgressText(3));
Check("文案越界被夹到 1/8", ReconnectPolicy.ProgressText(0) == "重连中 1/8", ReconnectPolicy.ProgressText(0));
Check("7 次失败仍允许重试", ReconnectPolicy.ShouldRetry(7));
Check("8 次失败不再重试", !ReconnectPolicy.ShouldRetry(8));



// === E2-TESTS BEGIN ===
Console.WriteLine("E2 重连策略 / 输出档位");

Check("重连文案 3/8", ReconnectPolicy.ProgressText(3, 8) == "重连中 3/8", ReconnectPolicy.ProgressText(3, 8));
Check("重连文案 attempt 越界钳制到 8/8", ReconnectPolicy.ProgressText(9, 8) == "重连中 8/8", ReconnectPolicy.ProgressText(9, 8));
Check("第 1 次等待 1s", ReconnectPolicy.DelayMs(1) == 1000);
Check("第 2 次等待 2s", ReconnectPolicy.DelayMs(2) == 2000);
Check("第 3 次等待 4s", ReconnectPolicy.DelayMs(3) == 4000);
Check("退避封顶 8s", ReconnectPolicy.DelayMs(5) == 8000);
Check("失败 7 次仍可重试", ReconnectPolicy.ShouldRetry(7));
Check("失败 8 次不再重试", !ReconnectPolicy.ShouldRetry(8));

Check("跟随被控端不需要超级屏", !OutputPolicy.NeedsSuperScreen(OutputPolicy.ModeNative, 3840, 2160, 2560, 1440));
Check("其他分辨率 ≠ 原生需要超级屏", OutputPolicy.NeedsSuperScreen(OutputPolicy.ModeCustom, 3840, 2160, 2560, 1440));
Check("其他分辨率 = 原生不需要超级屏", !OutputPolicy.NeedsSuperScreen(OutputPolicy.ModeCustom, 1920, 1080, 1920, 1080));
Check("跟随当前屏 ≠ 原生需要超级屏", OutputPolicy.NeedsSuperScreen(OutputPolicy.ModeClientScreen, 3440, 1440, 2560, 1440));
Check("尺寸非法按不需要处理", !OutputPolicy.NeedsSuperScreen(OutputPolicy.ModeCustom, 0, 0, 2560, 1440));
Check("原生档还原物理屏", OutputPolicy.RestorePhysical(OutputPolicy.ModeNative));
Check("非原生档不还原物理屏", !OutputPolicy.RestorePhysical(OutputPolicy.ModeCustom));
// === E2-TESTS END ===
// ───────────────── A4 会话排障日志（每个会话一份、保留最近 10 份） ─────────────────
Console.WriteLine("A4 会话诊断日志");

string diagRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "lanremote-diag-selftest");
try { if (System.IO.Directory.Exists(diagRoot)) System.IO.Directory.Delete(diagRoot, true); } catch { }
System.IO.Directory.CreateDirectory(diagRoot);

var diag = SessionDiag.Open("agent", diagRoot);
Check("会话日志已打开", diag != null && diag.Path != null && System.IO.File.Exists(diag.Path), diag?.Path);
if (diag != null)
{
    diag.Cut("[切档] 请求=3840×2160 跟随=2 虚拟屏=False");
    diag.Note("[切档] 模式表=… 共 12 档，含目标档 3840×2160=否 rc=-2");
    diag.Note("[编码] argv（原样）：-vf hwdownload,format=bgra,scale=2000:1250:flags=bicubic,format=yuv444p -g 120");
    diag.Sample("[采样] 采集≈0fps 编码=48fps 发送=812KB/s 在途=2");
    diag.FailTier("切档 3840×2160");
    diag.Tear("客户端喂 40 帧仍 0 帧输出 → 重建");
    diag.Summarize(47.6, "结束原因=控制端断开 编码器=hevc_nvenc/48fps");

    // 正在写的文件只能共享读（File.ReadAllText 会因 FileShare 冲突 IOException —— 导出诊断包的同一个坑）
    string? body = SessionDiag.ReadTextShared(diag.Path!);
    Check("在写状态下仍能共享读取（导出诊断包不炸）", body != null && body.Length > 0);
    body ??= string.Empty;
    Check("结论行自动落盘", body.Contains("本次会话结论"));
    Check("结论含撕裂次数", body.Contains("撕裂/重建=1 次"));
    Check("结论含失败档位", body.Contains("切档 3840×2160"));
    Check("结论含平均 fps", body.Contains("平均有效 fps=47.6"));
    Check("采样行带毫秒时间戳", System.Text.RegularExpressions.Regex.IsMatch(body, @"\d\d:\d\d:\d\d\.\d\d\d\s+\[采样\]"));
    diag.Dispose();
}

// 滚动：目录里塞 12 份旧日志后再 Open，最终只保留 10 份（含刚新建的这份）。
for (int i = 0; i < 12; i++)
{
    string f = System.IO.Path.Combine(diagRoot, $"20260101-0000{i:D2}-session.log");
    System.IO.File.WriteAllText(f, "old");
    System.IO.File.SetLastWriteTime(f, DateTime.Now.AddMinutes(-60 + i));
}
var diag2 = SessionDiag.Open("agent", diagRoot);
int left = System.IO.Directory.GetFiles(diagRoot, "*-session.log").Length;
Check("滚动后只保留最近 10 份", left <= SessionDiag.KeepFiles, left.ToString());
diag2?.Dispose();
try { System.IO.Directory.Delete(diagRoot, true); } catch { }

// ───────────────── 视口点击映射（ViewportMap，P1-6） ─────────────────
// 现场：TryMapPoint 以前把 DIP（ActualWidth）和渲染面物理像素直除，两套单位混式。
// 下面四组不变量锁住：①contain 等比不变形；②居中黑边对称；③越界 clamp 口径；④DPI 换算。

Console.WriteLine("ViewportMap 点击映射");

// ① contain 等比缩放：stage 1000×600、render 2560×1600、dpi 1.0，图幅按比例装入、不变形
var vmLayout = ViewportMap.ComputeLayout(1000, 600, 2560, 1600, 1.0, 1.0);
Check("视口布局可计算（非非法输入）", vmLayout != null);
if (vmLayout is { } vm)
{
    double srcRatio = 2560.0 / 1600.0;
    double drawRatio = vm.DrawW / vm.DrawH;
    Check("contain 后宽高比不变形（误差 <0.5%）", Math.Abs(drawRatio - srcRatio) / srcRatio < 0.005,
        $"draw {vm.DrawW}×{vm.DrawH} ratio={drawRatio:F4}");
    Check("contain 绘制区不超出 stage", vm.DrawW <= 1000 && vm.DrawH <= 600,
        $"draw {vm.DrawW}×{vm.DrawH}");
}

var vmCenter = ViewportMap.MapPoint(1000, 600, 2560, 1600, 1.0, 1.0, 500, 300, false);
Check("中心点映射到流坐标中心 (1280,800) 且在画面内",
    vmCenter.Inside && vmCenter.X == 1280 && vmCenter.Y == 800,
    $"({vmCenter.X},{vmCenter.Y}) inside={vmCenter.Inside}");

// ② 居中黑边偏移：stage 比图幅宽 → 左右黑边对称；比图幅高 → 上下对称
var vmWide = ViewportMap.ComputeLayout(1000, 600, 2560, 1600, 1.0, 1.0);
if (vmWide is { } w)
{
    Check("宽容器：左右黑边对称（2×OffsetX + DrawW = stageW）",
        Math.Abs(2 * w.OffsetX + w.DrawW - 1000) < 1e-9 && w.OffsetX >= 0,
        $"OffsetX={w.OffsetX:F2} DrawW={w.DrawW:F2}");
    Check("宽容器：上下无黑边（OffsetY=0）", Math.Abs(w.OffsetY) < 1e-9, $"OffsetY={w.OffsetY:F2}");
}

var vmTall = ViewportMap.ComputeLayout(800, 800, 2560, 1600, 1.0, 1.0);
if (vmTall is { } tall)
{
    Check("高容器：上下黑边对称（2×OffsetY + DrawH = stageH）",
        Math.Abs(2 * tall.OffsetY + tall.DrawH - 800) < 1e-9 && tall.OffsetY >= 0,
        $"OffsetY={tall.OffsetY:F2} DrawH={tall.DrawH:F2}");
    Check("高容器：左右无黑边（OffsetX=0）", Math.Abs(tall.OffsetX) < 1e-9, $"OffsetX={tall.OffsetX:F2}");
}

// ③ 越界 clamp：点在画面外 → Inside=false；clamp=true 夹到 [0, render-1]，clamp=false 不夹
var vmLeftNoClamp = ViewportMap.MapPoint(1000, 600, 2560, 1600, 1.0, 1.0, -100, 300, false);
Check("左黑边 clamp=false：Inside=false 且坐标按公式不夹",
    !vmLeftNoClamp.Inside && vmLeftNoClamp.X == -320 && vmLeftNoClamp.Y == 800,
    $"({vmLeftNoClamp.X},{vmLeftNoClamp.Y}) inside={vmLeftNoClamp.Inside}");

var vmLeftClamp = ViewportMap.MapPoint(1000, 600, 2560, 1600, 1.0, 1.0, -100, 300, true);
Check("左黑边 clamp=true：Inside=false 且 X 夹到左缘 0",
    !vmLeftClamp.Inside && vmLeftClamp.X == 0 && vmLeftClamp.Y == 800,
    $"({vmLeftClamp.X},{vmLeftClamp.Y}) inside={vmLeftClamp.Inside}");

var vmBelowClamp = ViewportMap.MapPoint(1000, 600, 2560, 1600, 1.0, 1.0, 500, 700, true);
Check("画面下方越界 clamp=true：Y 夹到下缘 1599",
    !vmBelowClamp.Inside && vmBelowClamp.Y == 1599 && vmBelowClamp.X == 1280,
    $"({vmBelowClamp.X},{vmBelowClamp.Y}) inside={vmBelowClamp.Inside}");

var vmBelowNoClamp = ViewportMap.MapPoint(1000, 600, 2560, 1600, 1.0, 1.0, 500, 700, false);
Check("画面下方越界 clamp=false：Y 不夹（超出 1599）",
    !vmBelowNoClamp.Inside && vmBelowNoClamp.Y > 1599,
    $"({vmBelowNoClamp.X},{vmBelowNoClamp.Y})");

var vmOutClamp = ViewportMap.MapPoint(1000, 600, 2560, 1600, 1.0, 1.0, 3000, -200, true);
Check("clamp=true 越界坐标恒在 [0, render-1] 内",
    !vmOutClamp.Inside && vmOutClamp.X is >= 0 and <= 2559 && vmOutClamp.Y is >= 0 and <= 1599,
    $"({vmOutClamp.X},{vmOutClamp.Y})");

// ④ DPI 换算：dpiX=2、renderW=1446 → 图幅 DIP 宽 723；dpiY=1.25、renderH=900 → DIP 高 720
var vmDpi = ViewportMap.ComputeLayout(1000, 800, 1446, 900, 2.0, 1.25);
Check("dpiX=2：图幅 DIP 宽 = 1446/2 = 723", vmDpi != null && Math.Abs(vmDpi.Value.DipW - 723) < 1e-9,
    vmDpi?.DipW.ToString());
Check("dpiY=1.25：图幅 DIP 高 = 900/1.25 = 720", vmDpi != null && Math.Abs(vmDpi.Value.DipH - 720) < 1e-9,
    vmDpi?.DipH.ToString());

var vmDpiCenter = ViewportMap.MapPoint(1000, 600, 1446, 800, 2.0, 1.0, 500, 300, false);
Check("DPI 非 100% 下中心点仍映射到流中心 (723,400)",
    vmDpiCenter.Inside && vmDpiCenter.X == 723 && vmDpiCenter.Y == 400,
    $"({vmDpiCenter.X},{vmDpiCenter.Y}) inside={vmDpiCenter.Inside}");

// 防御：空/非正输入保守返回 Inside=false、坐标 0，不抛异常
var vmBadStage = ViewportMap.MapPoint(0, 600, 2560, 1600, 1.0, 1.0, 100, 100, true);
Check("stage 宽非正 → 保守 Inside=false", !vmBadStage.Inside && vmBadStage.X == 0 && vmBadStage.Y == 0);
var vmBadDpi = ViewportMap.MapPoint(1000, 600, 2560, 1600, 0, 1.0, 100, 100, true);
Check("dpiX 非正 → 保守 Inside=false", !vmBadDpi.Inside && vmBadDpi.X == 0 && vmBadDpi.Y == 0);
var vmBadRender = ViewportMap.MapPoint(1000, 600, 0, 1600, 1.0, 1.0, 100, 100, true);
Check("渲染宽非正 → 保守 Inside=false", !vmBadRender.Inside && vmBadRender.X == 0 && vmBadRender.Y == 0);

// ───────────────── 延迟显示判定（LatencyDisplay） ─────────────────
// 现场：样本陈旧/时钟未对齐时状态栏仍亮不可信数字。下面锁住 Unknown/Live/Stale 三态口径：
// Unknown 渲染「—」（Value=null）；Stale 保留旧值；clockAligned=null 按已对齐处理。

Console.WriteLine("LatencyDisplay 延迟判定");

var latLive = LatencyDisplay.Decide(120, 100, true);
Check("新鲜样本 120ms / 帧龄 100 → Live 且值保留 120",
    latLive.State == LatencyState.Live && latLive.Value == 120,
    $"{latLive.State} value={latLive.Value}");

var latStale = LatencyDisplay.Decide(600, 500, true);
Check("帧龄 500>400 → Stale，旧值 600 保留",
    latStale.State == LatencyState.Stale && latStale.Value == 600,
    $"{latStale.State} value={latStale.Value}");

var latNeg = LatencyDisplay.Decide(-1, 100, true);
Check("videoLatency=-1 → Unknown 且 Value=null",
    latNeg.State == LatencyState.Unknown && latNeg.Value == null,
    $"{latNeg.State} value={latNeg.Value}");

var latUnaligned = LatencyDisplay.Decide(800, 100, false);
Check("clockAligned=false 但样本 800 → Unknown 且 Value=null",
    latUnaligned.State == LatencyState.Unknown && latUnaligned.Value == null,
    $"{latUnaligned.State} value={latUnaligned.Value}");

var latOutOfRange = LatencyDisplay.Decide(12000, 100, true);
Check("样本 12000 超量程上限 → Unknown 且 Value=null",
    latOutOfRange.State == LatencyState.Unknown && latOutOfRange.Value == null,
    $"{latOutOfRange.State} value={latOutOfRange.Value}");

var latNullAlign = LatencyDisplay.Decide(120, 100, null);
Check("clockAligned=null（旧端未回传）→ 按已对齐判 Live",
    latNullAlign.State == LatencyState.Live && latNullAlign.Value == 120,
    $"{latNullAlign.State} value={latNullAlign.Value}");

var latBoundaryAge = LatencyDisplay.Decide(120, 400, true);
Check("帧龄恰等于 400 不算超阈 → Live",
    latBoundaryAge.State == LatencyState.Live && latBoundaryAge.Value == 120,
    $"{latBoundaryAge.State} value={latBoundaryAge.Value}");

// ───────────────── 前台回拉判定（BacklogRecovery） ─────────────────
// 纯时钟间隔判定：未连接/输入已释放不恢复；首次 flush 直接允许；间隔内不重复触发。

Console.WriteLine("BacklogRecovery 回拉判定");

Check("未连接 → 不恢复",
    !BacklogRecovery.ShouldRecoverOnForeground(1000, 1500, 100, false, false));
Check("输入已释放 → 不恢复",
    !BacklogRecovery.ShouldRecoverOnForeground(1000, 1500, 100, true, true));
Check("距上次 flush 不足间隔 → 不恢复",
    !BacklogRecovery.ShouldRecoverOnForeground(1000, 1050, 100, true, false));
Check("超过最小间隔 → 允许恢复",
    BacklogRecovery.ShouldRecoverOnForeground(1000, 1100, 100, true, false));
Check("lastFlushTicks<=0 首次 → 允许恢复",
    BacklogRecovery.ShouldRecoverOnForeground(0, 500, 100, true, false));

// ───────────────── 预热回退帧率（FpsPlan） ─────────────────
// 预热成功且未按旧参数顶住 → 新档；预热失败或旧参数恢复 → 旧档；不做 fps 钳制。

Console.WriteLine("FpsPlan 帧率落点");

Check("预热成功未回退 → 取 requested 120",
    FpsPlan.ResolveWarmRollback(120, 60, false, true) == 120);
Check("预热成功但 recoveredOnOldParams=true → 回旧档 60",
    FpsPlan.ResolveWarmRollback(120, 60, true, true) == 60);
Check("warmSucceeded=false → 回旧档 60",
    FpsPlan.ResolveWarmRollback(120, 60, false, false) == 60);

// ───────────────── 单调 pts 保护（PtsGuard） ─────────────────
// 未对齐时钟不判；首样本立基线；IDR 重置基线；并列/回退拒绝；正常递增通过。

Console.WriteLine("PtsGuard 单调时间戳");

var pgUnaligned = PtsGuard.Check(5000u, 0u, false);
Check("pts=0 未对齐 → 接受且基线不动",
    pgUnaligned.Accept && pgUnaligned.Reason == PtsRejectReason.Unaligned && pgUnaligned.Baseline == 5000u);

var pgFirst = PtsGuard.Check(0u, 4200u, false);
Check("首个已对齐样本 → 接受并立基线",
    pgFirst.Accept && pgFirst.Reason == PtsRejectReason.First && pgFirst.Baseline == 4200u);

var pgForward = PtsGuard.Check(4200u, 4217u, false);
Check("正常递增 → 接受并推进基线",
    pgForward.Accept && pgForward.Reason == PtsRejectReason.Ok && pgForward.Baseline == 4217u);

var pgDup = PtsGuard.Check(4217u, 4217u, false);
Check("并列（相同）pts → 拒绝 Duplicate",
    !pgDup.Accept && pgDup.Reason == PtsRejectReason.Duplicate && pgDup.Baseline == 4217u);

var pgBack = PtsGuard.Check(4217u, 4201u, false);
Check("回退（更小）pts → 拒绝 Backward",
    !pgBack.Accept && pgBack.Reason == PtsRejectReason.Backward && pgBack.Baseline == 4217u);

var pgKeyDup = PtsGuard.Check(4217u, 4217u, true);
Check("关键帧并列 pts → 接受并重置基线",
    pgKeyDup.Accept && pgKeyDup.Reason == PtsRejectReason.KeyframeReset && pgKeyDup.Baseline == 4217u);

var pgKeyBack = PtsGuard.Check(4217u, 4100u, true);
Check("关键帧回退 pts → 接受并重置基线",
    pgKeyBack.Accept && pgKeyBack.Reason == PtsRejectReason.KeyframeReset && pgKeyBack.Baseline == 4100u);

var pgDupAfterReset = PtsGuard.Check(4100u, 4100u, false);
Check("IDR 重置后再次并列 → 拒绝 Duplicate",
    !pgDupAfterReset.Accept && pgDupAfterReset.Reason == PtsRejectReason.Duplicate);

// ───────────────── 握手防乒乓（HandshakeSyncPolicy） ─────────────────
// 二次 Ack 拓扑未变 → 不重建；种子指令一会话一次；二次 Ack 不重复强制关键帧。

Console.WriteLine("HandshakeSyncPolicy 防乒乓");

var hsFirst = new HandshakeKey(1, 3840, 2160, VideoCodec.H265, true);
var hsSame = new HandshakeKey(1, 3840, 2160, VideoCodec.H265, true);
Check("二次 Ack 同屏数/尺寸/编码/真彩 → 拓扑未变（不重建）",
    !HandshakeSyncPolicy.TopologyChanged(hsFirst, hsSame));

Check("屏数变化 → 拓扑变化",
    HandshakeSyncPolicy.TopologyChanged(hsFirst, new HandshakeKey(2, 3840, 2160, VideoCodec.H265, true)));
Check("原生宽度变化 → 拓扑变化",
    HandshakeSyncPolicy.TopologyChanged(hsFirst, new HandshakeKey(1, 2560, 2160, VideoCodec.H265, true)));
Check("原生高度变化 → 拓扑变化",
    HandshakeSyncPolicy.TopologyChanged(hsFirst, new HandshakeKey(1, 3840, 1600, VideoCodec.H265, true)));
Check("编码格式变化 → 拓扑变化",
    HandshakeSyncPolicy.TopologyChanged(hsFirst, new HandshakeKey(1, 3840, 2160, VideoCodec.H264, true)));
Check("真彩开关变化 → 拓扑变化",
    HandshakeSyncPolicy.TopologyChanged(hsFirst, new HandshakeKey(1, 3840, 2160, VideoCodec.H265, false)));
Check("空快照（首次握手）→ 视为拓扑变化",
    HandshakeSyncPolicy.TopologyChanged(default, hsFirst));

Check("种子：配置了且未发过 → 应发",
    HandshakeSyncPolicy.ShouldSendSeededDisplay(seedConfigured: true, alreadySent: false));
Check("种子：已发过 → 不再发",
    !HandshakeSyncPolicy.ShouldSendSeededDisplay(seedConfigured: true, alreadySent: true));
Check("种子：未配置 → 不发",
    !HandshakeSyncPolicy.ShouldSendSeededDisplay(seedConfigured: false, alreadySent: false));

Check("质量：拓扑未变且需同步 → 不重复发强制关键帧",
    !HandshakeSyncPolicy.ShouldSyncQuality(topologyChanged: false, fpsOrColorNeedsSync: true));
Check("质量：拓扑变但无需同步 → 不发",
    !HandshakeSyncPolicy.ShouldSyncQuality(topologyChanged: true, fpsOrColorNeedsSync: false));
Check("质量：拓扑变且需同步 → 发强制关键帧",
    HandshakeSyncPolicy.ShouldSyncQuality(topologyChanged: true, fpsOrColorNeedsSync: true));
Check("质量：首次握手且需同步 → 发",
    HandshakeSyncPolicy.ShouldSyncQuality(topologyChanged: true, fpsOrColorNeedsSync: true));

// ───────────────── 缺参考帧突发（RefBurstPolicy） ─────────────────

Console.WriteLine("RefBurstPolicy 缺参考帧突发");

// 契约 1：增量不足阈值，不触发。
var rb1 = new RefBurstPolicy();
Check("增量 3 < 12 → 不催 IDR", !rb1.ShouldRequestIdr(3, 1000));

// 契约 2：窗口内累计超阈值 → 触发，并记下冷却起点。
var rb2 = new RefBurstPolicy();
Check("累计 15 ≥ 12 → 催 IDR", rb2.ShouldRequestIdr(15, 1000));

// 契约 3：冷却期内再次超阈值也不重复催。
Check("冷却期内 → 不重复催 IDR", !rb2.ShouldRequestIdr(30, 1800));

// 契约 4：超过冷却期后再达阈值 → 允许再次催。
Check("冷却期外 → 再次催 IDR", rb2.ShouldRequestIdr(45, 2600));

// 契约 5：计数被重建归零（负增量）→ 不构成突发，累计窗口复位。
var rb5 = new RefBurstPolicy();
rb5.ShouldRequestIdr(10, 1000);
Check("重建后计数归零 → 不催 IDR", !rb5.ShouldRequestIdr(0, 1200));
Check("归零后零散增量不触发", !rb5.ShouldRequestIdr(4, 1400));

// 契约 6：窗口过期后累计数重新起算，旧窗口的盈余不带入新窗口。
var rb6 = new RefBurstPolicy();
Check("首段 10（窗口内 < 12）→ 不催", !rb6.ShouldRequestIdr(10, 1000));
Check("窗口过期后再来 3 → 累计重起，不催", !rb6.ShouldRequestIdr(13, 2200));

// 契约 7：Reset 后基线清零，策略回到初始态。
var rb7 = new RefBurstPolicy();
rb7.ShouldRequestIdr(20, 1000);
rb7.Reset();
Check("Reset 后零散增量不触发", !rb7.ShouldRequestIdr(5, 1000));
Check("Reset 后超阈值可触发", rb7.ShouldRequestIdr(15, 1100));

// ───────────────── 码流尺寸自检（SpsSize） ─────────────────
// 解码器按固定帧字节数读 stdout，真实分辨率变了就必须重建，判据只能是 SPS。
// 下面这段是现场 ffmpeg/x264 编码 320×180 真实输出的 SPS（含基准码流起始码）。

Console.WriteLine("SpsSize");

var sps320x180 = Convert.FromHexString("000000016742C00BD901419F9F011000000300100000030140F142A480");
Check("320×180 的 SPS 解析正确", SpsSize.Parse(sps320x180) == (320, 180),
    $"实际 {SpsSize.Parse(sps320x180)}");

// 三字节起始码（码流中段常见）与四字节起始码必须给出同一个答案
var sps3Byte = Convert.FromHexString("0000016742C00BD901419F9F011000000300100000030140F142A480");
Check("三字节起始码同样解析为 320×180", SpsSize.Parse(sps3Byte) == (320, 180),
    $"实际 {SpsSize.Parse(sps3Byte)}");

Check("空数据返回 null", SpsSize.Parse(ReadOnlySpan<byte>.Empty) == null);
Check("没有起始码返回 null", SpsSize.Parse(new byte[] { 0x67, 0x42, 0xC0, 0x0B }) == null);
Check("只有 PPS 没有 SPS 返回 null",
    SpsSize.Parse(Convert.FromHexString("0000000168CB83CB20")) == null);
Check("SPS 被截断返回 null",
    SpsSize.Parse(Convert.FromHexString("000000016742C0")) == null);
// 现场 ffmpeg hevc_nvenc 编码 1360×768 的真实 SPS：coded_width=1376，靠 conformance window 裁回 1360。
var spsHevc1360 = Convert.FromHexString("00000001420101016000000300900000030000030078A002B080301C4F96674A421191BF50C0404000000300400000079801779440002DC6C0000F424040");
Check("HEVC 1360×768 的 SPS 解析为显示宽度 1360 而非对齐宽度 1376",
    SpsSize.Parse(spsHevc1360) == (1360, 768), $"实际 {SpsSize.Parse(spsHevc1360)}");

// 环境探测 → 决策 → 兜底 三层的矩阵单测（6 种伪造环境 + 探测抛异常兜底 + 降级/恢复链路）。
// 故意把它的失败数并入 failed，使进程退出码仍是"失败总数"，不会出现"跑了但没算进退出码"。
Console.WriteLine();
Console.WriteLine("=== 环境探测与决策矩阵 ===");
failed += LanRemote.UnitTests.EnvironmentMatrixTests.Run();

// 三层接线（探测→决策→兜底接进主链路）的契约单测：独立开关、探测整体超时、兜底不静默降级、回退锁存。
Console.WriteLine();
Console.WriteLine("=== 三层接线（开关 / 超时 / 回退） ===");
failed += LanRemote.UnitTests.EnvWiringTests.Run();

// 音频低延迟档位（开关默认开 / 一键回退到旧参数 / 舵机把 300ms 驻留拉回 target）的契约单测。
Console.WriteLine();
Console.WriteLine("=== 音频低延迟档位 ===");
failed += LanRemote.UnitTests.AudioLatencyTests.Run();

// e2e 帧戳（帧头往返 / 旧短包兼容 / 能力位 bit14/15 / N/A 聚合 / 序号断裂清环）的契约单测。
Console.WriteLine();
Console.WriteLine("=== e2e 帧戳（帧头 / 兼容 / 能力位 / 聚合） ===");
failed += LanRemote.UnitTests.E2eLatencyTests.Run();

Console.WriteLine();
Console.WriteLine("=== 被控端能力闸门（CapabilityPolicy / --no-* 参数） ===");
failed += LanRemote.UnitTests.CapabilityPolicyTests.Run();

Console.WriteLine();
Console.WriteLine("=== 连接码失败限流（AuthRateLimiter） ===");
failed += LanRemote.UnitTests.AuthRateLimiterTests.Run();

Console.WriteLine();
Console.WriteLine("=== T2 网络加固（私网来源 / DPAPI 连接码） ===");
failed += LanRemote.UnitTests.SecurityHardeningTests.Run();

// 2026-12-18：码率不再随 fps 线性翻倍 + DisplayMode 尾部 ForceVirtual/Fps 的旧载荷兼容。
Console.WriteLine();
Console.WriteLine("=== 帧率驱动虚拟屏（码率补偿 / DisplayMode 尾字段） ===");
failed += LanRemote.UnitTests.FpsBitrateTests.Run();

// 2026-12-20：下载路径对称（相对名落接收目录）+ 活动文件下载接受口径。
Console.WriteLine();
Console.WriteLine("=== FileServe 下载侧策略 ===");
failed += LanRemote.UnitTests.FileServePolicyTests.Run();

// ───────────────── 受控诊断靶子（白名单 / 钳制 / 往返） ─────────────────

Console.WriteLine();
Console.WriteLine("DiagnosticLauncher 诊断靶子");

Check("秒数 0 → 默认 20", DiagnosticLauncher.ClampSeconds(0) == 20);
Check("秒数负数 → 默认 20", DiagnosticLauncher.ClampSeconds(-3) == 20);
Check("秒数低于下限 → 钳到 5", DiagnosticLauncher.ClampSeconds(3) == 5);
Check("秒数高于上限 → 钳到 60", DiagnosticLauncher.ClampSeconds(999) == 60);
Check("边界 5 保持", DiagnosticLauncher.ClampSeconds(5) == 5);
Check("边界 60 保持", DiagnosticLauncher.ClampSeconds(60) == 60);

Check("参数仅含白名单秒数（默认档）",
    DiagnosticLauncher.BuildArguments(20) == "--seconds 20", DiagnosticLauncher.BuildArguments(20));
Check("参数秒数被钳制到下限",
    DiagnosticLauncher.BuildArguments(3) == "--seconds 5");
Check("参数秒数被钳制到上限",
    DiagnosticLauncher.BuildArguments(999) == "--seconds 60");

var launchRoot = Path.Combine(Path.GetTempPath(), "lanremote-diag-test", Guid.NewGuid().ToString("N"));
var diagInside = Path.Combine(launchRoot, DiagnosticLauncher.TargetFileName);
Check("根目录内固定名文件 → 路径在接收目录内", DiagnosticLauncher.IsInsideRoot(launchRoot, diagInside));
var diagEscape = Path.GetFullPath(Path.Combine(launchRoot, "..", "..", "evil.exe"));
Check(".. 穿越路径 → 越出接收目录", !DiagnosticLauncher.IsInsideRoot(launchRoot, diagEscape));
Check("空根目录 → 判越界", !DiagnosticLauncher.IsInsideRoot("", diagInside));

var (missPath, missReason) = DiagnosticLauncher.ResolveTarget(launchRoot);
Check("靶子文件缺失 → 回执原因非空", missPath == null && !string.IsNullOrWhiteSpace(missReason), missReason);
var (emptyPath, emptyReason) = DiagnosticLauncher.ResolveTarget("");
Check("接收目录未配置 → 回执原因非空", emptyPath == null && !string.IsNullOrWhiteSpace(emptyReason));

// 协议往返：动作 16 + 秒数，序列化/解析一致（老载荷缺 Value 按 0）
var diagMsg = new ControlMessage { Action = ControlAction.LaunchDiagnostic, Value = 30 };
var diagBack = ControlMessage.Parse(diagMsg.Serialize());
Check("LaunchDiagnostic=16 协议往返动作一致", diagBack.Action == ControlAction.LaunchDiagnostic);
Check("LaunchDiagnostic=16 协议往返秒数一致", diagBack.Value == 30, $"实际 {diagBack.Value}");

// 协议往返：动作 17 虚拟屏重载，序列化/解析一致
var reloadMsg = new ControlMessage { Action = ControlAction.ReloadVirtualDisplay, Value = 0 };
var reloadBack = ControlMessage.Parse(reloadMsg.Serialize());
Check("ReloadVirtualDisplay=17 协议往返动作一致", reloadBack.Action == ControlAction.ReloadVirtualDisplay);

// 守卫复位：靶子缺失属于可重试失败，失败出口必须释放守卫，不能把后续启动永久拒成"已在运行"
var diagEmptyDir = Path.Combine(Path.GetTempPath(), "lanremote-diag-empty", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(diagEmptyDir);
var firstTry = DiagnosticLauncher.TryStart(diagEmptyDir, 20);
var secondTry = DiagnosticLauncher.TryStart(diagEmptyDir, 20);
Check("靶子缺失：首次启动被拒", !firstTry.Ok);
Check("靶子缺失：第二次仍可进入（守卫已复位，不判为已在运行）",
    !secondTry.Ok && secondTry.Detail != "诊断靶子已在运行", secondTry.Detail);

// ───────────────── 安全快捷键修饰键归类（通用码 + 左右专属码） ─────────────────
Console.WriteLine("HotkeyModifiers");

// Ctrl：通用 0x11 / 左 0xA2 / 右 0xA3
Check("Ctrl 通用码 0x11 归类", HotkeyModifiers.IsCtrl(0x11));
Check("Ctrl 左码 0xA2 归类", HotkeyModifiers.IsCtrl(0xA2));
Check("Ctrl 右码 0xA3 归类", HotkeyModifiers.IsCtrl(0xA3));
Check("Ctrl 不误判 Alt", !HotkeyModifiers.IsCtrl(0x12) && !HotkeyModifiers.IsCtrl(0xA4));
Check("Ctrl 不误判 Shift", !HotkeyModifiers.IsCtrl(0x10) && !HotkeyModifiers.IsCtrl(0xA0));

// Alt：通用 0x12 / 左 0xA4 / 右 0xA5
Check("Alt 通用码 0x12 归类", HotkeyModifiers.IsAlt(0x12));
Check("Alt 左码 0xA4 归类", HotkeyModifiers.IsAlt(0xA4));
Check("Alt 右码 0xA5 归类", HotkeyModifiers.IsAlt(0xA5));
Check("Alt 不误判 Ctrl", !HotkeyModifiers.IsAlt(0x11) && !HotkeyModifiers.IsAlt(0xA2));
Check("Alt 不误判 Shift", !HotkeyModifiers.IsAlt(0x10) && !HotkeyModifiers.IsAlt(0xA1));

// Shift：通用 0x10 / 左 0xA0 / 右 0xA1
Check("Shift 通用码 0x10 归类", HotkeyModifiers.IsShift(0x10));
Check("Shift 左码 0xA0 归类", HotkeyModifiers.IsShift(0xA0));
Check("Shift 右码 0xA1 归类", HotkeyModifiers.IsShift(0xA1));
Check("Shift 不误判 Ctrl", !HotkeyModifiers.IsShift(0x11) && !HotkeyModifiers.IsShift(0xA3));
Check("Shift 不误判 Alt", !HotkeyModifiers.IsShift(0x12) && !HotkeyModifiers.IsShift(0xA5));

// 普通键/功能键不属于任何修饰键
Check("普通键 Q(0x51) 非修饰", !HotkeyModifiers.IsCtrl(0x51) && !HotkeyModifiers.IsAlt(0x51) && !HotkeyModifiers.IsShift(0x51));
Check("Esc(0x1B) 非修饰", !HotkeyModifiers.IsCtrl(0x1B) && !HotkeyModifiers.IsAlt(0x1B) && !HotkeyModifiers.IsShift(0x1B));
Check("F11(0x7A) 非修饰", !HotkeyModifiers.IsCtrl(0x7A) && !HotkeyModifiers.IsAlt(0x7A) && !HotkeyModifiers.IsShift(0x7A));

// ───────────────── CCD 整表提交判据（DisplaySubmitPolicy） ─────────────────
//
// 背景（2026-12-21 现场）：整表里有"目标可用但模式索引无效"的 path 时，
// 带 SDC_SAVE_TO_DATABASE 的提交会把坏条目写进显示数据库，之后整机任何
// SetDisplayConfig 都返回 87（连空路径 SDC_TOPOLOGY_EXTEND 都被拒）。

Console.WriteLine("DisplaySubmitPolicy");

const uint SaveToDb = 0x00000200;
uint[] flagSets =
{
    0x86A0, // supplied|apply|virtual|save_to_db|allow_changes（唯一带存库位的一档）
    0x84A0, // 同上去掉存库
    0x80A0, // 只 supplied|apply|virtual
    0x90A0, // + force_mode_enumeration
};

// 干净表：档位原样保留（顺序也不能动——第一档最啰嗦、通常一次就过）
uint[] cleanPlan = DisplaySubmitPolicy.PlanFlags(flagSets, 0, SaveToDb, out string cleanNote);
Check("干净表不改档位顺序", cleanPlan.Length == flagSets.Length && cleanPlan[0] == flagSets[0] && cleanNote.Length == 0,
    $"实际 {cleanPlan.Length} 档 / note='{cleanNote}'");

// 有坏条目：带存库位的档位必须全部剔除
uint[] dirtyPlan = DisplaySubmitPolicy.PlanFlags(flagSets, 2, SaveToDb, out string dirtyNote);
Check("坏条目剔除全部存库档", dirtyPlan.All(f => (f & SaveToDb) == 0), string.Join(",", dirtyPlan.Select(f => $"0x{f:X}")));
Check("坏条目仍保留提交机会", dirtyPlan.Length == flagSets.Length - 1 && dirtyPlan.Length > 0, $"实际 {dirtyPlan.Length} 档");
Check("坏条目写明原因", dirtyNote.Contains("存库"), dirtyNote);

// 极端：调用方给的档位全都带存库位时，也必须给出一档非存库的提交，不能空手
uint[] onlySave = { 0x86A0, 0x86A0 };
uint[] forcedPlan = DisplaySubmitPolicy.PlanFlags(onlySave, 1, SaveToDb, out _);
Check("全存库档位也能降级出非存库档", forcedPlan.Length == 1 && (forcedPlan[0] & SaveToDb) == 0, $"实际 0x{forcedPlan[0]:X}");

// 计数口径：只有"目标可用且模式信息不全"才算坏
var states = new[]
{
    new DisplaySubmitPolicy.PathModeState(TargetAvailable: true, SourceModeValid: true, TargetModeValid: true),   // 健康
    new DisplaySubmitPolicy.PathModeState(TargetAvailable: true, SourceModeValid: false, TargetModeValid: false), // 现场那种死 path
    new DisplaySubmitPolicy.PathModeState(TargetAvailable: true, SourceModeValid: true, TargetModeValid: false),  // 只有 target 缺
    new DisplaySubmitPolicy.PathModeState(TargetAvailable: false, SourceModeValid: false, TargetModeValid: false),// phantom，不算
};
Check("只数「目标可用但模式不全」", DisplaySubmitPolicy.CountModeLessAvailable(states) == 2,
    $"实际 {DisplaySubmitPolicy.CountModeLessAvailable(states)}");
Check("全健康表允许存库", DisplaySubmitPolicy.AllowSaveToDatabase(0));
Check("有坏条目禁止存库", !DisplaySubmitPolicy.AllowSaveToDatabase(1));

// 显示提交代理（CcdSessionBridge 走文件交换，格式错了会"代理报成功、主进程读成失败"）
Console.WriteLine("CcdProxyResponse");

string okBody = CcdProxyResponse.Parse(CcdProxyResponse.Format(true, "已激活 \\\\.\\DISPLAY37"), out bool okFlag);
Check("OK 帧解析成功", okFlag, okBody);
Check("OK 帧明细完整", okBody.Contains("DISPLAY37"), okBody);

string ngBody = CcdProxyResponse.Parse(CcdProxyResponse.Format(false, "rc=87 flags 0x8084"), out bool ngFlag);
Check("NG 帧解析为失败", !ngFlag, ngBody);

// 明细自带 '|' 时只能按第一个 '|' 切，否则 rc 那段会被吃掉
string piped = CcdProxyResponse.Parse("OK|四档：0x86A0|0x84A0|0x80A0", out bool pipedFlag);
Check("明细里的竖线不被当分隔符", pipedFlag && piped == "四档：0x86A0|0x84A0|0x80A0", piped);

Check("小写 ok 也认", CcdProxyResponse.Parse("ok|好", out bool lowerFlag) == "好" && lowerFlag);
Check("没有分隔符按整串当头", CcdProxyResponse.Parse("OK", out bool bareFlag) == string.Empty && bareFlag);
Check("空结果判失败", CcdProxyResponse.Parse("", out bool emptyFlag) == "代理返回空结果" && !emptyFlag);
Check("乱码头判失败", !CcdProxyResponse.Parse("PHP|WARNING", out _).Contains("OK"));

Console.WriteLine();
Console.WriteLine(failed == 0 ? "全部通过" : $"失败 {failed} 项");
return failed;
