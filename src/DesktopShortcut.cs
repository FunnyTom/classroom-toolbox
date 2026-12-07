using System;
using System.IO;
using Microsoft.Win32;

namespace ClassPicker
{
    /// <summary>
    /// 桌面「课堂批注」快捷方式（5.10.16）。
    ///
    /// 目标是一个**文件夹**（批注存档目录），不是 exe——老师下课想翻昨天的板书，
    /// 从桌面直接进去比"打开软件 → 设置 → 维护 → 打开储存位置"快得多。
    ///
    /// 三条硬要求：
    ///   1) 已存在就绝不覆盖：用户可能自己改过图标/位置/名称；
    ///   2) 桌面路径要按真实值取（OneDrive 把桌面重定向到 C:\Users\X\OneDrive\桌面 是常态）；
    ///   3) 任何异常都不能影响安装/启动——失败只记日志。
    /// </summary>
    internal static class DesktopShortcut
    {
        /// <summary>快捷方式显示名（不含 .lnk）。</summary>
        public const string Name = "课堂批注";

        /// <summary>桌面目录。优先读注册表里的真实位置，其次 .NET 的 SpecialFolder。</summary>
        public static string DesktopDir()
        {
            /* 1) User Shell Folders：OneDrive 重定向、中文「桌面」、改到其他盘，都只反映在这里。
                  值是 REG_EXPAND_SZ，可能含 %USERPROFILE%，必须自己展开。 */
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders"))
                {
                    string raw = k == null ? null : k.GetValue("Desktop") as string;
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        string full = Environment.ExpandEnvironmentVariables(raw.Trim());
                        if (Directory.Exists(full)) return full;
                    }
                }
            }
            catch { }

            // 2) .NET 的实现（多数机器上等价，做个兜底）
            try
            {
                string p = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) return p;
            }
            catch { }

            // 3) 公共桌面：用户桌面被策略禁掉时的退路
            try
            {
                string p = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
                if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) return p;
            }
            catch { }

            // 4) 最后兜底：%USERPROFILE%\Desktop
            try
            {
                string p = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop");
                if (Directory.Exists(p)) return p;
            }
            catch { }

            return null;
        }

        public static string LnkPath()
        {
            string d = DesktopDir();
            return string.IsNullOrEmpty(d) ? null : Path.Combine(d, Name + ".lnk");
        }

        /// <summary>
        /// 确保桌面有「课堂批注」快捷方式。返回 true 表示这次新建或修复了。
        /// 不抛异常：失败原因写在 note 里。
        /// </summary>
        public static bool Ensure(string targetDir, out string note)
        {
            return EnsureIn(DesktopDir(), targetDir, out note);
        }

        /// <summary>指定桌面目录的版本（自测注入临时目录，不碰真实桌面）。</summary>
        public static bool EnsureIn(string desktop, string targetDir, out string note)
        {
            note = "";
            try
            {
                if (string.IsNullOrWhiteSpace(targetDir)) { note = "批注目录为空，跳过"; return false; }

                string lnk = string.IsNullOrEmpty(desktop) ? null : Path.Combine(desktop, Name + ".lnk");
                if (lnk == null) { note = "找不到桌面目录，跳过"; return false; }

                if (File.Exists(lnk))
                {
                    // 已存在：只在"指向的文件夹已经不存在"时才修，否则一律不动
                    string cur = ReadTarget(lnk);
                    if (!string.IsNullOrEmpty(cur) && Directory.Exists(cur))
                    {
                        note = "已存在，未改动 → " + cur;
                        return false;
                    }
                    if (!Directory.Exists(targetDir)) Directory.CreateDirectory(targetDir);
                    WriteLnk(lnk, targetDir);
                    note = "旧链接已失效，已修正 → " + targetDir;
                    return true;
                }

                if (!Directory.Exists(targetDir)) Directory.CreateDirectory(targetDir);
                WriteLnk(lnk, targetDir);
                note = "已创建 → " + targetDir;
                return true;
            }
            catch (Exception ex)
            {
                note = "失败：" + ex.Message;
                return false;
            }
        }

        /// <summary>读快捷方式现在的目标（读不到返回 null）。</summary>
        public static string ReadTarget(string lnkPath)
        {
            try
            {
                object sh = NewShell();
                if (sh == null) return null;
                dynamic sc = sh.GetType().InvokeMember(
                    "CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, sh, new object[] { lnkPath });
                if (sc == null) return null;
                return Convert.ToString(sc.TargetPath);
            }
            catch { return null; }
        }

        private static void WriteLnk(string lnkPath, string targetDir)
        {
            object sh = NewShell();
            if (sh == null) throw new InvalidOperationException("系统缺少 WScript.Shell 组件");

            dynamic sc = sh.GetType().InvokeMember(
                "CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, sh, new object[] { lnkPath });

            sc.TargetPath = targetDir;
            sc.WorkingDirectory = targetDir;
            sc.Description = "课堂工具箱 · 批注存档";
            /* 专用图标（琥珀文件夹 + 打勾的笔记纸），和主程序的紫色圆环区分开；
               anno.ico 随安装包放在程序目录，找不到就退回 exe 图标。 */
            try
            {
                string ico = Path.Combine(
                    Path.GetDirectoryName(System.Windows.Forms.Application.ExecutablePath) ?? "", "anno.ico");
                sc.IconLocation = File.Exists(ico)
                    ? ico + ",0"
                    : System.Windows.Forms.Application.ExecutablePath + ",0";
            }
            catch { }
            sc.Save();
        }

        private static object NewShell()
        {
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                if (t == null) return null;
                return Activator.CreateInstance(t);
            }
            catch { return null; }
        }
    }
}
