param(
    [switch]$Zip
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $Root

Write-Host "Building WinUI 3 Manager..."
dotnet build -c Release -r win-x64
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$Source = Join-Path $Root "bin\Release\net10.0-windows10.0.19041.0\win-x64"
$Target = Join-Path $Root "dist\SweetPotatoClient-Manager"

if (Test-Path $Target) {
    Remove-Item $Target -Recurse -Force
}
New-Item -ItemType Directory -Path $Target -Force | Out-Null
robocopy $Source $Target /MIR /XD (Join-Path $Source "Config") /NFL /NDL /NJH /NJS /NC /NS | Out-Null
if ($LASTEXITCODE -ge 8) { exit $LASTEXITCODE }
Remove-Item (Join-Path $Target "Config") -Recurse -Force -ErrorAction SilentlyContinue

# 随包附带公开条款与隐私声明
$Legal = Join-Path $Root "legal"
if (Test-Path $Legal) { Copy-Item $Legal (Join-Path $Target "legal") -Recurse -Force }

$Size = [math]::Round(((Get-ChildItem $Target -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), 2)
$Count = (Get-ChildItem $Target -Recurse -File | Measure-Object).Count
Write-Host "Output: $Target"
Write-Host "Size: $Size MB / $Count files"

if ($Zip) {
    $Version = (Get-Content -LiteralPath (Join-Path $Root "VERSION") -Raw).Trim()
    $ZipPath = Join-Path $Root "dist\SweetPotatoClient-Manager-$Version.zip"
    if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
    Compress-Archive -Path (Join-Path $Target "*") -DestinationPath $ZipPath -CompressionLevel Optimal
    $ZipSize = [math]::Round((Get-Item $ZipPath).Length / 1MB, 2)
    Write-Host "Zip: $ZipPath ($ZipSize MB)"
}

exit 0
