using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;

namespace ClassPicker
{
    /// <summary>
    /// 悬浮小球。用「分层窗口 + 逐像素 Alpha」自绘，所以圆边是抗锯齿的、
    /// 圆外的透明区域点不到（点击会穿透过去），这一点比用 Region 裁圆干净得多。
    ///
    /// 尺寸完全由 Metrics.Scale 推导（和主窗口同一套比例）。
    /// 位图会缓存：拖动时只把同一张位图推到新位置，不重绘，CPU 占用极低。
    /// </summary>
    internal class BallForm : Form
    {
        private float _pulse = 1f;        // 呼吸 / 按压缩放
        private float _painted = -1f;     // 当前位图对应的 _pulse
        private Bitmap _bmp;              // 缓存的球体位图（透明底）
        private bool _dirty = true;

        private bool _pressed;
        private bool _breath = true;
        private readonly Timer _anim;
        private DateTime _breathStart = DateTime.UtcNow;

        private bool _dragging;
        private bool _moved;
        private Point _startCursor;
        private Point _startWin;
        private bool _suppressClick;

        // 半隐（探头）形态：贴边时只露半个球，并画一条「把手」提示可以拉出来
        private bool _peek;
        private bool _peekLeft;
        private Timer _hoverTimer;        // 鼠标停在半隐球上超过一小会儿才滑出来，快速划过不弹

        /// <summary>自测用：把画好的球存成 png（正常运行时为空）。</summary>
        public static string DumpPath;

        /// <summary>自测/调试：当前是否处于半隐（探头）形态。</summary>
        public bool PeekMode { get { return _peek; } }

        public int BallSizePx { get; private set; }
        public int BoxSizePx { get; private set; }
        public int PadPx { get { return (BoxSizePx - BallSizePx) / 2; } }

        public BallForm()
        {
            BoxSizePx = Metrics.BallBoxPx;
            BallSizePx = Metrics.BallDotPx;

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            Size = new Size(BoxSizePx, BoxSizePx);
            BackColor = Color.Magenta;
            DoubleBuffered = true;
            Text = "课堂工具箱";
            AppIcon.Apply(this);

            _anim = new Timer { Interval = 40 };
            _anim.Tick += (a, b) => Animate();
        }

        /// <summary>界面比例变了：小球跟着等比缩放，视觉上与主窗口一致。</summary>
        public void ApplyScale()
        {
            int box = Math.Max(24, Metrics.BallBoxPx);
            int dot = Math.Max(16, Metrics.BallDotPx);
            if (box == BoxSizePx && dot == BallSizePx) return;

            BoxSizePx = box;
            BallSizePx = dot;
            DisposeBitmap();
            _painted = -1f;
            _dirty = true;

            Size = new Size(box, box);
            if (IsHandleCreated)
            {
                var wa = App.WorkAreaAt(new Point(Left + Width / 2, Top + Height / 2));
                Location = new Point(
                    Math.Max(wa.Left, Math.Min(Left, wa.Right - Width)),
                    Math.Max(wa.Top, Math.Min(Top, wa.Bottom - Height)));
                PaintBall();
            }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000; // WS_EX_LAYERED
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        /// <summary>圆球在屏幕上的实际矩形。</summary>
        public Rectangle CircleRect
        {
            get
            {
                int pad = PadPx;
                return new Rectangle(Left + pad, Top + pad, BallSizePx, BallSizePx);
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            PaintBall();
        }

        // ---------------- 绘制 ----------------

        private void Animate()
        {
            float target = 1f;
            if (_pressed) target = 0.93f;
            else if (_breath)
            {
                double t = (DateTime.UtcNow - _breathStart).TotalMilliseconds;
                // 半隐时一直轻轻呼吸（提示「这儿有东西」）；正常态晃几下就停，别打扰人
                double period = _peek ? 2400 : 6200;
                if (!_peek && t > period) { _breath = false; }
                else
                {
                    double amp = _peek ? 0.014 : 0.035;
                    double cycles = _peek ? 1 : 6;
                    target = 1f + (float)amp * (float)((1 - Math.Cos(t / period * Math.PI * cycles)) / 2);
                }
            }

            _pulse += (target - _pulse) * 0.25f;
            if (Math.Abs(_pulse - _painted) > 0.004f) PaintBall();
        }

        public void StopBreath() { _breath = false; }

        /// <summary>强制重绘一次（自测截图用）。</summary>
        public void ForceRepaint() { _dirty = true; PaintBall(); }

        /// <summary>
        /// 切换半隐（探头）形态。左/右侧决定「把手」和命中加宽的方向。
        /// 半隐期间保持轻微呼吸，让人一眼看出屏幕边上还有个球。
        /// </summary>
        public void SetPeek(bool on, bool leftSide)
        {
            if (_peek == on && _peekLeft == leftSide) return;
            _peek = on;
            _peekLeft = leftSide;
            if (on) { _breath = true; _breathStart = DateTime.UtcNow; if (!_anim.Enabled) _anim.Start(); }
            _dirty = true;
            PaintBall();
        }

        private void DisposeBitmap()
        {
            if (_bmp != null) { try { _bmp.Dispose(); } catch { } _bmp = null; }
        }

        public void PaintBall()
        {
            if (!IsHandleCreated) return;

            if (_bmp == null || _bmp.Width != BoxSizePx)
            {
                DisposeBitmap();
                _bmp = new Bitmap(BoxSizePx, BoxSizePx, PixelFormat.Format32bppArgb);
                _painted = -1f;
            }

            bool redraw = _dirty || Math.Abs(_pulse - _painted) > 0.004f;
            if (redraw) { DrawBall(_bmp, _pulse); _painted = _pulse; _dirty = false; }

            PushToScreen(_bmp);

            if (redraw && !string.IsNullOrEmpty(DumpPath)) Dump(DumpPath);
            if (redraw) DumpPath = null;
        }

        private void DrawBall(Bitmap bmp, float pulse)
        {
            int box = BoxSizePx;
            int d = BallSizePx;
            float cx = box / 2f;
            float cy = box / 2f;
            float r = d / 2f * pulse;

            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);

                // 柔和外投影：多层低透明度椭圆叠加，避免硬边
                for (int i = 9; i >= 1; i--)
                {
                    using (var sb = new SolidBrush(Color.FromArgb(5, 40, 46, 96)))
                    {
                        float rr = r + i;
                        g.FillEllipse(sb, cx - rr, cy - rr + 3, rr * 2, rr * 2);
                    }
                }

                // 半隐时球是「半个身子在屏幕外」，贴边那一圈给一点淡紫柔光当过渡
                if (_peek)
                {
                    for (int i = 10; i >= 1; i--)
                    {
                        using (var sb = new SolidBrush(Color.FromArgb(3, 96, 92, 240)))
                        {
                            float rr = r + i * 0.9f;
                            g.FillEllipse(sb, cx - rr, cy - rr, rr * 2, rr * 2);
                        }
                    }
                }

                // 球体
                var rect = new RectangleF(cx - r, cy - r, r * 2, r * 2);
                using (var br = new LinearGradientBrush(rect,
                    Color.FromArgb(0x7C, 0x83, 0xFF), Color.FromArgb(0x4F, 0x46, 0xE5), 62f))
                {
                    g.FillEllipse(br, rect);
                }

                // 顶部高光：整圆裁切 + 竖向白色渐变，呈现柔和的釉面感
                using (var clip = new GraphicsPath())
                {
                    clip.AddEllipse(rect);
                    g.SetClip(clip);
                    using (var hb = new LinearGradientBrush(
                        new PointF(cx, cy - r),
                        new PointF(cx, cy + r),
                        Color.FromArgb(76, 255, 255, 255),
                        Color.FromArgb(0, 255, 255, 255)))
                    {
                        hb.WrapMode = WrapMode.TileFlipXY;
                        g.FillEllipse(hb, rect);
                    }
                    g.ResetClip();
                }

                // 球心的「课」字：完整显示时整字可见；贴边半隐时球被屏幕切掉一半，
                // 字也跟着只露一半——这是允许的，但不能溢出到球外。
                DrawGlyph(g, rect, r);

            }
        }

        /// <summary>球心的字。改名后是「课」（课堂工具箱）。</summary>
        private const string Glyph = "课";

        /// <summary>
        /// 画球心的「课」字。三条硬约束：
        /// 1) 字形整体裁进圆内，任何字号、任何缩放下都不会溢出球边；
        /// 2) 球完整显示时字完整可见：字号按「圆内接正方形再去掉 12% 边距」反推，即使用户把系统字体调大也不受影响（自绘，不跟随系统字体）；
        /// 3) 贴边半隐时球被屏幕边缘切掉一块，字随球一起被切（需求允许只显示部分），但圆心与字号仍按整圆算，不会因为半隐而跑位。
        /// </summary>
        private void DrawGlyph(Graphics g, RectangleF circle, float r)
        {
            if (r < 6f) return;

            // 圆内接正方形半边长 = r/√2，再留 12% 余量，视觉上不顶边
            float maxSide = r * 0.7071f * 2f * 0.88f;

            Font font = null;
            try
            {
                // 从理论上限往下试，取第一个真的装得下的字号：不同字体的字形宽度差异很大，不能拍一个固定比例
                for (float fs = maxSide; fs >= 6f; fs -= 0.5f)
                {
                    var f = new Font("Microsoft YaHei UI", fs, FontStyle.Bold, GraphicsUnit.Pixel);
                    var sz = g.MeasureString(Glyph, f, int.MaxValue, StringFormat.GenericTypographic);
                    if (sz.Width <= maxSide && sz.Height <= maxSide) { font = f; break; }
                    f.Dispose();
                }
            }
            catch { }
            if (font == null)
                font = new Font("Microsoft YaHei UI", Math.Max(8f, maxSide * 0.8f), FontStyle.Bold, GraphicsUnit.Pixel);

            using (font)
            using (var clip = new GraphicsPath())
            using (var brush = new SolidBrush(Color.White))
            using (var sf = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap
            })
            {
                // 比圆小 1px 的裁剪路径：抗锯齿边缘不会漏到球外
                clip.AddEllipse(circle.X + 0.6f, circle.Y + 0.6f, circle.Width - 1.2f, circle.Height - 1.2f);
                var state = g.Save();
                try
                {
                    g.SetClip(clip, CombineMode.Intersect);
                    // 汉字的视觉重心略高于几何中心，整字上移 2% 直径看着更居中
                    var tr = new RectangleF(circle.X, circle.Y - r * 0.02f, circle.Width, circle.Height);
                    g.DrawString(Glyph, font, brush, tr, sf);
                }
                finally { g.Restore(state); }
            }
        }

        private void Dump(string path)
        {
            try
            {
                int box = BoxSizePx;
                using (var big = new Bitmap(box * 4, box * 4))
                {
                    using (var gg = Graphics.FromImage(big))
                    {
                        gg.Clear(Color.FromArgb(0xF3, 0xF4, 0xF8));
                        gg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        gg.DrawImage(_bmp, 0, 0, box * 4, box * 4);
                    }
                    big.Save(path, ImageFormat.Png);
                }
            }
            catch { }
        }

        private void PushToScreen(Bitmap bmp)
        {
            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            IntPtr memDc = Native.CreateCompatibleDC(screenDc);
            IntPtr hBmp = IntPtr.Zero;
            IntPtr old = IntPtr.Zero;
            try
            {
                hBmp = bmp.GetHbitmap(Color.FromArgb(0));
                old = Native.SelectObject(memDc, hBmp);

                var size = new Native.SIZE { cx = bmp.Width, cy = bmp.Height };
                var src = new Native.POINT { X = 0, Y = 0 };
                var dst = new Native.POINT { X = Left, Y = Top };
                var blend = new Native.BLENDFUNCTION
                {
                    BlendOp = Native.AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = Native.AC_SRC_ALPHA
                };

                Native.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, Native.ULW_ALPHA);
            }
            catch { /* 绘制失败不影响功能 */ }
            finally
            {
                if (old != IntPtr.Zero) Native.SelectObject(memDc, old);
                if (hBmp != IntPtr.Zero) Native.DeleteObject(hBmp);
                Native.DeleteDC(memDc);
                Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        /// <summary>移动位置：位图已缓存，这里只把它推到新坐标，不重绘。</summary>
        public void MoveTo(int x, int y)
        {
            Location = new Point(x, y);
            if (_bmp != null) PushToScreen(_bmp);
            else PaintBall();
        }

        // ---------------- 鼠标 ----------------

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            var app = App.Instance;
            if (app == null || app.BallBusy) return;

            StopBreath();

            if (app.BallHidden)
            {
                // 半隐状态：这一下只把球叫出来，不展开窗口，防误触
                StopHover();
                app.RevealBall();
                _suppressClick = true;
                return;
            }

            _suppressClick = false;
            _pressed = true;
            _dragging = true;
            _moved = false;
            _startCursor = Native.Cursor();
            _startWin = Location;
            Capture = true;
            _anim.Start();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_dragging) return;

            var c = Native.Cursor();
            int dx = c.X - _startCursor.X;
            int dy = c.Y - _startCursor.Y;
            if (!_moved)
            {
                if (Math.Abs(dx) + Math.Abs(dy) <= 3) return;   // 手抖不算拖动
                _moved = true;
                // 真开始拖了：取消隐藏计时，免得拖到一半球被收走
                var aa = App.Instance;
                if (aa != null) aa.CancelHide();
            }

            var app = App.Instance;
            int pad = PadPx;
            int dot = BallSizePx;

            // 以「圆球左上角」为基准算目标位置：拖动过程中不会被吸附改写，松开就能拖回去
            int cx = _startWin.X + pad + dx;
            int cy = _startWin.Y + pad + dy;
            var wa = App.WorkAreaAt(new Point(cx + dot / 2, cy + dot / 2));

            // 靠近左右两侧就吸过去（拖动中实时吸入）；离得远就老老实实跟着鼠标
            if (app != null && app.State != null && app.State.snap)
            {
                int snap = Metrics.SnapPx;
                if (cx - wa.Left <= snap) cx = wa.Left;
                else if (wa.Right - (cx + dot) <= snap) cx = wa.Right - dot;
            }

            cx = Math.Max(wa.Left, Math.Min(cx, wa.Right - dot));
            cy = Math.Max(wa.Top, Math.Min(cy, wa.Bottom - dot));

            MoveTo(cx - pad, cy - pad);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_suppressClick) { _suppressClick = false; App.Instance.ScheduleHide(4200); return; }

            _pressed = false;
            _dragging = false;
            Capture = false;
            _anim.Stop();
            _pulse = 1f;
            _dirty = true;
            PaintBall();

            var app = App.Instance;
            if (app == null) return;

            if (_moved) app.SettleBall(true);
            else app.Expand();
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            var app = App.Instance;
            if (app == null || !app.BallHidden) return;
            if (_hoverTimer == null)
            {
                _hoverTimer = new Timer { Interval = 320 };
                _hoverTimer.Tick += (s, a) =>
                {
                    _hoverTimer.Stop();
                    var aa = App.Instance;
                    if (aa != null && aa.BallHidden) aa.RevealBall();
                };
            }
            _hoverTimer.Start();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            StopHover();
            var app = App.Instance;
            if (app != null && !_dragging) app.ScheduleHide(900);
        }

        private void StopHover()
        {
            if (_hoverTimer != null) _hoverTimer.Stop();
        }
    }
}
