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
        /// <summary>识别不透明红色的连通区域，只返回形状接近环且中心非红的候选，仍需人工预览。</summary>
        public static System.Collections.Generic.List<double[]> FindRedMarks(byte[] bgra, int width, int height)
        {
            var result = new System.Collections.Generic.List<double[]>();
            if (bgra == null || width <= 0 || height <= 0 || (long)width * height > 16000000L
                || (long)width * height * 4 != bgra.Length) return result;
            var pending = new System.Collections.Generic.Queue<int>();
            var visited = new bool[width * height];
            for (var i = 0; i < visited.Length; ++i)
            {
                if (visited[i] || !IsRed(bgra, i)) continue;
                var left = width; var right = 0; var top = height; var bottom = 0; var count = 0;
                pending.Enqueue(i);
                visited[i] = true;
                while (pending.Count > 0)
                {
                    var pixel = pending.Dequeue();
                    var x = pixel % width; var y = pixel / width;
                    left = System.Math.Min(left, x); right = System.Math.Max(right, x);
                    top = System.Math.Min(top, y); bottom = System.Math.Max(bottom, y);
                    count++;
                    for (var yy = System.Math.Max(0, y - 1); yy <= System.Math.Min(height - 1, y + 1); yy++)
                    for (var xx = System.Math.Max(0, x - 1); xx <= System.Math.Min(width - 1, x + 1); xx++)
                    {
                        var next = yy * width + xx;
                        if (visited[next] || !IsRed(bgra, next)) continue;
                        visited[next] = true;
                        pending.Enqueue(next);
                    }
                }
                var w = right - left + 1; var h = bottom - top + 1;
                var density = (double)count / (w * h);
                if (w < 9 || h < 9 || w > 3 * h || h > 3 * w || density < 0.08 || density > 0.65) continue;
                if (IsRed(bgra, ((top + bottom) / 2) * width + (left + right) / 2)) continue;
                result.Add(new[] { (left + right + 1.0) / (2 * width), (top + bottom + 1.0) / (2 * height) });
                if (result.Count >= 32) break;
            }
            return result;
        }

        private static bool IsRed(byte[] pixels, int index)
        {
            var i = index * 4;
            return pixels[i + 3] >= 192 && pixels[i + 2] >= 170
                && pixels[i + 2] - pixels[i + 1] >= 85 && pixels[i + 2] - pixels[i] >= 85;
        }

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
