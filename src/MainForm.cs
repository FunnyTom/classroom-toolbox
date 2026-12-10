using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace ClassPicker
{
    /// <summary>
    /// 主窗口：无边框 + 圆角外形，里面整块是 WebView2，界面全部由同目录 web/ 里的 HTML 渲染。
    /// </summary>
    internal class MainForm : Form
    {
        private const int HOTKEY_TOGGLE = 0x1001;
        private const int HOTKEY_PICK1 = 0x1002;
        private const int HOTKEY_MULTI = 0x1003;
        private const int HOTKEY_ANNO = 0x1004;

        private readonly WebView2 _web = new WebView2();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        private readonly Queue<Dictionary<string, object>> _pending = new Queue<Dictionary<string, object>>();
        private bool _ready;

        // 拖动 / 缩放：0 空闲，1 移动，2 拉边改大小
        private Timer _dragTimer;
        private int _dragMode;
        private int _resizeEdge;
        private bool _dragMoved;
        private bool _dragByPointer;      // 页面 pointerdown 启动（触摸也能拖）
        private int _dragLastMoveTick;    // 最近一次"指针还在动"的时间（页面消息或光标移动）
        private bool _dragPointerIsMouse; // 页面上按下的是不是真鼠标
        private bool _dragUsingPage;     // 当前位置是否取页面送来的坐标
        private Point _dragPagePt;        // 页面最近送来的点（物理像素）
        private bool _dragPagePending;
        private Point _dragCursorLast;    // 上次轮询到的系统光标
        private bool _dragCursorSeen;
        private Point _dragCursorStart;
        private Rectangle _dragWinStart;

        /// <summary>最近一次已对齐过的页面 devicePixelRatio，避免重复设置与日志刷屏。</summary>
        private double _dprApplied = 1.0;

        // 最小尺寸由 Metrics 按设计像素换算，小窗是「只框住结果区」的，可以很矮
        private int MinWidthPx { get { return Metrics.MinWidth(BigMode); } }
        private int MinHeightPx { get { return Metrics.MinHeight(BigMode); } }

        // 缩放边：1 左、2 右、4 上、8 下
        private const int RE_L = 1, RE_R = 2, RE_T = 4, RE_B = 8;

        public bool BigMode { get { return App.Instance != null && App.Instance.State.big; } }

        /// <summary>全屏（考试倒计时）时窗口铺满屏幕，圆角要去掉。</summary>
        public bool Fullscreen { get; set; }

        public MainForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = true;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Color.FromArgb(0xFB, 0xFB, 0xFE);
            DoubleBuffered = true;
            KeyPreview = true;
            Text = "课堂工具箱";
            AppIcon.Apply(this);          // 任务栏 / Alt+Tab 用 exe 图标，不再显示 .NET 默认图标
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            MinimumSize = Size.Empty;

            _web.Dock = DockStyle.Fill;
            _web.DefaultBackgroundColor = Color.FromArgb(0xFB, 0xFB, 0xFE);
            Controls.Add(_web);

            Size = SizeForMode(true);
            _dragTimer = new Timer { Interval = 16 };
            _dragTimer.Tick += DragTick;
        }

        public WebView2 Web { get { return _web; } }

        /// <summary>文档已加载完、脚本注入成功（不代表页面已经画出内容）。</summary>
        public bool WebReady { get { return _ready; } }

        /// <summary>页面真的活过来了：至少回过一条消息（ready / 首帧 / 日志）。
        /// 渲染进程被结束时这个值不会更新，自检据此判断"界面到底能不能用"。</summary>
        public bool PageAlive { get; private set; }

        // ---------------- 尺寸 / 圆角 ----------------
        // 所有尺寸都由 Metrics.Scale 乘出来（见 Metrics.cs）：
        // 同一套界面在小屏上整体缩小、4K 大屏上整体放大，换屏幕只改一个因子。

        /// <summary>设计像素 → 屏幕物理像素。</summary>
        private int Px(double design) { return Metrics.Px(design); }

        public Size SizeForMode(bool big)
        {
            return Metrics.SizeFor(big);
        }

        /// <summary>
        /// 该模式真正要用的尺寸：手动拉过就用上次的（存的是设计像素，按当前比例还原），
        /// 否则用默认尺寸。
        /// </summary>
        public new Size PreferredSize(bool big)
        {
            Pos bs = App.Instance != null ? App.Instance.State.BoundsFor(big) : null;
            if (bs != null && bs.w > 0 && bs.h > 0)
                return new Size(Math.Max(MinWidthPx, Px(bs.w)), Math.Max(MinHeightPx, Px(bs.h)));
            return SizeForMode(big);
        }

        public void ApplyMode(bool big, bool keepCenter)
        {
            if (Fullscreen)
            {
                // 全屏时不动尺寸，退出全屏后再恢复
                return;
            }

            Size target = PreferredSize(big);

            // 屏幕不够大时按工作区收一收，否则底部会被任务栏或屏幕边缘切掉
            var wa = Screen.FromPoint(new Point(Left + Width / 2, Top + Height / 2)).WorkingArea;
            target.Width = Math.Min(target.Width, wa.Width);
            target.Height = Math.Min(target.Height, wa.Height);

            if (keepCenter)
            {
                var c = new Point(Left + Width / 2, Top + Height / 2);
                Size = target;
                Location = new Point(c.X - Width / 2, c.Y - Height / 2);
            }
            else Size = target;

            var clamped = App.ClampToWorkArea(Location, Size);
            Location = clamped;
            UpdateRegion();
        }

        /// <summary>
        /// 小窗模式：界面量好内容高度发过来，窗口高度跟着走（宽度仍由用户拖）。
        /// 只保留结果区，窗口上下不留空白。
        /// </summary>
        public void FitStdHeight(int px)
        {
            if (Fullscreen || !IsHandleCreated) return;
            if (App.Instance == null || App.Instance.State.big) return;
            if (px <= 0) return;

            var wa = Screen.FromPoint(new Point(Left + Width / 2, Top + Height / 2)).WorkingArea;
            int want = Math.Max(Metrics.MinHeight(false), Math.Min(Px(px), wa.Height));
            if (Math.Abs(Height - want) <= 1) return;

            SetBounds(Left, Top, Width, want);
            UpdateRegion();

            // 变矮一般不会出屏，保险起见还是夹一下
            var p = App.ClampToWorkArea(Location, Size);
            if (p != Location) Location = p;
        }

        public void UpdateRegion()
        {
            if (!IsHandleCreated) return;
            int r = Fullscreen ? 0 : Px(Metrics.Radius);
            // SetWindowRgn 会作废整窗重绘；而展开/收起时尺寸往往没变，
            // 重复设同一个圆角等于白让 WebView2 多出一帧。尺寸+圆角都没变就直接跳过。
            int key = Width * 397 ^ Height * 31 ^ r;
            if (key == _regionKey) return;
            _regionKey = key;
            Native.RoundCorners(Handle, Width, Height, r);
        }

        private int _regionKey = int.MinValue;

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            UpdateRegion();
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            // 系统缩放或所在显示器变了：窗口尺寸与网页缩放都交给同一套逻辑重算
            var app = App.Instance;
            if (app != null) app.RecheckAutoScale();
            else ApplyZoom();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            UpdateRegion();
            RegisterHotKeys();
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            UnregisterHotKeys();
            base.OnHandleDestroyed(e);
        }

        // ---------------- 热键 ----------------

        /// <summary>注册失败的热键名（给界面提示用）。</summary>
        public List<string> HotkeyFails = new List<string>();

        /// <summary>
        /// 5.10.10：按用户要求，全局快捷键全部取消。
        /// 教室场景以触摸为主，热键反而会和输入法、截图工具抢键，
        /// 抢输了还会静默失效。展开/抽选/批注都能从悬浮球和界面按钮完成。
        ///
        /// 方法留空而不是删代码：Hotkey.cs、WndProc 的 WM_HOTKEY 分支都还在，
        /// 以后真要恢复，只要把下面几行 Reg(...) 放回来。
        /// </summary>
        private void RegisterHotKeys()
        {
        }

        /// <summary>改了快捷键之后重新注册一遍（先全部注销，避免旧组合还占着）。</summary>
        public List<string> ReloadHotkeys()
        {
            UnregisterHotKeys();
            HotkeyFails.Clear();
            RegisterHotKeys();
            return new List<string>(HotkeyFails);
        }

        private void Reg(int id, string stored, string fallback, string label)
        {
            // 访问 Handle 会强制创建窗口句柄；不先做这一步，球状态下（窗口从未显示）注册会失败
            var h = Handle;

            string combo = Hotkey.Normalize(stored);
            if (combo == null) combo = fallback;

            uint mods, vk;
            if (!Hotkey.Parse(combo, out mods, out vk))
            {
                HotkeyFails.Add(label + "（格式无效：" + combo + "）");
                return;
            }

            // 以前这里不看返回值，被占用时静默失败：按了没反应，用户以为功能坏了
            bool ok;
            try { ok = Native.RegisterHotKey(h, id, mods, vk); }
            catch { ok = false; }
            if (!ok)
            {
                HotkeyFails.Add(label + " " + combo);
                Logger.Record("程序", "热键注册失败", combo + "（" + label + "）",
                    "已被其他软件占用，可在设置里换一组", "失败", "系统");
            }
        }

        private void UnregisterHotKeys()
        {
            try
            {
                Native.UnregisterHotKey(Handle, HOTKEY_TOGGLE);
                Native.UnregisterHotKey(Handle, HOTKEY_PICK1);
                Native.UnregisterHotKey(Handle, HOTKEY_MULTI);
                Native.UnregisterHotKey(Handle, HOTKEY_ANNO);
            }
            catch { }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_HOTKEY)
            {
                int id = m.WParam.ToInt32();
                var app = App.Instance;
                if (app != null)
                {
                    if (id == HOTKEY_TOGGLE) app.Toggle("快捷键");
                    else if (id == HOTKEY_PICK1) app.ShowAndPick(1, "快捷键");
                    else if (id == HOTKEY_MULTI) app.ShowMultiPanel("快捷键");
                    else if (id == HOTKEY_ANNO) app.StartAnnotate("快捷键");
                }
                return;
            }
            base.WndProc(ref m);
        }

        // ---------------- 网页缩放（抵消系统缩放） ----------------

        /// <summary>
        /// 让网页里的 1 CSS 像素恒等于屏幕上的 1 物理像素。
        /// 系统缩放、WebView2 自身缩放谁在起作用都不重要：
        /// 网页把真实的 devicePixelRatio 报上来，这里按增量抵消，一步收敛。
        /// </summary>
        public void ApplyZoom()
        {
            // 真正的对齐在 AlignDpr() 里完成；这里只请网页重新上报一次当前缩放比
            try
            {
                if (_web.CoreWebView2 == null) return;
                _dprApplied = 0;   // 目标比例可能变了，允许重新对齐一次
                _ = _web.CoreWebView2.ExecuteScriptAsync("window.__syncDpr&&window.__syncDpr()");
            }
            catch { /* 缩放失败就按默认来，不至于影响使用 */ }
        }

        /// <summary>
        /// 让页面 dpr 收敛到目标界面比例：newZoom = 当前缩放 × 目标 / 当前 dpr。
        /// 目标 = 1 时就是「1 CSS 像素 = 1 物理像素」；目标 = 1.25 时整页等比放大 25%。
        /// 增量式一步收敛，页面再上报时已等值，不会来回震荡。
        /// </summary>
        private void AlignDpr(double d)
        {
            if (d < 0.2 || d > 8) return;
            if (Math.Abs(d - _dprApplied) < 0.005) return;
            _dprApplied = d;

            double target = Metrics.Scale;
            if (Math.Abs(d - target) < 0.01) return;   // 已经对齐，不用动

            double cur = _web.ZoomFactor;
            double z = cur * target / d;
            if (z < 0.25) z = 0.25;
            else if (z > 5.0) z = 5.0;
            if (Math.Abs(z - cur) < 0.002) return;

            try
            {
                _web.ZoomFactor = z;
                Logger.Record("程序", "像素对齐", "devicePixelRatio=" + d.ToString("0.###"),
                    "界面缩放 " + cur.ToString("0.###") + " → " + z.ToString("0.###")
                    + "，目标比例 " + target.ToString("0.##"), "已对齐", "系统");
            }
            catch { }
        }

        // ---------------- WebView2 初始化 ----------------

        public async void InitWebAsync()
        {
            try
            {
                string userData = Path.Combine(AppState.Dir, "WebView2");
                Directory.CreateDirectory(userData);
                Logger.Record("内核", "开始初始化", userData, "", "", "系统");

                // 现场排查用：某些机器上内核参数需要临时调整（例如禁用 GPU 加速）。
                string extra = "";
                try { extra = (Environment.GetEnvironmentVariable("CP_WEBVIEW_ARGS") ?? "").Trim(); } catch { }

                /* 5.8.3（实测结论，勿轻易改回）：给 WebView2 追加
                   --disable-features=CalculateNativeWinOcclusion 这类参数，在部分
                   内核版本上会直接把渲染进程带崩（本机实测 ProcessFailed），
                   隐藏窗口"停止出帧"不是靠内核开关能解决的。所以这里保持内核默认，
                   只在用户显式设置 CP_WEBVIEW_ARGS 时才追加。 */
                string args = extra;
                var envOpts = new CoreWebView2EnvironmentOptions(
                    string.IsNullOrEmpty(args) ? null : args);
                if (!string.IsNullOrEmpty(extra))
                    Logger.Record("内核", "自定义内核参数", extra, "来自环境变量 CP_WEBVIEW_ARGS", "已应用", "系统");

                var env = await CoreWebView2Environment.CreateAsync(null, userData, envOpts);
                try
                {
                    SysInfo.WebViewVersion = env.BrowserVersionString;
                    Logger.Record("内核", "环境就绪", "WebView2 " + env.BrowserVersionString, userData, "成功", "系统");
                }
                catch { }
                await _web.EnsureCoreWebView2Async(env);
                try { SysInfo.BrowserVersion = _web.CoreWebView2.Environment.BrowserVersionString; } catch { }
                Logger.Record("内核", "内核就绪", "", "", "", "系统");

                var st = _web.CoreWebView2.Settings;
                st.AreDefaultContextMenusEnabled = false;
                st.IsStatusBarEnabled = false;
                st.AreDevToolsEnabled = false;
                st.IsZoomControlEnabled = false;
                st.IsPinchZoomEnabled = false;
                st.AreBrowserAcceleratorKeysEnabled = false;
                st.IsSwipeNavigationEnabled = false;
                st.IsGeneralAutofillEnabled = false;

                _web.CoreWebView2.NewWindowRequested += (s, e) => { e.Handled = true; };
                _web.CoreWebView2.WebMessageReceived += OnWebMessage;
                _web.CoreWebView2.NavigationCompleted += OnNavDone;

                // 渲染进程崩溃 / 被安全软件结束：这类问题在用户那边表现为「界面突然全白」，
                // 不记下来就只能靠猜。能拿到多少写多少。
                try
                {
                    _web.CoreWebView2.ProcessFailed += (s, e) =>
                    {
                        try
                        {
                            Logger.RecordError("内核", "渲染进程异常", e.ProcessFailedKind.ToString(),
                                "WebView2 进程失败 · " + Logger.Context(), "界面可能白屏", "系统");
                        }
                        catch { }
                    };
                }
                catch { }

                string webDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "web");
                string shimPath = Path.Combine(webDir, "shim.js");
                string shim = File.Exists(shimPath)
                    ? File.ReadAllText(shimPath, Encoding.UTF8)
                    : "window.picker={loadState:function(){return new Promise(function(){});},saveState:function(){},setMode:function(){},setPin:function(){},setAutoStart:function(){},setFullscreen:function(){},collapse:function(){},quit:function(){},timerDone:function(){},dragStart:function(){},dragEnd:function(){},reset:function(){},saveTemplate:function(){},log:function(){},jsError:function(){},exportDiag:function(){return new Promise(function(){});},chooseAnnotateRoot:function(){return new Promise(function(){});},openAnnotateRoot:function(){return new Promise(function(){});},calibratePalm:function(){},closeAnnotatePanel:function(){},onPick:function(){},onMulti:function(){},onList:function(){},onReset:function(){},onSettings:function(){}};window.__host=function(){};";
                /* 5.8.3：这里必须 await。
                   以前写的是 `_ = AddScriptToExecuteOnDocumentCreatedAsync(shim)`，
                   紧接着就 Navigate——注入是异步的，本地页面几毫秒就建好文档，
                   脚本却可能还没挂上。那一刻页面里 window.picker 不存在，
                   页面脚本里 api = null，loadState 不会调用、renderAll 不会执行，
                   结果就是一个"框架在、内容空白、点哪都没反应"的窗口。
                   这类竞态未必每次都撞上（机器快就躲过去了），但一旦发生就是白屏，
                   而且首帧永远等不到页面回话、只能靠 260ms 兜底，看起来像"加载慢"。
                   等注入完成再导航，代价只有一次几毫秒的等待。 */
                try
                {
                    await _web.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(shim);
                }
                catch (Exception ex)
                {
                    Logger.RecordEx("内核", "界面桥接注入失败", "", ex.Message, "界面可能无响应", "系统", ex);
                }
                _web.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    "picker.local", webDir, CoreWebView2HostResourceAccessKind.Allow);

                var app = App.Instance;
                if (app != null && app.ForceZoom > 0.1 && app.ForceZoom < 6.0)
                    _web.ZoomFactor = app.ForceZoom;   // 自测：先放大，交给页面上报后自动抵消
                ApplyZoom();
                _web.CoreWebView2.Navigate("https://picker.local/index.html");
            }
            catch (Exception ex)
            {
                Logger.Record("内核", "初始化失败", "", ex.GetType().Name + ": " + ex.Message, "失败", "系统");
                // 自测 / 带参数启动时不弹框：弹了就没人点，进程会一直卡在这里
                if (!Program.Headless && !IsDisposed)
                {
                    MessageBox.Show(
                        "无法启动内置浏览器内核（WebView2）。\r\n\r\n" +
                        "请确认这台电脑已安装 Microsoft Edge，或从微软官网安装「WebView2 Runtime」后重试。\r\n\r\n" +
                        "详细信息：" + ex.Message,
                        "课堂工具箱", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        // ---------------- 与网页通信 ----------------

        private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            Dictionary<string, object> msg;
            try { msg = _json.Deserialize<Dictionary<string, object>>(e.WebMessageAsJson); }
            catch { return; }
            if (msg == null) return;

            var app = App.Instance;
            if (app == null) return;

            PageAlive = true;
            string cmd = Str(msg, "cmd");
            switch (cmd)
            {
                case "annotate":
                    app.StartAnnotate("按钮");
                    break;

                case "closeAnnotatePanel":
                    // 批注面板里按 Esc / 点「收起」：退回批注，不收成小球
                    app.HideAnnotatePanel("界面");
                    break;

                case "uiReady":
                    {
                        // 界面脚本完整跑完的回执：带分类标签数、卡片数、版本
                        app.UiReady = true;
                        try
                        {
                            var info = msg.ContainsKey("info") ? msg["info"] as Dictionary<string, object> : null;
                            app.UiTabs = info != null ? Int(info, "tabs") : 0;
                            app.UiCards = info != null ? Int(info, "cards") : 0;
                            Logger.Record("界面", "脚本就绪", "设置分类 " + app.UiTabs + " 个",
                                "卡片 " + app.UiCards + " 张 · 页面版本 " + (info != null ? Str(info, "ver") : "")
                                + " · " + Logger.Context(), "已就绪", "界面");
                        }
                        catch { }
                        break;
                    }

                case "probeRate":
                    // 自测：页面在当前可见性下 600ms 内跑了多少帧
                    try
                    {
                        app.OnRateProbe(Str(msg, "tag"), Int(msg, "n"), Str(msg, "vis"), Int(msg, "ms"));
                    }
                    catch { }
                    break;

                case "probeResult":
                    {
                        // 展开探针的回报：从收到探针到页面下一帧的回调延迟。
                        // 这是"点球之后空白多久"最直接的量化指标，优化前后都记一条。
                        int lag = Int(msg, "lag");
                        Logger.Record("窗口", "首帧就绪", "rAF " + lag + "ms",
                            "页面首帧回调 " + lag + "ms（页面侧耗时）· " + Logger.Context(),
                            "已就绪", "界面");
                        app.OnPageFirstFrame();
                        break;
                    }
                case "ready":
                    SendToJs(InitPayload());
                    // 上次退出前下好但没装（比如装的时候被拦了）：告诉界面它还在
                    try { app.NotifyPendingUpdate(); } catch { }
                    break;

                case "saveState":
                    app.PatchState(msg.ContainsKey("patch") ? msg["patch"] as Dictionary<string, object> : null);
                    break;

                case "setMode":
                    app.SetBig(Bool(msg, "big"), true);
                    break;

                case "fitStd":
                    // 小窗：窗口高度贴合界面里的结果区
                    FitStdHeight(Int(msg, "h"));
                    break;

                case "setUIScale":
                    // 0 = 自动按屏幕算，其它 = 用户手动选的档位
                    app.ApplyUiScale(Dbl(msg, "v"));
                    break;

                case "dpr":
                    // 网页上报真实缩放比，按增量把 1 CSS 像素对齐到 1 物理像素
                    AlignDpr(Dbl(msg, "v"));
                    break;

                case "setPin":
                    app.SetPin(Bool(msg, "on"));
                    break;

                case "setFullscreen":
                    app.SetFullScreen(Bool(msg, "on"));
                    break;

                case "setAutoStart":
                    {
                        bool ok = app.SetAutoStart(Bool(msg, "on"));
                        SendToJs(new Dictionary<string, object> {
                            { "type", "autoStartResult" }, { "ok", ok }
                        });
                        break;
                    }

                case "calibratePalm":
                    app.CalibratePalm();
                    break;

                case "chooseAnnotateRoot":
                    ChooseAnnotateRoot();
                    break;

                case "openAnnotateRoot":
                    OpenAnnotateRoot();
                    break;

                case "collapse":
                    app.CollapseToBall();
                    break;

                case "quit":
                    app.Quit();
                    break;

                case "timerDone":
                    app.OnTimerDone();
                    break;

                case "anonTimer":
                    // 进入批注时页面报一次计时状态，批注窗角标据此本地倒计时
                    app.SetAnnotateTimer(Bool(msg, "running"), Int(msg, "remain"));
                    break;

                case "dragStart":
                    StartWindowDrag();
                    _dragPointerIsMouse = "mouse" == Str(msg, "pt");
                    break;

                case "resizeStart":
                    StartWindowResize(Int(msg, "edge"));
                    _dragPointerIsMouse = "mouse" == Str(msg, "pt");
                    break;

                case "dragMove":
                    DragToPoint(Int(msg, "x"), Int(msg, "y"), "mouse" == Str(msg, "pt"));
                    break;

                case "dragEnd":
                    EndWindowDrag();
                    break;

                case "reset":
                    app.SendToWeb("reset", null);
                    break;

                case "saveTemplate":
                    SaveTemplateTo();
                    break;

                case "log":
                    // 界面把所有操作整理成一条 JSON 行发过来，这里只负责追加写盘
                    Logger.AppendLine(Str(msg, "line"));
                    break;

                case "jsError":
                    // 页面脚本异常：源文件、行列号、消息、堆栈——有堆栈就能直接定位到函数
                    Logger.RecordError("界面", "脚本异常",
                        Str(msg, "src") + ":" + Str(msg, "line") + ":" + Str(msg, "col"),
                        Str(msg, "msg"), "已捕获", "界面", Str(msg, "stack"));
                    break;

                case "exportDiag":
                    ExportDiag();
                    break;

                case "checkUpdate":
                    app.CheckUpdate(Bool(msg, "manual"));
                    break;

                case "downloadUpdate":
                    app.DownloadFromUi();
                    break;

                case "openUpdateLog":
                    // 更新失败时给一条"为什么"的入口：直接打开日志目录
                    try
                    {
                        Process.Start("explorer.exe", "\"" + Logger.Dir + "\"");
                    }
                    catch { }
                    break;
            }
        }

        /// <summary>
        /// 导出诊断日志：环境 + 状态 + 配置 + 5 天事件 + 异常聚合 + 自动诊断，
        /// 一次性拼成纯文本 .log。导出前统一脱敏（见 Privacy.cs），用户可以直接上传。
        /// 顺序刻意这样排：先给结论（环境/状态/配置），再给证据（时间线），最后给原始记录。
        /// </summary>
        /// <summary>
        /// 5.10.8：诊断包。以前只导出一个 .log，老师还得自己去数据目录翻 error.log；
        /// 现在把「日志 + 未捕获异常 + 使用说明」打成一个 zip，一次发出去就行。
        /// 刻意不放 state.json 和屏幕截图——前者含学生姓名，后者含课堂内容。
        /// </summary>
        private static void WriteDiagPackage(string zipPath, string logText, string logName)
        {
            var utf8 = new UTF8Encoding(false);
            using (var fs = File.Create(zipPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                AddZipText(zip, logName, logText, utf8);

                try
                {
                    string err = Path.Combine(AppState.Dir, "error.log");
                    if (File.Exists(err))
                    {
                        string t = File.ReadAllText(err, Encoding.UTF8);
                        // 原始堆栈里可能有带用户名的路径，和日志走同一套脱敏
                        if (t.Length > 0) AddZipText(zip, "error.log", Privacy.Apply(t), utf8);
                    }
                }
                catch { }

                AddZipText(zip, "怎么用.txt",
                    "这个包里是排查问题需要的东西：\r\n" +
                    "  1) 课堂工具箱-诊断日志-*.log —— 已脱敏的完整报告：\r\n" +
                    "     运行环境 / 当前状态 / 配置快照 / 功能自检 / 事件时间线 / 异常聚合 / 自动诊断建议\r\n" +
                    "  2) error.log —— 未捕获异常的原始堆栈（如有），同样已脱敏\r\n" +
                    "\r\n" +
                    "直接把整个 zip 发给开发者即可。\r\n" +
                    "包里没有屏幕截图、没有学生姓名、没有批注内容。\r\n", utf8);
            }
        }

        private static void AddZipText(ZipArchive zip, string name, string text, Encoding enc)
        {
            var e = zip.CreateEntry(name, CompressionLevel.Optimal);
            using (var s = e.Open())
            {
                var bytes = enc.GetBytes(text ?? "");
                s.Write(bytes, 0, bytes.Length);
            }
        }

        private void ExportDiag()
        {
            var res = new Dictionary<string, object>
            {
                { "type", "exportResult" }, { "ok", false }, { "msg", "" }, { "path", "" }
            };

            try
            {
                var app = App.Instance;
                Privacy.Configure(app == null ? null : app.State);

                // 自检现在是后台跑的：导出前同步补一次，保证报告里的"功能自检"不是空的或过期的
                try { Health.RunSync(app, "导出诊断"); } catch { }

                string from, to;
                var rawLines = Logger.ReadRecent(Logger.KeepDays, out from, out to);
                var rows = ParseDiagRows(rawLines);

                // 未捕获异常单独一份：即便 jsonl 写失败（磁盘满 / 权限），这里也有东西可看
                string errText = "";
                int errFileLines = 0;
                try
                {
                    string errPath = Path.Combine(AppState.Dir, "error.log");
                    if (File.Exists(errPath))
                    {
                        var all = File.ReadAllLines(errPath, Encoding.UTF8);
                        errFileLines = all.Length;
                        int skip = Math.Max(0, all.Length - 200);
                        errText = string.Join(Environment.NewLine, all, skip, all.Length - skip);
                    }
                }
                catch { }

                if (rows.Count == 0 && errText.Length == 0)
                {
                    res["msg"] = "最近 " + Logger.KeepDays + " 天还没有日志记录";
                    SendToJs(res);
                    return;
                }

                int nInfo = 0, nWarn = 0, nError = 0;
                foreach (var r in rows)
                {
                    if (r.Level == "ERROR") nError++;
                    else if (r.Level == "WARN") nWarn++;
                    else nInfo++;
                }

                var groups = AggregateErrors(rows);
                var tips = Diagnose(rows, errText);

                var sb = new StringBuilder(96 * 1024);

                // ---------------- 0. 概览 ----------------
                sb.AppendLine("课堂工具箱 · 诊断日志（已脱敏，可直接上传）");
                sb.AppendLine(new string('=', 72));
                sb.AppendLine("生成时间      : " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendLine("软件版本      : v" + Program.AppVersion);
                sb.AppendLine("构建时间      : " + Program.BuildStamp);
                sb.AppendLine("本次会话      : " + Logger.SessionId);
                sb.AppendLine("日志范围      : " + from + " ~ " + to + "（最近 " + Logger.KeepDays + " 天）");
                sb.AppendLine("事件条数      : " + rows.Count + "（INFO " + nInfo + " / WARN " + nWarn + " / ERROR " + nError + "）");
                sb.AppendLine("异常堆栈      : " + nError + " 条，按堆栈去重后 " + groups.Count + " 类");
                sb.AppendLine("error.log     : " + (errFileLines > 0 ? "共 " + errFileLines + " 行（附最近 200 行）" : "无"));
                sb.AppendLine("");

                // ---------------- 1. 环境 ----------------
                Rule(sb, "一、运行环境（换电脑对比时先看这一段）");
                sb.Append(SysInfo.Detail());
                sb.AppendLine("系统 DPI    : " + (app != null && app.Main != null && !app.Main.IsDisposed
                    ? app.Main.DeviceDpi + "（" + (int)Math.Round(app.Main.DeviceDpi / 96.0 * 100) + "%）" : "未知"));
                sb.AppendLine("界面比例    : " + Metrics.Scale.ToString("0.##") +
                              (app != null && app.UiScaleAuto ? "（自动）" : "（手动）") +
                              " · 窗口 " + (app != null && app.Main != null && !app.Main.IsDisposed
                                  ? app.Main.Width + "x" + app.Main.Height : "未知"));
                sb.AppendLine("");

                // ---------------- 2. 当前状态 ----------------
                Rule(sb, "二、当前状态（导出这一刻）");
                sb.AppendLine("窗口/小球   : " + Logger.Context());
                try
                {
                    if (app != null && app.State != null)
                    {
                        var s = app.State;
                        sb.AppendLine("名单/分组   : " + (s.names == null ? 0 : s.names.Length) + " 人 · " +
                                      (s.groups == null ? 0 : s.groups.Length) + " 个分组 · 当前范围「" +
                                      (string.IsNullOrEmpty(s.activeGroup) ? "全部" : s.activeGroup) + "」· 已点 " +
                                      (s.picked == null ? 0 : s.picked.Length) + " 人");
                    }
                }
                catch { }
                sb.AppendLine("");

                // ---------------- 3. 配置快照 ----------------
                Rule(sb, "三、配置快照");
                sb.AppendLine(Logger.ConfigSnapshot());
                try
                {
                    if (app != null && app.State != null)
                    {
                        var bp = app.State.ballPos;
                        var bs = app.State.BoundsFor(app.State.big);
                        sb.AppendLine("窗口记忆    : " + (bs == null ? "无" : bs.x + "," + bs.y + " " + bs.w + "x" + bs.h) +
                                      " · 球位置 " + (bp == null ? "无" : bp.x + "," + bp.y));
                    }
                }
                catch { }
                sb.AppendLine("");

                // ---------------- 3.5 功能自检 ----------------
                Rule(sb, "四、功能自检（逐项结论，先看这一段）");
                if (Health.Last.Count == 0)
                {
                    sb.AppendLine("（本次运行还没跑过自检；正常启动 3 秒后会自动运行）");
                }
                else
                {
                    int hOk = 0, hWarn = 0, hFail = 0;
                    foreach (var h in Health.Last)
                    {
                        if (h.State == "OK") hOk++;
                        else if (h.State == "WARN") hWarn++;
                        else hFail++;
                    }
                    sb.AppendLine("共 " + Health.Last.Count + " 项：正常 " + hOk + " · 警告 " + hWarn + " · 失败 " + hFail);
                    sb.AppendLine();
                    foreach (var h in Health.Last)
                    {
                        sb.Append('[').Append(h.State.PadRight(4)).Append("] ").Append(h.Name.PadRight(14)).Append(' ');
                        sb.AppendLine(h.Detail + (h.Advice.Length > 0 ? "  → " + h.Advice : ""));
                    }
                }
                sb.AppendLine("");

                // ---------------- 4. 事件时间线 ----------------
                Rule(sb, "五、事件时间线（从早到晚，异常带完整堆栈）");
                foreach (var r in rows)
                {
                    sb.Append('[').Append(ShortTime(r.Time)).Append("] ")
                      .Append(r.Level.PadRight(5)).Append(' ')
                      .Append(r.Cat).Append('/').Append(r.Act);
                    AppendIf(sb, "对象", r.Target);
                    AppendIf(sb, "详情", r.Detail);
                    AppendIf(sb, "结果", r.Result);
                    AppendIf(sb, "来源", r.Src);
                    if (r.Ver.Length > 0) sb.Append(" ｜ v").Append(r.Ver);
                    sb.AppendLine();

                    if (r.Path.Length > 0 && r.Level != "INFO")
                        sb.AppendLine("    ↳ 操作路径: " + r.Path);

                    if (r.Stack.Length > 0)
                    {
                        sb.AppendLine("    ↳ 异常堆栈:");
                        foreach (var ln in r.Stack.Replace("\r", "").Split('\n'))
                            sb.AppendLine("      " + ln);
                    }
                }
                sb.AppendLine("");

                // ---------------- 5. 异常聚合 ----------------
                Rule(sb, "六、异常聚合（同一类只列一次，避免刷屏）");
                if (groups.Count == 0)
                {
                    sb.AppendLine("（无异常堆栈）");
                }
                else
                {
                    int idx = 0;
                    foreach (var g in groups)
                    {
                        idx++;
                        sb.AppendLine(idx + ") " + g.Key);
                        sb.AppendLine("   次数 " + g.Count + " · 首次 " + ShortTime(g.First) + " · 最近 " + ShortTime(g.Last));
                        sb.AppendLine("   代表堆栈:");
                        foreach (var ln in g.Stack.Replace("\r", "").Split('\n'))
                            sb.AppendLine("     " + ln);
                    }
                }
                sb.AppendLine("");

                // ---------------- 6. 自动诊断 ----------------
                Rule(sb, "七、自动诊断建议（按日志特征匹配，供参考）");
                if (tips.Count == 0)
                    sb.AppendLine("未命中已知异常特征。请把本文件与「复现步骤 + 出错时截图」一起提供。");
                else
                {
                    for (int i = 0; i < tips.Count; i++)
                        sb.AppendLine((i + 1) + ". " + tips[i]);
                }
                sb.AppendLine("");

                // ---------------- 7. 附录 ----------------
                Rule(sb, "八、附录 A：原始记录（JSONL，已脱敏）");
                int limit = Math.Min(rows.Count, 2000);
                for (int i = 0; i < limit; i++)
                    sb.AppendLine(Privacy.Apply(rows[i].Raw));
                if (rows.Count > limit)
                    sb.AppendLine("（其余 " + (rows.Count - limit) + " 条已省略；如需完整记录，请说明复现时间点）");
                sb.AppendLine();

                Rule(sb, "附录 B：未捕获异常（error.log 最近 200 行，已脱敏）");
                sb.AppendLine(errText.Length > 0 ? Privacy.Apply(errText) : "（无）");
                sb.AppendLine();

                sb.AppendLine(new string('=', 72));
                sb.AppendLine("说明：");
                sb.AppendLine("1) 本文件已脱敏：学生姓名→姓+＊，用户名/电脑名→<用户>/<电脑>，");
                sb.AppendLine("   用户目录→%USERPROFILE%，IP→x.x.x.x，邮箱→<邮箱>；");
                sb.AppendLine("2) 级别含义：INFO=正常操作与状态，WARN=已兜底/能力受限，ERROR=可复现故障；");
                sb.AppendLine("3) 本地原始日志在 " + Privacy.Apply(Logger.Dir) + "，保留 5 天、不脱敏，请勿直接外发。");

                string text = Privacy.Apply(sb.ToString());
                string stem = "课堂工具箱-诊断包-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                string name = stem + ".log";
                string dir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                    dir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

                // 自测通道：不弹另存为，直接写到指定目录
                if (app != null && !string.IsNullOrEmpty(app.LogTestDir))
                {
                    Directory.CreateDirectory(app.LogTestDir);
                    string p = Path.Combine(app.LogTestDir, stem + ".zip");
                    WriteDiagPackage(p, text, name);
                    res["ok"] = true;
                    res["path"] = p;
                    res["msg"] = "已保存";
                    res["count"] = rows.Count;
                    SendToJs(res);
                    Logger.Record("日志", "导出诊断包", Path.GetFileName(p),
                        rows.Count + " 条（ERROR " + nError + " / WARN " + nWarn + "，异常 " + groups.Count +
                        " 类）→ " + p, "导出成功", "界面");
                    return;
                }

                using (var dlg = new SaveFileDialog())
                {
                    dlg.Title = "导出诊断包";
                    dlg.FileName = stem + ".zip";
                    dlg.Filter = "诊断包 (*.zip)|*.zip";
                    dlg.DefaultExt = "zip";
                    dlg.AddExtension = true;
                    dlg.OverwritePrompt = true;
                    if (!string.IsNullOrEmpty(dir)) dlg.InitialDirectory = dir;

                    bool top = TopMost;
                    TopMost = false;
                    DialogResult dr;
                    try { dr = dlg.ShowDialog(this); }
                    finally { TopMost = top; }

                    if (dr != DialogResult.OK)
                    {
                        res["msg"] = "已取消";
                        SendToJs(res);
                        return;
                    }

                    WriteDiagPackage(dlg.FileName, text, name);
                    res["ok"] = true;
                    res["path"] = dlg.FileName;
                    res["msg"] = "已保存";
                    res["count"] = rows.Count;
                    SendToJs(res);

                    Logger.Record("日志", "导出诊断包", Path.GetFileName(dlg.FileName),
                        rows.Count + " 条（ERROR " + nError + " / WARN " + nWarn + "，异常 " + groups.Count +
                        " 类）→ " + dlg.FileName, "导出成功", "界面");
                }
            }
            catch (Exception ex)
            {
                Logger.RecordEx("日志", "导出诊断日志失败", "", ex.Message, "失败", "界面", ex);
                res["ok"] = false;
                res["msg"] = ex.Message;
                SendToJs(res);
            }
        }

        /// <summary>自测入口：走与界面按钮完全相同的导出流程（不弹另存为，写到 LogTestDir）。</summary>
        internal void ExportDiagNow()
        {
            ExportDiag();
        }

        // ---------------- 诊断日志的解析与聚合 ----------------

        private class DiagRow
        {
            public string Raw = "", Time = "", Level = "INFO", Cat = "", Act = "", Target = "";
            public string Detail = "", Result = "", Src = "", Ver = "", Sess = "", Path = "", Stack = "";
            public long Ts;
            public int Seq;
        }

        private class ErrGroup
        {
            public string Key = "", First = "", Last = "", Stack = "";
            public int Count;
        }

        private List<DiagRow> ParseDiagRows(List<string> raw)
        {
            var list = new List<DiagRow>(raw.Count);
            foreach (var s in raw)
            {
                Dictionary<string, object> d = null;
                try { d = _json.Deserialize<Dictionary<string, object>>(s); } catch { }
                if (d == null) continue;

                var r = new DiagRow
                {
                    Raw = s,
                    Time = Str(d, "time"),
                    Level = Str(d, "lvl"),
                    Cat = Str(d, "cat"),
                    Act = Str(d, "act"),
                    Target = Str(d, "target"),
                    Detail = Str(d, "detail"),
                    Result = Str(d, "result"),
                    Src = Str(d, "src"),
                    Ver = Str(d, "ver"),
                    Sess = Str(d, "sess"),
                    Path = Str(d, "path"),
                    Stack = Str(d, "stack")
                };
                if (r.Level.Length == 0)
                    r.Level = r.Stack.Length > 0 || r.Result.IndexOf("失败", StringComparison.Ordinal) >= 0
                        ? "ERROR" : "INFO";
                try { r.Ts = Convert.ToInt64(d.ContainsKey("ts") ? d["ts"] : 0); } catch { r.Ts = 0; }
                try { r.Seq = Convert.ToInt32(d.ContainsKey("seq") ? d["seq"] : 0); } catch { r.Seq = 0; }
                list.Add(r);
            }

            list.Sort(delegate (DiagRow a, DiagRow b)
            {
                if (a.Ts != b.Ts) return a.Ts.CompareTo(b.Ts);
                return a.Seq.CompareTo(b.Seq);
            });
            return list;
        }

        private static List<ErrGroup> AggregateErrors(List<DiagRow> rows)
        {
            var map = new Dictionary<string, ErrGroup>();
            var order = new List<string>();
            foreach (var r in rows)
            {
                if (r.Stack.Length == 0) continue;
                string firstLine = r.Stack.Replace("\r", "").Split('\n')[0].Trim();
                string key = firstLine;
                int colon = key.IndexOf(": ", StringComparison.Ordinal);
                if (colon > 0 && key.StartsWith("System.", StringComparison.Ordinal))
                    key = key.Substring(0, colon);   // 同一异常类型但消息不同的，归成一类

                ErrGroup g;
                if (!map.TryGetValue(key, out g))
                {
                    g = new ErrGroup { Key = firstLine, First = r.Time, Last = r.Time, Stack = r.Stack };
                    map[key] = g;
                    order.Add(key);
                }
                g.Count++;
                g.Last = r.Time;
            }

            var list = new List<ErrGroup>(order.Count);
            foreach (var k in order) list.Add(map[k]);
            list.Sort(delegate (ErrGroup a, ErrGroup b) { return b.Count.CompareTo(a.Count); });
            return list;
        }

        /// <summary>
        /// 按日志特征给出初步判断。规则都是「真实踩过的坑」，命中就给可执行建议；
        /// 没命中就老实说没命中，不硬凑结论。
        /// </summary>
        private List<string> Diagnose(List<DiagRow> rows, string errText)
        {
            var tips = new List<string>();

            bool Has(Func<DiagRow, bool> f)
            {
                foreach (var r in rows) if (f(r)) return true;
                return false;
            }

            // 1) 球被释放后复用（5.2.0 修的缺陷）
            if (Has(r => r.Stack.IndexOf("ObjectDisposedException", StringComparison.Ordinal) >= 0 &&
                         (r.Stack.IndexOf("BallForm", StringComparison.Ordinal) >= 0 || r.Cat == "悬浮球")))
            {
                tips.Add("【已知缺陷】日志里出现 BallForm 释放后仍被显示（ObjectDisposedException）。" +
                         "该问题在 5.2.0 已修（关批注窗前解除 Owner + 显示前重建兜底）；" +
                         "若当前版本已是 5.3.0，请检查是否有安全软件强杀进程，或安装目录被杀软锁定导致窗口创建失败。");
            }

            // 2) WebView2 缺失 / 初始化失败
            bool wvInitFailed = Has(r => r.Cat == "内核" && (r.Act.IndexOf("初始化失败", StringComparison.Ordinal) >= 0 ||
                                                            r.Act.IndexOf("页面加载失败", StringComparison.Ordinal) >= 0));
            if (wvInitFailed)
            {
                tips.Add("【内核缺失或异常】WebView2 运行时不可用/加载失败。请安装微软官方 " +
                         "「WebView2 Runtime (Evergreen)」后重启软件；若已安装，检查是否被安全软件拦截了 " +
                         "msedgewebview2.exe，或用户数据目录 %APPDATA%\\课堂工具箱\\WebView2 无法写入。");
            }
            else if (string.IsNullOrEmpty(SysInfo.WebViewVersion))
            {
                tips.Add("【内核版本未采集】本次导出没有拿到 WebView2 版本号（通常是尚未初始化界面，" +
                         "或用 --diagdir 无界面导出）。如果界面能正常显示，这一条可以忽略。");
            }

            // 3) 渲染进程异常
            if (Has(r => r.Act.IndexOf("渲染进程异常", StringComparison.Ordinal) >= 0))
            {
                tips.Add("【内核崩溃】WebView2 渲染进程曾失败，表现为界面白屏。常见原因：显卡驱动过旧、" +
                         "远程桌面/虚拟机环境、内存不足。建议更新显卡驱动，并尝试关闭硬件加速类软件后复测。");
            }

            // 4) 抓屏失败
            if (Has(r => r.Act.IndexOf("抓屏", StringComparison.Ordinal) >= 0 &&
                         (r.Result.IndexOf("失败", StringComparison.Ordinal) >= 0 ||
                          r.Detail.IndexOf("失败", StringComparison.Ordinal) >= 0)))
            {
                tips.Add("【抓屏失败】进入批注时无法截取屏幕。检查：安全软件是否拦截屏幕捕获、是否处于" +
                         "受保护的视频/DRM 画面、显卡驱动是否正常；远程桌面会话下抓屏也可能返回黑图。");
            }

            // 5) 球显示失败 / 被重建
            if (Has(r => r.Act.IndexOf("显示失败", StringComparison.Ordinal) >= 0 ||
                         r.Act.IndexOf("重建小球", StringComparison.Ordinal) >= 0))
            {
                tips.Add("【悬浮球重建】日志显示小球实例曾被释放并重建。若球仍能正常出现，属于已兜底的异常；" +
                         "若同时伴有 ERROR 堆栈，请把该条记录单独发出来。");
            }

            // 6) 多版本混装
            var vers = new List<string>();
            foreach (var r in rows)
                if (r.Ver.Length > 0 && vers.IndexOf(r.Ver) < 0) vers.Add(r.Ver);
            if (vers.Count > 1)
            {
                tips.Add("【多版本并存】5 天内出现过 " + string.Join(" / ", vers.ToArray()) +
                         " 多个版本的记录，说明这台电脑上可能装了两份（例如旧版还在运行）。" +
                         "请卸载旧版，只保留 " + Program.AppVersion + " 后再复测。");
            }

            // 7) 多屏 / 混合 DPI
            try
            {
                if (SysInfo.MixedDpi)
                {
                    tips.Add("【多屏混合缩放】当前机器接了两块以上屏幕且缩放比例不同。" +
                             "窗口/悬浮球跨屏移动时坐标会按主屏比例换算，可能出现位置偏移或字被裁切。" +
                             "请把窗口与球固定在主屏使用，或在「设置 → 界面大小」固定一个档位再复测。");
                }
                else if (Screen.AllScreens.Length > 1 && Math.Abs(Metrics.Scale - 1.0) > 0.35)
                {
                    tips.Add("【多屏 + 大比例】多屏环境下界面比例 " + Metrics.Scale.ToString("0.##") +
                             " 偏大，窗口可能超出副屏工作区。建议在设置里手动选 1.0 或 1.15。");
                }
            }
            catch { }

            // 8) 界面比例异常
            if (Metrics.Scale < 0.85 || Metrics.Scale > 1.6)
            {
                tips.Add("【界面比例异常】当前比例 " + Metrics.Scale.ToString("0.##") +
                         "，超出常用范围（0.85–1.6）。窗口与球会等比缩放，极端比例下容易出现文字挤出、" +
                         "按钮点不到。建议在「设置 → 界面大小」改为自动或 1.0。");
            }

            // 9) 热键被占用
            if (Has(r => r.Act.IndexOf("热键", StringComparison.Ordinal) >= 0 &&
                         (r.Result.IndexOf("失败", StringComparison.Ordinal) >= 0 ||
                          r.Detail.IndexOf("占用", StringComparison.Ordinal) >= 0)))
            {
// 5.10.10：全局快捷键已取消，不再有热键冲突这一项。
            }

            // 10) 有 ERROR 但没命中规则
            if (tips.Count == 0)
            {
                if (Has(r => r.Level == "ERROR") || errText.Length > 0)
                    tips.Add("存在 ERROR 记录但未匹配到已知特征。请提供：①本文件；②出错前最后 3 步操作；" +
                             "③另一台正常电脑的同版本诊断日志（用于对比环境段）。");
            }

            // 11) 环境信息缺失（说明读取环境本身失败）
            if (string.IsNullOrEmpty(Program.BuildStamp) || Program.BuildStamp == "未知")
                tips.Add("【构建信息缺失】程序集里没有构建时间，说明安装的是较早的构建或文件被替换过。" +
                         "请用官网/发布页提供的安装包重新安装。");

            return tips;
        }

        private static string ShortTime(string t)
        {
            if (string.IsNullOrEmpty(t)) return "--:--:--";
            return t.Length >= 12 ? t.Substring(11) : t;
        }

        private static void Rule(StringBuilder sb, string title)
        {
            sb.AppendLine(new string('-', 72));
            sb.AppendLine(title);
            sb.AppendLine(new string('-', 72));
        }

        private static void AppendIf(StringBuilder sb, string label, string val)
        {
            if (!string.IsNullOrEmpty(val)) sb.Append(" ｜ ").Append(label).Append(": ").Append(val);
        }

        /// <summary>
        /// 把内置的「名单 + 分组」Excel 模板另存到用户选的位置。
        /// 走原生另存为，不依赖 WebView2 的下载体验。
        /// </summary>
        private void SaveTemplateTo()
        {
            var res = new Dictionary<string, object> {
                { "type", "templateResult" }, { "ok", false }, { "msg", "" }, { "path", "" }
            };
            try
            {
                string src = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "web", "template.xlsx");
                if (!File.Exists(src))
                {
                    res["msg"] = "模板文件缺失，请重新安装";
                    SendToJs(res);
                    return;
                }

                string dir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                    dir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

                using (var dlg = new SaveFileDialog())
                {
                    dlg.Title = "保存 Excel 模板";
                    dlg.FileName = "课堂工具箱-名单与分组模板.xlsx";
                    dlg.Filter = "Excel 工作簿 (*.xlsx)|*.xlsx";
                    dlg.DefaultExt = "xlsx";
                    dlg.AddExtension = true;
                    dlg.OverwritePrompt = true;
                    if (!string.IsNullOrEmpty(dir)) dlg.InitialDirectory = dir;

                    // 主窗口是「始终置顶」时，另存为对话框容易被压在下面，先临时取消置顶
                    bool top = TopMost;
                    TopMost = false;
                    DialogResult dr;
                    try { dr = dlg.ShowDialog(this); }
                    finally { TopMost = top; }

                    if (dr != DialogResult.OK)
                    {
                        res["msg"] = "已取消";
                        SendToJs(res);
                        return;
                    }

                    File.Copy(src, dlg.FileName, true);
                    res["ok"] = true;
                    res["path"] = dlg.FileName;
                    res["msg"] = "已保存";
                    SendToJs(res);
                }
            }
            catch (Exception ex)
            {
                res["ok"] = false;
                res["msg"] = ex.Message;
                SendToJs(res);
            }
        }

        /// <summary>设置页「选择文件夹」：只改设置，不搬动已有文件（对之后的批注生效）。</summary>
        private void ChooseAnnotateRoot()
        {
            var app = App.Instance;
            string cur = AnnotateStore.ResolveRoot(app.State);
            string picked = null;

            try
            {
                using (var dlg = new FolderBrowserDialog())
                {
                    dlg.Description = "选择「课堂批注」文件的储存位置（只影响之后保存的批注）";
                    dlg.ShowNewFolderButton = true;
                    try
                    {
                        if (Directory.Exists(cur)) dlg.SelectedPath = cur;
                        else
                        {
                            var parent = Path.GetDirectoryName(cur);
                            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent)) dlg.SelectedPath = parent;
                        }
                    }
                    catch { }

                    var r = dlg.ShowDialog(this);
                    if (r != DialogResult.OK) { SendAnnotateRootResult(false, cur, "已取消"); return; }
                    picked = (dlg.SelectedPath ?? "").Trim();
                }
            }
            catch (Exception ex)
            {
                SendAnnotateRootResult(false, cur, "打开选择窗口失败：" + ex.Message);
                return;
            }

            if (picked.Length == 0) { SendAnnotateRootResult(false, cur, "没有选择文件夹"); return; }

            try
            {
                app.State.annotateRoot = picked;
                app.State.Save();
                Logger.Record("设置", "选择批注储存位置", picked,
                    "仅对之后的批注文件生效 · " + Logger.Context(), "已保存", "界面");
                SendAnnotateRootResult(true, picked, "");
                app.SendSync();
            }
            catch (Exception ex)
            {
                SendAnnotateRootResult(false, cur, "保存设置失败：" + ex.Message);
            }
        }

        private void SendAnnotateRootResult(bool ok, string path, string msg)
        {
            SendToJs(new Dictionary<string, object>
            {
                { "type", "annotateRootResult" },
                { "ok", ok },
                { "path", path ?? "" },
                { "resolved", AnnotateStore.ResolveRoot(App.Instance.State) },
                { "msg", msg ?? "" }
            });
        }

        /// <summary>在资源管理器里打开批注根目录；目录不存在就先建出来。</summary>
        private void OpenAnnotateRoot()
        {
            string root = AnnotateStore.ResolveRoot(App.Instance.State);
            bool ok = AnnotateStore.Reveal(root, true);
            if (!ok)
            {
                SendToJs(new Dictionary<string, object>
                {
                    { "type", "toast" },
                    { "msg", "打不开文件夹，请手动打开：" + root }
                });
                Logger.Record("设置", "打开批注目录失败", root, "资源管理器未能启动", "失败", "界面");
            }
            SendToJs(new Dictionary<string, object>
            {
                { "type", "annotateRootOpenResult" },
                { "ok", ok },
                { "path", root }
            });
        }

        private Dictionary<string, object> InitPayload()
        {
            var app = App.Instance;
            var s = app.State;
            var st = new Dictionary<string, object>
            {
                { "names", s.names },
                { "picked", s.picked },
                { "groups", s.groups },
                { "activeGroup", s.activeGroup },
                { "noRepeat", s.noRepeat },
                { "multi", s.multi },
                { "demoList", s.demoList },
                { "big", s.big },
                { "alwaysOnTop", s.alwaysOnTop },
                { "snap", s.snap },
                { "autoHide", s.autoHide },
                { "autoStart", app.IsAutoStartOn() },
                { "sound", s.sound },
                { "volume", s.volume },
                { "timerPreset", s.timerPreset },
                { "timerPresetSec", s.timerPresetSec },
                { "uiScale", s.uiScale },
                { "uiScaleActual", Metrics.Scale },
                { "annotateRoot", s.annotateRoot ?? "" },
                { "annotateRootResolved", AnnotateStore.ResolveRoot(s) },
                { "annotateDefaultRoot", AnnotateStore.DefaultRoot },
                { "annotateArchive", AnnotateArchive.DescribeForSettings(s) },
                { "annotateCleanup", AnnotateCleanup.StatusText },
                { "palmCalFinger", s.palmCalFinger },
                { "palmCalPalm", s.palmCalPalm },
                { "showTouch", s.showTouch },
                { "smartShape", s.smartShape },
                { "updateOwner", s.updateOwner ?? "" },
                { "autoCheckUpdateOn", s.autoCheckUpdateOn },
                { "skipVersion", s.skipVersion ?? "" },
                { "updateRepo", Updater.Repo },
                { "hkToggle", Hotkey.Display(s.hkToggle, Hotkey.DefaultToggle) },
                { "hkPick1", Hotkey.Display(s.hkPick1, Hotkey.DefaultPick1) },
                { "hkMulti", Hotkey.Display(s.hkMulti, Hotkey.DefaultMulti) },
                { "hkAnno", Hotkey.Display(s.hkAnno, Hotkey.DefaultAnno) },
                { "autoDownloadUpdate", s.autoDownloadUpdate },
                { "pendingVersion", s.pendingVersion ?? "" }
            };
            string wv = "";
            try { wv = _web.CoreWebView2.Environment.BrowserVersionString; } catch { }

            return new Dictionary<string, object>
            {
                { "type", "init" },
                { "state", st },
                { "version", Program.AppVersion },
                { "webview2", wv },
                { "rosterFrom", AppState.LoadedFrom ?? "" },
                { "rosterPath", AppState.FilePath },
                { "rosterTxt", AppState.RosterTxtPath }
            };
        }

        public void SendToJs(Dictionary<string, object> payload)
        {
            if (payload == null) return;
            if (!_ready || _web.CoreWebView2 == null) { _pending.Enqueue(payload); return; }
            Post(payload);
        }

        private void Post(Dictionary<string, object> payload)
        {
            try
            {
                string js = "window.__host&&window.__host(" + _json.Serialize(payload) + ")";
                _web.CoreWebView2.ExecuteScriptAsync(js);
            }
            catch { }
        }

        private void OnNavDone(object sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (!e.IsSuccess)
            {
                Logger.RecordError("内核", "页面加载失败", "index.html",
                    "WebErrorStatus=" + e.WebErrorStatus + " · " + Logger.Context(), "界面不可用", "系统");
            }
            ApplyZoom();
            _ready = true;
            while (_pending.Count > 0) Post(_pending.Dequeue());

            var app = App.Instance;
            if (app != null && !string.IsNullOrEmpty(app.ShotPath)) RunShot(app.ShotPath, app.ShotPage);
        }

        private async void RunShot(string path, string page)
        {
            try
            {
                await System.Threading.Tasks.Task.Delay(800);
                if (!string.IsNullOrEmpty(page))
                {
                    await _web.CoreWebView2.ExecuteScriptAsync(
                        "window.__test&&window.__test('" + page.Replace("'", "") + "')");
                }
                await System.Threading.Tasks.Task.Delay(1600);
                using (var fs = File.Create(path))
                {
                    await _web.CoreWebView2.CapturePreviewAsync(
                        CoreWebView2CapturePreviewImageFormat.Png, fs);
                }
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(path + ".err.txt", ex.ToString()); } catch { }
            }
            finally
            {
                if (App.Instance != null) App.Instance.Quit();
            }
        }

        // ---------------- 拖动窗口 / 拉边改大小 ----------------

        public void StartWindowDrag()
        {
            BeginDrag(1, 0);
        }

        /// <summary>
        /// 页面 pointermove：只当"指针还在动"的心跳，并留一份坐标备用。
        /// 位置优先取系统光标——鼠标、触摸、笔都会驱动光标，与窗口用同一套屏幕坐标，
        /// 不依赖 页面 dpr 换算（换算在混合 DPI / 缩放不一致的机器上会把窗口甩飞）。
        /// 只有光标完全不动（个别触摸设备不驱动光标）时，才改用页面送来的坐标。
        /// </summary>
        public void DragToPoint(int x, int y, bool mouse)
        {
            if (_dragMode == 0) return;
            _dragPointerIsMouse = mouse;
            _dragLastMoveTick = Environment.TickCount;
            _dragPagePt = new Point(x, y);
            _dragPagePending = true;
            TickDrag();
        }

        private void TickDrag()
        {
            if (_dragMode == 0) return;

            var c = Native.Cursor();
            bool cursorMoved = !_dragCursorSeen || c != _dragCursorLast;
            _dragCursorLast = c;
            _dragCursorSeen = true;

            if (cursorMoved)
            {
                _dragLastMoveTick = Environment.TickCount;
                ApplyDragPoint(c, false);
            }
            else if (_dragPagePending)
            {
                ApplyDragPoint(_dragPagePt, true);
            }
            _dragPagePending = false;
        }

        /// <summary>按"起点→当前点"的偏移移动/缩放窗口。切换坐标来源时重设起点，避免跳一下。</summary>
        private void ApplyDragPoint(Point p, bool fromPage)
        {
            if (fromPage != _dragUsingPage)
            {
                _dragUsingPage = fromPage;
                _dragCursorStart = p;
                _dragWinStart = Bounds;
                return;
            }

            int dx = p.X - _dragCursorStart.X;
            int dy = p.Y - _dragCursorStart.Y;

            if (!_dragMoved)
            {
                if (Math.Abs(dx) + Math.Abs(dy) < 2) return;   // 手抖不算移动
                _dragMoved = true;
            }

            if (_dragMode == 1)
                Location = new Point(_dragWinStart.X + dx, _dragWinStart.Y + dy);
            else
                Bounds = CalcResize(_dragWinStart, _resizeEdge, dx, dy);
        }

        /// <summary>拖动数学自测：移动偏移、以及"光标坐标 ↔ 页面坐标"切换时不跳。</summary>
        public string DragSelfTest()
        {
            if (Fullscreen) return "skip(全屏)";
            var keep = Bounds;
            int keepMode = _dragMode;
            var bag = new List<string>();
            try
            {
                _dragMode = 1; _dragMoved = false; _dragUsingPage = false;
                _dragCursorStart = new Point(100, 100);
                _dragWinStart = new Rectangle(10, 20, 300, 400);
                Bounds = _dragWinStart;
                ApplyDragPoint(new Point(130, 150), false);
                bag.Add("move=" + (Bounds.Location == new Point(40, 70) ? "ok" : "FAIL(" + Bounds.Location + ")"));

                // 切到页面坐标：这一下只重设起点，窗口不能动
                ApplyDragPoint(new Point(999, 999), true);
                bag.Add("switch=" + (Bounds.Location == new Point(40, 70) ? "ok" : "FAIL(" + Bounds.Location + ")"));
                ApplyDragPoint(new Point(1009, 997), true);
                bag.Add("page=" + (Bounds.Location == new Point(50, 68) ? "ok" : "FAIL(" + Bounds.Location + ")"));

                // 切回光标坐标：同样不能跳
                ApplyDragPoint(new Point(300, 300), false);
                bag.Add("back=" + (Bounds.Location == new Point(50, 68) ? "ok" : "FAIL(" + Bounds.Location + ")"));
            }
            catch (Exception ex) { bag.Add("EX " + ex.Message); }
            finally
            {
                _dragMode = keepMode; _dragMoved = false;
                try { Bounds = keep; } catch { }
            }
            return string.Join(",", bag.ToArray());
        }

        /// <summary>edge：1 左、2 右、4 上、8 下，可组合（5=左上，10=右下…）。</summary>
        public void StartWindowResize(int edge)
        {
            edge &= (RE_L | RE_R | RE_T | RE_B);
            // 整边（15）没有意义，交给移动处理
            if (edge == 0 || edge == (RE_L | RE_R | RE_T | RE_B)) return;
            BeginDrag(2, edge);
        }

        private void BeginDrag(int mode, int edge)
        {
            if (Fullscreen || _dragMode != 0) return;
            _dragMode = mode;
            _resizeEdge = edge;
            _dragMoved = false;
            _dragByPointer = true;
            _dragUsingPage = false;
            _dragPagePending = false;
            _dragCursorSeen = false;
            _dragLastMoveTick = Environment.TickCount;
            _dragCursorStart = Native.Cursor();
            _dragCursorLast = _dragCursorStart;
            _dragCursorSeen = true;
            _dragWinStart = Bounds;
            _dragTimer.Start();
        }

        private void DragTick(object sender, EventArgs e)
        {
            if (_dragMode == 0) { _dragTimer.Stop(); return; }

            // 指针驱动：每 16ms 取一次光标位置；页面 dragEnd 负责收尾。
            // 真鼠标：左键已松开就结束（页面丢了 pointerup 也不会粘着）。
            // 触摸/笔：没有可靠的按键状态，只能用"长时间没有移动"兜底。
            if (_dragByPointer)
            {
                if (_dragPointerIsMouse && !Native.LeftButtonDown()) { EndWindowDrag(); return; }
                if (Environment.TickCount - _dragLastMoveTick > 5000) { EndWindowDrag(); return; }
                TickDrag();
                return;
            }

            // 老路：没有指针消息时，用系统鼠标键状态兜底
            if (!Native.LeftButtonDown()) { EndWindowDrag(); return; }
            var c = Native.Cursor();
            _dragPagePt = c; _dragPagePending = true;
            TickDrag();
        }

        private Rectangle CalcResize(Rectangle b, int edge, int dx, int dy)
        {
            int minW = MinWidthPx;
            int minH = MinHeightPx;
            var wa = Screen.FromRectangle(b).WorkingArea;

            if ((edge & RE_L) != 0)
            {
                if (b.Width - dx < minW) dx = b.Width - minW;
                else if (b.X + dx < wa.Left) dx = wa.Left - b.X;
                b.X += dx;
                b.Width -= dx;
            }
            if ((edge & RE_R) != 0)
            {
                b.Width = Math.Max(minW, Math.Min(b.Width + dx, wa.Right - b.X));
            }
            if ((edge & RE_T) != 0)
            {
                if (b.Height - dy < minH) dy = b.Height - minH;
                else if (b.Y + dy < wa.Top) dy = wa.Top - b.Y;
                b.Y += dy;
                b.Height -= dy;
            }
            if ((edge & RE_B) != 0)
            {
                b.Height = Math.Max(minH, Math.Min(b.Height + dy, wa.Bottom - b.Y));
            }
            return b;
        }

        private void EndWindowDrag()
        {
            int mode = _dragMode;
            bool moved = _dragMoved;
            _dragMode = 0;
            _dragMoved = false;
            _dragByPointer = false;
            _dragTimer.Stop();

            if (!moved) return;

            // 拖完别让窗口整个跑出屏幕（不然就找不回来了）
            if (mode == 1)
            {
                var p = App.ClampToWorkArea(Location, Size);
                if (p != Location) Location = p;
            }
            UpdateRegion();
            if (App.Instance != null)
            {
                // 批注里把面板拖到顺手的位置只是临时的，不要覆盖用户平时记的窗口位置
                if (!App.Instance.AnnotatePanelOpen) App.Instance.SaveBounds();
                // 可能被拖到了另一块屏：自动档要按新屏幕重算
                App.Instance.RecheckAutoScale();
            }
        }

        /// <summary>
        /// WebView2 被隐藏过之后再显示，合成表面常常不恢复，整窗一片白。
        /// 翻转一次控制器可见性 + 1px 尺寸抖动，强制它重建表面并重绘。
        /// </summary>
        public void RefreshWeb()
        {
            try
            {
                if (Web != null) Web.Invalidate(true);
            }
            catch { }

            try
            {
                // WebView2 的 WinForms 控件没有公开 CoreWebView2Controller（这版 SDK），
                // 反射取出来翻一次 IsVisible —— 这是"窗口隐藏后再显示变白"的标准修法。
                var ctrl = FindController(Web);
                if (ctrl != null)
                {
                    ctrl.IsVisible = false;
                    ctrl.IsVisible = true;
                    Logger.Record("内核", "重建合成表面", "", "IsVisible 翻转成功", "", "系统");
                }
                else
                {
                    Logger.Record("内核", "重建合成表面", "", "未取到控制器，退化为重绘", "失败", "系统");
                }
            }
            catch (Exception ex)
            {
                Logger.Record("内核", "重建合成表面失败", "", ex.Message, "失败", "系统");
            }

            try
            {
                if (Web != null) Web.Invalidate(true);
                int w = Width;
                Width = w + 1;
                Width = w;
                Invalidate(true);
            }
            catch { }
        }

        private static CoreWebView2Controller FindController(Control root)
        {
            if (root == null) return null;
            var t = root.GetType();
            while (t != null)
            {
                var fields = t.GetFields(System.Reflection.BindingFlags.NonPublic |
                                         System.Reflection.BindingFlags.Instance |
                                         System.Reflection.BindingFlags.Public);
                for (int i = 0; i < fields.Length; i++)
                {
                    if (fields[i].FieldType == typeof(CoreWebView2Controller))
                        return fields[i].GetValue(root) as CoreWebView2Controller;
                }
                t = t.BaseType;
            }
            return null;
        }

        /// <summary>显示窗口但不抢焦点（批注时把主窗放回来用，焦点必须留给批注窗）。</summary>
        /// <summary>重载页面：这是"隐藏后白屏"最可靠的兜底——渲染进程重建，表面一定回来。</summary>
        public void ReloadWeb()
        {
            try
            {
                if (Web != null && Web.CoreWebView2 != null) Web.CoreWebView2.Reload();
            }
            catch { }
        }

        public void ShowNoActivate()
        {
            if (!IsHandleCreated) return;
            try
            {
                Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            }
            catch { }
        }

        public void BumpTop()
        {
            if (!IsHandleCreated) return;
            try
            {
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            }
            catch { }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (App.Instance == null || !App.Instance.Quitting)
            {
                e.Cancel = true;
                App.Instance.CollapseToBall();
                return;
            }
            base.OnFormClosing(e);
        }

        private static string Str(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) && v != null ? Convert.ToString(v) : "";
        }

        private static bool Bool(Dictionary<string, object> d, string key)
        {
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return false;
            if (v is bool) return (bool)v;
            bool b;
            return bool.TryParse(Convert.ToString(v), out b) && b;
        }

        private static int Int(Dictionary<string, object> d, string key)
        {
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return 0;
            try { return Convert.ToInt32(v); }
            catch { return 0; }
        }

        private static double Dbl(Dictionary<string, object> d, string key)
        {
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return 0;
            try { return Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture); }
            catch { return 0; }
        }
    }
}
