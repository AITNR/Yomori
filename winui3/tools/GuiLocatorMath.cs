// GUI 定位的纯数学部分：标注点（相对比例）→ 当前窗口内的屏幕坐标。
//
// 为什么单独成一个文件而不是写在 PowerShell 里：
//   · 主控的图片标注工具（下一阶段）要复用同一套换算；
//   · 冒烟要直接链这个 .cs 做行为断言（写错换算不会等到真机才发现）；
//   · GuiReplay.ps1 用 Add-Type -Path 加载它，两边共用一份实现，不会分叉。
//
// ⚠️ Add-Type 用的是 .NET Framework 自带的 C# 编译器（C# 5 语法）：
//    不要用 record / init / 目标类型 new / switch 表达式 / 字符串插值以外的新特性。
namespace Yomori.Tools
{
    public static class GuiLocatorMath
    {
        /// <summary>把比例限制在 [0,1]。标注点在窗口外（用户标错了）时也绝不点到窗口外面去。</summary>
        public static double Clamp01(double value)
        {
            if (double.IsNaN(value)) return 0.0;
            if (value < 0.0) return 0.0;
            if (value > 1.0) return 1.0;
            return value;
        }

        /// <summary>
        /// 把录制/标注时记下的窗口内比例坐标，换算成当前窗口里的屏幕坐标。
        ///
        /// <para>比例坐标本身就是相对值 —— 不需要再乘标注时那张图的 imageSize。
        /// 窗口移动、缩放、DPI 变化后，只要布局比例没变，仍会落在同一个控件上。</para>
        /// </summary>
        /// <returns>false = 输入非法（窗口尺寸为 0 或比例是 NaN/Infinity），调用方必须放弃点击。</returns>
        public static bool TryResolveAnnotated(
            double windowX, double windowY, double windowWidth, double windowHeight,
            double xRel, double yRel, out double x, out double y)
        {
            x = 0.0;
            y = 0.0;

            if (windowWidth <= 0.0 || windowHeight <= 0.0) return false;
            if (double.IsNaN(xRel) || double.IsInfinity(xRel)) return false;
            if (double.IsNaN(yRel) || double.IsInfinity(yRel)) return false;

            x = windowX + windowWidth * Clamp01(xRel);
            y = windowY + windowHeight * Clamp01(yRel);
            return true;
        }
    }
}
