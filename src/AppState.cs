using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace ClassPicker
{
    public class Pos
    {
        public int x { get; set; }
        public int y { get; set; }
        /// <summary>窗口宽高。0 表示没手动调过，按模式用默认尺寸。</summary>
        public int w { get; set; }
        public int h { get; set; }
        /// <summary>记录尺寸时是否大屏模式，切模式后不套用另一种模式的尺寸。</summary>
        public bool big { get; set; }
    }

    /// <summary>一个分组：组名 + 组内学生（学生名同时也在总名单里）。</summary>
    public class Group
    {
        public string name { get; set; }
        public string[] members { get; set; }
    }

    /// <summary>
    /// 全部可持久化的设置项。字段名刻意保持小写驼峰，与 1.x 版 state.json 完全兼容，
    /// 升级后原有名单 / 已点记录 / 窗口位置可以直接沿用。
    /// </summary>
    public class AppState
    {
        public string[] names { get; set; }
        public string[] picked { get; set; }

        /* 5.10.21：当前名单是不是「示例01…示例24」。
           新手/演示用，导入或添加自己的名单时会自动置 false；
           界面靠它显示橙色提示条，导出诊断包时也不会把示例当成真名单。 */
        public bool demoList { get; set; }

        // 分组：组内点名用；activeGroup 为空串表示「全部」
        public Group[] groups { get; set; }
        public string activeGroup { get; set; }

        // 点名
        public bool noRepeat { get; set; }
        public int multi { get; set; }

        // 窗口
        public bool big { get; set; }
        public bool alwaysOnTop { get; set; }

        // 悬浮球
        public bool snap { get; set; }
        public bool autoHide { get; set; }

        // 启动
        public bool autoStart { get; set; }

        // 声音
        public bool sound { get; set; }
        public double volume { get; set; }

        /// <summary>批注时在屏幕上画触点圆圈（调试用，默认关）。</summary>
        public bool showTouch { get; set; }

        /// <summary>智能图形（5.10.8）：抬笔时把歪线/歪圈/歪方换成规整图形。</summary>
        public bool smartShape { get; set; }

        /// <summary>批注笔的粗细档位（5.10.11）：0 最细 / 1 中 / 2 粗，默认最细。</summary>
        public int inkWidth { get; set; }

        /* ---------------- 自动更新（5.10.12） ----------------
           检查到新版就后台下载，退出软件时静默安装——
           这样"自动"不会变成"上课上到一半软件重启"。 */
        /// <summary>自动下载（默认开）。</summary>
        public bool autoDownloadUpdate { get; set; }
        /// <summary>已下载、待安装的安装包路径（退出时装）。</summary>
        public string pendingInstaller { get; set; }
        /// <summary>待安装包的版本号，用于启动时校验是否还有效。</summary>
        public string pendingVersion { get; set; }

        /// <summary>上次处理「课堂批注」桌面快捷方式的版本号（5.10.16）。
        /// 按版本记：每次装完新版本补一次，用户自己删掉的不会天天重建。</summary>
        public string shortcutVer { get; set; }

        /* ---------------- 检查更新（5.10.7） ----------------
           不依赖服务器：读 GitHub 仓库的 version.json，安装包放发行版。
           仓库固定叫 classroom-toolbox，用户只需要填自己的 GitHub 用户名。 */
        /// <summary>GitHub 用户名（空 = 没配更新源，不检查）。</summary>
        public string updateOwner { get; set; }
        /// <summary>启动后是否后台自动检查一次。</summary>
        public bool autoCheckUpdateOn { get; set; }
        /// <summary>用户点了"跳过此版本"，不再提示。</summary>
        public string skipVersion { get; set; }
        /// <summary>上次检查的时间（Unix 毫秒），用来避免一天内重复请求。</summary>
        public long lastCheckTick { get; set; }

        /* ---------------- 快捷键（5.10.8） ----------------
           以前写死 Ctrl+Alt+R/1/2/B，撞了输入法/录屏就只能认命。
           存字符串（"Ctrl+Alt+R"），解析见 Hotkey.cs，非法值回落到默认。 */
        public string hkToggle { get; set; }
        public string hkPick1 { get; set; }
        public string hkMulti { get; set; }
        public string hkAnno { get; set; }

        /// <summary>音量默认值的迁移批次：0/缺省 = 老数据（0.9），1 = 已迁到 20%。</summary>
        public int volRev { get; set; }

        // 倒计时（timerPreset 是老字段，单位分钟；timerPresetSec 是精确到秒的新字段）
        public int timerPreset { get; set; }
        public int timerPresetSec { get; set; }

        public Pos bounds { get; set; }
        /// <summary>大屏模式下的窗口位置与尺寸（2.12.1 起按模式分开记，互不覆盖）。</summary>
        public Pos boundsBig { get; set; }
        /// <summary>小屏模式下的窗口位置与尺寸。</summary>
        public Pos boundsStd { get; set; }
        public Pos ballPos { get; set; }

        /// <summary>
        /// 界面缩放比例（3.1.0 起）。0 = 自动（按屏幕工作区推算），
        /// 大于 0 表示用户手动锁定的档位，如 1.15。
        /// </summary>
        public double uiScale { get; set; }

        /// <summary>
        /// 课堂批注文件的根目录（5.8.2）。空 = 用默认目录（图片\课堂批注）。
        /// 只影响之后保存的批注，已有文件不会迁移。
        /// </summary>
        public string annotateRoot { get; set; }

        /// <summary>
        /// 手掌擦除校准（5.9.4）：手指/手掌的触点面积，以及校准时的屏幕尺寸。
        /// 换分辨率后尺寸不一致就不再使用，回退到自动学习。
        /// </summary>
        public int palmCalFinger { get; set; }
        public int palmCalPalm { get; set; }
        public int palmCalW { get; set; }
        public int palmCalH { get; set; }

        /// <summary>取某个模式记住的窗口位置尺寸；没有就回退到旧版共用的 bounds。</summary>
        public Pos BoundsFor(bool big)
        {
            var p = big ? boundsBig : boundsStd;
            if (p != null) return p;
            // 旧版本只有一份 bounds，且里面记了它是哪个模式的
            if (bounds != null && bounds.big == big) return bounds;
            return null;
        }

        public AppState()
        {
            // 与 1.6 版默认值保持一致
            noRepeat = true;
            multi = 3;
            big = true;
            alwaysOnTop = true;
            snap = true;
            autoHide = true;
            autoStart = true;
            sound = true;
            volume = 0.3;                              // 5.10.15：默认 30%（5.9.5 起一路是 20%）
            autoCheckUpdateOn = true;                  // 更新检查默认开，但没配更新源时不会发请求
            smartShape = true;                         // 智能图形默认开：认不出来就原样保留，不会画坏
            autoDownloadUpdate = true;                 // 有新版就后台下好，退出时装
            hkToggle = Hotkey.DefaultToggle;
            hkPick1 = Hotkey.DefaultPick1;
            hkMulti = Hotkey.DefaultMulti;
            hkAnno = Hotkey.DefaultAnno;
            timerPreset = 3;
            timerPresetSec = 180;

            /* 5.9.5：出厂自带一组实测校准（85 英寸 4K 一体机：手指 800×400、手掌约 1.52 万×1.17 万）。
               屏幕尺寸记 0 表示"所有分辨率通用"；老师自己再校准一次会覆盖成实测值。 */
            palmCalFinger = 320000;
            palmCalPalm = 160000000;
            palmCalW = 0;
            palmCalH = 0;
            groups = new Group[0];
            activeGroup = "";
        }

        // 数据目录名。5.3.0 起软件叫「课堂工具箱」，更早叫过「点名计时」「随机点名」。
        // 改名不能丢数据：新目录不存在时按由近到远的顺序把老目录整份搬过来。
        private const string NewFolderName = "课堂工具箱";
        private static readonly string[] OldFolderNames = { "点名计时", "随机点名" };

        private static readonly object DirLock = new object();
        private static readonly object SaveLock = new object();
        private static string _dir;

        /// <summary>
        /// 最近一次「读成功 / 写成功」state.json 的时间戳（UTC）。
        /// 用来判断磁盘上的名单是不是被别的窗口 / 进程改过，避免旧副本把新名单盖回去。
        /// </summary>
        public static DateTime Stamp { get; private set; }

        /// <summary>本次启动的名单是从哪儿读出来的（写进启动日志，方便排查）。</summary>
        public static string LoadedFrom { get; private set; } = "";

        /// <summary>上一次保存时，磁盘上的名单比内存里的更新，已经改成磁盘那份。</summary>
        [ScriptIgnore]
        public bool LastSaveAdoptedRoster { get; private set; }

        /// <summary>上一次读 / 写时名单的指纹，用来判断「内存里这份名单是不是我改的」。</summary>
        private static string _rosterSig = "";

        private static string RosterSig(string[] names)
        {
            return names == null ? "" : string.Join("\u0001", names);
        }

        public static string Dir
        {
            get
            {
                if (_dir != null) return _dir;
                lock (DirLock)
                {
                    if (_dir == null) _dir = ResolveDir();
                    return _dir;
                }
            }
        }

        /// <summary>
        /// 新目录不存在就把最近一个老目录的名单 / 设置 / 日志搬过来（老目录原样留着当备份）。
        /// 只搬一次，之后老文件再有变化也不影响新目录。
        /// </summary>
        private static string ResolveDir()
        {
            // 便携模式 / 自测：允许用环境变量把数据目录指到别处（绿色版、U 盘、隔离测试都靠它）。
            // 正常安装的用户不会设置这个变量，走的还是 %APPDATA%\课堂工具箱。
            try
            {
                string custom = Environment.GetEnvironmentVariable("CP_DATA_DIR");
                if (!string.IsNullOrEmpty(custom))
                {
                    custom = custom.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\');
                    Directory.CreateDirectory(custom);
                    return custom;
                }
            }
            catch { }

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string nd = Path.Combine(appData, NewFolderName);

            try
            {
                if (!Directory.Exists(nd))
                {
                    foreach (var oldName in OldFolderNames)
                    {
                        string od = Path.Combine(appData, oldName);
                        if (!Directory.Exists(od)) continue;
                        MigrateFrom(od, nd);
                        break;
                    }
                }
            }
            catch { }

            return nd;
        }

        /// <summary>把老数据目录里的「用户数据」复制到新目录（不含 WebView2 缓存，那个可以重建）。</summary>
        private static void MigrateFrom(string oldDir, string newDir)
        {
            Directory.CreateDirectory(newDir);

            foreach (var f in new[] { "state.json", "state.bak.json", "名单.txt", "error.log" })
            {
                string src = Path.Combine(oldDir, f);
                if (!File.Exists(src)) continue;
                try { File.Copy(src, Path.Combine(newDir, f), false); } catch { }
            }

            string oldLogs = Path.Combine(oldDir, "logs");
            if (!Directory.Exists(oldLogs)) return;
            string newLogs = Path.Combine(newDir, "logs");
            Directory.CreateDirectory(newLogs);
            foreach (var f in Directory.GetFiles(oldLogs, "*.jsonl"))
            {
                try { File.Copy(f, Path.Combine(newLogs, Path.GetFileName(f)), false); } catch { }
            }
        }

        public static string FilePath
        {
            get { return Path.Combine(Dir, "state.json"); }
        }

        /// <summary>上一次成功保存时的自动备份（写坏 / 写丢时用来回滚）。</summary>
        public static string BackupPath
        {
            get { return Path.Combine(Dir, "state.bak.json"); }
        }

        /// <summary>
        /// 纯文本名单（一行一个人，带 BOM，记事本能直接打开）。
        /// 每次保存 state.json 都同步写一份：state.json 万一坏了，名单还能从这里捞回来。
        /// </summary>
        public static string RosterTxtPath
        {
            get { return Path.Combine(Dir, "名单.txt"); }
        }

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        public static AppState Load()
        {
            LoadedFrom = "";

            bool primaryExists = false;
            try { primaryExists = File.Exists(FilePath); } catch { }

            // ---------------- 1) 主文件 ----------------
            AppState s = null;
            bool primaryOk = false;
            if (primaryExists)
            {
                try { Stamp = File.GetLastWriteTimeUtc(FilePath); } catch { }

                string raw = null;
                try { raw = File.ReadAllText(FilePath, Encoding.UTF8); } catch { }
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    try { s = Json.Deserialize<AppState>(raw); } catch { s = null; }
                }
                if (s != null) primaryOk = true;
            }

            // ---------------- 2) 主文件坏了：先用自动备份把设置接上 ----------------
            AppState bak = null;
            if (!primaryOk)
            {
                bak = TryLoadFile(BackupPath);
                if (bak != null) { s = bak; LoadedFrom = "自动备份"; }
            }
            if (s == null) s = new AppState();

            // ---------------- 3) 名单：挑最新、最可靠的那一份 ----------------
            //    主文件正常且有名单 → 就用它；
            //    否则按 名单.txt（每次保存都同步写）→ 自动备份 → 内置默认 的顺序找。
            if (primaryOk && s.names != null)
            {
                LoadedFrom = "state.json";
            }
            else
            {
                var txt = TryReadRosterTxt();
                if (txt != null)
                {
                    s.names = txt;
                    LoadedFrom = "名单.txt";
                }
                else if (s.names == null)
                {
                    if (bak == null) bak = TryLoadFile(BackupPath);
                    if (bak != null && bak.names != null && bak.names.Length > 0)
                    {
                        s.names = bak.names;
                        if (s.groups == null || s.groups.Length == 0) s.groups = bak.groups;
                        if (s.picked == null || s.picked.Length == 0) s.picked = bak.picked;
                        LoadedFrom = "自动备份";
                    }
                    else
                    {
                        // 软件里不再附带任何学生名单：找不到就空着，由用户自己导入
                        s.names = new string[0];
                        LoadedFrom = "空名单";
                    }
                }
                else LoadedFrom = "自动备份";
            }

            if (s.groups == null) s.groups = new Group[0];
            if (s.activeGroup == null) s.activeGroup = "";
            if (s.picked == null) s.picked = new string[0];

            // 名单是从别处捞回来的（或全新电脑）：立刻按标准格式落盘，
            // 下次启动就直接读 state.json；主文件本来就正常时不重复写，避免无谓改动。
            bool recovered = !(primaryOk && LoadedFrom == "state.json");
            if (recovered || !primaryExists) s.Save();

            _rosterSig = RosterSig(s.names);

            // 第一次启动（或纯文本备份被删了）先把备份补上，之后每次保存都会同步更新
            try { if (!File.Exists(RosterTxtPath)) WriteRosterTxt(s.names); } catch { }

            return s;
        }

        public void Save()
        {
            lock (SaveLock)
            {
                string tmp = FilePath + ".tmp";
                try
                {
                    Directory.CreateDirectory(Dir);

                    // 绝不把 names 写成 null：内存里万一丢了名单，沿用磁盘上已有的那一份，
                    // 免得下次启动被「内置默认名单」顶掉。
                    if (names == null)
                    {
                        var keep = ReadNamesFromFile(FilePath) ?? ReadNamesFromFile(BackupPath);
                        names = keep ?? new string[0];
                    }
                    if (picked == null) picked = new string[0];
                    if (groups == null) groups = new Group[0];
                    if (activeGroup == null) activeGroup = "";

                    // 并发保护：本窗口没改过名单、磁盘上的名单却被另一个窗口 / 进程更新过
                    // （例如另一个窗口刚导入完），就以磁盘为准，绝不拿旧副本盖回去。
                    LastSaveAdoptedRoster = false;
                    string mineSig = RosterSig(names);
                    var onDisk = TryLoadFile(FilePath);
                    if (onDisk != null && onDisk.names != null)
                    {
                        string diskSig = RosterSig(onDisk.names);
                        if (mineSig == _rosterSig && diskSig != _rosterSig)
                        {
                            names = onDisk.names;
                            picked = onDisk.picked ?? picked;
                            groups = onDisk.groups ?? groups;
                            activeGroup = onDisk.activeGroup ?? activeGroup;
                            LastSaveAdoptedRoster = true;
                        }
                    }

                    string json = Json.Serialize(this);

                    // 先写临时文件，再原子替换：中途断电 / 杀进程也不会留下半截 state.json
                    File.WriteAllText(tmp, json, new UTF8Encoding(false));

                    if (File.Exists(FilePath))
                    {
                        // 只有「当前文件确实是好的」才覆盖备份：
                        // 万一 state.json 已经被写坏成 0 字节（断电 / 被杀进程），
                        // 绝不能拿这个坏文件把上一份好备份冲掉，否则两条路一起断。
                        try
                        {
                            var cur = new FileInfo(FilePath);
                            if (cur.Length > 0) File.Copy(FilePath, BackupPath, true);
                        }
                        catch { }
                    }

                    try
                    {
                        if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
                        else File.Move(tmp, FilePath);
                    }
                    catch
                    {
                        // Replace 失败（杀软/索引器短暂占用文件是常见原因）时，
                        // 先试「覆盖拷贝」，比「先删原文件再 Move」安全：
                        // 后者一旦 Move 失败（磁盘满等），原文件已经没了。
                        try { File.Copy(tmp, FilePath, true); File.Delete(tmp); }
                        catch
                        {
                            try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { }
                            File.Move(tmp, FilePath);
                        }
                    }

                    try { Stamp = File.GetLastWriteTimeUtc(FilePath); } catch { }
                    _rosterSig = RosterSig(names);
                    WriteRosterTxt(names);
                }
                catch
                {
                    // 存不下不影响使用（但会在界面上提示一次）
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
            }
        }

        // ---------------- 名单文件的读取 / 校验 ----------------

        private static AppState TryLoadFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                string raw = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(raw)) return null;
                return Json.Deserialize<AppState>(raw);
            }
            catch { return null; }
        }

        private static string[] ReadNamesFromFile(string path)
        {
            var s = TryLoadFile(path);
            return s == null ? null : s.names;
        }

        private static string[] TryReadRosterTxt()
        {
            try
            {
                if (!File.Exists(RosterTxtPath)) return null;
                var list = new List<string>();
                foreach (var line in File.ReadAllLines(RosterTxtPath, Encoding.UTF8))
                {
                    var t = (line ?? "").Trim().TrimStart('\uFEFF');
                    if (t.Length == 0) continue;
                    if (list.IndexOf(t) < 0) list.Add(t);
                }
                return list.Count > 0 ? list.ToArray() : null;
            }
            catch { return null; }
        }

        private static void WriteRosterTxt(string[] names)
        {
            try
            {
                if (names == null) return;
                string txt = names.Length == 0 ? "" : string.Join("\r\n", names) + "\r\n";
                string tmp = RosterTxtPath + ".tmp";
                // 带 BOM：记事本 / WPS 打开中文不乱码
                File.WriteAllText(tmp, txt, new UTF8Encoding(true));

                try
                {
                    if (File.Exists(RosterTxtPath)) File.Replace(tmp, RosterTxtPath, null);
                    else File.Move(tmp, RosterTxtPath);
                }
                catch
                {
                    try { File.Copy(tmp, RosterTxtPath, true); File.Delete(tmp); } catch { }
                }
            }
            catch { }
        }

        /// <summary>保存后回读校验：确认名单真的落盘了（数量 + 内容）。</summary>
        public static bool VerifyNamesOnDisk(string[] expect)
        {
            try
            {
                var disk = TryLoadFile(FilePath);
                if (disk == null || disk.names == null) return false;
                if (expect == null) return disk.names.Length == 0;
                if (disk.names.Length != expect.Length) return false;
                for (int i = 0; i < expect.Length; i++)
                    if (!string.Equals(disk.names[i], expect[i], StringComparison.Ordinal)) return false;
                return true;
            }
            catch { return false; }
        }
    }
}
