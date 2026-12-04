using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace ClassPicker
{
    /// <summary>
    /// 导出诊断日志时的脱敏。
    ///
    /// 原则：本地日志保持原样（写日志时脱敏就没法自查了），只有「导出成要发给别人的文件」这一处脱敏，
    /// 而且是默认、无开关的——老师不会记得去勾选，默认就该是安全的那一边。
    ///
    /// 脱敏对象：
    ///   · 学生姓名 → 姓 + ＊（如「张烁硕」→「张＊」）；
    ///   · 电脑用户名、电脑名 → &lt;用户&gt; / &lt;电脑&gt;；
    ///   · 用户目录 → %USERPROFILE%、AppData → %APPDATA%；
    ///   · IPv4 地址 → x.x.x.x；
    ///   · 形如 xxx@yyy 的邮箱 → &lt;邮箱&gt;。
    /// 保留：版本号、系统版本、屏幕参数、窗口坐标、类别与动作——这些正是定位问题需要的。
    /// </summary>
    internal static class Privacy
    {
        private static string _user = "";
        private static string _machine = "";
        private static string _profile = "";
        private static string _appData = "";
        private static string[] _names = new string[0];

        private static readonly Regex IpV4 = new Regex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", RegexOptions.Compiled);
        private static readonly Regex Mail = new Regex(@"[\w.+-]+@[\w-]+\.[\w.-]+", RegexOptions.Compiled);

        public static void Configure(AppState st)
        {
            try { _user = Environment.UserName ?? ""; } catch { _user = ""; }
            try { _machine = Environment.MachineName ?? ""; } catch { _machine = ""; }
            try { _profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) ?? ""; } catch { _profile = ""; }
            try { _appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) ?? ""; } catch { _appData = ""; }

            var list = new List<string>();
            if (st != null && st.names != null)
            {
                foreach (var n in st.names)
                {
                    var t = (n ?? "").Trim();
                    // 只处理两个字及以上的姓名：单字姓名（如「王」）替换会误伤正文
                    if (t.Length >= 2 && list.IndexOf(t) < 0) list.Add(t);
                }
            }
            // 长的先替换，避免「张三」把「张三丰」切坏
            list.Sort(delegate (string a, string b) { return b.Length.CompareTo(a.Length); });
            _names = list.ToArray();
        }

        /// <summary>对一整段文本脱敏。</summary>
        public static string Apply(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;

            if (_profile.Length > 3) s = ReplaceNoCase(s, _profile, "%USERPROFILE%");
            if (_appData.Length > 3) s = ReplaceNoCase(s, _appData, "%APPDATA%");

            if (_user.Length >= 2) s = ReplaceNoCase(s, _user, "<用户>");
            if (_machine.Length >= 2) s = ReplaceNoCase(s, _machine, "<电脑>");

            foreach (var n in _names)
            {
                if (s.IndexOf(n, StringComparison.Ordinal) < 0) continue;
                s = s.Replace(n, n.Substring(0, 1) + "＊");
            }

            s = IpV4.Replace(s, "x.x.x.x");
            s = Mail.Replace(s, "<邮箱>");
            return s;
        }

        private static string ReplaceNoCase(string src, string find, string repl)
        {
            int i = src.IndexOf(find, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return src;
            var sb = new System.Text.StringBuilder(src.Length);
            int pos = 0;
            while (i >= 0)
            {
                sb.Append(src, pos, i - pos).Append(repl);
                pos = i + find.Length;
                i = src.IndexOf(find, pos, StringComparison.OrdinalIgnoreCase);
            }
            sb.Append(src, pos, src.Length - pos);
            return sb.ToString();
        }

        /// <summary>导出文件名里也别带用户名（默认存桌面，路径里本来就有）。</summary>
        public static string SafeFileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return name;
        }
    }
}
