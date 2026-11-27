<#
.SYNOPSIS
  Gathers the corresponding source for the GPL components shipped in bootfiles/ (attached to every release):
  GNU GRUB 2.12, Debian grub2 2.12-9+deb13u4 packaging, and wimboot 2.9.0 + the MultiBoot patch. All pinned by SHA-256.
#>
param([string]$OutDir = (Join-Path $PSScriptRoot "..\artifacts\sources"))
$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
New-Item -ItemType Directory -Force $OutDir | Out-Null

function Get-Pinned([string]$File, [string[]]$Urls, [string]$Sha256) {
    if ((Test-Path $File) -and (Get-FileHash $File -Algorithm SHA256).Hash -eq $Sha256) { return }
    foreach ($u in $Urls) { try { Invoke-WebRequest $u -OutFile $File -UseBasicParsing; break } catch { Write-Warning "failed: $u" } }
    $h = (Get-FileHash $File -Algorithm SHA256).Hash
    if ($h -ne $Sha256) { Remove-Item $File -Force; throw "SHA-256 mismatch for $(Split-Path $File -Leaf): $h" }
    Write-Host "  verified $(Split-Path $File -Leaf)"
}
$pool = "https://deb.debian.org/debian/pool/main/g/grub2"
Get-Pinned "$OutDir\grub-2.12.tar.xz" @("https://ftp.gnu.org/gnu/grub/grub-2.12.tar.xz", "https://ftpmirror.gnu.org/grub/grub-2.12.tar.xz") "F3C97391F7C4EAA677A78E090C7E97E6DC47B16F655F04683EBD37BEF7FE0FAA"
Get-Pinned "$OutDir\grub2_2.12-9+deb13u4.dsc" @("$pool/grub2_2.12-9+deb13u4.dsc", "https://snapshot.debian.org/file/724fdac3e57d92355fca60f666698ceebc1e6246") "157C784912981F24499C917B2A25B6AECB9487065156EFBCAE97F58798E97F36"
Get-Pinned "$OutDir\grub2_2.12-9+deb13u4.debian.tar.xz" @("$pool/grub2_2.12-9+deb13u4.debian.tar.xz", "https://snapshot.debian.org/file/f6a0bf4ae129ecabeb0034317955006a776cbd0a") "14C4765993F73966DAD8DDDFF258824FE9336395FD852934D03A062E71248869"
Get-Pinned "$OutDir\syslinux-6.03.tar.xz" @("https://mirrors.edge.kernel.org/pub/linux/utils/boot/syslinux/syslinux-6.03.tar.xz", "https://www.zytor.com/pub/syslinux/syslinux-6.03.tar.xz") "26D3986D2BEA109D5DC0E4F8C4822A459276CF021125E8C9F23C3CCA5D8C850E"

$wb = Join-Path $env:TEMP "mb-wimboot-src"; Remove-Item -Recurse -Force $wb -ErrorAction SilentlyContinue; New-Item -ItemType Directory $wb | Out-Null
Get-Pinned "$wb\wimboot-2.9.0.tar.gz" @("https://github.com/ipxe/wimboot/archive/refs/tags/v2.9.0.tar.gz") "3B83BE6D55CF49A4A997189DBBB048024C5232B0D7F8A45FC864B290DC04A4E5"
Copy-Item "$root\tools\wimboot\*" $wb
@"
wimboot 2.9.0 (https://github.com/ipxe/wimboot, GPL-2.0-or-later) as modified by MultiBoot USB.
Build (Linux): tar -xzf wimboot-2.9.0.tar.gz && python3 apply_patch.py wimboot-2.9.0/src && make -C wimboot-2.9.0/src wimboot.x86_64
"@ | Set-Content "$wb\README.txt"
Compress-Archive -Path "$wb\*" -DestinationPath "$OutDir\wimboot-2.9.0-multiboot-source.zip" -Force
Remove-Item -Recurse -Force $wb
Get-ChildItem $OutDir -File | ForEach-Object { "{0,-45} {1,12:N0}" -f $_.Name, $_.Length }
