param(
    [switch]$SkipSign,
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $Root

# 版本唯一来源：VERSION；Inno Setup 脚本同步更新，避免安装包版本与程序版本不一致。
$version = (Get-Content (Join-Path $Root "VERSION") -Raw).Trim()
$appVersion = $version.TrimStart("v")
$issPath = Join-Path $Root "SweetPotatoClient-Manager.iss"
$iss = Get-Content -LiteralPath $issPath -Raw
$iss = [regex]::Replace(
    $iss,
    '(?m)^#define MyAppVersion\s+".*"',
    ('#define MyAppVersion "' + $appVersion + '"')
)
Set-Content -LiteralPath $issPath -Value $iss -NoNewline -Encoding utf8
Write-Host "VERSION: $version"
Write-Host "Inno AppVersion synced: $appVersion"

if (-not $SkipPublish) {
    Write-Host "== Publish WinUI application =="
    & (Join-Path $Root "publish.ps1")
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$AppExe = Join-Path $Root "dist\SweetPotatoClient-Manager\SweetPotatoClient-Manager.exe"
if (-not (Test-Path $AppExe)) {
    throw "找不到发布后的 exe：$AppExe"
}

if (-not $SkipSign) {
    Write-Host "== Sign application =="
    & (Join-Path $Root "signing\sign.ps1") $AppExe
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

# Manager 自更新需要目录 zip，且必须在 exe 签名后生成。
$releaseZip = Join-Path $Root ("dist\SweetPotatoClient-Manager-" + $version + ".zip")
if (Test-Path $releaseZip) { Remove-Item $releaseZip -Force }
Compress-Archive -Path (Join-Path $Root "dist\SweetPotatoClient-Manager\*") -DestinationPath $releaseZip -CompressionLevel Optimal
Write-Host "Release zip: $releaseZip"

$iscc = "D:\lsfdc\IDE\Inno Setup 7\ISCC.exe"
if (-not (Test-Path $iscc)) {
    throw "找不到 Inno Setup 7：$iscc"
}

Write-Host "== Compile Inno Setup installer =="
& $iscc (Join-Path $Root "SweetPotatoClient-Manager.iss")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$Installer = Join-Path $Root ("SweetPotato Manager v" + $appVersion + ".exe")
if (-not (Test-Path $Installer)) {
    throw "Inno 未生成安装包：$Installer"
}

if (-not $SkipSign) {
    Write-Host "== Sign installer =="
    & (Join-Path $Root "signing\sign.ps1") $Installer
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$appSize = [math]::Round(((Get-ChildItem (Join-Path $Root "dist\SweetPotatoClient-Manager") -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), 2)
$installerSize = [math]::Round((Get-Item $Installer).Length / 1MB, 2)
Write-Host ""
Write-Host "Output:"
Write-Host "  App:       $AppExe"
Write-Host "  Installer: $Installer"
Write-Host "  App size:  $appSize MB"
Write-Host "  Setup size:$installerSize MB"
Write-Host "  Update zip:$releaseZip"
