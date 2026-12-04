using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace ClassPicker
{
    /// <summary>仓库里 version.json 的内容。</summary>
    internal sealed class UpdateInfo
    {
        public string version { get; set; }
        public string url { get; set; }
        public string sha256 { get; set; }
        public string notes { get; set; }
        public string minVersion { get; set; }
    }

    /// <summary>
    /// 检查更新：读 GitHub 仓库根目录的 version.json，比对版本，必要时下载安装包。
    ///
    /// 为什么不用"服务器"：GitHub 的仓库 + 发行版本来就是静态文件托管，
    /// 一个 GET 就能拿到最新版本号和下载地址，不需要任何后端、数据库或定时任务。
    /// 代价只有一个——仓库必须是公开的（私有仓库的 raw 链接要 token，token 不能内置到客户端）。
    ///
    /// 三条硬约束（都是踩过的坑）：
    ///   1) .NET Framework 4.8 默认可能走 TLS 1.0，连 GitHub 直接失败，必须显式开 TLS 1.2；
    ///   2) 教室网络经常限外网，所有请求必须短超时、失败静默，绝不弹错误框；
    ///   3) 只发一个 GET，不带任何名单、机器名、IP 之外的标识；设置里可以关。
    /// </summary>
    internal static class Updater
    {
        /// <summary>仓库名固定，用户只需要填自己的 GitHub 用户名。</summary>
        public const string Repo = "classroom-toolbox";

        /// <summary>version.json 所在分支（GitHub 新建仓库默认 main）。</summary>
        public const string Branch = "main";

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        static Updater()
        {
            // 不开 TLS 1.2 的话，.NET Framework 4.8 在部分机器上会用 TLS 1.0 握手，GitHub 直接断开
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch { }
        }

        /// <summary>
        /// 依次尝试的地址。jsDelivr 放第一位是有原因的：
        /// 国内直连 raw.githubusercontent.com 十次有八次超时，而 jsDelivr 有国内节点。
        /// jsDelivr 对文件有缓存（发版后可能延迟几小时才刷新），所以 raw 兜底——
        /// 一旦 jsDelivr 返回的不是合法 JSON，就再问一次 GitHub 原始地址。
        /// </summary>
        public static string[] FeedUrls(string owner)
        {
            string o = Uri.EscapeDataString(owner.Trim());
            return new[]
            {
                "https://cdn.jsdelivr.net/gh/" + o + "/" + Repo + "@" + Branch + "/version.json",
                "https://raw.githubusercontent.com/" + o + "/" + Repo + "/" + Branch + "/version.json"
            };
        }

        /// <summary>主用地址（自测与日志用）。</summary>
        public static string FeedUrl(string owner) { return FeedUrls(owner)[0]; }

        /// <summary>下载安装包时用的文件名（英文，避免 URL 编码问题）。</summary>
        public static string InstallerName(string version)
        {
            return "ClassroomToolbox-Setup-" + version + ".exe";
        }

        /// <summary>
        /// 同步检查（调用方放在后台线程）。失败返回 null，err 里是给人看的一句话。
        /// </summary>
        public static UpdateInfo Check(string owner, string currentVersion, int timeoutMs, out string err)
        {
            err = null;
            if (string.IsNullOrWhiteSpace(owner)) { err = "还没有填写更新源"; return null; }

            string body = null;
            string lastErr = null;
            foreach (string u in FeedUrls(owner))
            {
                try
                {
                    string t = Get(u, timeoutMs);
                    // jsDelivr 没收录时会返回一段 HTML/纯文本，不是 JSON：这时落到下一个源
                    if (!string.IsNullOrWhiteSpace(t) && t.TrimStart().StartsWith("{"))
                    {
                        body = t;
                        break;
                    }
                    lastErr = "返回的不是 version.json";
                }
                catch (WebException we) { lastErr = Describe(we); }
                catch (Exception ex) { lastErr = ex.Message; }
            }
            if (body == null)
            {
                err = lastErr ?? "连不上 GitHub";
                return null;
            }

            UpdateInfo info;
            try { info = Json.Deserialize<UpdateInfo>(body); }
            catch { err = "version.json 格式不对"; return null; }

            if (info == null || string.IsNullOrWhiteSpace(info.version)) { err = "version.json 里没有版本号"; return null; }

            // 最低可升级版本：跨大版本（改过数据结构）时不允许直接跳
            if (!string.IsNullOrWhiteSpace(info.minVersion))
            {
                Version need, cur;
                if (Parse(info.minVersion, out need) && Parse(currentVersion, out cur) && cur < need)
                {
                    err = "这次更新需要先升到 " + info.minVersion;
                    return null;
                }
            }

            return info;
        }

        /// <summary>版本号比较：a &gt; b 返回 1，相等 0，小于 -1；解析失败按"不大于"处理。</summary>
        public static int Compare(string a, string b)
        {
            Version va, vb;
            if (!Parse(a, out va) || !Parse(b, out vb)) return 0;
            return va.CompareTo(vb);
        }

        private static bool Parse(string s, out Version v)
        {
            v = null;
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim().TrimStart('v', 'V');
            // 只取前三段，多余的点段（如 5.10.6.0-beta）忽略，避免 Version 解析失败
            var parts = s.Split('.');
            if (parts.Length > 3) s = parts[0] + "." + parts[1] + "." + parts[2];
            try { v = new Version(s); return true; } catch { return false; }
        }

        private static string Get(string url, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.UserAgent = "ClassroomToolbox/" + Program.AppVersion;
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            req.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);

            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var stream = resp.GetResponseStream())
            using (var sr = new StreamReader(stream, Encoding.UTF8))
                return sr.ReadToEnd();
        }

        private static string Describe(WebException we)
        {
            if (we.Status == WebExceptionStatus.Timeout) return "连接超时";
            if (we.Status == WebExceptionStatus.NameResolutionFailure) return "域名解析失败";
            if (we.Status == WebExceptionStatus.ConnectFailure) return "连不上 GitHub";

            var resp = we.Response as HttpWebResponse;
            if (resp != null)
            {
                int code = (int)resp.StatusCode;
                if (code == 404) return "version.json 不存在（检查用户名或分支）";
                if (code == 403) return "访问被拒绝（仓库可能是私有的）";
                return "HTTP " + code;
            }
            return we.Message;
        }

        /// <summary>
        /// 下载安装包到临时目录，校验 SHA256（version.json 里给了才校验）。
        /// 返回下载到的完整路径；失败返回 null。
        /// </summary>
        public static string Download(UpdateInfo info, int timeoutMs, Action<long, long> progress, out string err)
        {
            err = null;
            if (info == null || string.IsNullOrWhiteSpace(info.url)) { err = "没有下载地址"; return null; }

            string dir = Path.Combine(Path.GetTempPath(), "ClassroomToolbox");
            try { Directory.CreateDirectory(dir); } catch { }

            string name = InstallerName(info.version);
            string dest = Path.Combine(dir, name);
            string part = dest + ".part";

            try
            {
                var req = (HttpWebRequest)WebRequest.Create(info.url);
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.UserAgent = "ClassroomToolbox/" + Program.AppVersion;
                req.AllowAutoRedirect = true;

                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var src = resp.GetResponseStream())
                using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    long total = resp.ContentLength;
                    long got = 0;
                    var buf = new byte[64 * 1024];
                    int n;
                    while ((n = src.Read(buf, 0, buf.Length)) > 0)
                    {
                        fs.Write(buf, 0, n);
                        got += n;
                        if (progress != null) { try { progress(got, total); } catch { } }
                    }
                }

                if (!string.IsNullOrWhiteSpace(info.sha256))
                {
                    string actual = Sha256(part);
                    if (!string.Equals(actual, info.sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        err = "安装包校验失败（可能没下载完整），请重试";
                        try { File.Delete(part); } catch { }
                        return null;
                    }
                }

                if (File.Exists(dest)) { try { File.Delete(dest); } catch { } }
                File.Move(part, dest);
                return dest;
            }
            catch (WebException we)
            {
                err = Describe(we);
            }
            catch (Exception ex)
            {
                err = ex.Message;
            }

            try { if (File.Exists(part)) File.Delete(part); } catch { }
            return null;
        }

        /// <summary>文件 SHA256（小写十六进制）。</summary>
        public static string Sha256(string path)
        {
            try
            {
                using (var sha = SHA256.Create())
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var hash = sha.ComputeHash(fs);
                    var sb = new StringBuilder(hash.Length * 2);
                    for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
                    return sb.ToString();
                }
            }
            catch { return ""; }
        }
    }
}
