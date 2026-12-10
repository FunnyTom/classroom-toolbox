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
        public const string Triangle = "triangle";
        public const string Poly = "poly";
        public const string Star = "star";
        public const string Diamond = "diamond";
        public const string Arrow = "arrow";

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

            /* 顺序有讲究：先认最"特定"的，再认一般的。
               圆 → 五角星 → 矩形 → 菱形 → 三角形 → 正多边形 → 直线 → 箭头。
               五角星放在矩形前面，是因为它的 RDP 结果也接近 4~6 个角点，先认它不会误判。 */
            if (closed && TryCircle(pts, diag, out fitted)) { kind = Circle; return true; }
            if (closed && TryStar(pts, diag, out fitted)) { kind = Star; return true; }
            if (closed && TryRect(pts, diag, out fitted)) { kind = Rect; return true; }
            if (closed && TryDiamond(pts, diag, out fitted)) { kind = Diamond; return true; }
            if (closed && TryTriangle(pts, diag, out fitted)) { kind = Triangle; return true; }
            /* 正多边形（5~8 边）暂不启用：手绘五边形/六边形和"圆"的边界太模糊，
               5 边形和 7 边形在 RDP 简化后点数不稳定，误判率高于收益。
               TryRegularPoly 保留在文件里，以后有更好的判据再打开。 */
            if (TryLine(pts, diag, out fitted)) { kind = Line; return true; }
            if (TryArrow(pts, diag, out fitted)) { kind = Arrow; return true; }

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

            /* 多边形也能拟合出一个"残差不大"的圆（正六边形尤甚），
               所以再加一条：圆的每一段弧都应该是弯的，多边形是直边。
               简化后取每段的最大偏离，偏离太小 → 这是多边形，交给后面的分支。 */
            /* 正多边形也能拟合出极小的残差（六边形残差甚至比手绘圆还小），
               光看残差必然误判。面积比也不行——Kasa 拟合出的半径接近边心距，
               多边形面积除以 πr² 都在 0.98 上下，分不开。

               可靠的办法是数"明确的拐角"：把轨迹按 2% 对角线精度简化，
               圆会简化成很多平缓的折点（内角 ~142°，|cos|≈0.79），
               多边形只留下 n 个尖角（五边形 108°、六边形 120°、八边形 135°）。
               出现 4 个以上 |cos| < 0.75 的拐角，就不是圆。 */
            var polyC = Corners(pts, diag, diag * 0.02f);
            if (polyC.Count >= 4)
            {
                int sharp = 0;
                for (int i = 0; i < polyC.Count; i++)
                    if (Math.Abs(CornerCos(polyC, i)) < 0.75f) sharp++;
                if (sharp >= 4) return false;
            }

            const int seg = 72;
            fitted = new List<PointF>(seg + 1);
            for (int i = 0; i <= seg; i++)
            {
                double ang = 2 * Math.PI * i / seg;
                fitted.Add(new PointF((float)(cx + r * Math.Cos(ang)), (float)(cy + r * Math.Sin(ang))));
            }
            return true;
        }

        // ---------------- 公用：RDP + 去重后的角点序列 ----------------

        /// <summary>把一笔简化成角点序列（去掉闭合末点、合并过近的相邻点）。</summary>
        private static List<PointF> Corners(List<PointF> pts, float diag, float eps)
        {
            /* 闭合折线简化：以「距起点最远的点」为铰点拆成两段分别 RDP。
               直接拿首末点当基准线不行——手绘闭合笔画的末点常常停在某条边中间，
               基准线只有几个像素，所有点的垂距都失效，简化结果会保留一堆废点。 */
            int far = 0;
            float best = -1;
            for (int i = 0; i < pts.Count; i++)
            {
                float d = Dist(pts[0], pts[i]);
                if (d > best) { best = d; far = i; }
            }

            List<PointF> simp;
            if (far >= 2 && far <= pts.Count - 3)
            {
                var seg1 = Rdp(pts.GetRange(0, far + 1), eps);
                var seg2 = Rdp(pts.GetRange(far, pts.Count - far), eps);
                simp = new List<PointF>(seg1.Count + seg2.Count);
                simp.AddRange(seg1);
                simp.RemoveAt(simp.Count - 1);      // 铰点重复了一次
                simp.AddRange(seg2);
            }
            else
            {
                simp = Rdp(pts, eps);
            }

            var poly = new List<PointF>(simp.Count);
            for (int i = 0; i < simp.Count; i++)
            {
                if (poly.Count > 0 && Dist(poly[poly.Count - 1], simp[i]) < diag * 0.06f) continue;
                poly.Add(simp[i]);
            }
            if (poly.Count > 1 && Dist(poly[0], poly[poly.Count - 1]) < diag * 0.06f) poly.RemoveAt(poly.Count - 1);
            return poly;
        }

        /// <summary>折线各段相对原始点的最大偏离（判断"这段是直线还是弧"）。</summary>
        private static float MaxSegDeviation(List<PointF> pts, List<PointF> poly)
        {
            /* 取"每个原始点 → 最近那条边"的距离最大值（单向 Hausdorff）。
               不能用"每个点到每一条边"——多边形对边的点离这条边很远，
               结果永远是"偏离很大"，多边形全被当成圆。 */
            float worst = 0;
            int m = poly.Count;
            for (int k = 0; k < pts.Count; k++)
            {
                float best = float.MaxValue;
                for (int i = 0; i < m; i++)
                {
                    float d = DistToSeg(pts[k], poly[i], poly[(i + 1) % m]);
                    if (d < best) best = d;
                }
                if (best > worst) worst = best;
            }
            return worst;
        }

        /// <summary>鞋带公式算闭合多边形面积（顶点顺序无关，取绝对值）。</summary>
        private static double PolyArea(List<PointF> pts)
        {
            if (pts == null || pts.Count < 3) return 0;
            double a = 0;
            for (int i = 0, j = pts.Count - 1; i < pts.Count; j = i++)
                a += (double)pts[j].X * pts[i].Y - (double)pts[i].X * pts[j].Y;
            return Math.Abs(a) / 2.0;
        }

        private static float DistToSeg(PointF p, PointF a, PointF b)
        {
            float dx = b.X - a.X, dy = b.Y - a.Y;
            float len2 = dx * dx + dy * dy;
            if (len2 < 1e-6f) return Dist(p, a);
            float t = ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2;
            if (t < 0) t = 0; else if (t > 1) t = 1;
            float px = a.X + dx * t, py = a.Y + dy * t;
            float ddx = p.X - px, ddy = p.Y - py;
            return (float)Math.Sqrt(ddx * ddx + ddy * ddy);
        }

        /// <summary>顶点 i 的内角余弦（越小越接近直角）。</summary>
        private static float CornerCos(List<PointF> poly, int i)
        {
            var a = poly[(i - 1 + poly.Count) % poly.Count];
            var b = poly[i];
            var c = poly[(i + 1) % poly.Count];
            float v1x = b.X - a.X, v1y = b.Y - a.Y;
            float v2x = c.X - b.X, v2y = c.Y - b.Y;
            float l1 = (float)Math.Sqrt(v1x * v1x + v1y * v1y);
            float l2 = (float)Math.Sqrt(v2x * v2x + v2y * v2y);
            if (l1 < 1e-3f || l2 < 1e-3f) return 1f;
            return (v1x * v2x + v1y * v2y) / (l1 * l2);
        }

        private static float[] EdgeLens(List<PointF> poly)
        {
            var lens = new float[poly.Count];
            for (int i = 0; i < poly.Count; i++) lens[i] = Dist(poly[i], poly[(i + 1) % poly.Count]);
            return lens;
        }

        // ---------------- 三角形 ----------------

        private static bool TryTriangle(List<PointF> pts, float diag, out List<PointF> fitted)
        {
            fitted = null;
            var poly = Corners(pts, diag, diag * 0.045f);
            if (poly.Count != 3) return false;

            // 三条边都要够长，内角不能太扁（贴成一条线的三角形没意义）
            var lens = EdgeLens(poly);
            float lmin = float.MaxValue, lmax = 0;
            for (int i = 0; i < 3; i++) { if (lens[i] < lmin) lmin = lens[i]; if (lens[i] > lmax) lmax = lens[i]; }
            if (lmin < diag * 0.18f) return false;
            if (lmax > lmin * 6f) return false;

            for (int i = 0; i < 3; i++)
            {
                float cos = CornerCos(poly, i);
                if (cos > 0.86f) return false;      // 某角 < 30°，太尖
            }

            fitted = new List<PointF>(4);
            fitted.AddRange(poly);
            fitted.Add(poly[0]);
            return true;
        }

        // ---------------- 菱形 ----------------

        private static bool TryDiamond(List<PointF> pts, float diag, out List<PointF> fitted)
        {
            fitted = null;
            var poly = Corners(pts, diag, diag * 0.045f);
            if (poly.Count != 4) return false;

            var lens = EdgeLens(poly);
            float lmin = float.MaxValue, lmax = 0;
            for (int i = 0; i < 4; i++) { if (lens[i] < lmin) lmin = lens[i]; if (lens[i] > lmax) lmax = lens[i]; }

            // 四边等长（±22%）：矩形也是四边两两相等，所以先排除"对边相等 + 直角"的情况
            if (lmin < diag * 0.15f) return false;
            if (lmax > lmin * 1.22f) return false;

            bool allRight = true;
            for (int i = 0; i < 4; i++) if (Math.Abs(CornerCos(poly, i)) > 0.15f) { allRight = false; break; }
            if (allRight) return false;             // 那是正方形，交给 TryRect

            // 相邻角必须一锐一钝（正方形四角同号，已被 TryRect 收走）
            float c0 = CornerCos(poly, 0), c1 = CornerCos(poly, 1);
            if (c0 * c1 >= 0) return false;

            fitted = new List<PointF>(5);
            fitted.AddRange(poly);
            fitted.Add(poly[0]);
            return true;
        }

        // ---------------- 正多边形（5~8 边） ----------------

        private static bool TryRegularPoly(List<PointF> pts, float diag, out List<PointF> fitted)
        {
            fitted = null;
            var poly = Corners(pts, diag, diag * 0.055f);
            if (poly.Count < 5 || poly.Count > 8) return false;

            var lens = EdgeLens(poly);
            float sum = 0, lmin = float.MaxValue, lmax = 0;
            for (int i = 0; i < lens.Length; i++)
            {
                sum += lens[i];
                if (lens[i] < lmin) lmin = lens[i];
                if (lens[i] > lmax) lmax = lens[i];
            }
            float avg = sum / lens.Length;
            if (avg < diag * 0.10f) return false;
            if (lmax > avg * 1.42f || lmin < avg * 0.62f) return false;   // 边长要够均匀

            fitted = new List<PointF>(poly.Count + 1);
            fitted.AddRange(poly);
            fitted.Add(poly[0]);
            return true;
        }

        // ---------------- 五角星 ----------------

        /// <summary>
        /// 五角星：5 个外尖 + 5 个内凹，且外尖半径明显大于内凹。
        /// 用「顶点到质心的距离」交替性判断，比数 RDP 点数稳。
        /// </summary>
        private static bool TryStar(List<PointF> pts, float diag, out List<PointF> fitted)
        {
            fitted = null;
            var poly = Corners(pts, diag, diag * 0.035f);
            if (poly.Count < 9 || poly.Count > 11) return false;

            float cx = 0, cy = 0;
            for (int i = 0; i < poly.Count; i++) { cx += poly[i].X; cy += poly[i].Y; }
            cx /= poly.Count; cy /= poly.Count;

            var rad = new float[poly.Count];
            for (int i = 0; i < poly.Count; i++)
                rad[i] = Dist(poly[i], new PointF(cx, cy));

            // 找"远点"（外尖）：比相邻两个近点都大
            int far = 0;
            for (int i = 0; i < rad.Length; i++)
            {
                float prev = rad[(i - 1 + rad.Length) % rad.Length];
                float next = rad[(i + 1) % rad.Length];
                if (rad[i] > prev && rad[i] > next) far++;
            }
            if (far < 4 || far > 6) return false;   // 手绘五角星通常数出 5 个尖（允许 4~6）

            float rmax = 0, rmin = float.MaxValue;
            for (int i = 0; i < rad.Length; i++) { if (rad[i] > rmax) rmax = rad[i]; if (rad[i] < rmin) rmin = rad[i]; }
            if (rmin < 1f) return false;
            if (rmax / rmin < 1.45f) return false;  // 尖得不够，像普通多边形

            /* 重建标准五角星：以外尖里最远的那个定角度，用 rmax/rmin 生成 10 个交替顶点。
               直接用 RDP 的歪点画出来像个"被压过"的星。 */
            int top = 0;
            for (int i = 1; i < rad.Length; i++) if (rad[i] > rad[top]) top = i;
            float ang0 = (float)Math.Atan2(poly[top].Y - cy, poly[top].X - cx);
            float rOut = rmax;
            float rIn = Math.Max(rmin, rmax * 0.42f);

            var star = new List<PointF>(11);
            for (int i = 0; i <= 10; i++)
            {
                float rr = (i % 2 == 0) ? rOut : rIn;
                float aa = ang0 + (float)(i * Math.PI / 5.0);
                star.Add(new PointF(cx + (float)(rr * Math.Cos(aa)), cy + (float)(rr * Math.Sin(aa))));
            }

            fitted = star;
            return true;
        }

        // ---------------- 箭头 ----------------

        /// <summary>
        /// 箭头：一条开放折线，末端几笔往回折成"V"。
        /// 判据：最后 20% 的点与主干方向夹角大，且箭头两翼长度相近。
        /// </summary>
        private static bool TryArrow(List<PointF> pts, float diag, out List<PointF> fitted)
        {
            fitted = null;
            if (pts.Count < 24) return false;

            // 主干：起点 → 折返点（约 78% 处）
            int pivot = (int)(pts.Count * 0.78);
            if (pivot < 4 || pivot > pts.Count - 4) return false;

            var p0 = pts[0];
            var pv = pts[pivot];
            var pe = pts[pts.Count - 1];

            float shaft = Dist(p0, pv);
            if (shaft < diag * 0.45f) return false;      // 主干要够长

            // 箭尾两翼：折返点到末端
            float tail = Dist(pv, pe);
            if (tail < shaft * 0.08f || tail > shaft * 0.55f) return false;

            // 主干方向 vs 箭尾方向：夹角 25°~80° 才像"折回去"
            float sx = pv.X - p0.X, sy = pv.Y - p0.Y;
            float tx = pe.X - pv.X, ty = pe.Y - pv.Y;
            float ls = (float)Math.Sqrt(sx * sx + sy * sy);
            float lt = (float)Math.Sqrt(tx * tx + ty * ty);
            if (ls < 1e-3f || lt < 1e-3f) return false;
            float cos = (sx * tx + sy * ty) / (ls * lt);
            if (cos < -0.92f || cos > 0.75f) return false;   // 夹角 41°~157° 都算"折回去"

            /* 箭头必须"张开"：末端离线越远越好认。
               以前用末端 10% 点的包络宽度，手绘尾巴短的时候会误杀，改成
               「末端到主干直线的垂距」。 */
            if (DistToSeg(pe, p0, pv) < shaft * 0.07f) return false;

            /* 规整只拉直主干，箭头那几笔原样接上。
               不能替换成 3 个点——那样画出来是"两条折线"，不是箭头。 */
            var list = new List<PointF>(pivot + 8);
            const int seg2 = 40;
            for (int i = 0; i <= seg2; i++)
            {
                float t = (float)i / seg2;
                list.Add(new PointF(p0.X + (pv.X - p0.X) * t, p0.Y + (pv.Y - p0.Y) * t));
            }
            for (int i = pivot + 1; i < pts.Count; i++) list.Add(pts[i]);

            fitted = list;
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

            /* 四边都差不多长、角又不是直角 → 这是菱形，别当矩形收走。
               正方形的四边也等长，但它的 worstCos 接近 0，不受影响。 */
            if (lmax < lmin * 1.12f && worstCos > 0.12f) return false;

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
