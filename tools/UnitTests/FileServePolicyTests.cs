using LanRemote.Agent.Net;

namespace LanRemote.UnitTests;

/// <summary>
/// 文件服务下载侧纯策略单测：路径解析（相对名落接收目录、绝对路径原样）与活动文件下载接受口径。
/// </summary>
public static class FileServePolicyTests
{
    public static int Run()
    {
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

        const string recv = @"E:\Agent\recv";

        // 路径解析：相对名拼接收目录（与上传对称）；绝对路径原样。
        Check("相对名落到接收目录",
            FileServe.ResolveDownloadPath("RawInputTarget-run.log", recv) == Path.Combine(recv, "RawInputTarget-run.log"),
            FileServe.ResolveDownloadPath("RawInputTarget-run.log", recv));
        Check("绝对路径原样使用",
            FileServe.ResolveDownloadPath(@"E:\Agent\recv\RawInputTarget-run.log", recv) == @"E:\Agent\recv\RawInputTarget-run.log");
        Check("相对名剥离 .. 穿越分量，不跳出接收目录",
            FileServe.ResolveDownloadPath(@"..\..\Windows\evil.exe", recv) == Path.Combine(recv, "evil.exe"),
            FileServe.ResolveDownloadPath(@"..\..\Windows\evil.exe", recv));
        Check("相对名剥离子目录分量",
            FileServe.ResolveDownloadPath(@"sub\evil.exe", recv) == Path.Combine(recv, "evil.exe"));
        Check("空名回落接收目录", FileServe.ResolveDownloadPath("", recv) == recv);

        // 下载接受口径：长度一致 / 读到数据即接受；空读仍拒绝。
        Check("长度一致 → 接受", FileServe.IsDownloadOk(100, 100));
        Check("活动漂移（读到数据、略短于提交长度）→ 接受", FileServe.IsDownloadOk(33_830_000, 33_900_000));
        Check("空文件（0==0）→ 接受", FileServe.IsDownloadOk(0, 0));
        Check("空读（读到 0、应有数据）→ 拒绝", !FileServe.IsDownloadOk(0, 100));

        // 覆盖白名单：仅诊断靶子固定名允许覆盖上传，其余文件维持重名序号。
        Check("诊断靶子固定名 → 允许覆盖", FileServe.IsDiagnosticTarget("RawInputTarget.exe"));
        Check("诊断靶子名大小写不敏感", FileServe.IsDiagnosticTarget("rawinputtarget.exe"));
        Check("序号变体靶子名 → 不覆盖", !FileServe.IsDiagnosticTarget("RawInputTarget (1).exe"));
        Check("更新包文件名 → 不覆盖", !FileServe.IsDiagnosticTarget("LanRemote.Agent.exe"));

        return failed;
    }
}
