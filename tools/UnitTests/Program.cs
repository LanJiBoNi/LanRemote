using LanRemote.Shared;
using LanRemote.Shared.Roles;
using LanRemote.Shared.Video;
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

// 契约 2（P1-E 改写）：允许放大。「跟随当前显示屏（W×H）」的语义是"按我这个尺寸建超级屏"，
// 被控端原生更小时必须给足像素，否则就是"先缩再放大"两次重采样，文字必然发虚。
var upscaleCase = RenderSizePolicy.Resolve(1280, 720, OutputSizeMode.ClientScreen, 100, 3840, 2160);
Check("跟随当前显示屏允许放大（1280→3840）", upscaleCase.EncW == 3840 && upscaleCase.EncH == 2160,
    $"{upscaleCase.EncW}x{upscaleCase.EncH}");

// 契约 2b：放大也不许突破编码上限（3840），5K/8K 档只能收到上限，靠被控端降级链兜底。
var upscaleCap = RenderSizePolicy.Resolve(2560, 1440, OutputSizeMode.ClientScreen, 100, 5120, 2880);
Check("放大档封顶 MaxEncodeWidth", upscaleCap.EncW == RenderSizePolicy.MaxEncodeWidth, upscaleCap.EncW.ToString());

// 契约 3：本机屏比被控端小时按屏走（3440 宽 → 2560 视觉上限内的等比结果）。
var fitScreen = RenderSizePolicy.Resolve(3840, 2160, OutputSizeMode.ClientScreen, 100, 2560, 1440);
Check("ClientScreen：3840 → 2560 等比", fitScreen.EncW == 2560 && Math.Abs(fitScreen.EncH - 1440) <= 2,
    $"{fitScreen.EncW}x{fitScreen.EncH}");

// 契约 4：宽高必须偶数（4:2:0 编码器的硬要求，奇数会直接起不来）。
var odd = RenderSizePolicy.Resolve(3441, 1441, OutputSizeMode.Native, 100, 0, 0);
Check("奇数输入被抹成偶数", odd.EncW % 2 == 0 && odd.EncH % 2 == 0 && odd.RenW % 2 == 0 && odd.RenH % 2 == 0,
    $"{odd.EncW}x{odd.EncH} / {odd.RenW}x{odd.RenH}");

// 契约 5：编码上限 3840 不被突破；百分比缩放生效。
var wide = RenderSizePolicy.Resolve(5120, 2880, OutputSizeMode.Native, 100, 0, 0);
Check("超宽屏编码宽封顶 3840", wide.EncW == 3840, wide.EncW.ToString());
var half = RenderSizePolicy.Resolve(1920, 1080, OutputSizeMode.Native, 50, 0, 0);
Check("50% 缩放得到 960x540", half.EncW == 960 && half.EncH == 540, $"{half.EncW}x{half.EncH}");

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

var legacyHello = new SpanWriter(48);
legacyHello.U16(ProtocolInfo.Version);
legacyHello.U8(0);
legacyHello.U8(1);
legacyHello.U8(60);
legacyHello.U8(1);
legacyHello.Bytes(new byte[ProtocolInfo.ResponseSize]);
var legacyHelloParsed = HelloMessage.Parse(legacyHello.ToArray());
Check("老格式 Hello（无版本号）解析为空", legacyHelloParsed.AppVersion.Length == 0, legacyHelloParsed.AppVersion);

// ───────────────── 统计计数器口径（StatsMessage） ─────────────────

Console.WriteLine("StatsMessage");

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

// ───────────────── 「改了分辨率没变化」的第一根因（RenderSizePolicy.ClientScreen） ─────────────────
// 现场（2026-12-12 22:28 MENGYAN）：被控端原生 2560×1600，控制端本机屏 3440×1440，
// 选「跟随当前显示屏（3440×1440）」后，旧实现用 contain-fit：min(3440/2560, 1440/1600)=0.9，
// 于是编码尺寸算成 2560×1600×0.9 = 2304×1440 —— 界面上写着「1440P」，状态栏写
// 「2560×1600 → 2304×1440」，三处数字互相打架，用户看到的就是"改了没变化、还变糊了"。
// 现在基线直接取本机屏像素，下面这几条锁死"跟随当前显示屏 = 按本机屏尺寸给像素"。
Console.WriteLine("RenderSizePolicy.ClientScreen（现场回归）");

var cs3440 = RenderSizePolicy.Resolve(2560, 1600, OutputSizeMode.ClientScreen, 100, 3440, 1440);
Check("跟随当前显示屏：原生 2560×1600 + 本机屏 3440×1440 → 编码 3440×1440（不再是 2304×1440）",
    cs3440.EncW == 3440 && cs3440.EncH == 1440, $"{cs3440.EncW}x{cs3440.EncH}");
Check("跟随当前显示屏：渲染面也按 3440×1440 等比进窗口盒，不失比例",
    Math.Abs((double)cs3440.RenW / cs3440.RenH - 3440.0 / 1440.0) / (3440.0 / 1440.0) < 0.005,
    $"{cs3440.RenW}x{cs3440.RenH}");

// 超级屏已经按 3440×1440 建好之后，原生就等于请求尺寸：编码必须 1:1 给足，不许二次重采样。
var cs3440Native = RenderSizePolicy.Resolve(3440, 1440, OutputSizeMode.ClientScreen, 100, 3440, 1440);
Check("跟随当前显示屏：原生已是 3440×1440 → 编码 1:1",
    cs3440Native.EncW == 3440 && cs3440Native.EncH == 1440, $"{cs3440Native.EncW}x{cs3440Native.EncH}");

// 本机屏是 16:10（2560×1600）、被控端原生 16:9：编码跟本机屏走，不许按原生的比例夹回去。
var cs1610 = RenderSizePolicy.Resolve(1920, 1080, OutputSizeMode.ClientScreen, 100, 2560, 1600);
Check("跟随当前显示屏：本机屏 2560×1600 → 编码 2560×1600",
    cs1610.EncW == 2560 && cs1610.EncH == 1600, $"{cs1610.EncW}x{cs1610.EncH}");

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

Console.WriteLine();
Console.WriteLine(failed == 0 ? "全部通过" : $"失败 {failed} 项");
return failed;