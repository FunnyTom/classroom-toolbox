using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ClassPicker
{
    /// <summary>
    /// 运行环境采集：版本、系统、硬件、屏幕、DPI、内核、路径。
    ///
    /// 为什么单独一个类：这些信息在「启动日志」和「诊断日志」里都要用，
    /// 而且读取时任何一项都可能抛异常（注册表被策略锁、多屏 API 失败、权限不足），
    /// 所以全部单项兜住——一项读不到就写"未知"，不能让整份诊断日志生不出来。
    /// </summary>
    internal static class SysInfo
    {
        /// <summary>WebView2 运行时版本，由 MainForm 在环境创建成功后填进来。</summary>
        public static string WebViewVersion = "";

        /// <summary>浏览器内核版本（Edge 同源）。</summary>
        public static string BrowserVersion = "";

        private static string _cpu;
        private static ulong _ramTotalMb, _ramFreeMb;
        private static bool _ramRead;

        // ---------------- 系统版本 ----------------

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct RTL_OSVERSIONINFOEX
        {
            public uint dwOSVersionInfoSize;
            public uint dwMajorVersion;
            public uint dwMinorVersion;
            public uint dwBuildNumber;
            public uint dwPlatformId;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szCSDVersion;
            public ushort wServicePackMajor;
            public ushort wServicePackMinor;
            public ushort wSuiteMask;
            public byte wProductType;
            public byte wReserved;
        }

        [DllImport("ntdll.dll", SetLastError = true)]
        private static extern int RtlGetVersion(ref RTL_OSVERSIONINFOEX info);

        /// <summary>
        /// 取真实系统版本。Environment.OSVersion 在没声明 supportedOS 时会谎报成 6.2，
        /// 这里直接问 ntdll，Win11 的 build ≥ 22000 也能认出来。
        /// </summary>
        public static string OsVersionText()
        {
            try
            {
                var v = new RTL_OSVERSIONINFOEX();
                v.dwOSVersionInfoSize = (uint)Marshal.SizeOf(typeof(RTL_OSVERSIONINFOEX));
                RtlGetVersion(ref v);

                string name;
                if (v.dwMajorVersion == 10 && v.dwBuildNumber >= 22000) name = "Windows 11";
                else if (v.dwMajorVersion == 10) name = "Windows 10";
                else if (v.dwMajorVersion == 6 && v.dwMinorVersion == 3) name = "Windows 8.1";
                else if (v.dwMajorVersion == 6 && v.dwMinorVersion == 2) name = "Windows 8";
                else if (v.dwMajorVersion == 6 && v.dwMinorVersion == 1) name = "Windows 7";
                else name = "Windows " + v.dwMajorVersion + "." + v.dwMinorVersion;

                string ubr = RegStr(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "UBR");
                string disp = RegStr(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DisplayVersion");
                string edition = RegStr(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "EditionID");

                var sb = new StringBuilder();
                sb.Append(name);
                if (!string.IsNullOrEmpty(edition)) sb.Append(' ').Append(EditionCn(edition));
                if (!string.IsNullOrEmpty(disp)) sb.Append(' ').Append(disp);
                sb.Append(" (")
                  .Append(v.dwMajorVersion).Append('.').Append(v.dwMinorVersion).Append('.').Append(v.dwBuildNumber);
                if (!string.IsNullOrEmpty(ubr)) sb.Append('.').Append(ubr);
                sb.Append(')');
                return sb.ToString();
            }
            catch
            {
                try { return Environment.OSVersion.VersionString; } catch { return "未知"; }
            }
        }

        private static string EditionCn(string id)
        {
            switch ((id ?? "").ToUpperInvariant())
            {
                case "PROFESSIONAL": return "专业版";
                case "PROFESSIONALN": return "专业版 N";
                case "CORE": return "家庭版";
                case "CORECOUNTRYSPECIFIC": return "家庭中文版";
                case "CORESINGLELANGUAGE": return "家庭单语言版";
                case "ENTERPRISE": return "企业版";
                case "EDUCATION": return "教育版";
                case "PROFESSIONALEDUCATION": return "专业教育版";
                case "SERVERSTANDARD": return "Server 标准版";
                case "SERVERDATACENTER": return "Server 数据中心版";
                default: return id ?? "";
            }
        }

        /// <summary>64 位系统 / 32 位系统，以及 CPU 架构。</summary>
        public static string OsArchText()
        {
            try
            {
                bool x64 = Environment.Is64BitOperatingSystem;
                string arch = x64 ? "64 位" : "32 位";
                string pa = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") ?? "";
                if (pa.IndexOf("ARM", StringComparison.OrdinalIgnoreCase) >= 0) arch += " · ARM";
                return arch;
            }
            catch { return "未知"; }
        }

        /// <summary>当前进程位数 + .NET 运行时版本。</summary>
        public static string ProcessText()
        {
            try
            {
                return (Environment.Is64BitProcess ? "x64" : "x86") + " · .NET " + Environment.Version;
            }
            catch { return "未知"; }
        }

        /// <summary>是否以管理员身份运行。批注抓屏、写 Program Files 都跟它有关。</summary>
        public static string AdminText()
        {
            try
            {
                using (var id = WindowsIdentity.GetCurrent())
                {
                    var p = new WindowsPrincipal(id);
                    return p.IsInRole(WindowsBuiltInRole.Administrator) ? "是" : "否";
                }
            }
            catch { return "未知"; }
        }

        /// <summary>是否以管理员身份运行。管理员权限更容易被杀毒软件当成可疑行为。</summary>
        public static bool IsAdmin
        {
            get { return AdminText() == "是"; }
        }

        // ---------------- 硬件 ----------------

        public static string CpuName
        {
            get
            {
                if (_cpu != null) return _cpu;
                _cpu = RegStr(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString");
                if (string.IsNullOrWhiteSpace(_cpu)) _cpu = "未知";
                return _cpu.Trim();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

        private static void ReadRam()
        {
            if (_ramRead) return;
            _ramRead = true;
            try
            {
                var m = new MEMORYSTATUSEX();
                m.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
                if (GlobalMemoryStatusEx(ref m))
                {
                    _ramTotalMb = m.ullTotalPhys / 1024 / 1024;
                    _ramFreeMb = m.ullAvailPhys / 1024 / 1024;
                }
            }
            catch { }
        }

        public static string HardwareText()
        {
            ReadRam();
            try
            {
                string ram = _ramTotalMb == 0
                    ? "内存未知"
                    : (_ramTotalMb / 1024.0).ToString("0.0") + " GB（可用 " +
                      (_ramFreeMb / 1024.0).ToString("0.0") + " GB）";
                return CpuName + " · " + Environment.ProcessorCount + " 逻辑核 · " + ram;
            }
            catch { return "未知"; }
        }

        // ---------------- 屏幕 / DPI ----------------

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

        [DllImport("Shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        private static int DpiOf(Rectangle bounds)
        {
            try
            {
                var pt = new POINT { X = bounds.Left + bounds.Width / 2, Y = bounds.Top + bounds.Height / 2 };
                IntPtr mon = MonitorFromPoint(pt, 2 /* MONITOR_DEFAULTTONEAREST */);
                uint dx, dy;
                if (mon != IntPtr.Zero && GetDpiForMonitor(mon, 0 /* MDT_EFFECTIVE_DPI */, out dx, out dy) == 0 && dx > 0)
                    return (int)dx;
            }
            catch { }
            return 96;
        }

        /// <summary>屏幕列表 + 每块屏的 DPI。混合 DPI（笔记本 + 投影）是最常见的"换台电脑就错位"来源。</summary>
        public static string ScreenText()
        {
            try
            {
                var screens = Screen.AllScreens;
                var sb = new StringBuilder();
                int minDpi = int.MaxValue, maxDpi = 0;

                for (int i = 0; i < screens.Length; i++)
                {
                    var s = screens[i];
                    int dpi = DpiOf(s.Bounds);
                    minDpi = Math.Min(minDpi, dpi);
                    maxDpi = Math.Max(maxDpi, dpi);

                    if (i > 0) sb.Append("；");
                    sb.Append(s.Primary ? "主屏 " : "副屏 ");
                    sb.Append(s.Bounds.Width).Append('x').Append(s.Bounds.Height);
                    sb.Append(" @").Append((int)Math.Round(dpi / 96.0 * 100)).Append('%');
                    sb.Append("（工作区 ").Append(s.WorkingArea.Width).Append('x').Append(s.WorkingArea.Height)
                      .Append("，原点 ").Append(s.Bounds.Left).Append(',').Append(s.Bounds.Top).Append('）');
                }

                if (screens.Length == 0) sb.Append("未检测到屏幕");
                if (screens.Length > 1)
                {
                    sb.Append(" · 共 ").Append(screens.Length).Append(" 块");
                    if (minDpi != maxDpi) sb.Append("，DPI 不一致（").Append(minDpi).Append("~").Append(maxDpi).Append("）");
                }
                return sb.ToString();
            }
            catch { return "未知"; }
        }

        /// <summary>多屏且 DPI 不一致——诊断里要单独点出来。</summary>
        public static bool MixedDpi
        {
            get
            {
                try
                {
                    int first = -1;
                    foreach (var s in Screen.AllScreens)
                    {
                        int d = DpiOf(s.Bounds);
                        if (first < 0) first = d;
                        else if (d != first) return true;
                    }
                }
                catch { }
                return false;
            }
        }

        // ---------------- 路径 / 其它 ----------------

        public static string InstallDir
        {
            get
            {
                try { return AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'); }
                catch { return "未知"; }
            }
        }

        public static string TimeZoneText
        {
            get
            {
                try
                {
                    var off = TimeZoneInfo.Local.BaseUtcOffset;
                    string sign = off < TimeSpan.Zero ? "-" : "+";
                    return TimeZoneInfo.Local.DisplayName + " (UTC" + sign +
                           off.Duration().ToString(@"hh\:mm") + ")";
                }
                catch { return "未知"; }
            }
        }

        public static string LocaleText
        {
            get
            {
                try
                {
                    string ui = CultureInfo.CurrentUICulture.Name;
                    string cul = CultureInfo.CurrentCulture.Name;
                    return ui == cul ? ui : ui + " · 区域 " + cul;
                }
                catch { return "未知"; }
            }
        }

        /// <summary>一句话环境（启动日志用，不占太多空间）。</summary>
        public static string OneLine()
        {
            try
            {
                return OsVersionText() + " · " + OsArchText() +
                       " · " + ScreenText() +
                       " · .NET " + Environment.Version +
                       (string.IsNullOrEmpty(WebViewVersion) ? "" : " · WebView2 " + WebViewVersion) +
                       " · 管理员=" + AdminText();
            }
            catch { return "环境读取失败"; }
        }

        /// <summary>多行环境清单（导出诊断日志的第 1 段）。</summary>
        public static string Detail()
        {
            var sb = new StringBuilder(700);
            sb.AppendLine("系统        : " + OsVersionText() + " · " + OsArchText());
            sb.AppendLine("进程        : " + ProcessText() + " · 管理员权限=" + AdminText());
            sb.AppendLine("内核        : WebView2 " + (string.IsNullOrEmpty(WebViewVersion) ? "未知" : WebViewVersion) +
                          (string.IsNullOrEmpty(BrowserVersion) ? "" : "（浏览器 " + BrowserVersion + "）"));
            sb.AppendLine("硬件        : " + HardwareText());
            sb.AppendLine("显示        : " + ScreenText());
            sb.AppendLine("区域        : " + LocaleText + " · " + TimeZoneText);
            sb.AppendLine("安装目录    : " + InstallDir);
            sb.AppendLine("数据目录    : " + AppState.Dir);
            sb.AppendLine("日志目录    : " + Logger.Dir);
            sb.AppendLine("系统启动于  : " + BootText());
            return sb.ToString();
        }

        private static string BootText()
        {
            try
            {
                var up = TimeSpan.FromMilliseconds(Environment.TickCount);
                return DateTime.Now.Subtract(up).ToString("yyyy-MM-dd HH:mm:ss") +
                       "（已运行 " + (int)up.TotalHours + " 小时 " + up.Minutes + " 分）";
            }
            catch { return "未知"; }
        }

        // ---------------- 注册表小工具 ----------------

        private static string RegStr(string path, string name)
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(path))
                {
                    if (k == null) return "";
                    var v = k.GetValue(name);
                    return v == null ? "" : Convert.ToString(v);
                }
            }
            catch { return ""; }
        }

        /// <summary>诊断里常用的几条「一句话结论」素材。</summary>
        public static List<string> Facts()
        {
            var list = new List<string>();
            try
            {
                list.Add("系统=" + OsVersionText());
                list.Add("屏幕=" + ScreenText());
                list.Add("混合DPI=" + (MixedDpi ? "是" : "否"));
                list.Add("内核=" + (string.IsNullOrEmpty(WebViewVersion) ? "未知" : WebViewVersion));
                list.Add("管理员=" + AdminText());
            }
            catch { }
            return list;
        }
    }
}
