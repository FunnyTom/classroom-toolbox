<#
  发布前检查 · 课堂工具箱
  ------------------------------------------------------------------
  这个脚本只做"读"，不改任何文件。它回答三个问题：
    1. 这个安装包是什么版本、多大、SHA256 多少（发给别人时附上，便于核对）；
    2. 有没有数字签名（没有就会被 SmartScreen 拦）；
    3. 它自己身上有没有"网络标记"（Zone.Identifier）——有标记才会触发 SmartScreen，
       没有标记的 exe 双击是直接运行的。

  用法（在 build 目录下）：
    powershell -ExecutionPolicy Bypass -File 发布前检查.ps1
    powershell -ExecutionPolicy Bypass -File 发布前检查.ps1 -Dist D:\发布
#>
[CmdletBinding()]
param(
    [string]$Dist
)

$ErrorActionPreference = 'Continue'

if (-not $Dist) {
    $Dist = Join-Path (Split-Path -Parent $PSScriptRoot) 'dist'
}

function Say($text, $color) {
    if ($color) { Write-Host $text -ForegroundColor $color } else { Write-Host $text }
}

Say ''
Say '=============================================='
Say ' 课堂工具箱 · 发布前检查'
Say '=============================================='
Say ("  目录：{0}" -f $Dist)
Say ''

if (-not (Test-Path -LiteralPath $Dist)) {
    Say ("  [×] 目录不存在：{0}" -f $Dist) 'Red'
    exit 2
}

$exe = Get-ChildItem -LiteralPath $Dist -Filter '课堂工具箱-安装包-*.exe' -ErrorAction SilentlyContinue |
       Sort-Object LastWriteTime -Descending | Select-Object -First 1

if (-not $exe) {
    Say '  [×] 没有找到「课堂工具箱-安装包-*.exe」，先跑 build\build.ps1 或 makensis。' 'Red'
    exit 2
}

# ---------- 1. 基本信息 ----------
$vi = $exe.VersionInfo
Say '【1】安装包'
Say ("      文件：{0}" -f $exe.Name)
Say ("      大小：{0:N0} 字节（{1:N2} MB）" -f $exe.Length, ($exe.Length / 1MB))
Say ("      修改：{0}" -f $exe.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss'))
Say ("      版本：FileVersion {0} / ProductVersion {1}" -f $vi.FileVersion, $vi.ProductVersion)
Say ("      说明：{0}" -f $vi.FileDescription)

# 版本要和 installer.nsi 里的 APP_VER 对得上，否则装完的"关于"页会和包名不一致
$nsi = Join-Path $PSScriptRoot 'installer.nsi'
$verOk = $true
if (Test-Path -LiteralPath $nsi) {
    $m = Select-String -LiteralPath $nsi -Pattern '^\s*!define\s+APP_VER\s+"([\d\.]+)"' -Encoding UTF8 |
         Select-Object -First 1
    if ($m) {
        $want = $m.Matches[0].Groups[1].Value
        if ($vi.FileVersion -notlike ($want + '*')) {
            Say ("      [×] 与 installer.nsi 的 APP_VER={0} 不一致" -f $want) 'Red'
            $verOk = $false
        } else {
            Say ("      [✓] 与 installer.nsi 的 APP_VER={0} 一致" -f $want) 'Green'
        }
    }
}

# ---------- 2. 签名 ----------
Say ''
Say '【2】数字签名'
$sig = Get-AuthenticodeSignature -LiteralPath $exe.FullName
$signed = ($sig.Status -eq 'Valid')
switch ($sig.Status) {
    'Valid' {
        Say ("      [✓] 已签名：{0}" -f $sig.SignerCertificate.Subject) 'Green'
        Say ("          有效期至 {0}" -f $sig.SignerCertificate.NotAfter.ToString('yyyy-MM-dd'))
    }
    'NotSigned' {
        Say '      [!] 未签名：别的电脑第一次双击会弹「Windows 已保护你的电脑」' 'Yellow'
        Say '          这是唯一不能靠脚本绕过的一步（判定发生在程序启动之前）。'
        Say '          零成本的应对：用「解除锁定并安装.cmd」启动，或按下面【4】的投递方式走。'
    }
    default {
        Say ("      [!] 签名状态：{0}" -f $sig.Status) 'Yellow'
        if ($sig.StatusMessage) { Say ("          {0}" -f $sig.StatusMessage) }
    }
}

# ---------- 3. 网络标记 ----------
Say ''
Say '【3】网络标记（决定会不会触发 SmartScreen）'
$mark = Get-Item -LiteralPath $exe.FullName -Stream Zone.Identifier -ErrorAction SilentlyContinue
if ($mark) {
    $zone = ''
    try { $zone = (Get-Content -LiteralPath ($exe.FullName + ':Zone.Identifier') -ErrorAction Stop) -join ' ' } catch { }
    Say '      [!] 这个文件带网络标记：' 'Yellow'
    Say ("          {0}" -f $zone.Trim())
    Say '          说明它是从网上直接下载到本机的，用户拿到后双击会先被 SmartScreen 拦一次。'
} else {
    Say '      [✓] 无网络标记：双击直接运行，不会触发 SmartScreen' 'Green'
    Say '          注意：这是本机状态。文件一旦被上传到网上、再由浏览器下载回来，'
    Say '          接收方那份就会重新带上标记——标记跟着"下载动作"，不跟着文件内容。'
}

# ---------- 4. 摘要 ----------
Say ''
Say '【4】SHA256（发给别人时一并附上）'
$hash = (Get-FileHash -LiteralPath $exe.FullName -Algorithm SHA256).Hash
Say ("      {0}" -f $hash)
Say ''
Say '      对方收到后可以在 PowerShell 里核对：'
Say ("      Get-FileHash '<安装包路径>' -Algorithm SHA256")

# ---------- 5. 结论 ----------
Say ''
Say '=============================================='
Say ' 结论'
Say '=============================================='
if ($signed -and $verOk) {
    Say '  可以发布：已签名，版本一致。' 'Green'
} elseif ($signed -and -not $verOk) {
    Say '  版本号不一致，先改 installer.nsi 再打包。' 'Red'
} elseif (-not $signed) {
    Say '  可以发布，但接收方第一次运行会有一次 SmartScreen 提示。' 'Yellow'
    Say ''
    Say '  零成本的三种处理（按可靠程度排序）：'
    Say '    1) U 盘 / 局域网共享拷贝：不产生网络标记，双击直接运行，全程无提示；'
    Say '    2) 网盘客户端（不是网页版）：多数客户端写盘时不打标记，效果同上（建议装完问一句"有没有弹提示"）；'
    Say '    3) 网页下载后先跑「解除锁定并安装.cmd」：它先 Unblock-File 再去掉标记再启动，'
    Say '       用户只看到一次普通的"是否运行"确认，看不到 SmartScreen 的整屏拦截。'
    Say ''
    Say '  想彻底没有这一步，只有买代码签名证书（OV 约 150~300 美元/年）并累积信誉，'
    Say '  或发布到 Microsoft Store。自签名证书无效，和未签名的表现完全一样。'
}

if (-not $verOk) { exit 1 }
exit 0
