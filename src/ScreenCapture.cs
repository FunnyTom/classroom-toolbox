using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ClassPicker
{
    /// <summary>
    /// 截屏与画面自检。
    /// 只用 GDI+：不引第三方库，4K 全屏一次抓取约 20~40ms。
    /// </summary>
    internal static class ScreenCapture
    {
        const uint SRCCOPY = 0x00CC0020;
        const uint CAPTUREBLT = 0x40000000;

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int w, int h,
            IntPtr hdcSrc, int xSrc, int ySrc, uint rop);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        /// <summary>
        /// 抓取指定区域（物理像素）。
        /// 用 BitBlt 而不是 Graphics.CopyFromScreen：后者会校验 CopyPixelOperation 是否为
        /// 已定义的枚举值，传 "SourceCopy | CaptureBlt" 的组合会直接抛 InvalidEnumArgumentException。
        /// 自己调 BitBlt 既能组合标志，也才能真正带上 CAPTUREBLT（否则分层窗口/叠加层会抓成黑块）。
        /// </summary>
        public static Bitmap Capture(Rectangle area)
        {
            int w = Math.Max(1, area.Width);
            int h = Math.Max(1, area.Height);
            /* 5.10.6：底图用 PArgb（预乘 alpha）。批注时每帧都要把底图贴到屏幕/笔迹合成图上，
               GDI+ 对 PArgb 走的是不透明快路径，实测比 Argb 快 2~3 倍；
               截图本身 alpha 全是 255，预乘前后颜色完全一致。 */
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);

            using (var g = Graphics.FromImage(bmp))
            {
                IntPtr hdcDest = g.GetHdc();
                IntPtr hdcSrc = GetDC(IntPtr.Zero);   // 整个虚拟桌面
                try
                {
                    // 不用 CAPTUREBLT：它会插手 DWM 的合成，抓完屏后 WebView2 常整窗变白。
                    BitBlt(hdcDest, 0, 0, w, h, hdcSrc, area.Left, area.Top, SRCCOPY);
                }
                finally
                {
                    if (hdcSrc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hdcSrc);
                    g.ReleaseHdc(hdcDest);
                }
            }
            return bmp;
        }

        /// <summary>
        /// 抓屏自检：采样 20×20 网格，唯一色 ≤3 且亮度方差 &lt;16 视为"没抓到真实画面"
        /// （多为硬件加速叠加层导致的全黑/全白）。
        /// 注意：纯色课件确实会被判为可疑，所以调用方应允许用户"仍要继续"。
        /// </summary>
        public static bool LooksBlank(Bitmap bmp)
        {
            if (bmp == null) return true;

            int stepX = Math.Max(1, bmp.Width / 20);
            int stepY = Math.Max(1, bmp.Height / 20);
            var colors = new HashSet<int>();
            double sum = 0, sum2 = 0;
            int n = 0;

            for (int y = 0; y < bmp.Height; y += stepY)
            {
                for (int x = 0; x < bmp.Width; x += stepX)
                {
                    Color c = bmp.GetPixel(x, y);
                    colors.Add((c.R << 16) | (c.G << 8) | c.B);
                    double lum = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
                    sum += lum;
                    sum2 += lum * lum;
                    n++;
                }
            }
            if (n == 0) return true;

            double mean = sum / n;
            double variance = Math.Max(0, sum2 / n - mean * mean);

            // 只有"极暗的纯色"才判定为抓取失败（硬件加速叠加层通常就是全黑）。
            // 纯白页面是极其常见的课件底（白底 PPT），不能当失败——否则老师每讲一页白底
            // 课件都会被弹框打断一次。
            return colors.Count <= 3 && variance < 16 && mean < 12;
        }
    }
}
