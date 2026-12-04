using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace ClassPicker
{
    /// <summary>
    /// 课堂批注定时清理（5.8.2）：只保留最近 30 天的截图与 PDF。
    ///
    /// 规则：
    ///   · 只认根目录下名字严格是「yyyy年MM月dd日」的文件夹，别的一律不碰；
    ///   · 文件夹日期早于「今天 − 30 天」才删，正好 30 天的保留；
    ///   · 整包删除该日期文件夹（JPG、PDF、合并状态都在一起），一次到位，不留空壳；
    ///   · 符号链接 / 目录联接一律跳过，避免误删到别的盘；
    ///   · 删除失败只记日志并保留原样，绝不做"删一半"的补救。
    ///
    /// 触发：跟随跨天归档的定时器，每天最多跑一次（启动后 5 秒补跑一次）。
    /// </summary>
    internal static class AnnotateCleanup
    {
        /// <summary>保留天数（含今天）。</summary>
        public const int KeepDays = 30;

        private static readonly object Gate = new object();
        private static DateTime _lastDay = DateTime.MinValue;      // 最近一次「成功」清理的日期
        private static DateTime _lastTry = DateTime.MinValue;      // 最近一次尝试（含失败）
        private static string _lastText = "";
        private static DateTime _lastAt = DateTime.MinValue;

        public sealed class SweepResult
        {
            public bool Ok;
            public string Root = "";
            public DateTime Cutoff;
            public int Folders;
            public int Files;
            public long Bytes;
            public int Failed;
            public int Skipped;
            public string Error = "";
        }

        /// <summary>设置页显示的一句话状态。</summary>
        public static string StatusText
        {
            get { return _lastText; }
        }

        /// <summary>目录改了之后允许立刻在新目录上跑一轮。</summary>
        public static void Reset()
        {
            lock (Gate) { _lastDay = DateTime.MinValue; _lastTry = DateTime.MinValue; }
        }

        /// <summary>每天最多跑一次。由归档定时器调用（后台线程），内部自己加锁。</summary>
        public static void MaybeRun(AppState st, DateTime today)
        {
            if (st == null) return;
            lock (Gate)
            {
                // 今天已经成功清过一次 → 不再动
                if (_lastDay == today.Date) return;
                /* 5.8.4：失败也要留重试机会。
                   以前是「先把今天标记成已跑，再干活」——一旦这一轮失败
                   （文件被 WPS 占着、批注目录所在 U 盘还没插上），当天就再也不会重试，
                   30 天的规矩等于失效。现在只有成功才记日期，失败按 30 分钟退避重试。 */
                if (_lastTry != DateTime.MinValue &&
                    (DateTime.Now - _lastTry).TotalMinutes < 30) return;
                _lastTry = DateTime.Now;
            }

            SweepResult res = null;
            try { res = Sweep(st, today, true); }
            catch (Exception ex)
            {
                try
                {
                    Logger.Record("批注", "自动清理异常", "", ex.Message, "失败", "系统");
                }
                catch { }
            }
            if (res != null && res.Ok)
            {
                lock (Gate) { _lastDay = today.Date; }
            }
        }

        /// <summary>真正干活：扫一遍根目录，删掉过期日期文件夹。</summary>
        public static SweepResult Sweep(AppState st, DateTime today, bool writeLog)
        {
            var res = new SweepResult();
            res.Root = AnnotateStore.ResolveRoot(st);
            res.Cutoff = today.Date.AddDays(-KeepDays);

            string root = res.Root;
            try
            {
                if (!Directory.Exists(root)) { res.Ok = true; return res; }
            }
            catch (Exception ex)
            {
                res.Error = AnnotateStore.Explain(ex);
                SetText("最近清理失败：" + res.Error);
                return res;
            }

            string[] dirs;
            try { dirs = Directory.GetDirectories(root); }
            catch (Exception ex)
            {
                res.Error = AnnotateStore.Explain(ex);
                SetText("最近清理失败：" + res.Error);
                if (writeLog)
                {
                    try
                    {
                        Logger.Record("批注", "自动清理失败", root, res.Error, "失败", "系统");
                    }
                    catch { }
                }
                return res;
            }

            foreach (var dir in dirs)
            {
                DateTime dt;
                string name = Path.GetFileName(dir);
                if (!DateTime.TryParseExact(name, "yyyy年MM月dd日",
                        CultureInfo.GetCultureInfo("zh-CN"), DateTimeStyles.None, out dt)) continue;
                if (dt.Date >= res.Cutoff) continue;      // 30 天内，保留

                // 目录联接 / 符号链接：删它可能连带删掉别的盘上的东西，直接跳过
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                    {
                        res.Skipped++;
                        continue;
                    }
                }
                catch { }

                int files = 0;
                long bytes = 0;
                try
                {
                    foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        files++;
                        try { bytes += new FileInfo(f).Length; } catch { }
                    }

                    Directory.Delete(dir, true);
                    res.Folders++;
                    res.Files += files;
                    res.Bytes += bytes;
                }
                catch (Exception ex)
                {
                    res.Failed++;
                    if (writeLog)
                    {
                        try
                        {
                            Logger.Record("批注", "删除过期批注失败", name,
                                AnnotateStore.Explain(ex) + " · 原文件已保留", "失败", "系统");
                        }
                        catch { }
                    }
                }
            }

            res.Ok = res.Failed == 0;
            SetText(Summarize(res));

            if (writeLog && (res.Folders > 0 || res.Failed > 0))
            {
                try
                {
                    string detail = res.Folders + " 个日期文件夹 / " + res.Files + " 个文件 / " +
                                    Mb(res.Bytes) + "，清理线 " + res.Cutoff.ToString("yyyy-MM-dd");
                    if (res.Failed > 0) detail += " · " + res.Failed + " 个删除失败（已保留）";
                    if (res.Skipped > 0) detail += " · 跳过 " + res.Skipped + " 个链接目录";
                    Logger.Record("批注", "自动清理", root, detail, res.Failed > 0 ? "部分失败" : "成功", "系统");
                }
                catch { }
            }

            // 合并状态里已经不存在的日期，顺手清掉，别让清单越存越长
            if (res.Folders > 0)
            {
                try { AnnotateArchive.PruneManifest(res.Cutoff); } catch { }
            }

            return res;
        }

        private static void SetText(string text)
        {
            _lastText = text ?? "";
            _lastAt = DateTime.Now;
        }

        private static string Summarize(SweepResult r)
        {
            string when = DateTime.Now.ToString("MM-dd HH:mm");
            if (r.Failed > 0)
                return "最近清理（" + when + "）：删除 " + r.Folders + " 个文件夹，" + r.Failed + " 个失败（已保留）";
            if (r.Folders == 0)
                return "最近清理（" + when + "）：没有超过 " + KeepDays + " 天的文件";
            return "最近清理（" + when + "）：删除 " + r.Folders + " 个日期文件夹 · " +
                   r.Files + " 个文件 · " + Mb(r.Bytes);
        }

        private static string Mb(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024L * 1024L) return (bytes / 1024.0).ToString("0.#") + " KB";
            if (bytes < 1024L * 1024L * 1024L) return (bytes / 1024.0 / 1024.0).ToString("0.#") + " MB";
            return (bytes / 1024.0 / 1024.0 / 1024.0).ToString("0.##") + " GB";
        }
    }
}
