using System;
using System.IO;
using System.Text;

namespace ClassPicker
{
    /// <summary>
    /// 给「课堂批注」文件夹本身换图标（5.10.17）。
    ///
    /// 桌面快捷方式用的是 anno.ico，但老师从「图片」目录点进去看到的还是黄色空白文件夹。
    /// 这里在批注根目录放一份 desktop.ini + anno.ico，让它在资源管理器里也是同一个图标。
    ///
    /// 三个约束：
    ///   · desktop.ini 已存在就不动（用户可能自己改过）；
    ///   · 任何一步失败都只记日志——改目录属性在某些同步盘/安全软件下会被拒；
    ///   · 只动批注根目录，不往子目录递归。
    /// </summary>
    internal static class FolderIcon
    {
        private const string IniName = "desktop.ini";
        private const string IcoName = "anno.ico";

        public static bool Apply(string dir, string icoSource, out string note)
        {
            note = "";
            try
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) { note = "目录不存在，跳过"; return false; }
                if (string.IsNullOrWhiteSpace(icoSource) || !File.Exists(icoSource)) { note = "图标文件缺失，跳过"; return false; }

                string icoDst = Path.Combine(dir, IcoName);
                string ini = Path.Combine(dir, IniName);

                bool changed = false;

                // 1) 图标文件：内容变了才覆盖（避免每次都写盘）
                if (!File.Exists(icoDst) || new FileInfo(icoDst).Length != new FileInfo(icoSource).Length)
                {
                    File.Copy(icoSource, icoDst, true);
                    try { File.SetAttributes(icoDst, FileAttributes.Hidden | FileAttributes.System); } catch { }
                    changed = true;
                }

                // 2) desktop.ini：只在不存在时写，绝不覆盖用户的自定义
                if (!File.Exists(ini))
                {
                    string text = "[.ShellClassInfo]\r\nIconResource=" + IcoName + ",0\r\n";
                    File.WriteAllText(ini, text, Encoding.Unicode);   // desktop.ini 必须是 UTF-16
                    try { File.SetAttributes(ini, FileAttributes.Hidden | FileAttributes.System); } catch { }
                    changed = true;
                }

                // 3) 目录要带 ReadOnly 或 System，Windows 才会读 desktop.ini
                try
                {
                    var cur = File.GetAttributes(dir);
                    if ((cur & FileAttributes.ReadOnly) == 0)
                    {
                        File.SetAttributes(dir, cur | FileAttributes.ReadOnly);
                        changed = true;
                    }
                }
                catch (Exception ex) { note += "（目录属性设置失败：" + ex.Message + "）"; }

                if (changed)
                {
                    // 让资源管理器立刻刷新这一格的图标，不用等它自己缓存过期
                    try { Native.RefreshShell(dir); } catch { }
                    note = "已设置文件夹图标" + (note.Length > 0 ? note : "");
                }
                else
                {
                    note = "文件夹图标已存在，未改动" + (note.Length > 0 ? note : "");
                }
                return changed;
            }
            catch (Exception ex)
            {
                note = "失败：" + ex.Message;
                return false;
            }
        }
    }
}
