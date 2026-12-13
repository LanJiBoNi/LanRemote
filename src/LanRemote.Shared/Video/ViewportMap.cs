namespace LanRemote.Shared.Video;

/// <summary>
/// 画面视口点击坐标换算（纯几何，无 UI 依赖、可单测）。
///
/// 抽出来的原因（P1-6）：以前控制端点击映射在 MainWindow 里把 DIP（ActualWidth/ActualHeight）
/// 和渲染面物理像素（_videoWidth/_videoHeight）直接相除，两套单位混式。这里把"物理像素 →
/// DIP 图幅 → contain 居中 → 归一化 → 流坐标"整条链下沉为纯函数，输入确定、输出确定，
/// 才能用用例锁住"等比不变形、黑边对称、越界可夹、DPI 换算正确"这几条不变量。
///
/// 口径：
/// 1. 图幅 DIP 宽高 = 渲染物理宽高 ÷ dpiX/dpiY（1.0 = 100%，2.0 = 200%）；
/// 2. 图幅在 stage DIP 矩形内等比 contain 居中，算出左右/上下黑边偏移（DIP）；
/// 3. 点的 DIP 坐标减去偏移，归一化到 [0,1]，再乘渲染物理宽高得到流坐标；
/// 4. 越界（落在黑边/画面外）：clamp=true 时坐标夹到 [0, render-1] 且 Inside=false；
///    clamp=false 时 Inside=false，坐标按公式原样给出、不夹。
///
/// 硬约束：不引用 WPF/Win32/Process/UI/Drawing 类型；纯托管；空/非正输入保守返回 Inside=false。
/// </summary>
public static class ViewportMap
{
    /// <summary>
    /// 视口布局结果（DIP 空间）：图幅 DIP 尺寸、contain 后的绘制尺寸、黑边偏移。
    /// </summary>
    /// <param name="DipW">图幅 DIP 宽（renderW ÷ dpiX）。</param>
    /// <param name="DipH">图幅 DIP 高（renderH ÷ dpiY）。</param>
    /// <param name="DrawW">contain 居中后画面在 stage 内的 DIP 宽。</param>
    /// <param name="DrawH">contain 居中后画面在 stage 内的 DIP 高。</param>
    /// <param name="OffsetX">左侧黑边 DIP 偏移。</param>
    /// <param name="OffsetY">上方黑边 DIP 偏移。</param>
    public readonly record struct Layout(
        double DipW, double DipH, double DrawW, double DrawH, double OffsetX, double OffsetY);

    /// <summary>
    /// 计算视口 contain 布局。输入非法（stage/渲染尺寸非正、DPI 非正）时返回 null，
    /// 调用方按"画面未就绪"保守处理。
    /// </summary>
    /// <param name="stageW">画面容器 DIP 宽；<paramref name="stageH"/> 容器 DIP 高。</param>
    /// <param name="renderW">渲染面物理宽（像素）；<paramref name="renderH"/> 物理高。</param>
    /// <param name="dpiX">X 方向系统缩放比（1.0=100%，2.0=200%）；<paramref name="dpiY"/> Y 方向。</param>
    public static Layout? ComputeLayout(
        double stageW, double stageH, int renderW, int renderH, double dpiX, double dpiY)
    {
        if (stageW <= 0 || stageH <= 0 || renderW <= 0 || renderH <= 0 || dpiX <= 0 || dpiY <= 0)
            return null;

        // 1. 物理像素 → DIP 图幅
        double dipW = renderW / dpiX;
        double dipH = renderH / dpiY;

        // 2. 等比 contain：取两轴缩放的较小值，绝不宽高各自夹（否则比例被拉扁）
        double k = Math.Min(stageW / dipW, stageH / dipH);
        double drawW = dipW * k;
        double drawH = dipH * k;

        // 居中：两侧/上下黑边各自对称，不允许单边留白
        double offsetX = (stageW - drawW) / 2.0;
        double offsetY = (stageH - drawH) / 2.0;

        return new Layout(dipW, dipH, drawW, drawH, offsetX, offsetY);
    }

    /// <summary>
    /// 把容器内的 DIP 点击坐标映射成流坐标（渲染像素空间）。
    /// </summary>
    /// <param name="stageW">画面容器 DIP 宽；<paramref name="stageH"/> 容器 DIP 高。</param>
    /// <param name="renderW">渲染面物理宽（像素）；<paramref name="renderH"/> 物理高。</param>
    /// <param name="dpiX">X 方向系统缩放比；<paramref name="dpiY"/> Y 方向。</param>
    /// <param name="pointX">点击 DIP X；<paramref name="pointY"/> 点击 DIP Y。</param>
    /// <param name="clamp">越界时是否把坐标夹到画面边缘（[0, render-1]）。</param>
    /// <returns>流坐标 <c>X/Y</c>（整数，渲染像素空间）；<c>Inside</c> 表示点是否落在画面内（不含黑边）。</returns>
    public static (int X, int Y, bool Inside) MapPoint(
        double stageW, double stageH, int renderW, int renderH,
        double dpiX, double dpiY, double pointX, double pointY, bool clamp)
    {
        var layout = ComputeLayout(stageW, stageH, renderW, renderH, dpiX, dpiY);
        if (layout is null) return (0, 0, false);

        var l = layout.Value;

        // 3. 减黑边偏移 → 画面内相对 DIP 坐标
        double relX = pointX - l.OffsetX;
        double relY = pointY - l.OffsetY;

        // 落在绘制矩形内才算 Inside（左/上含边界，右/下不含，与像素空间 [0, render-1] 口径一致）
        bool inside = relX >= 0 && relX < l.DrawW && relY >= 0 && relY < l.DrawH;

        double nx = l.DrawW > 0 ? relX / l.DrawW : 0;
        double ny = l.DrawH > 0 ? relY / l.DrawH : 0;

        // 归一化 [0,1] → 渲染物理像素流坐标
        double sx = nx * renderW;
        double sy = ny * renderH;

        if (!inside && clamp)
        {
            // 拖拽中越界：夹到画面边缘，别让远端光标停在画面外
            sx = Math.Clamp(sx, 0, renderW - 1);
            sy = Math.Clamp(sy, 0, renderH - 1);
        }

        int x = (int)Math.Round(sx);
        int y = (int)Math.Round(sy);

        if (!inside && clamp)
        {
            x = Math.Clamp(x, 0, renderW - 1);
            y = Math.Clamp(y, 0, renderH - 1);
        }

        return (x, y, inside);
    }
}
