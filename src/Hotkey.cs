using System;
using System.Windows.Forms;

namespace ClassPicker
{
    /// <summary>
    /// 全局快捷键解析。5.10.8：以前 Ctrl+Alt+R/1/2/B 是写死的，
    /// 和输入法、录屏、截图工具撞了就只能认命。现在允许在设置里改。
    ///
    /// 只支持 Ctrl / Alt / Shift 三个修饰键 + 字母或数字，够用且不会被用户
    /// 填出 Windows 保留组合（比如单独 Win 键、F12）。
    /// </summary>
    internal static class Hotkey
    {
        public const string DefaultToggle = "Ctrl+Alt+R";
        public const string DefaultPick1 = "Ctrl+Alt+1";
        public const string DefaultMulti = "Ctrl+Alt+2";
        public const string DefaultAnno = "Ctrl+Alt+B";

        /// <summary>解析成 RegisterHotKey 需要的 (fsModifiers, vk)。失败返回 false。</summary>
        public static bool Parse(string text, out uint mods, out uint vk)
        {
            mods = 0; vk = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;

            var parts = text.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return false;

            uint m = 0;
            string key = null;

            for (int i = 0; i < parts.Length; i++)
            {
                string p = parts[i].Trim();
                string u = p.ToUpperInvariant();
                if (u == "CTRL" || u == "CONTROL") { m |= Native.MOD_CONTROL; continue; }
                if (u == "ALT") { m |= Native.MOD_ALT; continue; }
                if (u == "SHIFT") { m |= Native.MOD_SHIFT; continue; }

                // 不是修饰键，就必须是最后一个（且只有一个）
                if (i != parts.Length - 1 || key != null) return false;
                key = u;
            }

            if (m == 0 || key == null) return false;

            uint k;
            if (key.Length == 1)
            {
                char c = key[0];
                if (c >= 'A' && c <= 'Z') k = (uint)c;
                else if (c >= '0' && c <= '9') k = (uint)c;   // 0x30~0x39
                else return false;
            }
            else return false;

            mods = m | Native.MOD_NOREPEAT;
            vk = k;
            return true;
        }

        /// <summary>规范化成 "Ctrl+Alt+R" 的形式；解析不了返回 null。</summary>
        public static string Normalize(string text)
        {
            uint mods, vk;
            if (!Parse(text, out mods, out vk)) return null;
            return Format(mods, vk);
        }

        public static string Format(uint mods, uint vk)
        {
            var s = "";
            if ((mods & Native.MOD_CONTROL) != 0) s += "Ctrl+";
            if ((mods & Native.MOD_ALT) != 0) s += "Alt+";
            if ((mods & Native.MOD_SHIFT) != 0) s += "Shift+";
            s += ((char)vk).ToString();
            return s;
        }

        /// <summary>给界面显示用：把存的值转成可读文本，坏了就回到默认。</summary>
        public static string Display(string stored, string fallback)
        {
            var n = Normalize(stored);
            return n ?? fallback;
        }
    }
}
