<p align="center">
  <img src="assets/icon-512.png" width="140" alt="课堂工具箱">
</p>

<h1 align="center">课堂工具箱</h1>

<p align="center">
  面向教室一体机的 Windows 桌面小工具：随机点名 · 分组抽选 · 课堂计时 · 讲台批注
</p>

<p align="center">
  <a href="https://github.com/FunnyTom/classroom-toolbox/releases"><img alt="最新版本" src="https://img.shields.io/badge/version-5.10.11-5b5be0"></a>
  <img alt="平台" src="https://img.shields.io/badge/platform-Windows%207%2B-4f46e5">
  <img alt="运行时" src="https://img.shields.io/badge/.NET-Framework%204.8-512bd4">
</p>

---

## 它能做什么

| 模块 | 说明 |
| --- | --- |
| **随机点名** | 导入 Excel 名单，单人/多人抽选，可设「不重复」；抽选动画与音效可关 |
| **分组抽选** | 按小组抽人，支持导入分组、新建分组、组内抽选 |
| **课堂计时** | 倒计时（预设 + 自定义到秒），到点提示音，可暂停/重置 |
| **讲台批注** | 全屏抓屏批注：六色画笔、三档粗细、笔擦/区域擦/手掌擦、撤销重做、套索搬移、一键擦除、导出 PDF/图片 |
| **悬浮球** | 收成小球贴在屏幕边缘，不挡课件；点一下展开主界面 |
| **全局热键** | `Ctrl+Alt+R` 展开 · `Ctrl+Alt+1` 抽一人 · `Ctrl+Alt+2` 抽多人 · `Ctrl+Alt+B` 批注 |

## 触控笔

批注的书写链路是按「教室一体机 + 红外触控」专门调过的：

- **增量定型**：Catmull-Rom 分段，笔迹定型后只画一次，单帧绘制 0.012ms，与笔画长度无关；
- **One Euro 平滑**：慢速去抖（写字）、快速跟手（连笔），位置与速度共用一个滤波器；
- **笔迹预测**：按速度外推 24ms 补上「输入→上屏」的延迟，急转弯主动放弃；
- **起笔即出墨**：落笔那一下先画圆点，不等第二个采样点；
- **层上擦除**：拖动只掏像素，抬指才算几何，手掌擦除跟手不卡。

## 系统要求

- Windows 7 SP1 / 10 / 11（x64）
- [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)（Win11 自带；Win10 多数已装）
- .NET Framework 4.8（Win10 1903+ / Win11 自带）

## 安装

到 [发行版](https://github.com/FunnyTom/classroom-toolbox/releases) 下载 `ClassroomToolbox-Setup-x.y.z.exe`，双击安装。
装到当前用户目录 `%LOCALAPPDATA%\Programs\课堂工具箱`，不需要管理员权限。

## 从源码构建

```bash
# 需要 .NET SDK（6.0 以上即可，项目目标是 net48）
dotnet build ClassPickerW.csproj -c Release

# 打安装包（需要 NSIS 3.x）
cd build
makensis installer.nsi
```

产物：`bin/Release/net48/课堂工具箱.exe`、`dist/课堂工具箱-安装包-x.y.z.exe`。

## 检查更新

程序启动 10 秒后（可关）读本仓库根目录的 `version.json`，发现有新版本时只在设置页提示，不弹窗。

**更新源已内置**（`FunnyTom/classroom-toolbox`），用户不需要填任何东西；
软件也**不注册任何全局快捷键**，全部操作用触摸或界面按钮完成。

数据源优先走 **jsDelivr CDN**（`cdn.jsdelivr.net/gh/<owner>/classroom-toolbox@main/version.json`），
失败再回落 GitHub raw —— 国内直连 raw.githubusercontent.com 十次有八次超时。

```json
{
  "version": "5.10.11",
  "url": "https://github.com/FunnyTom/classroom-toolbox/releases/download/v5.10.11/ClassroomToolbox-Setup-5.10.11.exe",
  "sha256": "…",
  "notes": "本次更新说明"
}
```

## 隐私

- 名单、分组、设置、批注全部存在本机 `%LOCALAPPDATA%` 与「图片\课堂批注」；
- 程序**不上传**任何学生信息、屏幕内容或使用数据；
- 唯一的网络请求是检查更新（一个 GET，不带任何用户数据），可在设置里关闭。

## 第三方组件

- [Microsoft WebView2](https://learn.microsoft.com/microsoft-edge/webview2/) — 界面内核
- [SheetJS (xlsx)](https://sheetjs.com/) — Excel 解析，Apache-2.0

## 许可

MIT License，详见 [LICENSE](LICENSE)。
