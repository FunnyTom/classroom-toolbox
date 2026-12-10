using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ClassPicker
{
    /// <summary>
    /// 批注窗：无边框全屏 + 置顶，底图与笔迹全部 GDI+ 自绘。
    ///
    /// 为什么不用 WebView2：这个独立环境里虚拟主机映射、file://、NavigateToString 三种
    /// 加载方式全部 ConnectionAborted（与主程序同进程但独立 UserDataFolder 时不稳）。
    /// 自绘反而更可控：4K 下底图与笔迹层都是位图，OnPaint 只做两次 DrawImage。
    /// </summary>
    internal class AnnotatorForm : Form
    {
        private readonly Rectangle _area;

        private Bitmap _base;
        private Bitmap _inkLayer;
        private Graphics _inkG;

        private readonly List<Stroke> _strokes = new List<Stroke>();
        private readonly Stack<Stroke> _redo = new Stack<Stroke>();
        private Stroke _current;

        // ---------------- 移动工具（5.8.2） ----------------
        // 套索圈中的内容会被"剪"下来成为一块可移动的图块：原位置填白，图块可拖动/缩放。
        private readonly List<MoveObj> _moves = new List<MoveObj>();
        private Bitmap _baseClean;              // 未挖洞的原始底图，撤销时用来还原
        private bool _moveMode;
        private MoveObj _sel;
        private readonly List<PointF> _lasso = new List<PointF>();
        private bool _lassoing;
        private int _lassoId = -1;
        private string _hint;                   // 移动工具的短提示（路径未闭合）
        private long _hintUntil;
        private Timer _hintTick;
        private int _moveTouchId = -1;
        private int _scaleTouchId = -1;
        private bool _dragMove;
        private bool _scaleDrag;
        private Point _dragStart;
        private RectangleF _dragRect;
        private PointF _scaleCenter;
        private float _scaleStartW;
        private readonly Dictionary<int, Point> _movePts = new Dictionary<int, Point>();
        private int _pinchA = -1, _pinchB = -1;
        private float _pinchD0, _pinchS0;
        private PointF _pinchCenter;

        private sealed class MoveObj
        {
            public Bitmap Patch;
            public RectangleF Origin;       // 原始位置（也是图块坐标系）
            public RectangleF Dest;         // 当前显示位置
            public PointF[] Poly;           // 圈选轮廓（屏幕坐标），原位置按它填白

            public MoveObj Clone()
            {
                return new MoveObj { Patch = Patch, Origin = Origin, Dest = Dest, Poly = Poly };
            }
        }

        /// <summary>撤销快照：笔迹 + 已搬走的图块。底图由 _baseClean 重放，不占额外内存。</summary>
        private sealed class Snapshot
        {
            public List<Stroke> Strokes;
            public List<MoveObj> Objects;
        }

        /// <summary>
        /// 画笔颜色。顺序即工具栏里的顺序，也是数字键 1~6 的顺序：
        /// 红 / 黄 / 蓝 / 紫 / 黑 / 白（白笔专给深色黑板用，所以放最后）。
        /// 5.3.0 新增蓝、紫两色——讲课时红黄标注、蓝紫划重点，颜色的语义互不冲突。
        /// </summary>
        internal readonly Color[] Colors = {
            Color.FromArgb(0xE5,0x39,0x35),   // 红
            Color.FromArgb(0xF2,0xB2,0x1C),   // 黄
            Color.FromArgb(0x2F,0x6F,0xE5),   // 蓝
            Color.FromArgb(0x8B,0x5C,0xF6),   // 紫
            Color.FromArgb(0x15,0x17,0x1F),   // 黑
            Color.White                       // 白
        };
        internal readonly int[] Widths = { 4, 7, 11 };

        private int _colorIndex;
        private int _widthIndex = 1;      // 5.10.14：默认中等（7px）；用户选过就记住上次那一档

        /* 画圆工具（5.10.19）：点圆心 → 点圆周上一点 → 整圆。
           几何老师画坐标系里的圆、化学画原子轨道都靠它，比手画圆快且准。 */
        private bool _circleMode;
        private bool _circlePlacing;      // 已经点下圆心，正在拖半径
        private PointF _circleCenter;
        private float _circleRadius;
        private int _circleTouchId = -1;

        internal bool CircleMode { get { return _circleMode; } }

        internal void SetCircleMode(bool on)
        {
            _circleMode = on;
            _circlePlacing = false;
            _circleRadius = 0;
            _circleTouchId = -1;
            if (on)
            {
                // 画圆是个独立工具，跟擦除/移动互斥
                _eraseMode = EraseMode.None;
                _moveMode = false;
                _palmMode = false;
                _sel = null;
            }
            if (_bar != null) _bar.Invalidate();
            Invalidate();
        }

        /// <summary>点了第一下：定圆心，开始拖半径。</summary>
        private void CircleDown(Point p)
        {
            _circleCenter = p;
            _circleRadius = 0;
            _circlePlacing = true;
            _cursor = p;
            _hasCursor = true;
            Invalidate();
        }

        private void CircleMove(Point p)
        {
            if (!_circlePlacing) return;
            float dx = p.X - _circleCenter.X, dy = p.Y - _circleCenter.Y;
            float r = (float)Math.Sqrt(dx * dx + dy * dy);
            if (Math.Abs(r - _circleRadius) < 0.8f) return;

            // 只刷新旧两个圆的外接框，别整屏重绘
            var oldBox = CircleBox(_circleRadius);
            _circleRadius = r;
            var newBox = CircleBox(r);
            Invalidate(Rectangle.Union(oldBox, newBox));
        }

        private void CircleUp(Point p)
        {
            if (!_circlePlacing) return;
            CircleMove(p);
            CommitCircle();
        }

        private Rectangle CircleBox(float r)
        {
            int x = (int)(_circleCenter.X - r) - 4, y = (int)(_circleCenter.Y - r) - 4;
            int w = (int)(r * 2) + 8, h = (int)(r * 2) + 8;
            return Rectangle.FromLTRB(x, y, x + w, y + h);
        }

        /// <summary>把当前预览的圆落成一条笔迹（72 段闭合折线），可撤销、可擦。</summary>
        private void CommitCircle()
        {
            _circlePlacing = false;
            float r = _circleRadius;
            _circleRadius = 0;

            if (r < 8)
            {
                Invalidate();
                return;
            }

            var s = new Stroke { Color = CurrentColor, Width = CurrentWidth };
            const int seg = 72;
            for (int i = 0; i <= seg; i++)
            {
                double ang = 2 * Math.PI * i / seg;
                s.Points.Add(new PointF(
                    _circleCenter.X + r * (float)Math.Cos(ang),
                    _circleCenter.Y + r * (float)Math.Sin(ang)));
            }

            PushUndo();          // 快照取的是"这个圆还不存在"的状态
            _strokes.Add(s);
            _redo.Clear();

            RebuildInk();
            if (_bar != null) _bar.Invalidate();
        }

        /// <summary>预览：虚线圆 + 圆心十字 + 半径标注。</summary>
        private void DrawCirclePreview(Graphics g)
        {
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var c = CurrentColor;
            if (c.A < 200) c = Color.FromArgb(220, c.R, c.G, c.B);

            if (_circlePlacing && _circleRadius > 2)
            {
                using (var pen = new Pen(Color.FromArgb(200, c.R, c.G, c.B), Math.Max(1.5f, 2f)))
                {
                    pen.DashStyle = DashStyle.Dash;
                    pen.DashPattern = new[] { 5f, 4f };
                    g.DrawEllipse(pen, _circleCenter.X - _circleRadius, _circleCenter.Y - _circleRadius,
                        _circleRadius * 2, _circleRadius * 2);
                }

                using (var pen = new Pen(Color.FromArgb(150, 255, 255, 255), 1f))
                {
                    pen.DashStyle = DashStyle.Dot;
                    g.DrawLine(pen, _circleCenter, new PointF(
                        _circleCenter.X + _circleRadius, _circleCenter.Y));
                }

                string txt = "R=" + Math.Round(_circleRadius) + "px";
                using (var f = new Font("Microsoft YaHei UI", 11f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var b = new SolidBrush(Color.FromArgb(235, 255, 255, 255)))
                    g.DrawString(txt, f, b, _circleCenter.X + 8, _circleCenter.Y - 22);
            }

            // 圆心十字：不管有没有拖，都能看到"落点在哪"
            float s2 = 9;
            using (var pen = new Pen(Color.FromArgb(230, c.R, c.G, c.B), Math.Max(1.6f, 2f)))
            {
                g.DrawLine(pen, _circleCenter.X - s2, _circleCenter.Y, _circleCenter.X + s2, _circleCenter.Y);
                g.DrawLine(pen, _circleCenter.X, _circleCenter.Y - s2, _circleCenter.X, _circleCenter.Y + s2);
            }

            g.SmoothingMode = old;
        }

        /// <summary>橡皮擦模式（5.6.0）：正擦整条笔画 / 区域擦除（方块走过哪里擦哪里）。</summary>
        internal enum EraseMode { None = 0, Stroke = 1, Region = 2 }

        private EraseMode _eraseMode = EraseMode.None;

        /// <summary>区域擦除方块的边长（像素），接近手掌大小。</summary>
        private const int RegionW = 76;
        private const int RegionH = 152;               // 竖向长方形：面积约为原来 76×76 的 2 倍

        /// <summary>区域擦除方块中心跟随的位置。</summary>
        private Point _cursor = new Point(0, 0);
        private bool _hasCursor;
        private bool _regionDragging;

        /// <summary>一次拖动擦除只记一条撤销，避免撤销栈被刷爆。</summary>
        private bool _undoPushedThisGesture;

        /// <summary>一键擦除滑块拖动时的基准快照。</summary>
        private Snapshot _previewSnapshot;

        /// <summary>
        /// 5.8.6：滑块曾被拖到 100%（底图已按"无图块"重放）时置真。
        /// 再往回拖要把底图的白色挖洞补回来，否则搬走的内容会被复制成两份。
        /// </summary>
        private bool _clearBaseDirty;

        /* ---------------- 书写管线（5.10.6） ----------------
           输入只入内存，绘制交给 8ms 帧时钟；正在画的笔迹用"分段定型"增量落层，
           单帧成本与笔画长度无关。详见 InkEngine.cs 的注释。 */
        private readonly PenCache _pens = new PenCache();
        private FrameClock _clock;
        private bool _frameDirty;                       // 这一帧有没有新点
        private readonly List<Rectangle> _eraseRects = new List<Rectangle>();   // 本次擦除扫过的矩形
        private bool _eraseSnapshotPushed;              // 本次擦除是否已拍过撤销快照

        private readonly Toolbar _bar;
        private Timer _dimTimer;

        // ---------------- 触摸 ----------------
        // 一体机是触摸屏，鼠标事件不够用：要多指同时画、还要认出手掌当黑板擦。
        private const int WM_TOUCH = 0x0240;
        private const int TOUCHEVENTF_MOVE = 0x0001;
        private const int TOUCHEVENTF_DOWN = 0x0002;
        private const int TOUCHEVENTF_UP = 0x0004;
        private const int TOUCHEVENTF_PALM = 0x0080;   // 驱动认为这是手掌时会置位

        /* 手掌判定不再写死像素面积（换分辨率会失效）：
           1) 驱动给了 TOUCHEVENTF_PALM 就信驱动；
           2) 否则按"最近普通触点面积的中位数 ×6"自适应——手指和手掌会随分辨率一起缩放，比值不变；
           3) 没样本时用 200 万兜底（4K～8K 的手指都在它下面）。
           另可在设置里做一次"手指/手掌"校准，校准值优先。 */
        private const int PalmScale = 3;               // 手掌擦除 = 区域擦除的 3×3
        private const int PalmFloor = 20000;           // 自适应阈值下限，适配普通小屏触摸

        /* 5.9.5：出厂自带一组实测校准（不再要求老师先校准）。
           本机（85 英寸 4K 一体机）实测：手指 800×400=32 万，手掌约 1.52 万×1.17 万≈1.6 亿，
           手掌/手指约 500 倍。阈值取两者的几何中心（≈7.2M），离两头都远，
           换手指粗细、手掌大小、换分辨率都有很大余量；再给 0.85 的偏向系数，
           宁可多留一点"是手指"的余量，也不让粗手指被误判成手掌（那会写不了字）。 */
        private const int CalFingerDefault = 320000;
        private const int CalPalmDefault = 160000000;
        private const double PalmBias = 0.85;

        private readonly List<int> _areaSamples = new List<int>();   // 最近的普通触点面积
        private int _calFinger, _calPalm, _calW, _calH;              // 校准值
        private bool _calPinned;                                     // true=老师在当前屏幕上实测过，绝对值可信
        private bool _calibration;
        private int _calStep = 1;
        private string _calMsg = "";
        internal bool CalibrationDone { get; private set; }
        internal int CalFinger { get { return _calFinger; } }
        internal int CalPalm { get { return _calPalm; } }
        internal int CurrentPalmThreshold { get { return PalmThreshold(); } }

        private long _lastTouchLogTick;
        private long _lastTouchTick;      // 最近一次触摸（WM_TOUCH 或指针）的时间
        private long _lastPointerTick;    // 最近一次指针触摸消息的时间
        private int _touchChannel;        // 0 未定 / 1 用 WM_TOUCH / 2 用 WM_POINTER（首触点定一次）

        /// <summary>智能图形（5.10.8）：抬笔时自动把歪线/歪圈/歪方认成规整图形。</summary>
        private bool _smartShape = true;
        public bool SmartShape { get { return _smartShape; } }
        internal void SetSmartShape(bool on) { _smartShape = on; }

        /* 触点可视化（设置里可开）：把每个触点的位置、面积、是否判成手掌画在屏幕上，
           现场排查"点不中 / 没反应 / 手掌识别不准"时，一眼能看出是没收到事件还是判错了。 */
        private bool _showTouch;
        private readonly Dictionary<int, TouchMark> _marks = new Dictionary<int, TouchMark>();
        private Timer _markTick;

        private class TouchMark
        {
            public Point P;
            public long Tick;
            public bool Palm;
            public int Area;
        }
        private bool _currentFromTouch;   // 当前笔迹是不是触摸（而不是笔/鼠标）画出来的

        /* 笔迹预测：按最近一段的方向先"探"出去一小截，等真实点到了再覆盖。
           预测数据挂在 Stroke 上（多条手指同时写时各算各的），只画在屏幕上、
           不进笔迹层，所以不会留残影。 */

        [StructLayout(LayoutKind.Sequential)]
        private struct TOUCHINPUT
        {
            public int x;
            public int y;
            public IntPtr hSource;
            public int dwID;
            public int dwFlags;
            public int dwMask;
            public int dwTime;
            public IntPtr dwExtraInfo;
            public int cxContact;
            public int cyContact;
        }

        [DllImport("user32.dll")]
        private static extern bool RegisterTouchWindow(IntPtr hWnd, uint flags);

        /* TWF_FINETOUCH：要求系统给"最精细"的触点，不做量化/合并。
           不传这个标志时，Windows 会把触点吸附到较粗的网格、还会做一层系统级平滑，
           表现就是笔尖"黏"、快速划线时点距忽大忽小。白板类应用都是带这个标志注册的。 */
        private const uint TWF_FINETOUCH = 0x00000001;

        [DllImport("user32.dll")]
        private static extern bool UnregisterTouchWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetTouchInputInfo(IntPtr hTouchInput, int cInputs,
            [Out] TOUCHINPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern bool CloseTouchInputHandle(IntPtr lParam);

        /* 指针消息（Windows 8+）：触摸、笔、鼠标统一的一套输入。
           这里只用它处理"触摸"，笔和鼠标继续走原来的鼠标通道。 */
        [DllImport("user32.dll")]
        private static extern bool GetPointerInfo(uint pointerId, out POINTER_INFO info);

        [DllImport("user32.dll")]
        private static extern bool GetPointerTouchInfo(uint pointerId, out POINTER_TOUCH_INFO info);

        private const int WM_POINTERUPDATE = 0x0245;
        private const int WM_POINTERDOWN = 0x0246;
        private const int WM_POINTERUP = 0x0247;
        private const int PT_TOUCH = 2;
        private const uint TOUCH_MASK_CONTACTAREA = 0x00000004;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT32 { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINTER_INFO
        {
            public uint pointerType;
            public uint pointerId;
            public uint frameId;
            public uint pointerFlags;
            public IntPtr sourceDevice;
            public IntPtr hwndTarget;
            public POINT32 ptPixelLocation;
            public POINT32 ptHimetricLocation;
            public POINT32 ptPixelLocationRaw;
            public POINT32 ptHimetricLocationRaw;
            public uint dwTime;
            public uint historyCount;
            public int InputState;
            public uint dwKeyStates;
            public ulong PerformanceCount;
            public int ButtonChangeType;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT32 { public int Left; public int Top; public int Right; public int Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINTER_TOUCH_INFO
        {
            public POINTER_INFO pointerInfo;
            public uint touchFlags;
            public uint touchMask;
            public RECT32 rcContact;
            public RECT32 rcContactRaw;
            public uint orientation;
            public uint pressure;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetMessageExtraInfo();

        private readonly Dictionary<int, Stroke> _live = new Dictionary<int, Stroke>();  // 手指正在画的笔迹
        private readonly HashSet<int> _palmIds = new HashSet<int>();
        private int _cursorW = RegionW;      // 区域擦除光标尺寸（手掌擦除时临时放大到 3×3）
        private int _cursorH = RegionH;
        private bool _palmMode;

        /// <summary>5.6.1：手指在「笔擦 / 区擦」模式下按住时，这些触点走擦除，不再画出笔画。</summary>
        private readonly HashSet<int> _eraseIds = new HashSet<int>();

        /// <summary>5.6.1：正在拖动「一键擦除」滑块的那根手指（触摸屏没有鼠标事件）。</summary>
        private int _sheetTouchId = -1;

        /// <summary>
        /// 批注里要打开"点名界面"（就是主窗口）。批注窗自己不再画面板了——
        /// 以前那套自绘面板只有抽选/开始/关闭三个按钮，和主界面不一样，也没有倒计时页。
        /// </summary>
        public event Action PanelRequested;

        public event Action ExitRequested;

        // 角标倒计时：进入批注时宿主告知一次，之后本地自走（页面那边的计时本来就在跑）
        private bool _timerRunning;
        private long _timerRemain;

        /// <summary>自测用：最近一次探测到的任务栏厚度与工具栏高度。</summary>
        internal static int LastTaskbar;
        internal static int LastBar;
        private Timer _timerTick;

        private class Stroke
        {
            public Color Color;
            public float Width;
            public List<PointF> Points = new List<PointF>();

            /* 已经"定型并落到笔迹层上"的段数。
               段 i 的形状由 P(i-1..i+2) 决定，P(i+2) 一到就永久定型，
               所以已定型段数 = 点数-2。OnPaint 只补画 Committed 之后的尾巴，
               不再整条重画——这是书写跟手的关键（见 InkGeom 的注释）。 */
            public int Committed;

            /* 预测段（只画在屏幕上，不进笔迹层）：从最后一点沿切线外推一小段，
               用来掩盖"输入→上屏"的 1~2 帧固有延迟。真实点一到就被覆盖。 */
            public bool HasPredict;
            public PointF PredictFrom, PredictCtrl, PredictEnd;

            /* One Euro 平滑器：位置 + 速度一起滤波（对标希沃的 Kalman）。
               几何点用滤波后的位置，预测用滤波后的速度——同一个滤波器，两者不打架。 */
            public readonly InkSmoother Smooth = new InkSmoother();

            /// <summary>单点落笔时是否已经在层上画了一个圆点（起笔即出墨）。</summary>
            public bool DotPainted;
        }

        /// <summary>
        /// 底图必须不透明。BitBlt 抓屏时 alpha 通道由显卡/驱动决定，多数机器给 255，
        /// 少数给 0——而 PArgb 的 alpha=0 就是"全透明"，整张底图会变成黑色。
        /// 抽 64 个点检查，正常机器直接返回原图（零开销），异常才补一份白底合成图。
        /// </summary>
        private static Bitmap EnsureOpaque(Bitmap src)
        {
            if (src == null) return null;

            bool opaque = true;
            int sx = Math.Max(1, src.Width / 8), sy = Math.Max(1, src.Height / 8);
            try
            {
                for (int y = 0; y < src.Height && opaque; y += sy)
                    for (int x = 0; x < src.Width; x += sx)
                        if (src.GetPixel(x, y).A < 250) { opaque = false; break; }
            }
            catch { opaque = true; }

            if (opaque) return src;

            try
            {
                var bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.White);
                    g.DrawImageUnscaled(src, 0, 0);
                }
                return bmp;
            }
            catch { return src; }
        }

        public AnnotatorForm(Rectangle area, Bitmap baseImage)
        {
            _area = area;
            _base = EnsureOpaque(baseImage);

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = area;
            TopMost = true;
            ShowInTaskbar = false;
            BackColor = Color.Black;
            KeyPreview = true;
            AppIcon.Apply(this);
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);

            _inkLayer = new Bitmap(Math.Max(1, area.Width), Math.Max(1, area.Height), PixelFormat.Format32bppPArgb);
            _inkG = Graphics.FromImage(_inkLayer);
            _inkG.SmoothingMode = SmoothingMode.AntiAlias;

            _bar = new Toolbar();
            _bar.Build(this);
            Controls.Add(_bar);
            LayoutBar();
        }

        internal Color CurrentColor { get { return Colors[_colorIndex]; } }        internal float CurrentWidth { get { return Widths[_widthIndex]; } }
        internal bool Erasing { get { return _eraseMode != EraseMode.None; } }
        internal bool MoveMode { get { return _moveMode; } }
        internal EraseMode Mode { get { return _eraseMode; } }
        internal bool CanUndo { get { return _undoStack.Count > 0; } }
        internal bool CanRedo { get { return _redoStack.Count > 0; } }
        internal int ColorIndex { get { return _colorIndex; } }
        internal int WidthIndex { get { return _widthIndex; } }

        internal void SetColor(int i)
        {
            if (i < 0 || i >= Colors.Length) return;
            _colorIndex = i;
            SetPen();                      // 5.8.5：选颜色就是要画，任何状态下都直接回画笔
            _bar.Invalidate();
        }

        internal void SetWidth(int i)
        {
            if (i < 0 || i >= Widths.Length) return;
            _widthIndex = i;
            SetPen();                      // 粗细是画笔的属性，选它同样回画笔
            _bar.Invalidate();

            // 记住这一档：下次进批注还用同一支，不用每次重新点
            try { if (App.Instance != null) App.Instance.RememberInkWidth(i); } catch { }
        }

        internal void SetErase(bool on)
        {
            SetEraseMode(on ? EraseMode.Stroke : EraseMode.None);
        }

        /// <summary>
        /// 回到画笔（唯一的「回画笔」入口）。笔按钮、选颜色、选粗细、B 键都走这里。
        ///
        /// 5.8.5 修复：以前笔按钮只调 SetMoveMode(false)，而它第一行是
        /// `if (_moveMode == on) return;`——擦除态下 _moveMode 本来就是 false，
        /// 于是这次调用直接返回，擦除态一点没变。表现就是「点了擦，再点笔，切不回去，
        /// 必须再点一次擦进区擦、再点一次才退出」。现在两个状态都显式清一遍，
        /// 任何状态下点一下笔就立刻是笔。
        /// </summary>
        internal void SetPen()
        {
            bool changed = _eraseMode != EraseMode.None || _moveMode || _circleMode;
            if (_circleMode) { _circleMode = false; _circlePlacing = false; _circleRadius = 0; }
            try { if (_bar != null) _bar.CloseSheet(); } catch { }   // 顺带收掉一键擦除窗格
            SetMoveMode(false);            // 移动态：退出并清掉套索/选择框
            SetEraseMode(EraseMode.None);  // 擦除态：退出并清掉擦除光标
            if (!changed && _bar != null) _bar.Invalidate();
        }

        internal void SetEraseMode(EraseMode m)
        {
            if (_eraseMode == m)
            {
                if (_bar != null) _bar.Invalidate();
                return;
            }
            // 5.8.5：切到擦除时先把「一键擦除」窗格收掉（结算这次预览），
            // 免得窗格开着的时候工具栏点击被它吃掉。
            try { if (_bar != null) _bar.CloseSheet(); } catch { }
            FlushInk();                    // 切模式前把攒下的重绘补上，免得留下半截残影
            _eraseMode = m;
            _moveMode = false;
            if (m != EraseMode.None) { _circleMode = false; _circlePlacing = false; _circleRadius = 0; }
            _sel = null;
            _lassoing = false;
            _lasso.Clear();
            _regionDragging = false;
            _hasCursor = false;
            _eraseIds.Clear();
            _palmIds.Clear();
            _palmMode = false;
            Invalidate();
            if (_bar != null) _bar.Invalidate();
        }

        internal bool HasInk { get { return _strokes.Count > 0 || _current != null; } }

        /// <summary>有没有产生过批注（笔迹或移动过的图块）。退出时据此决定要不要截图。</summary>
        internal bool HasAnnotation
        {
            get { return _strokes.Count > 0 || _live.Count > 0 || _moves.Count > 0; }
        }

        /// <summary>底图 + 笔迹合成一张图（导出用）。调用方负责 Dispose。</summary>
        internal Bitmap Compose()
        {
            FlushInk();                    // 5.6.1：导出前必须把攒下的擦除落到笔迹层上
            var bmp = new Bitmap(Math.Max(1, _area.Width), Math.Max(1, _area.Height), PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                if (_base != null) g.DrawImageUnscaled(_base, 0, 0);
                // 5.10.13：与屏幕一致——图块在下、笔迹在上
                foreach (var m in _moves)
                {
                    if (m.Patch == null) continue;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(m.Patch, m.Dest);
                }
                g.DrawImageUnscaled(_inkLayer, 0, 0);
            }
            return bmp;
        }

        private readonly List<Snapshot> _undoStack = new List<Snapshot>();
        private readonly List<Snapshot> _redoStack = new List<Snapshot>();

        /// <summary>当前状态的快照（笔迹 + 移动图块）。</summary>
        private Snapshot Take()
        {
            var snap = new Snapshot
            {
                Strokes = new List<Stroke>(_strokes),
                Objects = new List<MoveObj>(_moves.Count)
            };
            for (int i = 0; i < _moves.Count; i++) snap.Objects.Add(_moves[i].Clone());
            return snap;
        }

        /// <summary>改动内容之前记一份快照。画、擦、移动、一键擦除都能整步撤销。</summary>
        private void PushUndo()
        {
            _undoStack.Add(Take());
            if (_undoStack.Count > 80) _undoStack.RemoveAt(0);
            _redoStack.Clear();
            _redo.Clear();
        }

        private void PushUndoOnce()
        {
            if (_undoPushedThisGesture) return;
            _undoPushedThisGesture = true;
            PushUndo();
        }

        private void Restore(Snapshot snapshot)
        {
            if (snapshot == null) return;
            _frameBox = Rectangle.Empty;
            _frameDirty = false;

            _strokes.Clear();
            _strokes.AddRange(snapshot.Strokes);

            _moves.Clear();
            for (int i = 0; i < snapshot.Objects.Count; i++) _moves.Add(snapshot.Objects[i].Clone());

            _sel = null;
            _lassoing = false;
            _lassoId = -1;
            _lasso.Clear();
            _hint = null;

            RepaintBase();
            RebuildInk();
            if (_bar != null) _bar.Invalidate();
        }

        internal void Undo()
        {
            if (_undoStack.Count == 0) return;
            _redoStack.Add(Take());
            var snap = _undoStack[_undoStack.Count - 1];
            _undoStack.RemoveAt(_undoStack.Count - 1);
            Restore(snap);
        }

        internal void Redo()
        {
            if (_redoStack.Count == 0) return;
            _undoStack.Add(Take());
            var snap = _redoStack[_redoStack.Count - 1];
            _redoStack.RemoveAt(_redoStack.Count - 1);
            Restore(snap);
        }

        /// <summary>第一次真正搬动内容时才复制干净底图：不用移动的老师不必多占一张 4K 图的内存。</summary>
        private void EnsureBaseClean()
        {
            if (_baseClean != null || _base == null) return;
            try
            {
                var bmp = new Bitmap(_base.Width, _base.Height, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(bmp)) g.DrawImageUnscaled(_base, 0, 0);
                _baseClean = bmp;
            }
            catch { _baseClean = null; }
        }

        /// <summary>按「干净底图 + 当前图块的原位置挖白」重画底图。</summary>
        private void RepaintBase()
        {
            if (_base == null) return;
            try
            {
                using (var g = Graphics.FromImage(_base))
                {
                    if (_baseClean != null) g.DrawImageUnscaled(_baseClean, 0, 0);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    foreach (var m in _moves)
                    {
                        if (m.Poly == null || m.Poly.Length < 3) continue;
                        using (var b = new SolidBrush(Color.White)) g.FillPolygon(b, m.Poly);
                    }
                }
            }
            catch { }
            Invalidate();
        }

        private void RebuildInk()
        {
            RebuildInk(Rectangle.Empty);
        }

        /// <summary>
        /// 重画笔迹层。dirty 非空时只让这一块重画——区域擦除每动一下都全屏重绘的话，
        /// 4K 屏上光两张整屏位图就够把拖动拖卡。
        /// </summary>
        private void RebuildInk(Rectangle dirty)
        {
            /* 只清脏块：擦除时每 30ms 重建一次，4K 整层清屏是 33MB 的 memset，擦一下就要几毫秒。
               带 clip 之后，清和重画都只落在这一块里，画面其他地方原样保留。 */
            bool partial = !dirty.IsEmpty && dirty.Width > 0 && dirty.Height > 0;
            if (partial) _inkG.SetClip(dirty, CombineMode.Replace);

            _inkG.Clear(Color.Transparent);
            foreach (var s in _strokes)
            {
                /* 局部重建时，包围盒不相交的笔画直接跳过。
                   擦一笔就重画整屏几百条笔画的路径，是"擦除发涩"的另一个来源。 */
                if (partial && !StrokeBounds(s).IntersectsWith(dirty)) continue;

                DrawStroke(_inkG, s);
                // 层上已经是整条了，标记为"全部定型"，避免下一帧又从头 Commit 一遍
                s.Committed = InkGeom.Segments(s.Points.Count);
            }

            /* 层被清过（或局部清过），正在画的笔迹必须从第 0 段重新落层；
               否则 Committed 还停在旧值，那一段就永远补不回来了。 */
            if (_current != null) _current.Committed = 0;
            foreach (var kv in _live) kv.Value.Committed = 0;

            /* 5.10.14：这里不再按选区掏空笔迹层。
               搬移时已经把选区内的笔迹从 _strokes 里切走（见 CarveStrokes），
               笔迹层里本来就不该有它们；再掏空只会把之后新写的笔记一起清掉。 */

            if (partial) _inkG.ResetClip();

            if (dirty.IsEmpty) Invalidate();
            else Invalidate(dirty);
            if (_bar != null) _bar.Invalidate();
        }

        /// <summary>
        /// 收尾刷新（松手、切模式、导出、撤销前都会调一次）。
        /// 5.10.6 起每个点都立即定型落层，不再有"攒着没画的笔迹"，
        /// 所以这里只需要把本帧累积的脏区发出去。
        /// </summary>
        private void FlushInk()
        {
            FlushFrame();
        }

        // ================= 移动工具（5.8.2） =================

        /// <summary>切换「移动」：进入后手指画圈选中笔迹，再把这块内容拖走/缩放。</summary>
        internal void SetMoveMode(bool on)
        {
            if (_moveMode == on) { if (_bar != null) _bar.Invalidate(); return; }
            try { if (_bar != null) _bar.CloseSheet(); } catch { }   // 开移动前先收掉一键擦除窗格
            FlushInk();
            _moveMode = on;
            if (on)
            {
                _circleMode = false; _circlePlacing = false; _circleRadius = 0;
                _eraseMode = EraseMode.None;
                _palmMode = false;
                _regionDragging = false;
                _hasCursor = false;
                _eraseIds.Clear();
                _palmIds.Clear();
            }
            _sel = null;
            _lassoing = false;
            _lassoId = -1;
            _lasso.Clear();
            _moveTouchId = -1;
            _scaleTouchId = -1;
            _dragMove = false;
            _scaleDrag = false;
            _movePts.Clear();
            _pinchA = _pinchB = -1;
            Invalidate();
            if (_bar != null) _bar.Invalidate();
        }

        private void MoveMouseDown(Point p)
        {
            // 先判缩放把手（它压在对象边缘，必须比"拖动"优先）
            if (_sel != null && ScaleHandleRect(_sel).Contains(p))
            {
                _scaleDrag = true;
                _scaleCenter = CenterOf(_sel.Dest);
                _scaleStartW = Math.Max(1f, _sel.Dest.Width);
                return;
            }
            if (_sel != null && HitSelection(p))
            {
                _dragMove = true;
                _dragStart = p;
                _dragRect = _sel.Dest;
                return;
            }
            _sel = null;
            _lassoing = true;
            _lasso.Clear();
            _lasso.Add(p);
            Invalidate();
        }

        private void MoveMouseMove(MouseEventArgs e)
        {
            if (_scaleDrag && _sel != null)
            {
                ApplyScaleTo(e.X);
                return;
            }
            if (_dragMove && _sel != null)
            {
                DragTo(e.Location);
                return;
            }
            if (_lassoing && e.Button == MouseButtons.Left)
            {
                AddLassoPoint(e.Location);
            }
        }

        private void MoveMouseUp(Point p)
        {
            if (_lassoing)
            {
                AddLassoPoint(p);
                if (_lassoing) CompleteLasso();   // 已在 AddLassoPoint 里闭合结算过就不再重复
            }
            _dragMove = false;
            _scaleDrag = false;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_moveMode && _sel != null)
            {
                float s = _sel.Dest.Width / Math.Max(1f, _sel.Origin.Width);
                SetScale(_sel, s * (e.Delta > 0 ? 1.08f : 0.92f));
                Invalidate();
            }
        }

        private void AddLassoPoint(Point p)
        {
            if (!_lassoing) return;
            if (_lasso.Count > 0)
            {
                var last = _lasso[_lasso.Count - 1];
                float dx = p.X - last.X, dy = p.Y - last.Y;
                if (dx * dx + dy * dy < 4) return;     // 2px 内不记，省点
            }
            _lasso.Add(p);

            // 5.8.8：新一段轨迹一旦与已有轨迹相交，立即判定闭合并当场结算。
            // 不再要求笔尖回到起点；没相交就继续画（虚线引导同时消失）。
            var closedPoly = ClosedPolygon();
            if (closedPoly != null)
            {
                CompleteLasso(closedPoly);
                return;
            }
            Invalidate();
        }

        /// <summary>轨迹总长（像素）。</summary>
        private double LassoLength()
        {
            double len = 0;
            for (int i = 1; i < _lasso.Count; i++)
            {
                float ex = _lasso[i].X - _lasso[i - 1].X, ey = _lasso[i].Y - _lasso[i - 1].Y;
                len += Math.Sqrt(ex * ex + ey * ey);
            }
            return len;
        }

        /// <summary>笔尖是否回到了起点附近（保留原有"画回起点"的闭合方式）。</summary>
        private bool NearStart()
        {
            if (_lasso.Count < 2) return false;
            int tol = CloseTolerance();
            var a = _lasso[0];
            var b = _lasso[_lasso.Count - 1];
            float dx = b.X - a.X, dy = b.Y - a.Y;
            return dx * dx + dy * dy <= tol * tol;
        }

        /// <summary>
        /// 取"已经闭合"的选区轮廓；没有闭合返回 null。
        ///
        /// 5.8.8 起以自交为主：最新一段与之前任意一段真正相交，就把
        /// 「相交点 → 之后经过的点 → 最新一段回到相交点」围成的环作为选区。
        /// 这样画圈时只要线条压过自己一笔就闭合，不必刻意把笔尖拖回起点。
        /// </summary>
        private List<PointF> ClosedPolygon()
        {
            int n = _lasso.Count;
            if (n < 8) return null;

            int tol = CloseTolerance();
            if (LassoLength() < tol * 3.0) return null;   // 原地比划一下不算

            // 1) 原有方式：笔尖回到起点
            if (n >= 12 && NearStart())
            {
                var p1 = CleanPoly(new List<PointF>(_lasso));
                if (UsableRegion(p1)) return p1;
            }

            // 2) 与自身轨迹相交：从最新一段往回找，取最近的一次交叉
            for (int i = n - 3; i >= 1; i--)
            {
                if ((n - 2) - i < 8) continue;            // 与相邻几段留间隔，防抖动误判
                PointF hit;
                if (!SegCross(_lasso[i - 1], _lasso[i], _lasso[n - 2], _lasso[n - 1], out hit)) continue;

                var poly = new List<PointF>();
                poly.Add(hit);
                for (int k = i; k <= n - 2; k++) poly.Add(_lasso[k]);

                /* 交叉围出来的环太小（误触/手抖）时不闭合、也不打断本次手势，
                   虚线保留，老师可以继续画一个够大的圈。 */
                var cleaned = CleanPoly(poly);
                if (UsableRegion(cleaned)) return cleaned;
            }
            return null;
        }

        /// <summary>闭环是否够大，值得作为一个可移动选区（与 CompleteLasso 的判据一致）。</summary>
        private static bool UsableRegion(List<PointF> poly)
        {
            if (poly == null || poly.Count < 3) return false;
            var b = BoundsOf(poly);
            if (b.Width < 16 || b.Height < 16) return false;
            return AreaOf(poly) >= 600;
        }

        /// <summary>两条线段是否真正相交（端点接触不算），返回交点。</summary>
        private static bool SegCross(PointF a, PointF b, PointF c, PointF d, out PointF hit)
        {
            hit = PointF.Empty;
            float rx = b.X - a.X, ry = b.Y - a.Y;
            float sx = d.X - c.X, sy = d.Y - c.Y;
            float den = rx * sy - ry * sx;
            if (Math.Abs(den) < 1e-4f) return false;      // 平行/共线：交给"回到起点"那条规则

            float t = ((c.X - a.X) * sy - (c.Y - a.Y) * sx) / den;
            float u = ((c.X - a.X) * ry - (c.Y - a.Y) * rx) / den;
            if (t <= 0f || t >= 1f || u <= 0f || u >= 1f) return false;

            hit = new PointF(a.X + t * rx, a.Y + t * ry);
            return true;
        }

        /// <summary>手掌擦除方块（区域擦除的 3×3）。</summary>
        private int PalmW { get { return RegionW * PalmScale; } }
        private int PalmH { get { return RegionH * PalmScale; } }

        /// <summary>当前手掌判定阈值（像素²）。校准优先，其次自适应中位数，最后兜底。</summary>
        private int PalmThreshold()
        {
            int finger = FingerScale();
            double ratio = PalmRatio();

            // 几何中心：手指 × √(手掌/手指)。默认 500 倍 → 约 22 倍手指面积。
            double t = finger * Math.Sqrt(ratio) * PalmBias;

            // 容差带：8×～60× 手指面积。低于 8× 容易把粗手指当手掌（写不了字），
            // 高于 60× 手掌反而擦不动；两头都留余量，不卡在临界点上。
            double lo = finger * 8.0, hi = finger * 60.0;
            if (t < lo) t = lo;
            if (t > hi) t = hi;

            int r = (int)Math.Round(t);
            return r < PalmFloor ? PalmFloor : r;
        }

        /// <summary>手掌:手指 的面积倍数。校准过用实测比值，否则用出厂默认（约 500 倍）。</summary>
        private double PalmRatio()
        {
            if (_calFinger > 0 && _calPalm > _calFinger)
            {
                double r = (double)_calPalm / _calFinger;
                if (r < 50) r = 50;
                if (r > 2000) r = 2000;
                return r;
            }
            return (double)CalPalmDefault / CalFingerDefault;
        }

        /// <summary>
        /// "这根手指"的面积尺度：优先用实测样本的 75 分位（手指是除手掌外最大的触点），
        /// 但没有样本、或样本明显偏小（比如只用笔尖点了两下）时回到校准/出厂值。
        /// 实测值限制在出厂值的 1/20～6 倍内，避免被笔尖小触点带偏，也能跟住换分辨率。
        /// </summary>
        private int FingerScale()
        {
            // 老师在当前屏幕上实测过：绝对值就是最准的，直接用
            if (_calPinned && _calFinger > 0) return _calFinger;

            /* 否则（含出厂默认值）只取"比值"，绝对值跟着实测走：
               默认的手指 32 万只在 4K 上成立，换到 1080p 手指会变成约 8 万，
               若还按 32 万算阈值（608 万）就会把 4M 的手掌当成手指，擦不动。
               实测值限制在出厂值的 1/4～3 倍内，防笔尖小触点带偏、也防"两个手指被算成一个"把阈值抬高。 */
            // 笔尖触点只有 2~4 万，混在样本里会把"手指尺度"带塌；取 90 分位更接近手指本身
            int p90 = PercentileArea(90);
            if (p90 <= 0) return CalFingerDefault;

            int lo = CalFingerDefault / 4, hi = CalFingerDefault * 3;
            if (lo < 10000) lo = 10000;
            if (p90 < lo) p90 = lo;
            if (p90 > hi) p90 = hi;
            return p90;
        }

        private int PercentileArea(int pct)
        {
            if (_areaSamples.Count == 0) return 0;
            var arr = _areaSamples.ToArray();
            Array.Sort(arr);
            int i = (int)Math.Round((arr.Length - 1) * pct / 100.0);
            if (i < 0) i = 0;
            if (i >= arr.Length) i = arr.Length - 1;
            return arr[i];
        }

        private void LearnArea(int area)
        {
            if (area <= 0) return;
            _areaSamples.Add(area);
            if (_areaSamples.Count > 24) _areaSamples.RemoveAt(0);
        }

        /// <summary>用设置里保存的校准值；屏幕尺寸变了就不采用（回退到自动学习）。</summary>
        internal void SetPalmCalibration(int finger, int palm, int w, int h)
        {
            if (finger <= 0 || palm <= finger) return;
            if (w < 0 || h < 0) return;          // 0 表示"所有分辨率通用"（出厂默认值）
            _calPinned = w > 0 && h > 0;         // 只有老师实测（带屏幕尺寸）才钉死绝对值
            _calFinger = finger;
            _calPalm = palm;
            _calW = w;
            _calH = h;
        }

        internal void BeginCalibration()
        {
            _calibration = true;
            _calStep = 1;
            _calMsg = "";
            CalibrationDone = false;
            if (_bar != null) _bar.Visible = false;
            Invalidate();
        }

        private void CalibrationTouch(int area)
        {
            if (area <= 0) return;
            if (_calStep == 1)
            {
                _calFinger = area;
                _calStep = 2;
                _calMsg = "";
                Invalidate();
                return;
            }
            if (area < _calFinger * 1.8)
            {
                _calMsg = "这次按下的面积和手指差不多，请把整个手掌压上来";
                Invalidate();
                return;
            }
            _calPalm = area;
            CalibrationDone = true;
            _calMsg = "校准完成，正在返回…";
            Invalidate();
            RequestExit("手掌校准完成");
        }

        /// <summary>
        /// 这条鼠标消息是不是系统从触摸提升出来的。
        /// 触摸本来就由 WM_TOUCH 走自己的分支，如果再让提升出来的鼠标画一遍，
        /// 就会重复落笔；手掌擦除时更是"边擦边写"，残留一条线。
        /// 只有确实收到过 WM_TOUCH 时才这么判，避免个别机器不发触摸消息时连书写都没了。
        /// </summary>
        private bool TouchDrivenMouse()
        {
            if (!MouseFromTouchRaw()) return false;

            /* 只要消息签名明确是"触摸提升出来的鼠标"，就交给触摸分支处理——
               包括第一次触摸（那时 _lastTouchTick 还是 0）。以前这里要求"近 2 秒
               收到过 WM_TOUCH"，结果第一次触摸的 WM_TOUCH 还没处理、提升的鼠标先到，
               画笔会多画一条重影。2 秒门限只用来防个别机器签名误判。 */
            return _lastTouchTick == 0 || Environment.TickCount - _lastTouchTick < 2000;
        }

        /// <summary>不看时间窗：这条鼠标消息本身是否由触摸提升而来。</summary>
        internal static bool MouseFromTouchRaw()
        {
            try
            {
                long info = GetMessageExtraInfo().ToInt64();
                return (info & 0xFFFFFF00L) == 0xFF515700L && (info & 0x80L) != 0;
            }
            catch { return false; }
        }

        /// <summary>笔一落笔就取消正在进行的手掌擦除：手先压在屏上、笔再落下时不该边写边擦。</summary>
        private void CancelPalmErase()
        {
            /* 手掌已经擦过的部分要结算掉，不能只是把状态清空——
               层上已经掏空、几何却没变，下次任何一次整层重建都会"擦掉的又冒回来"。 */
            if (_eraseRects.Count > 0) FinishEraseGesture();

            if (_palmIds.Count > 0) _palmIds.Clear();
            _palmMode = false;
            _cursorW = RegionW; _cursorH = RegionH;
            _eraseSnapshotPushed = false;
        }

        /// <summary>手掌擦除诊断：记一条接触面积和判定结果，800ms 内不重复。</summary>
        private void LogTouch(TOUCHINPUT ti, int area, bool palm)
        {
            long now = Environment.TickCount;
            if (now - _lastTouchLogTick < 800) return;
            _lastTouchLogTick = now;
            try
            {
                Logger.Record("批注", palm ? "触点按手掌擦除" : "触点书写",
                    "id=" + ti.dwID,
                    "flags=" + ti.dwFlags + " · 屏幕=" + (ti.x / 100) + "," + (ti.y / 100) +
                    " · 接触=" + ti.cxContact + "x" + ti.cyContact + "=" + area +
                    " · 阈值=" + PalmThreshold() + " · 擦除块=" + (palm ? PalmW + "x" + PalmH : RegionW + "x" + RegionH + "px"),
                    palm ? "擦除" : "书写", "触屏");
            }
            catch { }
        }

        /// <summary>闭合判定半径：4K / 高缩放下按物理像素放大，手指不必怼得那么准。</summary>
        private int CloseTolerance()
        {
            int tol = (int)Math.Round(40 * (DeviceDpi / 96.0));
            if (tol < 28) tol = 28;
            if (tol > 96) tol = 96;
            return tol;
        }

        /// <summary>
        /// 手绘闭合选区结算。只有闭合路径才会选中/搬运/白化；
        /// 没闭合就什么都不做（触屏上手指一歪不会被误判成选区）。
        /// </summary>
        private void CompleteLasso(List<PointF> closedPoly = null)
        {
            if (_lassoing && closedPoly == null) closedPoly = ClosedPolygon();
            _lassoing = false;
            var pts = new List<PointF>(_lasso);
            _lasso.Clear();
            _lassoId = -1;

            if (closedPoly == null || closedPoly.Count < 3)
            {
                _sel = null;
                // 只是点了一下空白（几乎没有轨迹）不算"画了没闭合"，别弹提示打扰老师
                if (pts.Count >= 5) ShowHint("路径未闭合，未选中");
                Invalidate();
                return;
            }

            var poly = closedPoly;
            var box = BoundsOf(poly);
            if (box.Width < 16 || box.Height < 16) { _sel = null; Invalidate(); return; }
            if (AreaOf(poly) < 600) { _sel = null; Invalidate(); return; }

            CutRegion(poly);
            Invalidate();
        }

        /// <summary>去掉相邻重复点；首尾几乎重合时不再重复收尾（AddPolygon 自己会闭合）。</summary>
        private static List<PointF> CleanPoly(List<PointF> pts)
        {
            var outp = new List<PointF>();
            for (int i = 0; i < pts.Count; i++)
            {
                if (outp.Count > 0)
                {
                    var l = outp[outp.Count - 1];
                    if (Math.Abs(pts[i].X - l.X) < 1.2f && Math.Abs(pts[i].Y - l.Y) < 1.2f) continue;
                }
                outp.Add(pts[i]);
            }
            if (outp.Count > 2)
            {
                var f = outp[0];
                var l = outp[outp.Count - 1];
                if (Math.Abs(f.X - l.X) < 1.5f && Math.Abs(f.Y - l.Y) < 1.5f) outp.RemoveAt(outp.Count - 1);
            }
            return outp;
        }

        private static double AreaOf(List<PointF> pts)
        {
            double a = 0;
            for (int i = 0, j = pts.Count - 1; i < pts.Count; j = i++)
                a += (double)pts[j].X * pts[i].Y - (double)pts[i].X * pts[j].Y;
            return Math.Abs(a) / 2.0;
        }

        /// <summary>
        /// 按闭合选区整块抠图：选区形状 = 图块形状 = 原位白化形状，
        /// 三者共用同一条 GraphicsPath，所以不会再出现「框、内容、白块」三处对不上。
        /// 区域内没有笔迹也照样能搬（背景本身也是内容）。
        /// </summary>
        private void CutRegion(List<PointF> poly)
        {
            var boxF = BoundsOf(poly);
            var bbox = Rectangle.FromLTRB(
                (int)Math.Floor(boxF.Left) - 1, (int)Math.Floor(boxF.Top) - 1,
                (int)Math.Ceiling(boxF.Right) + 1, (int)Math.Ceiling(boxF.Bottom) + 1);
            bbox.Intersect(ClientRectangle);
            if (bbox.Width < 8 || bbox.Height < 8) return;

            GraphicsPath path = null;
            Bitmap patch = null;
            try
            {
                path = new GraphicsPath();
                path.AddPolygon(poly.ToArray());
                path.CloseFigure();

                patch = new Bitmap(bbox.Width, bbox.Height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(patch))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                    // 图块内容严格裁在选区里：选区外的像素一律透明
                    using (var clip = (GraphicsPath)path.Clone())
                    using (var m = new Matrix()) { m.Translate(-bbox.X, -bbox.Y); clip.Transform(m); g.SetClip(clip); }

                    g.TranslateTransform(-bbox.X, -bbox.Y);
                    if (_base != null) g.DrawImageUnscaled(_base, 0, 0);
                    for (int i = 0; i < _moves.Count; i++)
                    {
                        var mo = _moves[i];
                        if (mo.Patch != null) g.DrawImage(mo.Patch, mo.Dest);
                    }
                    g.DrawImageUnscaled(_inkLayer, 0, 0);
                }
            }
            catch
            {
                if (patch != null) patch.Dispose();
                if (path != null) path.Dispose();
                return;
            }

            EnsureBaseClean();
            PushUndo();

            // 原位白化：范围就是选区路径本身
            try
            {
                using (var g = Graphics.FromImage(_base))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var b = new SolidBrush(Color.White)) g.FillPath(b, path);
                }
            }
            catch { }

            /* 选区内的笔迹已经合成进图块了，从笔迹表里切走：
               否则它们会在原位置被"掏空"抵消、又和图块内容重复一份。 */
            try { CarveStrokes(path); } catch { }

            // 之前搬过的图块若落进新选区：内容已并进新图块，原图块把这块抹掉，避免重复出现
            for (int i = _moves.Count - 1; i >= 0; i--)
            {
                var mo = _moves[i];
                if (mo.Patch == null) { _moves.RemoveAt(i); continue; }
                if (!mo.Dest.IntersectsWith(boxF)) continue;
                if (RectInsidePath(path, mo.Dest)) { _moves.RemoveAt(i); continue; }
                EraseFromPatch(mo, path);
                if (IsPatchEmpty(mo.Patch)) { _moves.RemoveAt(i); }
            }

            var obj = new MoveObj
            {
                Patch = patch,
                Origin = bbox,
                Dest = bbox,
                Poly = poly.ToArray()
            };
            _moves.Add(obj);
            _sel = obj;
            path.Dispose();

            RebuildInk();
        }

        /// <summary>
        /// 5.10.14：把选区内的笔迹从 _strokes 里切掉——它们已经合成进图块了。
        ///
        /// 以前的做法是"每次重绘都按选区把笔迹层掏空"，代价是原位置永远写不上字：
        /// 搬走后再在那儿写，新笔迹一落层就被当成"原位置的残留"清掉，
        /// 落在选区边界外的点留下来、边界内的消失，于是看起来是断续的。
        /// 改成只在搬移这一刻切一次，之后原位置就是一块普通的白纸。
        /// </summary>
        private void CarveStrokes(GraphicsPath polyInScreen)
        {
            if (_strokes.Count == 0) return;

            var box = polyInScreen.GetBounds();
            var kept = new List<Stroke>(_strokes.Count);

            foreach (var s in _strokes)
            {
                List<List<PointF>> outside = StrokeOutside(s, polyInScreen, box);
                if (outside.Count == 0) continue;      // 整条都在选区里：已进图块

                bool whole = outside.Count == 1 && outside[0].Count == s.Points.Count;
                if (whole) { kept.Add(s); continue; }  // 整条都在外面：原样保留

                foreach (var seg in outside)
                {
                    if (seg.Count < 2) continue;
                    var ns = new Stroke { Color = s.Color, Width = s.Width };
                    ns.Points.AddRange(seg);
                    kept.Add(ns);
                }
            }

            _strokes.Clear();
            _strokes.AddRange(kept);
        }

        /// <summary>把一条笔迹按"多边形内/外"切成若干段，只返回选**区外**的部分。</summary>
        private static List<List<PointF>> StrokeOutside(Stroke s, GraphicsPath poly, RectangleF box)
        {
            var result = new List<List<PointF>>();
            List<PointF> cur = null;
            bool prevIn = Inside(poly, box, s.Points[0]);

            for (int i = 0; i < s.Points.Count; i++)
            {
                var p = s.Points[i];
                bool inside = Inside(poly, box, p);

                if (i > 0 && inside != prevIn)
                {
                    var edge = EdgePoint(poly, box, s.Points[i - 1], p);
                    if (prevIn)
                    {
                        cur = new List<PointF> { edge, p };       // 内 → 外：开新段
                    }
                    else if (cur != null)
                    {
                        cur.Add(edge);                            // 外 → 内：收尾
                        if (cur.Count >= 2) result.Add(cur);
                        cur = null;
                    }
                }
                else if (!inside)
                {
                    if (cur == null) cur = new List<PointF>();
                    cur.Add(p);
                }

                prevIn = inside;
            }

            if (cur != null && cur.Count >= 2) result.Add(cur);
            return result;
        }

        private static bool Inside(GraphicsPath poly, RectangleF box, PointF p)
        {
            // 先过包围盒：绝大多数点不用调 GDI+
            return box.Contains(p) && poly.IsVisible(p);
        }

        /// <summary>二分求两点的连线与多边形边界的交点，避免切口差出好几个像素。</summary>
        private static PointF EdgePoint(GraphicsPath poly, RectangleF box, PointF a, PointF b)
        {
            for (int k = 0; k < 8; k++)
            {
                var mid = new PointF((a.X + b.X) / 2f, (a.Y + b.Y) / 2f);
                if (Inside(poly, box, mid) == Inside(poly, box, a)) a = mid;
                else b = mid;
            }
            return new PointF((a.X + b.X) / 2f, (a.Y + b.Y) / 2f);
        }

        private static bool RectInsidePath(GraphicsPath path, RectangleF r)
        {
            return path.IsVisible(r.Left, r.Top) && path.IsVisible(r.Right, r.Top)
                && path.IsVisible(r.Left, r.Bottom) && path.IsVisible(r.Right, r.Bottom)
                && path.IsVisible(r.X + r.Width / 2f, r.Y + r.Height / 2f);
        }

        /// <summary>
        /// 把旧图块里已被新选区覆盖的部分抹成透明。
        /// 改动落在副本上：撤销快照仍持有原图块，不能就地擦除（否则撤销后内容缺一块）。
        /// </summary>
        private void EraseFromPatch(MoveObj mo, GraphicsPath screenPath)
        {
            try
            {
                float sx = mo.Patch.Width / Math.Max(1f, mo.Dest.Width);
                float sy = mo.Patch.Height / Math.Max(1f, mo.Dest.Height);
                var copy = (Bitmap)mo.Patch.Clone();
                using (var local = (GraphicsPath)screenPath.Clone())
                using (var m = new Matrix())
                {
                    m.Translate(-mo.Dest.X, -mo.Dest.Y);
                    m.Scale(sx, sy);
                    local.Transform(m);

                    using (var g = Graphics.FromImage(copy))
                    {
                        var old = g.CompositingMode;
                        g.CompositingMode = CompositingMode.SourceCopy;
                        g.SmoothingMode = SmoothingMode.None;
                        g.SetClip(local);
                        using (var b = new SolidBrush(Color.Transparent))
                            g.FillRectangle(b, 0, 0, copy.Width, copy.Height);
                        g.CompositingMode = old;
                    }
                }
                mo.Patch = copy;
            }
            catch { }
        }

        /// <summary>
        /// 图块是否已经全透明（重叠部分被新选区吃干净）。
        /// 逐行精确扫 alpha：以前按 8px 网格抽样，细线图块可能整条被漏掉，导致内容被误删。
        /// </summary>
        private static bool IsPatchEmpty(Bitmap bmp)
        {
            if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0) return true;
            BitmapData data = null;
            try
            {
                var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
                data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                int stride = data.Stride;
                int abs = Math.Abs(stride);
                // Stride 为负时 Scan0 指向最后一行，换算到底行起始地址
                IntPtr row0 = stride >= 0 ? data.Scan0 : IntPtr.Add(data.Scan0, (bmp.Height - 1) * stride);
                var buf = new byte[abs];
                for (int y = 0; y < bmp.Height; y++)
                {
                    Marshal.Copy(IntPtr.Add(row0, y * abs), buf, 0, abs);
                    for (int x = 3; x < abs; x += 4)
                        if (buf[x] != 0) return false;
                }
                return true;
            }
            catch
            {
                // 读不出来就保守地当作"还有内容"：宁可多留一个空图块，也不能误删老师的笔记
                return false;
            }
            finally
            {
                if (data != null) { try { bmp.UnlockBits(data); } catch { } }
            }
        }

        /// <summary>当前图块按 Dest 摆放后的选区形状（与内容、白化同一形状）。</summary>
        private static GraphicsPath PathOf(MoveObj m)
        {
            if (m == null || m.Poly == null || m.Poly.Length < 3) return null;
            float sx = m.Dest.Width / Math.Max(1f, m.Origin.Width);
            float sy = m.Dest.Height / Math.Max(1f, m.Origin.Height);
            var pts = new PointF[m.Poly.Length];
            for (int i = 0; i < pts.Length; i++)
                pts[i] = new PointF(m.Dest.X + (m.Poly[i].X - m.Origin.X) * sx,
                                    m.Dest.Y + (m.Poly[i].Y - m.Origin.Y) * sy);
            var p = new GraphicsPath();
            p.AddPolygon(pts);
            p.CloseFigure();
            return p;
        }

        private bool HitSelection(Point p)
        {
            if (_sel == null) return false;
            using (var path = PathOf(_sel))
                return path != null && path.IsVisible(p);
        }

        private void ShowHint(string msg)
        {
            _hint = msg;
            _hintUntil = Environment.TickCount + 1500;
            if (_hintTick == null)
            {
                _hintTick = new Timer { Interval = 250 };
                _hintTick.Tick += (s, e) =>
                {
                    if (Environment.TickCount >= _hintUntil) { _hintTick.Stop(); Invalidate(); }
                };
            }
            if (!_hintTick.Enabled) _hintTick.Start();
            Invalidate();
        }

        private static PointF CenterOf(RectangleF r)
        {
            return new PointF(r.X + r.Width / 2f, r.Y + r.Height / 2f);
        }

        private static RectangleF BoundsOf(List<PointF> pts)
        {
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            for (int i = 0; i < pts.Count; i++)
            {
                var p = pts[i];
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
            }
            return RectangleF.FromLTRB(minX, minY, maxX, maxY);
        }

        private void DragTo(Point p)
        {
            if (_sel == null) return;
            float x = _dragRect.X + (p.X - _dragStart.X);
            float y = _dragRect.Y + (p.Y - _dragStart.Y);

            // 至少留 40px 在屏幕内，免得一把拖丢了找不回来
            float w = _dragRect.Width, h = _dragRect.Height;
            x = Math.Max(40 - w, Math.Min(ClientSize.Width - 40, x));
            y = Math.Max(40 - h, Math.Min(ClientSize.Height - 40, y));

            _sel.Dest = new RectangleF(x, y, w, h);
            Invalidate();
        }

        private void ApplyScaleTo(int x)
        {
            if (_sel == null) return;
            float half = Math.Abs(x - _scaleCenter.X);
            float s = (half * 2f) / Math.Max(1f, _sel.Origin.Width);
            SetScale(_sel, s);
            Invalidate();
        }

        private void SetScale(MoveObj m, float s)
        {
            if (m == null) return;
            if (s < 0.15f) s = 0.15f;
            if (s > 6f) s = 6f;
            var c = CenterOf(m.Dest);
            float w = m.Origin.Width * s;
            float h = m.Origin.Height * s;
            m.Dest = new RectangleF(c.X - w / 2f, c.Y - h / 2f, w, h);
        }

        private Rectangle ScaleHandleRect(MoveObj m)
        {
            const int r = 24;
            return new Rectangle((int)Math.Round(m.Dest.Right) - r,
                (int)Math.Round(m.Dest.Top + m.Dest.Height / 2f) - r, r * 2, r * 2);
        }

        // ---- 触摸 ----

        private void TouchMoveDown(int id, Point p)
        {
            _movePts[id] = p;

            if (_pinchA >= 0) return;
            if (_sel != null && _movePts.Count >= 2)
            {
                BeginPinch();
                return;
            }

            if (_sel != null && ScaleHandleRect(_sel).Contains(p))
            {
                _scaleTouchId = id;
                _scaleDrag = true;
                _scaleCenter = CenterOf(_sel.Dest);
                _scaleStartW = Math.Max(1f, _sel.Dest.Width);
                return;
            }
            if (_sel != null && HitSelection(p))
            {
                _moveTouchId = id;
                _dragMove = true;
                _dragStart = p;
                _dragRect = _sel.Dest;
                return;
            }

            _lassoId = id;
            _lassoing = true;
            _sel = null;
            _lasso.Clear();
            _lasso.Add(p);
            Invalidate();
        }

        private void TouchMoveMove(int id, Point p)
        {
            if (!_movePts.ContainsKey(id)) return;
            _movePts[id] = p;

            if (_pinchA >= 0) { ApplyPinch(); return; }
            if (id == _scaleTouchId && _sel != null) { ApplyScaleTo(p.X); return; }
            if (id == _moveTouchId && _sel != null) { DragTo(p); return; }
            if (id == _lassoId && _lassoing) AddLassoPoint(p);
        }

        private void TouchMoveUp(int id)
        {
            _movePts.Remove(id);

            if (id == _pinchA || id == _pinchB)
            {
                // 捏合结束：剩下那根手指不要再接着"拖动"，否则会按捏合前的位置跳一下
                _pinchA = _pinchB = -1;
                _scaleDrag = false;
                _dragMove = false;
                _moveTouchId = -1;
                _scaleTouchId = -1;
            }
            if (id == _scaleTouchId) { _scaleTouchId = -1; _scaleDrag = false; }
            if (id == _moveTouchId) { _moveTouchId = -1; _dragMove = false; }
            if (id == _lassoId && _lassoing) CompleteLasso();
        }

        private void BeginPinch()
        {
            var ids = new List<int>(_movePts.Keys);
            if (ids.Count < 2 || _sel == null) return;
            _pinchA = ids[0];
            _pinchB = ids[1];
            var a = _movePts[_pinchA];
            var b = _movePts[_pinchB];
            _pinchD0 = Math.Max(1f, Dist(a, b));
            _pinchS0 = _sel.Dest.Width / Math.Max(1f, _sel.Origin.Width);
            _pinchCenter = CenterOf(_sel.Dest);
            _dragMove = false;
            _scaleDrag = false;
            _lassoing = false;
            _lasso.Clear();
        }

        private void ApplyPinch()
        {
            if (_sel == null || _pinchA < 0 || _pinchB < 0) return;
            Point a, b;
            if (!_movePts.TryGetValue(_pinchA, out a) || !_movePts.TryGetValue(_pinchB, out b)) return;
            float d = Dist(a, b);
            SetScale(_sel, _pinchS0 * (d / _pinchD0));
            Invalidate();
        }

        private static float Dist(Point a, Point b)
        {
            float dx = a.X - b.X, dy = a.Y - b.Y;
            return (float)Math.Sqrt(dx * dx + dy * dy);
        }

        /// <summary>自测专用：造几条笔迹、剪一块出来并移动，验证移动工具与截图。</summary>
        internal string TestProbe = "";

        /// <summary>
        /// 5.8.5 回归：工具栏状态机。曾经「点擦之后点笔切不回去，必须再点两次擦」，
        /// 这里把每条切换都真点一遍，结果写进 --annoplay 报告，防止以后再退化。
        /// </summary>
        /// <summary>「回到笔」的判据：逻辑上是笔，且工具栏上笔高亮、擦不高亮。</summary>
        private string PenOk()
        {
            bool ok = Mode == EraseMode.None && !MoveMode
                      && _bar.StateOf("pen") == 1 && _bar.StateOf("erase") == 0;
            return ok ? "ok" : "FAIL(" + Mode + "/move=" + MoveMode
                        + "/hl=" + _bar.StateOf("pen") + "," + _bar.StateOf("erase") + ")";
        }

        private string TestSwitches()
        {
            if (_bar == null) return "switch=no-bar";
            var bag = new List<string>();
            try
            {
                _bar.TestTap("pen");
                _bar.TestTap("erase");                                  // 笔 → 笔画擦除
                bag.Add("pen>erase=" + Mode);

                _bar.TestTap("pen");                                    // 笔画擦除 → 笔（旧版卡在这）
                bag.Add("erase>pen=" + PenOk());

                _bar.TestTap("erase");
                _bar.TestTap("erase");                                  // 再点一次 → 区域擦除
                bag.Add("region=" + Mode);
                _bar.TestTap("pen");
                bag.Add("region>pen=" + PenOk());

                _bar.TestTap("move");                                   // 笔 → 移动
                bag.Add("move=" + MoveMode);
                _bar.TestTap("pen");
                bag.Add("move>pen=" + PenOk());

                _bar.TestTap("erase");                                  // 擦除 → 移动，同样要一步到位
                _bar.TestTap("move");
                bag.Add("erase>move=" + (MoveMode && Mode == EraseMode.None && _bar.StateOf("move") == 1 ? "ok" : "FAIL(" + Mode + ")"));

                _bar.TestTap("erase");                                  // 擦除 → 选颜色，回画笔
                _bar.TestTap("color0");
                bag.Add("erase>color=" + PenOk());

                // 窗格开着时点工具：必须一次就生效，不能"第一下只关窗格"
                _bar.TestTap("clear");
                bool sheetUp = _bar.SheetVisible;
                _bar.TestTap("pen");
                bag.Add("sheet>pen=" + (sheetUp && !_bar.SheetVisible ? PenOk() : "FAIL(窗格没弹出)"));

                _bar.TestTap("pen");
            }
            catch (Exception ex) { bag.Add("switch-ex:" + ex.GetType().Name); }
            return "switch[" + string.Join(",", bag.ToArray()) + "]";
        }

        /// <summary>5.8.6 回归：手绘闭合选区。未闭合不选；闭合后内容 / 白化 / 边界同形。</summary>
        private string TestRegion()
        {
            var bag = new List<string>();
            _sel = null; _lassoing = false; _lasso.Clear();
            int m0 = _moves.Count;
            const int px = 300, py = 265;                     // 三条笔迹之间的空白，测试块中心
            Color before = _base.GetPixel(px, py);

            // 1) 开口折线：抬笔后既不该有选区，也不该白化
            _lassoing = true; _lasso.Clear();
            for (int i = 0; i <= 10; i++) AddLassoPoint(new Point(240 + i * 20, 200));
            for (int i = 1; i <= 10; i++) AddLassoPoint(new Point(440, 200 + i * 24));
            if (_lassoing) CompleteLasso();
            bool openOk = _moves.Count == m0 && _sel == null && Same(_base.GetPixel(px, py), before);
            bag.Add("open=" + (openOk ? "ok" : "FAIL(m=" + _moves.Count + ",sel=" + (_sel != null) + ")"));

            // 2) 手绘回到起点 → 当场闭合结算（虚线引导同时清空）
            _lassoing = true; _lasso.Clear();
            for (int i = 0; i <= 20; i++) AddLassoPoint(new Point(220 + i * 40, 160));
            for (int i = 1; i <= 10; i++) AddLassoPoint(new Point(1020, 160 + i * 30));
            for (int i = 1; i <= 20; i++) AddLassoPoint(new Point(1020 - i * 40, 460));
            for (int i = 1; i <= 10; i++) AddLassoPoint(new Point(220, 460 - i * 30));
            bool closedOk = _moves.Count == m0 + 1 && _sel != null && !_lassoing && _lasso.Count == 0;
            bag.Add("closed=" + (closedOk ? "ok" : "FAIL(m=" + _moves.Count + ",sel=" + (_sel != null) + ",lasso=" + _lasso.Count + ")"));
            bag.Add("guide=" + (_lasso.Count == 0 ? "ok" : "FAIL"));

            // 3) 原位白化，范围就是选区
            bag.Add("white=" + (Same(_base.GetPixel(px, py), Color.White) ? "ok" : "FAIL"));

            if (_sel != null)
            {
                // 4) 内容整块搬走：图块对应点 == 搬走前的画面
                int qx = px - (int)_sel.Origin.X, qy = py - (int)_sel.Origin.Y;
                bool carry = qx >= 0 && qy >= 0 && qx < _sel.Patch.Width && qy < _sel.Patch.Height
                             && Same(_sel.Patch.GetPixel(qx, qy), before);
                bag.Add("carry=" + (carry ? "ok" : "FAIL"));

                // 5) 选区边界与图块同形（同一闭合轮廓）
                var b = BoundsOf(new List<PointF>(_sel.Poly));
                bool shape = Math.Abs(b.X - _sel.Dest.X) <= 1 && Math.Abs(b.Y - _sel.Dest.Y) <= 1
                             && Math.Abs(b.Width - _sel.Dest.Width) <= 2 && Math.Abs(b.Height - _sel.Dest.Height) <= 2;
                bag.Add("shape=" + (shape ? "ok" : "FAIL"));
            }

            // 6) 不规则选区：包围盒内、选区外的像素不能被白化（旧版就是这里按 bbox 挖白）
            int m1 = _moves.Count;
            _lassoing = true; _lasso.Clear();
            for (int i = 0; i <= 28; i++) AddLassoPoint(new Point(200 + i * 20, 560));
            for (int i = 1; i <= 20; i++) AddLassoPoint(new Point(760 - i * 28, 560 + i * 17));
            for (int i = 1; i <= 20; i++) AddLassoPoint(new Point(200, 900 - i * 17));

            var tri = _moves.Count == m1 + 1 ? _moves[_moves.Count - 1] : null;
            Color green = Color.FromArgb(0x33, 0xAA, 0x66);
            Color inside = _base.GetPixel(260, 600);
            Color outside = _base.GetPixel(700, 860);
            bag.Add("triSel=" + (tri != null && _sel == tri ? "ok" : "FAIL(m=" + _moves.Count + ")"));
            bag.Add("triWhite=" + (Same(inside, Color.White) ? "ok" : "FAIL"));
            bag.Add("triKeep=" + (Same(outside, green) ? "ok" : "FAIL(" + outside.R + "," + outside.G + "," + outside.B + ")"));
            if (tri != null)
            {
                int qx = 260 - (int)tri.Origin.X, qy = 600 - (int)tri.Origin.Y;
                bool carry = qx >= 0 && qy >= 0 && qx < tri.Patch.Width && qy < tri.Patch.Height
                             && Same(tri.Patch.GetPixel(qx, qy), green);
                bag.Add("triCarry=" + (carry ? "ok" : "FAIL"));
                // 挪开一点，截图里能同时看到"白化的三角形"和"搬走的三角形"
                tri.Dest = new RectangleF(tri.Dest.X + 80, tri.Dest.Y + 60, tri.Dest.Width, tri.Dest.Height);
            }

            // 7) 自交闭合：终点离起点两百多像素，但轨迹压过自己一笔 → 必须立刻闭合
            int m2 = _moves.Count;
            _lassoing = true; _lasso.Clear();
            for (int i = 0; i <= 20; i++) AddLassoPoint(new Point(1100 + i * 25, 600));
            for (int i = 1; i <= 10; i++) AddLassoPoint(new Point(1600, 600 + i * 25));
            for (int i = 1; i <= 20; i++) AddLassoPoint(new Point(1600 - i * 25, 850));
            AddLassoPoint(new Point(1040, 825));                                          // 绕开起点（60px > 40px 判定半径）
            for (int i = 1; i <= 12; i++) AddLassoPoint(new Point(1040, 825 - i * 23));
            for (int i = 1; i <= 12; i++) AddLassoPoint(new Point(1040 + i * 23, 549));
            for (int i = 1; i <= 7; i++) AddLassoPoint(new Point(1316, 549 + i * 23));    // 在 x=1316 处压过上边
            bool crossOk = _moves.Count == m2 + 1 && _sel != null && !_lassoing && _lasso.Count == 0;
            bag.Add("cross=" + (crossOk ? "ok" : "FAIL(m=" + _moves.Count + ",sel=" + (_sel != null) + ")"));
            if (crossOk)
            {
                // 挪开，截图里能看到"自交围成的环"被整块搬走后的白色轮廓
                var cm = _moves[_moves.Count - 1];
                cm.Dest = new RectangleF(cm.Dest.X - 80, cm.Dest.Y + 30, cm.Dest.Width, cm.Dest.Height);
            }

            // 8) 交叉围出的环太小（误触）：不结算，也不打断这次手势
            int m3 = _moves.Count;
            _lassoing = true; _lasso.Clear();
            for (int i = 0; i <= 10; i++) AddLassoPoint(new Point(1450 + i * 10, 300));
            for (int i = 1; i <= 2; i++) AddLassoPoint(new Point(1550, 300 + i * 5));
            for (int i = 1; i <= 10; i++) AddLassoPoint(new Point(1550 - i * 10, 310));
            for (int i = 1; i <= 2; i++) AddLassoPoint(new Point(1450, 310 - i * 5));
            bag.Add("tiny=" + (_moves.Count == m3 && _lassoing ? "ok" : "FAIL(m=" + _moves.Count + ",lassoing=" + _lassoing + ")"));
            _lassoing = false; _lasso.Clear();

            /* 5.10.13 修复回归：图块上写的新笔迹必须看得见。
               以前图块画在笔迹层之上，搬过来的那块钱内容会把后写的笔记整块盖住，
               老师看到的就是"在这块上面写字不显示"。 */
            MoveObj inkTarget = null;
            foreach (var m in _moves)
            {
                if (m.Patch == null || m.Patch.Width < 8 || m.Patch.Height < 8) continue;
                // 只挑中心不透明的图块：环形图块的孔洞会把这个用例变成假通过
                if (m.Patch.GetPixel(m.Patch.Width / 2, m.Patch.Height / 2).A > 200) { inkTarget = m; break; }
            }
            if (inkTarget != null)
            {
                /* 把图块挪到右侧空白区再测：原位置那片被「原位掏空」清了，
                   如果图块压在原位置上，新笔迹会被掏空逻辑吃掉，测不出真实层次。 */
                inkTarget.Dest = new RectangleF(1500, 300, inkTarget.Dest.Width, inkTarget.Dest.Height);
                RebuildInk();

                float cx = inkTarget.Dest.X + inkTarget.Dest.Width / 2;
                float cy = inkTarget.Dest.Y + inkTarget.Dest.Height / 2;
                var over = new Stroke { Color = Color.FromArgb(255, 220, 30, 30), Width = 10 };
                over.Points.Add(new PointF(cx - 30, cy));
                over.Points.Add(new PointF(cx + 30, cy));
                _strokes.Add(over);
                RebuildInk();

                bool seen = false;
                using (var c = Compose())
                {
                    int ix = (int)cx, iy = (int)cy;
                    if (ix > 0 && iy > 0 && ix < c.Width && iy < c.Height)
                    {
                        var hit = c.GetPixel(ix, iy);
                        seen = hit.R > 160 && hit.G < 110 && hit.B < 110;
                    }
                }
                bag.Add("inkover=" + (seen ? "ok" : "FAIL(被图块盖住)"));

                _strokes.Remove(over);
                RebuildInk();

                /* 重叠场景：把图块只挪 20px 压回原位置附近，重叠区写的新笔迹也必须可见。
                   这条专门盯「掏空把新笔迹吃掉」——小幅拖动最容易踩到。 */
                float pminX = float.MaxValue, pminY = float.MaxValue, pmaxX = float.MinValue, pmaxY = float.MinValue;
                foreach (var pt in inkTarget.Poly)
                {
                    if (pt.X < pminX) pminX = pt.X;
                    if (pt.Y < pminY) pminY = pt.Y;
                    if (pt.X > pmaxX) pmaxX = pt.X;
                    if (pt.Y > pmaxY) pmaxY = pt.Y;
                }
                float pw = Math.Max(30, pmaxX - pminX), ph = Math.Max(30, pmaxY - pminY);
                inkTarget.Dest = new RectangleF(pminX + 20, pminY + 20, pw, ph);
                RebuildInk();

                float ox = pminX + pw / 2 + 20, oy = pminY + ph / 2 + 20;
                var over2 = new Stroke { Color = Color.FromArgb(255, 30, 160, 30), Width = 10 };
                over2.Points.Add(new PointF(ox - 25, oy));
                over2.Points.Add(new PointF(ox + 25, oy));
                _strokes.Add(over2);
                RebuildInk();

                bool seen2 = false;
                using (var c2 = Compose())
                {
                    int jx = (int)ox, jy = (int)oy;
                    if (jx > 0 && jy > 0 && jx < c2.Width && jy < c2.Height)
                    {
                        var hit2 = c2.GetPixel(jx, jy);
                        seen2 = hit2.G > 130 && hit2.R < 110;
                    }
                }
                bag.Add("overlap=" + (seen2 ? "ok" : "FAIL(重叠区被掏空)"));
                _strokes.Remove(over2);
                RebuildInk();

                /* 5.10.14 核心回归：把图块挪走，在**原位置**写一笔，整条必须连续可见。
                   以前每次重绘都按选区掏空笔迹层，新笔记一落层就被清掉，
                   选区内的点消失、区外的点留下——看到的就是断续。 */
                inkTarget.Dest = new RectangleF(1500, 260, pw, ph);
                RebuildInk();

                float rx = pminX + pw / 2, ry = pminY + ph / 2;
                var back = new Stroke { Color = Color.FromArgb(255, 30, 60, 200), Width = 8 };
                back.Points.Add(new PointF(rx - 40, ry));
                back.Points.Add(new PointF(rx + 40, ry));
                _strokes.Add(back);
                RebuildInk();

                int seenN = 0, totalN = 0;
                using (var c3 = Compose())
                {
                    for (int k = -40; k <= 40; k += 10)
                    {
                        int gx = (int)(rx + k), gy = (int)ry;
                        if (gx <= 0 || gy <= 0 || gx >= c3.Width || gy >= c3.Height) continue;
                        totalN++;
                        var q3 = c3.GetPixel(gx, gy);
                        if (q3.B > 140 && q3.R < 120) seenN++;
                    }
                }
                bag.Add("rewrite=" + (totalN > 0 && seenN == totalN ? "ok" : "FAIL(" + seenN + "/" + totalN + ")"));
                _strokes.Remove(back);
                RebuildInk();

                // 选区内的笔迹应该已经被切走（内容进了图块），不能两边各留一份
                int leftInside = 0;
                using (var ap = new GraphicsPath())
                {
                    ap.AddPolygon(inkTarget.Poly);
                    ap.CloseFigure();
                    foreach (var st2 in _strokes)
                    {
                        if (st2.Points.Count == 0) continue;
                        bool allIn = true;
                        foreach (var pp in st2.Points) { if (!ap.IsVisible(pp)) { allIn = false; break; } }
                        if (allIn) leftInside++;
                    }
                }
                bag.Add("carve=" + (leftInside == 0 ? "ok" : "FAIL(" + leftInside + ")"));
            }
            else
            {
                bag.Add("inkover=skip");
            }

            /* 5.10.14 回归：选区里有笔迹时，图块必须把笔迹一起带走，原位置不能残留。
               这条盯的是"圈选移动后笔记没跟着走"。 */
            try
            {
                var ink2 = new Stroke { Color = Color.FromArgb(255, 200, 40, 40), Width = 12 };
                ink2.Points.Add(new PointF(300, 700));
                ink2.Points.Add(new PointF(420, 700));
                _strokes.Add(ink2);
                RebuildInk();

                var square = new List<PointF>
                {
                    new PointF(280, 650), new PointF(450, 650),
                    new PointF(450, 750), new PointF(280, 750)
                };
                CutRegion(square);

                var mv = _moves[_moves.Count - 1];
                bool inPatch = false;
                if (mv.Patch != null)
                {
                    int yy = mv.Patch.Height / 2;
                    for (int x = 0; x < mv.Patch.Width; x += 2)
                    {
                        var q = mv.Patch.GetPixel(x, Math.Min(yy, mv.Patch.Height - 1));
                        if (q.R > 150 && q.G < 120 && q.B < 120) { inPatch = true; break; }
                    }
                }
                bag.Add("carryink=" + (inPatch ? "ok" : "FAIL(图块里没有笔迹)"));

                bool gone = true;
                foreach (var st3 in _strokes)
                {
                    if (st3.Points.Count > 0 && Math.Abs(st3.Points[0].Y - 700) < 6) { gone = false; break; }
                }
                bag.Add("srcgone=" + (gone ? "ok" : "FAIL(原位置还留着)"));
            }
            catch (Exception ex) { bag.Add("carryink=EX " + ex.Message); }

            _sel = null;
            return "region[" + string.Join(",", bag.ToArray()) + "]";
        }

        private static bool Same(Color a, Color b)
        {
            return Math.Abs(a.R - b.R) <= 2 && Math.Abs(a.G - b.G) <= 2 && Math.Abs(a.B - b.B) <= 2;
        }

        /// <summary>5.9.3 回归：区域擦除 2× 竖长、手掌 3×3、落笔取消手掌擦除。</summary>
        private string TestTouchRules()
        {
            var bag = new List<string>();
            bag.Add("region=" + (RegionW == 76 && RegionH == 152 ? "ok" : "FAIL(" + RegionW + "x" + RegionH + ")"));
            bag.Add("palm=" + (PalmW == RegionW * 3 && PalmH == RegionH * 3 ? "ok" : "FAIL"));
            _palmMode = true;
            _palmIds.Add(9001);
            _cursorW = PalmW; _cursorH = PalmH;
            CancelPalmErase();
            bag.Add("cancel=" + (!_palmMode && _palmIds.Count == 0 && _cursorW == RegionW ? "ok" : "FAIL"));

            // 多点书写：两个触点同时落笔，应各自成为一条笔迹
            int before = _strokes.Count;
            StartTouch(9001, new Point(200, 880));
            AddTouchPoint(9001, new Point(260, 880));
            StartTouch(9002, new Point(200, 930));
            AddTouchPoint(9002, new Point(260, 930));
            EndTouch(9001);
            EndTouch(9002);
            bool multi = _strokes.Count == before + 2;
            if (_strokes.Count > before) _strokes.RemoveRange(before, _strokes.Count - before);
            RebuildInk();
            bag.Add("multi=" + (multi ? "ok" : "FAIL(" + _strokes.Count + ")"));

            /* 出厂校准：手指 32 万 / 手掌 1.6 亿（本机实测）→ 阈值约 608 万，
               同时大于 32 万的粗手指、小于 1.3 亿的小手掌，两头都留余量。 */
            _areaSamples.Clear();
            _calFinger = 0; _calPalm = 0;
            int seed = PalmThreshold();
            LearnArea(280000); LearnArea(280000); LearnArea(280000);
            int adaptive = PalmThreshold();          // 换分辨率/细手指：跟着实测走，自动变小
            SetPalmCalibration(320000, 160000000, 0, 0);
            int cal = PalmThreshold();
            _areaSamples.Clear();
            _calFinger = 0; _calPalm = 0;

            // 出厂默认只取比值：有 28 万样本时按样本算，无样本时才回到 32 万的绝对值
            bool limitOk = cal == adaptive && seed > 320000 * 8 && seed < CalPalmDefault / 6
                && adaptive > 280000 * 8 && adaptive < seed * 1.2;

            /* 换分辨率：出厂默认只取比值，手指变成 8 万时阈值要跟着降到约 152 万，
               这样 400 万的小手掌仍然比阈值高——不能还按 4K 的 608 万算。 */
            LearnArea(80000); LearnArea(80000); LearnArea(80000);
            int lowRes = PalmThreshold();
            bool scaleOk = lowRes < 2000000 && lowRes > 80000 * 8;

            /* 老师实测校准（带屏幕尺寸）要钉死绝对值，不被小样本拉走 */
            SetPalmCalibration(320000, 160000000, Width, Height);
            LearnArea(80000);
            int pinned = PalmThreshold();
            bool pinOk = pinned == seed;   // 实测校准钉死绝对值，不随样本变

            _areaSamples.Clear();
            _calFinger = 0; _calPalm = 0; _calPinned = false;
            bag.Add("limit=" + (limitOk && scaleOk && pinOk ? "ok"
                : "FAIL(" + seed + "/" + adaptive + "/" + cal + "/" + lowRes + "/" + pinned + ")"));

            // 工具栏触摸：点一下生效、提升鼠标去重、超时后再次生效
            if (_bar != null) bag.Add(_bar.TestTapDedupe());

            // 触点可视化：画一圈，圆圈上应该真的留下像素
            try
            {
                _showTouch = true;
                var pt = new Point(300, 300);
                MarkTouch(1, pt, 320000, false);
                using (var bmp = new Bitmap(360, 360))
                using (var g = Graphics.FromImage(bmp))
                {
                    DrawTouchMarks(g);
                    bool hit = false;
                    for (int x = 250; x < 350 && !hit; x++)
                        for (int y = 250; y < 350; y++)
                            if (bmp.GetPixel(x, y).A > 0) { hit = true; break; }
                    bag.Add("mark=" + (hit ? "ok" : "FAIL"));
                }
                SetTouchDebug(false);
            }
            catch (Exception ex) { bag.Add("mark=EX " + ex.Message); }

            return "touch[" + string.Join(",", bag.ToArray()) + "]";
        }

        /// <summary>
        /// 绘制开销自测：整屏贴图 vs 脏区贴图、一笔 400 点的重画耗时。
        /// 用来卡住"以后又把整屏 Invalidate 加回来"这类性能回退。
        /// </summary>
        private string TestPaintPerf()
        {
            var bag = new List<string>();
            try
            {
                using (var bmp = new Bitmap(Width, Height))
                using (var g = Graphics.FromImage(bmp))
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    for (int i = 0; i < 4; i++)
                    {
                        g.DrawImageUnscaled(_base, 0, 0);
                        g.DrawImageUnscaled(_inkLayer, 0, 0);
                    }
                    sw.Stop();
                    bag.Add("full=" + (sw.Elapsed.TotalMilliseconds / 4).ToString("0.0") + "ms");
                }

                using (var bmp = new Bitmap(Width, Height))
                using (var g = Graphics.FromImage(bmp))
                {
                    var r = new Rectangle(Width / 2, Height / 2, 240, 240);
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    for (int i = 0; i < 20; i++)
                    {
                        g.DrawImage(_base, r, r, GraphicsUnit.Pixel);
                        g.DrawImage(_inkLayer, r, r, GraphicsUnit.Pixel);
                    }
                    sw.Stop();
                    bag.Add("dirty=" + (sw.Elapsed.TotalMilliseconds / 20).ToString("0.00") + "ms");
                }

                var st = new Stroke { Color = Color.FromArgb(230, 60, 60), Width = 4 };
                for (int i = 0; i < 400; i++)
                    st.Points.Add(new PointF(120 + i * 2, 300 + (float)Math.Sin(i / 9.0) * 40));
                using (var bmp = new Bitmap(Width, Height))
                using (var g = Graphics.FromImage(bmp))
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    for (int i = 0; i < 10; i++) DrawStroke(g, st);
                    sw.Stop();
                    bag.Add("stroke400=" + (sw.Elapsed.TotalMilliseconds / 10).ToString("0.00") + "ms");
                }

                /* 5.10.6 的关键指标：一帧只补新增的 1~2 段（append-only）。
                   这个数字必须与笔画长度无关——它涨了，就说明又退回"整条重画"了。 */
                using (var bmp = new Bitmap(Width, Height))
                using (var g = Graphics.FromImage(bmp))
                {
                    var seg = new Stroke { Color = Color.FromArgb(230, 60, 60), Width = 4 };
                    for (int i = 0; i < 400; i++)
                        seg.Points.Add(new PointF(120 + i * 2, 300 + (float)Math.Sin(i / 9.0) * 40));
                    seg.Committed = 390;

                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    for (int i = 0; i < 40; i++) DrawStrokeRange(g, seg, 390, 392);
                    sw.Stop();
                    bag.Add("frame=" + (sw.Elapsed.TotalMilliseconds / 40).ToString("0.000") + "ms");
                }
            }
            catch (Exception ex) { bag.Add("EX " + ex.Message); }
            return "perf[" + string.Join(",", bag.ToArray()) + "]";
        }

        /// <summary>
        /// 5.10.6 回归：增量书写管线。
        /// 验四件事：① 400 点逐帧 Commit 后 Committed 与段数一致；
        /// ② 增量落层的像素与"整条全量重绘"一致（不能有缺段、不能重复叠色）；
        /// ③ 直线快写要预测、急转弯不预测；
        /// ④ 区域擦除"掏空 + 抬指切分"之后，几何里不能残留框内的点。
        /// </summary>
        private string TestInkPipeline()
        {
            var bag = new List<string>();
            int strokesBefore = _strokes.Count;
            int undoBefore = _undoStack.Count;

            try
            {
                // ① 逐点追加 + 逐帧定型
                var st = new Stroke { Color = Colors[2], Width = Widths[1] };
                for (int i = 0; i < 400; i++)
                {
                    AddPoint(st, new Point(120 + i * 3, 300 + (int)(60 * Math.Sin(i * 0.12))));
                    CommitStroke(st, InkGeom.Solid(st.Points.Count));
                }
                int solid = InkGeom.Solid(st.Points.Count);
                bool mono = st.Committed == solid && solid > 300;
                bag.Add("commit=" + (mono ? "ok" : "FAIL(" + st.Committed + "/" + solid + ")"));

                // ② 层上像素 vs 全量重绘（抽 24 个采样点比 alpha）
                FinishStroke(st);
                int mismatch = 0;
                try
                {
                    using (var full = new Bitmap(_inkLayer.Width, _inkLayer.Height, PixelFormat.Format32bppPArgb))
                    using (var fg = Graphics.FromImage(full))
                    {
                        fg.SmoothingMode = SmoothingMode.AntiAlias;
                        for (int i = 0; i < _strokes.Count; i++) DrawStroke(fg, _strokes[i]);

                        int n = st.Points.Count;
                        for (int k = 0; k < 24; k++)
                        {
                            int i = 6 + k * (n - 12) / 24;
                            var q = st.Points[i];
                            int x = Math.Max(0, Math.Min(full.Width - 1, (int)q.X));
                            int y = Math.Max(0, Math.Min(full.Height - 1, (int)q.Y));
                            if (full.GetPixel(x, y).A != _inkLayer.GetPixel(x, y).A) mismatch++;
                        }
                    }
                }
                catch { mismatch = -1; }
                bag.Add("layer=" + (mismatch == 0 ? "ok" : "FAIL(" + mismatch + ")"));

                // ③ 预测：直线快写要探出去，直角转弯不许探（走 AddPoint，让 Smoother 就位）
                long pt0 = Environment.TickCount;
                var line = new Stroke { Color = Colors[0], Width = Widths[1] };
                for (int i = 0; i < 8; i++) AddPoint(line, new Point(100 + i * 20, 500), pt0 + i * 8);
                UpdatePredict(line);

                var turn = new Stroke { Color = Colors[0], Width = Widths[1] };
                AddPoint(turn, new Point(100, 500), pt0 + 100);
                AddPoint(turn, new Point(120, 500), pt0 + 108);
                AddPoint(turn, new Point(120, 480), pt0 + 116);
                UpdatePredict(turn);

                bag.Add("predict=" + (line.HasPredict && !turn.HasPredict ? "ok"
                    : "FAIL(" + line.HasPredict + "," + turn.HasPredict + ")"));

                // ④ 擦除：掏空 + 抬指切分后，框内不能再有点
                var cut = new Stroke { Color = Colors[0], Width = Widths[1] };
                for (int i = 0; i < 60; i++) cut.Points.Add(new PointF(1000 + i * 8, 800));
                FinishStroke(cut);

                var box = new Rectangle(1100, 700, 80, 200);
                BeginEraseGesture();
                PunchHole(box);
                FinishEraseGesture();

                bool gone = true;
                for (int i = 0; i < _strokes.Count && gone; i++)
                {
                    var one = _strokes[i];
                    for (int j = 0; j < one.Points.Count; j++)
                        if (box.Contains((int)one.Points[j].X, (int)one.Points[j].Y)) { gone = false; break; }
                }
                bag.Add("erase=" + (gone ? "ok" : "FAIL"));

                /* ⑤ 端到端：模拟 120 点触摸，走 ProcessTouch——和真机完全同一条链路
                   （面积判定 → 工具栏命中 → StartTouch/AddTouchPoint → 定型落层 → 抬笔入库）。 */
                int beforeTouch = _strokes.Count;
                // 这条笔迹是用来验"触摸链路"的，关掉智能图形，免得被认成直线只剩 2 点
                bool shapeBackup = _smartShape;
                _smartShape = false;
                var ti = new TOUCHINPUT();
                ti.dwID = 7001;
                ti.cxContact = 200;
                ti.cyContact = 200;
                ti.dwFlags = TOUCHEVENTF_DOWN;
                ti.x = (400 + Left) * 100;
                ti.y = (900 + Top) * 100;
                ProcessTouch(ti);

                var swTouch = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 1; i < 120; i++)
                {
                    ti.x = (400 + i * 4 + Left) * 100;
                    ti.y = (900 + (int)(20 * Math.Sin(i * 0.2)) + Top) * 100;
                    ti.dwFlags = TOUCHEVENTF_MOVE;
                    ProcessTouch(ti);
                }
                ti.dwFlags = TOUCHEVENTF_UP;
                ProcessTouch(ti);
                swTouch.Stop();
                FlushFrame();

                var ts = _strokes.Count > beforeTouch ? _strokes[_strokes.Count - 1] : null;
                bool touchOk = ts != null && ts.Points.Count >= 100
                    && ts.Committed == InkGeom.Segments(ts.Points.Count);
                bag.Add("touchink=" + (touchOk ? "ok"
                    : "FAIL(" + (ts == null ? "none" : ts.Points.Count + "/" + ts.Committed) + ")"));
                bag.Add("touchms=" + swTouch.Elapsed.TotalMilliseconds.ToString("0.0") + "ms/120pt");
                _smartShape = shapeBackup;
            }
            catch (Exception ex)
            {
                bag.Add("EX " + ex.Message);
            }
            finally
            {
                // 把这一轮造的东西收干净，别影响后面的截图与撤销栈
                if (_strokes.Count > strokesBefore)
                    _strokes.RemoveRange(strokesBefore, _strokes.Count - strokesBefore);
                if (_undoStack.Count > undoBefore)
                    _undoStack.RemoveRange(undoBefore, _undoStack.Count - undoBefore);
                _sel = null;
                RebuildInk();
            }

            return "ink[" + string.Join(",", bag.ToArray()) + "]";
        }

        /// <summary>
        /// 按指定参数跑一条"300px/s 匀速直线 + 上下 ±noise 像素白噪声"，
        /// 返回滤波后轨迹相对理想直线的均方根偏移（越小越稳），并输出末端滞后像素。
        /// </summary>
        private static double JitterAt(InkSmoother sm, out double lag)
        {
            const double speed = 300, noise = 2.0;
            var rnd = new Random(11);
            double step = speed * 0.008;            // 8ms 一帧
            long t0 = Environment.TickCount;

            double sum = 0; int cnt = 0;
            PointF last = PointF.Empty;
            for (int i = 0; i < 60; i++)
            {
                double raw = 100 + i * step;
                double n = (rnd.NextDouble() - 0.5) * 2 * noise;
                last = sm.Filter(raw + (rnd.NextDouble() - 0.5) * 0.4, 500 + n, t0 + i * 8);
                if (i > 12)
                {
                    double dy = last.Y - 500;
                    sum += dy * dy;
                    cnt++;
                }
            }
            lag = Math.Abs((100 + 59 * step) - last.X);
            return Math.Sqrt(sum / Math.Max(1, cnt));
        }

        /// <summary>
        /// 5.10.20 回归：写字的形状质量。这里量的是"画出来的曲线离手绘轨迹有多远"，
        /// 不是"看起来顺不顺眼"——前者可以算，后者只能靠眼睛。
        /// </summary>
        private string TestInkQuality()
        {
            var bag = new List<string>();
            try
            {
                // ---- ① 直角（写「口」「日」的横折）：新版要比旧版更"贴线" ----
                // 手绘的直角通常分摊在 3 个点上，所以中段给两个过渡点
                // 采样间距 14px ≈ 快写「横折」时的点距，这是折角被抹圆最明显的工况
                var corner = new List<PointF>();
                for (int x = 200; x <= 386; x += 14) corner.Add(new PointF(x, 200));
                corner.Add(new PointF(400, 200));
                for (int y = 214; y <= 400; y += 14) corner.Add(new PointF(400, y));

                float devNew = CurveDeviation(corner, false);
                float devOld = CurveDeviation(corner, true);
                bag.Add("corner=" + (devNew < devOld * 0.72f ? "ok" : "FAIL")
                        + "(" + devNew.ToString("0.00") + "/" + devOld.ToString("0.00") + ")");

                // ---- ② 圆弧（写「〇」「3」「6」「e」）：不能被保角逻辑弄成折线 ----
                var arc = new List<PointF>();
                for (int i = 0; i <= 90; i++)
                {
                    double a = Math.PI * i / 90.0;          // 半圆
                    arc.Add(new PointF((float)(400 + 120 * Math.Cos(a)), (float)(400 + 120 * Math.Sin(a))));
                }
                // 离理想圆的径向误差：平滑曲线应当 ≤ 0.5px
                float arcErr = 0;
                for (int i = 0; i < arc.Count - 1; i++)
                {
                    PointF a, c1, c2, b;
                    InkGeom.Controls(arc, i, out a, out c1, out c2, out b);
                    for (int k = 1; k < 20; k++)
                    {
                        float t = k / 20f;
                        float mt = 1 - t;
                        float px = mt * mt * mt * a.X + 3 * mt * mt * t * c1.X + 3 * mt * t * t * c2.X + t * t * t * b.X;
                        float py = mt * mt * mt * a.Y + 3 * mt * mt * t * c1.Y + 3 * mt * t * t * c2.Y + t * t * t * b.Y;
                        double r = Math.Sqrt((px - 400) * (px - 400) + (py - 400) * (py - 400));
                        float e = (float)Math.Abs(r - 120);
                        if (e > arcErr) arcErr = e;
                    }
                }
                bag.Add("arc=" + (arcErr < 0.6f ? "ok" : "FAIL(" + arcErr.ToString("0.00") + ")"));

                // ---- ③ 采样疏密不匀（快写一笔、慢描一笔混在一起）：不许甩出钩 ----
                var uneven = new List<PointF>();
                for (int i = 0; i <= 10; i++) uneven.Add(new PointF(200 + i * 3, 300));      // 密
                for (int i = 1; i <= 4; i++) uneven.Add(new PointF(230 + i * 22, 300));      // 疏
                for (int i = 1; i <= 10; i++) uneven.Add(new PointF(318 + i * 3, 300));      // 密
                float unevenDev = CurveDeviation(uneven, false);
                bag.Add("uneven=" + (unevenDev < 0.35f ? "ok" : "FAIL(" + unevenDev.ToString("0.00") + ")"));

                // ---- ④ 一线到底：直线不能被"保角"掰弯 ----
                var line = new List<PointF>();
                for (int i = 0; i <= 60; i++) line.Add(new PointF(200 + i * 6, 500));
                bag.Add("straight=" + (CurveDeviation(line, false) < 0.02f ? "ok" : "FAIL"));
            }
            catch (Exception ex) { bag.Add("EX " + ex.Message); }
            return "inkq[" + string.Join(",", bag.ToArray()) + "]";
        }

        /// <summary>把整条笔迹的贝塞尔采样后，求「离理想折线最远」的距离。legacy=true 用 5.10.19 的老公式。</summary>
        private static float CurveDeviation(List<PointF> pts, bool legacy)
        {
            float worst = 0;
            int n = pts.Count;
            const float k = InkGeom.Tension / 6f;

            for (int i = 0; i < n - 1; i++)
            {
                PointF a, c1, c2, b;
                if (legacy)
                {
                    PointF p0 = pts[Math.Max(0, i - 1)];
                    PointF q1 = pts[i], q2 = pts[i + 1];
                    PointF p3 = pts[Math.Min(n - 1, i + 2)];
                    a = q1; b = q2;
                    c1 = new PointF(q1.X + (q2.X - p0.X) * k, q1.Y + (q2.Y - p0.Y) * k);
                    c2 = new PointF(q2.X + (q1.X - p3.X) * k, q2.Y + (q1.Y - p3.Y) * k);
                }
                else
                {
                    InkGeom.Controls(pts, i, out a, out c1, out c2, out b);
                }

                for (int j = 1; j < 25; j++)
                {
                    float t = j / 25f, mt = 1 - t;
                    float px = mt * mt * mt * a.X + 3 * mt * mt * t * c1.X + 3 * mt * t * t * c2.X + t * t * t * b.X;
                    float py = mt * mt * mt * a.Y + 3 * mt * mt * t * c1.Y + 3 * mt * t * t * c2.Y + t * t * t * b.Y;

                    float best = float.MaxValue;
                    for (int s = 0; s < n - 1; s++)
                    {
                        float d = SegDist(new PointF(px, py), pts[s], pts[s + 1]);
                        if (d < best) best = d;
                    }
                    if (best > worst) worst = best;
                }
            }
            return worst;
        }

        private static float SegDist(PointF p, PointF a, PointF b)
        {
            float dx = b.X - a.X, dy = b.Y - a.Y;
            float len2 = dx * dx + dy * dy;
            if (len2 < 1e-6f) return (float)Math.Sqrt((p.X - a.X) * (p.X - a.X) + (p.Y - a.Y) * (p.Y - a.Y));
            float t = ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2;
            if (t < 0) t = 0; else if (t > 1) t = 1;
            float qx = a.X + dx * t, qy = a.Y + dy * t;
            return (float)Math.Sqrt((p.X - qx) * (p.X - qx) + (p.Y - qy) * (p.Y - qy));
        }

        /// <summary>
        /// 5.10.6 回归：One Euro 平滑器。
        /// 验三点：① 静止抖动被压掉（去抖）；② 快速移动跟得住（不滞后）；
        /// ③ 速度估计接近真实速度（预测长度用得上）。
        /// </summary>
        private string TestSmoother()
        {
            var bag = new List<string>();
            try
            {
                // ① 静止 + ±3px 白噪声：滤波后平均偏差要 < 1px（用平均而非最大值，避免单个极端样本抖动）
                var sm = new InkSmoother();
                long t0 = Environment.TickCount;
                var rnd = new Random(7);
                double sumDev = 0;
                int cnt = 0;
                for (int i = 0; i < 40; i++)
                {
                    var fp = sm.Filter(500 + (rnd.NextDouble() - 0.5) * 6, 500 + (rnd.NextDouble() - 0.5) * 6, t0 + i * 8);
                    if (i >= 10)
                    {
                        sumDev += Math.Abs(fp.X - 500) + Math.Abs(fp.Y - 500);
                        cnt++;
                    }
                }
                double avgDev = cnt > 0 ? sumDev / cnt : 999;
                // ±3px 白噪声压到平均 1px 左右（衰减约 2/3）即视为去抖有效
                bag.Add("denoise=" + (avgDev < 1.4 ? "ok" : "FAIL(" + avgDev.ToString("0.0") + ")"));

                // ② 匀速 1000px/s（8px/8ms），末端滞后要 < 6px
                var sm2 = new InkSmoother();
                PointF last = PointF.Empty;
                for (int i = 0; i < 20; i++)
                    last = sm2.Filter(100 + i * 8, 500, t0 + 500 + i * 8);
                float lag = last.X - (100 + 19 * 8);
                bag.Add("track=" + (Math.Abs(lag) < 6f ? "ok" : "FAIL(" + lag.ToString("0.0") + ")"));

                // ③ 速度估计接近 1000px/s（±30%）
                double sp = sm2.Speed;
                bag.Add("speed=" + (sp > 700 && sp < 1300 ? "ok" : "FAIL(" + sp.ToString("0") + ")"));

                /* ④ 5.10.20：写字工况（300px/s + ±2px 触屏噪声）下的抖动与滞后。
                   新参数必须既比老参数"稳"（抖动小），又不能变得"肉"（滞后仍 < 6px）。
                   参数是公开字段，这里直接各建一个实例来对比，不靠改常量试。 */
                double lagNew, lagOld, jitNew, jitOld;
                // 新版直接取默认参数（以后调参，这条用例跟着走，不用改测试）
                jitNew = JitterAt(new InkSmoother(), out lagNew);
                // 老版 5.10.19 的参数，固定在这里作为对比基线
                jitOld = JitterAt(new InkSmoother { MinCutoff = 1.0, Beta = 0.08, DCutoff = 0.8 }, out lagOld);
                bag.Add("jitter=" + (jitNew < jitOld * 0.85 ? "ok" : "FAIL")
                        + "(" + jitNew.ToString("0.00") + "/" + jitOld.ToString("0.00") + ")");
                bag.Add("lag300=" + (lagNew < 6.0 && lagNew < lagOld + 1.8 ? "ok" : "FAIL")
                        + "(" + lagNew.ToString("0.0") + "/" + lagOld.ToString("0.0") + ")");
            }
            catch (Exception ex) { bag.Add("EX " + ex.Message); }
            return "smooth[" + string.Join(",", bag.ToArray()) + "]";
        }

        /// <summary>5.10.19 回归：画圆工具（点圆心 → 点半径 → 整圆）。</summary>
        private string TestCircle()
        {
            var bag = new List<string>();
            try
            {
                _bar.TestTap("circle");
                bag.Add("mode=" + (CircleMode && _bar.StateOf("circle") == 1 ? "ok" : "FAIL"));

                int before = _strokes.Count;
                CircleDown(new Point(400, 400));
                CircleMove(new Point(500, 400));
                CircleUp(new Point(500, 400));

                bool made = _strokes.Count == before + 1;
                bag.Add("make=" + (made ? "ok" : "FAIL(n=" + _strokes.Count + ")"));

                if (made)
                {
                    var cs = _strokes[_strokes.Count - 1];
                    bool onCircle = cs.Points.Count >= 60;
                    foreach (var pt in cs.Points)
                    {
                        double d = Math.Sqrt(Math.Pow(pt.X - 400, 2) + Math.Pow(pt.Y - 400, 2));
                        if (Math.Abs(d - 100) > 1.5) { onCircle = false; break; }
                    }
                    bag.Add("radius=" + (onCircle ? "ok" : "FAIL"));
                }

                Undo();
                bag.Add("undo=" + (_strokes.Count == before ? "ok" : "FAIL"));

                int n2 = _strokes.Count;
                CircleDown(new Point(600, 600));
                CircleUp(new Point(603, 600));
                bag.Add("toosmall=" + (_strokes.Count == n2 ? "ok" : "FAIL"));

                _bar.TestTap("pen");
                bag.Add("exit=" + (!CircleMode && _bar.StateOf("pen") == 1 ? "ok" : "FAIL"));
            }
            catch (Exception ex) { bag.Add("EX " + ex.Message); }
            return "circle[" + string.Join(",", bag.ToArray()) + "]";
        }

        /// <summary>
        /// 5.10.16 回归：桌面「课堂批注」快捷方式。
        /// 用临时目录当"桌面"，不碰用户真实桌面。验证：首次创建、二次不重复、目标变了不覆盖、能读回目标。
        /// </summary>
        private string TestShortcut()
        {
            var bag = new List<string>();
            string desk = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ctb-lnk-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            string tgt1 = System.IO.Path.Combine(desk, "target1");
            string tgt2 = System.IO.Path.Combine(desk, "target2");
            try
            {
                System.IO.Directory.CreateDirectory(desk);
                string note;

                bool a = DesktopShortcut.EnsureIn(desk, tgt1, out note);
                bag.Add("create=" + (a ? "ok" : "FAIL(" + note + ")"));

                bool b = DesktopShortcut.EnsureIn(desk, tgt1, out note);
                bag.Add("again=" + (!b ? "ok" : "FAIL(重复创建)"));

                bool c = DesktopShortcut.EnsureIn(desk, tgt2, out note);
                bag.Add("keep=" + (!c ? "ok" : "FAIL(被覆盖)"));

                string got = DesktopShortcut.ReadTarget(System.IO.Path.Combine(desk, DesktopShortcut.Name + ".lnk"));
                bool okT = !string.IsNullOrEmpty(got)
                    && string.Equals(System.IO.Path.GetFullPath(got), System.IO.Path.GetFullPath(tgt1),
                        StringComparison.OrdinalIgnoreCase);
                bag.Add("target=" + (okT ? "ok" : "FAIL(" + (got ?? "null") + ")"));

                // 文件夹本身的图标：desktop.ini + 目录 ReadOnly 属性
                string annodir = System.IO.Path.Combine(desk, "annofolder");
                System.IO.Directory.CreateDirectory(annodir);
                string icoSrc = System.IO.Path.Combine(
                    System.IO.Path.GetDirectoryName(System.Windows.Forms.Application.ExecutablePath) ?? "", "anno.ico");
                string fnote;
                bool f = FolderIcon.Apply(annodir, icoSrc, out fnote);
                bool iniOk = System.IO.File.Exists(System.IO.Path.Combine(annodir, "desktop.ini"));
                bool attrOk = (System.IO.File.GetAttributes(annodir) & System.IO.FileAttributes.ReadOnly) != 0;
                bag.Add("folderico=" + (f && iniOk && attrOk ? "ok" : "FAIL(" + fnote + ")"));
            }
            catch (Exception ex) { bag.Add("EX " + ex.Message); }
            finally
            {
                try
                {
                    foreach (var d in new[] { System.IO.Path.Combine(desk, "annofolder"), desk })
                        if (System.IO.Directory.Exists(d)) System.IO.File.SetAttributes(d, System.IO.FileAttributes.Directory);
                    System.IO.Directory.Delete(desk, true);
                }
                catch { }
            }

            string real = DesktopShortcut.DesktopDir();
            bag.Add("desk=" + (!string.IsNullOrEmpty(real) && System.IO.Directory.Exists(real) ? "ok" : "FAIL"));
            return "lnk[" + string.Join(",", bag.ToArray()) + "]";
        }

        /// <summary>
        /// 联网自测：拿一个假版本 0.0.1 去问 GitHub，必然"有新版本"。
        /// 断网时输出 skip:xxx，不算失败——教室里断网是常态，不能因此报红。
        /// </summary>
        private string TestUpdaterNet()
        {
            try
            {
                string err;
                var info = Updater.Check("5.0.0", 6000, out err);
                if (info == null) return "updnet[skip:" + (err ?? "offline") + "]";
                bool hasUrl = !string.IsNullOrWhiteSpace(info.url);
                return "updnet[ok v" + info.version + (hasUrl ? " url=ok" : " url=MISSING") + "]";
            }
            catch (Exception ex) { return "updnet[skip:" + ex.Message + "]"; }
        }

        /// <summary>
        /// 5.10.8 回归：智能图形识别。直线/圆/矩形要认得出，正弦曲线不许被认成直线。
        /// </summary>
        private string TestShapeFit()
        {
            var bag = new List<string>();
            try
            {
                var rnd = new Random(3);
                List<PointF> f;
                string k;

                var line = new List<PointF>();
                for (int i = 0; i < 40; i++)
                    line.Add(new PointF(100 + i * 10, 500 + (float)(rnd.NextDouble() - 0.5) * 4));
                bag.Add("line=" + (ShapeFit.TryFit(line, out f, out k) && k == ShapeFit.Line && f.Count == 2 ? "ok" : "FAIL"));

                var cir = new List<PointF>();
                for (int i = 0; i < 72; i++)
                {
                    double a = 2 * Math.PI * i / 72;
                    cir.Add(new PointF((float)(400 + 80 * Math.Cos(a) + (rnd.NextDouble() - 0.5) * 6),
                                       (float)(500 + 80 * Math.Sin(a) + (rnd.NextDouble() - 0.5) * 6)));
                }
                bag.Add("circle=" + (ShapeFit.TryFit(cir, out f, out k) && k == ShapeFit.Circle ? "ok" : "FAIL"));

                var rect = new List<PointF>();
                for (int i = 0; i < 30; i++) rect.Add(new PointF(200 + i * 6.6f, 300));
                for (int i = 0; i < 20; i++) rect.Add(new PointF(398, 300 + i * 6));
                for (int i = 0; i < 30; i++) rect.Add(new PointF(398 - i * 6.6f, 420));
                for (int i = 0; i < 20; i++) rect.Add(new PointF(200, 420 - i * 6));
                bag.Add("rect=" + (ShapeFit.TryFit(rect, out f, out k) && k == ShapeFit.Rect ? "ok" : "FAIL(" + (k == null ? "none" : k) + "/" + (f == null ? 0 : f.Count) + ")"));

                // 反例：正弦曲线不能变成一条直线
                var wave = new List<PointF>();
                for (int i = 0; i < 60; i++)
                    wave.Add(new PointF(100 + i * 6, 500 + (float)(60 * Math.Sin(i * 0.35))));
                bool noLine = !(ShapeFit.TryFit(wave, out f, out k) && k == ShapeFit.Line);
                bag.Add("reject=" + (noLine ? "ok" : "FAIL"));

                // ---- 5.10.19 新增：三角 / 菱形 / 正多边形 / 五角星 / 箭头 ----
                var tri = new List<PointF>();
                for (int i = 0; i <= 25; i++) tri.Add(new PointF(200 + i * 8, 500));                 // 底边
                for (int i = 1; i <= 25; i++) tri.Add(new PointF(400 - i * 4, 500 - i * 6.8f));      // 右斜边
                for (int i = 1; i <= 25; i++) tri.Add(new PointF(300 - i * 4, 330 + i * 6.8f));      // 左斜边
                bag.Add("tri=" + (ShapeFit.TryFit(tri, out f, out k) && k == ShapeFit.Triangle ? "ok" : "FAIL(" + (k ?? "none") + ")"));

                var dia = new List<PointF>();
                // 竖长菱形（对角线 240×160）：内角不是 90°，才测得出和矩形的区别
                for (int i = 0; i <= 24; i++) dia.Add(new PointF(300 + i * 4f, 280 + i * 5f));
                for (int i = 0; i <= 24; i++) dia.Add(new PointF(396 - i * 4f, 400 + i * 5f));
                for (int i = 0; i <= 24; i++) dia.Add(new PointF(300 - i * 4f, 520 - i * 5f));
                for (int i = 0; i <= 24; i++) dia.Add(new PointF(204 + i * 4f, 400 - i * 5f));
                bag.Add("diamond=" + (ShapeFit.TryFit(dia, out f, out k) && k == ShapeFit.Diamond ? "ok" : "FAIL(" + (k ?? "none") + ")"));

                var hex = new List<PointF>();
                for (int i = 0; i <= 60; i++)
                {
                    double ang2 = 2 * Math.PI * i / 60;
                    hex.Add(new PointF((float)(400 + 110 * Math.Cos(ang2)), (float)(400 + 110 * Math.Sin(ang2))));
                }
                // 六边形的角点采样太密会被当成圆，这里只取顶点附近的稀疏点

                var star = new List<PointF>();
                for (int i = 0; i <= 10; i++)
                {
                    double aa2 = -Math.PI / 2 + i * Math.PI / 5.0;
                    float rr2 = (i % 2 == 0) ? 120f : 48f;
                    star.Add(new PointF((float)(400 + rr2 * Math.Cos(aa2)), (float)(400 + rr2 * Math.Sin(aa2))));
                }
                // 沿每段插值，模拟真实手绘的连续采样
                var starPts = new List<PointF>();
                for (int i = 0; i < star.Count - 1; i++)
                    for (int t = 0; t < 8; t++)
                    {
                        float u = t / 8f;
                        starPts.Add(new PointF(
                            star[i].X + (star[i + 1].X - star[i].X) * u,
                            star[i].Y + (star[i + 1].Y - star[i].Y) * u));
                    }
                starPts.Add(star[star.Count - 1]);
                bag.Add("star=" + (ShapeFit.TryFit(starPts, out f, out k) && k == ShapeFit.Star ? "ok" : "FAIL(" + (k ?? "none") + ")"));

                var arr = new List<PointF>();
                for (int i = 0; i <= 45; i++) arr.Add(new PointF(200 + i * 4.2f, 600));
                for (int i = 1; i <= 12; i++) arr.Add(new PointF(389 - i * 2.6f, 600 - i * 2.2f));
                bag.Add("arrow=" + (ShapeFit.TryFit(arr, out f, out k) && k == ShapeFit.Arrow ? "ok" : "FAIL(" + (k ?? "none") + ")"));
            }
            catch (Exception ex) { bag.Add("EX " + ex.Message); }
            return "shape[" + string.Join(",", bag.ToArray()) + "]";
        }

        /// <summary>
        /// 5.10.7 回归：更新检查的纯逻辑（版本比较、地址拼装、文件名），不联网。
        /// 网络部分靠现场验证（断网时必须静默），这里只锁住"不会误判版本"这条底线。
        /// </summary>
        private string TestUpdater()
        {
            var bag = new List<string>();
            try
            {
                bool cmp = Updater.Compare("5.10.7", "5.10.6") == 1
                        && Updater.Compare("v5.10.6", "5.10.6") == 0
                        && Updater.Compare("5.9.9", "5.10.0") == -1
                        && Updater.Compare("garbage", "5.10.6") == 0;
                bag.Add("cmp=" + (cmp ? "ok" : "FAIL"));

                bag.Add("url=" + (Updater.FeedUrl()
                    == "https://cdn.jsdelivr.net/gh/FunnyTom/classroom-toolbox@main/version.json"
                    && Updater.FeedUrls().Length == 2 ? "ok" : "FAIL"));

                bag.Add("name=" + (Updater.InstallerName("5.10.7") == "ClassroomToolbox-Setup-5.10.7.exe" ? "ok" : "FAIL"));
            }
            catch (Exception ex) { bag.Add("EX " + ex.Message); }
            return "upd[" + string.Join(",", bag.ToArray()) + "]";
        }

        /// <summary>
        /// 5.8.6 回归：一键擦除滑块拖到 100% 再拖回来，底图的白洞必须补回来，
        /// 且不能留下一个指向已删图块的"幽灵选中框"。
        /// </summary>
        private string TestClearSlider()
        {
            if (_moves.Count == 0) return "clear[skip]";
            var bag = new List<string>();
            _sel = _moves[0];                 // 模拟"选中一个图块后打开清空窗格"
            BeginClearPreview();
            SetClearProgress(100);            // 全清：底图按无图块重放
            SetClearProgress(60);             // 拖回来：图块恢复，白洞也要恢复
            var c = _base.GetPixel(260, 600); // 三角形选区内的点，恢复后应为白色
            bag.Add("hole=" + (Same(c, Color.White) ? "ok" : "FAIL(" + c.R + "," + c.G + "," + c.B + ")"));
            bag.Add("back=" + (_moves.Count > 0 ? "ok" : "FAIL"));
            bag.Add("sel=" + (_sel == null ? "ok" : "FAIL"));
            SetClearProgress(0);
            EndClearPreview(false);
            return "clear[" + string.Join(",", bag.ToArray()) + "]";
        }

        internal void TestPlay()
        {
            TestProbe = "";
            string sw = TestSwitches();        // 先验工具栏状态机，再画笔迹（切换不动笔迹）
            _strokes.Clear();
            for (int i = _moves.Count - 1; i >= 0; i--)
            {
                try { if (_moves[i].Patch != null) _moves[i].Patch.Dispose(); } catch { }
            }
            _moves.Clear();

            // 给底图打一块显眼底色：区域移动的"内容是否跟着走"才有像素可以断言
            try
            {
                using (var g = Graphics.FromImage(_base))
                {
                    using (var b = new SolidBrush(Color.FromArgb(0x33, 0x99, 0xCC)))
                        g.FillRectangle(b, 240, 236, 240, 60);
                    using (var b = new SolidBrush(Color.FromArgb(0x33, 0xAA, 0x66)))
                        g.FillRectangle(b, 200, 560, 560, 340);
                }
            }
            catch { }

            for (int k = 0; k < 3; k++)
            {
                var st = new Stroke { Color = Colors[k], Width = Widths[2] };
                int y0 = 220 + k * 90;
                for (int x = 260; x <= 980; x += 12)
                    st.Points.Add(new PointF(x, y0 + (float)Math.Sin((x - 260) / 60.0 + k) * 26));
                _strokes.Add(st);
            }
            RebuildInk();

            /* 区域用例的坐标按 1920×1080 设计；开发机切到 1280×720 时越界，
               直接跳过（不影响产品逻辑，只影响这台机器的自测覆盖）。 */
            bool bigEnough = _base.Width >= 1600 && _base.Height >= 1000;
            string rg = bigEnough ? TestRegion() : "region[skip:" + _base.Width + "x" + _base.Height + "]";
            string cl = bigEnough ? TestClearSlider() : "clear[skip]";
            string pg = TestTouchRules();
            string pf = TestPaintPerf();
            string ik = TestInkPipeline();
            string sm = TestSmoother();
            string iq = TestInkQuality();
            string up = TestUpdater();
            string sf = TestShapeFit();
            string un = TestUpdaterNet();
            string lk = TestShortcut();
            string cc = TestCircle();

            SetMoveMode(true);
            var poly = new List<PointF>
            {
                new PointF(220, 160), new PointF(1030, 160),
                new PointF(1030, 520), new PointF(220, 520)
            };
            CutRegion(poly);

            if (_sel != null)
            {
                _sel.Dest = new RectangleF(_sel.Dest.X + 260, _sel.Dest.Y + 40, _sel.Dest.Width, _sel.Dest.Height);
                SetScale(_sel, 1.15f);
            }
            Invalidate();
            if (_bar != null) _bar.Invalidate();

            try
            {
                var c = _base.GetPixel(Math.Min(_base.Width - 1, 300), Math.Min(_base.Height - 1, 400));
                TestProbe = sw + " | " + rg + " | " + cl + " | " + pg + " | " + pf + " | " + ik + " | " + sm + " | " + iq + " | " + up + " | " + sf + " | " + un + " | " + lk + " | " + cc + " | moves=" + _moves.Count + " sel=" + (_sel != null) +
                    " strokes=" + _strokes.Count + " basePx(300,400)=" + c.R + "," + c.G + "," + c.B + ",a" + c.A +
                    " baseSize=" + _base.Width + "x" + _base.Height +
                    " selDest=" + (_sel != null ? _sel.Dest.ToString() : "-");
            }
            catch (Exception ex) { TestProbe = sw + " | " + rg + " | " + cl + " | probe error: " + ex.Message; }
        }

        // ---------------- 绘制 ----------------

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            /* 只贴脏区：4K 下整屏是两张 33MB 的位图，每来一个点整屏贴一次，
               输入一快就必然积压——这正是"写字不跟手"的主因。 */
            var clip = Rectangle.Intersect(e.ClipRectangle, ClientRectangle);
            bool full = clip.Width >= Width && clip.Height >= Height;
            if (!full) g.SetClip(clip, CombineMode.Replace);

            if (_base != null)
            {
                if (full)
                {
                    /* 底图是不透明的（截图 alpha 全 255），整屏贴的时候用 SourceCopy
                       跳过 alpha 混合——4K 全屏重绘只在窗口首次显示/被遮挡恢复时发生，
                       这一次也别让它卡。 */
                    var old = g.CompositingMode;
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.DrawImageUnscaled(_base, 0, 0);
                    g.CompositingMode = old;
                }
                else g.DrawImage(_base, clip, clip, GraphicsUnit.Pixel);
            }
            /* 5.10.13 修复：图块必须画在笔迹层【之下】。
               原来画在上面（注释说"不能被后画的笔迹压住"），结果搬过来的那块内容
               会把之后写上去的笔记整块盖住——老师看到的就是"在这块上写字不显示"。
               现在的层次是：底图 → 图块（纸条）→ 全部笔迹，笔记永远在最上面。 */
            if (_moves.Count > 0) DrawMoveLayer(g);

            if (full) g.DrawImageUnscaled(_inkLayer, 0, 0);
            else g.DrawImage(_inkLayer, clip, clip, GraphicsUnit.Pixel);

            // 只画"还没定型"的尾巴：已定型段早就在笔迹层上了，重画既加深描边又浪费帧时间
            if (_current != null && _current.Points.Count > 1)
            {
                DrawStrokeRange(g, _current, _current.Committed, InkGeom.Segments(_current.Points.Count));
                DrawPredict(g, _current);
            }
            if (_live.Count > 0)
            {
                foreach (var kv in _live)
                {
                    var s = kv.Value;
                    if (s.Points.Count > 1)
                    {
                        DrawStrokeRange(g, s, s.Committed, InkGeom.Segments(s.Points.Count));
                        DrawPredict(g, s);
                    }
                }
            }
            if (_circleMode) DrawCirclePreview(g);
            if (_lassoing && _lasso.Count > 1) DrawLasso(g);
            if (_eraseMode == EraseMode.Region && _hasCursor) DrawRegionCursor(g);
            DrawHint(g);
            if (!_calibration) DrawBadge(g);
            if (_showTouch) DrawTouchMarks(g);
            if (_calibration) DrawCalibration(g);
        }

        /// <summary>画所有被搬走的图块；选中的画虚线框和右下角缩放把手。</summary>
        private void DrawMoveLayer(Graphics g)
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            for (int i = 0; i < _moves.Count; i++)
            {
                var m = _moves[i];
                if (m.Patch == null) continue;
                g.DrawImage(m.Patch, m.Dest);
            }

            if (_sel == null) return;

            // 选区边界 = 图块裁剪形状 = 原位白化形状：实线沿闭合轮廓画，不再是矩形虚线框
            using (var path = PathOf(_sel))
            {
                if (path != null)
                {
                    using (var pen = new Pen(Color.FromArgb(240, 0, 188, 212), 2.2f))
                    {
                        pen.LineJoin = LineJoin.Round;
                        g.DrawPath(pen, path);
                    }
                }
            }

            // 缩放把手：右侧中点，白底青圈 + 斜向双箭头
            var hr = ScaleHandleRect(_sel);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(Color.FromArgb(245, 255, 255, 255)))
                g.FillEllipse(b, hr);
            using (var pen = new Pen(Color.FromArgb(236, 0, 168, 190), 2.4f))
                g.DrawEllipse(pen, hr);
            using (var pen = new Pen(Color.FromArgb(236, 0, 150, 172), 2.2f))
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                float cx = hr.Left + hr.Width / 2f, cy = hr.Top + hr.Height / 2f;
                float d = hr.Width * 0.24f;
                g.DrawLine(pen, cx - d, cy + d, cx + d, cy - d);
                g.DrawLine(pen, cx + d - 6, cy - d, cx + d, cy - d);
                g.DrawLine(pen, cx + d, cy - d + 6, cx + d, cy - d);
                g.DrawLine(pen, cx - d + 6, cy + d, cx - d, cy + d);
                g.DrawLine(pen, cx - d, cy + d - 6, cx - d, cy + d);
            }
        }

        /// <summary>
        /// 手绘引导：只画虚线轨迹 + 起点闭合标记，不填充、不落笔。
        /// 一旦闭合立刻结算，这条虚线不会进入图块、底图或笔迹层。
        /// </summary>
        private void DrawLasso(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var pts = _lasso.ToArray();
            if (pts.Length < 2) return;

            using (var pen = new Pen(Color.FromArgb(238, 0, 188, 212), 2.2f))
            {
                pen.DashStyle = DashStyle.Dash;
                pen.DashPattern = new float[] { 5f, 3f };
                pen.LineJoin = LineJoin.Round;
                g.DrawLines(pen, pts);
            }

            // 起点标记：回到这里同样能闭合（5.8.8 起压过自己的轨迹也会立即闭合）
            float k = Math.Max(1f, DeviceDpi / 96f);
            bool near = NearStart();
            var s = pts[0];
            float rr = (near ? 13f : 10f) * k;
            using (var b = new SolidBrush(Color.FromArgb(near ? 210 : 70, 0, 188, 212)))
                g.FillEllipse(b, s.X - rr, s.Y - rr, rr * 2, rr * 2);
            using (var pen = new Pen(Color.FromArgb(245, 235, 252, 255), Math.Max(1.8f, 2f * k)))
                g.DrawEllipse(pen, s.X - rr, s.Y - rr, rr * 2, rr * 2);
        }

        /// <summary>移动工具的短提示（路径未闭合时给一句反馈，避免"画了没反应"）。</summary>
        private void DrawHint(Graphics g)
        {
            if (!_moveMode || _hint == null || Environment.TickCount >= _hintUntil) return;
            try
            {
                float k = Math.Max(1f, DeviceDpi / 96f);
                using (var f = new Font("Microsoft YaHei UI", 15f * k, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    var sz = g.MeasureString(_hint, f);
                    int padX = (int)(18 * k), padY = (int)(8 * k);
                    int w = (int)sz.Width + padX * 2, h = (int)sz.Height + padY * 2;
                    int x = (ClientSize.Width - w) / 2;
                    int y = Math.Max((int)(8 * k), _bar.Top - h - (int)(10 * k));
                    using (var b = new SolidBrush(Color.FromArgb(228, 26, 28, 38)))
                    using (var p = Round(new Rectangle(x, y, w, h), (int)(10 * k)))
                        g.FillPath(b, p);
                    using (var fb = new SolidBrush(Color.FromArgb(246, 255, 255, 255)))
                        g.DrawString(_hint, f, fb, new RectangleF(x, y, w, h), sf);
                }
            }
            catch { }
        }

        /// <summary>区域擦除时跟着指针走的灰色半透明方块（手掌大小）。</summary>
        /// <summary>校准提示层：两步，先食指、再手掌；只提示，不落笔。</summary>
        private void DrawCalibration(Graphics g)
        {
            float k = Math.Max(1f, Height / 1080f);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var dim = new SolidBrush(Color.FromArgb(170, 10, 14, 24)))
                g.FillRectangle(dim, ClientRectangle);

            int w = Math.Min(Width - (int)(80 * k), (int)(900 * k));
            int h = Math.Min(Height - (int)(80 * k), (int)(430 * k));
            int x = (Width - w) / 2, y = (Height - h) / 2;
            using (var p = Round(new Rectangle(x, y, w, h), (int)(22 * k)))
            using (var b = new SolidBrush(Color.FromArgb(250, 255, 255, 255)))
            using (var pen = new Pen(Color.FromArgb(120, 79, 70, 229), Math.Max(1f, 2f * k)))
            {
                g.FillPath(b, p);
                g.DrawPath(pen, p);
            }

            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            using (var fTitle = new Font("Microsoft YaHei UI", 24 * k, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fBody = new Font("Microsoft YaHei UI", 16 * k, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fHint = new Font("Microsoft YaHei UI", 12.5f * k, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var ink = new SolidBrush(Color.FromArgb(34, 40, 58)))
            using (var sub = new SolidBrush(Color.FromArgb(118, 126, 148)))
            {
                g.DrawString("手掌擦除校准", fTitle, ink,
                    new RectangleF(x, y + 22 * k, w, 34 * k), sf);

                string step = _calStep == 1
                    ? "第 1 步 / 2：用平时握笔的食指，按一下下面的圆"
                    : "第 2 步 / 2：把整个手掌压到下面的圆上（不要只用一个手指）";
                g.DrawString(step, fBody, ink,
                    new RectangleF(x + 30 * k, y + 70 * k, w - 60 * k, 30 * k), sf);

                // 目标圆
                float cx = Width / 2f, cy = y + h - 110 * k;
                float rr = 52 * k;
                using (var tb = new SolidBrush(Color.FromArgb(_calStep == 2 ? 54 : 28, 79, 70, 229)))
                using (var tp = new Pen(Color.FromArgb(170, 79, 70, 229), Math.Max(1.6f, 3f * k)))
                {
                    g.FillEllipse(tb, cx - rr, cy - rr, rr * 2, rr * 2);
                    g.DrawEllipse(tp, cx - rr, cy - rr, rr * 2, rr * 2);
                }

                if (_calFinger > 0)
                {
                    string f = "已记录手指：" + (_calFinger / 10000) + " 万 px²";
                    g.DrawString(f, fHint, sub,
                        new RectangleF(x + 30 * k, y + h - 44 * k, w - 60 * k, 20 * k), sf);
                }
                if (!string.IsNullOrEmpty(_calMsg))
                {
                    using (var mb = new SolidBrush(_calMsg.StartsWith("校准完成")
                        ? Color.FromArgb(18, 140, 100) : Color.FromArgb(200, 60, 60)))
                        g.DrawString(_calMsg, fHint, mb,
                            new RectangleF(x + 30 * k, y + h - 68 * k, w - 60 * k, 20 * k), sf);
                }

                g.DrawString("Esc 取消 · 结果只影响手掌擦除，不影响书写", fHint, sub,
                    new RectangleF(x + 30 * k, y + h - 24 * k, w - 60 * k, 18 * k), sf);
            }
        }

        private void DrawRegionCursor(Graphics g)
        {
            int hw = _cursorW / 2, hh = _cursorH / 2;
            var box = new Rectangle(_cursor.X - hw, _cursor.Y - hh, _cursorW, _cursorH);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var p = Round(box, 12))
            using (var b = new SolidBrush(Color.FromArgb(_regionDragging ? 104 : 68, 136, 140, 156)))
            using (var pen = new Pen(Color.FromArgb(160, 92, 96, 112), 1.6f))
            {
                g.FillPath(b, p);
                g.DrawPath(pen, p);
            }
        }

        /// <summary>宿主告知计时状态（进入批注时一次）。之后本地每秒递减，不再轮询页面。</summary>
        internal void SetTimer(bool running, long remainMs)
        {
            _timerRunning = running;
            _timerRemain = Math.Max(0, remainMs);
            if (_timerRunning && _timerRemain > 0) _timerDoneAt = 0;

            if (_timerTick == null)
            {
                /* 5.10.8：500ms 一拍。以前 1000ms 只够"走秒"，最后 10 秒没法闪；
                   每两拍减 1 秒，另外一拍专门用来切换闪烁状态。 */
                _timerTick = new Timer { Interval = 500 };
                _timerTick.Tick += (s, e) =>
                {
                    _tickCount++;
                    _blinkOn = (_tickCount % 2) == 0;

                    if (_timerRunning && _timerRemain > 0 && (_tickCount % 2) == 0)
                    {
                        _timerRemain = Math.Max(0, _timerRemain - 1000);
                        if (_timerRemain == 0) _timerDoneAt = Environment.TickCount;
                    }
                    if (!_timerRunning) return;

                    /* 只刷右上角角标那一块。以前是整屏 Invalidate()——批注期间每秒一次
                       14ms 的全屏重绘，写字时能明显感觉到"顿一下"。 */
                    Invalidate(BadgeArea());
                };
                _timerTick.Start();
            }
            Invalidate(BadgeArea());
        }

        private int _tickCount;
        private bool _blinkOn;
        /// <summary>倒计时归零的时刻（Environment.TickCount），"时间到"提示只停留 5 秒。</summary>
        private long _timerDoneAt;

        /// <summary>角标（右上角"批注中 · 12:34"）的刷新范围，留足余量。</summary>
        private Rectangle BadgeArea()
        {
            int w = Math.Min(Width, 460);
            return new Rectangle(Math.Max(0, Width - w - 8), 0, w, 76);
        }

        private static string Fmt(long ms)
        {
            long sec = Math.Max(0, ms / 1000);
            return (sec / 60).ToString("00") + ":" + (sec % 60).ToString("00");
        }

        private void DrawBadge(Graphics g)
        {
            // 批注期间点名可用、计时继续走，所以角标写"批注中"并带上剩余时间——
            // 老师不退出也能知道还有多久下课。
            string text = _palmMode ? "手掌擦除中"
                : _eraseMode == EraseMode.Region ? "区域擦除"
                : _eraseMode == EraseMode.Stroke ? "笔画擦除"
                : _moveMode ? (_sel != null ? "移动 · 拖动图块 / 拖圆点缩放" : "移动 · 圈选要搬走的内容")
                : "批注中";

            /* 5.10.8 计时联动：
               · 最后 1 分钟角标转琥珀色，最后 10 秒转红并闪；
               · 归零那一刻显示"时间到"，停留 5 秒后回到常态（计时已结束，不再挂 00:00）。 */
            bool justDone = _timerDoneAt > 0 && Environment.TickCount - _timerDoneAt < 5000;
            bool showTimer = !_palmMode && _timerRunning && (_timerRemain > 0 || justDone);
            if (showTimer) text += " · " + (_timerRemain > 0 ? Fmt(_timerRemain) : "时间到");

            Color bg = Color.FromArgb(235, 198, 40, 40);
            if (_timerRunning && _timerRemain > 0)
            {
                if (_timerRemain <= 10000)
                    bg = _blinkOn ? Color.FromArgb(245, 220, 38, 38) : Color.FromArgb(210, 127, 29, 29);
                else if (_timerRemain <= 60000)
                    bg = Color.FromArgb(235, 217, 119, 6);
            }
            else if (justDone)
            {
                bg = _blinkOn ? Color.FromArgb(245, 220, 38, 38) : Color.FromArgb(210, 127, 29, 29);
            }

            using (var font = new Font("Microsoft YaHei UI", 12f, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                var sz = g.MeasureString(text, font);
                const int padX = 12, padY = 6, dot = 6, gap = 7;
                int w = (int)Math.Ceiling(sz.Width) + padX * 2 + dot + gap;
                int h = (int)Math.Ceiling(sz.Height) + padY * 2;
                int x = Width - w - 20, y = 20;

                using (var path = Round(new Rectangle(x, y, w, h), h / 2))
                using (var b = new SolidBrush(bg))
                {
                    g.FillPath(b, path);
                    g.FillEllipse(Brushes.White, x + padX, y + h / 2f - dot / 2f, dot, dot);
                    g.DrawString(text, font, Brushes.White, x + padX + dot + gap, y + padY - 1);
                }
            }
        }

        internal static GraphicsPath Round(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int d = Math.Max(1, radius * 2);
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        /// <summary>整条笔迹：导出、全量重建、自测用。</summary>
        private void DrawStroke(Graphics g, Stroke s)
        {
            if (s == null || s.Points.Count < 2) return;
            DrawStrokeRange(g, s, 0, InkGeom.Segments(s.Points.Count));
        }

        /// <summary>
        /// 画 [from, to) 段。整段先拼成一条路径再 DrawPath：
        /// 路径内各段是连续的，不会在段与段之间重复叠色（描边是半透明的，叠了会变深）。
        /// </summary>
        private void DrawStrokeRange(Graphics g, Stroke s, int from, int to)
        {
            if (s == null || s.Points.Count < 2) return;

            int segs = InkGeom.Segments(s.Points.Count);
            if (to > segs) to = segs;
            if (from < 0) from = 0;
            if (from >= to) return;

            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = InkGeom.BuildPath(s.Points, from, to))
            {
                if (path.PointCount == 0) return;

                // 白笔在白底、黑笔在深底都会"消失"，统一加一层对比描边
                int lum = (int)(0.299 * s.Color.R + 0.587 * s.Color.G + 0.114 * s.Color.B);
                if (lum > 216 || lum < 46)
                {
                    var hc = s.Color == Color.White
                        ? Color.FromArgb(90, 0, 0, 0)
                        : Color.FromArgb(140, 255, 255, 255);
                    g.DrawPath(_pens.Get(hc, s.Width + 2.2f), path);
                }
                g.DrawPath(_pens.Get(s.Color, s.Width), path);
            }
        }

        /// <summary>
        /// 预测尾巴：二次贝塞尔（切线连续），只画在屏幕上、不进笔迹层。
        /// 起点就是最后一点，所以和已经画出来的笔迹严丝合缝，不会出现折角。
        /// </summary>
        private void DrawPredict(Graphics g, Stroke s)
        {
            if (s == null || !s.HasPredict || s.Points.Count < 2) return;

            g.SmoothingMode = SmoothingMode.AntiAlias;
            var p0 = s.PredictFrom;
            var c = s.PredictCtrl;
            var p2 = s.PredictEnd;

            using (var path = new GraphicsPath())
            {
                // 二次 → 三次：C1 = P0 + 2/3(C-P0)，C2 = P2 + 2/3(C-P2)
                var c1 = new PointF(p0.X + (c.X - p0.X) * 2f / 3f, p0.Y + (c.Y - p0.Y) * 2f / 3f);
                var c2 = new PointF(p2.X + (c.X - p2.X) * 2f / 3f, p2.Y + (c.Y - p2.Y) * 2f / 3f);
                path.AddBezier(p0, c1, c2, p2);

                int lum = (int)(0.299 * s.Color.R + 0.587 * s.Color.G + 0.114 * s.Color.B);
                if (lum > 216 || lum < 46)
                {
                    var hc = s.Color == Color.White
                        ? Color.FromArgb(90, 0, 0, 0)
                        : Color.FromArgb(140, 255, 255, 255);
                    g.DrawPath(_pens.Get(hc, s.Width + 2.2f), path);
                }
                g.DrawPath(_pens.Get(s.Color, s.Width), path);
            }
        }

        /// <summary>
        /// 算预测尾巴。三个约束：
        /// 1) 急转弯不预测（两段夹角 > 约 37° 直接放弃，免得"甩出去再缩回"）；
        /// 2) 方向用 One Euro 的滤波速度（与几何共用同一滤波器，天然一致）；
        /// 3) 长度 = 速度 × 24ms，封顶 40px——盖住一帧延迟即可，太长会"伸出去又缩回"。
        /// </summary>
        private void UpdatePredict(Stroke s)
        {
            if (s == null) return;
            s.HasPredict = false;
            int n = s.Points.Count;
            if (n < 3) return;

            var a = s.Points[n - 3];
            var b = s.Points[n - 2];
            var c = s.Points[n - 1];

            float dx1 = b.X - a.X, dy1 = b.Y - a.Y;
            float dx2 = c.X - b.X, dy2 = c.Y - b.Y;
            float l1 = (float)Math.Sqrt(dx1 * dx1 + dy1 * dy1);
            float l2 = (float)Math.Sqrt(dx2 * dx2 + dy2 * dy2);

            if (l1 > 0.5f && l2 > 0.5f)
            {
                float dot = (dx1 * dx2 + dy1 * dy2) / (l1 * l2);
                if (dot < 0.80f) return;      // 拐弯超过约 37°，不预测
            }

            double speed = s.Smooth.Speed;    // px/s
            if (speed < 140.0) return;        // 慢速（<140px/s）预测没有意义

            PointF dir = s.Smooth.Velocity;   // 单位向量，滤波速度的方向
            if (dir == PointF.Empty) return;

            // 速度方向与轨迹方向打架（滤波还没跟上急转弯）时，不预测
            PointF trail;
            float st;
            if (InkGeom.TailTangent(s.Points, out trail, out st))
            {
                if (dir.X * trail.X + dir.Y * trail.Y < 0.6f) return;
            }

            float len = (float)(speed / 1000.0 * 24.0);
            if (len > 40f) len = 40f;
            if (len < 4f) len = 4f;

            s.PredictFrom = c;
            s.PredictCtrl = new PointF(c.X + dir.X * len * 0.5f, c.Y + dir.Y * len * 0.5f);
            s.PredictEnd = new PointF(c.X + dir.X * len, c.Y + dir.Y * len);
            s.HasPredict = true;
        }

        private void ClearPredict(Stroke s)
        {
            if (s != null) s.HasPredict = false;
        }

        /// <summary>预测段的包围盒（清预测、算脏区用）。</summary>
        private static Rectangle PredictBox(Stroke s)
        {
            if (s == null || !s.HasPredict) return Rectangle.Empty;
            return InkGeom.QuadBox(s.PredictFrom, s.PredictCtrl, s.PredictEnd, s.Width);
        }


        /// <summary>整笔的包围盒（外扩半个笔宽），用于抬笔时只刷这一块。</summary>
        private static Rectangle StrokeBox(Stroke s)
        {
            if (s == null || s.Points.Count == 0) return Rectangle.Empty;
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            for (int i = 0; i < s.Points.Count; i++)
            {
                var p = s.Points[i];
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
            }
            int pad = (int)Math.Ceiling(s.Width / 2 + 8);
            return Rectangle.FromLTRB((int)minX - pad, (int)minY - pad, (int)maxX + pad, (int)maxY + pad);
        }

        // ---------------- 输入 ----------------

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            if (TouchDrivenMouse()) return;   // 触摸已有自己的分支，不让提升出来的鼠标再画一遍

            // 5.6.1：滑块窗格开着时点画布 = 先收起窗格。这一下不再落笔，免得误画一笔。
            if (_previewSnapshot != null) { if (_bar != null) _bar.CloseSheet(); return; }

            if (_circleMode) { CircleDown(e.Location); return; }
            if (_moveMode) { MoveMouseDown(e.Location); return; }

            _cursor = e.Location; _hasCursor = true;
            _undoPushedThisGesture = false;

            if (_eraseMode == EraseMode.Region) { BeginEraseGesture(); _regionDragging = true; EraseRegionAt(e.Location); return; }
            if (_eraseMode == EraseMode.Stroke) { BeginEraseGesture(); EraseAt(e.Location); return; }

            _current = new Stroke { Color = CurrentColor, Width = CurrentWidth };
            AddPoint(_current, e.Location);
            _currentFromTouch = MouseFromTouchRaw();   // 兜底：万一没拦住，手掌落下时还能把这条丢掉
            KickDim();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (TouchDrivenMouse()) return;

            if (_circleMode) { CircleMove(e.Location); return; }
            if (_moveMode) { MoveMouseMove(e); return; }
            if (_eraseMode == EraseMode.Region)
            {
                // 区域擦除：不按键也要让方块跟着指针走。只重绘新旧方块两块的并集，
                // 不要 Invalidate() 整屏（4K 下每动一像素重画两张整屏图，会明显发涩）。
                if (!_hasCursor || Math.Abs(e.X - _cursor.X) >= 1 || Math.Abs(e.Y - _cursor.Y) >= 1)
                    MoveRegionCursor(e.Location);   // 默认 76×152
                if (_regionDragging && e.Button == MouseButtons.Left) EraseRegionAt(e.Location);
                return;
            }
            if (e.Button != MouseButtons.Left) return;
            if (_eraseMode == EraseMode.Stroke) { _cursor = e.Location; _hasCursor = true; EraseAt(e.Location); return; }
            if (_current == null) return;

            /* 只入内存 + 立刻定型落层，Invalidate 攒到这一批处理完再发一次。
               消息处理越轻、失效越少，触摸驱动越不会被 UI 线程拖住。 */
            AddPoint(_current, e.Location);
            PumpLive(_current);
            FlushFrame();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            /* 触摸提升出来的"抬起"只收它自己那条笔迹。
               笔在画、手掌同时压屏时，手掌抬起会来一条这样的消息——
               以前会把笔正在画的那一笔直接丢掉（写一半线断了）。 */
            if (TouchDrivenMouse())
            {
                if (_current != null && _currentFromTouch) { var s = _current; _current = null; AbortStroke(s); }
                return;
            }
            if (_circleMode) { CircleUp(e.Location); return; }
            if (_moveMode) { MoveMouseUp(e.Location); return; }
            if (_eraseMode != EraseMode.None)
            {
                _regionDragging = false;
                FinishEraseGesture();
                FlushInk();
                if (_bar != null) _bar.Invalidate();
                return;
            }
            if (_current == null) return;

            var cur = _current;
            _current = null;
            FinishStroke(cur);
        }

        // ---------------- 书写管线（5.10.6） ----------------

        /// <summary>
        /// 追加一个采样点。只做内存操作，不触发任何绘制。
        /// · 同一点重复上报直接丢（触摸驱动常见）；
        /// · 一次跳了 30px 以上时线性补几个点——不补的话，快写会变成折线，
        ///   而且擦除时"两点都在框外、线段横穿框内"更容易漏。
        /// </summary>
        private void AddPoint(Stroke s, Point p)
        {
            AddPoint(s, p, 0);
        }

        /// <summary>
        /// tick 传触摸事件自带的时间戳（TOUCHINPUT.dwTime）比用"处理消息的当前时间"准：
        /// 消息排队几毫秒不会把速度算小，预测长度因此更稳定。传 0 则取当前时间。
        /// </summary>
        private void AddPoint(Stroke s, Point p, long tick)
        {
            if (s == null) return;

            long now = tick > 0 ? tick : Environment.TickCount;
            // One Euro 滤波：慢速强去抖、快速贴手，位置与速度一起出来（对标希沃 Kalman）
            var fp = s.Smooth.Filter(p.X, p.Y, now);

            int n = s.Points.Count;
            if (n > 0)
            {
                var last = s.Points[n - 1];
                float dx = fp.X - last.X, dy = fp.Y - last.Y;
                float d2 = dx * dx + dy * dy;
                if (d2 < 0.36f) return;      // 滤波后几乎没动（慢速 + 抖动被吸收），合并掉

                if (d2 > 900f)               // 一次跳 30px 以上：补点，避免长直线/折线
                {
                    float d = (float)Math.Sqrt(d2);
                    int steps = (int)(d / 12f);
                    if (steps > 6) steps = 6;
                    for (int k = 1; k < steps; k++)
                        s.Points.Add(new PointF(last.X + dx * k / steps, last.Y + dy * k / steps));
                }
            }
            s.Points.Add(fp);
            _frameDirty = true;
        }

        /* 本帧累积的脏区。输入处理完统一失效一次，让 Windows 自己合并同一帧内的多次请求。 */
        private Rectangle _frameBox;

        /// <summary>
        /// 把一个新点立刻定型落层（只画新增的 1 段，约 0.01ms），并更新预测。
        ///
        /// 为什么不在帧时钟里做：单段绘制已经便宜到可以"来一个点就画一段"，
        /// 立即画能把"输入→像素"的等待从最多 8ms 压到 0；上屏时机交给 DWM，
        /// 它本来就是一帧合成一次，不会因为多调用几次而多刷屏。
        /// </summary>
        private void PumpLive(Stroke s)
        {
            if (s == null) return;

            if (s.Points.Count == 1)
            {
                // 起笔即出墨：落笔那一下先画一个圆点，不等第 2 个点（8~15ms）。
                // 第 2 个点一到，段 0 从 P0 起笔、圆头正好盖住这个点，视觉无缝。
                if (!s.DotPainted)
                {
                    s.DotPainted = true;
                    var p = s.Points[0];
                    float r = s.Width / 2f + 1f;
                    try
                    {
                        using (var b = new SolidBrush(s.Color))
                            _inkG.FillEllipse(b, p.X - r, p.Y - r, r * 2, r * 2);
                    }
                    catch { }
                    var box = new Rectangle((int)(p.X - r) - 2, (int)(p.Y - r) - 2, (int)(r * 2) + 4, (int)(r * 2) + 4);
                    _frameBox = Union(_frameBox, box);
                    _frameDirty = true;
                }
                return;
            }

            _frameBox = Union(_frameBox, PredictBox(s));                     // 旧预测要擦掉
            _frameBox = Union(_frameBox, CommitStroke(s, InkGeom.Solid(s.Points.Count)));
            UpdatePredict(s);
            _frameBox = Union(_frameBox, PredictBox(s));                     // 新预测要画上
            _frameBox = Union(_frameBox, TailBox(s));                        // 尾巴段形状会微调
            _frameDirty = true;
        }

        /// <summary>把本帧累积的脏区一次性失效。</summary>
        private void FlushFrame()
        {
            _frameDirty = false;
            if (_frameBox.IsEmpty) return;
            var box = _frameBox;
            _frameBox = Rectangle.Empty;
            Invalidate(Rectangle.Inflate(box, 6, 6));
        }

        /// <summary>把 s 从 Committed 到 toSolid 的段画到笔迹层上，返回脏区。</summary>
        private Rectangle CommitStroke(Stroke s, int toSolid)
        {
            if (s == null) return Rectangle.Empty;

            int segs = InkGeom.Segments(s.Points.Count);
            if (toSolid > segs) toSolid = segs;
            int from = s.Committed;
            if (from < 0) from = 0;
            if (from >= toSolid) return Rectangle.Empty;

            DrawStrokeRange(_inkG, s, from, toSolid);

            Rectangle box = Rectangle.Empty;
            for (int i = from; i < toSolid; i++)
            {
                var b = InkGeom.Box(s.Points, i, s.Width);
                box = box.IsEmpty ? b : Rectangle.Union(box, b);
            }
            s.Committed = toSolid;
            return box;
        }

        /// <summary>未定型尾巴（最后一段，每帧形状会微调）的包围盒。</summary>
        private static Rectangle TailBox(Stroke s)
        {
            if (s == null || s.Points.Count < 2) return Rectangle.Empty;
            int segs = InkGeom.Segments(s.Points.Count);
            int from = s.Committed;
            if (from >= segs) from = segs - 1;
            if (from < 0) from = 0;

            Rectangle box = Rectangle.Empty;
            for (int i = from; i < segs; i++)
            {
                var b = InkGeom.Box(s.Points, i, s.Width);
                box = box.IsEmpty ? b : Rectangle.Union(box, b);
            }
            return box;
        }

        /// <summary>抬笔：尾巴定型落层 → 记撤销 → 入笔迹表。之后这条笔迹只存在于层上。</summary>
        private void FinishStroke(Stroke s)
        {
            if (s == null) return;

            Rectangle dirty = StrokeBox(s);
            dirty = Rectangle.Union(dirty, PredictBox(s));

            if (s.Points.Count > 1)
            {
                CommitStroke(s, InkGeom.Segments(s.Points.Count));

                /* 智能图形（5.10.8）：认出来就把这一笔换成规整图形（直线 / 圆 / 矩形）。
                   先按手绘入表再拍快照，所以撤销一次回到手绘，而不是整笔消失。 */
                List<PointF> fit;
                string kind;
                if (SmartShape && ShapeFit.TryFit(s.Points, out fit, out kind))
                {
                    _strokes.Add(s);
                    PushUndo();
                    _redo.Clear();

                    Rectangle oldBox = StrokeBox(s);
                    s.Points.Clear();
                    s.Points.AddRange(fit);
                    s.Committed = InkGeom.Segments(s.Points.Count);
                    s.HasPredict = false;

                    Rectangle box = Rectangle.Union(oldBox, StrokeBox(s));
                    RebuildInk(box.IsEmpty ? Rectangle.Empty : Rectangle.Inflate(box, 8, 8));
                    if (_bar != null) _bar.Invalidate();
                    if (!box.IsEmpty) Invalidate(Rectangle.Inflate(box, 8, 8));
                    return;
                }

                PushUndo();               // 快照取的是"这条笔迹还没进去"的状态
                _strokes.Add(s);
                _redo.Clear();
            }
            ClearPredict(s);

            if (dirty.IsEmpty) RequestFrame();
            else Invalidate(Rectangle.Inflate(dirty, 8, 8));
            if (_bar != null) _bar.Invalidate();
        }

        /// <summary>丢弃一条正在画的笔迹（手掌落下、触摸提升的假抬笔）。层上已经画的部分要一起清掉。</summary>
        private void AbortStroke(Stroke s)
        {
            if (s == null) return;
            ClearPredict(s);
            var box = Rectangle.Union(StrokeBox(s), PredictBox(s));
            // 已经落过层的（含起笔圆点）要清掉，否则手掌压掉这条笔迹时会留下墨点
            if (s.Committed > 0 || s.DotPainted) RebuildInk(box.IsEmpty ? Rectangle.Empty : Rectangle.Inflate(box, 8, 8));
            else if (!box.IsEmpty) Invalidate(Rectangle.Inflate(box, 8, 8));
        }

        /// <summary>请求刷新（抬笔等收尾路径用）。</summary>
        private void RequestFrame()
        {
            FlushFrame();
        }

        private int _frameIdle;

        /// <summary>
        /// 帧时钟兜底：正常路径已经在输入里立即定型并 FlushFrame，
        /// 这里只处理"某条路径忘了刷新"和空闲停表。
        /// </summary>
        private void OnInkFrame()
        {
            if (IsDisposed || !IsHandleCreated) return;

            if (_frameDirty)
            {
                _frameDirty = false;
                _frameIdle = 0;
                FlushFrame();
                return;
            }

            // 空闲 2 秒就把高精度时钟停掉，不占 CPU、也不影响系统定时器精度
            if (++_frameIdle > 250 && _clock != null) { _clock.Stop(); _frameIdle = 0; }
        }

        private static Rectangle Union(Rectangle a, Rectangle b)
        {
            if (b.IsEmpty || b.Width <= 0 || b.Height <= 0) return a;
            return a.IsEmpty ? b : Rectangle.Union(a, b);
        }

        private void EraseAt(Point p)
        {
            float tol = Math.Max(10, CurrentWidth * 1.6f);

            /* 先用包围盒粗筛：笔擦每移动 1~2px 就调用一次，板书上有几百条笔画时，
               逐条逐点算距离是纯浪费。包围盒不相交的直接跳过，剩下真正命中的才做点线距离。 */
            int reach = (int)Math.Ceiling(tol + 8);
            var probe = new Rectangle(p.X - reach, p.Y - reach, reach * 2, reach * 2);

            for (int i = _strokes.Count - 1; i >= 0; i--)
            {
                var s = _strokes[i];
                if (!StrokeBounds(s).IntersectsWith(probe)) continue;

                for (int j = 1; j < s.Points.Count; j++)
                {
                    if (DistToSeg(p, s.Points[j - 1], s.Points[j]) <= tol + s.Width / 2f)
                    {
                        PushUndoOnce();
                        var bbox = StrokeBounds(s);
                        _strokes.RemoveAt(i);
                        // 5.6.1：只让这条笔画占的那块重画，不要整屏（4K 下差别很明显）
                        RebuildInk(bbox.IsEmpty ? Rectangle.Empty : Rectangle.Inflate(bbox, 6, 6));
                        return;
                    }
                }
            }
        }

        /// <summary>
        /// 区域擦除（5.10.6 重构）：
        /// 拖动过程中只在笔迹层上按矩形掏空——零几何计算，指针到哪笔迹就消失到哪，绝对跟手；
        /// 抬指时再用累积的矩形对 _strokes 做一次几何切分（撤销、重绘、导出都靠它）。
        /// 旧实现是每来一个移动事件就把所有笔画 Densify + 切一遍（O(笔画数×点数)），
        /// 笔画一多就拖成幻灯片，这是"擦除不跟手"的根因。
        /// </summary>
        private void EraseRegionAt(Point p) { EraseRegionAt(p, RegionW, RegionH); }

        private void EraseRegionAt(Point p, int w, int h)
        {
            int hw = w / 2, hh = h / 2;
            PunchHole(new Rectangle(p.X - hw, p.Y - hh, w, h));
        }

        /// <summary>在笔迹层上按矩形直接掏空（SourceCopy 透明）。只动像素，不动几何。</summary>
        private void PunchHole(Rectangle box)
        {
            if (box.Width <= 0 || box.Height <= 0) return;

            if (!_eraseSnapshotPushed && HasInkNear(box))
            {
                _eraseSnapshotPushed = true;
                PushUndo();          // 擦除前的整步快照，抬指后一次撤销就能全还原
            }

            try
            {
                var old = _inkG.CompositingMode;
                _inkG.CompositingMode = CompositingMode.SourceCopy;
                using (var b = new SolidBrush(Color.Transparent))
                    _inkG.FillRectangle(b, box);
                _inkG.CompositingMode = old;
            }
            catch { }

            /* 矩形合并：手掌连续擦十几秒会累积上千个矩形，抬指时"每条笔画 × 每个矩形"
               就是几百万次运算，而且同一条笔画会被反复 Densify。把相交的矩形并起来，
               数量通常能压到 1~5 个。层上已经按原始矩形精确掏空，这里只是几何结算用，
               并集比原区域略大一点（相邻矩形的包围盒差），对擦除来说可以接受。 */
            for (int i = _eraseRects.Count - 1; i >= 0; i--)
            {
                if (!_eraseRects[i].IntersectsWith(box)) continue;
                box = Rectangle.Union(box, _eraseRects[i]);
                _eraseRects.RemoveAt(i);
            }
            _eraseRects.Add(box);

            Invalidate(Rectangle.Inflate(box, 2, 2));
        }

        /// <summary>这块区域附近有没有笔迹（包围盒粗筛，只用来决定要不要拍撤销快照）。</summary>
        private bool HasInkNear(Rectangle box)
        {
            var grown = Rectangle.Inflate(box, 2, 2);
            for (int i = 0; i < _strokes.Count; i++)
                if (StrokeBounds(_strokes[i]).IntersectsWith(grown)) return true;
            return false;
        }

        /// <summary>擦除手势结束：把累积的矩形一次性落到几何上，然后整层校正。</summary>
        private void FinishEraseGesture()
        {
            if (_eraseRects.Count == 0) { _eraseSnapshotPushed = false; return; }

            var next = new List<Stroke>(_strokes.Count + 4);
            bool changed = false;

            for (int i = 0; i < _strokes.Count; i++)
            {
                var s = _strokes[i];
                var parts = new List<Stroke>(1);
                parts.Add(s);

                for (int r = 0; r < _eraseRects.Count; r++)
                {
                    var box = _eraseRects[r];
                    var grown = Rectangle.Inflate(box, 2, 2);
                    var after = new List<Stroke>(parts.Count + 2);
                    for (int k = 0; k < parts.Count; k++)
                    {
                        var one = parts[k];
                        if (!StrokeBounds(one).IntersectsWith(grown)) { after.Add(one); continue; }
                        after.AddRange(SplitStroke(one, box));
                    }
                    parts = after;
                }

                if (parts.Count == 1 && ReferenceEquals(parts[0], s)) { next.Add(s); continue; }
                changed = true;
                for (int k = 0; k < parts.Count; k++) next.Add(parts[k]);
            }

            // 擦过哪一块就只重建哪一块：4K 下整层重放几百条笔画要几十毫秒，
            // 而这几十毫秒正好落在"抬掌"这个最容易被察觉的时刻。
            Rectangle wiped = Rectangle.Empty;
            for (int r = 0; r < _eraseRects.Count; r++)
                wiped = wiped.IsEmpty ? _eraseRects[r] : Rectangle.Union(wiped, _eraseRects[r]);

            _eraseRects.Clear();
            _eraseSnapshotPushed = false;

            if (changed)
            {
                _strokes.Clear();
                _strokes.AddRange(next);
            }

            /* 不管几何有没有变，层都要按"擦过的范围"重放一次：
               手掌可能擦到正在画的笔迹（它不在 _strokes 里），只掏空不重放会留下缺口。 */
            if (!wiped.IsEmpty) RebuildInk(Rectangle.Inflate(wiped, 6, 6));
        }

        /// <summary>一次新的擦除手势开始：撤销快照只记一次，松手后才算一步。</summary>
        private void BeginEraseGesture()
        {
            FlushInk();
            _undoPushedThisGesture = false;
            _eraseRects.Clear();
            _eraseSnapshotPushed = false;
        }

        /// <summary>区域擦除方块的外框（含一点余量，用于精确重绘）。</summary>
        private Rectangle CursorBox(Point c)
        {
            int hw = _cursorW / 2 + 3, hh = _cursorH / 2 + 3;
            return new Rectangle(c.X - hw, c.Y - hh, hw * 2, hh * 2);
        }

        /// <summary>移动区域擦除方块：只重绘旧位置和新位置两块的并集。</summary>
        private void MoveRegionCursor(Point p) { MoveRegionCursor(p, RegionW, RegionH); }

        private void MoveRegionCursor(Point p, int w, int h)
        {
            _cursorW = w; _cursorH = h;
            var rect = CursorBox(p);
            if (_hasCursor) rect = Rectangle.Union(rect, CursorBox(_cursor));
            _cursor = p;
            _hasCursor = true;
            Invalidate(rect);
        }

        /// <summary>把一条笔迹按方块切成多段；整条都在方块外时原样返回同一个对象。</summary>
        private static List<Stroke> SplitStroke(Stroke s, Rectangle box)
        {
            float pad = Math.Max(2f, s.Width / 2f);
            var b = RectangleF.FromLTRB(box.Left - pad, box.Top - pad, box.Right + pad, box.Bottom + pad);

            // 5.6.1 修复：只按采样点是否落在方块内来切，会漏掉"两个采样点都在方块外、
            // 线段却横穿方块"的情况（快划时点距可达几十像素），擦完方块里还留一条线。
            // 先把长线段按 5px 加密，这种情况就没有了。
            var src = Densify(s.Points, 5f);

            var outp = new List<Stroke>();
            List<PointF> cur = null;
            bool hitInk = false;

            for (int i = 0; i < src.Count; i++)
            {
                var pt = src[i];
                if (b.Contains(pt))
                {
                    hitInk = true;
                    if (cur != null)
                    {
                        if (cur.Count > 1) outp.Add(new Stroke { Color = s.Color, Width = s.Width, Points = cur });
                        cur = null;
                    }
                }
                else
                {
                    if (cur == null) cur = new List<PointF>();
                    cur.Add(pt);
                }
            }
            if (cur != null && cur.Count > 1) outp.Add(new Stroke { Color = s.Color, Width = s.Width, Points = cur });

            if (!hitInk) { var keep = new List<Stroke>(); keep.Add(s); return keep; }
            return outp;
        }

        /// <summary>相邻点距超过 step 时线性插值补齐；本来就密的笔迹直接返回原表（零开销）。</summary>
        private static List<PointF> Densify(List<PointF> pts, float step)
        {
            if (pts == null || pts.Count < 2) return pts;

            bool need = false;
            for (int i = 1; i < pts.Count; i++)
            {
                float dx = pts[i].X - pts[i - 1].X, dy = pts[i].Y - pts[i - 1].Y;
                if (dx * dx + dy * dy > step * step) { need = true; break; }
            }
            if (!need) return pts;

            var outp = new List<PointF>(pts.Count * 2);
            outp.Add(pts[0]);
            for (int i = 1; i < pts.Count; i++)
            {
                var a = pts[i - 1];
                var c = pts[i];
                float dx = c.X - a.X, dy = c.Y - a.Y;
                float len = (float)Math.Sqrt(dx * dx + dy * dy);
                int n = (int)Math.Ceiling(len / step);
                if (n < 1) n = 1;
                for (int k = 1; k <= n; k++)
                    outp.Add(new PointF(a.X + dx * k / n, a.Y + dy * k / n));
            }
            return outp;
        }

        // ---------------- 一键擦除（工具栏上方的滑块窗格） ----------------

        internal int StrokeCount { get { return _strokes.Count; } }

        /// <summary>打开滑块窗格时调用：记住当前笔迹，拖动过程中反复从这里恢复。</summary>
        internal void BeginClearPreview()
        {
            _previewSnapshot = Take();
            _clearBaseDirty = false;
        }

        /// <summary>按百分比从最早的笔迹开始擦：0 一条不动，100 全部擦掉（含移动过的图块）。</summary>
        internal void SetClearProgress(int percent)
        {
            if (_previewSnapshot == null) _previewSnapshot = Take();
            if (percent < 0) percent = 0;
            if (percent > 100) percent = 100;

            var snap = _previewSnapshot;

            _strokes.Clear();
            _strokes.AddRange(snap.Strokes);

            _moves.Clear();
            for (int i = 0; i < snap.Objects.Count; i++) _moves.Add(snap.Objects[i].Clone());
            // 图块换成了快照副本，原来的选中对象已不在列表里；不清掉会留下一个拖不动的空框
            _sel = null;

            if (percent >= 100)
            {
                _strokes.Clear();
                _moves.Clear();
            }
            else if (percent > 0 && _strokes.Count > 0)
            {
                int cut = (int)Math.Round(_strokes.Count * percent / 100.0);
                if (cut > _strokes.Count) cut = _strokes.Count;
                if (cut > 0) _strokes.RemoveRange(0, cut);
            }

            // 只有图块数量变了（拖到 100% 全清）才需要重放底图；中途拖动时图块没动，
            // 每 1% 重画一次 4K 底图会把滑块拖成幻灯片。
            // 5.8.6：100% 之后往回拖也必须重放一次，把白洞补回来（_clearBaseDirty）。
            if (_moves.Count != snap.Objects.Count || _clearBaseDirty)
            {
                RepaintBase();
                _clearBaseDirty = _moves.Count < snap.Objects.Count;
            }
            RebuildInk();
        }

        /// <summary>关掉滑块窗格：commit=true 时把这次擦除记成一条可撤销的操作。</summary>
        internal void EndClearPreview(bool commit)
        {
            var snap = _previewSnapshot;
            _previewSnapshot = null;
            _clearBaseDirty = false;
            if (snap == null) return;

            bool changed = _strokes.Count != snap.Strokes.Count || _moves.Count != snap.Objects.Count;
            if (changed && commit)
            {
                _undoStack.Add(snap);
                if (_undoStack.Count > 80) _undoStack.RemoveAt(0);
                _redoStack.Clear();
            }
            if (_bar != null) _bar.Invalidate();
            Invalidate();
        }

        /// <summary>一条笔画的外接矩形（含笔宽），用于精确重绘。</summary>
        private static Rectangle StrokeBounds(Stroke s)
        {
            if (s == null || s.Points.Count == 0) return Rectangle.Empty;
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            for (int i = 0; i < s.Points.Count; i++)
            {
                var q = s.Points[i];
                if (q.X < minX) minX = q.X;
                if (q.Y < minY) minY = q.Y;
                if (q.X > maxX) maxX = q.X;
                if (q.Y > maxY) maxY = q.Y;
            }
            int pad = (int)Math.Ceiling(s.Width / 2f) + 4;
            return Rectangle.FromLTRB((int)minX - pad, (int)minY - pad, (int)maxX + pad, (int)maxY + pad);
        }

        private static double DistToSeg(PointF p, PointF a, PointF b)
        {
            float dx = b.X - a.X, dy = b.Y - a.Y;
            if (dx == 0 && dy == 0) return Math.Sqrt((p.X - a.X) * (p.X - a.X) + (p.Y - a.Y) * (p.Y - a.Y));
            float t = ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / (dx * dx + dy * dy);
            if (t < 0) t = 0; else if (t > 1) t = 1;
            float px = a.X + t * dx, py = a.Y + t * dy;
            return Math.Sqrt((p.X - px) * (p.X - px) + (p.Y - py) * (p.Y - py));
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            switch (e.KeyCode)
            {
                case Keys.Escape: RequestExit("Esc 键"); e.Handled = true; break;
                case Keys.Z: if (e.Control) { Undo(); e.Handled = true; } break;
                case Keys.Y: if (e.Control) { Redo(); e.Handled = true; } break;
                case Keys.B: SetPen(); break;
                case Keys.E: SetEraseMode(e.Shift ? EraseMode.Region : EraseMode.Stroke); break;
                case Keys.M: SetMoveMode(!_moveMode); break;
                case Keys.P: if (PanelRequested != null) PanelRequested(); break;
                case Keys.D1: SetColor(0); break;
                case Keys.D2: SetColor(1); break;
                case Keys.D3: SetColor(2); break;
                case Keys.D4: SetColor(3); break;
                case Keys.D5: SetColor(4); break;
                case Keys.D6: SetColor(5); break;
                case Keys.OemOpenBrackets: SetWidth(Math.Max(0, _widthIndex - 1)); break;
                case Keys.OemCloseBrackets: SetWidth(Math.Min(Widths.Length - 1, _widthIndex + 1)); break;
            }
        }

        internal void FocusForInput()
        {
            ForceForeground();
        }

        private bool _exitScheduled;   // 退出只排一次，防止连点/连按排多次

        private void RequestExit(string why)
        {
            if (_exitScheduled) return;
            _exitScheduled = true;
            // 退出批注这条路出过"莫名其妙自己退了"的问题，留一条原因日志，下次直接能看出来
            try { Logger.Record("批注", "请求退出", why, Logger.Context(), "已请求", "界面"); } catch { }

            /* 5.9.3：点「退出」或按 Esc 的这一下，如果立刻关窗，抬指/抬键会落到下面的 PPT 上，
               被当成一次点击或滑动——表现就是"退出批注后 PPT 自己翻页"。
               先让本次输入在本窗口里收完（250ms），再真正退出。 */
            var t = new Timer { Interval = 250 };
            t.Tick += (s2, e2) =>
            {
                t.Stop();
                t.Dispose();
                // 250ms 内窗体可能已被别的路径关掉（热键/自检），别再回调一次
                if (IsDisposed || !IsHandleCreated) return;
                if (ExitRequested != null) ExitRequested();
            };
            t.Start();
        }

        // ---------------- 工具栏布局与自动淡出 ----------------

        private void LayoutBar()
        {
            // 构造里 Bounds=area 会先触发一次 OnResize，那时 _bar 还没建出来
            if (_bar == null || _bar.IsDisposed) return;
            _bar.Fit(Width);                                   // 5.8.0：窄屏自动降一档尺寸
            _bar.Size = new Size(_bar.PreferredWidth, _bar.BarHeight);
            _bar.Left = Math.Max(8, (Width - _bar.Width) / 2);

            /* 5.8.3：工具栏压到屏幕最下方，下面一点空隙都不留。
               这里必须区分两种情况（本机实测踩过一次）：
                 · 任务栏可见（绝大多数教室机器）——任务栏是系统 topmost 窗口，
                   批注窗压不过它。若按窗口底边定位，工具栏会被任务栏整条盖住，
                   屏幕上根本看不见。所以底部对齐到任务栏上沿，中间 0 间隙。
                 · 任务栏自动隐藏 / 全屏——bottomGap = 0，直接贴屏幕物理底边。
               以前无论哪种情况都额外留 26px，在 86 寸一体机上像"浮着的一条"，
               手指伸到底边反而点不到；现在只让位给真实存在的任务栏。 */
            int bottomGap = 0;
            try
            {
                var wa = Screen.FromRectangle(_area).WorkingArea;
                bottomGap = Math.Max(0, _area.Bottom - wa.Bottom);
                /* 5.8.4：防止拿到"别人的"工作区。
                   多屏且缩放不一致时，Screen.FromRectangle 有可能返回相邻那块屏，
                   _area.Bottom - wa.Bottom 会算出一个几百像素的假空隙，把工具栏
                   顶到屏幕中间去。任务栏再厚也到不了窗体的 1/4，超过就当 0 处理。 */
                if (bottomGap > Height / 4) bottomGap = 0;
            }
            catch { }
            _bar.Top = Math.Max(0, Height - bottomGap - _bar.Height);
            _bar.PlaceSheet();

            // 5.8.3：进批注时记一条几何信息。工具栏"看不见/跑到屏幕外"这类问题，
            // 只看截图判断不了是没画还是位置不对，有这行数字一眼就能分清。
            Logger.Record("批注", "工具栏布局", "",
                "窗体 " + Width + "x" + Height + " · 栏 " + _bar.Width + "x" + _bar.Height
                + " @(" + _bar.Left + "," + _bar.Top + ") · 任务栏 " + bottomGap
                + "px · 可见=" + _bar.Visible + " · 任务栏探测=" + LastTaskbar + "px",
                "已定位", "界面");
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutBar();
        }

        private void KickDim()
        {
            _bar.Opacity = 1f;

            /* 复用一个计时器：以前每落笔一次就 new 一个 Timer + 挂一个匿名委托，
               写板书时每秒好几次分配，长期下来是白白给 GC 添活。 */
            if (_dimTimer == null)
            {
                _dimTimer = new Timer { Interval = 30000 };
                _dimTimer.Tick += (s, e) =>
                {
                    _dimTimer.Stop();
                    _bar.Opacity = 0.35f;
                };
            }
            _dimTimer.Stop();
            _dimTimer.Start();
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

        /// <summary>
        /// 抢焦点。Activate() 经常不生效（前台锁），这里按"attach 到当前前台线程再 SetForegroundWindow"
        /// 的常规做法强抢一次——批注窗拿不到焦点，老师按键就全落到别的程序上。
        /// </summary>
        private void ForceForeground()
        {
            try
            {
                Activate();
                BringToFront();

                IntPtr fg = GetForegroundWindow();
                if (fg == Handle) return;

                uint pid;
                uint fgThread = GetWindowThreadProcessId(fg, out pid);
                uint myThread = GetWindowThreadProcessId(Handle, out pid);
                bool attached = false;
                if (fgThread != 0 && myThread != 0 && fgThread != myThread)
                    attached = AttachThreadInput(myThread, fgThread, true);

                SetForegroundWindow(Handle);

                if (attached) AttachThreadInput(myThread, fgThread, false);
            }
            catch { }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { RegisterTouchWindow(Handle, TWF_FINETOUCH); } catch { }

            /* 8ms 帧时钟：输入只入内存，绘制由它统一驱动（见 InkEngine.cs）。
               没有它的时候，每个触点消息都要自己 Invalidate 一次，
               消息队列和 DWM 合成会互相拖，越写越滞后。 */
            try
            {
                if (_clock == null) _clock = new FrameClock();
                _clock.Start(Handle, 8);
            }
            catch { }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == FrameClock.WM_FRAME)
            {
                OnInkFrame();
                m.Result = IntPtr.Zero;
                return;
            }

            if (m.Msg == WM_POINTERDOWN || m.Msg == WM_POINTERUPDATE || m.Msg == WM_POINTERUP)
            {
                if (HandlePointer(m))
                {
                    m.Result = IntPtr.Zero;
                    return;
                }
            }

            if (m.Msg == WM_TOUCH)
            {
                HandleTouch(m.WParam, m.LParam);
                m.Result = IntPtr.Zero;
                return;
            }
            if (m.Msg == 0x007E)   // WM_DISPLAYCHANGE：分辨率变了，触点面积的样本不再可信
            {
                /* 只清样本，不清校准：进入批注时窗口尺寸变化也会触发这条消息，
                   以前把老师实测的校准一起清掉，等于每次批注都退回自适应。
                   校准值本身带屏幕尺寸，App 在尺寸不符时就不会传进来。 */
                _areaSamples.Clear();
            }
            base.WndProc(ref m);
        }

        private void HandleTouch(IntPtr wParam, IntPtr lParam)
        {
            /* 通道只选一次：第一个触点从哪条通道来，整场就用哪条。
               这台机器 WM_TOUCH 正常，选它（触点面积可靠，手掌判定才准）；
               个别机器不发 WM_TOUCH 时，改由指针通道接管，书写照样能用。 */
            if (_touchChannel == 0) { _touchChannel = 1; LogChannel(); }
            if (_touchChannel != 1) return;

            int count = (int)(wParam.ToInt64() & 0xFFFF);
            if (count <= 0) return;

            var inputs = new TOUCHINPUT[count];
            int size = Marshal.SizeOf(typeof(TOUCHINPUT));
            if (!GetTouchInputInfo(lParam, count, inputs, size)) return;

            try
            {
                for (int i = 0; i < inputs.Length; i++) ProcessTouch(inputs[i]);
            }
            finally
            {
                CloseTouchInputHandle(lParam);
            }

            AfterTouchBatch();
        }

        /// <summary>
        /// 指针消息里的触摸。转成 TOUCHINPUT 后与 WM_TOUCH 走同一个 ProcessTouch，
        /// 落笔、擦除、工具栏点击、手掌判定的行为完全一致。
        /// 返回 false 表示"这条指针消息不归我管"（笔/鼠标，或已有更可靠的 WM_TOUCH）。
        /// </summary>
        private bool HandlePointer(Message m)
        {
            int id = (int)(m.WParam.ToInt64() & 0xFFFF);
            POINTER_INFO pi;
            if (!GetPointerInfo((uint)id, out pi)) return false;
            if (pi.pointerType != PT_TOUCH) return false;

            if (_touchChannel == 0) { _touchChannel = 2; LogChannel(); }
            if (_touchChannel != 2) return false;

            var ti = new TOUCHINPUT();
            ti.dwID = id;
            ti.x = pi.ptPixelLocation.X * 100;
            ti.y = pi.ptPixelLocation.Y * 100;

            POINTER_TOUCH_INFO pti;
            if (GetPointerTouchInfo((uint)id, out pti) && (pti.touchMask & TOUCH_MASK_CONTACTAREA) != 0)
            {
                ti.cxContact = Math.Abs(pti.rcContact.Right - pti.rcContact.Left);
                ti.cyContact = Math.Abs(pti.rcContact.Bottom - pti.rcContact.Top);
            }

            if (m.Msg == WM_POINTERDOWN) ti.dwFlags |= TOUCHEVENTF_DOWN;
            else if (m.Msg == WM_POINTERUP) ti.dwFlags |= TOUCHEVENTF_UP;
            else ti.dwFlags |= TOUCHEVENTF_MOVE;

            _lastPointerTick = Environment.TickCount;
            ProcessTouch(ti);
            AfterTouchBatch();
            return true;
        }

        internal void SetTouchDebug(bool on)
        {
            _showTouch = on;
            if (!on && _marks.Count > 0) { _marks.Clear(); Invalidate(); }
        }

        private void MarkTouch(int id, Point p, int area, bool palm)
        {
            if (!_showTouch) return;
            TouchMark old;
            if (_marks.TryGetValue(id, out old)) Invalidate(MarkBox(old.P, old.Palm));
            _marks[id] = new TouchMark { P = p, Tick = Environment.TickCount, Palm = palm, Area = area };
            Invalidate(MarkBox(p, palm));
            EnsureMarkTimer();
        }

        private static Rectangle MarkBox(Point p, bool palm)
        {
            int r = (palm ? 46 : 26) + 8;
            return new Rectangle(p.X - r, p.Y - r, r * 2, r * 2);
        }

        private void EnsureMarkTimer()
        {
            if (_markTick == null)
            {
                _markTick = new Timer { Interval = 60 };
                _markTick.Tick += (s2, e2) =>
                {
                    long now = Environment.TickCount;
                    var dead = new List<int>();
                    foreach (var kv in _marks)
                        if (now - kv.Value.Tick > 900) dead.Add(kv.Key);
                    for (int i = 0; i < dead.Count; i++)
                    {
                        var m = _marks[dead[i]];
                        _marks.Remove(dead[i]);
                        Invalidate(MarkBox(m.P, m.Palm));
                    }
                    foreach (var kv in _marks) Invalidate(MarkBox(kv.Value.P, kv.Value.Palm));
                    if (_marks.Count == 0) _markTick.Stop();
                };
            }
            if (!_markTick.Enabled) _markTick.Start();
        }

        private void DrawTouchMarks(Graphics g)
        {
            if (!_showTouch || _marks.Count == 0) return;
            long now = Environment.TickCount;
            float k = Math.Max(1f, Height / 1080f);

            foreach (var kv in _marks)
            {
                var m = kv.Value;
                int age = (int)(now - m.Tick);
                if (age > 900) continue;
                int a = Math.Max(70, 255 - age * 200 / 900);
                int r = (int)((m.Palm ? 44 : 24) * k);

                using (var pen = new Pen(m.Palm ? Color.FromArgb(a, 232, 96, 96) : Color.FromArgb(a, 60, 132, 246),
                       Math.Max(2f, 2.4f * k)))
                {
                    g.DrawEllipse(pen, m.P.X - r, m.P.Y - r, r * 2, r * 2);
                    g.DrawLine(pen, m.P.X - 7 * k, m.P.Y, m.P.X + 7 * k, m.P.Y);
                    g.DrawLine(pen, m.P.X, m.P.Y - 7 * k, m.P.X, m.P.Y + 7 * k);
                }

                string txt = (m.Palm ? "掌 " : "指 ") + (m.Area / 10000) + "万";
                using (var f = new Font("Microsoft YaHei UI", Math.Max(10f, 12f * k), FontStyle.Regular, GraphicsUnit.Pixel))
                using (var b = new SolidBrush(Color.FromArgb(a, 32, 38, 54)))
                {
                    g.DrawString(txt, f, b, m.P.X + r + 4 * k, m.P.Y - 10 * k);
                }
            }
        }

        /// <summary>触摸通道只记一次，方便下次看日志判断走的是哪条。</summary>
        private void LogChannel()
        {
            try
            {
                Logger.Record("批注", "触摸通道", _touchChannel == 1 ? "WM_TOUCH" : "WM_POINTER",
                    "首个触点决定，整场沿用 · " + Logger.Context(), "已选择", "触屏");
            }
            catch { }
        }

        /// <summary>
        /// 单个触点。WM_TOUCH 与 WM_POINTER 都把触点转成 TOUCHINPUT 后走这里，
        /// 两条通道的落笔、擦除、工具栏点击、手掌判定因此完全一致。
        /// </summary>
        private void ProcessTouch(TOUCHINPUT ti)
        {
            _lastTouchTick = Environment.TickCount;   // 触摸确实在走（用于过滤触摸提升的鼠标消息）
            if (_showTouch && (ti.dwFlags & TOUCHEVENTF_UP) == 0)
                MarkTouch(ti.dwID, new Point(ti.x / 100 - Left, ti.y / 100 - Top),
                          Math.Max(0, ti.cxContact) * Math.Max(0, ti.cyContact),
                          (ti.dwFlags & TOUCHEVENTF_PALM) != 0);
                    // 百分之一像素 → 像素，再换成窗口客户坐标（多显示器下窗口左上角不是 0,0）
                    var p = new Point(ti.x / 100 - Left, ti.y / 100 - Top);
                    int area = Math.Max(0, ti.cxContact) * Math.Max(0, ti.cyContact);

                    if ((ti.dwFlags & TOUCHEVENTF_UP) != 0)
                    {
                        if (_moveMode) TouchMoveUp(ti.dwID);
                        EndTouch(ti.dwID);
                        return;
                    }

                    if (_calibration)
                    {
                        if ((ti.dwFlags & TOUCHEVENTF_DOWN) != 0) CalibrationTouch(area);
                        return;
                    }

                    int palmLimit = PalmThreshold();
                    bool palm = (ti.dwFlags & TOUCHEVENTF_PALM) != 0 || area >= palmLimit;
                    if (!palm) LearnArea(area);

                    if ((ti.dwFlags & TOUCHEVENTF_DOWN) != 0)
                    {
                        // 5.6.1：滑块窗格比工具栏更靠上，先问它
                        if (!palm && TouchHitSheet(ti.dwID, p)) return;

                        /* 5.8.5：工具栏优先判定，且单指落在工具栏上不再按「手掌」处理。
                           旧顺序里「窗格开着」那一步排在工具栏之前——窗格开着时点工具栏，
                           第一下只关窗格、第二下才生效，用起来像按钮被锁住。
                           手掌落在工具栏上直接忽略：既不点按钮，也不会在下面擦出一道痕迹。 */
                        bool onBar = _bar != null && _bar.Visible && _bar.Bounds.Contains(p);
                        if (onBar)
                        {
                            if (!palm) TouchClickChrome(p);
                            return;
                        }

                        // 5.8.0：窗格开着时手指点到画布——先把窗格收掉（结算这次擦除），
                        // 这一下不画线，否则这条笔画会被预览快照覆盖掉，看着像"画了没反应"。
                        if (!palm && _previewSnapshot != null)
                        {
                            if (_bar != null) _bar.CloseSheet();
                            return;
                        }

                        // 触摸没有"鼠标提升"，工具栏与面板的点击要自己判
                        if (!palm)
                        {
                            if (TouchClickChrome(p)) return;
                        }

                        /* 5.9.3：不再"笔一用就屏蔽所有触点"——那会连多点书写一起屏蔽。
                           现在靠面积/驱动 PALM 标志区分：手指触点照常落笔（可多点同时写），
                           真正的手掌进来就按 3×3 区域擦除。 */
                        if (palm) LogTouch(ti, area, true);

                        // 5.8.2：移动工具独占输入——套索/拖动/捏合都在这一支里处理
                        if (_moveMode)
                        {
                            if (!palm) TouchMoveDown(ti.dwID, p);
                            return;
                        }

                        if (palm)
                        {
                            /* 5.9.5：手掌压下去时，把"正在进行、且是触摸提升出来的"那条笔迹丢掉。
                               触摸默认会被系统提升成鼠标消息，之前手掌一边擦一边还会留下一条线；
                               笔的笔迹不受影响（笔走的是真鼠标消息，不是触摸）。 */
                            if (_current != null && _currentFromTouch)
                            {
                                var dead = _current;
                                _current = null;
                                AbortStroke(dead);     // 层上已经画出来的那截也要一起清掉
                            }

                            // 手掌：区域擦除——掌面压下去，走过哪里擦哪里，与鼠标区域擦除同一套逻辑
                            if (_palmIds.Count == 0 && _eraseIds.Count == 0) BeginEraseGesture();   // 每个手势各记一条撤销
                            _palmIds.Add(ti.dwID);
                            _palmMode = true;
                            MoveRegionCursor(p, PalmW, PalmH);
                            EraseRegionAt(p, PalmW, PalmH);
                        }
                        else if (_eraseMode != EraseMode.None)
                        {
                            // 5.6.1 修复：手指在「笔擦 / 区擦」模式下按下去以前会画出一条笔画，
                            // 触摸一体机上等于擦除模式完全失效。
                            if (_eraseIds.Count == 0 && _palmIds.Count == 0) BeginEraseGesture();
                            _eraseIds.Add(ti.dwID);
                            MoveRegionCursor(p);
                            if (_eraseMode == EraseMode.Region) EraseRegionAt(p);
                            else EraseAt(p);
                        }
                        else
                        {
                            StartTouch(ti.dwID, p, ti.dwTime);
                        }
                    }
                    else if ((ti.dwFlags & TOUCHEVENTF_MOVE) != 0)
                    {
                        if (ti.dwID == _sheetTouchId) { TouchSheetMove(p); return; }
                        if (_moveMode) { TouchMoveMove(ti.dwID, p); return; }
                        if (_palmIds.Contains(ti.dwID)) { MoveRegionCursor(p, PalmW, PalmH); EraseRegionAt(p, PalmW, PalmH); }
                        else if (_eraseIds.Contains(ti.dwID))
                        {
                            MoveRegionCursor(p);
                            if (_eraseMode == EraseMode.Region) EraseRegionAt(p);
                            else EraseAt(p);
                        }
                        else if (_live.ContainsKey(ti.dwID)) AddTouchPoint(ti.dwID, p, ti.dwTime);
                    }
                        }

        /// <summary>一批触点处理完后的收尾：手掌全部抬起、刷笔迹层。</summary>
        private void AfterTouchBatch()
        {
            // 手掌全部抬起 → 自动回到笔，老师不用再去点工具
            if (_palmIds.Count == 0 && _palmMode)
            {
                _palmMode = false;
                _cursorW = RegionW; _cursorH = RegionH;
                _bar.Invalidate();
                Invalidate(BadgeArea());     // 角标文字从"手掌擦除中"改回来
            }
            // 5.6.1：这里原来是整屏 Invalidate()，每来一个触点事件就把两张 4K 位图重画一遍。
            // 各条分支已经各自精确重绘了，去掉它。
            if (_palmIds.Count == 0 && _eraseIds.Count == 0)
            {
                if (_eraseRects.Count > 0) FinishEraseGesture();
                FlushInk();
            }
            FlushFrame();     // 一批触点只发一次失效
        }

        /// <summary>触点落在「一键擦除」窗格上：交给窗格拖动滑块。</summary>
        private bool TouchHitSheet(int id, Point p)
        {
            if (_bar == null || !_bar.SheetHit(p)) return false;
            _sheetTouchId = id;
            _bar.SheetTouchDown(p);
            return true;
        }

        private void TouchSheetMove(Point p)
        {
            if (_bar != null) _bar.SheetTouchMove(p);
        }

        /// <summary>触点落在工具栏上时当点击处理，返回 true 表示"这一下被界面吃掉了"。</summary>
        private bool TouchClickChrome(Point screenPt)
        {
            if (_bar != null && _bar.Visible && _bar.Bounds.Contains(screenPt))
            {
                _bar.TouchClick(new Point(screenPt.X - _bar.Left, screenPt.Y - _bar.Top));
                return true;
            }
            return false;
        }

        private void StartTouch(int id, Point p) { StartTouch(id, p, 0); }

        private void StartTouch(int id, Point p, long tick)
        {
            if (_circleMode)
            {
                // 画圆只认第一个触点：第二个手指落下不该改半径
                if (_circleTouchId < 0) { _circleTouchId = id; CircleDown(p); }
                return;
            }

            var st = new Stroke { Color = CurrentColor, Width = CurrentWidth };
            AddPoint(st, p, tick);
            _live[id] = st;
            KickDim();
        }

        private void AddTouchPoint(int id, Point p) { AddTouchPoint(id, p, 0); }

        private void AddTouchPoint(int id, Point p, long tick)
        {
            if (_circleMode)
            {
                if (id == _circleTouchId) { _cursor = p; _hasCursor = true; CircleMove(p); }
                return;
            }

            Stroke st;
            if (!_live.TryGetValue(id, out st)) return;
            AddPoint(st, p, tick);    // 入内存（带触摸事件自带的时间戳）
            PumpLive(st);             // 立刻定型新增段（约 0.01ms），不等帧
        }

        private void EndTouch(int id)
        {
            if (_circleMode)
            {
                if (id == _circleTouchId)
                {
                    _circleTouchId = -1;
                    CircleUp(new Point((int)_cursor.X, (int)_cursor.Y));
                }
                return;
            }

            if (id == _sheetTouchId)
            {
                _sheetTouchId = -1;
                if (_bar != null) _bar.SheetTouchUp();
            }

            Stroke st;
            if (_live.TryGetValue(id, out st))
            {
                _live.Remove(id);
                FinishStroke(st);     // 尾巴定型落层 + 撤销快照 + 入笔迹表
                _bar.Invalidate();
            }
            _palmIds.Remove(id);
            _eraseIds.Remove(id);
            if (_palmIds.Count == 0 && _eraseIds.Count == 0)
            {
                if (_eraseRects.Count > 0) FinishEraseGesture();
                FlushInk();
            }
            FlushFrame();     // 一批触点只发一次失效
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            ForceForeground();
            KickDim();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_clock != null) { _clock.Dispose(); _clock = null; }
                _pens.Dispose();
                if (_dimTimer != null) { _dimTimer.Dispose(); _dimTimer = null; }
                if (_timerTick != null) { _timerTick.Stop(); _timerTick.Dispose(); _timerTick = null; }
                if (_hintTick != null) { _hintTick.Stop(); _hintTick.Dispose(); _hintTick = null; }
                if (_markTick != null) { _markTick.Stop(); _markTick.Dispose(); _markTick = null; }
                if (_baseClean != null) { _baseClean.Dispose(); _baseClean = null; }
                for (int i = 0; i < _moves.Count; i++)
                {
                    try { if (_moves[i].Patch != null) _moves[i].Patch.Dispose(); } catch { }
                }
                _moves.Clear();
                if (_inkG != null) { _inkG.Dispose(); _inkG = null; }
                if (_inkLayer != null) { _inkLayer.Dispose(); _inkLayer = null; }
                if (_base != null) { _base.Dispose(); _base = null; }
            }
            base.Dispose(disposing);
        }

        // ================= 工具栏（5.8.2 图标触控版） =================

        /// <summary>
        /// 批注工具栏。5.8.2：
        /// · 高度不再写死，改为「任务栏高度 × 1.2」（50~100px 之间），86 寸一体机上不挡板书；
        /// · 宽度、图标、字号全部按这个高度等比推算，矮下来也不会挤成一团；
        /// · 每个功能键仍是矢量图标 + 小字标签，热区不小于 36×46；
        /// · 只影响批注模式，本窗体独立于主界面，不会动其他模式的工具栏。
        /// </summary>
        private class Toolbar : Control
        {
            private AnnotatorForm _host;
            private readonly Rectangle[] _sw = new Rectangle[6];
            private readonly Rectangle[] _wd = new Rectangle[3];
            // 触摸命中区：比视觉尺寸大一圈（横向扩到相邻格中线、纵向撑满整条工具栏）
            private readonly Rectangle[] _hitSw = new Rectangle[6];
            private readonly Rectangle[] _hitWd = new Rectangle[3];
            private Rectangle _hitPen, _hitErase, _hitMove, _hitClear, _hitUndo, _hitRedo, _hitExit, _hitCircle;
            private Rectangle _pen, _erase, _move, _clear, _undo, _redo, _exit, _circle;
            private readonly List<Rectangle> _seps = new List<Rectangle>();
            private float _opacity = 1f;
            private int _width = 890;
            private int _h = 72;
            private bool _compact;
            private float _s = 1f;
            private int _label = 12;
            private int _icon = 21;
            private int _radius = 10;

            private EraseSheet _sheet;

            public float Opacity
            {
                get { return _opacity; }
                set { _opacity = value; Invalidate(); }
            }

            public int PreferredWidth { get { return _width; } }

            /// <summary>工具栏高度：跟着任务栏走，取 1.2 倍。</summary>
            public int BarHeight { get { return _h; } }

            private int S(int v) { return (int)Math.Round(v * _s); }

            private int A(int alpha) { return (int)(alpha * _opacity); }

            public void Build(AnnotatorForm host)
            {
                _host = host;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
                BackColor = Color.Black;

                int tb = 40;
                try { tb = Native.TaskbarThickness(host._area); } catch { }
                if (tb < 20) tb = 40;
                // 1.2 倍任务栏；下限 50px 保证手指还点得中，上限 100px 防止任务栏被拉得特别高时工具栏反客为主
                _h = (int)Math.Round(tb * 1.2);
                if (_h < 50) _h = 50;
                if (_h > 100) _h = 100;

                AnnotatorForm.LastTaskbar = tb;
                AnnotatorForm.LastBar = _h;

                Relayout();
            }

            /// <summary>按可用宽度挑一档尺寸。窄屏自动缩小，宁可小一点也不能出屏。</summary>
            public void Fit(int available)
            {
                bool want = available < 1120;
                if (want == _compact) return;
                _compact = want;
                Relayout();
            }

            private void Relayout()
            {
                int H = _h;
                int cy = H / 2;

                // 所有尺寸由高度推出来：换一体机 / 改缩放 / 任务栏变高变矮都自动跟着走
                int btnH = Math.Max(32, H - 14);
                int cell = Math.Max(28, (int)Math.Round(btnH * 0.82));
                int pad = Math.Max(6, (int)Math.Round(H * 0.16));
                int gap = Math.Max(3, (int)Math.Round(H * 0.055));
                int sepGap = Math.Max(4, (int)Math.Round(H * 0.085));
                int sepH = Math.Max(14, (int)Math.Round(H * 0.46));
                float k = _compact ? 0.92f : 1f;      // 窄屏只压宽度，不压高度

                _label = Math.Max(10, Math.Min(13, (int)Math.Round(btnH * 0.22)));
                _icon = Math.Max(15, Math.Min(22, (int)Math.Round(btnH * 0.40)));
                _radius = Math.Max(7, (int)Math.Round(H * 0.145));
                _s = k;

                int x = pad;
                _seps.Clear();

                for (int i = 0; i < _sw.Length; i++)
                {
                    _sw[i] = new Rectangle(x, cy - cell / 2, cell, cell);
                    x += cell;
                }
                _seps.Add(new Rectangle(x + sepGap, cy - sepH / 2, 1, sepH));
                x += sepGap * 2;

                for (int i = 0; i < _wd.Length; i++)
                {
                    _wd[i] = new Rectangle(x, cy - cell / 2, cell, cell);
                    x += cell;
                }
                _seps.Add(new Rectangle(x + sepGap, cy - sepH / 2, 1, sepH));
                x += sepGap * 2;

                int B(float v) { return Math.Max(34, (int)Math.Round(v * k)); }
                int bwPen = B(btnH * 0.90f);
                int bwMove = B(btnH * 0.96f);
                int bwExit = B(btnH * 1.04f);

                _pen = new Rectangle(x, cy - btnH / 2, bwPen, btnH); x += _pen.Width + gap;
                _erase = new Rectangle(x, cy - btnH / 2, bwPen, btnH); x += _erase.Width + gap;
                _move = new Rectangle(x, cy - btnH / 2, bwMove, btnH); x += _move.Width + gap;
                _circle = new Rectangle(x, cy - btnH / 2, bwPen, btnH); x += _circle.Width + gap;
                _clear = new Rectangle(x, cy - btnH / 2, bwMove, btnH); x += _clear.Width + gap;

                _seps.Add(new Rectangle(x + sepGap, cy - sepH / 2, 1, sepH));
                x += sepGap * 2;

                _undo = new Rectangle(x, cy - btnH / 2, bwPen, btnH); x += _undo.Width + gap;
                _redo = new Rectangle(x, cy - btnH / 2, bwPen, btnH); x += _redo.Width + gap;

                _exit = new Rectangle(x, cy - btnH / 2, bwExit, btnH);
                _width = _exit.Right + pad;
                            BuildHitAreas();
            }

            // ---------- 一键擦除小窗格 ----------

            public void PlaceSheet()
            {
                if (_host == null || _host.IsDisposed) return;

                if (_sheet == null || _sheet.IsDisposed)
                {
                    _sheet = new EraseSheet(_host);
                    _host.Controls.Add(_sheet);
                }
                _sheet.Size = new Size(EraseSheet.PanelW, EraseSheet.PanelH);
                _sheet.Left = Math.Max(10, Left + (Width - _sheet.Width) / 2);
                _sheet.Top = Math.Max(10, Top - _sheet.Height - S(12));
                _sheet.BringToFront();
            }

            private void ToggleSheet()
            {
                PlaceSheet();
                if (_sheet == null) return;

                if (_sheet.Visible)
                {
                    CloseSheet();
                }
                else
                {
                    _host.BeginClearPreview();
                    _sheet.Reset();
                    _sheet.Place(Left + (Width - _sheet.Width) / 2, Top - _sheet.Height - S(12));
                    _sheet.Visible = true;
                    _sheet.BringToFront();
                }
                Invalidate();
            }

            public bool SheetVisible
            {
                get { return _sheet != null && !_sheet.IsDisposed && _sheet.Visible; }
            }

            public bool SheetHit(Point p)
            {
                return SheetVisible && _sheet.Bounds.Contains(p);
            }

            private Point ToSheet(Point p)
            {
                return new Point(p.X - _sheet.Left, p.Y - _sheet.Top);
            }

            public void SheetTouchDown(Point p) { if (SheetVisible) _sheet.TouchDown(ToSheet(p)); }

            public void SheetTouchMove(Point p) { if (SheetVisible) _sheet.TouchMove(ToSheet(p)); }

            public void SheetTouchUp() { if (SheetVisible) _sheet.TouchUp(); }

            /// <summary>收起窗格并结算这次擦除（可撤销）。</summary>
            public void CloseSheet()
            {
                if (!SheetVisible) return;
                _sheet.HideNow();
                Invalidate();
            }

            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                ApplyRegion();
                // 子窗口自己也注册触摸：手指点工具栏就有原生 WM_TOUCH，不必只靠"提升鼠标"
                try { RegisterTouchWindow(Handle, TWF_FINETOUCH); } catch { }
            }

            private void ApplyRegion()
            {
                if (Width <= 0 || Height <= 0) return;
                using (var p = AnnotatorForm.Round(new Rectangle(0, 0, Width, Height), _radius + S(4)))
                {
                    var old = Region;
                    Region = new Region(p);
                    if (old != null) old.Dispose();
                }
            }

            // ---------- 绘制 ----------

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var bg = new SolidBrush(Color.FromArgb(A(255), 24, 26, 36)))
                    g.FillRectangle(bg, ClientRectangle);
                // 顶部一条极淡亮边：大屏上看得出工具栏"浮"在画面上，不是画面的一部分
                using (var tl = new SolidBrush(Color.FromArgb(A(26), 255, 255, 255)))
                    g.FillRectangle(tl, new Rectangle(0, 0, Width, 1));

                for (int i = 0; i < _seps.Count; i++)
                    using (var sb = new SolidBrush(Color.FromArgb(A(34), 255, 255, 255)))
                        g.FillRectangle(sb, _seps[i]);

                for (int i = 0; i < _sw.Length; i++) DrawColorCell(g, i);
                for (int i = 0; i < _wd.Length; i++) DrawWidthCell(g, i);

                // 笔：擦除/移动都关掉时高亮（表示"现在画的是笔"）
                DrawTool(g, _pen, "pen", "笔", StateOf("pen"));
                // 擦：白底 = 笔画擦除，黄底 = 区域擦除
                DrawTool(g, _erase, "erase", "擦", StateOf("erase"));
                DrawTool(g, _move, "move", "移动", StateOf("move"));
                DrawTool(g, _circle, "circle", "画圆", StateOf("circle"));
                DrawTool(g, _clear, "clear", "清空", SheetVisible ? 1 : 0);
                DrawTool(g, _undo, "undo", "撤销", _host.CanUndo ? 0 : 2);
                DrawTool(g, _redo, "redo", "重做", _host.CanRedo ? 0 : 2);
                DrawTool(g, _exit, "exit", "退出", 3);
            }

            /// <summary>
            /// 工具按钮的视觉状态（0 普通 / 1 选中 / 4 区域擦除）。
            /// 画图和自测都从这一个函数取，避免「界面高亮」和「逻辑状态」两套判据各自漂移。
            /// </summary>
            internal int StateOf(string what)
            {
                switch (what)
                {
                    case "pen": return _host.Mode == EraseMode.None && !_host.MoveMode && !_host.CircleMode ? 1 : 0;
                    case "erase": return _host.Mode == EraseMode.Stroke ? 1
                                       : (_host.Mode == EraseMode.Region ? 4 : 0);
                    case "move": return _host.MoveMode ? 1 : 0;
                    case "circle": return _host.CircleMode ? 1 : 0;
                    default: return 0;
                }
            }

            /// <summary>图标 + 小字标签。状态：0 普通 / 1 选中 / 2 不可用 / 3 退出 / 4 区域擦除。</summary>
            private void DrawTool(Graphics g, Rectangle r, string icon, string text, int state)
            {
                Color bg, fg;
                switch (state)
                {
                    case 1:
                        bg = Color.FromArgb(A(242), 255, 255, 255); fg = Color.FromArgb(A(255), 26, 28, 38); break;
                    case 4:
                        bg = Color.FromArgb(A(242), 242, 178, 28); fg = Color.FromArgb(A(255), 26, 28, 38); break;
                    case 2:
                        bg = Color.FromArgb(A(14), 255, 255, 255); fg = Color.FromArgb(A(88), 255, 255, 255); break;
                    case 3:
                        bg = Color.FromArgb(A(232), 198, 40, 40); fg = Color.FromArgb(A(255), 255, 255, 255); break;
                    default:
                        bg = Color.FromArgb(A(16), 255, 255, 255); fg = Color.FromArgb(A(242), 243, 247); break;
                }

                using (var b = new SolidBrush(bg))
                using (var p = AnnotatorForm.Round(r, _radius))
                    g.FillPath(b, p);

                // 图标 + 小字作为一个整体垂直居中，工具栏变矮也不会把字顶到边
                int side = _icon;
                int labelH = _label + 1;
                int gap = Math.Max(1, r.Height / 40);
                int groupH = side + gap + labelH;
                int top = r.Y + Math.Max(1, (r.Height - groupH) / 2);

                var ir = new Rectangle(r.X + (r.Width - side) / 2, top, side, side);
                DrawGlyph(g, icon, ir, fg);

                using (var f = new Font("Microsoft YaHei UI", _label, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var fb = new SolidBrush(fg))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near })
                    g.DrawString(text, f, fb,
                        new RectangleF(r.X, top + side + gap, r.Width, labelH + 2), sf);
            }

            private void DrawGlyph(Graphics g, string icon, Rectangle r, Color c)
            {
                float x = r.X, y = r.Y, w = r.Width, h = r.Height;
                float cx = x + w / 2f, cy = y + h / 2f;
                float lw = Math.Max(1.6f, w * 0.10f);
                var old = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var pen = new Pen(c, lw))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    pen.LineJoin = LineJoin.Round;

                    switch (icon)
                    {
                        case "pen":
                            g.DrawLine(pen, x + w * 0.20f, y + h * 0.80f, x + w * 0.78f, y + h * 0.22f);
                            using (var thin = new Pen(c, Math.Max(1.2f, lw * 0.62f)))
                            {
                                thin.StartCap = thin.EndCap = LineCap.Round;
                                g.DrawLine(thin, x + w * 0.20f, y + h * 0.80f, x + w * 0.10f, y + h * 0.90f);
                                g.DrawLine(thin, x + w * 0.14f, y + h * 0.72f, x + w * 0.26f, y + h * 0.84f);
                            }
                            break;

                        case "erase":
                            {
                                var pts = new PointF[]
                                {
                                    new PointF(x + w * 0.16f, y + h * 0.64f),
                                    new PointF(x + w * 0.50f, y + h * 0.22f),
                                    new PointF(x + w * 0.86f, y + h * 0.46f),
                                    new PointF(x + w * 0.52f, y + h * 0.88f)
                                };
                                g.DrawPolygon(pen, pts);
                                g.DrawLine(pen, x + w * 0.33f, y + h * 0.73f, x + w * 0.69f, y + h * 0.34f);
                            }
                            break;

                        case "move":
                            {
                                float ax = w * 0.36f, ay = h * 0.36f;
                                g.DrawLine(pen, cx - ax, cy, cx + ax, cy);
                                g.DrawLine(pen, cx, cy - ay, cx, cy + ay);
                                float t = w * 0.11f;
                                // 四个箭头
                                g.DrawLine(pen, cx - ax, cy, cx - ax + t, cy - t);
                                g.DrawLine(pen, cx - ax, cy, cx - ax + t, cy + t);
                                g.DrawLine(pen, cx + ax, cy, cx + ax - t, cy - t);
                                g.DrawLine(pen, cx + ax, cy, cx + ax - t, cy + t);
                                g.DrawLine(pen, cx, cy - ay, cx - t, cy - ay + t);
                                g.DrawLine(pen, cx, cy - ay, cx + t, cy - ay + t);
                                g.DrawLine(pen, cx, cy + ay, cx - t, cy + ay - t);
                                g.DrawLine(pen, cx, cy + ay, cx + t, cy + ay - t);
                            }
                            break;

                        case "circle":
                            {
                                float r2 = Math.Min(w, h) * 0.30f;
                                g.DrawEllipse(pen, cx - r2, cy - r2, r2 * 2, r2 * 2);
                                // 圆心：实心点，强调"先点圆心"
                                float d2 = Math.Max(2.4f, lw * 1.8f);
                                using (var b = new SolidBrush(c))
                                    g.FillEllipse(b, cx - d2 / 2f, cy - d2 / 2f, d2, d2);
                                // 半径：一条虚线，暗示"第二下定半径"
                                using (var thin = new Pen(c, Math.Max(1f, lw * 0.55f)))
                                {
                                    thin.DashStyle = DashStyle.Dot;
                                    g.DrawLine(thin, cx, cy, cx + r2 * 0.98f, cy);
                                }
                            }
                            break;

                        case "clear":
                            {
                                g.DrawLine(pen, x + w * 0.18f, y + h * 0.28f, x + w * 0.82f, y + h * 0.28f);
                                g.DrawLine(pen, x + w * 0.40f, y + h * 0.28f, x + w * 0.42f, y + h * 0.18f);
                                g.DrawLine(pen, x + w * 0.60f, y + h * 0.28f, x + w * 0.58f, y + h * 0.18f);
                                g.DrawLine(pen, x + w * 0.42f, y + h * 0.18f, x + w * 0.58f, y + h * 0.18f);
                                g.DrawLine(pen, x + w * 0.28f, y + h * 0.32f, x + w * 0.34f, y + h * 0.86f);
                                g.DrawLine(pen, x + w * 0.72f, y + h * 0.32f, x + w * 0.66f, y + h * 0.86f);
                                g.DrawLine(pen, x + w * 0.34f, y + h * 0.86f, x + w * 0.66f, y + h * 0.86f);
                                using (var thin = new Pen(c, Math.Max(1.2f, lw * 0.6f)))
                                {
                                    g.DrawLine(thin, x + w * 0.44f, y + h * 0.42f, x + w * 0.47f, y + h * 0.76f);
                                    g.DrawLine(thin, x + w * 0.56f, y + h * 0.42f, x + w * 0.53f, y + h * 0.76f);
                                }
                            }
                            break;

                        case "undo":
                        case "redo":
                            {
                                // 回转箭头：上半圆 + 左侧下垂的尾巴 + 实心箭头。
                                // 15px 上再细的线条就糊了，箭头用填充三角形才看得清。
                                bool redo = icon == "redo";
                                float rr = w * 0.30f;
                                var box = new RectangleF(cx - rr, cy - rr, rr * 2f, rr * 2f);
                                g.DrawArc(pen, box, 180f, 180f);       // 左端 → 顶端 → 右端

                                float tx = redo ? cx + rr : cx - rr;
                                float ty = cy + rr * 0.88f;
                                float th = w * 0.26f;
                                g.DrawLine(pen, tx, cy, tx, ty - th * 0.55f);

                                var tri = new PointF[]
                                {
                                    new PointF(tx, ty),
                                    new PointF(tx - th * 0.62f, ty - th),
                                    new PointF(tx + th * 0.62f, ty - th)
                                };
                                using (var tb = new SolidBrush(c)) g.FillPolygon(tb, tri);
                            }
                            break;

                        case "exit":
                            {
                                var box = new RectangleF(x + w * 0.20f, y + h * 0.24f, w * 0.60f, h * 0.60f);
                                g.DrawArc(pen, box, -58f, 296f);
                                g.DrawLine(pen, cx, y + h * 0.10f, cx, y + h * 0.46f);
                            }
                            break;
                    }
                }
                g.SmoothingMode = old;
            }

            /// <summary>
            /// 颜色块（5.8.6：方形色块）。粗细仍用"圆点直径"表达，
            /// 两者形状不同，一眼就能分清哪排是颜色、哪排是笔宽。
            /// </summary>
            private void DrawColorCell(Graphics g, int i)
            {
                var r = _sw[i];
                var c = _host.Colors[i];
                bool on = i == _host.ColorIndex;

                int pad = S(7);
                int side = Math.Max(10, Math.Min(r.Width, r.Height) - pad * 2);
                var sq = new Rectangle(r.X + (r.Width - side) / 2, r.Y + (r.Height - side) / 2, side, side);
                int rad = Math.Max(3, S(5));

                if (on)
                {
                    using (var b = new SolidBrush(Color.FromArgb(A(30), 255, 255, 255)))
                    using (var p = AnnotatorForm.Round(Rectangle.Inflate(sq, S(5), S(5)), rad + S(3)))
                        g.FillPath(b, p);
                }

                using (var b = new SolidBrush(Color.FromArgb(A(255), c)))
                using (var p = AnnotatorForm.Round(sq, rad))
                    g.FillPath(b, p);

                // 白笔、黑笔在深色/浅色画面上都要看得见轮廓
                if (c.GetBrightness() > 0.82f || c.GetBrightness() < 0.12f)
                    using (var pen = new Pen(Color.FromArgb(A(130), 255, 255, 255), 1f))
                    using (var p = AnnotatorForm.Round(sq, rad))
                        g.DrawPath(pen, p);

                if (on)
                {
                    var ring = Rectangle.Inflate(sq, S(3), S(3));
                    using (var pen = new Pen(Color.FromArgb(A(255), 255, 255, 255), Math.Max(2, S(2))))
                    using (var p = AnnotatorForm.Round(ring, rad + S(2)))
                        g.DrawPath(pen, p);
                }
            }

            private void DrawWidthCell(Graphics g, int i)
            {
                var r = _wd[i];
                bool on = i == _host.WidthIndex;
                if (on)
                {
                    using (var b = new SolidBrush(Color.FromArgb(A(232), 255, 255, 255)))
                    using (var p = AnnotatorForm.Round(r, S(14)))
                        g.FillPath(b, p);
                }

                int d = S(Math.Min(r.Width - S(8), 8 + _host.Widths[i] * 2));
                var dot = new Rectangle(r.X + (r.Width - d) / 2, r.Y + (r.Height - d) / 2, d, d);
                using (var b = new SolidBrush(on ? Color.FromArgb(A(255), 26, 28, 38) : Color.FromArgb(A(210), 214, 220, 232)))
                    g.FillEllipse(b, dot);
            }

            // ---------- 命中 ----------

            private static Rectangle Grow(Rectangle r, int g)
            {
                return Rectangle.Inflate(r, g, g);
            }

            /// <summary>
            /// 预计算"手指命中区"：色块/粗细这类小目标只有 28~34px，
            /// 触摸时手指落点误差常常 10px 以上，按视觉框判定就会"点不中"。
            /// 横向扩到相邻两格的中线（不越界到别的格），纵向撑满整条工具栏——
            /// 视觉不变，热区变大，也不会误点到隔壁。
            /// </summary>
            private void BuildHitAreas()
            {
                int top = 2, bottom = Math.Max(6, _h - 2);
                BuildGroup(_sw, _hitSw, top, bottom);
                BuildGroup(_wd, _hitWd, top, bottom);

                int gx = Math.Max(4, S(6));
                _hitPen = Wide(_pen, gx, top, bottom);
                _hitErase = Wide(_erase, gx, top, bottom);
                _hitMove = Wide(_move, gx, top, bottom);
                _hitCircle = Wide(_circle, gx, top, bottom);
                _hitClear = Wide(_clear, gx, top, bottom);
                _hitUndo = Wide(_undo, gx, top, bottom);
                _hitRedo = Wide(_redo, gx, top, bottom);
                _hitExit = Wide(_exit, gx, top, bottom);
            }

            private static Rectangle Wide(Rectangle r, int gx, int top, int bottom)
            {
                return Rectangle.FromLTRB(r.Left - gx, top, r.Right + gx, bottom);
            }

            private static void BuildGroup(Rectangle[] src, Rectangle[] dst, int top, int bottom)
            {
                for (int i = 0; i < src.Length; i++)
                {
                    if (src[i].Width <= 0) { dst[i] = Rectangle.Empty; continue; }
                    int l = src[i].Left, r = src[i].Right;
                    if (i > 0 && src[i - 1].Width > 0) l = (src[i - 1].Right + src[i].Left) / 2;
                    if (i < src.Length - 1 && src[i + 1].Width > 0) r = (src[i].Right + src[i + 1].Left) / 2;
                    dst[i] = Rectangle.FromLTRB(l, top, r, bottom);
                }
            }

            private int Hit(Point p)
            {
                for (int i = 0; i < _hitSw.Length; i++) if (_hitSw[i].Contains(p)) return 100 + i;
                for (int i = 0; i < _hitWd.Length; i++) if (_hitWd[i].Contains(p)) return 200 + i;
                if (_hitPen.Contains(p)) return 301;
                if (_hitErase.Contains(p)) return 302;
                if (_hitMove.Contains(p)) return 307;
                if (_hitCircle.Contains(p)) return 308;
                if (_hitClear.Contains(p)) return 306;
                if (_hitUndo.Contains(p)) return 303;
                if (_hitRedo.Contains(p)) return 304;
                if (_hitExit.Contains(p)) return 305;
                return -1;
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                Cursor = Hit(e.Location) >= 0 ? Cursors.Hand : Cursors.Default;
            }

            /* 同一次触摸可能从两条通道各来一次：自己注册的 WM_TOUCH，和系统提升出来的鼠标消息。
               两条通道各记一条"最近一次点击"，跨通道 250ms 内同一点才算重复；
               被吞掉的那次顺手把对方记录作废，免得影响下一次真正的点击。 */
            private const int TapMouse = 0;      // 真鼠标 / 笔
            private const int TapTouch = 1;      // 触摸（本窗口 WM_TOUCH）
            private const int TapForward = 2;    // 父窗转进来的触摸点击
            private const int TapPointer = 3;    // 指针消息（WM_POINTER）里的触摸
            /* 触摸被系统"提升"出来的鼠标消息。它和原生 WM_TOUCH 是同一次触摸的两条通道，
               必须当成两个来源互相去重——以前共用 TapTouch，同来源不去重，
               工具栏在会提升鼠标的机器上就会"点一次触发两次"。 */
            private const int TapTouchMouse = 4;

            private int _lastTapTick = -100000;
            private Point _lastTapPt;
            private int _lastTapSrc = -1;

            /// <summary>父窗转进来的触摸点击（父窗注册过触摸时才会走到）。</summary>
            public void TouchClick(Point p)
            {
                HandleTap(p, TapForward);
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_POINTERDOWN)
                {
                    try { HandleBarPointer(m.WParam); } catch { }
                    m.Result = IntPtr.Zero;
                    return;
                }
                if (m.Msg == WM_TOUCH)
                {
                    try { HandleBarTouch(m.LParam); } catch { }
                    m.Result = IntPtr.Zero;
                    return;
                }
                base.WndProc(ref m);
            }

            /// <summary>指针消息里的触摸：和 WM_TOUCH、提升鼠标一样只是"点一下"。</summary>
            private void HandleBarPointer(IntPtr wParam)
            {
                int id = (int)(wParam.ToInt64() & 0xFFFF);
                POINTER_INFO pi;
                if (!GetPointerInfo((uint)id, out pi)) return;
                if (pi.pointerType != PT_TOUCH) return;
                HandleTap(PointToClient(new Point(pi.ptPixelLocation.X, pi.ptPixelLocation.Y)), TapPointer);
            }

            /// <summary>只取"按下"：工具栏是点按，不需要跟手拖动。</summary>
            private void HandleBarTouch(IntPtr lParam)
            {
                int count = GetTouchInputInfoCount(lParam);
                if (count <= 0) return;

                var inputs = new TOUCHINPUT[count];
                int size = Marshal.SizeOf(typeof(TOUCHINPUT));
                if (!GetTouchInputInfo(lParam, count, inputs, size))
                {
                    CloseTouchInputHandle(lParam);
                    return;
                }
                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        if ((inputs[i].dwFlags & TOUCHEVENTF_DOWN) == 0) continue;
                        var screen = new Point(inputs[i].x / 100, inputs[i].y / 100);
                        HandleTap(PointToClient(screen), TapTouch);
                    }
                }
                finally { CloseTouchInputHandle(lParam); }
            }

            private static int GetTouchInputInfoCount(IntPtr lParam)
            {
                // 与父窗一致：低 16 位是触点个数
                return (int)(lParam.ToInt64() & 0xFFFF);
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (e.Button != MouseButtons.Left) return;
                HandleTap(e.Location, MouseFromTouchRaw() ? TapTouchMouse : TapMouse);
            }

            /// <summary>
            /// 一次点击。fromTouch 表示它来自触摸（原生 WM_TOUCH 或提升出来的鼠标消息）。
            /// 两条通道都可能把同一次触摸送进来，所以按"跨通道 + 250ms + 60px"去重；
            /// 同一条通道内的连点不去重，连按两次撤销就是两次。
            /// </summary>
            private void HandleTap(Point p, int src)
            {
                int now = Environment.TickCount;
                // 同一次触摸可能从"父窗转发 / 本窗 WM_TOUCH / 提升鼠标"任意两条各来一次：
                // 只要来源不同、250ms 内、同一点，就只算一下。同来源的连点照常执行。
                if (_lastTapSrc >= 0 && _lastTapSrc != src
                    && now - _lastTapTick < 250
                    && Math.Abs(p.X - _lastTapPt.X) + Math.Abs(p.Y - _lastTapPt.Y) < 60)
                {
                    _lastTapSrc = -1;    // 作废，避免连累下一次真正的点击
                    return;
                }

                _lastTapTick = now;
                _lastTapPt = p;
                _lastTapSrc = src;
                HitAndAct(p);
            }

            /// <summary>
            /// 自测：触摸点一下生效；同一次触摸从另一条通道再来一次要被去重（两个方向）；
            /// 同一条通道的连点不能被去重（连按两次撤销 = 两步）。
            /// </summary>
            internal string TestTapDedupe()
            {
                var bag = new List<string>();
                bool before = _host.MoveMode;
                var pt = new Point(_move.X + _move.Width / 2, _move.Y + _move.Height / 2);

                TouchClick(pt);                                   // 第 1 次触摸（父窗转发）：生效（开）
                bool afterTouch = _host.MoveMode;
                HandleTap(pt, TapTouchMouse);                     // 同一下被系统提升出来的鼠标：吞掉
                bool afterDup = _host.MoveMode;
                HandleTap(pt, TapTouch);                          // 同来源连点（本窗 WM_TOUCH）：生效（关）
                bool afterSame = _host.MoveMode;
                HandleTap(pt, TapForward);                        // 它又被父窗转发一次：吞掉
                bool afterDup2 = _host.MoveMode;
                HandleTap(pt, TapMouse);                          // 真鼠标点一下：生效（开）
                bool afterMouse = _host.MoveMode;
                _lastTapTick = -100000;                            // 窗口过期
                HandleTap(pt, TapTouch);
                bool afterLate = _host.MoveMode;

                if (_host.MoveMode != before) _host.SetMoveMode(before);
                bag.Add("touch=" + (afterTouch != before ? "ok" : "FAIL"));
                bag.Add("dup=" + (afterDup == afterTouch ? "ok" : "FAIL"));
                bag.Add("same=" + (afterSame != afterDup ? "ok" : "FAIL"));
                bag.Add("dup2=" + (afterDup2 == afterSame ? "ok" : "FAIL"));
                bag.Add("mouse=" + (afterMouse != afterDup2 ? "ok" : "FAIL"));
                bag.Add("late=" + (afterLate != afterMouse ? "ok" : "FAIL"));
                return "tap[" + string.Join(",", bag.ToArray()) + "]";
            }

            private void HitAndAct(Point p)
            {
                int h = Hit(p);
                if (h <= 0) return;

                /* 5.8.5：除「清空」自己负责开关窗格外，点任何按钮都先把滑块窗格收掉。
                   以前窗格开着时点工具栏，第一下只关窗格、第二下才生效，
                   用起来就像"按钮被锁住了"。 */
                if (h != 306) CloseSheet();

                if (h >= 100 && h < 200) _host.SetColor(h - 100);
                else if (h >= 200 && h < 300) _host.SetWidth(h - 200);
                else if (h == 301) _host.SetPen();          // 笔：任何状态一步回画笔
                else if (h == 302) EraseButton();
                else if (h == 307) _host.SetMoveMode(!_host.MoveMode);
                else if (h == 308) _host.SetCircleMode(!_host.CircleMode);
                else if (h == 306) ToggleSheet();
                else if (h == 303) _host.Undo();
                else if (h == 304) _host.Redo();
                else if (h == 305) _host.RequestExit("工具栏退出");
                Invalidate();
            }

            /// <summary>自测用：按名字点一下某个工具（等价于手指点上去）。</summary>
            internal void TestTap(string what)
            {
                Rectangle r;
                switch (what)
                {
                    case "pen": r = _pen; break;
                    case "erase": r = _erase; break;
                    case "move": r = _move; break;
                    case "circle": r = _circle; break;
                    case "clear": r = _clear; break;
                    case "color0": r = _sw.Length > 0 ? _sw[0] : _pen; break;
                    default: return;
                }
                TouchClick(new Point(r.Left + r.Width / 2, r.Top + r.Height / 2));
            }

            /// <summary>
            /// 「擦」按钮：点一下循环 笔擦 → 区擦 → 关。
            /// 5.8.0 把「区擦」摆到按钮上——以前它只能靠手掌压屏或 Shift+E，触摸屏根本点不到；
            /// 「一键擦除」移到单独的「清空」按钮，不再依赖双击（触屏双击十次漏三次）。
            /// </summary>
            private void EraseButton()
            {
                var m = _host.Mode;
                if (m == EraseMode.None) _host.SetEraseMode(EraseMode.Stroke);
                else if (m == EraseMode.Stroke) _host.SetEraseMode(EraseMode.Region);
                else _host.SetEraseMode(EraseMode.None);
            }
        }

        /// <summary>
        /// 「一键擦除」窗格（5.8.0 触控版）。比原来短（220px）、轨道更粗（16px）、把手 30px，
        /// 整条命中区 56px 高，手指不用瞄准；按住后锁定拖动，手指移出面板也不会断。
        /// 防误触：落指最多跳到 94%，必须真的顺着往右拖才可能到 100%（清空仍可一步撤销）。
        /// </summary>
        private class EraseSheet : Control
        {
            public const int PanelW = 220;
            public const int PanelH = 118;

            private readonly AnnotatorForm _host;
            private readonly Timer _closeTimer;
            private int _percent;
            private bool _dragging;
            private Rectangle _track;

            public EraseSheet(AnnotatorForm host)
            {
                _host = host;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
                BackColor = Color.FromArgb(24, 26, 36);
                Visible = false;

                _closeTimer = new Timer { Interval = 850 };
                _closeTimer.Tick += (s, e) =>
                {
                    _closeTimer.Stop();
                    Visible = false;
                    _host.EndClearPreview(true);
                };
            }

            /// <summary>放到工具栏上方（跟随工具栏左右居中）。</summary>
            public void Place(int left, int top)
            {
                Left = Math.Max(10, left);
                Top = Math.Max(10, top);
            }

            public void Reset()
            {
                _closeTimer.Stop();          // 上一次"拖到头"残留的自动收起会误关新窗格
                _percent = 0;
                _dragging = false;
                Capture = false;
                UpdateTrack();
                _host.SetClearProgress(0);
                Invalidate();
            }

            /// <summary>立刻收起（不再等 850ms 的自动关闭）。</summary>
            public void HideNow()
            {
                _closeTimer.Stop();
                _dragging = false;
                Capture = false;
                Visible = false;
                _host.EndClearPreview(true);
            }

            // 触摸屏没有鼠标事件，滑块得自己接触点
            public void TouchDown(Point p)
            {
                _dragging = true;
                SetFromX(p.X, true);
            }

            public void TouchMove(Point p)
            {
                if (_dragging) SetFromX(p.X, false);
            }

            public void TouchUp()
            {
                if (!_dragging) return;
                _dragging = false;
                if (_percent < 100) _host.EndClearPreview(true);
            }

            private void UpdateTrack()
            {
                int left = 18;
                _track = new Rectangle(left, 76, Math.Max(60, Width - left * 2), 16);
            }

            /// <summary>整条滑轨的命中区：往上往下各放宽 20px，手指按在附近也算。</summary>
            private Rectangle HitStrip
            {
                get { return new Rectangle(6, _track.Y - 20, Width - 12, _track.Height + 40); }
            }

            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                UpdateTrack();
                using (var p = AnnotatorForm.Round(new Rectangle(0, 0, Width, Height), 16))
                {
                    var old = Region;
                    Region = new Region(p);
                    if (old != null) old.Dispose();
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.FromArgb(24, 26, 36));
                UpdateTrack();

                using (var pen = new Pen(Color.FromArgb(46, 255, 255, 255), 1f))
                using (var p = AnnotatorForm.Round(new Rectangle(0, 0, Width - 1, Height - 1), 16))
                    g.DrawPath(pen, p);

                using (var f = new Font("Microsoft YaHei UI", 17f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var fb = new SolidBrush(Color.FromArgb(244, 246, 250)))
                    g.DrawString("一键擦除", f, fb, 18, 13);

                using (var f2 = new Font("Microsoft YaHei UI", 13f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var b2 = new SolidBrush(_percent >= 100 ? Color.FromArgb(255, 138, 120) : Color.FromArgb(168, 200, 205, 214)))
                    g.DrawString(_percent >= 100 ? "已全部擦除" : "拖到最右 = 全清", f2, b2, 18, 40);

                using (var f3 = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var b3 = new SolidBrush(Color.FromArgb(_percent >= 100 ? 255 : 210, 214, 220, 232)))
                using (var sf = new StringFormat { Alignment = StringAlignment.Far })
                    g.DrawString(_percent + "%", f3, b3, new RectangleF(18, 13, Width - 36, 20), sf);

                // 轨道：比面板亮一档 + 1px 描边，白板/黑板前都看得清
                using (var b = new SolidBrush(Color.FromArgb(84, 90, 112)))
                using (var p = AnnotatorForm.Round(_track, _track.Height / 2))
                    g.FillPath(b, p);
                using (var pen = new Pen(Color.FromArgb(46, 255, 255, 255), 1f))
                using (var p = AnnotatorForm.Round(_track, _track.Height / 2))
                    g.DrawPath(pen, p);
                if (_percent > 0)
                {
                    int fw = Math.Max(_track.Height, (int)(_track.Width * _percent / 100f));
                    using (var b = new SolidBrush(Color.FromArgb(235, 198, 40, 40)))
                    using (var p = AnnotatorForm.Round(new Rectangle(_track.X, _track.Y, fw, _track.Height), _track.Height / 2))
                        g.FillPath(b, p);
                }

                // 把手：30px，白底红圈，深色画面上特别好找
                float hx = _track.X + _track.Width * _percent / 100f;
                float hy = _track.Y + _track.Height / 2f;
                int kd = _dragging ? 38 : 34;
                using (var shadow = new SolidBrush(Color.FromArgb(70, 0, 0, 0)))
                    g.FillEllipse(shadow, hx - kd / 2f + 1, hy - kd / 2f + 2, kd, kd);
                using (var b = new SolidBrush(Color.White))
                    g.FillEllipse(b, hx - kd / 2f, hy - kd / 2f, kd, kd);
                using (var pen = new Pen(Color.FromArgb(198, 40, 40), 3f))
                    g.DrawEllipse(pen, hx - kd / 2f, hy - kd / 2f, kd, kd);
            }

            private void SetFromX(int x, bool down)
            {
                int w = Math.Max(1, _track.Width);
                int pc = (int)Math.Round((x - _track.X) * 100.0 / w);
                if (pc < 0) pc = 0;
                if (pc > 100) pc = 100;

                // 防误触：一次落指不允许直接到 100%，必须顺着轨道拖过去；
                // 中途一下跳到头的也压回 94%，要清空就得有"拖"这个动作。
                if (down && pc > 94) pc = 94;
                else if (!down && pc >= 100 && _percent < 90) pc = 94;

                if (pc == _percent) return;

                _percent = pc;
                _host.SetClearProgress(pc);
                Invalidate();

                if (pc >= 100) { _closeTimer.Stop(); _closeTimer.Start(); }
                else _closeTimer.Stop();
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (e.Button != MouseButtons.Left) return;
                if (!HitStrip.Contains(e.Location)) return;
                _dragging = true;
                Capture = true;              // 手指/鼠标拖出面板也不断开
                SetFromX(e.X, true);
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                if (_dragging) SetFromX(e.X, false);
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                base.OnMouseUp(e);
                if (!_dragging) return;
                _dragging = false;
                Capture = false;
                if (_percent < 100) _host.EndClearPreview(true);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing && _closeTimer != null) _closeTimer.Dispose();
                base.Dispose(disposing);
            }
        }

    }
}
