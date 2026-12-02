// G2 模板小图匹配：纯托管的归一化互相关（NCC）+ 多尺度搜索。
//
// 与 GuiLocatorMath.cs 一样，这份代码同时被三处使用：
//   · GuiReplay.ps1 用 Add-Type -Path 加载（PS 5.1 = C# 5 编译器，别用新语法）；
//   · 冒烟工程直接链进来做行为断言（夹具图匹配位置）；
//   · 主控的图片标注工具以后可复用它预览命中位置。
//
// 不做 GDI 抓屏也不读文件 —— 这里只吃灰度字节数组，屏幕/模板从哪来由调用方决定。
namespace Yomori.Tools
{
    public static class GuiTemplateMatch
    {
        /// <summary>把 32bpp BGRA 位图字节转成灰度。采样步幅 1，调用方可以按需要再降采样。</summary>
        public static byte[] ToGray(byte[] bgra, int width, int height)
        {
            if (bgra == null || width <= 0 || height <= 0) return new byte[0];
            var pixels = (long)width * height;
            if (pixels > bgra.Length / 4) return new byte[0];

            var result = new byte[width * height];
            for (var i = 0; i < result.Length; i++)
            {
                var p = i * 4;
                // 与 Windows 常用亮度权重大致一致（0.299R + 0.587G + 0.114B）
                var value = (bgra[p] * 114 + bgra[p + 1] * 587 + bgra[p + 2] * 299) / 1000;
                result[i] = (byte)value;
            }

            return result;
        }

        /// <summary>整屏搜索（窗口位置未知时用）。</summary>
        public static bool TryMatch(
            byte[] screen, int screenW, int screenH,
            byte[] template, int templateW, int templateH,
            double scaleMin, double scaleMax, double scaleStep, int searchStep, double minScore,
            out int x, out int y, out double score)
        {
            return TryMatch(screen, screenW, screenH, template, templateW, templateH,
                0, 0, screenW, screenH,
                scaleMin, scaleMax, scaleStep, searchStep, minScore,
                out x, out y, out score);
        }

        /// <summary>
        /// 在指定矩形内多尺度搜索模板。返回最高 NCC 分数；低于 minScore 判未命中（调用方必须放弃点击）。
        ///
        /// <para>性能：模板内部按 2 像素步幅抽样（对图标/按钮足够），外层按 searchStep 扫描；
        /// 调用方把搜索范围限制在目标窗口附近，就不会在整屏几百万个位置上白跑。</para>
        /// </summary>
        public static bool TryMatch(
            byte[] screen, int screenW, int screenH,
            byte[] template, int templateW, int templateH,
            int searchX, int searchY, int searchW, int searchH,
            double scaleMin, double scaleMax, double scaleStep, int searchStep, double minScore,
            out int x, out int y, out double score)
        {
            int width, height;
            return TryMatchBounds(screen, screenW, screenH, template, templateW, templateH,
                searchX, searchY, searchW, searchH, scaleMin, scaleMax, scaleStep, searchStep, minScore,
                out x, out y, out width, out height, out score);
        }

        public static bool TryMatchBounds(
            byte[] screen, int screenW, int screenH,
            byte[] template, int templateW, int templateH,
            int searchX, int searchY, int searchW, int searchH,
            double scaleMin, double scaleMax, double scaleStep, int searchStep, double minScore,
            out int x, out int y, out int width, out int height, out double score)
        {
            x = -1;
            y = -1;
            width = 0;
            height = 0;
            score = 0.0;

            if (screen == null || template == null) return false;
            if (screenW <= 0 || screenH <= 0 || templateW <= 0 || templateH <= 0) return false;
            if (screen.Length < (long)screenW * screenH || template.Length < (long)templateW * templateH) return false;

            if (searchStep < 1) searchStep = 1;
            if (!(scaleMin >= 0.25 && scaleMax >= scaleMin && scaleMax <= 4.0)
                || !(scaleStep >= 0.01 && scaleStep <= 4.0)) return false;
            if (!(minScore > 0 && minScore <= 1)) return false;

            var left = searchX < 0 ? 0 : searchX;
            var top = searchY < 0 ? 0 : searchY;
            var right = (int)System.Math.Min(screenW, System.Math.Max(0L, (long)searchX + searchW));
            var bottom = (int)System.Math.Min(screenH, System.Math.Max(0L, (long)searchY + searchH));
            if (right <= left || bottom <= top) return false;

            var best = double.MinValue;
            var bestX = -1;
            var bestY = -1;
            var bestWidth = 0;
            var bestHeight = 0;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            // 同一按钮跨尺度/采样位置会产生多条候选；只拒绝空间上分开的近似命中。
            var candidates = new System.Collections.Generic.List<int[]>();
            var candidateScores = new System.Collections.Generic.List<double>();
            var ambiguityFloor = minScore - 0.025;

            for (var scale = scaleMin; scale <= scaleMax + 0.0001; scale += scaleStep)
            {
                if (templateW * scale > right - left + 1.0 || templateH * scale > bottom - top + 1.0) continue;
                var w = (int)(templateW * scale + 0.5);
                var h = (int)(templateH * scale + 0.5);
                if (w < 2 || h < 2 || w > right - left || h > bottom - top) continue;

                var scaled = ResizeNearest(template, templateW, templateH, w, h);

                // 小模板保持两像素抽样；大模板限制每边采样数，避免大图让搜索耗尽预算。
                var sampleStepX = System.Math.Max(2, (w + 15) / 16);
                var sampleStepY = System.Math.Max(2, (h + 15) / 16);
                double tSum = 0.0;
                double tSq = 0.0;
                var samples = 0;
                for (var ty = 0; ty < h; ty += sampleStepY)
                {
                    for (var tx = 0; tx < w; tx += sampleStepX)
                    {
                        var v = (double)scaled[ty * w + tx];
                        tSum += v;
                        tSq += v * v;
                        samples++;
                    }
                }

                if (samples < 4) continue;
                var tMean = tSum / samples;
                var tNorm = tSq - tMean * tSum; // Σ(b-b̄)²
                if (tNorm < 1.0) continue;      // 纯色块没有辨识度，别拿它去匹配

                var yEnd = bottom - h;
                var xEnd = right - w;
                for (var py = top; py <= yEnd; py += searchStep)
                {
                    if (timer.ElapsedMilliseconds > 5000) return false;
                    for (var px = left; px <= xEnd; px += searchStep)
                    {
                        double sumA = 0.0;
                        double sumB = tSum;
                        double sumAA = 0.0;
                        double sumAB = 0.0;
                        var count = 0;

                        for (var ty = 0; ty < h; ty += sampleStepY)
                        {
                            var rowScreen = (py + ty) * screenW + px;
                            var rowTemplate = ty * w;
                            for (var tx = 0; tx < w; tx += sampleStepX)
                            {
                                var a = (double)screen[rowScreen + tx];
                                var b = (double)scaled[rowTemplate + tx];
                                sumA += a;
                                sumAA += a * a;
                                sumAB += a * b;
                                count++;
                            }
                        }

                        if (count < 4) continue;
                        var aMean = sumA / count;
                        var aNorm = sumAA - aMean * sumA;
                        if (aNorm < 1.0) continue; // 屏幕那一块是纯色，不可能匹配

                        var numerator = sumAB - aMean * sumB - tMean * sumA + aMean * tMean * count;
                        var denominator = System.Math.Sqrt(aNorm * tNorm);
                        if (denominator < 0.0001) continue;

                        var ncc = numerator / denominator;
                        if (ncc >= ambiguityFloor)
                        {
                            // Too many plausible targets means the template is not distinctive.
                            if (candidates.Count >= 16384) return false;
                            candidates.Add(new[] { px, py, w, h });
                            candidateScores.Add(ncc);
                        }
                        if (ncc > best)
                        {
                            best = ncc;
                            bestX = px;
                            bestY = py;
                            bestWidth = w;
                            bestHeight = h;
                        }
                    }
                }
            }

            if (bestX >= 0) score = System.Math.Min(1.0, best);
            if (score < minScore || bestX < 0 || bestY < 0) return false;
            for (var i = 0; i < candidates.Count; i++)
            {
                if (candidateScores[i] < best - 0.025) continue;
                var other = candidates[i];
                var overlapW = System.Math.Max(0, System.Math.Min(bestX + bestWidth, other[0] + other[2]) - System.Math.Max(bestX, other[0]));
                var overlapH = System.Math.Max(0, System.Math.Min(bestY + bestHeight, other[1] + other[3]) - System.Math.Max(bestY, other[1]));
                var overlap = (long)overlapW * overlapH;
                var union = (long)bestWidth * bestHeight + (long)other[2] * other[3] - overlap;
                if ((double)overlap / union < 0.45) return false;
            }
            x = bestX;
            y = bestY;
            width = bestWidth;
            height = bestHeight;
            return true;
        }

        /// <summary>最近邻缩放，纯托管、不依赖 System.Drawing（PS 5.1 的 Add-Type 里也能跑）。</summary>
        private static byte[] ResizeNearest(byte[] src, int sw, int sh, int dw, int dh)
        {
            var result = new byte[dw * dh];
            for (var y = 0; y < dh; y++)
            {
                var sy = (int)((y + 0.5) * sh / dh);
                if (sy >= sh) sy = sh - 1;
                for (var x = 0; x < dw; x++)
                {
                    var sx = (int)((x + 0.5) * sw / dw);
                    if (sx >= sw) sx = sw - 1;
                    result[y * dw + x] = src[sy * sw + sx];
                }
            }

            return result;
        }
    }
}
