using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace ClassPicker
{
    /// <summary>
    /// 跨天归档（5.8.2）：进入新的一天后，把过去日期文件夹里的批注 JPG 合并成一个 PDF，
    /// 放在同一个日期文件夹里。
    ///
    /// 约束：
    ///   · 空文件夹不生成任何文件；
    ///   · 合并失败绝不动原图，状态写进「课堂批注-合并状态.json」并落日志；
    ///   · PDF 先写临时文件再替换，避免断电/占用留下半截文件；
    ///   · 已合并过且没有新增图片的文件夹直接跳过，不重复劳动。
    ///
    /// PDF 由内置的最小写入器生成：直接嵌入 JPEG 原始字节（DCTDecode），
    /// 不引第三方库，也不重新编码图片，画质与原图完全一致。
    /// </summary>
    internal static class AnnotateArchive
    {
        private static readonly object Gate = new object();
        private static Timer _timer;
        private static DateTime _lastDay = DateTime.MinValue;
        private static AppState _state;
        private static string _summary = "";

        /// <summary>合并失败的提示回调（由 App 接到页面 toast）。</summary>
        public static Action<string> Notify;

        public static string Summary
        {
            get { return _summary; }
        }

        public static void Start(AppState state)
        {
            lock (Gate)
            {
                _state = state;
                _lastDay = DateTime.Today;
                if (_timer != null) return;
                // 启动 5 秒后补做一次（软件可能整夜没开），之后每 10 分钟看一眼日期
                _timer = new Timer(_ => Tick(), null, 5000, 10 * 60 * 1000);
            }
        }

        private static void Tick()
        {
            if (!Monitor.TryEnter(Gate)) return;   // 上一轮还没做完，直接跳过这一轮
            try
            {
                DateTime today = DateTime.Today;
                _lastDay = today;

                // 先清理、再合并：超过 30 天的文件夹不必再花时间做 PDF，反正整包都要删
                try { AnnotateCleanup.MaybeRun(_state, today); }
                catch (Exception ex)
                {
                    try { Logger.Record("批注", "自动清理异常", "", ex.Message, "失败", "系统"); } catch { }
                }

                MergePast(today);
            }
            catch (Exception ex)
            {
                try { Logger.Record("批注", "跨天合并异常", "", ex.Message, "失败", "系统"); } catch { }
            }
            finally
            {
                Monitor.Exit(Gate);
            }
        }

        /// <summary>手动触发一次（保存完批注后调用，跨零点时不必等定时器）。</summary>
        public static void Nudge()
        {
            try { ThreadPool.QueueUserWorkItem(_ => Tick()); } catch { }
        }

        /// <summary>同步跑一轮（自测与"立即合并"用；正常路径都走后台）。</summary>
        internal static void RunNow()
        {
            Tick();
        }

        private static void MergePast(DateTime today)
        {
            if (_state == null) return;
            string root = AnnotateStore.ResolveRoot(_state);
            if (!Directory.Exists(root)) return;

            string[] dirs;
            try { dirs = Directory.GetDirectories(root); }
            catch (Exception ex)
            {
                SetSummary("无法读取批注目录：" + AnnotateStore.Explain(ex));
                return;
            }

            var dates = new List<KeyValuePair<DateTime, string>>();
            foreach (var d in dirs)
            {
                DateTime dt;
                if (!DateTime.TryParseExact(Path.GetFileName(d), "yyyy年MM月dd日",
                        CultureInfo.GetCultureInfo("zh-CN"), DateTimeStyles.None, out dt)) continue;
                if (dt.Date >= today.Date) continue;      // 今天的不合并
                dates.Add(new KeyValuePair<DateTime, string>(dt.Date, d));
            }
            dates.Sort((a, b) => a.Key.CompareTo(b.Key));

            foreach (var kv in dates)
            {
                try { MergeOne(kv.Value, kv.Key); }
                catch (Exception ex)
                {
                    RecordFail(kv.Key, ex.Message);
                    try
                    {
                        Logger.Record("批注", "合并 PDF 失败", AnnotateStore.DateFolderName(kv.Key),
                            ex.Message + " · 原图已保留", "失败", "系统");
                    }
                    catch { }
                    SetSummary(AnnotateStore.DateFolderName(kv.Key) + " 合并失败，原图已保留");
                }
            }
        }

        private static void MergeOne(string dir, DateTime date)
        {
            var files = new List<string>();
            try
            {
                files.AddRange(Directory.GetFiles(dir, "*.jpg"));
                files.AddRange(Directory.GetFiles(dir, "*.jpeg"));
                files.AddRange(Directory.GetFiles(dir, "*.png"));
            }
            catch (Exception ex)
            {
                RecordFail(date, "无法读取图片：" + ex.Message);
                return;
            }
            files.Sort(StringComparer.OrdinalIgnoreCase);

            if (files.Count == 0)
            {
                // 空文件夹：跳过，不产生 PDF，也不写失败状态
                return;
            }

            string pdf = Path.Combine(dir, AnnotateStore.PdfFileName(date));
            DateTime newest = DateTime.MinValue;
            foreach (var f in files)
            {
                try
                {
                    var t = File.GetLastWriteTimeUtc(f);
                    if (t > newest) newest = t;
                }
                catch { }
            }

            // 已经合并过且 PDF 比所有原图都新 → 跳过（重启、定时器重复触发都不会重做）
            try
            {
                if (File.Exists(pdf) && File.GetLastWriteTimeUtc(pdf) >= newest) return;
            }
            catch { }

            var imgs = new List<PdfImage>();
            try
            {
                foreach (var f in files)
                {
                    var im = LoadJpeg(f);
                    if (im != null) imgs.Add(im);
                }
                if (imgs.Count == 0) return;

                byte[] data = MiniPdf.Build(imgs);
                string tmp = pdf + ".tmp";
                File.WriteAllBytes(tmp, data);

                // 校验：确实是 PDF 再替换，避免把半截文件当成品
                var head = new byte[5];
                using (var fs = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.Read))
                    fs.Read(head, 0, 5);
                if (head[0] != (byte)'%' || head[1] != (byte)'P' || head[2] != (byte)'D' || head[3] != (byte)'F')
                    throw new InvalidDataException("生成的 PDF 头部校验失败");

                try
                {
                    if (File.Exists(pdf)) File.Replace(tmp, pdf, null);
                    else File.Move(tmp, pdf);
                }
                catch
                {
                    // Replace 被占用时退一步：覆盖拷贝（原 PDF 也是可重建的，不心疼）
                    File.Copy(tmp, pdf, true);
                    try { File.Delete(tmp); } catch { }
                }

                RecordOk(date, pdf, imgs.Count);
                SetSummary(AnnotateStore.DateFolderName(date) + " · " + imgs.Count + " 张已合并");
                try
                {
                    Logger.Record("批注", "合并 PDF 完成", AnnotateStore.DateFolderName(date),
                        imgs.Count + " 张 → " + pdf, "成功", "系统");
                }
                catch { }
            }
            catch (Exception ex)
            {
                // 失败：删掉临时文件，原图一张不动
                try { if (File.Exists(pdf + ".tmp")) File.Delete(pdf + ".tmp"); } catch { }
                RecordFail(date, AnnotateStore.Explain(ex));
                SetSummary(AnnotateStore.DateFolderName(date) + " 合并失败，原图已保留");
                var n = Notify;
                if (n != null)
                {
                    try { n("批注 PDF 合并失败，原图已保留：" + AnnotateStore.Explain(ex)); } catch { }
                }
                try
                {
                    Logger.Record("批注", "合并 PDF 失败", AnnotateStore.DateFolderName(date),
                        AnnotateStore.Explain(ex) + " · 原图 " + files.Count + " 张已保留", "失败", "系统");
                }
                catch { }
            }
        }

        /// <summary>读成 JPEG 字节。PNG 等其它格式先转成 JPEG（内存里转，不落盘）。</summary>
        private static PdfImage LoadJpeg(string path)
        {
            int w, h;
            using (var img = Image.FromFile(path))
            {
                w = img.Width;
                h = img.Height;
            }
            byte[] raw;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext == ".jpg" || ext == ".jpeg")
            {
                raw = File.ReadAllBytes(path);
            }
            else
            {
                using (var img = Image.FromFile(path))
                using (var ms = new MemoryStream())
                {
                    img.Save(ms, ImageFormat.Jpeg);
                    raw = ms.ToArray();
                }
            }
            if (raw == null || raw.Length < 4) return null;
            return new PdfImage { Data = raw, W = w, H = h };
        }

        // ---------------- 状态文件 ----------------

        public sealed class MergeRecord
        {
            public string date { get; set; }
            public string pdf { get; set; }
            public int images { get; set; }
            public bool ok { get; set; }
            public string msg { get; set; }
            public string at { get; set; }
        }

        public sealed class MergeManifest
        {
            public string updated { get; set; }
            public List<MergeRecord> items { get; set; }
            public MergeManifest() { items = new List<MergeRecord>(); }
        }

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly object FileGate = new object();

        private static string ManifestPath
        {
            get
            {
                string root = AnnotateStore.ResolveRoot(_state);
                return Path.Combine(root, AnnotateStore.MergeStateFile);
            }
        }

        /// <summary>清掉合并状态里已经过期（对应日期文件夹已被清理）的记录。</summary>
        internal static void PruneManifest(DateTime cutoff)
        {
            lock (FileGate)
            {
                try
                {
                    string p = ManifestPath;
                    if (!File.Exists(p)) return;

                    var m = ReadManifest();
                    int before = m.items.Count;
                    m.items.RemoveAll(x =>
                    {
                        if (x == null) return true;
                        DateTime dt;
                        if (!DateTime.TryParseExact(x.date, "yyyy年MM月dd日",
                                CultureInfo.GetCultureInfo("zh-CN"), DateTimeStyles.None, out dt)) return false;
                        return dt.Date < cutoff;
                    });
                    if (m.items.Count == before) return;

                    m.updated = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    string tmp = p + ".tmp";
                    File.WriteAllText(tmp, Json.Serialize(m), new UTF8Encoding(false));
                    if (File.Exists(p)) File.Replace(tmp, p, null);
                    else File.Move(tmp, p);

                    _descAt = DateTime.MinValue;
                }
                catch { }
            }
        }

        private static MergeManifest ReadManifest()
        {
            try
            {
                string p = ManifestPath;
                if (!File.Exists(p)) return new MergeManifest();
                var m = Json.Deserialize<MergeManifest>(File.ReadAllText(p, Encoding.UTF8));
                if (m == null) return new MergeManifest();
                if (m.items == null) m.items = new List<MergeRecord>();
                return m;
            }
            catch { return new MergeManifest(); }
        }

        private static void RecordOk(DateTime date, string pdf, int count)
        {
            WriteRecord(new MergeRecord
            {
                date = AnnotateStore.DateFolderName(date),
                pdf = Path.GetFileName(pdf),
                images = count,
                ok = true,
                msg = "",
                at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            });
        }

        private static void RecordFail(DateTime date, string msg)
        {
            WriteRecord(new MergeRecord
            {
                date = AnnotateStore.DateFolderName(date),
                pdf = "",
                images = 0,
                ok = false,
                msg = msg ?? "",
                at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            });
        }

        private static void WriteRecord(MergeRecord rec)
        {
            lock (FileGate)
            {
                try
                {
                    var root = AnnotateStore.ResolveRoot(_state);
                    if (!Directory.Exists(root)) return;
                    var m = ReadManifest();
                    m.items.RemoveAll(x => x != null && x.date == rec.date);
                    m.items.Add(rec);
                    while (m.items.Count > 40) m.items.RemoveAt(0);
                    m.updated = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

                    string p = ManifestPath;
                    string tmp = p + ".tmp";
                    File.WriteAllText(tmp, Json.Serialize(m), new UTF8Encoding(false));
                    if (File.Exists(p)) File.Replace(tmp, p, null);
                    else File.Move(tmp, p);

                    _descAt = DateTime.MinValue;      // 有新结果，下次设置同步立刻重新读
                    if (rec.ok)
                        _summary = rec.date + " · " + rec.images + " 张已合并";
                    else
                        _summary = rec.date + " 合并失败：" + rec.msg;
                }
                catch { }
            }
        }

        private static void SetSummary(string s)
        {
            _summary = s ?? "";
        }

        private static string _descCache = "";
        private static DateTime _descAt = DateTime.MinValue;

        /// <summary>设置页展示的一句话状态：最近一次成功/失败。</summary>
        public static string DescribeForSettings(AppState st)
        {
            try
            {
                _state = st;
                // 设置同步比较频繁，缓存 5 秒，避免每次 sync 都去读一遍磁盘（网络路径尤其慢）
                if (_descCache.Length > 0 && (DateTime.Now - _descAt).TotalSeconds < 5) return _descCache;

                var m = ReadManifest();
                string text;
                if (m.items == null || m.items.Count == 0)
                    text = "还没有跨天合并记录";
                else
                {
                    var last = m.items[m.items.Count - 1];
                    text = last.ok
                        ? "最近合并：" + last.date + " · " + last.images + " 张 · 成功"
                        : "最近合并失败：" + last.date + " · " + (last.msg ?? "未知原因") + "（原图已保留）";
                }
                _descCache = text;
                _descAt = DateTime.Now;
                return text;
            }
            catch { return ""; }
        }
    }

    /// <summary>一张待嵌入 PDF 的图片（JPEG 原始字节 + 像素尺寸）。</summary>
    internal sealed class PdfImage
    {
        public byte[] Data;
        public int W;
        public int H;
    }

    /// <summary>
    /// 最小 PDF 写入器：每张 JPEG 一页，图片原始字节直接嵌入（DCTDecode）。
    /// 只依赖内存流，不写磁盘中间文件；结构固定，便于逐字节核对。
    /// </summary>
    internal static class MiniPdf
    {
        public static byte[] Build(List<PdfImage> imgs)
        {
            var ms = new MemoryStream(1024 * 64);
            var enc = Encoding.GetEncoding(28591);   // Latin-1：PDF 结构只用单字节
            // 对象编号：1 目录，2 页树，之后每页 3 个（页 / 内容流 / 图片）
            int n = imgs.Count;
            var offsets = new long[2 + n * 3];

            Action<string> w = s =>
            {
                var b = enc.GetBytes(s);
                ms.Write(b, 0, b.Length);
            };
            Action<int, string, byte[]> obj = (id, dict, stream) =>
            {
                offsets[id - 1] = ms.Position;
                w(id.ToString(CultureInfo.InvariantCulture) + " 0 obj\n");
                w(dict);
                if (stream != null)
                {
                    w("\nstream\n");
                    ms.Write(stream, 0, stream.Length);
                    w("\nendstream");
                }
                w("\nendobj\n");
            };

            w("%PDF-1.4\n");
            ms.Write(new byte[] { 0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A }, 0, 6);

            var kids = new StringBuilder();
            for (int i = 0; i < n; i++) kids.Append((3 + i * 3).ToString(CultureInfo.InvariantCulture)).Append(" 0 R ");
            obj(1, "<< /Type /Catalog /Pages 2 0 R >>", null);
            obj(2, "<< /Type /Pages /Kids [" + kids.ToString().Trim() + "] /Count " + n + " >>", null);

            for (int i = 0; i < n; i++)
            {
                int pageId = 3 + i * 3;
                int contId = pageId + 1;
                int imgId = pageId + 2;
                var im = imgs[i];
                double pw = Math.Round(im.W * 0.75, 2);   // 96dpi 像素 → 72dpi 点
                double ph = Math.Round(im.H * 0.75, 2);

                string page = "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 "
                    + pw.ToString("0.##", CultureInfo.InvariantCulture) + " "
                    + ph.ToString("0.##", CultureInfo.InvariantCulture)
                    + "] /Resources << /XObject << /Im0 " + imgId
                    + " 0 R >> >> /Contents " + contId + " 0 R >>";
                obj(pageId, page, null);

                string content = "q\n"
                    + pw.ToString("0.##", CultureInfo.InvariantCulture) + " 0 0 "
                    + ph.ToString("0.##", CultureInfo.InvariantCulture) + " 0 0 cm\n/Im0 Do\nQ\n";
                obj(contId, "<< /Length " + enc.GetByteCount(content) + " >>", enc.GetBytes(content));

                string imgDict = "<< /Type /XObject /Subtype /Image /Width " + im.W
                    + " /Height " + im.H
                    + " /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length "
                    + im.Data.Length + " >>";
                obj(imgId, imgDict, im.Data);
            }

            long xref = ms.Position;
            int total = 2 + n * 3;
            w("xref\n0 " + (total + 1) + "\n");
            w("0000000000 65535 f \n");
            for (int i = 0; i < total; i++)
                w(offsets[i].ToString("0000000000", CultureInfo.InvariantCulture) + " 00000 n \n");
            w("trailer\n<< /Size " + (total + 1) + " /Root 1 0 R >>\nstartxref\n"
                + xref.ToString(CultureInfo.InvariantCulture) + "\n%%EOF\n");

            return ms.ToArray();
        }
    }
}
