<#
  Elevated diagnostics on VIRTUAL disks only:
   1. multiboot create (no ISOs) on MBR and GPT VHDX files
   2. drive letters right after create (ESP should have none)
   3. detach + re-attach (simulates unplug/replug) and check letters again
   4. MBR only: FormatEx variants via `multiboot diag-format`
#>
param([string]$WorkDir = (Join-Path $PSScriptRoot "..\..\.downloads\vhdtest"))
$ErrorActionPreference = "Stop"
$WorkDir = [IO.Path]::GetFullPath($WorkDir); New-Item -ItemType Directory -Force $WorkDir | Out-Null
$log = Join-Path $WorkDir "diagnose-vhd.log"; Start-Transcript -Path $log -Force | Out-Null
$cli = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\..\src\MultiBoot.Cli\bin\Debug\net8.0-windows\multiboot-cli.exe"))

function Invoke-DiskPart([string[]]$lines) {
    $f = Join-Path $WorkDir "dp.txt"; $lines | Set-Content $f -Encoding ascii
    diskpart /s $f | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "diskpart failed: $($lines -join '; ')" }
}
function Attach([string]$vhd) {
    Invoke-DiskPart @("select vdisk file=`"$vhd`"", "attach vdisk"); Start-Sleep 4
    $d = Get-DiskImage -ImagePath $vhd | Get-Disk
    if ($d.BusType -ne "File Backed Virtual" -or $d.IsBoot -or $d.IsSystem) { throw "Disk $($d.Number) is not a plain VHD — aborting" }
    return $d
}
function Detach([string]$vhd) { Invoke-DiskPart @("select vdisk file=`"$vhd`"", "detach vdisk") }
function Show-Letters([int]$n, [string]$when) {
    Write-Host "--- letters $when"
    Get-Partition -DiskNumber $n | ForEach-Object {
        $v = $_ | Get-Volume -ErrorAction SilentlyContinue
        Write-Host ("  part {0} offset {1,12} type {2,-8} letter '{3}' fs {4} label {5}" -f $_.PartitionNumber, $_.Offset, ($(if ($_.MbrType) { "0x{0:X2}" -f $_.MbrType } else { $_.Type })), $_.DriveLetter, $v.FileSystem, $v.FileSystemLabel)
    }
}

try {
    foreach ($scheme in "mbr", "gpt") {
        $vhd = Join-Path $WorkDir "diag-$scheme.vhdx"
        if (Test-Path $vhd) { try { Dismount-DiskImage -ImagePath $vhd -ErrorAction SilentlyContinue | Out-Null } catch {}; Remove-Item $vhd -Force }
        Invoke-DiskPart @("create vdisk file=`"$vhd`" maximum=2048 type=expandable")
        $d = Attach $vhd
        Write-Host "=== $scheme on disk $($d.Number)"
        try {
            & $cli create --disk $d.Number --scheme $scheme --fs exfat --write --allow-vhd-for-testing --require-bus FileBackedVirtual
            Show-Letters $d.Number "after create"
            if ($scheme -eq "mbr") {
                & $cli diag-format --disk $d.Number --write --allow-vhd-for-testing --require-bus FileBackedVirtual
            }
        } finally { Detach $vhd }
        Start-Sleep 2
        $d = Attach $vhd
        try { Show-Letters $d.Number "after re-attach (replug)" } finally { Detach $vhd }
    }
    Write-Host "ALL DONE"
} catch { Write-Host "FAILED: $_" }
finally { Stop-Transcript | Out-Null }
