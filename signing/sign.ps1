param(
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$Files
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$SignDir = Join-Path $Root "signing"
$Pfx = Join-Path $SignDir "LiSFeDCo-code-signing.pfx"
$PasswordFile = Join-Path $SignDir "password.txt"

if (-not (Test-Path $Pfx) -or -not (Test-Path $PasswordFile)) {
    & (Join-Path $SignDir "create-cert.ps1")
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$password = (Get-Content -LiteralPath $PasswordFile -Raw).Trim()
if ([string]::IsNullOrWhiteSpace($password)) {
    throw "signing/password.txt 为空"
}

$signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Directory -ErrorAction SilentlyContinue |
    Sort-Object Name -Descending |
    ForEach-Object { Join-Path $_.FullName "x64\signtool.exe" } |
    Where-Object { Test-Path $_ } |
    Select-Object -First 1
if (-not $signtool) {
    throw "找不到 signtool.exe，请安装 Windows SDK Signing Tools"
}

if (-not $Files -or $Files.Count -eq 0) {
    $Files = @(
        (Join-Path $Root "dist\SweetPotatoClient-Manager\SweetPotato Manager.exe"),
        (Join-Path $Root "神秘红薯管理器.exe")
    )
}

foreach ($file in $Files) {
    if (-not (Test-Path $file)) {
        Write-Warning "跳过不存在的文件：$file"
        continue
    }
    Write-Host "Signing: $file"
    & $signtool sign /fd SHA256 /f $Pfx /p $password /tr "http://timestamp.digicert.com" /td SHA256 /v $file
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "带时间戳签名失败，尝试不带时间戳..."
        & $signtool sign /fd SHA256 /f $Pfx /p $password /v $file
        if ($LASTEXITCODE -ne 0) { throw "签名失败：$file" }
    }
    & $signtool verify /pa /v $file
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "签名验证未完全通过（自签名证书在其他电脑仍可能不受信任）：$file"
    }
}
