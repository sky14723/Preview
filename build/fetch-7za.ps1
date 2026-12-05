# Downloads the official 7-Zip "Extra" package (standalone 7za.exe, LGPL) from the
# ip7z/7zip GitHub releases and places the x64 and arm64 builds in third_party\7za.
# Run once before building locally; CI runs it on every build.
param([string]$Version = 'latest')
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$dest = Join-Path $root 'third_party\7za'
if ((Test-Path "$dest\win-x64\7za.exe") -and (Test-Path "$dest\win-arm64\7za.exe")) {
    Write-Host "7za already present in $dest"
    exit 0
}

$headers = @{ 'User-Agent' = 'preview-build' }
if ($env:GITHUB_TOKEN) { $headers.Authorization = "Bearer $env:GITHUB_TOKEN" }
$api = if ($Version -eq 'latest') { 'https://api.github.com/repos/ip7z/7zip/releases/latest' } else { "https://api.github.com/repos/ip7z/7zip/releases/tags/$Version" }
$release = Invoke-RestMethod -Uri $api -Headers $headers
$asset = $release.assets | Where-Object { $_.name -match '^7z\d+-extra\.7z$' } | Select-Object -First 1
if (-not $asset) { throw "No 7-Zip extra package in release $($release.tag_name)" }
Write-Host "7-Zip $($release.tag_name): $($asset.name)"

$tmp = Join-Path ([IO.Path]::GetTempPath()) ("7za-" + [guid]::NewGuid())
New-Item -ItemType Directory $tmp | Out-Null
$archive = Join-Path $tmp $asset.name
Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $archive -Headers $headers

# A .7z needs 7-Zip to open; use the installed one, or the tiny 7zr.exe from the same release.
$sevenZip = @("$env:ProgramFiles\7-Zip\7z.exe", "${env:ProgramFiles(x86)}\7-Zip\7z.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $sevenZip) {
    $sevenZip = Join-Path $tmp '7zr.exe'
    $zr = $release.assets | Where-Object { $_.name -eq '7zr.exe' } | Select-Object -First 1
    Invoke-WebRequest -Uri $zr.browser_download_url -OutFile $sevenZip -Headers $headers
}

$out = Join-Path $tmp 'x'
& $sevenZip x $archive "-o$out" -y | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Could not unpack $($asset.name)" }

New-Item -ItemType Directory -Force "$dest\win-x64", "$dest\win-arm64" | Out-Null
Copy-Item "$out\x64\7za.exe" "$dest\win-x64\7za.exe" -Force
Copy-Item "$out\arm64\7za.exe" "$dest\win-arm64\7za.exe" -Force
Copy-Item "$out\License.txt" "$dest\License.txt" -Force
Set-Content "$dest\VERSION" $release.tag_name
Remove-Item $tmp -Recurse -Force
Get-ChildItem $dest -Recurse -File | ForEach-Object { "{0,-40} {1,10:N0}" -f $_.FullName.Substring($dest.Length), $_.Length }
