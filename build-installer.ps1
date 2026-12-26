#Requires -Version 7.4
param(
    [switch]$Unsigned,
    [string]$VpkPath = 'vpk',
    [string]$PreviousFull,
    [string]$Output
)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
function Get-PackageInventory($File) {
    $zip=[IO.Compression.ZipFile]::OpenRead($File)
    try {
        $result=[Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $zip.Entries) {
            if (!$entry.Name) { continue }
            $stream=$entry.Open()
            try { $result.Add($entry.FullName.Replace('\','/'),[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))) }
            finally { $stream.Dispose() }
        }
        return $result
    } finally { $zip.Dispose() }
}
$tag = (Get-Content VERSION -Raw).Trim()
if ($tag -notmatch '^v(\d+\.\d+\.\d+)-\d{5}(-preview\.\d+)?$') { throw 'Invalid VERSION' }
$version = $Matches[1] + $Matches[2]
if (!(Select-String -Path Services/Models.cs -SimpleMatch -Pattern "const string Version = ""$tag""") -or
    !(Select-String -Path SweetPotatoClient-Manager.csproj -SimpleMatch -Pattern "<InformationalVersion>$tag</InformationalVersion>")) {
    throw 'Version mismatch'
}
if (!$Output) { $Output = Join-Path $PSScriptRoot "dist/releases/$tag" }
$Output = [IO.Path]::GetFullPath($Output)
if (Test-Path $Output) { throw 'Choose a new empty output path' }
$stage = Join-Path $PSScriptRoot ("dist/stage-" + [guid]::NewGuid().ToString('N'))
$notes = Join-Path $PSScriptRoot "docs/releases/$tag.md"
if (!(Test-Path $notes)) { throw "Missing $notes" }
$toolVersion = (& $VpkPath -h | Out-String)
if ($LASTEXITCODE -or $toolVersion -notmatch '1\.2\.161\b') { throw 'Install vpk 1.2.161' }
dotnet build SweetPotatoClient-Manager.csproj -c Release -r win-x64 -o $stage
if ($LASTEXITCODE) { throw 'Build failed' }
Copy-Item legal (Join-Path $stage 'legal') -Recurse
New-Item -ItemType Directory $Output | Out-Null
$baseVersion = $null
if ($PreviousFull) {
    if ((Split-Path $PreviousFull -Leaf) -notmatch '^SPCM-(.+)-win-x64-full\.nupkg$') { throw 'Bad baseline' }
    $baseVersion = $Matches[1]
    Copy-Item -LiteralPath $PreviousFull -Destination $Output
}
$sign = @()
if (!$Unsigned) {
    $signScript = Join-Path $PSScriptRoot 'signing/sign.ps1'
    $sign = @('--signTemplate', ('pwsh.exe -NoProfile -File "' + $signScript + '" {{file}}'),
        '--signParallel','1','--signExclude','(?i)\.(dll|node|msi)$|(?:createdump|RestartAgent)\.exe$')
    $cert = [Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadPkcs12FromFile(
        "$PSScriptRoot/signing/LiSFeDCo-code-signing.pfx", (Get-Content signing/password.txt -Raw).Trim(),
        [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
    $rsa = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
    $key = [Convert]::ToBase64String($rsa.ExportSubjectPublicKeyInfo())
    if (!(Select-String -Path Services/ReleaseService.cs -SimpleMatch -Pattern $key)) { throw 'Signing key mismatch' }
}
& $VpkPath pack --packId SPCM --packVersion $version --channel win-x64 --runtime win-x64 --packAuthors LiSFeDCo `
    --packTitle '神秘红薯管理器' --mainExe 'SweetPotato Manager.exe' --icon icon.ico --packDir $stage `
    --releaseNotes $notes --outputDir $Output @sign
if ($LASTEXITCODE) { throw 'Velopack failed' }
if ($PreviousFull) { Remove-Item -LiteralPath (Join-Path $Output (Split-Path $PreviousFull -Leaf)) }
$index = Join-Path $Output 'releases.win-x64.json'
$data = Get-Content -LiteralPath $index -Raw | ConvertFrom-Json -AsHashtable
$data.Assets = @($data.Assets | Where-Object { $_.Version -eq $version })
$full = @($data.Assets | Where-Object Type -eq Full)
if ($full.Count -ne 1) { throw 'Expected one full package' }
$data.SpcmTag = $tag
$data.SpcmBase = $baseVersion
$data.SpcmFiles = Get-PackageInventory (Join-Path $Output $full[0].FileName)
$data | ConvertTo-Json -Depth 10 -Compress | Set-Content $index -Encoding utf8NoBOM
$bundle = Join-Path $Output 'SPCM-win-x64-Portable.zip'
$names = (Get-PackageInventory $bundle).Keys
foreach ($file in 'current/SweetPotato Manager.exe','current/Recovery.exe','current/Velopack.dll','current/Assets/spcm-tsnet.exe',
    'current/Assets/spcm-tsnet.LICENSE.txt','current/legal/privacy.html','current/legal/terms.html','Update.exe','.portable') {
    if ($names -notcontains $file) { throw "Missing $file" }
}
if ($names -match '(^|/)(Data|Config|signing)/|\.(pfx|key|log)$') { throw 'Local files found in portable archive' }
if (!$Unsigned) {
    $private = [Security.Cryptography.RSASignaturePadding]::Pkcs1
    [IO.File]::WriteAllBytes("$index.sig",$rsa.SignData([IO.File]::ReadAllBytes($index),'SHA256',$private))
}
$files = Get-ChildItem -LiteralPath $Output -File | Where-Object Name -Match '(\.exe|\.zip|\.nupkg|^releases\.win-x64\.json(\.sig)?)$'
$files | ForEach-Object { (Get-FileHash -LiteralPath $_.FullName).Hash.ToLowerInvariant() + '  ' + $_.Name } |
    Set-Content (Join-Path $Output SHA256SUMS) -Encoding ascii
if (!$Unsigned) {
    [IO.File]::WriteAllBytes("$Output/SHA256SUMS.sig",$rsa.SignData([IO.File]::ReadAllBytes("$Output/SHA256SUMS"),'SHA256',$private))
    $rsa.Dispose()
    $cert.Dispose()
}
Write-Host "Finished $tag in $Output"
