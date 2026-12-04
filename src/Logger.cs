using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ClassPicker
{
    /// <summary>日志级别。数字越大越严重，Write 时按 MinLevel 过滤。</summary>
    internal enum LogLevel
    {
        Debug = 10,
        Info = 20,
        Warn = 30,
        Error = 40
    }

    /// <summary>
    /// 诊断日志。一天一个文件（%APPDATA%\课堂工具箱\logs\yyyy-MM-dd.jsonl），
    /// 每行一条 JSON，追加写；只保留最近 5 个自然日，启动时清掉更早的。
    ///
    /// 与 5.2.0 相比补了排查「不同电脑表现不一致」必需的四样东西：
    ///   1) 级别（DEBUG/INFO/WARN/ERROR）—— 导出时能按级别筛，不用在几千行里翻；
    ///   2) 会话号 sess + 递增序号 seq —— 多台电脑的日志合并后仍能分清「哪一次运行、先后顺序」；
    ///   3) 构建信息 build —— 同版本号不同次构建（热修）能区分开；
    ///   4) 操作路径 path —— 出错那条记录自带最近 12 步操作，不用自己往上翻。
    ///
    /// 日志本身不脱敏（只在本机），脱敏发生在「导出诊断日志」时，见 Privacy.cs。
    /// </summary>
    internal static class Logger
    {
        /// <summary>保留天数：今天 + 前 4 天。</summary>
        public const int KeepDays = 5;

        /// <summary>自测（截图 / 小球测试）时关掉，免得把测试动作写进用户的日志。</summary>
        public static bool Enabled = true;

        private const long MaxFileBytes = 8 * 1024 * 1024;   // 单日 8MB 上限，正常一学期也用不到
        private const int MaxFieldChars = 4000;             // 单字段上限，防止一条记录把文件撑爆
        private const int TrailSize = 12;                   // 出错时回带的最近操作步数
        private static readonly object Gate = new object();

        private static readonly Queue<string> Trail = new Queue<string>(TrailSize + 4);
        private static long _seq;
        private static string _session;

        /// <summary>自测时把日志目录指到别处，避免污染用户真实日志。</summary>
        public static string DirOverride;

        /// <summary>最低写入级别。默认 INFO；排查疑难问题时可用环境变量 CP_LOG_LEVEL=DEBUG 打开。</summary>
        public static LogLevel MinLevel = ResolveMinLevel();

        private static LogLevel ResolveMinLevel()
        {
            try
            {
                string v = Environment.GetEnvironmentVariable("CP_LOG_LEVEL");
                if (!string.IsNullOrEmpty(v))
                {
                    switch (v.Trim().ToUpperInvariant())
                    {
                        case "DEBUG": case "TRACE": return LogLevel.Debug;
                        case "WARN": case "WARNING": return LogLevel.Warn;
                        case "ERROR": return LogLevel.Error;
                        case "INFO": return LogLevel.Info;
                    }
                }
                string d = Environment.GetEnvironmentVariable("CP_LOG_DEBUG");
                if (d == "1" || string.Equals(d, "true", StringComparison.OrdinalIgnoreCase))
                    return LogLevel.Debug;
            }
            catch { }
            return LogLevel.Info;
        }

        public static string Dir
        {
            get
            {
                if (!string.IsNullOrEmpty(DirOverride)) return DirOverride;
                return Path.Combine(AppState.Dir, "logs");
            }
        }

        /// <summary>本次运行的会话号。同一次启动的所有记录都带同一个值。</summary>
        public static string SessionId
        {
            get
            {
                if (_session != null) return _session;
                lock (Gate)
                {
                    if (_session == null)
                    {
                        _session = "S" + DateTime.Now.ToString("MMdd-HHmmss") + "-" +
                                   new Random(Guid.NewGuid().GetHashCode()).Next(0x1000, 0xFFFF).ToString("X4");
                    }
                    return _session;
                }
            }
        }

        public static string FileFor(DateTime day)
        {
            return Path.Combine(Dir, day.ToString("yyyy-MM-dd") + ".jsonl");
        }

        // ---------------- 写入 ----------------

        /* 5.8.3：日志改成后台线程落盘。
           以前每条 Record 都在调用它的那个线程上做「建目录 → FileInfo → 打开文件 →
           写入 → 关闭」，一次 1~3ms，遇上安全软件实时扫描能到几十毫秒。而调用点
           大多在 UI 线程，且正好落在启动、点球展开、切页这些"要快"的路径上：
           启动时 5~6 条、展开时 2 条，白白拖慢首屏。
           现在 Record 只做序列化 + 入队，写盘交给一个后台线程按 FIFO 顺序做；
           队列有上限，真写不过来时丢弃并记数，绝不反压 UI 线程。
           退出时 Shutdown 等队列排空（最多 600ms），保证「退出程序」这条不丢。 */
        private static readonly Queue<string> _pending = new Queue<string>(256);
        private static readonly object _qGate = new object();
        private static System.Threading.Thread _writer;
        private static volatile bool _closing;
        private static int _dropped;
        /* 已经从队列取走、但还没落盘的行数。
           只看 _pending.Count == 0 是不够的：最后一行刚被写线程取走、WriteNow
           还没执行完，队列就已经空了，Flush 会误判"写完了"——导出诊断日志时
           恰好丢掉最后一条（往往正是最想看的那条）。 */
        private static int _inflight;

        private const int MaxPending = 4096;

        private static void EnsureWriter()
        {
            if (_writer != null) return;
            lock (_qGate)
            {
                if (_writer != null) return;
                _writer = new System.Threading.Thread(WriteLoop);
                _writer.IsBackground = true;
                _writer.Name = "cp-log-writer";
                _writer.Start();
            }
        }

        private static void WriteLoop()
        {
            while (true)
            {
                string line = null;
                lock (_qGate)
                {
                    while (_pending.Count == 0 && !_closing)
                        System.Threading.Monitor.Wait(_qGate, 500);
                    if (_pending.Count > 0)
                    {
                        line = _pending.Dequeue();
                        _inflight++;
                    }
                    else if (_closing) return;      // 队列空且已收尾 → 收工
                    else continue;
                }
                try { WriteNow(line); }
                finally { lock (_qGate) { _inflight--; } }
            }
        }

        /// <summary>
        /// 按记录自带的 day 字段决定落到哪个文件。
        /// 跨零点时（23:59:59 的记录排到 00:00:00 之后才写）用 DateTime.Now 会把它
        /// 写进新一天的文件里，按日期查日志就会"少一条、多一条"。
        /// </summary>
        private static string FileForLine(string json)
        {
            try
            {
                int i = json.IndexOf("\"day\":\"", StringComparison.Ordinal);
                if (i > 0 && json.Length >= i + 17)
                {
                    string d = json.Substring(i + 7, 10);
                    if (d.Length == 10 && d[4] == '-' && d[7] == '-')
                        return Path.Combine(Dir, d + ".jsonl");
                }
            }
            catch { }
            return FileFor(DateTime.Now);
        }

        /// <summary>真正的磁盘写入（只在后台线程里跑）。</summary>
        private static void WriteNow(string json)
        {
            if (string.IsNullOrEmpty(json)) return;
            try
            {
                Directory.CreateDirectory(Dir);
                var path = FileForLine(json);
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > MaxFileBytes) return;
                File.AppendAllText(path, json + "\n", new UTF8Encoding(false));
            }
            catch { /* 日志写不进去不能影响点名 */ }
        }

        /// <summary>写一行（调用方已序列化好的 JSON）。入队即返回，不碰磁盘。</summary>
        public static void AppendLine(string json)
        {
            if (!Enabled || string.IsNullOrWhiteSpace(json)) return;
            json = json.Replace("\r", " ").Replace("\n", " ").Trim();
            if (json.Length == 0 || json[0] != '{') return;

            // 已经收尾（写线程退出）之后还来一条：直接写，否则它就永远留在队列里了。
            // 这种记录通常只有退出的最后一条，一两毫秒的同步写可以接受。
            if (_closing) { WriteNow(json); return; }

            EnsureWriter();
            lock (_qGate)
            {
                if (_pending.Count >= MaxPending)
                {
                    // 极端情况（磁盘卡死）下丢最老的，保留最新的现场
                    try { _pending.Dequeue(); } catch { }
                    _dropped++;
                }
                _pending.Enqueue(json);
                System.Threading.Monitor.Pulse(_qGate);
            }
        }

        /// <summary>
        /// 等队列排空（不清线程、不关写入口）。导出诊断日志前必须调一次，
        /// 否则刚发生的事可能还在队列里没落盘，导出来会"少了最后几条"。
        /// </summary>
        public static bool Flush(int waitMs = 300)
        {
            try
            {
                EnsureWriter();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < waitMs)
                {
                    lock (_qGate) { if (_pending.Count == 0 && _inflight == 0) return true; }
                    System.Threading.Thread.Sleep(5);
                }
                lock (_qGate) { return _pending.Count == 0 && _inflight == 0; }
            }
            catch { return false; }
        }

        /// <summary>
        /// 退出前把队列写完。返回 true = 已清空；false = 超时（还有没写完的）。
        /// 超时也不阻塞退出——日志再重要也不能让"关不掉"。
        /// </summary>
        public static bool Shutdown(int waitMs = 600)
        {
            try
            {
                Flush(waitMs);
                bool clean;
                lock (_qGate)
                {
                    clean = _pending.Count == 0 && _inflight == 0;
                    _closing = true;
                    System.Threading.Monitor.PulseAll(_qGate);
                }
                if (_dropped > 0) WriteNow("{\"time\":\"" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")
                    + "\",\"lvl\":\"WARN\",\"cat\":\"日志\",\"act\":\"队列溢出\",\"detail\":\"丢弃 "
                    + _dropped + " 条\"}");
                return clean;
            }
            catch { return false; }
        }

        /// <summary>清掉超过保留天数的日志文件（放后台，别占启动时间）。</summary>
        public static void PruneAsync()
        {
            try
            {
                System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { Prune(); } catch { }
                });
            }
            catch { Prune(); }
        }

        /// <summary>宿主侧的原生事件（启动 / 展开 / 收起 / 退出）走这里 = INFO。</summary>
        public static void Record(string cat, string act, string target, string detail, string result, string src)
        {
            Write(LogLevel.Info, cat, act, target, detail, result, src, null, null);
        }

        /// <summary>值得注意但不影响使用：被降级处理、兜底重建、能力缺失。</summary>
        public static void RecordWarn(string cat, string act, string target, string detail, string result, string src)
        {
            Write(LogLevel.Warn, cat, act, target, detail, result, src, null, null);
        }

        /// <summary>可复现的故障：抓屏失败、内核初始化失败、界面脚本报错。</summary>
        public static void RecordError(string cat, string act, string target, string detail, string result,
            string src, string stack = null)
        {
            Write(LogLevel.Error, cat, act, target, detail, result, src, stack, null);
        }

        /// <summary>
        /// 带异常堆栈的记录。堆栈整段进 stack 字段（换行转义成 \n），
        /// 导出诊断日志时还原成多行——排查问题时最需要的就是它。
        /// </summary>
        public static void RecordEx(string cat, string act, string target, string detail,
            string result, string src, Exception ex)
        {
            Write(LogLevel.Error, cat, act, target, detail, result, src, ex == null ? null : ex.ToString(), ex);
        }

        private static void Write(LogLevel lvl, string cat, string act, string target, string detail,
            string result, string src, string stack, Exception ex)
        {
            if (!Enabled || lvl < MinLevel) return;

            var now = DateTime.Now;
            var sb = new StringBuilder(320);

            // 出错前走过的路：先取，再把自己加进去——path 表示「到达这一步之前干了什么」
            string trail = TrailText();

            sb.Append('{');
            Field(sb, "time", now.ToString("yyyy-MM-dd HH:mm:ss.fff"), true);
            Field(sb, "day", now.ToString("yyyy-MM-dd"), false);
            sb.Append(",\"ts\":").Append(UnixMs(now));
            sb.Append(",\"seq\":").Append(System.Threading.Interlocked.Increment(ref _seq));
            Field(sb, "sess", SessionId, false);
            Field(sb, "lvl", LevelName(lvl), false);
            Field(sb, "cat", cat, false);
            Field(sb, "act", act, false);
            Field(sb, "target", target, false);
            Field(sb, "detail", Clamp(detail), false);
            Field(sb, "result", result, false);
            Field(sb, "src", src, false);
            Field(sb, "ver", Program.AppVersion, false);
            Field(sb, "build", Program.BuildStamp, false);
            if (lvl >= LogLevel.Warn && trail.Length > 0) Field(sb, "path", trail, false);
            if (!string.IsNullOrEmpty(stack)) Field(sb, "stack", Clamp(stack, 16000), false);
            else if (ex != null) Field(sb, "stack", Clamp(ex.ToString(), 16000), false);
            sb.Append('}');
            AppendLine(sb.ToString());

            lock (Gate)
            {
                Trail.Enqueue((cat ?? "") + "/" + (act ?? ""));
                while (Trail.Count > TrailSize) Trail.Dequeue();
            }
        }

        private static string LevelName(LogLevel l)
        {
            switch (l)
            {
                case LogLevel.Debug: return "DEBUG";
                case LogLevel.Warn: return "WARN";
                case LogLevel.Error: return "ERROR";
                default: return "INFO";
            }
        }

        private static string TrailText()
        {
            lock (Gate)
            {
                if (Trail.Count == 0) return "";
                var arr = Trail.ToArray();
                int from = Math.Max(0, arr.Length - TrailSize);
                var sb = new StringBuilder(arr.Length * 10);
                for (int i = from; i < arr.Length; i++)
                {
                    if (sb.Length > 0) sb.Append(" → ");
                    sb.Append(arr[i]);
                }
                return sb.ToString();
            }
        }

        /// <summary>
        /// 一行状态快照：窗口 / 小球 / 停靠 / 批注。写进 detail 里，
        /// 这样"球不见了"这类问题光看日志就能还原当时的状态。
        /// </summary>
        public static string Context()
        {
            try
            {
                var app = App.Instance;
                if (app == null) return "上下文=程序未初始化";

                var sb = new StringBuilder(200);
                var m = app.Main;
                sb.Append("窗口=");
                if (m == null || m.IsDisposed) sb.Append("无");
                else
                {
                    sb.Append(m.Visible ? "显示" : "隐藏");
                    sb.Append('(').Append(m.Left).Append(',').Append(m.Top).Append(' ')
                      .Append(m.Width).Append('x').Append(m.Height).Append(')');
                }

                sb.Append(" · 球=");
                var b = app.Ball;
                if (b == null) sb.Append("无");
                else if (b.IsDisposed) sb.Append("已释放");
                else
                {
                    sb.Append(b.Visible ? "显示" : "隐藏");
                    if (app.BallHidden) sb.Append("(半隐)");
                    var cr = b.CircleRect;
                    sb.Append('(').Append(cr.X).Append(',').Append(cr.Y).Append(')');
                }

                sb.Append(" · 停靠=").Append(app.BallDock == App.DockSide.None ? "自由" :
                    (app.BallDock == App.DockSide.Left ? "左" : "右"));
                sb.Append(" · 批注=").Append(app.InAnnotate ? "是" : "否");
                sb.Append(" · 比例=").Append(Metrics.Scale.ToString("0.##"));
                return sb.ToString();
            }
            catch { return "上下文=读取失败"; }
        }

        /// <summary>
        /// 配置快照：只写会影响行为的开关与数值，不写名单内容。
        /// 换电脑表现不一致时，第一件事就是对比两边的这一段。
        /// </summary>
        public static string ConfigSnapshot()
        {
            try
            {
                var app = App.Instance;
                var s = app == null ? null : app.State;
                if (s == null) return "配置=未加载";

                var sb = new StringBuilder(260);
                sb.Append("大屏=").Append(s.big ? "是" : "否")
                  .Append(" · 置顶=").Append(s.alwaysOnTop ? "是" : "否")
                  .Append(" · 吸附=").Append(s.snap ? "是" : "否")
                  .Append(" · 半隐=").Append(s.autoHide ? "是" : "否")
                  .Append(" · 开机自启=").Append(s.autoStart ? "是" : "否")
                  .Append(" · 不重复=").Append(s.noRepeat ? "是" : "否")
                  .Append(" · 多人默认=").Append(s.multi)
                  .Append(" · 声音=").Append(s.sound ? "开" : "关")
                  .Append(" · 音量=").Append(s.volume.ToString("0.##"))
                  .Append(" · 计时=").Append(s.timerPresetSec).Append("秒")
                  .Append(" · 界面比例=").Append(s.uiScale <= 0.01 ? "自动" : s.uiScale.ToString("0.##"))
                  .Append("（实际 ").Append(Metrics.Scale.ToString("0.##")).Append("）")
                  .Append(" · 名单=").Append(s.names == null ? 0 : s.names.Length).Append("人")
                  .Append(" · 分组=").Append(s.groups == null ? 0 : s.groups.Length).Append("个")
                  .Append(" · 已点=").Append(s.picked == null ? 0 : s.picked.Length)
                  .Append(" · 数据来源=").Append(AppState.LoadedFrom ?? "");
                return sb.ToString();
            }
            catch { return "配置=读取失败"; }
        }

        private static string Clamp(string s, int max = MaxFieldChars)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= max ? s : s.Substring(0, max) + "…(截断)";
        }

        private static long UnixMs(DateTime t)
        {
            return (long)(t.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }

        private static void Field(StringBuilder sb, string key, string val, bool first)
        {
            if (!first) sb.Append(',');
            sb.Append('"').Append(key).Append("\":\"").Append(Escape(val)).Append('"');
        }

        private static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length + 8);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': break;
                    default:
                        if (c < 0x20) sb.Append(' ');
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        // ---------------- 读取 / 清理 ----------------

        /// <summary>删除超过保留期的日志文件（不碰不是本程序命名的文件）。</summary>
        public static void Prune()
        {
            lock (Gate)
            {
                try
                {
                    if (!Directory.Exists(Dir)) return;
                    var cutoff = DateTime.Now.Date.AddDays(-(KeepDays - 1));
                    foreach (var f in Directory.GetFiles(Dir, "*.jsonl"))
                    {
                        DateTime d;
                        var name = Path.GetFileNameWithoutExtension(f);
                        if (!DateTime.TryParseExact(name, "yyyy-MM-dd",
                                System.Globalization.CultureInfo.InvariantCulture,
                                System.Globalization.DateTimeStyles.None, out d)) continue;
                        if (d.Date < cutoff)
                        {
                            try { File.Delete(f); } catch { }
                        }
                    }
                }
                catch { }
            }
        }

        /// <summary>
        /// 按日期从早到晚读出最近 days 天的全部记录行。
        /// 返回的每一行都是原始 JSON 文本，交给导出端解析、排序、聚合。
        /// </summary>
        public static List<string> ReadRecent(int days, out string from, out string to)
        {
            Flush(400);     // 日志在后台写：读之前先等队列落盘，否则会漏掉刚发生的几条
            if (days < 1) days = 1;
            var today = DateTime.Now.Date;
            var start = today.AddDays(-(days - 1));
            from = start.ToString("yyyy-MM-dd");
            to = today.ToString("yyyy-MM-dd");

            var lines = new List<string>();
            lock (Gate)
            {
                for (var d = start; d <= today; d = d.AddDays(1))
                {
                    var path = FileFor(d);
                    if (!File.Exists(path)) continue;
                    try
                    {
                        foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
                        {
                            var s = line.Trim();
                            if (s.Length > 1 && s[0] == '{') lines.Add(s);
                        }
                    }
                    catch { }
                }
            }
            return lines;
        }
    }
}
