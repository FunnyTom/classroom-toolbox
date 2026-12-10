using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ClassPicker
{
    /// <summary>程序总控：窗口、小球、托盘、设置全部在这里协调。</summary>
    internal class App
    {
        public static App Instance;

        public AppState State;
        public MainForm Main;
        public BallForm Ball;
        public bool Quitting;

        // 仅内部自测用
        public string ShotPath;
        public string ShotPage;
        public string ShotScreenPath;
        public bool ForceExpand;
        public bool? ForceBig;
        public double ForceZoom;      // 内部自测：模拟系统把页面放大到该倍数（0 = 不模拟）
        public string BallTestEdge;   // 内部自测：left / right
        public string BallTestOut;
        public string LogTestDir;     // 内部自测：日志写到这里，导出也不弹对话框
        public string DiagTestDir;    // 内部自测：启动后直接导出诊断日志到该目录并退出
        public string PanelTestOut;   // 内部自测：批注中点球的完整流程截图
        public string WarmTestOut;    // 内部自测：窗口隐藏/屏外/可见三态的帧率与首帧对比
        public string SelfTestDir;    // 内部自测：跑一遍功能自检，写出报告后退出
        public string OpenProbeDir;   // 内部自测：点球展开过程逐帧截图，检查"先空白再出内容"
        public string AnnoPlayDir;    // 内部自测：批注里造笔迹 + 移动图块，验证截图与移动工具
        private string _annoPlayProbe = "";

        /// <summary>悬浮球停靠在哪一侧。None = 自由停留（不吸附、不半隐）。</summary>
        public enum DockSide { None = 0, Left = 1, Right = 2 }

        public bool BallHidden;
        public DockSide BallDock;
        public bool BallBusy;

        private NotifyIcon _tray;
        private Timer _hideTimer;
        private Timer _hotTimer;      // 半隐时轮询鼠标是否靠到屏幕边缘那一块，靠近就探头
        private int _lastHotReveal;
        private Timer _animTimer;
        private Point _animFrom;
        private Point _animTo;
        private DateTime _animStart;
        private int _animMs;

        private const string RUN_KEY = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RUN_NAME = "课堂工具箱";

        private int PEEK { get { return Metrics.Px(Metrics.Peek); } }

        // ---------------- 界面缩放（4.0.0：一个因子决定一切） ----------------

        /// <summary>设置页的手动档位。写入时统一量化到 5% 粒度，所以这里只是常用值。</summary>
        public static readonly double[] UI_STEPS = { 0.85, 1.0, 1.15, 1.3, 1.5, 1.8 };

        /// <summary>界面整体比例：1 个设计像素 = 多少个屏幕物理像素（真相源在 Layout）。</summary>
        public double UiScale { get { return Metrics.Scale; } }

        public bool UiScaleAuto { get { return State == null || State.uiScale <= 0.01; } }

        /// <summary>窗口当前所在屏幕的工作区；窗口还没出来就用主屏。</summary>
        private Rectangle CurrentWorkArea()
        {
            try
            {
                if (Main != null && Main.Visible)
                    return Screen.FromPoint(new Point(Main.Left + Main.Width / 2, Main.Top + Main.Height / 2)).WorkingArea;
            }
            catch { }
            return Screen.PrimaryScreen.WorkingArea;
        }

        /// <summary>
        /// 设置界面大小。userValue = 0 表示自动（按屏幕工作区推算）。
        /// 窗口、字号、悬浮球、吸附距离都由 Metrics.Scale 推导，改一个数全部跟着走。
        /// </summary>
        public void ApplyUiScale(double userValue)
        {
            State.uiScale = userValue > 0.01 ? Metrics.Quantize(userValue) : 0;
            State.Save();
            RecheckAutoScale();

            Logger.Record("设置", "界面大小",
                UiScaleAuto ? "自动 " + (int)Math.Round(UiScale * 100) + "%" : (int)Math.Round(UiScale * 100) + "%",
                "界面比例 " + UiScale.ToString("0.##") + "，窗口 " +
                (Main != null ? Main.Width + "×" + Main.Height : "-") +
                "，屏幕工作区 " + CurrentWorkArea().Width + "×" + CurrentWorkArea().Height,
                "已应用", "界面按钮");
        }

        /// <summary>
        /// 屏幕分辨率、系统缩放、所在显示器任一变化时调用：
        /// 自动档按新工作区重算比例，然后把窗口尺寸、网页缩放、悬浮球一次性对齐。
        /// </summary>
        public void RecheckAutoScale()
        {
            if (Main == null || State == null) return;

            var wa = CurrentWorkArea();
            double s = UiScaleAuto ? Metrics.AutoScale(wa) : State.uiScale;
            bool changed = Math.Abs(s - Metrics.Scale) > 0.001;
            Metrics.Scale = s;

            if (!Main.Fullscreen)
            {
                // 即使比例没变也重设一次：换屏 / 改系统缩放时，Windows 会把窗口的物理尺寸跟着缩放，
                // 不重设就会偏离设计稿。
                Main.ApplyMode(State.big, true);
            }
            Main.ApplyZoom();      // 请页面重新上报 dpr，按新目标对齐

            if (Ball != null)
            {
                Ball.ApplyScale();
                if (Ball.Visible) SettleBall(false, 0);
            }

            if (changed)
            {
                Logger.Record("程序", "屏幕自适应",
                    UiScaleAuto ? "自动档" : "手动档",
                    "界面比例 → " + s.ToString("0.##") + "，窗口 " + Main.Width + "×" + Main.Height +
                    "，工作区 " + wa.Width + "×" + wa.Height,
                    "已调整", "系统");
                SendSync();   // 让设置页显示「当前 xx%」
            }
        }

        public App()
        {
            Instance = this;
        }

        // ---------------- 启动 ----------------

        public void Start()
        {
            State = AppState.Load();

            /* 5.10.15：默认音量改成 30%（2026-12-07 用户规定）。
               沿用之前的做法：老数据一律迁到新默认值，不做"保留用户自调值"的判断。
               volRev 升到 2，装过 5.9.7~5.10.14（volRev=1 / 20%）的机器也会跟着升上来。 */
            if (State.volRev < 2)
            {
                State.volRev = 2;
                State.volume = 0.3;
                try { Logger.Record("设置", "音量默认值迁移", "→ 30%", "默认音量改为 30%", "已迁移", "系统"); } catch { }
                try { State.Save(); } catch { }
            }

            if (ForceBig.HasValue) State.big = ForceBig.Value;

            // 界面比例：手动档位优先，否则按「窗口记忆位置所在屏幕」的工作区推算
            {
                var wa0 = StartWorkArea();
                Metrics.Scale = State.uiScale > 0.01 ? Metrics.Quantize(State.uiScale) : Metrics.AutoScale(wa0);
            }

            if (!string.IsNullOrEmpty(LogTestDir))
            {
                Logger.DirOverride = LogTestDir;
                Logger.Enabled = true;
            }
            Logger.PruneAsync();          // 5.8.3：清旧日志改后台，不占启动时间
            AnnotateArchive.Start(State);

            Main = new MainForm();
            Main.ApplyMode(State.big, false);
            Main.Location = InitialMainLocation();
            Main.Visible = false;

            // 强制创建窗口句柄：热键注册挂在 OnHandleCreated 上，而球状态下窗口从不显示，
            // 句柄就一直不创建 —— 结果"收成小球后热键失效"（4.1.1 已存在，只是没被发现）。
            var forceHandle = Main.Handle;

            /* 5.8.3：先让悬浮球出现，再干别的。
               冷启动的分段实测（本机热态）：状态载入 40ms、主窗 35ms、内核起步 50ms、
               托盘 50ms、球首次 Show 却要 200ms 以上。以前球排在最后，用户盯着空桌面
               等所有初始化做完才看见球；现在球先亮，剩下的事在它已经出现在屏幕上之后
               继续做——"感觉启动快"这件事，用户只认眼睛看到的第一帧。 */
            Ball = new BallForm();
            Ball.ApplyScale();
            var bp = State.ballPos;
            var def = DefaultBallPos();
            Ball.MoveTo(
                bp != null && bp.x != 0 ? bp.x : def.X,
                bp != null && bp.y != 0 ? bp.y : def.Y);

            Ball.Show();
            /* 这里不能 save：5.8.4 起启动阶段不再写盘。
               以前 SettleBall(true) 会在每次启动时保存一次状态（state.json + 备份 +
               名单.txt 三个文件），而位置本来就没变——纯属白写 3 个文件。
               真正的拖动结束、改设置时都会自己保存，不会丢位置。 */
            SettleBall(false);
            ScheduleHide(4600);

            // 球已经在了，内核这一步的几十毫秒用户看不到
            Main.InitWebAsync();

            BuildTray();
            HookDisplayChanges();

            /* 网络标记：从压缩包里直接解压出来跑的副本会带 Zone.Identifier，
               未签名时每双击一次就被 SmartScreen 拦一次。装到安装目录里的那份没有这个
               标记（文件是安装器写出来的），这一条只对"绿色版 / 直接拷出来跑"有用。
               只处理自己这一个 exe，几毫秒，放在球出现之后不影响首屏。 */
            try { Motw.ClearSelf(); } catch { }

            // 跨天合并失败的提示：合并跑在后台线程，统一转成页面 toast
            AnnotateArchive.Notify = msg =>
            {
                try
                {
                    if (Main != null && !Main.IsDisposed)
                        Main.SendToJs(new Dictionary<string, object>
                        {
                            { "type", "toast" }, { "msg", msg ?? "" }
                        });
                }
                catch { }
            };

            if (State.autoStart) SetAutoStart(true);

            Logger.Record("程序", "启动软件", "v" + Program.AppVersion,
                "构建 " + Program.BuildStamp +
                " · 会话 " + Logger.SessionId +
                " · 名单 " + (State.names == null ? 0 : State.names.Length) +
                " 人 · 分组 " + (State.groups == null ? 0 : State.groups.Length) + " 个" +
                " · 名单来源 " + (AppState.LoadedFrom ?? "") +
                " · 系统缩放 " + (int)Math.Round(Main.DeviceDpi / 96.0 * 100) + "%" +
                " · 界面比例 " + UiScale.ToString("0.##") + (UiScaleAuto ? "（自动）" : "（手动）"),
                IsAutoStartOn() ? "开机自启已开启" : "开机自启未开启", "系统");

            // 环境与配置各写一条：换电脑出问题时，这两条是第一个要对比的东西
            Logger.Record("程序", "运行环境", "环境快照", SysInfo.OneLine(), "已采集", "系统");
            Logger.Record("程序", "配置快照", "当前设置", Logger.ConfigSnapshot(), "已采集", "系统");

            // 5.8.3：球在启动时就显示了；需要"干净画面"的自测先把它收掉，
            // 否则全屏截图 / 帧率对比会把悬浮球一起拍进去，结论就不准了。
            if (!string.IsNullOrEmpty(DiagTestDir) || ShotPath != null || ShotScreenPath != null
                || !string.IsNullOrEmpty(WarmTestOut))
            {
                try { Ball.Hide(); } catch { }
            }

            // 自测：只导出诊断日志，不需要 WebView2
            if (!string.IsNullOrEmpty(DiagTestDir))
            {
                LogTestDir = DiagTestDir;
                Main.ExportDiagNow();
                Quit("自测");
                return;
            }

            if (!string.IsNullOrEmpty(AnnoPlayDir))
            {
                try { State.annotateRoot = AnnoPlayDir; State.Save(); } catch { }
                var ta0 = new Timer { Interval = 4600 };
                ta0.Tick += (s2, e2) => { ta0.Stop(); ta0.Dispose(); StartAnnotate("自测"); ta0 = null; };
                ta0.Start();

                var tb0 = new Timer { Interval = 7200 };
                tb0.Tick += (s2, e2) =>
                {
                    tb0.Stop(); tb0.Dispose();
                    if (!InAnnotate || _annotator == null)
                    {
                        try { File.WriteAllText(Path.Combine(AnnoPlayDir, "annoplay-fail.txt"), "进入批注失败"); } catch { }
                        Quit("自测");
                        return;
                    }
                    try { _annotator.TestPlay(); _annoPlayProbe = _annotator.TestProbe; } catch (Exception ex)
                    {
                        try { File.WriteAllText(Path.Combine(AnnoPlayDir, "annoplay-fail.txt"), "TestPlay: " + ex); } catch { }
                    }
                    var tp0 = new Timer { Interval = 650 };
                    tp0.Tick += (s5, e5) =>
                    {
                        tp0.Stop(); tp0.Dispose();
                        try
                        {
                            Directory.CreateDirectory(AnnoPlayDir);
                            string shot = Path.Combine(AnnoPlayDir, "annoplay-before-exit.png");
                            CaptureScreen(shot);
                            using (var img = Image.FromFile(shot))
                            using (var bmp = new Bitmap(img))
                            {
                                var r = new Rectangle(0, 0, bmp.Width, (int)(bmp.Height * 0.62));
                                using (var crop = bmp.Clone(r, PixelFormat.Format32bppArgb))
                                    crop.Save(Path.Combine(AnnoPlayDir, "annoplay-crop.png"), ImageFormat.Png);
                            }
                        }
                        catch { }
                    };
                    tp0.Start();

                    var tc0 = new Timer { Interval = 1200 };
                    tc0.Tick += (s3, e3) =>
                    {
                        tc0.Stop(); tc0.Dispose();
                        EndAnnotate();
                        var td0 = new Timer { Interval = 900 };
                        td0.Tick += (s4, e4) =>
                        {
                            td0.Stop(); td0.Dispose();
                            try { PrepareArchiveTest(); } catch { }
                            try { WriteAnnoPlayReport(); } catch { }
                            Quit("自测");
                        };
                        td0.Start();
                    };
                    tc0.Start();
                };
                tb0.Start();
                return;
            }

            // 自测：--annotate 启动后自动进批注（等 WebView2 起来）
            if (AutoAnnotate)
            {
                var ta = new Timer { Interval = 4200 };
                ta.Tick += (s2, e2) => { ta.Stop(); ta.Dispose(); StartAnnotate("自测"); };
                ta.Start();
            }

            if (ShotPath != null)
            {
                Main.Show();
                Main.BumpTop();
                if (!string.IsNullOrEmpty(BallForm.DumpPath)) { Ball.Show(); Ball.Hide(); }
                return;
            }

            if (!string.IsNullOrEmpty(BallTestEdge))
            {
                Ball.Hide();          // 5.8.3：球已经在启动时显示，交给 RunBallTest 自己摆位
                RunBallTest();
                return;
            }

            // 5.8.3：冷启动到这里就算"用户能用上了"（球已经出现在屏幕上）。
            // 这条数字是启动优化的唯一验收口径，别删。
            Logger.Record("程序", "启动就绪", "", "进程启动 → 悬浮球可见 "
                + Program.BootSw.ElapsedMilliseconds + "ms · " + Logger.Context(), "已就绪", "系统");

            // 启动 3.2 秒后做一次功能自检：那时内核、页面、名单、日志都已经就位，
            // 结论写进诊断日志。用户反馈问题时，我们第一眼就能看到「哪一项不正常」。
            ScheduleHealthCheck();

            // 上次下好的更新包可能已被清理、或已经装过：启动时校一次，别留个死引用
            try { ValidatePendingUpdate(); } catch { }

            // 5.10.16：装完新版本补一次桌面「课堂批注」快捷方式（已存在就不动）
            try { ScheduleDesktopShortcut(); } catch { }

            // 启动 10 秒后查一次更新：有新版只在设置里提示，不弹窗打断上课
            ScheduleUpdateCheck();

            // 自测：跑一次自检并输出报告（不需要人工点，CI 也能用）
            if (!string.IsNullOrEmpty(SelfTestDir))
            {
                var ts = new Timer { Interval = 3600 };
                ts.Tick += (s, e) =>
                {
                    ts.Stop(); ts.Dispose();
                    DumpSelfTest();
                };
                ts.Start();
            }

            // 自测：收成球再展开，按 40/90/200/500ms 连拍，看"空白"到底出现多久
            if (!string.IsNullOrEmpty(OpenProbeDir))
            {
                RunOpenProbe();
                return;
            }

            // 自测：批注 → 点球（面板顶到批注窗之上）→ 收起面板 → 退出批注，全程截图
            if (!string.IsNullOrEmpty(PanelTestOut))
            {
                RunPanelTest();
                return;
            }

            // 自测：窗口三态（隐藏 / 屏外停放 / 屏内可见）下的帧率对比，
            // 用来判定「点球后空白」是不是因为窗口一隐藏内核就停渲染。
            if (!string.IsNullOrEmpty(WarmTestOut))
            {
                RunWarmTest();
                return;
            }

            if (ShotScreenPath != null)
            {
                if (ForceExpand)
                {
                    var te = new Timer { Interval = 700 };
                    te.Tick += (s, e) => { te.Stop(); te.Dispose(); Expand(); };
                    te.Start();
                }

                var t = new Timer { Interval = 4200 };
                t.Tick += (s, e) =>
                {
                    t.Stop();
                    t.Dispose();
                    CaptureScreen(ShotScreenPath);
                    Quit();
                };
                t.Start();
            }
        }

        /// <summary>
        /// 分辨率 / 缩放变化时重算界面比例。系统事件在别的线程抛出，必须切回 UI 线程再动窗口。
        /// </summary>
        private EventHandler _displayHandler;

        private void HookDisplayChanges()
        {
            try
            {
                // 存成字段再订阅：SystemEvents 是静态事件，匿名 lambda 订阅后无法退订，
                // 退出时会在已释放的窗口上回调（虽然被 catch 兜住，但属于不必要的异常）。
                if (_displayHandler != null) return;
                _displayHandler = (s, e) =>
                {
                    try
                    {
                        // 换分辨率 / 插拔投影 / 改缩放：这是「同一台电脑今天也不一样了」的常见原因，必须留痕
                        Logger.Record("显示", "显示设置变化", "系统事件", SysInfo.ScreenText(), "准备重算界面比例", "系统");
                        if (Main != null && Main.IsHandleCreated)
                            Main.BeginInvoke(new Action(RecheckAutoScale));
                    }
                    catch (Exception ex)
                    {
                        Logger.RecordEx("显示", "处理显示变化失败", "", ex.Message, "失败", "系统", ex);
                    }
                };
                SystemEvents.DisplaySettingsChanged += _displayHandler;
            }
            catch { /* 订阅失败不影响使用，下次启动会重新算 */ }
        }

        private void UnhookDisplayChanges()
        {
            if (_displayHandler == null) return;
            try { SystemEvents.DisplaySettingsChanged -= _displayHandler; } catch { }
            _displayHandler = null;
        }

        private static void CaptureScreen(string path)
        {
            try
            {
                var r = SystemInformation.VirtualScreen;
                using (var bmp = new Bitmap(r.Width, r.Height))
                {
                    using (var g = Graphics.FromImage(bmp))
                        g.CopyFromScreen(r.Left, r.Top, 0, 0, new Size(r.Width, r.Height));
                    bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                }
            }
            catch { }
        }

        /// <summary>自测：把屏幕上某块区域截下来放大保存，方便看清半隐球的细节。</summary>
        private static void CaptureZoom(string path, Rectangle area, int zoom)
        {
            try
            {
                using (var small = new Bitmap(area.Width, area.Height))
                {
                    using (var g = Graphics.FromImage(small))
                        g.CopyFromScreen(area.Left, area.Top, 0, 0, area.Size);
                    using (var big = new Bitmap(area.Width * zoom, area.Height * zoom))
                    using (var gg = Graphics.FromImage(big))
                    {
                        gg.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                        gg.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                        gg.DrawImage(small, 0, 0, area.Width * zoom, area.Height * zoom);
                        big.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                    }
                }
            }
            catch { }
        }

        /// <summary>自测：left / right = 把窗口贴到某一边；free = 放屏幕正中（不该被吸附）。</summary>
        private void RunBallTest()
        {
            var wa = Screen.PrimaryScreen.WorkingArea;
            var size = Main.Size;

            bool wantPeek = BallTestEdge != null && BallTestEdge.StartsWith("peek");
            bool peekLeft = BallTestEdge == "peekleft" || BallTestEdge == "left";

            if (BallTestEdge == "left" || BallTestEdge == "peekleft") Main.Location = new Point(wa.Left + 12, wa.Top + 120);
            else if (BallTestEdge == "right" || BallTestEdge == "peekright") Main.Location = new Point(wa.Right - size.Width - 12, wa.Top + 120);
            else Main.Location = new Point(wa.Left + (wa.Width - size.Width) / 2, wa.Top + 120);

            // 自测时把鼠标挪到屏幕中央：否则边缘热区会把半隐的球叫出来，量不到真实位置
            Cursor.Position = new Point(wa.Left + wa.Width / 2, wa.Top + wa.Height / 2);

            int winLeft = Main.Left;
            int winRight = Main.Right;

            Main.Show();
            Main.BumpTop();
            CollapseToBall();

            var t = new Timer { Interval = wantPeek ? 900 : 1000 };
            t.Tick += (a, b) =>
            {
                t.Stop();
                t.Dispose();
                if (wantPeek && !BallHidden)
                {
                    // 再等一轮，让半隐动画走完再截图/量位置
                    HideBall();
                    var t2 = new Timer { Interval = 900 };
                    t2.Tick += (c, d2) =>
                    {
                        t2.Stop();
                        t2.Dispose();
                        DumpBallTest(wa, winLeft, winRight, peekLeft);
                    };
                    t2.Start();
                    return;
                }
                DumpBallTest(wa, winLeft, winRight, peekLeft);
            };
            t.Start();
        }

        private void DumpBallTest(Rectangle wa, int winLeft, int winRight, bool peekLeft)
        {
            try
            {
                var cr = Ball.CircleRect;
                if (!string.IsNullOrEmpty(BallTestOut))
                {
                    BallForm.DumpPath = BallTestOut + ".png";
                    Ball.ForceRepaint();
                    CaptureScreen(BallTestOut + ".screen.png");
                    var zr = Ball.CircleRect;
                    zr.Inflate(zr.Width / 2, zr.Height / 2);
                    CaptureZoom(BallTestOut + ".zoom.png", zr, 4);
                }
                string txt =
                    "want=" + BallTestEdge + Environment.NewLine +
                    "dock=" + BallDock + Environment.NewLine +
                    "hidden=" + BallHidden + Environment.NewLine +
                    "workarea=" + wa.Left + "," + wa.Right + Environment.NewLine +
                    "window=" + winLeft + "," + winRight + Environment.NewLine +
                    "ballCircle=" + cr.Left + "," + cr.Top + "," + cr.Right + Environment.NewLine +
                    "nearLeft=" + (cr.Left - wa.Left) + Environment.NewLine +
                    "nearRight=" + (wa.Right - cr.Right) + Environment.NewLine +
                    "peekLeftEdge=" + (cr.Right - wa.Left) + Environment.NewLine +
                    "ballBox=" + Ball.BoxSizePx + Environment.NewLine +
                    "ballDot=" + Ball.BallSizePx + Environment.NewLine +
                    "peekMode=" + Ball.PeekMode + Environment.NewLine +
                    "scale=" + Metrics.Scale.ToString("0.##") + Environment.NewLine;
                File.WriteAllText(BallTestOut, txt, new UTF8Encoding(false));
            }
            catch { }
            Quit();
        }

        /// <summary>
        /// 自测：验证"批注中点球 → 点名界面压到批注窗之上 → 收起 → 退出批注"整条链路。
        /// 每一步都截图 + 落一份状态文本，供人工核对（自动断言看不出"球被面板挡住"这种事）。
        /// </summary>
        /// <summary>自测：造一个"昨天"的日期文件夹（两张 JPG），跑一轮合并，检查 PDF。</summary>
        private void PrepareArchiveTest()
        {
            if (string.IsNullOrEmpty(AnnoPlayDir)) return;
            try
            {
                var y = DateTime.Today.AddDays(-1);
                string dir = Path.Combine(AnnoPlayDir, AnnotateStore.DateFolderName(y));
                Directory.CreateDirectory(dir);
                string today = Path.Combine(AnnoPlayDir, AnnotateStore.DateFolderName(DateTime.Today),
                    AnnotateStore.ShotFileName(DateTime.Now));
                if (!File.Exists(today)) return;

                File.Copy(today, Path.Combine(dir, "课堂批注" + y.ToString("yyyy年MM月dd日") + "08时00分.jpg"), true);
                File.Copy(today, Path.Combine(dir, "课堂批注" + y.ToString("yyyy年MM月dd日") + "08时05分.jpg"), true);

                // 清理自测：40 天前应被删，29 天前应保留，非日期目录一律不碰
                var old40 = DateTime.Today.AddDays(-40);
                string d40 = Path.Combine(AnnoPlayDir, AnnotateStore.DateFolderName(old40));
                Directory.CreateDirectory(d40);
                File.Copy(today, Path.Combine(d40, "课堂批注" + old40.ToString("yyyy年MM月dd日") + "09时00分.jpg"), true);

                var old29 = DateTime.Today.AddDays(-29);
                string d29 = Path.Combine(AnnoPlayDir, AnnotateStore.DateFolderName(old29));
                Directory.CreateDirectory(d29);
                File.Copy(today, Path.Combine(d29, "课堂批注" + old29.ToString("yyyy年MM月dd日") + "09时00分.jpg"), true);

                Directory.CreateDirectory(Path.Combine(AnnoPlayDir, "教研资料"));
                File.WriteAllText(Path.Combine(AnnoPlayDir, "教研资料", "别删我.txt"), "keep", new UTF8Encoding(false));

                try { AnnotateCleanup.Reset(); } catch { }   // 自测：允许同一天再跑一轮清理
                AnnotateArchive.RunNow();
            }
            catch { }
        }

        private void WriteAnnoPlayReport()
        {
            var sb = new StringBuilder();
            string root = AnnotateStore.ResolveRoot(State);
            sb.AppendLine("root = " + root);
            if (!string.IsNullOrEmpty(_annoPlayProbe)) sb.AppendLine("probe = " + _annoPlayProbe);
            try
            {
                foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                {
                    var fi = new FileInfo(f);
                    sb.AppendLine("file = " + f.Substring(root.Length).TrimStart('\\') + " | " + fi.Length);
                }
            }
            catch (Exception ex) { sb.AppendLine("enum error = " + ex.Message); }
            sb.AppendLine("cleanup = " + AnnotateCleanup.StatusText);
            try { File.WriteAllText(Path.Combine(AnnoPlayDir, "annoplay-report.txt"), sb.ToString(), new UTF8Encoding(false)); } catch { }
        }

        private void RunPanelTest()
        {
            var t1 = new Timer { Interval = 4600 };
            t1.Tick += (a, b) =>
            {
                t1.Stop(); t1.Dispose();
                StartAnnotate("自测");

                var t2 = new Timer { Interval = 2800 };
                t2.Tick += (c, d) =>
                {
                    t2.Stop(); t2.Dispose();
                    if (!InAnnotate)
                    {
                        File.WriteAllText(PanelTestOut + "-fail.txt",
                            "进入批注失败，后续步骤跳过" + Environment.NewLine, new UTF8Encoding(false));
                        Quit("自测");
                        return;
                    }

                    ShowAnnotatePanel("自测");
                    var t3 = new Timer { Interval = 1400 };
                    t3.Tick += (e2, f) =>
                    {
                        t3.Stop(); t3.Dispose();

                        var sb = new StringBuilder();
                        sb.AppendLine("annotate      = " + InAnnotate);
                        sb.AppendLine("panelOpen     = " + AnnotatePanelOpen);
                        sb.AppendLine("mainVisible   = " + (Main != null && Main.Visible));
                        sb.AppendLine("mainTopMost   = " + (Main != null && Main.TopMost));
                        sb.AppendLine("mainBounds    = " + (Main != null ? Main.Bounds.ToString() : "-"));
                        sb.AppendLine("ballVisible   = " + (Ball != null && !Ball.IsDisposed && Ball.Visible));
                        sb.AppendLine("ballRect      = " + (Ball != null && !Ball.IsDisposed ? Ball.CircleRect.ToString() : "-"));
                        sb.AppendLine("ballOverlaps  = " + (Main != null && Ball != null && !Ball.IsDisposed &&
                                                        Main.Bounds.IntersectsWith(Ball.CircleRect)));
                        sb.AppendLine("scale         = " + Metrics.Scale.ToString("0.##"));
                        sb.AppendLine("taskbar       = " + AnnotatorForm.LastTaskbar);
                        sb.AppendLine("barHeight     = " + AnnotatorForm.LastBar);
                        File.WriteAllText(PanelTestOut + "-panel.txt", sb.ToString(), new UTF8Encoding(false));
                        CaptureScreen(PanelTestOut + "-panel.png");

                        var t4 = new Timer { Interval = 1600 };
                        t4.Tick += (g, h) =>
                        {
                            t4.Stop(); t4.Dispose();
                            HideAnnotatePanel("自测");
                            var t5 = new Timer { Interval = 900 };
                            t5.Tick += (i, j) =>
                            {
                                t5.Stop(); t5.Dispose();
                                CaptureScreen(PanelTestOut + "-hidden.png");

                                var t6 = new Timer { Interval = 900 };
                                t6.Tick += (k, l) =>
                                {
                                    t6.Stop(); t6.Dispose();
                                    EndAnnotate();
                                    CaptureScreen(PanelTestOut + "-exit.png");
                                    Quit("自测");
                                };
                                t6.Start();
                            };
                            t5.Start();
                        };
                        t4.Start();
                    };
                    t3.Start();
                };
                t2.Start();
            };
            t1.Start();
        }

        /// <summary>启动时界面比例按哪块屏幕算：优先窗口记忆位置所在屏，否则主屏。</summary>
        private Rectangle StartWorkArea()
        {
            try
            {
                var b = State.BoundsFor(State.big);
                if (b != null && (b.x != 0 || b.y != 0))
                    return Screen.FromPoint(new Point(b.x + 40, b.y + 40)).WorkingArea;
            }
            catch { }
            return Screen.PrimaryScreen.WorkingArea;
        }

        private Point InitialMainLocation()
        {
            var b = State.BoundsFor(State.big) ?? State.bounds;
            var size = Main.Size;
            if (b != null && b.x != 0 && b.y != 0)
                return ClampToWorkArea(new Point(b.x, b.y), size);

            var wa = Screen.PrimaryScreen.WorkingArea;
            return ClampToWorkArea(new Point(wa.Right - size.Width - 40, wa.Top + 70), size);
        }

        private Point DefaultBallPos()
        {
            var wa = Screen.PrimaryScreen.WorkingArea;
            int d = Ball.BallSizePx;
            int pad = Ball.PadPx;
            return new Point(wa.Right - d - pad - 26, wa.Bottom - d - pad - 26);
        }

        // ---------------- 工具 ----------------

        public static Rectangle WorkAreaAt(Point screenPoint)
        {
            return Screen.FromPoint(screenPoint).WorkingArea;
        }

        public static Point ClampToWorkArea(Point p, Size size)
        {
            var wa = WorkAreaAt(new Point(p.X + size.Width / 2, p.Y + size.Height / 2));
            return new Point(
                Math.Max(wa.Left, Math.Min(p.X, wa.Right - size.Width)),
                Math.Max(wa.Top, Math.Min(p.Y, wa.Bottom - size.Height)));
        }

        // ---------------- 自测：窗口三态帧率 ----------------

        private readonly List<string> _warmLines = new List<string>();

        /// <summary>页面把探针结果报回来（见 MainForm 的 probeRate）。</summary>
        public void OnRateProbe(string tag, int frames, string vis, int ms)
        {
            string line = tag + "\t" + frames + " 帧/" + ms + "ms\tvisibility=" + vis;
            _warmLines.Add(line);
            Logger.Record("自测", "帧率探针", tag,
                frames + " 帧 / " + ms + "ms · document.visibilityState=" + vis, "已记录", "自测");
        }

        /// <summary>
        /// 顺序量四种状态的渲染活跃度：
        ///   A 窗口隐藏（当前做法）→ B 移到屏幕外但保持显示 → C 屏幕内可见 → D 再次隐藏。
        /// 帧数为 0 说明内核停止了渲染循环，那么展开时必然要重新出第一帧 = 空白。
        /// </summary>
        private void RunWarmTest()
        {
            var wa = Screen.PrimaryScreen.WorkingArea;
            int step = 0;
            var t = new Timer { Interval = 900 };

            // 给页面留出加载时间：内核初始化 + 首屏大约 1.5～2.5s
            var delay = new Timer { Interval = 3200 };
            delay.Tick += (s, e) =>
            {
                delay.Stop();
                delay.Dispose();
                t.Start();
            };
            delay.Start();

            t.Tick += (s, e) =>
            {
                step++;
                try
                {
                    switch (step)
                    {
                        case 1:
                            Probe("A-窗口隐藏");
                            break;
                        case 2:
                            Main.Location = new Point(wa.Right + 40, wa.Top + 80);
                            Main.Show();
                            Main.BumpTop();
                            Probe("B-屏外停放");
                            break;
                        case 3:
                            Main.Location = new Point(wa.Left + 60, wa.Top + 60);
                            Probe("C-屏内可见");
                            break;
                        case 4:
                            Main.Hide();
                            Probe("D-再次隐藏");
                            break;
                        default:
                            t.Stop();
                            t.Dispose();
                            DumpWarmTest();
                            break;
                    }
                }
                catch (Exception ex)
                {
                    Logger.RecordEx("自测", "帧率自测失败", "step " + step, ex.Message, "失败", "自测", ex);
                    t.Stop(); t.Dispose();
                    DumpWarmTest();
                }
            };
        }

        private void Probe(string tag)
        {
            try
            {
                if (Main == null || Main.Web == null || Main.Web.CoreWebView2 == null) return;
                string js =
                    "(function(){var t0=performance.now(),n=0;" +
                    "function f(){n++;if(performance.now()-t0<600)requestAnimationFrame(f);}" +
                    "requestAnimationFrame(f);" +
                    "setTimeout(function(){try{window.chrome.webview.postMessage({cmd:'probeRate',tag:'" + tag +
                    "',n:n,ms:Math.round(performance.now()-t0),vis:document.visibilityState});}catch(e){}},700);})();";
                _ = Main.Web.CoreWebView2.ExecuteScriptAsync(js);
            }
            catch (Exception ex)
            {
                Logger.RecordEx("自测", "帧率探针失败", tag, ex.Message, "失败", "自测", ex);
            }
        }

        private void DumpWarmTest()
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("窗口三态渲染活跃度（rAF 帧数 / 600ms，约 36 帧 = 60Hz 正常）");
                sb.AppendLine("------------------------------------------------------------");
                foreach (var l in _warmLines) sb.AppendLine(l);
                sb.AppendLine();
                sb.AppendLine("判读：A/D 明显低于 C → 隐藏时内核停渲染，展开必然白一帧；");
                sb.AppendLine("      B 接近 C → 「屏外停放」可以保持热态，可用作展开前的保活手段。");
                Directory.CreateDirectory(WarmTestOut);
                File.WriteAllText(Path.Combine(WarmTestOut, "warmtest.txt"), sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Logger.RecordEx("自测", "写出帧率结果失败", WarmTestOut ?? "", ex.Message, "失败", "自测", ex);
            }
            Quit("自测");
        }

        public void SaveBounds()
        {
            if (Main == null) return;
            // 全屏时的尺寸不是用户想要的，别记住
            if (Main.Fullscreen) return;
            var p = new Pos
            {
                x = Main.Left,
                y = Main.Top,
                // 存「设计像素」而不是物理像素：换了界面比例，窗口还会按同一比例还原
                w = (int)Math.Round(Main.Width / (UiScale > 0.01 ? UiScale : 1.0)),
                h = (int)Math.Round(Main.Height / (UiScale > 0.01 ? UiScale : 1.0)),
                big = State.big
            };
            // 大屏、小屏各记各的，切模式时不会把另一种模式调好的尺寸冲掉
            if (State.big) State.boundsBig = p;
            else State.boundsStd = p;
            State.bounds = p;
            State.Save();
        }

        // ---------------- 展开 / 收起 ----------------

        public void Toggle(string src = "点击")
        {
            // 批注里按热键：开/关点名界面，而不是"收成小球"
            if (InAnnotate)
            {
                ToggleAnnotatePanel(src);
                return;
            }
            if (Main.Visible) CollapseToBall(src);
            else Expand(src);
        }

        public void Expand(string src = "点击")
        {
            // 批注中点悬浮球：把**真正的主界面**请到批注窗之上。
            // 5.3.0 及以前弹的是批注窗里自绘的简化面板（只有"抽选/开始/关闭"），
            // 和主界面长得不一样、也没有倒计时页，老师用着别扭。
            // 现在直接用主窗本身：抽选、倒计时、名单、设置全都在，和批注前一模一样。
            if (InAnnotate)
            {
                ToggleAnnotatePanel(src);
                return;
            }

            if (Main == null) return;
            EnsureBall();
            CancelHide();
            bool wasHidden = !Main.Visible;

            // 展开耗时探针：点球到窗口出现有多少延迟，一直是"感觉有点慢"的争议点，
            // 这里量三个点（Show 返回 / 置前聚焦完成 / 页面首帧回报），
            // 有了数字才能判断是该优化内核算首帧，还是页面脚本太重。
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _expandSw = sw;

            if (Ball != null && !Ball.IsDisposed && Ball.Visible)
            {
                var cr = Ball.CircleRect;
                var wa = WorkAreaAt(cr.Location);
                var size = Main.Size;

                // 贴左边就靠左展开、贴右边就右边缘对齐；
                // 自由球（没贴边）就地从球的位置向右下展开，位置守恒、不跳。
                int x;
                if (BallDock == DockSide.Left) x = wa.Left;
                else if (BallDock == DockSide.Right) x = wa.Right - size.Width;
                else x = cr.X;

                int y = BallDock == DockSide.None
                    ? cr.Y
                    : Math.Max(wa.Top, Math.Min(cr.Y, wa.Bottom - size.Height));

                Main.Location = ClampToWorkArea(new Point(x, y), size);
                Ball.SetPeek(false, BallDock == DockSide.Left);   // 收起来前复位外观，下次显示不会是半个球

                // 球先不藏：窗口此刻还是透明的，屏幕上没有可看的东西。
                // 等首帧出来、界面真正亮起的那一刻再收球，用户看到的是"球变成面板"，
                // 而不是"球没了、白屏一会儿、面板才出来"。
            }

            /* 两段式显示（5.5.0）：
               先以 Opacity=0 显示 —— 窗口对用户不可见，但 WebView2 认为自己是"可见"的，
               于是立刻开始出第一帧；拿到页面的首帧回报后再把不透明度拨到 1。
               这样出现的一定是"已经画好的界面"，不会先闪一屏白底。
               若页面 260ms 内没回话（内核异常 / 还没加载完），兜底直接亮出来，
               绝不能把窗口留在透明状态。 */
            _pendingReveal = wasHidden && !NoReveal;
            if (_pendingReveal)
            {
                try { Main.Opacity = 0; } catch { _pendingReveal = false; }
            }

            Main.Show();
            long tShow = sw.ElapsedMilliseconds;

            if (!_pendingReveal)
            {
                Main.BumpTop();
                Main.Activate();
                Main.Focus();
                Main.Web.Focus();
            }
            else
            {
                Main.BumpTop();          // 仍置顶，但不抢焦点，避免透明期间把输入焦点吸走
                // 页面还没加载完时多等一会儿（探针已经在队列里，导航完成就会回话），
                // 但最多 1.2 秒——不能让窗口一直透明着，用户会以为点了没反应。
                StartRevealWatchdog(Main.WebReady ? 260 : 1200);
            }
            long tFocus = sw.ElapsedMilliseconds;

            // 请页面在下一帧回一次话：rAF 能跑起来，说明首帧已经交给合成器了
            try
            {
                Main.SendToJs(new Dictionary<string, object>
                {
                    { "type", "probe" }, { "t", tFocus }, { "src", src ?? "" }
                });
            }
            catch { }

            Logger.Record("窗口", wasHidden ? "展开窗口（恢复）" : "展开窗口",
                "", (wasHidden ? "从悬浮球展开主窗口" : "主窗口本来就在，仅置前") +
                    " · Show " + tShow + "ms · 置前聚焦 " + tFocus + "ms · " + Logger.Context(),
                "已展开", src);
        }

        /// <summary>实验开关：关掉两段式显示，回到"直接亮窗"的旧行为，用于对比测量。</summary>
        private static readonly bool NoReveal =
            Environment.GetEnvironmentVariable("CP_NOREVEAL") == "1";

        private System.Diagnostics.Stopwatch _expandSw;
        private bool _pendingReveal;
        private Timer _revealTimer;

        /// <summary>首帧已出：把窗口从不透明 0 拨到 1，同时收球、交还焦点。</summary>
        private void RevealMain(string why)
        {
            StopRevealWatchdog();
            if (!_pendingReveal) return;
            _pendingReveal = false;

            try
            {
                Main.Opacity = 1;
            }
            catch (Exception ex)
            {
                Logger.RecordEx("窗口", "恢复不透明度失败", "", ex.Message, "失败", "界面", ex);
            }

            try
            {
                if (Ball != null && !Ball.IsDisposed && Ball.Visible)
                {
                    Ball.Hide();
                    BallHidden = false;
                }
            }
            catch { }

            try
            {
                Main.Activate();
                Main.Focus();
                if (Main.Web != null) Main.Web.Focus();
            }
            catch { }

            long ms = _expandSw == null ? -1 : _expandSw.ElapsedMilliseconds;
            if (ms > 0) LastFrameMs = ms;
            Logger.Record("窗口", "界面亮起", why,
                "点球 → 首帧可见 " + ms + "ms（含内核出帧）· " + Logger.Context(), "已显示", "界面");
        }

        private void StartRevealWatchdog(int ms = 260)
        {
            StopRevealWatchdog();
            _revealTimer = new Timer { Interval = ms };
            _revealTimer.Tick += (s, e) => RevealMain("等待首帧超时，兜底显示");
            _revealTimer.Start();
        }

        private void StopRevealWatchdog()
        {
            if (_revealTimer == null) return;
            _revealTimer.Stop();
            _revealTimer.Dispose();
            _revealTimer = null;
        }

        /// <summary>页面报回"首帧已出"：可以亮出窗口了。</summary>
        public void OnPageFirstFrame()
        {
            // 只有"正在等首帧"的这次探针才算展开指标；
            // 其它时机（页面自己重绘后回话）不覆盖，否则会把 300ms 冲成 0ms。
            if (_pendingReveal) RevealMain("首帧就绪");
        }

        /// <summary>最近一次「点球 → 首帧」的耗时（毫秒），自检与诊断日志都用它判断快慢。</summary>
        public long LastFrameMs;

        /// <summary>界面脚本是否完整跑完（页面尾部会回一条 uiReady）。</summary>
        public bool UiReady;
        public int UiTabs;
        public int UiCards;

        /// <summary>把窗口恢复成"正常可见"：收回所有临时状态（透明、兜底计时器）。</summary>
        private void ResetRevealState()
        {
            StopRevealWatchdog();
            if (!_pendingReveal) return;
            _pendingReveal = false;
            try { if (Main != null) Main.Opacity = 1; } catch { }
        }

        // ---------------- 功能自检 ----------------

        private void ScheduleHealthCheck()
        {
            var t = new Timer { Interval = 3200 };
            t.Tick += (s, e) =>
            {
                t.Stop();
                t.Dispose();
                RunHealth("启动自检");
            };
            t.Start();
        }

        private bool _healthRetried;

        /* ================= 检查更新（5.10.7） =================
           不依赖服务器：读 GitHub 仓库根目录的 version.json，安装包放「发行版」。
           仓库固定 classroom-toolbox，用户只需要在设置里填自己的 GitHub 用户名。 */

        private UpdateInfo _updateLatest;
        private bool _updateChecking;
        private int _updateProgress = -1;

        /// <summary>启动 10 秒后查一次：不占启动时间，也不和首帧抢资源。</summary>
        private void ScheduleUpdateCheck()
        {
            var t = new Timer { Interval = 10000 };
            t.Tick += (s, e) =>
            {
                t.Stop();
                t.Dispose();
                try
                {
                    if (State == null || !State.autoCheckUpdateOn) return;
                    if (string.IsNullOrWhiteSpace(State.updateOwner)) return;

                    // 6 小时内不重复请求：教室里一天要开好几次软件
                    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    if (State.lastCheckTick > 0 && now - State.lastCheckTick < 6L * 3600 * 1000) return;
                    CheckUpdate(false);
                }
                catch { }
            };
            t.Start();
        }

        /// <summary>检查更新。manual=false 时失败完全静默（教室里断网是常态）。</summary>
        public void CheckUpdate(bool manual)
        {
            if (_updateChecking || State == null) return;

            _updateChecking = true;
            SendUpdateState("checking", null);

            string cur = Program.AppVersion;
            Task.Run(() =>
            {
                string err;
                var info = Updater.Check(cur, 6000, out err);
                OnUi(() => OnUpdateChecked(info, err, manual));
            });
        }

        private void OnUpdateChecked(UpdateInfo info, string err, bool manual)
        {
            _updateChecking = false;
            try
            {
                State.lastCheckTick = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                State.Save();
            }
            catch { }

            if (info == null)
            {
                Logger.Record("更新", "检查失败", err ?? "", "手动=" + manual, "已忽略", "系统");
                SendUpdateState(manual ? "error" : "idle", err ?? "检查失败");
                if (manual) Toast("检查失败：" + (err ?? "未知原因"));
                return;
            }

            _updateLatest = info;
            int cmp = Updater.Compare(info.version, Program.AppVersion);

            if (cmp <= 0)
            {
                SendUpdateState("latest", null);
                Logger.Record("更新", "已是最新", info.version, "当前 " + Program.AppVersion, "已是最新", "系统");
                if (manual) Toast("已是最新版本 v" + Program.AppVersion);
                return;
            }

            // 用户主动点"检查"时，即使之前跳过过也要提示
            if (!manual && !string.IsNullOrWhiteSpace(State.skipVersion)
                && Updater.Compare(info.version, State.skipVersion) == 0)
            {
                SendUpdateState("skipped", null);
                if (manual) Toast("已跳过 v" + info.version + "，可在设置里手动下载");
                return;
            }

            SendUpdateState("available", info.notes);
            if (manual) Toast("发现新版本 v" + info.version);

            /* 自动下载（默认开）：后台拉下来，界面显示进度，但不打断上课。
               安装放在退出时（见 TryInstallPending），所以不会中途重启。 */
            if (State.autoDownloadUpdate) DownloadUpdate(false);
            Logger.Record("更新", "发现新版本", info.version,
                "当前 " + Program.AppVersion + " · " + (info.notes ?? ""), "可更新", "系统");
        }

        /// <summary>
        /// 下载安装包。installNow=true 时下完立刻退出并启动安装包（用户点了按钮）；
        /// false 时只记录到 pending，等退出软件时再静默装（自动下载走这条）。
        /// </summary>
        public void DownloadUpdate(bool installNow)
        {
            if (_updateLatest == null) { SendUpdateState("error", "请先检查更新"); return; }

            var info = _updateLatest;
            _updateProgress = -1;
            SendUpdateState("downloading", "0");

            Task.Run(() =>
            {
                string err;
                string path = Updater.Download(info, 60000, (got, total) =>
                {
                    if (total <= 0) return;
                    int pc = (int)(got * 100 / total);
                    if (pc == _updateProgress) return;
                    _updateProgress = pc;
                    OnUi(() => SendUpdateState("downloading", pc.ToString()));
                }, out err);

                OnUi(() =>
                {
                    if (path == null)
                    {
                        SendUpdateState("error", err ?? "下载失败");
                        Logger.Record("更新", "下载失败", info.version, err ?? "", "失败", "系统");
                        return;
                    }
                    // 记下待装包：启动时校验、退出时安装，都靠这两个字段
                    State.pendingInstaller = path;
                    State.pendingVersion = info.version;
                    try { State.Save(); } catch { }

                    SendUpdateState(installNow ? "ready" : "downloaded", path);
                    Logger.Record("更新", "下载完成", info.version, path,
                        installNow ? "立即安装" : "退出时安装", "系统");

                    if (installNow) InstallNow(path);
                    else Toast("v" + info.version + " 已下载完成，下次关闭软件时自动安装");
                });
            });
        }

        /// <summary>
        /// 先退出再装：安装包要覆盖正在运行的 exe，必须等我们完全退出。
        /// 用 cmd 延迟 3 秒启动安装包，给退出留时间；否则 NSIS 会提示"程序正在运行"。
        /// </summary>
        private void InstallNow(string installer)
        {
            ClearPending();       // 已经走这条路了，Quit 时别再排一次
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c ping -n 4 127.0.0.1 >nul & start \"\" \"" + installer + "\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                SendUpdateState("error", "启动安装包失败：" + ex.Message);
                return;
            }
            Quit("安装更新");
        }

        /// <summary>界面点「下载并安装 / 立即安装」。</summary>
        public void DownloadFromUi()
        {
            // 已经下好了：直接装，不再下一遍
            if (State != null && !string.IsNullOrWhiteSpace(State.pendingInstaller)
                && File.Exists(State.pendingInstaller))
            {
                InstallNow(State.pendingInstaller);
                return;
            }
            DownloadUpdate(true);
        }

        /// <summary>重启后告知界面"有个已下载的包正等着装"。</summary>
        public void NotifyPendingUpdate()
        {
            if (State == null || string.IsNullOrWhiteSpace(State.pendingVersion)) return;
            _updateLatest = new UpdateInfo { version = State.pendingVersion, notes = "" };
            SendUpdateState("downloaded", State.pendingInstaller);
        }

        /// <summary>
        /// 退出时把已下载的更新装上（静默 /S）。
        /// 不在课堂中途重启，是这套自动更新的核心取舍：老师关软件时才生效。
        /// </summary>
        private bool TryInstallPending(string src)
        {
            if (State == null) return false;

            string path = State.pendingInstaller;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) { ClearPending(); return false; }

            // 版本不比当前新（比如已手动装过），就当没这回事
            string pv = State.pendingVersion ?? "";
            if (pv.Length == 0 || Updater.Compare(pv, Program.AppVersion) <= 0)
            {
                ClearPending();
                return false;
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c ping -n 4 127.0.0.1 >nul & start \"\" \"" + path + "\" /S",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                Process.Start(psi);
                Logger.Record("更新", "退出时安装", pv, path, "已安排静默安装", src);
                ClearPending();      // 清掉标记，避免装完还被当成"待装"
                return true;
            }
            catch (Exception ex)
            {
                Logger.Record("更新", "安排安装失败", pv, ex.Message, "失败", src);
                return false;
            }
        }

        /// <summary>启动时校验待装包是否还在、是否还比当前版本新。</summary>
        private void ValidatePendingUpdate()
        {
            if (State == null || string.IsNullOrWhiteSpace(State.pendingInstaller)) return;

            if (!File.Exists(State.pendingInstaller)) { ClearPending(); return; }

            string pv = State.pendingVersion ?? "";
            if (pv.Length == 0 || Updater.Compare(pv, Program.AppVersion) <= 0) ClearPending();
        }

        private void ClearPending()
        {
            if (State == null) return;
            if (State.pendingInstaller == null && State.pendingVersion == null) return;
            State.pendingInstaller = null;
            State.pendingVersion = null;
            try { State.Save(); } catch { }
        }

        private void Toast(string msg)
        {
            if (Main == null || Main.IsDisposed) return;
            Main.SendToJs(new Dictionary<string, object> { { "type", "toast" }, { "msg", msg ?? "" } });
        }

        /// <summary>把更新状态推给设置页。</summary>
        private void SendUpdateState(string state, string detail)
        {
            if (Main == null || Main.IsDisposed) return;
            Main.SendToJs(new Dictionary<string, object>
            {
                { "type", "update" },
                { "state", state },
                { "current", Program.AppVersion },
                { "latest", _updateLatest != null ? (_updateLatest.version ?? "") : "" },
                { "notes", _updateLatest != null ? (_updateLatest.notes ?? "") : "" },
                { "detail", detail ?? "" },
                { "owner", Updater.Owner },
                { "auto", State != null && State.autoCheckUpdateOn }
            });
        }

        /// <summary>
        /// 5.10.16：每次装完新版本，补一次桌面「课堂批注」快捷方式。
        /// 延迟 3.5 秒执行——启动阶段别去碰 COM 和磁盘，容易和抓屏/WebView 抢时间。
        /// </summary>
        private void ScheduleDesktopShortcut()
        {
            if (State == null) return;
            if (string.Equals(State.shortcutVer, Program.AppVersion, StringComparison.Ordinal)) return;

            var t = new Timer { Interval = 3500 };
            t.Tick += (s, e) =>
            {
                t.Stop();
                t.Dispose();
                try
                {
                    string root = AnnotateStore.ResolveRoot(State);

                    string note;
                    bool did = DesktopShortcut.Ensure(root, out note);
                    Logger.Record("程序", "桌面快捷方式", DesktopShortcut.Name, note,
                        did ? "已处理" : "未改动", "系统");

                    // 5.10.17：顺手给文件夹本身也换图标（资源管理器里看到的那一个）
                    try
                    {
                        string ico = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath) ?? "", "anno.ico");
                        string fnote;
                        bool fdid = FolderIcon.Apply(root, ico, out fnote);
                        Logger.Record("程序", "文件夹图标", "课堂批注", fnote, fdid ? "已处理" : "未改动", "系统");
                    }
                    catch (Exception fex)
                    {
                        Logger.Record("程序", "文件夹图标", "课堂批注", "异常：" + fex.Message, "失败", "系统");
                    }

                    State.shortcutVer = Program.AppVersion;
                    try { State.Save(); } catch { }
                }
                catch (Exception ex)
                {
                    Logger.Record("程序", "桌面快捷方式", DesktopShortcut.Name, "异常：" + ex.Message, "失败", "系统");
                }
            };
            t.Start();
        }

        /// <summary>记住批注笔的粗细档位（下次进批注还用这一支）。</summary>
        public void RememberInkWidth(int i)
        {
            if (State == null) return;
            i = Math.Max(0, Math.Min(2, i));
            if (State.inkWidth == i) return;
            State.inkWidth = i;
            try { State.Save(); } catch { }
        }

        /// <summary>后台线程回 UI 线程的统一入口。</summary>
        private void OnUi(Action a)
        {
            try
            {
                if (Main == null || Main.IsDisposed) return;
                if (Main.InvokeRequired) Main.BeginInvoke(a);
                else a();
            }
            catch { }
        }

        private void RunHealth(string where)
        {
            try { Health.Run(this, where); }
            catch (Exception ex) { Logger.RecordEx("自检", "自检异常", "", ex.Message, "失败", "系统", ex); }

            // 慢机器上 3 秒时页面可能还在解析：这一次「界面没回话」不能算数。
            // 6 秒后再看一次，以第二次为准，避免把"加载慢"误报成"界面不可用"。
            if (_healthRetried) return;
            if (Main == null || Main.IsDisposed || Main.PageAlive) return;
            _healthRetried = true;
            var t2 = new Timer { Interval = 6000 };
            t2.Tick += (s, e) =>
            {
                t2.Stop();
                t2.Dispose();
                try { Health.Run(this, where + "（复检）"); }
                catch { }
            };
            t2.Start();
        }

        /// <summary>
        /// --openprobe：收成小球 → 点球展开，在 40/90/200/500ms 各抓一张窗口区域图。
        /// 用来验证「展开瞬间是不是白屏」：第 1 张应该是桌面（窗口还透明），
        /// 后面几张应该是完整界面。
        /// </summary>
        private void RunOpenProbe()
        {
            Directory.CreateDirectory(OpenProbeDir);

            var delay = new Timer { Interval = 3800 };   // 等页面加载完
            delay.Tick += (s, e) =>
            {
                delay.Stop();
                delay.Dispose();
                Cycle(0);
            };
            delay.Start();
        }

        /// <summary>收球 → 展开，连做 3 轮：第 1 轮截图，全部记录首帧耗时，用来看"冷的慢还是每次都慢"。</summary>
        private void Cycle(int n)
        {
            if (n >= 3) { Quit("自测"); return; }

            CollapseToBall("自测");
            var t1 = new Timer { Interval = 1000 };
            t1.Tick += (a, b) =>
            {
                t1.Stop();
                t1.Dispose();

                var at = System.Diagnostics.Stopwatch.StartNew();
                Expand("自测");
                if (n == 0)
                {
                    Snap("t040", 40, at);
                    Snap("t090", 90, at);
                    Snap("t200", 200, at);
                    Snap("t500", 500, at);
                }

                var t2 = new Timer { Interval = 900 };
                t2.Tick += (c, d) =>
                {
                    t2.Stop();
                    t2.Dispose();
                    Logger.Record("自测", "第" + (n + 1) + "轮展开结束", "", "首帧 " + LastFrameMs + "ms", "完成", "自测");
                    Cycle(n + 1);
                };
                t2.Start();
            };
            t1.Start();
        }


        private void Snap(string tag, int delayMs, System.Diagnostics.Stopwatch at)
        {
            var t = new Timer { Interval = Math.Max(1, delayMs - (int)at.ElapsedMilliseconds) };
            t.Tick += (s, e) =>
            {
                t.Stop();
                t.Dispose();
                try
                {
                    if (Main == null || Main.IsDisposed) return;
                    var rect = Main.Bounds;
                    using (var bmp = ScreenCapture.Capture(rect))
                    {
                        bmp.Save(Path.Combine(OpenProbeDir, tag + ".png"), System.Drawing.Imaging.ImageFormat.Png);
                    }
                    Logger.Record("自测", "展开连拍", tag,
                        "实际 " + at.ElapsedMilliseconds + "ms · 不透明度=" + Main.Opacity.ToString("0.##") +
                        " · 首帧 " + LastFrameMs + "ms", "已截图", "自测");
                }
                catch (Exception ex)
                {
                    Logger.RecordEx("自测", "展开连拍失败", tag, ex.Message, "失败", "自测", ex);
                }


            };
            t.Start();
        }

        /// <summary>--selftest：把自检结论写成文件，然后退出。发布前跑一次，能挡住"装上去才发现"的问题。</summary>
        private void DumpSelfTest()
        {
            try
            {
                Health.RunSync(this, "自检命令");
                Directory.CreateDirectory(SelfTestDir);
                WriteSelfTestReport(null);
            }
            catch (Exception ex)
            {
                Logger.RecordEx("自检", "写自检报告失败", SelfTestDir ?? "", ex.Message, "失败", "系统", ex);
                Quit("自检");
                return;
            }

            // 再问页面要一份"界面自述"：宿主这边的名单条数与页面看到的卡片数对不上，
            // 就是状态同步出问题了。拿不到（内核异常）也要写出报告再退出。
            try
            {
                if (Main != null && !Main.IsDisposed && Main.Web != null && Main.Web.CoreWebView2 != null)
                {
                    Main.Web.CoreWebView2
                        .ExecuteScriptAsync("JSON.stringify(window.__diag?window.__diag():null)")
                        .ContinueWith(t =>
                        {
                            string js = "";
                            try { js = t.Result; } catch { }
                            try
                            {
                                Main.BeginInvoke(new Action(() =>
                                {
                                    try { WriteSelfTestReport(js); } catch { }
                                    Quit("自检");
                                }));
                            }
                            catch { }
                        });
                    var guard = new Timer { Interval = 4000 };
                    guard.Tick += (a, b) => { guard.Stop(); guard.Dispose(); Quit("自检"); };
                    guard.Start();
                    return;
                }
            }
            catch { }
            Quit("自检");
        }

        private void WriteSelfTestReport(string pageDiag)
        {
            var sb = new StringBuilder();
            sb.AppendLine("课堂工具箱 · 功能自检报告");
            sb.AppendLine("版本 " + Program.AppVersion + " · 构建 " + Program.BuildStamp);
            sb.AppendLine("会话 " + Logger.SessionId + " · 数据目录 " + AppState.Dir);
            sb.AppendLine(new string('-', 66));
            sb.Append(Health.ToText());
            sb.AppendLine(new string('-', 66));
            sb.AppendLine("最近一次首帧：" + LastFrameMs + "ms" + (LastFrameMs > 800 ? "（偏慢）" : ""));
            try { sb.AppendLine("拖动自测    : " + (Main != null && !Main.IsDisposed ? Main.DragSelfTest() : "skip")); }
            catch (Exception ex) { sb.AppendLine("拖动自测    : EX " + ex.Message); }

            try
            {
                int hostNames = State != null && State.names != null ? State.names.Length : 0;
                int hostPicked = State != null && State.picked != null ? State.picked.Length : 0;

                if (string.IsNullOrEmpty(pageDiag) || pageDiag == "null")
                {
                    sb.AppendLine("界面自述    : 没拿到（页面脚本未就绪或内核异常）");
                }
                else
                {
                    string json = pageDiag.Trim();
                    // ExecuteScriptAsync 返回的是"JSON 字符串的 JSON"，先去一层引号与转义
                    if (json.Length > 1 && json[0] == '"') json = new JavaScriptSerializer().Deserialize<string>(json);
                    sb.AppendLine("界面自述    : " + json);

                    var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
                    if (d != null)
                    {
                        int pageNames = ToInt(d, "names");
                        int pageCards = ToInt(d, "cards");
                        sb.AppendLine("一致性检查  : 名单 宿主 " + hostNames + " / 页面 " + pageNames +
                                      (hostNames == pageNames ? " 一致" : " 不一致") +
                                      " · 已点 宿主 " + hostPicked + " / 页面 " + ToInt(d, "picked"));
                        sb.AppendLine("              卡片 " + pageCards + " 张 · 视图 " + Str(d, "view") +
                                      " · 设置分类 " + ToInt(d, "tabs") + " 个");
                    }
                }
            }
            catch (Exception ex) { sb.AppendLine("界面自述    : 解析失败 " + ex.Message); }

            File.WriteAllText(Path.Combine(SelfTestDir, "selftest.txt"), sb.ToString(), new UTF8Encoding(false));
        }

        private static int ToInt(Dictionary<string, object> d, string key)
        {
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return 0;
            try { return Convert.ToInt32(v); } catch { return 0; }
        }

        private static string Str(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) && v != null ? Convert.ToString(v) : "";
        }

        /// <summary>
        /// 收成小球。规则：窗口贴着屏幕左右边 → 球吸附到那一边；
        /// 没贴边 → 球就停在窗口原来的位置，不吸附、也不自动半隐。
        /// </summary>
        public void CollapseToBall(string src = "点击")
        {
            // 批注中的"收起"只有一个意思：把点名面板收回去，继续讲课。
            // 不能真收成小球——主窗一隐藏，WebView2 的渲染进程会被挂起，
            // 回来整窗空白，而且批注窗还盖在屏幕上，老师会以为软件坏了。
            if (InAnnotate)
            {
                HideAnnotatePanel(src);
                return;
            }

            // 退出批注后球的实例可能已被连带释放（旧版缺陷），这里先确保可用，
            // 否则 Ball.Show() 抛异常，窗口已经隐藏、球又没出来，屏幕上一片空白。
            EnsureBall();
            if (Ball == null) return;
            CancelHide();
            // 全屏状态下先退出全屏，再收成小球，免得下次展开时还是全屏尺寸
            if (IsFullscreen) SetFullScreen(false);
            ResetRevealState();     // 展开动画还没走完就点收起：必须把不透明度恢复，否则下次是透明的
            bool wasVisible = Main.Visible;

            if (Main.Visible)
            {
                var wa = WorkAreaAt(new Point(Main.Left + Main.Width / 2, Main.Top + Main.Height / 2));
                int dot = Ball.BallSizePx;
                var side = EdgeOf(Main.Bounds, wa);

                int cx = side == DockSide.Left ? wa.Left
                       : side == DockSide.Right ? wa.Right - dot
                       : Main.Left;
                int cy = Math.Max(wa.Top, Math.Min(Main.Top, wa.Bottom - dot));

                Ball.MoveTo(cx - Ball.PadPx, cy - Ball.PadPx);
                Main.Hide();
            }

            try
            {
                Ball.Show();
                BallHidden = false;
                SettleBall(true);
                EnsureBallOnTop();
            }
            catch (Exception ex)
            {
                Logger.RecordEx("窗口", "收成小球失败", "",
                    ex.Message + " · " + Logger.Context(), "失败", src, ex);
                Ball = null;                 // 强制重建后再试一次
                EnsureBall();
                try
                {
                    if (Ball != null) { Ball.Show(); BallHidden = false; SettleBall(true); }
                }
                catch (Exception ex2)
                {
                    Logger.RecordEx("窗口", "重建小球后仍无法显示", "",
                        ex2.Message + " · " + Logger.Context(), "失败", src, ex2);
                }
            }

            Logger.Record("窗口", wasVisible ? "最小化（收成小球）" : "显示悬浮球",
                BallDock == DockSide.None ? "窗口未贴边" : "窗口贴边",
                (wasVisible
                    ? (BallDock == DockSide.None ? "小球停在窗口原位（不吸附）"
                        : "小球吸附到屏幕" + (BallDock == DockSide.Left ? "左" : "右") + "侧")
                    : "窗口本来就不可见，本次只把小球叫出来")
                + " · " + Logger.Context(),
                "已收起", src);
        }

        public void ShowAndPick(int n, string src = "点击")
        {
            Expand(src);
            SendToWeb("pick", n, src);
        }

        public void ShowMultiPanel(string src = "点击")
        {
            Expand(src);
            SendToWeb("multi", null, src);
        }

        public void ShowList(string src = "点击")
        {
            Expand(src);
            SendToWeb("list", null, src);
        }

        // ================= 讲台批注 =================

        public bool InAnnotate { get; private set; }

        /// <summary>
        /// 批注模式下，点名面板（就是主窗）是否正压在批注窗之上。
        /// 面板开着时批注窗仍然在下面，收起面板就回到纯批注状态。
        /// </summary>
        public bool AnnotatePanelOpen { get; private set; }

        private bool _panelHidBall;          // 面板太大实在躲不开球时，临时把球藏起来

        private bool _annoTimerRunning;
        private long _annoTimerRemain;

        /// <summary>一次批注会话只截图一次（5.8.2）：进入时清零，保存成功后置真。</summary>
        private bool _annoShotDone;
        private bool _calibrating;       // 本次批注窗是"手掌校准"而不是真批注
        /// <summary>自测用：启动后自动进入批注（--annotate）。</summary>
        public bool AutoAnnotate;
        private AnnotatorForm _annotator;
        private bool _wasMainVisible, _wasBallVisible;
        private Rectangle _savedMainBounds;

        /// <summary>
        /// 进入批注：冻结计时 → 隐藏自己 → 等一下让 DWM 合成新帧 → 抓屏 → 开全屏批注窗。
        /// 抓屏必须放在隐藏之后，否则会把自己窗口的界面抓进底图。
        /// </summary>
        /// <summary>设置里点「校准」：借用批注全屏层采两次触点面积。</summary>
        public void CalibratePalm()
        {
            if (InAnnotate)
            {
                try
                {
                    if (Main != null) Main.SendToJs(new Dictionary<string, object> {
                        { "type", "toast" }, { "msg", "请先退出批注，再校准手掌" } });
                }
                catch { }
                return;
            }
            _calibrating = true;
            StartAnnotate("手掌校准");
        }

        public void StartAnnotate(string src = "按钮")
        {
            // 已经在批注里了：再点「批注」只提示一句，不重复抓屏。
            // 以前这里静默 return，老师以为按钮坏了，连着点好几下。
            if (InAnnotate)
            {
                NotifyAlreadyAnnotating(src);
                return;
            }
            if (Main == null || Main.Web == null)
            {
                MessageBox.Show("界面还没准备好，请稍后再试。", "讲台批注", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            InAnnotate = true;
            _annoShotDone = false;
            _wasMainVisible = Main.Visible;
            _wasBallVisible = Ball != null && !Ball.IsDisposed && Ball.Visible;

            Logger.Record("批注", "请求进入批注", "屏幕 " + Screen.FromPoint(Cursor.Position).Bounds.Width + "x" +
                Screen.FromPoint(Cursor.Position).Bounds.Height,
                "进入前状态 · " + Logger.Context(), "开始冻结", src);

            // 球状态下主窗从未显示过，WebView2 往往还没初始化。
            // 先临时显示一下让它把内核建起来（800ms），再继续冻结流程——
            // 不这么做的话，球状态按热键会一直提示"界面还没准备好"。
            if (Main.Web.CoreWebView2 == null)
            {
                Main.Show();
                Main.BumpTop();
                WaitWebReadyThenEnter(src, 25);   // 最多等 5 秒（25 × 200ms）
                return;
            }

            ContinueEnter(src);
        }

        /// <summary>
        /// WebView2 是异步初始化的，冷启动约 1.5~3 秒；固定延时不可靠，改成轮询。
        /// 球状态下首次按热键会看到主窗短暂出现，这是"正在准备"的反馈，随后被批注窗盖住。
        /// </summary>
        private void WaitWebReadyThenEnter(string src, int tries)
        {
            if (Main != null && Main.Web != null && Main.Web.CoreWebView2 != null)
            {
                ContinueEnter(src);
                return;
            }
            if (tries <= 0)
            {
                CancelEnter();
                MessageBox.Show("界面内核启动超时，请稍后重试。", "讲台批注", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var t = new Timer { Interval = 200 };
            t.Tick += (s2, e2) =>
            {
                t.Stop();
                t.Dispose();
                WaitWebReadyThenEnter(src, tries - 1);
            };
            t.Start();
        }

        private void ContinueEnter(string src)
        {
            if (Main == null || Main.Web == null || Main.Web.CoreWebView2 == null)
            {
                CancelEnter();
                MessageBox.Show("界面还没准备好，请稍后再试。", "讲台批注", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            try
            {
                // 让页面记下当前位置并上报计时状态。
                // 用 PostWebMessage 而不是 ExecuteScriptAsync：主窗隐藏时脚本请求永不返回，
                // 而消息是投递式的，页面能跑就跑，不能跑也不阻塞我们。
                SendToWebRaw("anonFreeze");

                // 隐藏主窗，抓屏才不会抓到自己。
                // 注意：隐藏期间 WebView2 的脚本请求会挂住（ExecuteScriptAsync 永不返回），
                // 所以点名不在页面里做，改由 C# 侧抽选，退出后再把结果同步回去。
                // 也不能改成"挪到屏幕外"：那样渲染进程同样被判定为不可见，回来会整窗空白。
                _savedMainBounds = Main.Bounds;
                Main.Hide();
                if (Ball != null && !Ball.IsDisposed) Ball.Hide();
                Logger.Record("批注", "隐藏主窗准备抓屏", "",
                    "主窗 " + _savedMainBounds.Width + "x" + _savedMainBounds.Height +
                    " · 等待 140ms 后抓屏 · " + Logger.Context(), "已隐藏", src);

                // 等 140ms 让桌面重绘完成再抓屏
                var t = new Timer { Interval = 140 };
                t.Tick += (s2, e2) =>
                {
                    t.Stop();
                    t.Dispose();
                    CaptureAndOpen(src);
                };
                t.Start();
            }
            catch (Exception ex)
            {
                CancelEnter();
                Logger.Record("批注", "进入失败", "", ex.Message, "", src);
            }
        }

        private void CaptureAndOpen(string src)
        {
            var area = Screen.FromPoint(Cursor.Position).Bounds;
            Bitmap shot = null;
            try
            {
                shot = ScreenCapture.Capture(area);

                if (ScreenCapture.LooksBlank(shot) && !AutoAnnotate)
                {
                    var r = MessageBox.Show(
                        "当前画面几乎是纯色，可能没抓到真实内容（部分播放器开了硬件加速会这样）。\r\n\r\n仍要继续批注吗？",
                        "讲台批注", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                    if (r != DialogResult.Yes)
                    {
                        shot.Dispose();
                        CancelEnter();
                        return;
                    }
                }

                // 原图留一份（将来导出用），窗体持有另一份用于显示
                try { shot.Save(Path.Combine(AppState.Dir, "annotate-base.png"), ImageFormat.Png); } catch { }

                // 抓完立刻把主窗放回来（马上会被全屏批注窗盖住，屏幕上看不到）。
                // 不能长时间隐藏：WebView2 的渲染进程会被挂起，退出批注后整窗一片空白。
                // 放回来还有个好处——批注里点名能即时同步到主界面，退出时不用再刷一次。
                // 这里用 Show()（会把 Visible 置真）：只让它 WS_VISIBLE 亮着、Visible 还是 false 的话，
                // WebView2 控件会认为自己是隐藏的、把渲染停掉，批注里点球打开面板时又要重新等首帧。
                // 焦点不用担心：紧接着批注窗 Show + Activate（OnShown 里还会强制抢一次前台），
                // 而且批注窗是全屏 topmost，会立刻把主窗盖住，肉眼看不到闪。
                if (Main != null)
                {
                    Main.Show();
                    Main.BumpTop();
                }



                _annotator = new AnnotatorForm(area, shot);
                try
                {
                    bool calOk = State != null && State.palmCalFinger > 0 && State.palmCalPalm > State.palmCalFinger
                        && (State.palmCalW == 0 || (State.palmCalW == area.Width && State.palmCalH == area.Height));
                    if (calOk) _annotator.SetPalmCalibration(State.palmCalFinger, State.palmCalPalm, area.Width, area.Height);
                    _annotator.SetTouchDebug(State.showTouch);
                    _annotator.SetSmartShape(State.smartShape);
                    _annotator.SetWidth(State.inkWidth);
                    if (_calibrating) _annotator.BeginCalibration();
                }
                catch { }
                _annotator.ExitRequested += EndAnnotate;
                // 批注窗里按 P / 点球：都走同一条路——把主界面请到上面来
                _annotator.PanelRequested += () => ToggleAnnotatePanel("批注窗");
                _annotator.SetTimer(_annoTimerRunning, _annoTimerRemain);
                shot = null;                 // 所有权交给窗体，退出时由窗体释放
                _annotator.Show();
                _annotator.Activate();

                // 球放在批注窗之后顶起来：两者都是 topmost，后 bump 的在上面。
                // 批注里点球就出点名界面，老师不用退出批注。
                if (!_calibrating) RaiseBallForAnnotate();

                // 告诉页面"现在在批注里"：批注按钮要变状态、再点就提示已进入
                SendAnnotateState(true);

                Logger.Record("批注", "进入批注", "屏幕 " + area.Left + "," + area.Top + " " + area.Width + "x" + area.Height,
                    "已冻结并截屏 · 悬浮球已顶到批注窗之上 · " + Logger.Context(), "成功", src);
            }
            catch (Exception ex)
            {
                if (shot != null) { try { shot.Dispose(); } catch { } }
                Logger.Record("批注", "截屏或开窗失败", "", ex.ToString(), "失败", src);
                CancelEnter();
                MessageBox.Show("截屏失败：" + ex.Message, "讲台批注", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>把悬浮球顶到批注窗之上。</summary>
        /// <param name="overPanel">
        /// true = 点名面板（主窗）正开着，球要挂在**主窗**名下。
        /// 因为把球提到最上层时，系统会连带把它的属主也提上来——属主是批注窗就会把主窗重新盖住。
        /// 让球挂在主窗名下，顺序由系统保证：批注窗 &lt; 主窗 &lt; 球。
        /// </param>
        private void RaiseBallForAnnotate(bool overPanel = false)
        {
            EnsureBall();
            if (Ball == null) return;
            try
            {
                // 两个都是 topmost，靠 SetWindowPos 排不出先后（都置顶时它不保证顺序）。
                // 用"附属窗口"关系排序：系统规定附属窗永远在属主之上，稳。
                Form owner = overPanel && Main != null && !Main.IsDisposed ? (Form)Main : _annotator;
                if (owner != null && Ball.Owner != owner) Ball.Owner = owner;
                Ball.Show();
                CancelHide();
                RevealBall();
                Native.SetWindowPos(Ball.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
                EnsureBallOnTop();

                Logger.Record("悬浮球", overPanel ? "面板中显示小球" : "批注中显示小球", "",
                    "附属窗=" + (overPanel ? "点名面板" : "批注窗") + "，可拖动、可点 · " + Logger.Context(),
                    "已显示", "批注");
            }
            catch (Exception ex)
            {
                Logger.RecordEx("悬浮球", "批注中显示小球失败", "",
                    ex.Message + " · " + Logger.Context(), "失败", "批注", ex);
            }
        }

        private void CancelEnter()
        {
            InAnnotate = false;
            _calibrating = false;
            AnnotatePanelOpen = false;
            _panelHidBall = false;
            try
            {
                if (Main != null && !Main.IsDisposed)
                    Main.TopMost = State != null && State.alwaysOnTop;
            }
            catch { }
            DetachBallOwner();      // 必须在关窗之前，否则球会被连带关掉
            if (_annotator != null)
            {
                try { _annotator.Close(); _annotator.Dispose(); } catch { }
                _annotator = null;
            }
            RestoreMain();
            SendAnnotateState(false);
            Logger.Record("批注", "取消进入批注", "",
                "回滚到进入前状态 · " + Logger.Context(), "已回滚", "系统");
        }

        /// <summary>页面在进入批注时上报的计时状态（只在进入时报一次，之后批注窗本地走）。</summary>
        public void SetAnnotateTimer(bool running, int remainMs)
        {
            _annoTimerRunning = running;
            _annoTimerRemain = Math.Max(0, remainMs);
            if (_annotator != null)
            {
                try { _annotator.SetTimer(_annoTimerRunning, _annoTimerRemain); } catch { }
            }
        }


        // ============ 批注中的点名面板（就是主窗口本身） ============

        private static Dictionary<string, object> SimpleMsg(string type)
        {
            var d = new Dictionary<string, object>();
            d["type"] = type;
            return d;
        }

        private void SendToWebRaw(string type)
        {
            try { if (Main != null) Main.SendToJs(SimpleMsg(type)); } catch { }
        }

        /// <summary>把"现在是/不是在批注里"告诉页面：批注按钮据此变色，再点就提示已进入。</summary>
        private void SendAnnotateState(bool on)
        {
            try
            {
                if (Main == null || Main.IsDisposed) return;
                Main.SendToJs(new Dictionary<string, object>
                {
                    { "type", "annotateState" }, { "on", on }
                });

                // 退出批注时面板状态一并清零，免得页面还留着"面板开着"的标记
                if (!on)
                {
                    Main.SendToJs(new Dictionary<string, object>
                    {
                        { "type", "annotatePanel" }, { "on", 0 }
                    });
                }
            }
            catch { }
        }

        /// <summary>已经进入批注时又点「批注」：给一句明确提示，而不是静默无反应。</summary>
        private void NotifyAlreadyAnnotating(string src)
        {
            try
            {
                if (Main != null && !Main.IsDisposed)
                {
                    Main.SendToJs(new Dictionary<string, object>
                    {
                        { "type", "toast" }, { "msg", "已经进入批注模式了" }
                    });
                }
            }
            catch { }

            Logger.Record("批注", "重复请求进入批注", "已在批注中",
                "已提示「已经进入批注模式了」· 点悬浮球可打开点名界面 · " + Logger.Context(),
                "已忽略", src);
        }

        /// <summary>批注中点球：开/关点名面板。</summary>
        public void ToggleAnnotatePanel(string src = "点击")
        {
            if (!InAnnotate)
            {
                Expand(src);
                return;
            }
            if (AnnotatePanelOpen) HideAnnotatePanel(src);
            else ShowAnnotatePanel(src);
        }

        /// <summary>
        /// 把主界面请到批注窗之上。它和批注前的界面是同一个窗口、同一份页面，
        /// 所以抽选、倒计时、名单、设置全都能用，不需要另做一套简版面板。
        /// </summary>
        public void ShowAnnotatePanel(string src = "点击")
        {
            if (!InAnnotate || Main == null || Main.IsDisposed) return;

            AnnotatePanelOpen = true;
            _panelHidBall = false;

            try
            {
                // 1) 先摆位置，再顶上去：摆的过程不闪，因为窗口本来就在屏幕里（被批注窗盖着）
                PlacePanelNearBall();

                // 2) 主窗从"批注窗下面"提到"批注窗上面"。
                //    批注窗是 topmost，所以主窗必须是 topmost 才能压住它。
                Main.TopMost = true;
                Main.Show();            // 用 Show 而不是 ShowNoActivate：面板要接键盘，Visible 也要为真
                Main.BumpTop();

                // 3) 球要留在面板之上：把球挂到主窗名下再 bump，
                //    这样系统只会把主窗一起提上来，不会把批注窗提上来盖住主窗。
                if (!_panelHidBall) RaiseBallForAnnotate(true);

                Main.Activate();
                Main.Focus();
                if (Main.Web != null) Main.Web.Focus();

                // 4) 页面进入"批注中浮层"状态：Esc 可直接收起面板
                Main.SendToJs(new Dictionary<string, object>
                {
                    { "type", "annotatePanel" }, { "on", 1 }
                });

                Logger.Record("批注", "打开点名界面", "与批注前完全一致",
                    "主窗已顶到批注窗之上 · 抽选/倒计时/名单/设置均可用 · " + Logger.Context(),
                    "已打开", src);
            }
            catch (Exception ex)
            {
                Logger.RecordEx("批注", "打开点名界面失败", "",
                    ex.Message + " · " + Logger.Context(), "失败", src, ex);
            }
        }

        /// <summary>收起点名面板，回到纯批注状态。</summary>
        public void HideAnnotatePanel(string src = "点击")
        {
            if (!AnnotatePanelOpen) return;
            AnnotatePanelOpen = false;

            try
            {
                if (Main != null && !Main.IsDisposed)
                {
                    // 关键：不 Hide()。隐藏窗口会让 WebView2 的渲染进程被挂起，
                    // 下次打开又白屏一下（这正是"点球后空白一会儿"的成因之一）。
                    // 取消置顶就够了——批注窗是 topmost，自然把它盖住。
                    Main.TopMost = false;

                    // 球回到"批注窗的附属窗"，继续保持盖在批注窗之上
                    try
                    {
                        if (Ball != null && !Ball.IsDisposed && _annotator != null && Ball.Owner != _annotator)
                            Ball.Owner = _annotator;
                    }
                    catch { }

                    // 窗口位置还原成批注前的位置，下次点球重新摆到球旁边
                    if (_savedMainBounds.Width > 0) Main.Bounds = _savedMainBounds;

                    Main.SendToJs(new Dictionary<string, object>
                    {
                        { "type", "annotatePanel" }, { "on", 0 }
                    });
                }

                if (_panelHidBall)
                {
                    _panelHidBall = false;
                    ShowBallSafe("收起面板");
                }

                if (_annotator != null) _annotator.FocusForInput();

                Logger.Record("批注", "收起点名界面", "",
                    "主窗退回批注窗之下，继续批注 · " + Logger.Context(), "已收起", src);
            }
            catch (Exception ex)
            {
                Logger.RecordEx("批注", "收起点名界面失败", "",
                    ex.Message + " · " + Logger.Context(), "失败", src, ex);
            }
        }

        /// <summary>
        /// 面板摆到球旁边：球在右半边就摆左边，反之摆右边；
        /// 两边都放不下才居中，并（必要时）把球临时藏起来，保证球不会压在面板底下点不到。
        /// </summary>
        private void PlacePanelNearBall()
        {
            if (Main == null) return;

            var wa = Screen.PrimaryScreen.WorkingArea;
            Rectangle ball = Rectangle.Empty;
            try
            {
                if (Ball != null && !Ball.IsDisposed)
                {
                    ball = Ball.CircleRect;
                    wa = WorkAreaAt(ball.Location);
                }
            }
            catch { }

            var size = Main.Size;
            int gap = Metrics.Px(14);

            // 窗口比工作区还大时先收一收，否则怎么摆都出屏
            if (size.Width > wa.Width) size.Width = wa.Width;
            if (size.Height > wa.Height) size.Height = wa.Height;
            if (size != Main.Size) Main.Size = size;

            int x = wa.Left + (wa.Width - size.Width) / 2;
            int y = wa.Top + (wa.Height - size.Height) / 2;
            bool placed = false;

            if (!ball.IsEmpty)
            {
                bool ballOnRight = (ball.Left + ball.Width / 2) > (wa.Left + wa.Width / 2);

                // 先试"球的另一侧"，让开球
                if (ballOnRight && ball.Left - gap - size.Width >= wa.Left)
                {
                    x = ball.Left - gap - size.Width;
                    y = ball.Top;
                    placed = true;
                }
                else if (!ballOnRight && ball.Right + gap + size.Width <= wa.Right)
                {
                    x = ball.Right + gap;
                    y = ball.Top;
                    placed = true;
                }
                else if (ball.Left - gap - size.Width >= wa.Left)   // 退一步：不管球在哪，能放左边就放左边
                {
                    x = ball.Left - gap - size.Width;
                    y = ball.Top;
                    placed = true;
                }
                else if (ball.Right + gap + size.Width <= wa.Right)
                {
                    x = ball.Right + gap;
                    y = ball.Top;
                    placed = true;
                }
            }

            x = Math.Max(wa.Left, Math.Min(x, wa.Right - size.Width));
            y = Math.Max(wa.Top, Math.Min(y, wa.Bottom - size.Height));
            Main.Location = new Point(x, y);

            // 实在躲不开球（小屏 + 大窗），把球临时收起来，面板关掉时再放回去
            if (placed) return;
            try
            {
                var r = new Rectangle(Main.Location, Main.Size);
                r.Inflate(Metrics.Px(6), Metrics.Px(6));
                if (Ball != null && !Ball.IsDisposed && Ball.Visible && r.IntersectsWith(ball))
                {
                    Ball.Hide();
                    _panelHidBall = true;
                }
            }
            catch { }
        }

        /// <summary>退出批注：关窗 → 还原点名界面。顺序不能反。</summary>
        public void EndAnnotate()
        {
            if (!InAnnotate) return;
            InAnnotate = false;

            // 面板可能还开着：先把置顶还原（否则退出后主窗永远压在别的窗口上面），
            // 位置交给 RestoreMain 统一还原。
            AnnotatePanelOpen = false;
            _panelHidBall = false;
            try
            {
                if (Main != null && !Main.IsDisposed)
                    Main.TopMost = State != null && State.alwaysOnTop;
            }
            catch { }

            // 先合成保存，再关窗——关掉之后底图与笔迹层就没了。
            // 5.8.2：只有真的画过/移动过才截图；一次会话只存一张；JPG 按日期归档。
            string saved = null;
            string saveErr = null;
            bool hadAnnotation = false;
            if (_annotator != null)
            {
                if (_calibrating)
                {
                    bool done = _annotator.CalibrationDone;
                    int f = _annotator.CalFinger, p = _annotator.CalPalm;
                    int cw = _annotator.Width, ch = _annotator.Height;
                    _calibrating = false;
                    if (done && f > 0 && p > f && State != null)
                    {
                        State.palmCalFinger = f;
                        State.palmCalPalm = p;
                        State.palmCalW = cw;
                        State.palmCalH = ch;
                        State.Save();
                        Logger.Record("批注", "手掌校准完成", "手指 " + f + " / 手掌 " + p,
                            "屏幕 " + cw + "x" + ch + " · 阈值 " + _annotator.CurrentPalmThreshold + " · " + Logger.Context(),
                            "已保存", "界面");
                        try
                        {
                            if (Main != null) Main.SendToJs(new Dictionary<string, object> {
                                { "type", "toast" }, { "msg", "手掌校准完成" } });
                        }
                        catch { }
                        SendSync();
                    }
                }
                try
                {
                    hadAnnotation = _annotator.HasAnnotation;
                    if (hadAnnotation && !_annoShotDone)
                    {
                        _annoShotDone = true;
                        using (var compose = _annotator.Compose())
                        {
                            var r = AnnotateStore.SaveSession(compose, DateTime.Now, State);
                            if (r.Ok)
                            {
                                saved = r.Path;
                                Logger.Record("批注", "保存批注截图", Path.GetFileName(r.Path),
                                    (r.Renamed ? "同一分钟已有同名文件，已顺延序号 · " : "") +
                                    "JPG · " + AnnotateStore.SummaryForLog(r.Root) + " · " + Logger.Context(),
                                    "成功", "界面");
                            }
                            else
                            {
                                saveErr = r.Error;
                                Logger.Record("批注", "保存批注截图失败", r.Root,
                                    (r.Error ?? "") + " · 本次批注未能落盘 · " + Logger.Context(),
                                    "失败", "界面");
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    saveErr = AnnotateStore.Explain(ex);
                    Logger.RecordEx("批注", "保存批注失败", "", ex.Message + " · " + Logger.Context(),
                        "失败", "界面", ex);
                }

                DetachBallOwner();   // 先解除附属关系，再关批注窗：否则球会被一起关掉、再也显示不出来
                try { _annotator.Close(); _annotator.Dispose(); } catch { }
                _annotator = null;
            }

            RestoreMain();
            SendAnnotateState(false);

            // 存图失败要当面说清楚（老师以为已经存好了是最坏的情况）
            if (!string.IsNullOrEmpty(saveErr))
            {
                try
                {
                    if (Main != null && !Main.IsDisposed)
                        Main.SendToJs(new Dictionary<string, object>
                        {
                            { "type", "toast" },
                            { "msg", "本次批注截图保存失败：" + saveErr + "（可在 设置 → 维护 → 课堂批注 检查储存位置）" }
                        });
                }
                catch { }
            }

            Logger.Record("批注", "退出批注", "",
                (saved != null ? "已保存 " + saved
                    : (hadAnnotation ? "本次批注未生成图片" : "本页没有批注，未生成文件")) +
                " · " + Logger.Context(), "成功", "界面");

            // 跨零点时顺手把前一天的图并成 PDF（后台跑，不挡退出）
            try { AnnotateArchive.Nudge(); } catch { }
        }

        /// <summary>
        /// 退出批注后还原主界面。这里每一步都可能因为"球/窗口已被释放"抛异常，
        /// 所以全程兜住并落日志——旧版这里异常一抛，后面的球就再也不会显示了。
        /// </summary>
        private void RestoreMain()
        {
            try
            {
                if (Main != null && !Main.IsDisposed)
                {
                    if (_savedMainBounds.Width > 0) Main.Bounds = _savedMainBounds;
                    if (_wasMainVisible)
                    {
                        Main.Show();
                        Main.BumpTop();
                    }
                    else
                    {
                        Main.Hide();
                    }
                }

                EnsureBall();
                try { if (Ball != null && !Ball.IsDisposed) Ball.Owner = null; } catch { }   // 解除附属关系，否则批注窗关不掉
                EnsureBallOnTop();

                if (_wasBallVisible)
                {
                    ShowBallSafe("退出批注");
                    SyncPeekForm();
                }
                else
                {
                    CancelHide();
                    if (Ball != null && !Ball.IsDisposed) Ball.Hide();
                }

                Logger.Record("批注", "恢复主界面",
                    _wasMainVisible ? "主窗口恢复显示" : "主窗口保持隐藏",
                    (_wasBallVisible ? "悬浮球恢复显示" : "悬浮球保持隐藏") + " · " + Logger.Context(),
                    "已恢复", "系统");
            }
            catch (Exception ex)
            {
                Logger.RecordEx("批注", "恢复主界面失败", "",
                    ex.Message + " · " + Logger.Context(), "失败", "系统", ex);
                // 最后兜底：无论如何要让球回来，否则用户连入口都没有
                try
                {
                    Ball = null;
                    EnsureBall();
                    if (Ball != null) { Ball.Show(); SettleBall(true); }
                }
                catch (Exception ex2)
                {
                    Logger.RecordEx("批注", "恢复主界面兜底失败", "", ex2.Message, "失败", "系统", ex2);
                }
            }

            try
            {
                if (Main != null && !Main.IsDisposed) Main.SendToJs(SimpleMsg("anonResume"));
            }
            catch { }
        }

        public void ShowSettings(string src = "点击")
        {
            Expand(src);
            SendToWeb("settings", null, src);
        }

        public void ResetRound()
        {
            SendToWeb("reset", null, "托盘");
        }

        public void SendToWeb(string type, int? n, string src = null)
        {
            if (Main == null) return;
            var d = new Dictionary<string, object> { { "type", type } };
            if (n.HasValue) d["n"] = n.Value;
            if (!string.IsNullOrEmpty(src)) d["src"] = src;
            Main.SendToJs(d);
        }

        public void OnTimerDone()
        {
            // 批注期间主窗是被批注窗盖着的（只是"显示但不可见"），
            // 这里一 bump 就会突然盖住批注画面，所以直接不动它。
            if (InAnnotate) return;
            if (Main != null && Main.Visible) Main.BumpTop();
        }

        // ---------------- 小球停靠 / 半隐 ----------------
        // 一条规则：靠近屏幕左右两侧就吸过去，离得远就原地停住。
        // 收起窗口、拖动小球、换界面比例，全走这一套判断。

        /// <summary>矩形是否贴着工作区左边或右边。贴边距离随界面比例缩放。</summary>
        public DockSide EdgeOf(Rectangle rect, Rectangle wa)
        {
            if (State != null && !State.snap) return DockSide.None;
            int snap = Metrics.SnapPx;
            int dl = rect.Left - wa.Left;
            int dr = wa.Right - rect.Right;
            if (dl <= snap && dl <= dr) return DockSide.Left;
            if (dr <= snap) return DockSide.Right;
            return DockSide.None;
        }

        /// <summary>贴边时圆球左边缘应在的横坐标。</summary>
        private int DockedCircleX(DockSide side, Rectangle wa, bool hidden)
        {
            int dot = Ball.BallSizePx;
            if (side == DockSide.Left) return hidden ? wa.Left + PEEK - dot : wa.Left;
            return hidden ? wa.Right - PEEK : wa.Right - dot;
        }

        /// <summary>
        /// 球落位后的统一收口：就近吸附（靠边才吸）、夹进工作区、贴边后按需半隐。
        /// animMs = 0 表示直接跳过去（换比例时用，避免多余动画）。
        /// </summary>
        public void SettleBall(bool save, int animMs = 150)
        {
            if (Ball == null || Ball.IsDisposed) return;
            var cr = Ball.CircleRect;
            var wa = WorkAreaAt(cr.Location);
            int dot = Ball.BallSizePx;

            BallDock = EdgeOf(cr, wa);
            BallHidden = false;

            int y = Math.Max(wa.Top, Math.Min(cr.Y, wa.Bottom - dot));
            int x = BallDock != DockSide.None
                ? DockedCircleX(BallDock, wa, false)
                : Math.Max(wa.Left, Math.Min(cr.X, wa.Right - dot));

            MoveCircleAnimated(new Point(x, y), animMs);

            if (save)
            {
                State.ballPos = new Pos { x = x - Ball.PadPx, y = y - Ball.PadPx };
                State.Save();
            }
            if (BallDock != DockSide.None && State.autoHide) ScheduleHide(1300);
        }

        public void ScheduleHide(int delay)
        {
            CancelHide();
            // 批注期间球必须常驻：面板、抽选都靠它，半隐会让老师点不到
            if (InAnnotate) return;
            // 自由停放的球不半隐：它没贴边，藏起来就找不到了
            if (BallDock == DockSide.None || State == null || !State.autoHide) return;
            _hideTimer = new Timer { Interval = Math.Max(200, delay) };
            _hideTimer.Tick += (s, e) =>
            {
                _hideTimer.Stop();
                _hideTimer.Dispose();
                _hideTimer = null;
                HideBall();
            };
            _hideTimer.Start();
        }

        public void CancelHide()
        {
            if (_hideTimer != null)
            {
                _hideTimer.Stop();
                _hideTimer.Dispose();
                _hideTimer = null;
            }
        }

        /// <summary>
        /// 保证小球实例可用。
        /// 批注窗关闭时若球还挂在它名下（Owner），WinForms 会把附属窗一起关掉并释放，
        /// 之后 Ball.Show() 直接抛 ObjectDisposedException —— 这正是"退出批注后收成小球就没了"的根因。
        /// 这里做最后兜底：发现实例已释放，就按上次位置重建一个。
        /// </summary>
        private void EnsureBall()
        {
            if (Ball != null && !Ball.IsDisposed) return;
            try
            {
                bool rebuilt = Ball != null;
                Ball = new BallForm();
                Ball.ApplyScale();

                var bp = State != null ? State.ballPos : null;
                var def = DefaultBallPos();
                int x = bp != null && bp.x != 0 ? bp.x : def.X;
                int y = bp != null && bp.y != 0 ? bp.y : def.Y;
                Ball.MoveTo(x, y);

                BallDock = DockSide.None;
                BallHidden = false;
                Logger.Record("悬浮球", rebuilt ? "重建小球" : "创建小球",
                    rebuilt ? "原实例已被释放" : "首次创建",
                    "位置 (" + x + "," + y + ") · " + Logger.Context(), "已就绪", "系统");
            }
            catch (Exception ex)
            {
                Logger.RecordEx("悬浮球", "重建小球失败", "", ex.Message, "失败", "系统", ex);
            }
        }

        /// <summary>
        /// 解除"球挂在批注窗名下"的附属关系。必须在关闭批注窗之前调用，
        /// 否则关闭属主窗会连带关闭球（球被 Dispose 后不再显示）。
        /// </summary>
        private void DetachBallOwner()
        {
            if (Ball == null || Ball.IsDisposed) return;
            try
            {
                // 属主可能是批注窗，也可能是批注中的点名面板（主窗），一律解除
                if (Ball.Owner != null) Ball.Owner = null;
                EnsureBallOnTop();
            }
            catch (Exception ex)
            {
                Logger.RecordEx("悬浮球", "解除附属关系失败", "", ex.Message, "失败", "系统", ex);
            }
        }

        /// <summary>
        /// 把球重新压到最上层。改 Owner / 主窗 BumpTop / 退出批注之后，z 序可能被主窗盖住，
        /// 表现为"球偶尔不见了/没置顶"。所有会动 z 序的地方收口到这里。
        /// </summary>
        private void EnsureBallOnTop()
        {
            if (Ball == null || Ball.IsDisposed || !Ball.Visible) return;
            try
            {
                Ball.TopMost = true;
                if (Ball.IsHandleCreated)
                {
                    Native.SetWindowPos(Ball.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
                }
            }
            catch (Exception ex)
            {
                Logger.RecordEx("悬浮球", "重新置顶失败", "", ex.Message, "失败", "系统", ex);
            }
        }

        /// <summary>显示小球：实例失效时自动重建；显示失败一定要落日志，不能静静消失。</summary>
        public void ShowBallSafe(string src)
        {
            EnsureBall();
            if (Ball == null) return;

            try
            {
                Ball.Show();
                BallHidden = false;
                SettleBall(true);
                EnsureBallOnTop();
            }
            catch (Exception ex)
            {
                Logger.RecordEx("悬浮球", "显示失败", "", ex.Message + " · " + Logger.Context(), "失败", src, ex);
                Ball = null;                 // 强制下次重建
                EnsureBall();
                try
                {
                    if (Ball != null) { Ball.Show(); BallHidden = false; SettleBall(true); }
                }
                catch (Exception ex2)
                {
                    Logger.RecordEx("悬浮球", "重建后仍显示失败", "", ex2.Message, "失败", src, ex2);
                }
            }

            Logger.Record("悬浮球", "显示小球", "",
                "可见=" + (Ball != null && !Ball.IsDisposed && Ball.Visible) + " · " + Logger.Context(), "已显示", src);
        }

        public void HideBall()
        {
            // 批注期间球是唯一入口，绝不能自己缩到屏幕外
            if (InAnnotate) return;
            if (Ball == null || Ball.IsDisposed || BallDock == DockSide.None || BallHidden) return;
            var cr = Ball.CircleRect;
            var wa = WorkAreaAt(cr.Location);
            BallHidden = true;
            MoveCircleAnimated(new Point(DockedCircleX(BallDock, wa, true), cr.Y), 300);
            Logger.Record("悬浮球", "半隐收起", BallDock == DockSide.Left ? "贴左边" : "贴右边",
                "空闲后只露一半，鼠标靠近自动弹出 · " + Logger.Context(), "已半隐", "系统");
        }

        public void RevealBall()
        {
            CancelHide();
            if (Ball == null || Ball.IsDisposed || BallDock == DockSide.None || !BallHidden) return;
            var cr = Ball.CircleRect;
            var wa = WorkAreaAt(cr.Location);
            BallHidden = false;
            MoveCircleAnimated(new Point(DockedCircleX(BallDock, wa, false), cr.Y), 240, true);
            Logger.Record("悬浮球", "弹出小球", "", "从半隐滑出为整球 · " + Logger.Context(), "已显示", "系统");
        }

        /// <summary>
        /// 按「圆心矩形」的左上角做缓动移动，实际窗体位置会自动扣掉内边距。
        /// spring = true 时用 easeOutBack，滑出来时带一点点回弹，像「探头」。
        /// 动画收口时统一对齐半隐形态，避免每处调用各写一遍。
        /// </summary>
        private void MoveCircleAnimated(Point targetCircle, int ms, bool spring = false)
        {
            if (Ball == null) return;
            if (_animTimer != null) { _animTimer.Stop(); _animTimer.Dispose(); _animTimer = null; }

            Point from = Ball.CircleRect.Location;
            if (ms <= 0)
            {
                Ball.MoveTo(targetCircle.X - Ball.PadPx, targetCircle.Y - Ball.PadPx);
                SyncPeekForm();
                return;
            }

            _animFrom = from;
            _animTo = targetCircle;
            _animStart = DateTime.UtcNow;
            _animMs = ms;
            BallBusy = true;

            _animTimer = new Timer { Interval = 15 };
            _animTimer.Tick += (s, e) =>
            {
                double t = Math.Min(1, (DateTime.UtcNow - _animStart).TotalMilliseconds / _animMs);
                double k;
                if (spring)
                {
                    double p = t - 1;
                    k = 1 + 2.70158 * p * p * p + 1.70158 * p * p;   // easeOutBack：轻微超调后归位
                }
                else k = 1 - Math.Pow(1 - t, 3);
                int x = (int)Math.Round(_animFrom.X + (_animTo.X - _animFrom.X) * k);
                int y = (int)Math.Round(_animFrom.Y + (_animTo.Y - _animFrom.Y) * k);
                Ball.MoveTo(x - Ball.PadPx, y - Ball.PadPx);
                if (t >= 1)
                {
                    // 终点对齐（回弹的尾巴要抹掉），并把半隐形态和位置状态同步过去
                    Ball.MoveTo(_animTo.X - Ball.PadPx, _animTo.Y - Ball.PadPx);
                    SyncPeekForm();
                    _animTimer.Stop();
                    _animTimer.Dispose();
                    _animTimer = null;
                    BallBusy = false;
                }
            };
            _animTimer.Start();
        }

        /// <summary>
        /// 半隐形态只由「是否贴边 + 是否隐藏」两个状态决定，所有动画收口都调它，
        /// 免得各个入口各写一遍、漏一个就出现「露着半个球但画着整球」。
        /// </summary>
        private void SyncPeekForm()
        {
            if (Ball == null) return;
            bool peek = BallHidden && BallDock != DockSide.None;
            Ball.SetPeek(peek, BallDock == DockSide.Left);
            if (peek) StartHotZone(); else StopHotZone();
        }

        /// <summary>
        /// 半隐时球有一半在屏幕外，露出来的那点面积点起来太累。
        /// 这里用 90ms 轮询代替鼠标钩子：手挪到屏幕边缘球所在的这一竖块，球就自己探头出来。
        /// 代价可以忽略，比全局钩子稳当。
        /// </summary>
        private void StartHotZone()
        {
            StopHotZone();
            _hotTimer = new Timer { Interval = 90 };
            _hotTimer.Tick += (s, e) =>
            {
                if (Ball == null || !BallHidden || BallDock == DockSide.None) { StopHotZone(); return; }
                if (BallBusy) return;
                var cr = Ball.CircleRect;
                var wa = WorkAreaAt(cr.Location);
                // 热区终点刚好等于球滑出后的边缘，纵向只放宽一点点：
                // 这样「进了热区」就一定能点到球，不会出现弹出来又缩回去的抖动
                var p = Cursor.Position;
                int m = Ball.BallSizePx - Metrics.Px(Metrics.Peek);   // 半隐露出宽度 → 整球右边缘的差值
                int vm = Metrics.Px(8);
                bool inY = p.Y >= cr.Top - vm && p.Y <= cr.Bottom + vm;
                bool inX = BallDock == DockSide.Left
                    ? (p.X >= wa.Left && p.X <= cr.Right + m)
                    : (p.X <= wa.Right && p.X >= cr.Left - m);
                if (inX && inY && Environment.TickCount - _lastHotReveal > 400)
                {
                    _lastHotReveal = Environment.TickCount;
                    RevealBall();
                }
            };
            _hotTimer.Start();
        }

        private void StopHotZone()
        {
            if (_hotTimer == null) return;
            _hotTimer.Stop();
            _hotTimer.Dispose();
            _hotTimer = null;
        }

        // ---------------- 设置 ----------------

        public void SetBig(bool big, bool syncWeb)
        {
            if (Main == null) return;
            // 全屏时改窗口大小没有意义，先退回普通窗口再切
            if (IsFullscreen) SetFullScreen(false);
            State.big = big;
            Main.ApplyMode(big, true);
            State.Save();
            if (syncWeb) SendSync();
        }

        public void SetPin(bool on)
        {
            State.alwaysOnTop = on;
            // 批注面板开着时必须保持置顶，否则一关"始终置顶"面板就掉到批注窗下面了
            if (Main != null) Main.TopMost = on || AnnotatePanelOpen;
            if (Ball != null) Ball.TopMost = on;
            State.Save();
            SendSync();
        }

        // ---------------- 全屏（考试倒计时用） ----------------

        private Rectangle? _fsRestore;
        private bool _fsWasTopMost;

        public bool IsFullscreen { get { return _fsRestore.HasValue; } }

        /// <summary>
        /// 铺满当前显示器（盖住任务栏），退出时回到原来的位置和大小。
        /// 只影响窗口，不改用户保存的窗口模式。
        /// </summary>
        public void SetFullScreen(bool on)
        {
            if (Main == null) return;

            if (on)
            {
                if (_fsRestore.HasValue) return;
                CancelHide();
                if (!Main.Visible) Expand();

                var scr = Screen.FromControl(Main);
                _fsWasTopMost = Main.TopMost;
                _fsRestore = new Rectangle(Main.Location, Main.Size);

                Main.Fullscreen = true;
                Main.BackColor = Color.Black;        // 全屏是黑底倒计时，别在边缘漏出浅色
                Main.Bounds = scr.Bounds;   // 含任务栏区域，考试时更干净
                Main.TopMost = true;
                Main.UpdateRegion();
                Main.BumpTop();
                Main.Activate();
                Logger.Record("窗口", "进入全屏", "考试倒计时", "铺满 " + scr.Bounds.Width + "×" + scr.Bounds.Height, "已全屏", "界面");
            }
            else
            {
                if (!_fsRestore.HasValue) return;
                var r = _fsRestore.Value;
                _fsRestore = null;

                Main.Fullscreen = false;
                Main.BackColor = Color.FromArgb(0xFB, 0xFB, 0xFE);
                Main.Bounds = r;
                Main.TopMost = State.alwaysOnTop ? true : _fsWasTopMost;
                Main.UpdateRegion();
                Main.BumpTop();
                Logger.Record("窗口", "退出全屏", "考试倒计时", "恢复窗口大小", "已恢复", "界面");
            }

            SendToWeb("fullscreen", on ? 1 : 0);
        }

        public bool SetAutoStart(bool on)
        {
            bool ok = false;
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RUN_KEY, true))
                {
                    if (k == null) return false;
                    if (on)
                    {
                        // 路径没变就不重复写，避免每次启动都动注册表
                        string want = "\"" + Application.ExecutablePath + "\"";
                        string cur = k.GetValue(RUN_NAME) as string;
                        if (!string.Equals(cur, want, StringComparison.OrdinalIgnoreCase))
                            k.SetValue(RUN_NAME, want, RegistryValueKind.String);
                    }
                    else k.DeleteValue(RUN_NAME, false);
                }
                ok = (IsAutoStartOn() == on);
            }
            catch { ok = false; }

            if (ok)
            {
                // 5.8.3：只有开关状态真的变了才写盘。
                // 以前每次启动都会走一遍 State.Save()（主文件 + 备份 + 名单.txt 三个文件），
                // 纯属"启动时同步写盘"，白白拖慢冷启动。
                bool changed = State.autoStart != on;
                State.autoStart = on;
                if (changed) State.Save();
            }
            SendSync();
            return ok;
        }

        public bool IsAutoStartOn()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RUN_KEY, false))
                {
                    if (k == null) return false;
                    var v = k.GetValue(RUN_NAME) as string;
                    return !string.IsNullOrEmpty(v);
                }
            }
            catch { return false; }
        }

        public void SetSnap(bool on)
        {
            State.snap = on;
            State.Save();

            if (!on && Ball != null)
            {
                // 关掉吸附：先把可能半隐的球推回完整位置，再解除停靠
                if (BallHidden)
                {
                    var cr = Ball.CircleRect;
                    var wa = WorkAreaAt(cr.Location);
                    var side = BallDock;
                    BallHidden = false;
                    if (side != DockSide.None)
                        MoveCircleAnimated(new Point(DockedCircleX(side, wa, false), cr.Y), 180);
                }
                BallDock = DockSide.None;
            }
            else if (Ball != null && Ball.Visible) SettleBall(true);

            SendSync();
        }

        public void SetAutoHide(bool on)
        {
            State.autoHide = on;
            State.Save();
            if (!on)
            {
                CancelHide();
                if (BallHidden) RevealBall();
            }
            else if (Ball != null && Ball.Visible) ScheduleHide(900);
            SendSync();
        }

        public void PatchState(Dictionary<string, object> patch)
        {
            if (patch == null) return;
            object v;

            bool namesSent = false;     // 这一批补丁里带了名单

            if (patch.TryGetValue("picked", out v)) State.picked = ToStrings(v);
            if (patch.TryGetValue("names", out v))
            {
                // 允许写成空数组：学生被删光时名单要能真的清空
                var a = ToStrings(v);
                if (a != null) { namesSent = true; State.names = a; }
            }
            if (patch.TryGetValue("demoList", out v)) State.demoList = ToBool(v, false);
            if (patch.TryGetValue("groups", out v)) State.groups = ToGroups(v);
            if (patch.TryGetValue("activeGroup", out v)) State.activeGroup = Convert.ToString(v) ?? "";
            if (patch.TryGetValue("noRepeat", out v)) State.noRepeat = ToBool(v, true);
            if (patch.TryGetValue("multi", out v)) State.multi = Math.Max(1, Math.Min(10, ToInt(v, 3)));
            if (patch.TryGetValue("sound", out v)) State.sound = ToBool(v, true);
            if (patch.TryGetValue("volume", out v)) State.volume = ToDouble(v, 0.9);
            if (patch.TryGetValue("showTouch", out v))
            {
                State.showTouch = ToBool(v, false);
                try { if (_annotator != null && !_annotator.IsDisposed) _annotator.SetTouchDebug(State.showTouch); } catch { }
            }
            if (patch.TryGetValue("timerPreset", out v)) State.timerPreset = ToInt(v, 3);
            if (patch.TryGetValue("timerPresetSec", out v)) State.timerPresetSec = Math.Max(60, Math.Min(12000, ToInt(v, 180)));

            bool rootChanged = false;
            if (patch.TryGetValue("annotateRoot", out v))
            {
                string want = (Convert.ToString(v) ?? "").Trim().Trim('"');
                string oldRoot = State.annotateRoot ?? "";
                if (want.Length == 0)
                {
                    if (oldRoot.Length != 0) { State.annotateRoot = ""; rootChanged = true; }
                }
                else if (Path.IsPathRooted(want) && want.IndexOfAny(Path.GetInvalidPathChars()) < 0)
                {
                    string norm;
                    try { norm = Path.GetFullPath(want).TrimEnd('\\'); }
                    catch { norm = want; }
                    if (!string.Equals(oldRoot, norm, StringComparison.OrdinalIgnoreCase))
                    {
                        State.annotateRoot = norm;
                        rootChanged = true;
                    }
                }
                else
                {
                    Logger.Record("设置", "批注目录无效", want, "必须是绝对路径，已忽略", "已忽略", "界面");
                }
            }

            bool changed = false;

            /* 检查更新（5.10.7）：更新源 = GitHub 用户名，仓库名固定。
               只允许字母数字和 - _ .，防止拼出奇怪的 URL 或带上 @ 前缀。 */
            if (patch.TryGetValue("updateOwner", out v))
            {
                string want = (Convert.ToString(v) ?? "").Trim().TrimStart('@');
                bool valid = want.Length == 0
                    || System.Text.RegularExpressions.Regex.IsMatch(want, "^[A-Za-z0-9._-]{1,64}$");
                if (!valid)
                {
                    Logger.Record("设置", "更新源无效", want, "只允许字母、数字、- _ .", "已忽略", "界面");
                    SendUpdateState("error", "用户名只能包含字母、数字、- _ .");
                }
                else if (!string.Equals(State.updateOwner ?? "", want, StringComparison.Ordinal))
                {
                    State.updateOwner = want;
                    State.lastCheckTick = 0;      // 换了源，立刻允许重新检查
                    changed = true;
                }
            }
            if (patch.TryGetValue("autoCheckUpdateOn", out v))
            {
                bool b = ToBool(v, true);
                if (b != State.autoCheckUpdateOn) { State.autoCheckUpdateOn = b; changed = true; }
            }
            if (patch.TryGetValue("skipVersion", out v))
            {
                State.skipVersion = Convert.ToString(v) ?? "";
                changed = true;
            }

            /* 智能图形（5.10.8）：批注里抬笔时自动规整 */
            if (patch.TryGetValue("smartShape", out v))
            {
                bool b = ToBool(v, true);
                if (b != State.smartShape)
                {
                    State.smartShape = b;
                    try { if (_annotator != null && !_annotator.IsDisposed) _annotator.SetSmartShape(b); } catch { }
                    changed = true;
                }
            }

            if (patch.TryGetValue("big", out v))
            {
                bool b = ToBool(v, State.big);
                if (b != State.big) { SetBig(b, false); changed = true; }
            }
            if (patch.TryGetValue("alwaysOnTop", out v))
            {
                bool b = ToBool(v, State.alwaysOnTop);
                if (b != State.alwaysOnTop) { SetPin(b); changed = true; }
            }
            if (patch.TryGetValue("snap", out v))
            {
                bool b = ToBool(v, State.snap);
                if (b != State.snap) { SetSnap(b); changed = true; }
            }
            if (patch.TryGetValue("autoHide", out v))
            {
                bool b = ToBool(v, State.autoHide);
                if (b != State.autoHide) { SetAutoHide(b); changed = true; }
            }

            State.Save();

            // 设置/名单落盘后留一条：换电脑对比配置、排查「设置没生效」都靠它
            if (changed || namesSent)
                Logger.Record("设置", "保存状态", namesSent ? "含名单变更" : "仅设置项",
                    Logger.ConfigSnapshot(), "已写入 state.json", "界面");

            if (rootChanged)
            {
                // 换了目录：当天也要在新目录上补跑一次清理，别等明天
                try { AnnotateCleanup.Reset(); } catch { }
                Logger.Record("设置", "修改批注储存位置", AnnotateStore.ResolveRoot(State),
                    "仅对之后的批注文件生效，已有文件不迁移", "已保存", "界面");
            }

            // 名单有变化（或采用了磁盘上更新的一份）就回读校验，并把结果告诉界面：
            // 「已保存」要真的看得见，写不进去也能立刻发现。
            bool adopted = State.LastSaveAdoptedRoster;
            if (adopted) SendRoster();
            if (namesSent || adopted)
                SendRosterSaved(AppState.VerifyNamesOnDisk(State.names), adopted);

            if (!changed || rootChanged) SendSync();
        }


        /// <summary>把宿主这边的名单推给界面（另一个窗口写入的更新名单被采用时）。</summary>
        public void SendRoster()
        {
            if (Main == null || State == null) return;
            Main.SendToJs(new Dictionary<string, object>
            {
                { "type", "roster" },
                { "names", State.names },
                { "picked", State.picked },
                { "groups", State.groups },
                { "activeGroup", State.activeGroup }
            });
        }

        private void SendRosterSaved(bool ok, bool adopted)
        {
            if (Main == null || State == null) return;
            Main.SendToJs(new Dictionary<string, object>
            {
                { "type", "rosterSaved" },
                { "ok", ok },
                { "count", State.names == null ? 0 : State.names.Length },
                { "adopted", adopted },
                { "path", AppState.FilePath },
                { "backup", AppState.RosterTxtPath }
            });
        }

        public void SendSync()
        {
            if (Main == null || State == null) return;

            /* 页面还没把内核跑起来时，这条消息一定进不去；而拼这份状态并不便宜：
               要读注册表、还要问一次批注归档的目录统计。启动路径上 SetAutoStart
               会调用它一次，纯属给启动加活。页面自己启动时会 loadState 拉全量，
               所以这里直接返回，什么都不会少。 */
            if (!Main.WebReady) return;

            var st = new Dictionary<string, object>
            {
                { "noRepeat", State.noRepeat },
                { "multi", State.multi },
                { "big", State.big },
                { "alwaysOnTop", State.alwaysOnTop },
                { "snap", State.snap },
                { "autoHide", State.autoHide },
                { "autoStart", IsAutoStartOn() },
                { "sound", State.sound },
                { "volume", State.volume },
                { "timerPreset", State.timerPreset },
                { "timerPresetSec", State.timerPresetSec },
                { "uiScale", State.uiScale },
                { "uiScaleActual", Metrics.Scale },
                { "annotateRoot", State.annotateRoot ?? "" },
                { "annotateRootResolved", AnnotateStore.ResolveRoot(State) },
                { "annotateDefaultRoot", AnnotateStore.DefaultRoot },
                { "annotateArchive", AnnotateArchive.DescribeForSettings(State) },
                { "annotateCleanup", AnnotateCleanup.StatusText },
                { "palmCalFinger", State.palmCalFinger },
                { "palmCalPalm", State.palmCalPalm },
                { "showTouch", State.showTouch }
            };
            Main.SendToJs(new Dictionary<string, object> { { "type", "sync" }, { "state", st } });
        }

        // ---------------- 托盘 ----------------

        private void BuildTray()
        {
            try
            {
                Icon icon = null;
                try { icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
                if (icon == null) icon = SystemIcons.Application;

                _tray = new NotifyIcon
                {
                    Icon = icon,
                    Text = "课堂工具箱 · 双击展开",
                    Visible = true
                };

                var menu = new ContextMenuStrip();
                menu.Items.Add(Item("展开窗口", (s, e) => Expand("托盘"), "expand"));
                menu.Items.Add(Item("抽选一人", (s, e) => ShowAndPick(1, "托盘"), "pick"));
                menu.Items.Add(Item("抽选多人…", (s, e) => ShowMultiPanel("托盘"), "multi"));
                menu.Items.Add(Item("学生名单 / 导入 Excel", (s, e) => ShowList("托盘"), "list"));
                menu.Items.Add(Item("设置…", (s, e) => ShowSettings("托盘"), "settings"));
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(Item("只留小球", (s, e) => CollapseToBall("托盘"), "ball"));
                menu.Items.Add(Item("重置本轮", (s, e) => ResetRound(), "reset"));
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(Item("退出", (s, e) => Quit("托盘"), "quit"));

                _tray.ContextMenuStrip = menu;
                _tray.DoubleClick += (s, e) => Toggle("托盘");

                // 热键被别人占用了要告诉用户，否则按了没反应会以为功能坏了
                if (Main != null && Main.HotkeyFails != null && Main.HotkeyFails.Count > 0)
                {
                    try
                    {
                        _tray.ShowBalloonTip(5000, "有热键被占用",
                            string.Join("、", Main.HotkeyFails) + " 已被其他软件占用，请改用界面按钮。",
                            ToolTipIcon.Warning);
                    }
                    catch { }
                }
            }
            catch { /* 托盘不可用不影响主功能 */ }
        }

        private static ToolStripMenuItem Item(string text, EventHandler onClick, string icon = null)
        {
            var it = new ToolStripMenuItem(text);
            if (!string.IsNullOrEmpty(icon))
            {
                try { it.Image = MenuIcon(icon); } catch { }
            }
            it.Click += onClick;
            return it;
        }

        /// <summary>
        /// 托盘菜单图标（16×16 线性，和界面里的 SVG 图标同一套语言：
        /// 细描边、圆头、统一灰度）。用 GDI+ 现画，不依赖外部资源。
        /// </summary>
        private static Bitmap MenuIcon(string kind)
        {
            var bmp = new Bitmap(16, 16, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var ink = Color.FromArgb(92, 98, 120);
                using (var p = new Pen(ink, 1.4f))
                {
                    p.StartCap = LineCap.Round;
                    p.EndCap = LineCap.Round;
                    p.LineJoin = LineJoin.Round;

                    switch (kind)
                    {
                        case "expand":          // 四角展开
                            g.DrawLines(p, new[] { new PointF(3f, 6.5f), new PointF(3f, 3f), new PointF(6.5f, 3f) });
                            g.DrawLines(p, new[] { new PointF(9.5f, 3f), new PointF(13f, 3f), new PointF(13f, 6.5f) });
                            g.DrawLines(p, new[] { new PointF(3f, 9.5f), new PointF(3f, 13f), new PointF(6.5f, 13f) });
                            g.DrawLines(p, new[] { new PointF(9.5f, 13f), new PointF(13f, 13f), new PointF(13f, 9.5f) });
                            break;

                        case "pick":            // 抽选：四角星
                            g.DrawLines(p, new[]
                            {
                                new PointF(8f, 2.5f), new PointF(9.6f, 6.4f), new PointF(13.5f, 8f),
                                new PointF(9.6f, 9.6f), new PointF(8f, 13.5f), new PointF(6.4f, 9.6f),
                                new PointF(2.5f, 8f), new PointF(6.4f, 6.4f), new PointF(8f, 2.5f)
                            });
                            break;

                        case "multi":           // 抽选多人：两个人
                            g.DrawEllipse(p, 2.5f, 3.5f, 4.6f, 4.6f);
                            g.DrawArc(p, 1.2f, 9.2f, 7.2f, 5.4f, 200f, 140f);
                            g.DrawEllipse(p, 8.6f, 4.4f, 4.2f, 4.2f);
                            g.DrawArc(p, 8.2f, 10f, 6.6f, 5f, 200f, 140f);
                            break;

                        case "list":            // 名单
                            for (int i = 0; i < 3; i++)
                            {
                                float y = 4.5f + i * 3.5f;
                                g.DrawLine(p, 6f, y, 13f, y);
                                g.DrawLine(p, 3f, y, 4f, y);
                            }
                            break;

                        case "settings":        // 设置：齿轮
                            g.DrawEllipse(p, 5.6f, 5.6f, 4.8f, 4.8f);
                            for (int i = 0; i < 8; i++)
                            {
                                double a = Math.PI * i / 4.0;
                                float x1 = 8f + (float)Math.Cos(a) * 4.2f;
                                float y1 = 8f + (float)Math.Sin(a) * 4.2f;
                                float x2 = 8f + (float)Math.Cos(a) * 6.2f;
                                float y2 = 8f + (float)Math.Sin(a) * 6.2f;
                                g.DrawLine(p, x1, y1, x2, y2);
                            }
                            break;

                        case "ball":            // 只留小球
                            using (var b = new SolidBrush(Color.FromArgb(96, 104, 220)))
                                g.FillEllipse(b, 4.2f, 4.2f, 7.6f, 7.6f);
                            using (var b = new SolidBrush(Color.FromArgb(190, 255, 255, 255)))
                                g.FillEllipse(b, 6.2f, 5.2f, 2.2f, 2.2f);
                            break;

                        case "reset":           // 重置：回转箭头
                            g.DrawArc(p, 3f, 3f, 10f, 10f, 40f, 280f);
                            g.DrawLines(p, new[] { new PointF(2.6f, 6.2f), new PointF(3.1f, 3.4f), new PointF(6.2f, 3.4f) });
                            break;

                        case "quit":            // 退出：电源
                            g.DrawArc(p, 3f, 4.2f, 10f, 10f, -55f, 290f);
                            g.DrawLine(p, 8f, 2.6f, 8f, 7.6f);
                            break;
                    }
                }
            }
            return bmp;
        }

        // ---------------- 退出 ----------------

        public void Quit(string src = "界面")
        {
            Quitting = true;
            CancelHide();
            // 批注里直接退出：先把批注收干净（存笔迹、放掉球、还原窗口），
            // 否则批注窗和附属球会以"残留置顶窗"的形式留在屏幕上。
            if (InAnnotate)
            {
                try { EndAnnotate(); } catch { }
            }
            UnhookDisplayChanges();
            // 有已下载的更新就在这一步静默装掉（延迟 3 秒启动安装包，等我们退干净）
            try { TryInstallPending(src); } catch { }

            Logger.Record("程序", "退出程序", "", "关闭课堂工具箱 · " + Logger.Context(), "正常退出", src);
            try { Logger.Shutdown(600); } catch { }   // 日志在后台写：退出前把队列清完
            try
            {
                if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
            }
            catch { }
            Application.Exit();
        }

        // ---------------- 类型转换 ----------------

        // JavaScriptSerializer 把无类型 JSON 数组反序列化成什么类型并不固定
        // （object[] / ArrayList 都可能），所以统一按 IEnumerable 处理。
        private static System.Collections.IEnumerable AsList(object v)
        {
            if (v == null) return null;
            if (v is string) return null;
            return v as System.Collections.IEnumerable;
        }

        private static string[] ToStrings(object v)
        {
            var list = new List<string>();
            var arr = AsList(v);
            if (arr == null) return null;
            foreach (var o in arr)
            {
                var s = Convert.ToString(o);
                if (!string.IsNullOrEmpty(s)) list.Add(s);
            }
            return list.ToArray();
        }

        private static Group[] ToGroups(object v)
        {
            var list = new List<Group>();
            var arr = AsList(v);
            if (arr == null) return new Group[0];
            foreach (var o in arr)
            {
                var d = o as Dictionary<string, object>;
                if (d == null) continue;
                object nv;
                string name = d.TryGetValue("name", out nv) ? Convert.ToString(nv) : "";
                if (string.IsNullOrEmpty(name)) continue;
                object mv;
                var mem = d.TryGetValue("members", out mv) ? ToStrings(mv) : null;
                list.Add(new Group { name = name, members = mem ?? new string[0] });
            }
            return list.ToArray();
        }

        private static bool ToBool(object v, bool def)
        {
            if (v == null) return def;
            if (v is bool) return (bool)v;
            bool b;
            return bool.TryParse(Convert.ToString(v), out b) ? b : def;
        }

        private static int ToInt(object v, int def)
        {
            if (v == null) return def;
            int i;
            return int.TryParse(Convert.ToString(v), out i) ? i : def;
        }

        private static double ToDouble(object v, double def)
        {
            if (v == null) return def;
            double d;
            return double.TryParse(Convert.ToString(v),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out d) ? d : def;
        }
    }
}
