using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;

namespace ClassPicker
{
    /// <summary>
    /// 课堂批注文件的落盘规则（5.8.2）。
    ///
    /// 目录约定：
    ///   根目录（可在设置里改，默认「图片\课堂批注」）
    ///     └─ 2026年12月02日
    ///          ├─ 课堂批注2026年12月02日09时15分.jpg
    ///          └─ 课堂批注-2026年12月02日.pdf   （跨天后自动合并）
    ///
    /// 命名是硬要求：老师要按文件名就能在资源管理器里按时间排序、按日期找课。
    /// 同一分钟开第二次批注会撞名，这里保留原图并追加「（2）」，绝不覆盖已有文件。
    /// </summary>
    internal static class AnnotateStore
    {
        public const string FolderPrefix = "课堂批注";
        public const string PdfPrefix = "课堂批注-";
        public const string MergeStateFile = "课堂批注-合并状态.json";

        /// <summary>默认根目录：图片库下的「课堂批注」；图片库不可用时退回「文档」。</summary>
        public static string DefaultRoot
        {
            get
            {
                string pics = "";
                try { pics = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures); } catch { }
                if (string.IsNullOrWhiteSpace(pics))
                {
                    try { pics = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments); } catch { }
                }
                if (string.IsNullOrWhiteSpace(pics)) pics = AppState.Dir;
                return Path.Combine(pics, FolderPrefix);
            }
        }

        /// <summary>
        /// 取出真正要用的根目录。设置项非法（相对路径、非法字符、空）时一律回退默认值，
        /// 绝不让一个坏路径把批注保存彻底弄挂。
        /// </summary>
        public static string ResolveRoot(AppState st)
        {
            string raw = st == null ? null : st.annotateRoot;
            if (string.IsNullOrWhiteSpace(raw)) return DefaultRoot;
            try
            {
                raw = raw.Trim().Trim('"');
                if (raw.Length == 0) return DefaultRoot;
                if (raw.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return DefaultRoot;
                if (!Path.IsPathRooted(raw)) return DefaultRoot;
                // 只做字符串规范化：目录还不存在也允许，保存时再创建
                string full = Path.GetFullPath(raw);
                /* 盘根不能 TrimEnd('\\')：'D:\' 去掉后变成 'D:'，
                   那是「D 盘当前目录」的相对路径，拼出来的日期文件夹会落到
                   意想不到的地方（取决于 D 盘的当前目录）。只有非根目录才去尾斜杠。 */
                string rootOf = Path.GetPathRoot(full);
                if (!string.IsNullOrEmpty(rootOf) &&
                    string.Equals(rootOf, full, StringComparison.OrdinalIgnoreCase))
                    return rootOf;
                return full.TrimEnd('\\');
            }
            catch { return DefaultRoot; }
        }

        public static string DateFolderName(DateTime t)
        {
            return t.ToString("yyyy年MM月dd日");
        }

        public static string ShotFileName(DateTime t)
        {
            return FolderPrefix + t.ToString("yyyy年MM月dd日HH时mm分") + ".jpg";
        }

        public static string PdfFileName(DateTime t)
        {
            return PdfPrefix + t.ToString("yyyy年MM月dd日") + ".pdf";
        }

        public sealed class SaveResult
        {
            public bool Ok;
            public string Path = "";
            public string Error = "";
            public bool Renamed;      // 同一分钟撞名，加了序号
            public string Root = "";
        }

        /// <summary>把合成好的画面保存为 JPG。调用方负责传入「底图 + 笔迹 + 移动过的图块」。</summary>
        public static SaveResult SaveSession(Bitmap bmp, DateTime now, AppState st)
        {
            var res = new SaveResult();
            if (bmp == null) { res.Error = "画面为空"; return res; }

            string root = ResolveRoot(st);
            res.Root = root;
            string dir = Path.Combine(root, DateFolderName(now));

            try
            {
                if (File.Exists(root))
                {
                    res.Error = "储存位置是一个文件，不是文件夹：" + root;
                    return res;
                }
                Directory.CreateDirectory(root);
                Directory.CreateDirectory(dir);
            }
            catch (UnauthorizedAccessException)
            {
                res.Error = "没有写入权限：" + root;
                return res;
            }
            catch (IOException ex)
            {
                res.Error = "无法创建目录：" + ex.Message;
                return res;
            }
            catch (Exception ex)
            {
                res.Error = "无法创建目录：" + ex.Message;
                return res;
            }

            string baseName = Path.GetFileNameWithoutExtension(ShotFileName(now));
            for (int n = 1; n <= 99; n++)
            {
                string name = n == 1 ? baseName + ".jpg" : baseName + "（" + n + "）.jpg";
                string path = Path.Combine(dir, name);
                FileStream fs = null;
                try
                {
                    fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                }
                catch (IOException)
                {
                    // 撞名（或同刻另一个进程刚建了同名文件）：换下一个序号，绝不覆盖
                    if (File.Exists(path)) { res.Renamed = n > 1; continue; }
                    res.Error = "文件被占用，暂时无法保存";
                    return res;
                }
                catch (UnauthorizedAccessException)
                {
                    res.Error = "没有写入权限：" + dir;
                    return res;
                }
                catch (Exception ex)
                {
                    res.Error = "无法创建文件：" + ex.Message;
                    return res;
                }

                try
                {
                    using (fs)
                    {
                        WriteJpeg(bmp, fs, 92L);
                    }
                    res.Ok = true;
                    res.Path = path;
                    res.Renamed = n > 1;
                    return res;
                }
                catch (Exception ex)
                {
                    try { if (File.Exists(path)) File.Delete(path); } catch { }
                    res.Error = "写入图片失败：" + ex.Message;
                    return res;
                }
            }

            res.Error = "同一分钟内同名文件过多，未保存";
            return res;
        }

        private static void WriteJpeg(Bitmap bmp, Stream stream, long quality)
        {
            var codec = FindJpegCodec();
            if (codec == null)
            {
                bmp.Save(stream, ImageFormat.Jpeg);
                return;
            }
            using (var ps = new EncoderParameters(1))
            using (var p = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality))
            {
                ps.Param[0] = p;
                bmp.Save(stream, codec, ps);
            }
        }

        private static ImageCodecInfo FindJpegCodec()
        {
            try
            {
                foreach (var c in ImageCodecInfo.GetImageEncoders())
                    if (string.Equals(c.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase)) return c;
            }
            catch { }
            return null;
        }

        /// <summary>给界面/日志用的一句话错误说明（把常见异常翻译成人话）。</summary>
        public static string Explain(Exception ex)
        {
            if (ex == null) return "";
            if (ex is UnauthorizedAccessException) return "没有写入权限，请换一个位置或在系统里授权";
            if (ex is DirectoryNotFoundException) return "目录不存在且无法创建";
            if (ex is PathTooLongException) return "路径太长";
            if (ex is IOException) return "磁盘或文件被占用：" + ex.Message;
            return ex.Message;
        }

        /// <summary>在资源管理器里定位文件/文件夹（失败返回 false，由调用方给提示）。</summary>
        public static bool Reveal(string path, bool folder)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return false;
                if (folder)
                {
                    Directory.CreateDirectory(path);
                    System.Diagnostics.Process.Start("explorer.exe", "\"" + path + "\"");
                }
                else
                {
                    if (!File.Exists(path)) return false;
                    System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + path + "\"");
                }
                return true;
            }
            catch { return false; }
        }

        public static string SummaryForLog(string root)
        {
            var sb = new StringBuilder();
            sb.Append("根目录 ").Append(root);
            try
            {
                if (Directory.Exists(root))
                {
                    int n = Directory.GetDirectories(root).Length;
                    sb.Append(" · 已有 ").Append(n).Append(" 个日期文件夹");
                }
            }
            catch { }
            return sb.ToString();
        }
    }
}
