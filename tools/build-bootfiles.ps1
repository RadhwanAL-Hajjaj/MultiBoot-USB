<#
.SYNOPSIS
  Builds the bootfiles/ bundle the app writes to the ESP.

.DESCRIPTION
  Inputs (download them yourself, or let -Download fetch them):
    - GNU GRUB for Windows:  https://ftp.gnu.org/gnu/grub/grub-2.12-for-windows.zip  (extract; pass the folder as -GrubDir)
    - iPXE wimboot:          https://github.com/ipxe/wimboot/releases/latest/download/wimboot
    - optional Secure Boot:  -ShimDir containing shimx64.efi + mmx64.efi (Microsoft-signed shim from a distro)

  Output:
    bootfiles/VERSION
    bootfiles/esp/EFI/BOOT/BOOTX64.EFI, BOOTIA32.EFI, BOOTAA64.EFI   (standalone GRUB images, modules embedded)
    bootfiles/esp/wimboot
    bootfiles/bios/boot.img, core.img                                (i386-pc, prefix (,msdos2)/grub)

  With -ShimDir, BOOTX64.EFI becomes shim and GRUB is installed as grubx64.efi next to MokManager (mmx64.efi).
  On first Secure Boot start, enroll the hash of \EFI\BOOT\grubx64.efi in MokManager ("Enroll hash from disk").
#>
param(
    [string]$GrubDir,
    [string]$Wimboot,
    [string]$ShimDir,
    # Output of tools/wimboot/build.sh (WSL or CI): patched wimboot (LoadFile2 initrd for GRUB 2.12 UEFI) + WinPE mbmount.exe
    [string]$NativeDir = (Join-Path $PSScriptRoot "..\.downloads\native-build"),
    [string]$Memdisk = (Join-Path $PSScriptRoot "..\.downloads\syslinux\syslinux-6.03\bios\memdisk\memdisk"),
    # Module folders that override $GrubDir\<platform>. The official grub-2.12-for-windows x86_64-efi modules are
    # broken (they import `_stack_chk_guard`, which the kernel does not export), so x86_64-efi comes from Debian.
    [string]$X64EfiModules,
    [string]$Arm64EfiModules,
    [string]$OutDir = (Join-Path $PSScriptRoot "..\bootfiles"),
    [string]$BundleVersion = "1.0.0",
    [switch]$Download
)
$ErrorActionPreference = "Stop"

# Every downloaded input is pinned by SHA-256 (the exact files that were boot-tested). Debian removes superseded
# packages from its pool, so .debs fall back to snapshot.debian.org's permanent content-addressed archive (by SHA-1).
function Get-Pinned([string]$File, [string[]]$Urls, [string]$Sha256) {
    if (Test-Path $File) {
        if ((Get-FileHash $File -Algorithm SHA256).Hash -eq $Sha256) { return }
        Remove-Item $File -Force
    }
    foreach ($u in $Urls) {
        try { Invoke-WebRequest $u -OutFile $File -UseBasicParsing; break }
        catch { Write-Warning "download failed: $u ($($_.Exception.Message))" }
    }
    if (-not (Test-Path $File)) { throw "could not download $(Split-Path $File -Leaf)" }
    $h = (Get-FileHash $File -Algorithm SHA256).Hash
    if ($h -ne $Sha256) { Remove-Item $File -Force; throw "SHA-256 mismatch for $(Split-Path $File -Leaf): got $h, expected $Sha256" }
    Write-Host "  verified $(Split-Path $File -Leaf)"
}

if ($Download) {
    $dl = Join-Path $PSScriptRoot "..\.downloads"
    New-Item -ItemType Directory -Force $dl | Out-Null
    $zip = Join-Path $dl "grub-2.12-for-windows.zip"
    Get-Pinned $zip @("https://ftp.gnu.org/gnu/grub/grub-2.12-for-windows.zip", "https://ftpmirror.gnu.org/grub/grub-2.12-for-windows.zip") "E98BF808FCB6836A7E50D0F9483900116B28C46C0B9743CC956E314A7FDEA9BD"
    $GrubDir = Join-Path $dl "grub-2.12-for-windows"
    if (-not (Test-Path $GrubDir)) { Expand-Archive $zip -DestinationPath $dl -Force }
    # Stock wimboot 2.9.0 — only used if the patched build in $NativeDir is missing (BIOS only then)
    $Wimboot = Join-Path $dl "wimboot"
    Get-Pinned $Wimboot @("https://github.com/ipxe/wimboot/releases/download/v2.9.0/wimboot") "5F067CCDC4D084D5BF77B6C853BD0F8402DFC2B4CD1B103D358993AE97FAE8E3"

    # Debian GRUB 2.12 EFI module packages (.deb = ar archive; Windows tar/bsdtar reads ar and tar.xz)
    $deb = Join-Path $dl "debian"; New-Item -ItemType Directory -Force $deb | Out-Null
    foreach ($pkg in @(@{ Name = "grub-efi-amd64-bin_2.12-9+deb13u4_amd64.deb"; Platform = "x86_64-efi"; Var = "X64EfiModules";
                          Sha256 = "6C8FC627B5F0886FD785D623BB9A3494BFA44365CFC7186E135601634ADA39F4"; Sha1 = "9ca1329ce3c2d6a276311d695568384adedef085" },
                       @{ Name = "grub-efi-arm64-bin_2.12-9+deb13u4_arm64.deb"; Platform = "arm64-efi";  Var = "Arm64EfiModules";
                          Sha256 = "D2E8AE88EA1ABF550DACAB4747AB88D8C1A91B9AFBD5D234EE76E664CB5D2E86"; Sha1 = "d8d772452c532a2cf934cf44051fef669408b8d1" })) {
        $dir = Join-Path $deb ($pkg.Name.Split("_")[0]); $file = Join-Path $deb $pkg.Name
        New-Item -ItemType Directory -Force $dir | Out-Null
        Get-Pinned $file @("https://deb.debian.org/debian/pool/main/g/grub2/$($pkg.Name)", "https://snapshot.debian.org/file/$($pkg.Sha1)") $pkg.Sha256
        $mods = Join-Path $dir "usr\lib\grub\$($pkg.Platform)"
        if (-not (Test-Path $mods)) {
            tar -xf $file -C $dir
            tar -xf (Get-ChildItem $dir -Filter "data.tar.*" | Select-Object -First 1).FullName -C $dir
        }
        Set-Variable -Name $pkg.Var -Value $mods
    }

    # Syslinux memdisk — BIOS generic ISO boot (loads a whole ISO into memory)
    $sysl = Join-Path $dl "syslinux\syslinux-6.03.tar.xz"
    New-Item -ItemType Directory -Force (Split-Path $sysl) | Out-Null
    Get-Pinned $sysl @("https://mirrors.edge.kernel.org/pub/linux/utils/boot/syslinux/syslinux-6.03.tar.xz",
                       "https://www.zytor.com/pub/syslinux/syslinux-6.03.tar.xz") "26D3986D2BEA109D5DC0E4F8C4822A459276CF021125E8C9F23C3CCA5D8C850E"
    $Memdisk = Join-Path $dl "syslinux\syslinux-6.03\bios\memdisk\memdisk"
    if (-not (Test-Path $Memdisk)) { tar -xf $sysl -C (Split-Path $sysl) "syslinux-6.03/bios/memdisk/memdisk" }
    if ((Get-FileHash $Memdisk -Algorithm SHA256).Hash -ne "3F6CD656B8A14109CD3F906FEE2DD2E75418F983A5E1BFDB64F44F7765588CBB") { throw "memdisk SHA-256 mismatch" }
}if (-not $GrubDir -or -not (Test-Path (Join-Path $GrubDir "grub-mkimage.exe"))) { throw "-GrubDir must point at the extracted grub-*-for-windows folder (grub-mkimage.exe not found)" }

$mkimage = Join-Path $GrubDir "grub-mkimage.exe"
$OutDir = [IO.Path]::GetFullPath($OutDir)
if (Test-Path $OutDir) { Remove-Item -Recurse -Force $OutDir }
$esp = Join-Path $OutDir "esp"; $efiBoot = Join-Path $esp "EFI\BOOT"; $bios = Join-Path $OutDir "bios"
New-Item -ItemType Directory -Force $efiBoot, $bios | Out-Null

$common = @("part_gpt","part_msdos","fat","exfat","ntfs","iso9660","udf","loopback","search","search_label","search_fs_uuid",
            "search_fs_file","configfile","normal","linux","echo","test","regexp","probe","sleep","reboot","halt","ls","cat",
            "minicmd","boot","font","gfxterm","gfxmenu","png","all_video","loadenv")

function Test-StackGuardBug([string]$modDir) {
    # Modules that import the single-underscore symbol abort at boot with "symbol `_stack_chk_guard' not found"
    $bad = Get-ChildItem $modDir -Filter *.mod | Where-Object {
        [regex]::IsMatch([IO.File]::ReadAllText($_.FullName, [Text.Encoding]::Latin1), '(?<!_)_stack_chk_guard') }
    return @($bad).Count
}

function Invoke-MkImage([string]$format, [string]$prefix, [string]$output, [string[]]$modules, [string]$modDir) {
    if (-not $modDir) { $modDir = Join-Path $GrubDir $format }
    if (-not (Test-Path $modDir)) { Write-Warning "GRUB platform $format not found ($modDir) — skipping"; return $false }
    $bad = Test-StackGuardBug $modDir
    if ($bad -gt 0) { throw "$modDir has $bad modules importing _stack_chk_guard (known-broken build). Use -X64EfiModules / -Download." }
    $missing = $modules | Where-Object { -not (Test-Path (Join-Path $modDir "$_.mod")) }
    if ($missing) { Write-Warning "$format lacks modules: $($missing -join ', ') — leaving them out" }
    $modules = $modules | Where-Object { Test-Path (Join-Path $modDir "$_.mod") }
    Write-Host "  $format modules from $modDir"
    & $mkimage -d $modDir -O $format -p $prefix -o $output @modules
    if ($LASTEXITCODE -ne 0) { throw "grub-mkimage $format failed" }
    Write-Host ("  {0,-12} -> {1} ({2:N0} bytes)" -f $format, $output, (Get-Item $output).Length)
    return $true
}

Write-Host "Building GRUB images from $GrubDir"
$x64Target = if ($ShimDir) { Join-Path $efiBoot "grubx64.efi" } else { Join-Path $efiBoot "BOOTX64.EFI" }
Invoke-MkImage "x86_64-efi" "/grub" $x64Target ($common + @("efi_gop","efi_uga","chain")) $X64EfiModules | Out-Null
Invoke-MkImage "i386-efi"   "/grub" (Join-Path $efiBoot "BOOTIA32.EFI") ($common + @("efi_gop","efi_uga","chain")) | Out-Null
Invoke-MkImage "arm64-efi"  "/grub" (Join-Path $efiBoot "BOOTAA64.EFI") ($common + @("efi_gop","chain")) $Arm64EfiModules | Out-Null
if (Invoke-MkImage "i386-pc" "(,msdos2)/grub" (Join-Path $bios "core.img") ($common + @("biosdisk","linux16","vbe","vga","chain"))) {
    Copy-Item (Join-Path $GrubDir "i386-pc\boot.img") (Join-Path $bios "boot.img")
    $coreSectors = [math]::Ceiling((Get-Item (Join-Path $bios "core.img")).Length / 512)
    if ($coreSectors -gt 2047) { throw "core.img is $coreSectors sectors; it must fit in the 2047-sector MBR gap" }
}

if ($ShimDir) {
    Copy-Item (Join-Path $ShimDir "shimx64.efi") (Join-Path $efiBoot "BOOTX64.EFI")
    Copy-Item (Join-Path $ShimDir "mmx64.efi") (Join-Path $efiBoot "mmx64.efi")
    Write-Host "  Secure Boot: shim installed as BOOTX64.EFI; enroll grubx64.efi's hash in MokManager on first boot."
}

if (Test-Path (Join-Path $NativeDir "wimboot")) {
    Copy-Item (Join-Path $NativeDir "wimboot") (Join-Path $esp "wimboot")
    Write-Host "  wimboot: patched build from $NativeDir (UEFI LoadFile2 initrd)"
} elseif ($Wimboot) {
    Copy-Item $Wimboot (Join-Path $esp "wimboot")
    Write-Warning "Using stock wimboot: Windows ISOs will not boot under UEFI with GRUB 2.12 (run tools/wimboot/build.sh)"
} else { Write-Warning "No wimboot: Windows ISOs will not boot" }
$winpe = Join-Path $esp "winpe"; New-Item -ItemType Directory -Force $winpe | Out-Null
foreach ($h in "mbmount.exe", "mbmount32.exe") {
    if (Test-Path (Join-Path $NativeDir $h)) { Copy-Item (Join-Path $NativeDir $h) $winpe; Write-Host "  winpe/$h copied" }
    else { Write-Warning "winpe/$h missing: Windows Setup will not find install.wim (run tools/wimboot/build.sh)" }
}

if ($Memdisk -and (Test-Path $Memdisk)) {
    Copy-Item $Memdisk (Join-Path $esp "memdisk"); Write-Host "  memdisk copied (BIOS generic ISO boot)"
} else { Write-Warning "memdisk missing: Utilities/Antivirus ISOs with no recognised layout will not boot on BIOS" }

$grubVer = (& $mkimage --version) -replace '.*\(GRUB\)\s*', ''
"$BundleVersion grub-$grubVer" | Set-Content -NoNewline (Join-Path $OutDir "VERSION")
Write-Host "Bundle written to $OutDir ($(Get-Content (Join-Path $OutDir 'VERSION')))"
