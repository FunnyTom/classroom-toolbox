using System;
using System.Collections.Generic;
using System.Drawing;

namespace ClassPicker
{
    /// <summary>
    /// 智能图形识别（5.10.8）：抬笔时判断这一笔是「直线 / 圆 / 矩形」，
    /// 是就换成规整图形。数学画坐标轴、物理画受力箭头、化学画装置轮廓都靠这个。
    ///
    /// 全部用闭式解，不迭代、不训练：
    ///   · 直线：主成分方向 + 最大垂距比；
    ///   · 圆：Kasa 最小二乘圆拟合 + 半径相对残差；
    ///   · 矩形：RDP 简化到 4~5 个角点 + 夹角/对边比例检查。
    /// 认不出来就原样保留手绘，绝不"硬掰"。
    /// </summary>
    internal static class ShapeFit
    {
        public const string Line = "line";
        public const string Circle = "circle";
        public const string Rect = "rect";

        /// <summary>识别并生成规整后的点。失败返回 false。</summary>
        public static bool TryFit(List<PointF> pts, out List<PointF> fitted, out string kind)
        {
            fitted = null;
            kind = null;
            if (pts == null || pts.Count < 8) return false;

            // 先看包围盒：太小的一笔（点、短横）不值得识别
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            for (int i = 0; i < pts.Count; i++)
            {
                var p = pts[i];
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
            }
            float w = maxX - minX, h = maxY - minY;
            float diag = (float)Math.Sqrt(w * w + h * h);
            if (diag < 40f) return false;

            // 圆和矩形都要闭合；直线不需要
            bool closed = Closed(pts, diag);

            if (closed && TryCircle(pts, diag, out fitted)) { kind = Circle; return true; }
            if (closed && TryRect(pts, diag, out fitted)) { kind = Rect; return true; }
            if (TryLine(pts, diag, out fitted)) { kind = Line; return true; }

            fitted = null;
            return false;
        }

        /// <summary>首尾是否接上：末点到起点的距离小于对角线的 35%，或小于平均步长的 3 倍。</summary>
        private static bool Closed(List<PointF> pts, float diag)
        {
            var a = pts[0];
            var b = pts[pts.Count - 1];
            float d = Dist(a, b);
            if (d < diag * 0.35f) return true;

            float steps = 0;
            for (int i = 1; i < pts.Count; i++) steps += Dist(pts[i - 1], pts[i]);
            float avg = steps / Math.Max(1, pts.Count - 1);
            return d < avg * 3f;
        }

        // ---------------- 直线 ----------------

        private static bool TryLine(List<PointF> pts, float diag, out List<PointF> fitted)
        {
            fitted = null;
            if (pts.Count < 8) return false;

            // 主成分：协方差矩阵最大特征向量的方向
            float mx = 0, my = 0;
            for (int i = 0; i < pts.Count; i++) { mx += pts[i].X; my += pts[i].Y; }
            mx /= pts.Count; my /= pts.Count;

            float sxx = 0, sxy = 0, syy = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                float dx = pts[i].X - mx, dy = pts[i].Y - my;
                sxx += dx * dx; sxy += dx * dy; syy += dy * dy;
            }
            sxx /= pts.Count; sxy /= pts.Count; syy /= pts.Count;

            float theta = 0.5f * (float)Math.Atan2(2 * sxy, sxx - syy);
            float dx0 = (float)Math.Cos(theta), dy0 = (float)Math.Sin(theta);

            // 投影到主方向，取最远的两端
            float tmin = float.MaxValue, tmax = float.MinValue;
            for (int i = 0; i < pts.Count; i++)
            {
                float t = (pts[i].X - mx) * dx0 + (pts[i].Y - my) * dy0;
                if (t < tmin) tmin = t;
                if (t > tmax) tmax = t;
            }
            float len = tmax - tmin;
            if (len < 40f) return false;

            var p0 = new PointF(mx + dx0 * tmin, my + dy0 * tmin);
            var p1 = new PointF(mx + dx0 * tmax, my + dy0 * tmax);

            // 最大垂距 / 长度：手画的直线通常 < 3%
            float maxDev = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                float dev = DistToLine(pts[i], p0, p1);
                if (dev > maxDev) maxDev = dev;
            }
            if (maxDev > len * 0.030f) return false;

            fitted = new List<PointF>(2) { p0, p1 };
            return true;
        }

        // ---------------- 圆（Kasa 最小二乘） ----------------

        private static bool TryCircle(List<PointF> pts, float diag, out List<PointF> fitted)
        {
            fitted = null;
            if (pts.Count < 16) return false;

            int n = pts.Count;
            double sx = 0, sy = 0, sxx = 0, syy = 0, sxy = 0, sxz = 0, syz = 0, sz = 0;
            for (int i = 0; i < n; i++)
            {
                double x = pts[i].X, y = pts[i].Y;
                double z = x * x + y * y;
                sx += x; sy += y; sxx += x * x; syy += y * y; sxy += x * y;
                sxz += x * z; syz += y * z; sz += z;
            }

            double a11 = sxx - sx * sx / n;
            double a12 = sxy - sx * sy / n;
            double a22 = syy - sy * sy / n;
            double b1 = 0.5 * (sxz - sx * sz / n);
            double b2 = 0.5 * (syz - sy * sz / n);

            double det = a11 * a22 - a12 * a12;
            if (Math.Abs(det) < 1e-6) return false;

            double cx = (b1 * a22 - b2 * a12) / det;
            double cy = (a11 * b2 - a12 * b1) / det;
            double r = Math.Sqrt(Math.Max(0, (sz - 2 * cx * sx - 2 * cy * sy) / n + cx * cx + cy * cy));
            if (r < 15 || r > diag * 3) return false;

            // 相对残差：整体贴合程度
            double res = 0;
            for (int i = 0; i < n; i++)
            {
                double dx = pts[i].X - cx, dy = pts[i].Y - cy;
                res += Math.Abs(Math.Sqrt(dx * dx + dy * dy) - r);
            }
            res /= n;
            if (res > r * 0.09) return false;

            // 首尾闭合度：开口太大的不是圆
            if (Dist(pts[0], pts[n - 1]) > r * 0.75f) return false;

            const int seg = 72;
            fitted = new List<PointF>(seg + 1);
            for (int i = 0; i <= seg; i++)
            {
                double ang = 2 * Math.PI * i / seg;
                fitted.Add(new PointF((float)(cx + r * Math.Cos(ang)), (float)(cy + r * Math.Sin(ang))));
            }
            return true;
        }

        // ---------------- 矩形 ----------------

        private static bool TryRect(List<PointF> pts, float diag, out List<PointF> fitted)
        {
            fitted = null;
            if (pts.Count < 20) return false;

            // 先用 RDP 抽角点，阈值取对角线的 4%
            /* 闭合折线要先把"末点"去掉：它的起点和末点几乎重合，
               RDP 的基准线会退化成一条几像素的短线，所有中间点的垂距都失效。 */
            var src = new List<PointF>(pts);
            if (src.Count >= 3 && Dist(src[0], src[src.Count - 1]) < diag * 0.20f)
                src.RemoveAt(src.Count - 1);

            var simp = Rdp(src, diag * 0.04f);

            /* RDP 一定保留首尾两个端点，而闭合笔画的"末点"往往落在某条边的中间。
               首尾很近时它就是多余的那一个，去掉才是真正的角点序列。 */
            if (simp.Count >= 2 && Dist(simp[0], simp[simp.Count - 1]) < diag * 0.25f)
                simp.RemoveAt(simp.Count - 1);

            /* 手绘在角上常留下两三个挨得很近的采样点，RDP 会把它们都保留。
               先合并过近的相邻点，再要求正好 4 个角。 */
            var poly = new List<PointF>(simp.Count);
            for (int i = 0; i < simp.Count; i++)
            {
                if (poly.Count > 0 && Dist(poly[poly.Count - 1], simp[i]) < diag * 0.06f) continue;
                poly.Add(simp[i]);
            }
            if (poly.Count > 1 && Dist(poly[0], poly[poly.Count - 1]) < diag * 0.06f)
                poly.RemoveAt(poly.Count - 1);

            if (poly.Count != 4) return false;

            // 4 个角：内角的余弦越接近 0 越像直角（取最"不直"的那一个来判断）
            float worstCos = 0f;
            for (int i = 0; i < poly.Count; i++)
            {
                var a = poly[(i - 1 + poly.Count) % poly.Count];
                var b = poly[i];
                var c = poly[(i + 1) % poly.Count];
                float v1x = b.X - a.X, v1y = b.Y - a.Y;
                float v2x = c.X - b.X, v2y = c.Y - b.Y;
                float l1 = (float)Math.Sqrt(v1x * v1x + v1y * v1y);
                float l2 = (float)Math.Sqrt(v2x * v2x + v2y * v2y);
                if (l1 < 1 || l2 < 1) return false;
                float cos = (float)Math.Abs((v1x * v2x + v1y * v2y) / (l1 * l2));
                if (cos > worstCos) worstCos = cos;
            }
            if (worstCos > 0.35f) return false;

            // 边长不能太悬殊（细长条更像是一条线）
            float lmin = float.MaxValue, lmax = 0;
            for (int i = 0; i < poly.Count; i++)
            {
                float L = Dist(poly[i], poly[(i + 1) % poly.Count]);
                if (L < lmin) lmin = L;
                if (L > lmax) lmax = L;
            }
            if (lmin < diag * 0.12f || lmax > lmin * 8f) return false;

            // 规整成矩形：四个角 + 回到起点
            fitted = new List<PointF>(5);
            fitted.AddRange(poly);
            fitted.Add(poly[0]);
            return true;
        }

        // ---------------- 工具 ----------------

        private static float Dist(PointF a, PointF b)
        {
            float dx = a.X - b.X, dy = a.Y - b.Y;
            return (float)Math.Sqrt(dx * dx + dy * dy);
        }

        private static float DistToLine(PointF p, PointF a, PointF b)
        {
            float dx = b.X - a.X, dy = b.Y - a.Y;
            float len = (float)Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-6f) return Dist(p, a);
            return Math.Abs((p.X - a.X) * dy - (p.Y - a.Y) * dx) / len;
        }

        /// <summary>Ramer–Douglas–Peucker 折线简化。</summary>
        private static List<PointF> Rdp(List<PointF> pts, float eps)
        {
            if (pts.Count < 3) return new List<PointF>(pts);

            int idx = -1;
            float maxD = 0;
            for (int i = 1; i < pts.Count - 1; i++)
            {
                float d = DistToLine(pts[i], pts[0], pts[pts.Count - 1]);
                if (d > maxD) { maxD = d; idx = i; }
            }

            if (maxD <= eps)
                return new List<PointF> { pts[0], pts[pts.Count - 1] };

            var left = Rdp(pts.GetRange(0, idx + 1), eps);
            var right = Rdp(pts.GetRange(idx, pts.Count - idx), eps);
            left.RemoveAt(left.Count - 1);
            left.AddRange(right);
            return left;
        }
    }
}
