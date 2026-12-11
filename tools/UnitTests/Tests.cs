namespace LanRemote.UnitTests;

/// <summary>测试用的小工具（保持无依赖，别让它长成第二个产品代码）。</summary>
internal sealed class Tests
{
    /// <summary>严格递增且无重复。档位表被写坏时，升降档一定会出怪事，所以先卡这一条。</summary>
    public bool IsStrictlyIncreasing(int[] values)
    {
        for (int i = 1; i < values.Length; i++)
        {
            if (values[i] <= values[i - 1]) return false;
        }

        return values.Length > 0;
    }
}