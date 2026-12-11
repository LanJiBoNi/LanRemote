namespace LanRemote.Agent;

/// <summary>
/// 兼容外壳：老路径 LanRemote.Agent.exe 仍然可用（服务安装、已部署的 E:\Agent 部署都靠它）。
/// 真正的实现在 AgentEntry；单 exe 版 LanRemote.exe 调用的是同一份代码。
/// </summary>
internal static class Program
{
    private static int Main(string[] args) => AgentEntry.Run(args);
}
