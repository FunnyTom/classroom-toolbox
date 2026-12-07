using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ClassPicker
{
    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE { public int cx; public int cy; }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_SHOWWINDOW = 0x0040;

        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);

        public const uint MOD_ALT = 0x0001;
        public const uint MOD_CONTROL = 0x0002;
        public const uint MOD_SHIFT = 0x0004;
        public const uint MOD_NOREPEAT = 0x4000;

        public const int WM_HOTKEY = 0x0312;

        /* 资源管理器图标缓存刷新（5.10.17）：改完 desktop.ini 立刻生效，
           否则要等 shell 缓存过期才看到新图标。 */
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);

        private const int SHCNE_UPDATEDIR = 0x00001000;
        private const uint SHCNF_PATHW = 0x0005;

        public static void RefreshShell(string path)
        {
            try { SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW, path, IntPtr.Zero); } catch { }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        /// <summary>shellapi.h 的 APPBARDATA。字段顺序不能动，SHAppBarMessage 按这个读内存。</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct APPBARDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public uint uCallbackMessage;
            public uint uEdge;
            public RECT rc;
            public IntPtr lParam;
        }

        public const int ABM_GETTASKBARPOS = 5;
        public const uint ABE_LEFT = 0;
        public const uint ABE_TOP = 1;
        public const uint ABE_RIGHT = 2;
        public const uint ABE_BOTTOM = 3;

        [DllImport("shell32.dll", CallingConvention = CallingConvention.StdCall)]
        public static extern IntPtr SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

        /// <summary>
        /// 任务栏厚度（物理像素）。优先问 shell 要真实矩形；拿不到就用工作区差值；
        /// 再不行按 96dpi 下 40px 折算。批注工具栏高度按它的 1.2 倍算。
        /// </summary>
        public static int TaskbarThickness(Rectangle area)
        {
            try
            {
                var d = new APPBARDATA();
                d.cbSize = Marshal.SizeOf(typeof(APPBARDATA));
                IntPtr r = SHAppBarMessage(ABM_GETTASKBARPOS, ref d);
                if (r != IntPtr.Zero)
                {
                    int w = d.rc.Right - d.rc.Left;
                    int h = d.rc.Bottom - d.rc.Top;
                    int v = (d.uEdge == ABE_TOP || d.uEdge == ABE_BOTTOM) ? h : w;
                    if (v >= 20 && v <= 240) return v;
                }
            }
            catch { }

            try
            {
                var scr = Screen.FromRectangle(area);
                if (scr != null)
                {
                    int v = scr.Bounds.Height - scr.WorkingArea.Height;
                    if (v >= 20 && v <= 240) return v;
                    int vw = scr.Bounds.Width - scr.WorkingArea.Width;   // 任务栏竖着放
                    if (vw >= 20 && vw <= 240) return vw;
                }
            }
            catch { }

            // 最后的兜底：按 DPI 折算 Windows 默认的 40 逻辑像素
            try
            {
                using (var g = Graphics.FromHwnd(IntPtr.Zero))
                    return (int)Math.Round(40.0 * g.DpiY / 96.0);
            }
            catch { return 40; }
        }

        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT p);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll")]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll")]
        public static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateRoundRectRgn(int nLeft, int nTop, int nRight, int nBottom,
            int nWidthEllipse, int nHeightEllipse);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteDC(IntPtr hDC);

        [DllImport("gdi32.dll")]
        public static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

        [DllImport("user32.dll")]
        public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst,
            ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc,
            int crKey, ref BLENDFUNCTION pblend, int dwFlags);

        public const byte AC_SRC_OVER = 0x00;
        public const byte AC_SRC_ALPHA = 0x01;
        public const int ULW_ALPHA = 0x02;

        /// <summary>给窗口套一个圆角外形（设备像素）。</summary>
        public static void RoundCorners(IntPtr hwnd, int width, int height, int radius)
        {
            if (hwnd == IntPtr.Zero || width <= 0 || height <= 0) return;
            int d = Math.Max(1, radius * 2);
            IntPtr rgn = CreateRoundRectRgn(0, 0, width + 1, height + 1, d, d);
            if (rgn == IntPtr.Zero) return;
            if (SetWindowRgn(hwnd, rgn, true) == 0) DeleteObject(rgn);
        }

        public static Point Cursor()
        {
            POINT p;
            GetCursorPos(out p);
            return new Point(p.X, p.Y);
        }

        public const int VK_LBUTTON = 0x01;

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        /// <summary>左键当前是否按住。鼠标拖出窗口后松开也能被感知，用来结束拖动/缩放。</summary>
        public static bool LeftButtonDown()
        {
            return (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
        }
    }
}
