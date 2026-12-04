using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ClassPicker
{
    /// <summary>
    /// 网络标记（Mark of the Web，NTFS 备用数据流 Zone.Identifier）的读取与清除。
    ///
    /// 为什么需要它：从浏览器 / 网盘网页版下载的 exe 会被写入 ZoneId=3，
    /// 双击时 SmartScreen 据此判定「来自 Internet」，未签名程序就弹
    /// 「Windows 已保护你的电脑」。这个标记是**文件属性**，不是程序行为，
    /// 所以只有两种处理方式：签名（要钱）或者在运行前把标记去掉。
    ///
    /// 这里只做两件事，且只针对「本程序自己的 exe」：
    ///   · Has / Describe —— 判定有没有标记，写进自检结论；
    ///   · TryClear —— 去掉标记，避免同一份文件每次启动都被拦一次。
    ///
    /// 注意：这**不能**让第一次双击安装包时不提示。SmartScreen 的判定发生在
    /// 进程被创建之前，安装脚本无论多早执行都来不及。第一次的那一下只能靠
    /// 用户先解除锁定（交付包里的「解除锁定并安装.cmd」），或者买证书。
    ///
    /// 实现说明（踩过的坑）：不能用 FileStream 打开 "文件:流名"。
    /// .NET Framework 的 Path.GetFullPath 会把路径里的冒号当成非法格式，
    /// 直接抛 NotSupportedException——所有读写都会静默走进 catch，表现为
    /// 「明明有标记却报告没有」。所以这里一律走 Win32 API。
    /// </summary>
    internal static class Motw
    {
        private const string StreamSuffix = ":Zone.Identifier";

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint FILE_SHARE_DELETE = 0x00000004;
        private const uint OPEN_EXISTING = 3;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileW(string name, uint access, uint share,
            IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(IntPtr h, byte[] buf, int count, out int read, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetEndOfFile(IntPtr h);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr h);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool DeleteFileW(string name);

        private static bool Bad(IntPtr h)
        {
            return h == IntPtr.Zero || h == new IntPtr(-1);
        }

        /// <summary>文件上是否带网络标记。非 NTFS 卷、无权限一律按「没有」处理。</summary>
        public static bool Has(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            /* 不能用 GetFileAttributes 判：它不接受「文件:流名」这种路径，
               对备用数据流一律返回 INVALID_FILE_ATTRIBUTES。只能真去开一下。 */
            IntPtr h = IntPtr.Zero;
            try
            {
                h = CreateFileW(path + StreamSuffix, GENERIC_READ,
                    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                    IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                return !Bad(h);
            }
            catch { return false; }
            finally { if (!Bad(h)) try { CloseHandle(h); } catch { } }
        }

        /// <summary>标记内容的可读摘要（ZoneId=3 → 「Internet 区域」），用于诊断日志。</summary>
        public static string Describe(string path)
        {
            if (!Has(path)) return "";
            string txt = "";
            IntPtr h = IntPtr.Zero;
            try
            {
                h = CreateFileW(path + StreamSuffix, GENERIC_READ,
                    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                    IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (Bad(h)) return "存在网络标记";
                var buf = new byte[1024];
                int read;
                if (ReadFile(h, buf, buf.Length, out read, IntPtr.Zero) && read > 0)
                    txt = Encoding.UTF8.GetString(buf, 0, read);
            }
            catch { }
            finally { if (!Bad(h)) try { CloseHandle(h); } catch { } }

            string zone = "";
            int i = txt.IndexOf("ZoneId=", StringComparison.OrdinalIgnoreCase);
            if (i >= 0)
            {
                int j = i + 7, k = j;
                while (k < txt.Length && char.IsDigit(txt[k])) k++;
                if (k > j) zone = txt.Substring(j, k - j);
            }

            string name = "";
            if (zone == "3") name = "Internet 区域";
            else if (zone == "2") name = "受信任的 Intranet 区域";
            else if (zone == "4") name = "受限站点区域";
            else if (zone.Length > 0) name = "区域 " + zone;

            if (name.Length == 0) return "存在网络标记";
            return name + "（ZoneId=" + zone + "）";
        }

        /// <summary>删掉 Zone.Identifier 流。成功返回 true；本来就没有也算 true。</summary>
        public static bool TryClear(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (!Has(path)) return true;

            // 常规做法：直接删这个流（DeleteFile 对「文件:流名」就是删流）
            try { if (DeleteFileW(path + StreamSuffix)) return true; } catch { }

            // 退一步：删不掉但能写，就把流清空（空流不再带 ZoneId，判定上等同无标记）
            IntPtr h = IntPtr.Zero;
            try
            {
                h = CreateFileW(path + StreamSuffix, GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                    IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (Bad(h)) return false;
                if (!SetEndOfFile(h)) return false;
                return true;
            }
            catch { return false; }
            finally { if (!Bad(h)) try { CloseHandle(h); } catch { } }
        }

        /// <summary>
        /// 清掉「正在运行的自己」身上的网络标记。
        /// 返回：0 = 本来没有；1 = 已清除；-1 = 有但清不掉（只读目录 / 权限不足）。
        /// 只处理自己的 exe，不碰用户的任何其他文件。
        /// </summary>
        public static int ClearSelf()
        {
            try
            {
                string exe = System.Windows.Forms.Application.ExecutablePath;
                if (!Has(exe)) return 0;
                string desc = Describe(exe);
                bool ok = TryClear(exe);
                try
                {
                    Logger.Record("网络标记", ok ? "清除程序自身标记" : "清除程序自身标记失败",
                        Path.GetFileName(exe), desc + " · " + (ok
                            ? "已去掉 Zone.Identifier，之后启动不再触发 SmartScreen 检查"
                            : "文件所在目录不可写，保持原样"),
                        ok ? "成功" : "失败", "系统");
                }
                catch { }
                return ok ? 1 : -1;
            }
            catch { return 0; }
        }
    }
}
