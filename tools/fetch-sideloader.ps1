<#
.SYNOPSIS
  Fetch the Sideloader CLI (free Apple ID signing for iOS remote control) into the LibrePlay
  data directory. Sideloader is GPL-3.0 and is therefore NOT committed to this MIT repository —
  it is downloaded here and invoked as a separate process (arm's-length aggregation).

.DESCRIPTION
  Downloads the pinned Sideloader Windows CLI, verifies its SHA256, and extracts it to
  %APPDATA%\LibrePlay\sideloader\. Also prints the remaining manual steps (native DLLs) that
  Sideloader needs at runtime and cannot be shipped automatically.

  This is optional. Without it, LibrePlay's free-Apple-ID signing path simply doesn't appear;
  AirPlay mirroring and the manual (.p12 + .mobileprovision) signing path are unaffected.
#>
[CmdletBinding()]
param(
    [string]$Version = '1.0-pre4',
    [string]$ExpectedSha256 = 'c60b7d92c6a5dcc312cb6eb2fe1a855326722aa0b3aebf6827689241dbc0f5a9'
)

$ErrorActionPreference = 'Stop'

$asset = 'sideloader-cli-x86_64-windows-msvc.zip'
$url = "https://github.com/Dadoum/Sideloader/releases/download/$Version/$asset"
$dest = Join-Path $env:APPDATA 'LibrePlay\sideloader'
$zip = Join-Path $env:TEMP $asset

Write-Host "Sideloader $Version  (GPL-3.0 — https://github.com/Dadoum/Sideloader)" -ForegroundColor Cyan
Write-Host "Downloading $url"
Invoke-WebRequest -Uri $url -OutFile $zip

$sha = (Get-FileHash -Algorithm SHA256 -Path $zip).Hash.ToLower()
if ($sha -ne $ExpectedSha256.ToLower()) {
    Remove-Item $zip -Force
    throw "SHA256 mismatch! expected $ExpectedSha256 got $sha — refusing to install."
}
Write-Host "SHA256 verified: $sha" -ForegroundColor Green

New-Item -ItemType Directory -Force -Path $dest | Out-Null
$tmp = Join-Path $env:TEMP 'sideloader-extract'
if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
Expand-Archive -Path $zip -DestinationPath $tmp -Force

# The zip holds sideloader-cli-x86_64-windows-msvc.exe (+ .pdb); normalise the name to sideloader.exe.
$exe = Get-ChildItem -Path $tmp -Filter '*.exe' -Recurse | Select-Object -First 1
if (-not $exe) { throw 'No .exe found in the Sideloader archive.' }
Copy-Item $exe.FullName (Join-Path $dest 'sideloader.exe') -Force
Remove-Item $zip -Force
Remove-Item $tmp -Recurse -Force

# Keep the GPLv3 obligation intact: leave the license + source pointer beside the binary.
@"
Sideloader $Version — GPL-3.0-or-later
Source: https://github.com/Dadoum/Sideloader (release tag $Version)
Full license text: https://www.gnu.org/licenses/gpl-3.0.txt
This binary is used by LibrePlay as a separate, unmodified process. LibrePlay itself is MIT.
"@ | Set-Content -Encoding utf8 (Join-Path $dest 'SIDELOADER-LICENSE.txt')

Write-Host "Installed to $dest\sideloader.exe" -ForegroundColor Green
Write-Host ''
Write-Host 'REMAINING MANUAL STEP — native runtime libraries' -ForegroundColor Yellow
Write-Host 'Sideloader needs MSVC builds of these DLLs beside sideloader.exe, plus the'
Write-Host 'Microsoft Visual C++ Redistributable installed:'
Write-Host '  - libimobiledevice + libplist (2.2/2.3)  — see the libimobiledevice-win32 project'
Write-Host '  - OpenSSL                                 — https://slproweb.com/products/Win32OpenSSL.html'
Write-Host "Place the .dll files in: $dest"
Write-Host 'On first sign-in Sideloader downloads Apple''s ADI libraries automatically.'
Write-Host ''
Write-Host 'Then in LibrePlay: Remote control (iOS) card -> Set up -> Use a free Apple ID.'
