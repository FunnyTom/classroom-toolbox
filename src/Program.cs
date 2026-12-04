using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ClassPicker
{
    internal static class Program
    {
        // 版本号统一取自程序集（csproj 的 <Version>），避免多处手改不同步
        public static readonly string AppVersion = ReadVersion();

        /// <summary>
        /// 进程启动计时（5.8.3）。冷启动到底花了多久，以前只能靠"感觉"；
        /// 有了它，诊断日志里能直接写「进程启动 → 悬浮球可见 xx ms」，
        /// 优化前后、换机器之后都有可比数字。
        /// </summary>
        public static readonly System.Diagnostics.Stopwatch BootSw =
            System.Diagnostics.Stopwatch.StartNew();

        /// <summary>
        /// 带参数启动 = 自动化 / 自测场景（正常双击没有任何参数）。
        /// 这类场景下不能弹 MessageBox：框一弹，进程就卡在那儿等一个永远不会来的
        /// 点击，自测和批量安装的脚本会一起挂死。
        /// </summary>
        public static readonly bool Headless = ResolveHeadless();

        private static bool ResolveHeadless()
        {
            try { return Environment.GetCommandLineArgs().Length > 1; }
            catch { return false; }
        }

        /// <summary>
        /// 构建时间（csproj 用 AssemblyMetadata 写进程序集，UTC 存、本地时区显示）。
        /// 同一个版本号重编几次时，靠它才能确认用户装的到底是哪一次构建。
        /// </summary>
        public static readonly string BuildStamp = ReadBuildStamp();

        private static string ReadVersion()
        {
            try
            {
                var v = typeof(Program).Assembly.GetName().Version;
                if (v != null) return v.Major + "." + v.Minor + "." + Math.Max(0, v.Build);
            }
            catch { }
            return "5.3.0";
        }

        private static string ReadBuildStamp()
        {
            try
            {
                var asm = typeof(Program).Assembly;
                foreach (var o in asm.GetCustomAttributes(typeof(AssemblyMetadataAttribute), false))
                {
                    var a = o as AssemblyMetadataAttribute;
                    if (a == null || a.Key != "BuildTime" || string.IsNullOrEmpty(a.Value)) continue;
                    DateTime t;
                    if (DateTime.TryParse(a.Value, CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind, out t))
                        return t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                    return a.Value;
                }
            }
            catch { }

            // 兜底：程序集文件时间（复制/解压会变，但总比"未知"强）
            try { return File.GetLastWriteTime(Application.ExecutablePath).ToString("yyyy-MM-dd HH:mm:ss"); }
            catch { return "未知"; }
        }

        private const string MutexName = "ClassPickerW.SingleInstance.Mutex";
        private const string ShowEventName = "ClassPickerW.SingleInstance.Show";

        /// <summary>
        /// 5.7.0：安装包用「--quit」请已运行的实例正常退出，走的是这条路。
        /// 为什么要专门做一个命令：本程序关窗口是"收成小球"，进程还在跑，
        /// 安装包用 taskkill 优雅关闭对这个行为完全无效，只能硬杀——而硬杀会把
        /// 正在批注、还没落盘的笔迹一起丢掉。所以给安装包一条能"体面退出"的路。
        /// </summary>
        private const string QuitEventName = "ClassPickerW.SingleInstance.Quit";

        private static Mutex _mutex;

        [STAThread]
        private static void Main(string[] args)
        {
            // 内部自测可以另起一个实例名：否则测试进程会被用户正在跑的窗口挡下，
            // 表现为「双击了没反应」，很难看出问题在测试本身。
            string inst = ArgValue(args, "--instance");
            string mutexName = string.IsNullOrEmpty(inst) ? MutexName : MutexName + "." + inst;
            string showEvent = string.IsNullOrEmpty(inst) ? ShowEventName : ShowEventName + "." + inst;
            string quitEvent = string.IsNullOrEmpty(inst) ? QuitEventName : QuitEventName + "." + inst;
            bool wantQuit = HasArg(args, "--quit");

            bool created;
            _mutex = new Mutex(true, mutexName, out created);

            // 安装包调过来"请退出"：不建界面、不建托盘，通知完就返回给安装器一个结果码。
            // 0 = 确认已退出；1 = 没等到（安装器可以决定强杀还是让用户手动关）。
            if (wantQuit)
            {
                int rc = RequestQuit(created, quitEvent);
                try { if (created) _mutex.ReleaseMutex(); } catch { }
                Environment.Exit(rc);
            }

            if (!created)
            {
                // 已经有一个在跑：把它的窗口叫出来就行
                Logger.Record("程序", "重复启动", "已有实例", "本次启动被拦下，改为激活已运行的窗口；"
                    + "会话 " + Logger.SessionId, "已转交", "系统");
                try
                {
                    using (var ev = EventWaitHandle.OpenExisting(showEvent)) ev.Set();
                }
                catch { }
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.ThreadException += (s, e) => LogError(e.Exception, "界面线程");
            AppDomain.CurrentDomain.UnhandledException += (s, e) => LogError(e.ExceptionObject as Exception, "未捕获");
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                LogError(e.Exception, "后台任务");
                try { e.SetObserved(); } catch { }
            };

            var app = new App();

            // 内部自测参数（正常使用不会用到）
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--annotate") app.AutoAnnotate = true;
                else if (args[i] == "--shot" && i + 1 < args.Length) app.ShotPath = args[i + 1];
                else if (args[i] == "--page" && i + 1 < args.Length) app.ShotPage = args[i + 1];
                else if (args[i] == "--big") app.ForceBig = true;
                else if (args[i] == "--std") app.ForceBig = false;
                else if (args[i] == "--shot-ball" && i + 1 < args.Length) BallForm.DumpPath = args[i + 1];
                else if (args[i] == "--shot-screen" && i + 1 < args.Length) app.ShotScreenPath = args[i + 1];
                else if (args[i] == "--expand") app.ForceExpand = true;
                else if (args[i] == "--balltest" && i + 1 < args.Length) app.BallTestEdge = args[i + 1];
                else if (args[i] == "--ballout" && i + 1 < args.Length) app.BallTestOut = args[i + 1];
                else if (args[i] == "--logdir" && i + 1 < args.Length) app.LogTestDir = args[i + 1];
                else if (args[i] == "--diagdir" && i + 1 < args.Length) app.DiagTestDir = args[i + 1];
                else if (args[i] == "--paneltest" && i + 1 < args.Length) app.PanelTestOut = args[i + 1];
                else if (args[i] == "--warmtest" && i + 1 < args.Length) app.WarmTestOut = args[i + 1];
                else if (args[i] == "--selftest" && i + 1 < args.Length) app.SelfTestDir = args[i + 1];
                else if (args[i] == "--openprobe" && i + 1 < args.Length) app.OpenProbeDir = args[i + 1];
                else if (args[i] == "--annoplay" && i + 1 < args.Length) app.AnnoPlayDir = args[i + 1];
                else if (args[i] == "--zoom" && i + 1 < args.Length)
                {
                    double zv;
                    if (double.TryParse(args[i + 1], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out zv)) app.ForceZoom = zv;
                }
            }

            ListenForSecondInstance(app, showEvent, quitEvent);

            // 自测（截图 / 小球定位测试）不写用户日志，免得测试动作混进导出结果
            if (app.ShotPath != null || app.ShotScreenPath != null || !string.IsNullOrEmpty(app.BallTestEdge))
                Logger.Enabled = false;

            app.Start();
            Application.Run();
        }

        /// <summary>命令行里有没有这个开关（不需要取值）。</summary>
        private static bool HasArg(string[] args, string key)
        {
            for (int i = 0; i < args.Length; i++) if (args[i] == key) return true;
            return false;
        }

        /// <summary>
        /// 请正在运行的实例退出，并等它真的退干净。
        /// 返回 0 = 已退出（或本来就没在跑），1 = 没等到。
        /// </summary>
        private static int RequestQuit(bool created, string quitEvent)
        {
            if (created) return 0;                 // 互斥体是我们自己建的 → 本来就没有实例在跑

            bool signaled = false;
            try
            {
                using (var ev = EventWaitHandle.OpenExisting(quitEvent))
                {
                    ev.Set();
                    signaled = true;
                }
            }
            catch { }

            // 主实例退出时会把单实例互斥体释放掉，等它就是在等"退干净"。
            // 注意：进程结束时互斥体是被"抛弃"的，WaitOne 会抛 AbandonedMutexException ——
            // 那恰恰说明对方已经退了，必须当成成功，否则安装器会误判成"没关掉"。
            int wait = signaled ? 8000 : 1200;
            try
            {
                if (_mutex.WaitOne(wait))
                {
                    try { _mutex.ReleaseMutex(); } catch { }
                    return 0;
                }
            }
            catch (AbandonedMutexException)
            {
                return 0;
            }
            catch { }
            return 1;
        }

        /// <summary>取 "--key value" 形式的参数值，没有返回空串。</summary>
        private static string ArgValue(string[] args, string key)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i] == key) return args[i + 1];
            return "";
        }

        private static void ListenForSecondInstance(App app, string eventName, string quitEventName)
        {
            var showEv = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
            var quitEv = new EventWaitHandle(false, EventResetMode.AutoReset, quitEventName);
            var handles = new WaitHandle[] { showEv, quitEv };

            var th = new Thread(() =>
            {
                while (true)
                {
                    int which = WaitHandle.WaitAny(handles);

                    // 0 = 又被人双击了，把窗口叫出来
                    if (which == 0)
                    {
                        try
                        {
                            Logger.Record("程序", "第二实例唤起", "", "另一个进程请求展开窗口", "已处理", "系统");
                            if (app.Main != null && app.Main.IsHandleCreated)
                                app.Main.BeginInvoke(new Action(() => app.Expand("第二实例")));
                        }
                        catch (Exception ex) { Logger.RecordEx("程序", "第二实例唤起失败", "", ex.Message, "失败", "系统", ex); }
                        continue;
                    }

                    // 1 = 安装包请求退出：正常走 Quit（存状态、关内核、清托盘、释放互斥体）
                    try
                    {
                        Logger.Record("程序", "安装程序请求退出", "", "收到 --quit，正在正常退出", "已处理", "系统");
                    }
                    catch { }

                    try
                    {
                        if (app.Main != null && app.Main.IsHandleCreated)
                            app.Main.BeginInvoke(new Action(() => app.Quit("安装程序")));
                        else
                            app.Quit("安装程序");
                    }
                    catch (Exception ex)
                    {
                        try { Logger.RecordEx("程序", "退出命令执行失败", "", ex.Message, "失败", "系统", ex); } catch { }
                    }
                    return;     // 退出了，线程可以收工
                }
            });
            th.IsBackground = true;
            th.Start();
        }

        /// <summary>
        /// 未捕获异常：既写 error.log（纯文本，肉眼可读），也写一条带堆栈的诊断日志，
        /// 这样"导出诊断日志"里能看到完整调用栈，不用再去翻两个地方。
        /// </summary>
        private static void LogError(Exception ex, string where = "未捕获")
        {
            if (ex == null) return;
            try
            {
                Logger.RecordEx("程序", "未捕获异常", ex.GetType().Name,
                    "来源：" + where + " · " + ex.Message + " · " + Logger.Context(),
                    "异常退出风险", "系统", ex);
            }
            catch { }

            try
            {
                Directory.CreateDirectory(AppState.Dir);
                File.AppendAllText(Path.Combine(AppState.Dir, "error.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  [" + where + "]  " + ex + Environment.NewLine,
                    new UTF8Encoding(false));
            }
            catch { }
        }
    }
}
