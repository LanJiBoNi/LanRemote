namespace LanRemote.Shared.Video;

/// <summary>
/// CCD 整表提交前的"能不能存库"判据（纯逻辑，供单测钉死）。
///
/// 背景（2026-12-21 现场定案）：<c>SetDisplayConfig</c> 用 supplied-config 提交**整张**
/// QDC_ALL_PATHS 表时，表里除了真正要改的那几条，还夹着一堆陈旧的 phantom path。
/// 我们的虚拟屏（MTT VDD / IddCx）被摘出桌面后，它的 path 会留在表里，
/// <c>TargetAvailable=1</c> 但 <c>Source.ModeInfoIdx</c> / <c>Target.ModeInfoIdx</c> 双双
/// 变成 <c>0xFFFFFFFF</c>。这种"目标可用却没有模式"的条目一旦跟着
/// <c>SDC_SAVE_TO_DATABASE</c> 写进显示数据库，整套 CCD 就进入"任何提交都 rc=87"的
/// 退化态：连<b>空路径</b>的 <c>SDC_TOPOLOGY_EXTEND</c> 都会被拒，
/// 而 GDI 的 EnumDisplaySettings 仍然报满 48 档模式（驱动模式表本身没坏）。
///
/// 所以判据只做一件事：整表里有这种条目时，<b>不许</b>带存库位提交。
/// 不带存库位提交只是"这次生效"，不会把坏条目固化进注册表。
/// </summary>
public static class DisplaySubmitPolicy
{
    /// <summary>一条 path 的双端模式索引是否都指向真实存在的 mode 条目。</summary>
    public readonly record struct PathModeState(bool TargetAvailable, bool SourceModeValid, bool TargetModeValid)
    {
        /// <summary>目标可用（系统认为这块屏能点亮）但没有完整模式信息——就是会毒化 CCD 的那种条目。</summary>
        public bool IsModeLessAvailable => TargetAvailable && (!SourceModeValid || !TargetModeValid);
    }

    /// <summary>整表里"目标可用但模式信息不全"的 path 条数。</summary>
    public static int CountModeLessAvailable(IEnumerable<PathModeState> paths)
    {
        int count = 0;
        foreach (var p in paths)
        {
            if (p.IsModeLessAvailable) count++;
        }

        return count;
    }

    /// <summary>有坏条目时一律不允许存库；干净表仍按原来的档位顺序走。</summary>
    public static bool AllowSaveToDatabase(int modeLessAvailable) => modeLessAvailable <= 0;

    /// <summary>
    /// 按上条判据把提交档位排好：干净表原样返回（顺序不动，第一档最啰嗦、通常一次就过）；
    /// 有坏条目时把带存库位的那几档剔掉，其余顺序不变。
    /// 返回值至少一档——绝不因为判据把提交机会清空。
    /// </summary>
    public static uint[] PlanFlags(uint[] flagSets, int modeLessAvailable, uint saveToDatabaseFlag, out string note)
    {
        note = string.Empty;
        if (AllowSaveToDatabase(modeLessAvailable)) return flagSets;

        var kept = new List<uint>(flagSets.Length);
        int dropped = 0;
        foreach (uint flags in flagSets)
        {
            if ((flags & saveToDatabaseFlag) != 0) { dropped++; continue; }
            kept.Add(flags);
        }

        // 调用方传进来的档位全带存库位时，退回"只提交不存库"这一档，绝不空手返回。
        if (kept.Count == 0) kept.Add((flagSets.Length > 0 ? flagSets[0] : 0) & ~saveToDatabaseFlag);

        note = $"整表有 {modeLessAvailable} 条「目标可用但模式索引无效」的 path："
               + $"已剔除 {dropped} 个带存库位的提交档（避免把无模式条目写进显示数据库），剩 {kept.Count} 档";
        return kept.ToArray();
    }
}
