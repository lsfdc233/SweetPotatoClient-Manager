$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$source = Join-Path $root 'tailscale'
$pkg = Join-Path $source 'cmd\spcm-tsnet'
if (-not (Test-Path (Join-Path $source 'go.mod'))) {
    throw "找不到 Tailscale 源码：$source（需与 Manager 项目同级）"
}
New-Item -ItemType Directory -Path $pkg -Force | Out-Null
Copy-Item (Join-Path $PSScriptRoot 'spcm-tsnet\main.go') (Join-Path $pkg 'main.go') -Force
Push-Location $source
try {
    $env:GOTOOLCHAIN = 'auto'
    & go build -trimpath -ldflags '-s -w' -o (Join-Path $root 'Assets\spcm-tsnet.exe') ./cmd/spcm-tsnet
    if ($LASTEXITCODE -ne 0) { throw 'go build 失败' }
} finally { Pop-Location }
Write-Host "Built: $(Join-Path $root 'Assets\spcm-tsnet.exe')"
