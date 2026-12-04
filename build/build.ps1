# =============================================================================
#  Classroom Toolbox - build & release script
#
#  Steps:
#    1) dotnet build (Release)
#    2) optionally Authenticode-sign the app exe
#    3) makensis -> installer exe
#    4) optionally sign the installer
#    5) verify signatures + write SHA256SUMS.txt
#
#  Usage (no signing, just build):
#      powershell -ExecutionPolicy Bypass -File build\build.ps1
#
#  Usage (signing configured once in build\sign.config.json):
#      copy build\sign.config.sample.json build\sign.config.json
#      # 填 pfxPath / pfxPassword（或 certThumbprint），然后：
#      powershell -ExecutionPolicy Bypass -File build\build.ps1
#
#  Usage (override on the command line):
#      powershell -ExecutionPolicy Bypass -File build\build.ps1 `
#          -PfxPath D:\keys\classroom.pfx -PfxPassword "******"
#
#  Notes:
#    * Sign the exe BEFORE makensis so the installer carries a signed payload.
#    * Sign the installer AFTER makensis. Otherwise SmartScreen/UAC shows
#      "Unknown publisher" even though the app itself is signed.
#    * A valid CA-issued certificate (OV/EV) is the only way to remove the
#      SmartScreen warning on machines that have never seen this software.
#      Self-signed certificates make it worse - do not ship them.
#    * The uninstaller is generated at install time. To sign it as well,
#      uncomment !uninstfinalize in build\installer.nsi.
# =============================================================================

param(
    [string]$Configuration = "Release",
    [string]$PfxPath = "",
    [string]$PfxPassword = "",
    [string]$CertThumbprint = "",
    [string]$TimestampUrl = "",
    [string]$SignConfig = "",
    [switch]$SkipInstaller,
    [switch]$SkipSign
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $root "ClassPickerW.csproj"
$nsi  = Join-Path $root "build\installer.nsi"
$dist = Join-Path $root "dist"
$bin  = Join-Path $root "bin\$Configuration\net48"
$appExe = Join-Path $bin "课堂工具箱.exe"

# ---------------------------------------------------------------- 签名配置
# build\sign.config.json 存在时自动读入；命令行参数优先。
# 换电脑 / 换证书只要改一个 json，不用动脚本。
$script:SignToolPath = ""
if (-not $SignConfig) { $SignConfig = Join-Path $PSScriptRoot "sign.config.json" }
if (Test-Path $SignConfig) {
    try {
        $cfg = Get-Content $SignConfig -Raw -Encoding UTF8 | ConvertFrom-Json
        if (-not $PfxPath -and $cfg.pfxPath) { $PfxPath = [string]$cfg.pfxPath }
        if (-not $PfxPassword -and $cfg.pfxPassword) { $PfxPassword = [string]$cfg.pfxPassword }
        if (-not $CertThumbprint -and $cfg.certThumbprint) { $CertThumbprint = [string]$cfg.certThumbprint }
        if (-not $TimestampUrl -and $cfg.timestampUrl) { $TimestampUrl = [string]$cfg.timestampUrl }
        if ($cfg.signtool) { $script:SignToolPath = [string]$cfg.signtool }
        Write-Host "  [sign] config loaded: $SignConfig" -ForegroundColor DarkGray
    } catch {
        Write-Host "  [sign] sign.config.json 读取失败，按未配置处理：$($_.Exception.Message)" -ForegroundColor Yellow
    }
}
if (-not $TimestampUrl) { $TimestampUrl = "http://timestamp.digicert.com" }

function Find-SignTool {
    if ($script:SignToolPath -and (Test-Path $script:SignToolPath)) { return $script:SignToolPath }
    $cmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $kits = "C:\Program Files (x86)\Windows Kits\10\bin"
    if (Test-Path $kits) {
        $hit = Get-ChildItem $kits -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
               Where-Object { $_.FullName -match "\\x64\\" } |
               Sort-Object FullName -Descending | Select-Object -First 1
        if ($hit) { return $hit.FullName }
    }
    return $null
}

function Find-MakeNsis {
    if ($env:NSIS_HOME) {
        $p = Join-Path $env:NSIS_HOME "makensis.exe"
        if (Test-Path $p) { return $p }
    }
    $cmd = Get-Command makensis.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    foreach ($p in @("C:\Program Files (x86)\NSIS\makensis.exe", "C:\Program Files\NSIS\makensis.exe")) {
        if (Test-Path $p) { return $p }
    }
    return $null
}

function Sign-File([string]$path) {
    if ($SkipSign -or (-not $PfxPath -and -not $CertThumbprint)) {
        Write-Host "  [sign] skipped (no certificate supplied)" -ForegroundColor Yellow
        return
    }
    $signtool = Find-SignTool
    if (-not $signtool) { throw "signtool.exe not found. Install the Windows SDK signing tools." }

    $args = @("sign", "/fd", "sha256", "/tr", $TimestampUrl, "/td", "sha256")
    if ($PfxPath) {
        $args += @("/f", $PfxPath)
        if ($PfxPassword) { $args += @("/p", $PfxPassword) }
    } else {
        $args += @("/sha1", $CertThumbprint)
    }
    $args += $path
    & $signtool @args
    if ($LASTEXITCODE -ne 0) { throw "signtool failed on $path" }
    Write-Host "  [sign] ok: $path" -ForegroundColor Green
}

function Verify-File([string]$path) {
    if ($SkipSign -or (-not $PfxPath -and -not $CertThumbprint)) { return }
    $signtool = Find-SignTool
    if (-not $signtool) { return }
    & $signtool verify /pa /v $path | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "signature verification failed: $path" }
    Write-Host "  [verify] ok: $path" -ForegroundColor Green
}

# 安装包文件名里的版本号以 installer.nsi 为准，避免脚本里再抄一份、改漏
$appVer = "0.0.0"
$m = Select-String -Path $nsi -Pattern '!define\s+APP_VER\s+"([^"]+)"' | Select-Object -First 1
if ($m) { $appVer = $m.Matches[0].Groups[1].Value }

Write-Host "== 1/5 build ($appVer) ==" -ForegroundColor Cyan
& dotnet build $proj -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed" }
if (-not (Test-Path $appExe)) { throw "app exe not found: $appExe" }

Write-Host "== 2/5 sign app ==" -ForegroundColor Cyan
Sign-File $appExe

if (-not $SkipInstaller) {
    Write-Host "== 3/5 makensis ==" -ForegroundColor Cyan
    $makensis = Find-MakeNsis
    if (-not $makensis) {
        throw "makensis.exe not found. Install NSIS 3.x or set NSIS_HOME."
    }
    New-Item -ItemType Directory -Force -Path $dist | Out-Null
    Push-Location (Join-Path $root "build")
    try {
        & $makensis "installer.nsi"
        if ($LASTEXITCODE -ne 0) { throw "makensis failed" }
    } finally { Pop-Location }

    $installer = Join-Path $dist "课堂工具箱-安装包-$appVer.exe"
    if (-not (Test-Path $installer)) { throw "installer not found: $installer" }

    Write-Host "== 4/5 sign + verify installer ==" -ForegroundColor Cyan
    Sign-File $installer
    Verify-File $installer
}

Write-Host "== 5/5 checksums ==" -ForegroundColor Cyan
$sums = Join-Path $dist "SHA256SUMS.txt"
Remove-Item $sums -ErrorAction SilentlyContinue
Get-ChildItem $dist -Filter "*.exe" | ForEach-Object {
    $h = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower()
    "{0}  {1}" -f $h, $_.Name | Out-File -FilePath $sums -Encoding utf8 -Append
    Write-Host ("  {0}  {1}" -f $h.Substring(0,16), $_.Name)
}

Write-Host ""
Write-Host "Done. Artifacts in: $dist" -ForegroundColor Green
if (-not $SkipSign -and -not $PfxPath -and -not $CertThumbprint) {
    Write-Host "WARNING: unsigned build." -ForegroundColor Yellow
    Write-Host "  · 未签名的包在其他电脑首次下载/运行会被 SmartScreen 拦截；" -ForegroundColor Yellow
    Write-Host "  · 已装过本软件的电脑也仍可能提示：判定看的是文件哈希与证书信誉，不是本机安装记录；" -ForegroundColor Yellow
    Write-Host "  · 购买 OV/EV 代码签名证书后，把信息填进 build\sign.config.json 再打包即可。" -ForegroundColor Yellow
}
