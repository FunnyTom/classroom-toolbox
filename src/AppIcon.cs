using System;
using System.Drawing;
using System.Windows.Forms;

namespace ClassPicker
{
    /// <summary>
    /// 窗口图标。5.10.8 修复：MainForm 一直没设 Icon，任务栏/Alt+Tab 显示的是
    /// .NET 的默认窗口图标，和 exe 图标（紫色圆环）不一致。
    /// 这里统一从 exe 提取一次并缓存，主窗、球窗、批注窗都用同一个。
    /// </summary>
    internal static class AppIcon
    {
        private static Icon _icon;

        public static Icon Value
        {
            get
            {
                if (_icon != null) return _icon;
                try { _icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
                catch { }
                if (_icon == null) _icon = SystemIcons.Application;
                return _icon;
            }
        }

        /// <summary>给窗体套上应用图标（任务栏、标题栏、Alt+Tab 都用它）。</summary>
        public static void Apply(Form f)
        {
            if (f == null) return;
            try { f.Icon = Value; } catch { }
        }
    }
}
