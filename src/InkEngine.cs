using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace ClassPicker
{
    /// <summary>
    /// One Euro 滤波器（Casiez 等，2012）：为"高噪声 + 低延迟"的手写/绘图交互而生的
    /// 自适应低通滤波。核心思想是"截止频率跟着速度走"：
    ///   · 慢速时（写字、描细节）截止频率低 → 强滤波，把红外屏/手抖的噪声压掉；
    ///   · 快速时（连笔、画长线）截止频率高 → 几乎不过滤，笔尖贴着手、不滞后。
    ///
    /// 希沃白板的笔迹是 Kalman 滤波（inkprediction_win_pinvoke.dll，内部 kalman_filter.cpp），
    /// Kalman 对"位置+速度"做状态估计，稳态形式等价于指数平滑；One Euro 是同一思想在
    /// 交互领域更直接、更省算力的实现。位置和速度一起被滤波，速度直接用于笔迹预测。
    /// </summary>
    internal sealed class InkSmoother
    {
        private double _x, _y;          // 滤波后的位置
        private double _vx, _vy;        // 滤波后的速度（px/s）
        private bool _init;
        private long _lastTick;

        /* 5.10.20 重新标定（写汉字 / 英文 / 数字场景）。实测在 300px/s、±2px 触屏噪声下：
             老参数 1.0 / 0.08  →  横向抖动 RMS 0.75px，滞后 1.3px
             新参数 1.6 / 0.032 →  横向抖动 RMS 0.61px，滞后 2.4px

           抖动降 19%，滞后多 1.1px（不到一个笔宽，且笔迹预测会补掉）。
           为什么不在 1000px/s 上更狠：那里的稳态滞后会顶到 6px，
           手感立刻变"拖泥带水"，教室大屏上比抖动更明显。

           另一个直接影响"好看"的是静止段：τ 从 159ms 降到 100ms，
           写小笔画（丶、提、i 的点、阿拉伯数字的尖角）时笔尖不再"发肉"。 */
        /// <summary>最小截止频率（Hz）。越小越平滑，但也越"肉"。</summary>
        public double MinCutoff = 1.6;

        /// <summary>速度系数。越大，快速移动时越贴手（滤波越弱）。</summary>
        public double Beta = 0.032;

        /// <summary>速度低通的截止频率（Hz）。</summary>
        public double DCutoff = 0.9;

        public bool Ready { get { return _init; } }

        /// <summary>滤波后的速度（px/s），用于预测外推。</summary>
        public double Speed { get { return Math.Sqrt(_vx * _vx + _vy * _vy); } }

        public PointF Velocity
        {
            get
            {
                double s = Speed;
                if (s < 1e-6) return PointF.Empty;
                return new PointF((float)(_vx / s), (float)(_vy / s));
            }
        }

        public void Reset() { _init = false; _lastTick = 0; }

        /// <summary>喂入一个原始采样点（tick 是触摸事件自带时间戳，毫秒），返回滤波后的位置。</summary>
        public PointF Filter(double x, double y, long tick)
        {
            double dt = _lastTick == 0 ? 0 : (tick - _lastTick) / 1000.0;
            if (dt <= 0) dt = 1.0 / 120.0;      // 缺时间戳时按 120Hz 估
            if (dt > 0.120) dt = 0.120;         // 手抬太久再落，dt 会爆掉，夹住
            _lastTick = tick;

            double freq = 1.0 / dt;
            if (!_init)
            {
                _x = x; _y = y; _vx = 0; _vy = 0; _init = true;
                return new PointF((float)x, (float)y);
            }

            double aD = Alpha(DCutoff, dt);
            double vx = (x - _x) * freq;
            double vy = (y - _y) * freq;
            _vx = _vx + aD * (vx - _vx);
            _vy = _vy + aD * (vy - _vy);

            double sp = Math.Sqrt(_vx * _vx + _vy * _vy);
            double cutoff = MinCutoff + Beta * sp;
            double a = Alpha(cutoff, dt);
            _x = _x + a * (x - _x);
            _y = _y + a * (y - _y);
            return new PointF((float)_x, (float)_y);
        }

        private static double Alpha(double cutoff, double dt)
        {
            double tau = 1.0 / (2 * Math.PI * cutoff);
            return 1.0 / (1.0 + tau / dt);
        }
    }

    /// <summary>
    /// 笔迹几何：把采样点变成"一段一段形状固定"的三次贝塞尔。
    ///
    /// 为什么不再用 Graphics.DrawCurve：
    ///   DrawCurve 是整条一起拟合的——新点一到，前面已经画出来的段形状也会跟着变，
    ///   所以每帧只能把整条重画一遍（笔画越长越慢，400 点一笔每帧就要重画 400 段），
    ///   而且视觉上线条会"蠕动"。手指/笔尖 100~133Hz 的采样速度下，这是卡顿的主因。
    ///
    /// 这里改成 Catmull-Rom 分段：第 i 段只由 P(i-1)、P(i)、P(i+1)、P(i+2) 决定。
    /// 一旦 P(i+2) 到达，这一段就永久定型，可以立刻落到笔迹层上、以后再也不重画。
    /// 单帧成本因此与笔画长度无关（只画新增的 1~2 段），这是"跟手"的根本。
    /// </summary>
    internal static class InkGeom
    {
        /// <summary>张力：1.0 = 标准 Catmull-Rom（最平滑，拐弯略过冲）；0.9 稍紧一点。</summary>
        public const float Tension = 0.9f;

        /// <summary>段数 = 点数 - 1（段 i 连接 P(i) → P(i+1)）。</summary>
        public static int Segments(int points) { return points > 1 ? points - 1 : 0; }

        /// <summary>已定型的段数：段 i 需要 P(i+2)，所以是 点数-2。</summary>
        public static int Solid(int points) { return points >= 3 ? points - 2 : 0; }

        private static PointF At(IList<PointF> p, int i)
        {
            if (i < 0) i = 0;
            int n = p.Count;
            if (i >= n) i = n - 1;
            return p[i];
        }

        /// <summary>第 i 段（P(i)→P(i+1)）的四个 Bezier 控制点。</summary>
        public static void Controls(IList<PointF> p, int i, out PointF p1, out PointF c1, out PointF c2, out PointF p2)
        {
            PointF p0 = At(p, i - 1), q1 = At(p, i), q2 = At(p, i + 1), p3 = At(p, i + 2);

            p1 = q1;
            p2 = q2;

            float segLen = Dist(q1, q2);
            if (segLen < 0.01f) { c1 = q1; c2 = q2; return; }

            /* 5.10.20 两处改动，都只依赖 P(i-1..i+2)——不给增量定型添麻烦：

               ① 折角保形：Catmull-Rom 每个顶点的切线取「前后邻点的平均方向」，
                  遇到直角（写「口」「日」「田」的横折、英文的 L/T）会把这个角
                  抹成一个半径好几像素的圆弧。转弯越急，把手缩得越短，
                  角就越"脆"；顺直的曲线（余弦、圆弧）几乎不受影响。

               ② 把手限幅：每个把手不超过本段长度的 1/3。手绘采样疏密不匀
                  （慢速细节点密、快速一笔点疏）时，原始公式会让把手长到
                  两倍段长，线在拐角处甩出去打个圈——这是手写最常见的"钩"。

               注意①用的是「两侧切线夹角」，不是相邻两点夹角：手绘的直角
               通常分摊在 2~3 个采样点上，只看相邻两点永远测不出直角。 */
            float k = Tension / 6f;
            float maxH = segLen * 0.34f;

            float k1 = k * CornerFactor(p0, q1, q2);
            float k2 = k * CornerFactor(q1, q2, p3);

            var c1v = ClampLen(new PointF((q2.X - p0.X) * k1, (q2.Y - p0.Y) * k1), maxH);
            var c2v = ClampLen(new PointF((q1.X - p3.X) * k2, (q1.Y - p3.Y) * k2), maxH);
            c1 = new PointF(q1.X + c1v.X, q1.Y + c1v.Y);
            c2 = new PointF(q2.X + c2v.X, q2.Y + c2v.Y);
        }

        private static float Dist(PointF a, PointF b)
        {
            float dx = a.X - b.X, dy = a.Y - b.Y;
            return (float)Math.Sqrt(dx * dx + dy * dy);
        }

        /// <summary>把手向量限幅：超过 max 就按比例缩回去（方向不变）。</summary>
        private static PointF ClampLen(PointF v, float max)
        {
            float len = (float)Math.Sqrt(v.X * v.X + v.Y * v.Y);
            if (len <= max || len < 1e-4f) return v;
            float s = max / len;
            return new PointF(v.X * s, v.Y * s);
        }

        /// <summary>
        /// 拐角系数，1 = 保持标准 Catmull-Rom，越小角越尖。
        /// 判据是「进向」与「出向」的夹角余弦：
        ///   cos ≥ 0.62（转角 &lt; 52°）→ 1.0，正常平滑；
        ///   cos = -1（原路折返）      → 0.12，几乎是硬折角。
        /// </summary>
        private static float CornerFactor(PointF prev, PointF cur, PointF next)
        {
            float ax = cur.X - prev.X, ay = cur.Y - prev.Y;
            float bx = next.X - cur.X, by = next.Y - cur.Y;
            float la = (float)Math.Sqrt(ax * ax + ay * ay);
            float lb = (float)Math.Sqrt(bx * bx + by * by);
            if (la < 0.5f || lb < 0.5f) return 1f;      // 点太近，角度不可信

            float cos = (ax * bx + ay * by) / (la * lb);
            if (cos >= 0.78f) return 1f;                // 46° 以内不动，小圆弧/连笔靠它保住

            /* 开方而不是线性：手绘的直角余弦大多落在 0.4~0.9（分摊在 2~3 个采样点上），
               线性映射在这个区间几乎不起作用，白改。 */
            float t = (0.78f - cos) / 1.78f;            // 0 → 1
            if (t > 1f) t = 1f;
            return 1f - 0.88f * (float)Math.Sqrt(t);
        }

        /// <summary>把 [from, to) 段拼成一条路径。</summary>
        public static GraphicsPath BuildPath(IList<PointF> p, int from, int to)
        {
            var path = new GraphicsPath();
            int n = p.Count;
            if (n < 2) return path;

            int segs = n - 1;
            if (to > segs) to = segs;
            if (from < 0) from = 0;
            if (from >= to) return path;

            path.StartFigure();
            for (int i = from; i < to; i++)
            {
                PointF a, c1, c2, b;
                Controls(p, i, out a, out c1, out c2, out b);
                path.AddBezier(a, c1, c2, b);
            }
            return path;
        }

        /// <summary>末点切线方向（单位向量）与最后一段的步长，用于预测外推。</summary>
        public static bool TailTangent(IList<PointF> p, out PointF dir, out float step)
        {
            dir = PointF.Empty;
            step = 0;
            int n = p.Count;
            if (n < 2) return false;

            PointF a = At(p, n - 3), b = At(p, n - 2), c = At(p, n - 1);
            float dx = c.X - a.X, dy = c.Y - a.Y;
            float len = (float)Math.Sqrt(dx * dx + dy * dy);
            if (len < 0.01f)
            {
                dx = c.X - b.X; dy = c.Y - b.Y;
                len = (float)Math.Sqrt(dx * dx + dy * dy);
            }
            if (len < 0.01f) return false;

            dir = new PointF(dx / len, dy / len);
            step = (float)Math.Sqrt((c.X - b.X) * (c.X - b.X) + (c.Y - b.Y) * (c.Y - b.Y));
            return true;
        }

        /// <summary>一段笔迹的包围盒。贝塞尔曲线落在控制点凸包内，取凸包盒即可（略保守正好留余量）。</summary>
        public static Rectangle Box(IList<PointF> p, int i, float width)
        {
            PointF a, c1, c2, b;
            Controls(p, i, out a, out c1, out c2, out b);

            float minX = Math.Min(Math.Min(a.X, b.X), Math.Min(c1.X, c2.X));
            float maxX = Math.Max(Math.Max(a.X, b.X), Math.Max(c1.X, c2.X));
            float minY = Math.Min(Math.Min(a.Y, b.Y), Math.Min(c1.Y, c2.Y));
            float maxY = Math.Max(Math.Max(a.Y, b.Y), Math.Max(c1.Y, c2.Y));

            int pad = (int)Math.Ceiling(width / 2 + 5);
            return Rectangle.FromLTRB((int)Math.Floor(minX) - pad, (int)Math.Floor(minY) - pad,
                                      (int)Math.Ceiling(maxX) + pad, (int)Math.Ceiling(maxY) + pad);
        }

        /// <summary>二次贝塞尔在 t 处的点（预测段用）。</summary>
        public static PointF Quad(PointF a, PointF c, PointF b, float t)
        {
            float u = 1 - t;
            return new PointF(u * u * a.X + 2 * u * t * c.X + t * t * b.X,
                              u * u * a.Y + 2 * u * t * c.Y + t * t * b.Y);
        }

        /// <summary>二次贝塞尔包围盒。</summary>
        public static Rectangle QuadBox(PointF a, PointF c, PointF b, float width)
        {
            float minX = Math.Min(a.X, Math.Min(c.X, b.X));
            float maxX = Math.Max(a.X, Math.Max(c.X, b.X));
            float minY = Math.Min(a.Y, Math.Min(c.Y, b.Y));
            float maxY = Math.Max(a.Y, Math.Max(c.Y, b.Y));
            int pad = (int)Math.Ceiling(width / 2 + 6);
            return Rectangle.FromLTRB((int)Math.Floor(minX) - pad, (int)Math.Floor(minY) - pad,
                                      (int)Math.Ceiling(maxX) + pad, (int)Math.Ceiling(maxY) + pad);
        }
    }

    /// <summary>
    /// 画笔缓存。书写时每帧都要建 1~2 支 Pen（主色 + 对比描边），
    /// 每支 Pen 都要做一次 GDI+ 对象分配，长期写板书会积累 GC 抖动。
    /// 颜色×笔宽只有十几种组合，直接缓存住。
    /// </summary>
    internal sealed class PenCache : IDisposable
    {
        private readonly Dictionary<long, Pen> _pens = new Dictionary<long, Pen>(32);

        public Pen Get(Color c, float w)
        {
            // 高位放颜色、低位放笔宽（1/64px），两段不重叠，避免不同组合撞同一个 key
            long key = ((long)c.ToArgb() << 16) | (long)Math.Round(w * 64);
            Pen p;
            if (_pens.TryGetValue(key, out p)) return p;
            p = new Pen(c, w)
            {
                LineJoin = LineJoin.Round,
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            _pens[key] = p;
            return p;
        }

        public void Dispose()
        {
            foreach (var p in _pens.Values) { try { p.Dispose(); } catch { } }
            _pens.Clear();
        }
    }

    /// <summary>
    /// 批注帧时钟：把"来一个点就画一次"改成"每 8ms 合成一帧"。
    ///
    /// 输入（WM_TOUCH / WM_POINTER）只负责把点追加进内存，绝不在消息里绘制；
    /// 真正的"定型 + 贴图 + 失效"由这个时钟统一驱动，一帧最多一次。
    /// 好处：消息处理永远是微秒级，触摸驱动不会被 UI 线程拖住，队列不积压。
    ///
    /// 用 winmm 的 timeSetEvent 而不是 WinForms Timer：
    ///   WinForms Timer 的最小粒度是 15.6ms，而且和窗口消息抢同一个队列，
    ///   书写一忙就会延迟到 30~50ms，正好落在人眼能察觉的区间。
    ///   8ms + timeBeginPeriod(1) 能稳定在 8~9ms，接近 120Hz 的采样节奏。
    /// </summary>
    internal sealed class FrameClock : IDisposable
    {
        /// <summary>自用的帧消息（WM_APP 段，不会和系统消息冲突）。</summary>
        internal const int WM_FRAME = 0x0400 + 0x512;

        private const int TIME_PERIODIC = 0x0001;
        private const int TIME_KILL_SYNCHRONOUS = 0x0100;

        private delegate void TimerProc(int id, int msg, IntPtr user, IntPtr p1, IntPtr p2);

        [DllImport("winmm.dll", SetLastError = true)]
        private static extern int timeSetEvent(int delay, int resolution, TimerProc proc, IntPtr user, int flags);

        [DllImport("winmm.dll", SetLastError = true)]
        private static extern int timeKillEvent(int id);

        [DllImport("winmm.dll")]
        private static extern int timeBeginPeriod(int period);

        [DllImport("winmm.dll")]
        private static extern int timeEndPeriod(int period);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr w, IntPtr l);

        private IntPtr _hwnd = IntPtr.Zero;
        private int _id;
        private TimerProc _proc;          // 必须保住委托，否则被 GC 回收后回调就是野指针
        private bool _period;

        public bool Running { get { return _id != 0; } }

        public void Start(IntPtr hwnd, int intervalMs)
        {
            Stop();
            _hwnd = hwnd;
            _proc = OnTick;
            try { timeBeginPeriod(1); _period = true; } catch { }
            _id = timeSetEvent(intervalMs, 1, _proc, IntPtr.Zero, TIME_PERIODIC | TIME_KILL_SYNCHRONOUS);
            if (_id == 0)
            {
                // 极少数环境不给高精度定时器：退回 WinForms 计时器也能用，只是帧率低一点
                if (_period) { try { timeEndPeriod(1); } catch { } _period = false; }
            }
        }

        private void OnTick(int id, int msg, IntPtr user, IntPtr p1, IntPtr p2)
        {
            IntPtr h = _hwnd;
            if (h != IntPtr.Zero) PostMessage(h, WM_FRAME, IntPtr.Zero, IntPtr.Zero);
        }

        public void Stop()
        {
            if (_id != 0)
            {
                try { timeKillEvent(_id); } catch { }
                _id = 0;
            }
            if (_period)
            {
                try { timeEndPeriod(1); } catch { }
                _period = false;
            }
            _hwnd = IntPtr.Zero;
        }

        public void Dispose() { Stop(); }
    }
}
