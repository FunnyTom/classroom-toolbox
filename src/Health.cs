using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace ClassPicker
{
    /// <summary>
    /// 功能自检：把「装好之后到底哪一项不正常」变成一份逐项结论，写进诊断日志。
    ///
    /// 为什么要有它：用户反馈「有时候抽不出来」「这台电脑白屏」时，原来的日志只能看出
    /// 点过哪些按钮，看不出「名单文件是不是坏的」「内核版本够不够」「开机自启是不是被
    /// 安全软件删了」。这些恰好都是靠日志最难猜、又最容易自动判定的东西。
    ///
    /// 每项只给三种结论：
    ///   OK    正常
    ///   WARN  能用，但有问题，附带一句人话建议
    ///   FAIL  这一项已经不能正常用了
    /// </summary>
    internal static class Health
    {
        public sealed class Item
        {
            public string Name;
            public string State;      // OK / WARN / FAIL
            public string Detail;
            public string Advice;
        }

        /// <summary>最近一次自检结果（导出诊断日志时原样带上）。</summary>
        public static readonly List<Item> Last = new List<Item>();
        public static DateTime LastRun = DateTime.MinValue;

        private static void Add(List<Item> l, string name, string state, string detail, string advice = "")
        {
            l.Add(new Item { Name = name, State = state, Detail = detail ?? "", Advice = advice ?? "" });
        }

        /* 5.8.3：自检改成两档。
           启动自检挂在 3.2 秒的定时器上，正好可能撞上老师点球展开——而它要做的事是
           写探针文件、读证书、枚举目录，全是磁盘 IO，占着 UI 线程就是一次可感知的卡顿。
           所以启动自检整段丢到后台线程，结论再切回 UI 线程落地；
           而 --selftest / 导出诊断要"调完立刻能读 Last"，仍走同步那一档。 */
        public static void Run(App app, string where)
        {
            try
            {
                System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                {
                    var l = CollectSafe(app);
                    Publish(app, l, where);
                });
            }
            catch
            {
                RunSync(app, where);
            }
        }

        /// <summary>同步执行：调用返回时 Last 已经是最新结果（自测命令、导出前用）。</summary>
        public static void RunSync(App app, string where)
        {
            var l = CollectSafe(app);
            Publish(app, l, where);
        }

        private static List<Item> CollectSafe(App app)
        {
            var l = new List<Item>();
            try { Collect(app, l); }
            catch (Exception ex)
            {
                Add(l, "自检执行", "FAIL", ex.GetType().Name + ": " + ex.Message, "把这条连同日志一起反馈");
            }
            return l;
        }

        private static void Publish(App app, List<Item> l, string where)
        {
            Action act = () =>
            {
                Last.Clear();
                Last.AddRange(l);
                LastRun = DateTime.Now;

                int ok = 0, warn = 0, fail = 0;
                foreach (var it in l)
                {
                    if (it.State == "OK") ok++;
                    else if (it.State == "WARN") warn++;
                    else fail++;
                }

                // 逐项写日志：以后只要 grep「自检」就能把结论捞出来
                foreach (var it in l)
                {
                    string line = it.Name + "：" + it.State + (it.Detail.Length > 0 ? " · " + it.Detail : "")
                                  + (it.Advice.Length > 0 ? " → " + it.Advice : "");
                    if (it.State == "FAIL") Logger.RecordError("自检", it.Name, it.State, line, "自检未通过", where);
                    else if (it.State == "WARN") Logger.RecordWarn("自检", it.Name, it.State, line, "自检有警告", where);
                    else Logger.Record("自检", it.Name, it.State, line, "自检正常", where);
                }
                Logger.Record("自检", "自检汇总", ok + "/" + l.Count,
                    "共 " + l.Count + " 项：正常 " + ok + " · 警告 " + warn + " · 失败 " + fail,
                    fail > 0 ? "有项目不可用" : (warn > 0 ? "可用但有隐患" : "全部正常"), where);
            };

            try
            {
                var mf = app != null ? app.Main : null;
                if (mf != null && mf.IsHandleCreated && mf.InvokeRequired) mf.BeginInvoke(act);
                else act();
            }
            catch
            {
                try { act(); } catch { }
            }
        }

        private static void Collect(App app, List<Item> l)
        {
            var st = app != null ? app.State : null;

            // ---------- 数据与名单 ----------
            string dir = AppState.Dir;
            try
            {
                Directory.CreateDirectory(dir);
                // 探针用随机名：固定名（.health-probe）一旦被占用或残留成只读，
                // 就会把「数据目录可写」永久判成异常——本机踩过一次，和批注那项同一个坑。
                string p0 = Path.Combine(dir, ".health-probe-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                try { File.WriteAllText(p0, "ok", new UTF8Encoding(false)); }
                finally { try { File.Delete(p0); } catch { } }
                Add(l, "数据目录可写", "OK", dir);
            }
            catch (Exception ex)
            {
                Add(l, "数据目录可写", "FAIL", dir + " · " + ex.GetType().Name,
                    "名单与设置无法保存；检查磁盘是否只读、是否有安全软件拦截");
            }

            // 课堂批注的储存位置：路径合法但目录写不进去，是最容易"讲完课才发现没存上"的坑
            string anno = AnnotateStore.ResolveRoot(st);
            try
            {
                if (File.Exists(anno))
                {
                    Add(l, "批注储存位置", "FAIL", anno + " · 这是一个文件，不是文件夹",
                        "设置 → 维护 → 课堂批注，换一个文件夹");
                }
                else
                {
                    Directory.CreateDirectory(anno);
                    // 每次用一个新名字：万一上次探测留下文件、又被占用写不进去，
                    // 不能因此把"储存位置"永久判成异常（本机就踩过这个坑）。
                    try { File.Delete(Path.Combine(anno, ".health-probe")); } catch { }
                    string ap = Path.Combine(anno, ".health-probe-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    try { File.WriteAllText(ap, "ok", new UTF8Encoding(false)); }
                    finally { try { File.Delete(ap); } catch { } }
                    bool custom = st != null && !string.IsNullOrEmpty(st.annotateRoot);
                    Add(l, "批注储存位置", "OK", anno + (custom ? "（自定义）" : "（默认）"));
                }
            }
            catch (Exception ex)
            {
                Add(l, "批注储存位置", "WARN", anno + " · " + ex.GetType().Name,
                    "批注截图可能保存失败；换一个有写入权限的文件夹，或检查安全软件");
            }

            // 程序签名：没有 Authenticode 签名的包，别的电脑第一次运行会弹「Windows 已保护你的电脑」。
            // 这里只做事实陈述，不判 FAIL——没证书也能正常用，只是首次安装多一次点击。
            try
            {
                string exe = Application.ExecutablePath;
                var cert = System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(exe);
                Add(l, "程序签名", "OK", (cert.Subject ?? "").Trim());
            }
            catch
            {
                Add(l, "程序签名", "WARN", "当前程序未签名",
                    "其他电脑首次运行会提示风险；购买代码签名证书后用 build\\build.ps1 -PfxPath 重新打包");
            }

            // 网络标记（Zone.Identifier）：有它 + 没签名 = 每次双击都弹 SmartScreen。
            // 装到 Program Files / AppData 的程序本身不会有这个标记（是安装器自己写出来的文件），
            // 但「从压缩包里直接解压出来跑」的副本会带，所以这里顺手报一句。
            try
            {
                string exe0 = Application.ExecutablePath;
                if (!Motw.Has(exe0))
                    Add(l, "程序来源标记", "OK", "无网络标记（SmartScreen 不会拦本程序）");
                else
                {
                    string d0 = Motw.Describe(exe0);
                    bool cleared = Motw.TryClear(exe0);
                    if (cleared)
                        Add(l, "程序来源标记", "OK", "原有网络标记（" + d0 + "）· 已自动清除",
                            "只影响本机这一份文件，不影响其他电脑");
                    else
                        Add(l, "程序来源标记", "WARN", "带网络标记（" + d0 + "）· 清除失败",
                            "程序目录不可写时会这样；右键该文件 → 属性 → 勾选「解除锁定」");
                }
            }
            catch (Exception ex)
            {
                Add(l, "程序来源标记", "WARN", ex.GetType().Name, "读不到文件的区域标记，不影响使用");
            }

            string src = AppState.LoadedFrom ?? "";
            long stLen = 0;
            try { var fi = new FileInfo(AppState.FilePath); if (fi.Exists) stLen = fi.Length; } catch { }
            if (stLen > 2)
                Add(l, "状态文件", "OK", src + " · " + stLen + " 字节");
            else
                Add(l, "状态文件", "WARN", "state.json 不存在或为空（" + stLen + " 字节）",
                    "首次使用属正常；若之前有名单，说明文件被清空了，可用「名单.txt」恢复");

            long bakLen = 0;
            try { var bf = new FileInfo(AppState.BackupPath); if (bf.Exists) bakLen = bf.Length; } catch { }
            if (bakLen > 2) Add(l, "自动备份", "OK", "state.bak.json · " + bakLen + " 字节");
            else Add(l, "自动备份", "WARN", "没有可用的 state.bak.json", "下次保存设置时会自动补上");

            int names = st != null && st.names != null ? st.names.Length : 0;
            int groups = st != null && st.groups != null ? st.groups.Length : 0;
            int picked = st != null && st.picked != null ? st.picked.Length : 0;
            bool demo = st != null && st.demoList;
            if (names > 0 && demo)
                Add(l, "学生名单", "WARN", "示例名单 " + names + " 人（示例01…）",
                    "这份是演示数据，不是真实学生；抽选前请「名单 → 导入 Excel」换成自己的名单");
            else if (names > 0)
                Add(l, "学生名单", "OK", names + " 人 · " + groups + " 个分组 · 已点 " + picked + " 人");
            else
                Add(l, "学生名单", "WARN", "名单为空", "抽选没有内容可抽；先「设置 → 名单 → 导入 Excel」");

            try
            {
                var txt = new FileInfo(AppState.RosterTxtPath);
                if (txt.Exists && txt.Length > 2)
                    Add(l, "名单文本备份", "OK", "名单.txt · " + txt.Length + " 字节");
                else
                    Add(l, "名单文本备份", "WARN", "名单.txt 缺失", "每次保存会自动重写，不影响使用");
            }
            catch { }

            // ---------- 日志 ----------
            try
            {
                string today = Path.Combine(Logger.Dir, DateTime.Now.ToString("yyyy-MM-dd") + ".jsonl");
                long len = 0;
                var fi = new FileInfo(today);
                if (fi.Exists) len = fi.Length;
                Add(l, "诊断日志", len > 0 ? "OK" : "WARN", Logger.Dir + " · 今日 " + len + " 字节",
                    len > 0 ? "" : "今天还没写入记录，若刚启动可忽略");
            }
            catch (Exception ex)
            {
                Add(l, "诊断日志", "WARN", ex.GetType().Name, "日志写不进去时，反馈问题会缺少线索");
            }

            // ---------- 内核与界面 ----------
            string wv = SysInfo.WebViewVersion;
            if (string.IsNullOrEmpty(wv))
                Add(l, "浏览器内核", "FAIL", "没有拿到 WebView2 版本",
                    "安装「Microsoft Edge WebView2 Runtime」后重启软件");
            else
            {
                int major = 0;
                try { major = int.Parse(wv.Split('.')[0]); } catch { }
                if (major > 0 && major < 100)
                    Add(l, "浏览器内核", "WARN", "WebView2 " + wv, "内核过旧，界面可能渲染异常，建议升级 Runtime");
                else
                    Add(l, "浏览器内核", "OK", "WebView2 " + wv);
            }

            var mf = app != null ? app.Main : null;
            bool webReady = mf != null && !mf.IsDisposed && mf.WebReady;
            bool pageAlive = mf != null && !mf.IsDisposed && mf.PageAlive;
            long frame = app != null ? app.LastFrameMs : 0;
            bool uiReady = app != null && app.UiReady;
            if (uiReady)
                Add(l, "界面加载", "OK",
                    "脚本已跑完 · 设置分类 " + (app != null ? app.UiTabs : 0) + " 个 · 卡片 "
                    + (app != null ? app.UiCards : 0) + " 张" + (frame > 0 ? " · 最近首帧 " + frame + "ms" : ""));
            else if (pageAlive && webReady)
                Add(l, "界面加载", "FAIL", "文档已载入，但界面脚本没有跑到尾（中途报错）",
                    "界面看着有框架、按钮却点不动；看事件时间线里的「脚本异常」");
            else if (webReady)
                Add(l, "界面加载", "FAIL", "文档已载入但页面脚本没有回话",
                    "界面会一片空白；看事件时间线里有没有「渲染进程异常 / 页面加载失败」");
            else
                Add(l, "界面加载", "FAIL", "页面尚未加载完成",
                    "界面会空白；先看「浏览器内核」这项与「页面加载失败」记录");

            if (app != null && app.LastFrameMs > 800)
                Add(l, "首帧耗时", "WARN", app.LastFrameMs + "ms", "窗口显示偏慢，常见于没有显卡加速的机器");

            // ---------- 交互能力 ----------
            // 自检跑在后台线程，而 HotkeyFails 是 UI 线程可能随时增删的 List：
            // 直接 ToArray() 有机会撞上「集合已修改」异常，把整个自检带崩，所以先拷一份。
            string[] hotFails = null;
            try
            {
                if (mf != null && mf.HotkeyFails != null)
                {
                    var tmp = mf.HotkeyFails.ToArray();
                    hotFails = tmp;
                }
            }
            catch { hotFails = null; }
            // 5.10.10：全局快捷键已取消，这一项只做告知，不再有"注册失败"的可能
            Add(l, "全局快捷键", "OK", "已按要求关闭（全部操作用触摸/界面按钮完成）");

            bool autoOn = false;
            try { autoOn = app != null && app.IsAutoStartOn(); } catch { }
            bool wantAuto = st != null && st.autoStart;
            if (autoOn == wantAuto) Add(l, "开机自启", "OK", wantAuto ? "已登记" : "未开启");
            else Add(l, "开机自启", "WARN", "设置是" + (wantAuto ? "开" : "关") + "，注册表里是" + (autoOn ? "开" : "关"),
                "多半被安全软件清掉了；到「设置 → 窗口·悬浮球 → 开机自动启动」重新拨一次");

            // ---------- 系统 ----------
            Add(l, "运行权限", SysInfo.IsAdmin ? "WARN" : "OK",
                SysInfo.IsAdmin ? "以管理员身份运行" : "普通用户权限",
                SysInfo.IsAdmin ? "管理员权限更容易被杀毒软件拦，建议普通权限运行" : "");

            if (SysInfo.MixedDpi)
                Add(l, "屏幕缩放", "WARN", SysInfo.ScreenText(), "多屏缩放比例不一致，界面可能偏大或偏小");

            try
            {
                string root = Path.GetPathRoot(dir);
                if (!string.IsNullOrEmpty(root))
                {
                    var di = new DriveInfo(root);
                    long mb = di.AvailableFreeSpace / (1024 * 1024);
                    if (mb < 200) Add(l, "磁盘空间", "WARN", root + " 剩余 " + mb + "MB", "空间不足会导致名单保存失败");
                    else Add(l, "磁盘空间", "OK", root + " 剩余 " + (mb > 1024 ? (mb / 1024) + "GB" : mb + "MB"));
                }
            }
            catch { }

            Add(l, "系统环境", "OK", SysInfo.OsArchText() + " · " + SysInfo.ProcessText() + " · " + SysInfo.LocaleText);
        }

        /// <summary>把自检结果排成等宽文本（导出诊断日志、--selftest 都用它）。</summary>
        public static string ToText()
        {
            var sb = new StringBuilder();
            sb.AppendLine("自检时间：" + (LastRun == DateTime.MinValue ? "未运行" : LastRun.ToString("yyyy-MM-dd HH:mm:ss")));
            sb.AppendLine("结论说明：OK 正常 / WARN 能用但有隐患 / FAIL 该项已不可用");
            sb.AppendLine();
            foreach (var it in Last)
            {
                sb.Append('[').Append(it.State.PadRight(4)).Append("] ");
                sb.Append(Pad(it.Name, 14)).Append(' ');
                sb.Append(it.Detail);
                if (it.Advice.Length > 0) sb.Append("  → ").Append(it.Advice);
                sb.AppendLine();
            }
            return sb.ToString();
        }

        private static string Pad(string s, int width)
        {
            if (s == null) return new string(' ', width);
            // 中文字符占两列，按显示宽度补空格
            int w = 0;
            foreach (char c in s) w += (c > 127 ? 2 : 1);
            var sb = new StringBuilder(s);
            for (int i = w; i < width; i++) sb.Append(' ');
            return sb.ToString();
        }
    }
}
