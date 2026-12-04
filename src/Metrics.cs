using System;
using System.Drawing;

namespace ClassPicker
{
    /// <summary>
    /// 尺寸引擎 —— 全程序唯一的缩放真相源。
    ///
    /// 思路：界面按一套固定的「设计像素」布局（大屏 534×685、小窗 300×400、悬浮球 84），
    /// 运行时只算一个缩放因子 Scale；窗口、圆角、悬浮球、吸附距离、动画位移
    /// 全都是「设计值 × Scale」。页面侧把目标 devicePixelRatio 设成 Scale，
    /// 整张设计稿就等比映射到物理像素，一行 CSS 都不用跟着改。
    ///
    /// 于是「换分辨率 / 换一体机 / 改系统缩放」都只改 Scale 一个数，
    /// 新增任何界面元素也不需要另写一套尺寸逻辑。
    /// </summary>
    internal static class Metrics
    {
        // ---------------- 设计基准（设计像素） ----------------

        public const int BigW = 534;      // 大屏模式设计宽
        public const int BigH = 685;      // 大屏模式设计高
        public const int StdW = 300;      // 小窗模式设计宽
        public const int StdH = 400;      // 小窗模式设计高（实际高度由内容贴合）

        public const int BallBox = 104;   // 悬浮球窗体边长（含阴影留白）
        public const int BallDot = 84;    // 球体直径

        public const int Radius = 16;     // 窗口圆角
        public const int SnapDist = 46;   // 距屏幕边缘多少设计像素内自动吸附
        public const int Peek = 44;       // 贴边半隐时露出的宽度（约半个球，看得见、点得到）

        public const int MinW = 280, MinH = 60;         // 小窗最小尺寸
        public const int MinWBig = 460, MinHBig = 560;  // 大屏最小尺寸

        // 自动档偏好：大屏窗口占工作区宽 32%、高 66%，取更紧的一边
        private const double AutoW = 0.32;
        private const double AutoH = 0.66;

        private const double MinScale = 0.70;
        private const double MaxScale = 2.40;
        private const double Grain = 20.0;   // 量化到 1/20，即 5% 一档

        /// <summary>当前缩放因子：1 个设计像素 = Scale 个屏幕物理像素。</summary>
        public static double Scale = 1.0;

        public static double Clamp(double v, double lo, double hi)
        {
            if (double.IsNaN(v)) return lo;
            return v < lo ? lo : (v > hi ? hi : v);
        }

        /// <summary>
        /// 量化到 1/20：既保证任何屏幕都能算出一个贴身的值（不像固定档位表那样浪费），
        /// 又避免 1.0734 这种奇怪比例让边缘发虚。
        /// </summary>
        public static double Quantize(double s)
        {
            if (double.IsNaN(s) || double.IsInfinity(s)) return 1.0;
            return Clamp(Math.Round(s * Grain) / Grain, MinScale, MaxScale);
        }

        /// <summary>
        /// 自动档：让大屏窗口占工作区宽 32%、高 66%，取更紧的一边。
        /// 屏越小给的比例越保守，所以 1366×768 不会顶满、4K 也不会缩成一小块，
        /// 换任何屏幕视觉占比都稳定在 28% 宽 / 66% 高附近。
        /// </summary>
        public static double AutoScale(Rectangle wa)
        {
            if (wa.Width < 320 || wa.Height < 240) return 1.0;
            double byW = wa.Width * AutoW / BigW;
            double byH = wa.Height * AutoH / BigH;
            return Quantize(Math.Min(byW, byH));
        }

        /// <summary>设计像素 → 屏幕物理像素。</summary>
        public static int Px(double design)
        {
            return (int)Math.Round(design * Scale);
        }

        public static Size SizeFor(bool big)
        {
            return big ? new Size(Px(BigW), Px(BigH)) : new Size(Px(StdW), Px(StdH));
        }

        public static int MinWidth(bool big) { return Px(big ? MinWBig : MinW); }
        public static int MinHeight(bool big) { return Px(big ? MinHBig : MinH); }

        /// <summary>吸附判定的像素距离：界面整体放大时，手感距离跟着放大。</summary>
        public static int SnapPx { get { return Px(SnapDist); } }

        /// <summary>悬浮球窗体边长与球径（都是物理像素）。</summary>
        public static int BallBoxPx { get { return Px(BallBox); } }
        public static int BallDotPx { get { return Px(BallDot); } }
    }
}
