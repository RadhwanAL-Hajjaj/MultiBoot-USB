<#
  End-to-end write-path test on VIRTUAL disks only (must run elevated).
  For each scheme: create a VHDX, attach it, run `multiboot create --write` with real ISOs, detect, detach.
  Never touches physical disks: the VHD's disk number comes from Get-DiskImage, its bus type is checked here,
  and the CLI re-checks it with --require-bus FileBackedVirtual.
#>
param(
    [string[]]$Iso,
    [string]$WorkDir = (Join-Path $PSScriptRoot "..\..\.downloads\vhdtest"),
    [string[]]$Schemes = @("mbr", "gpt"),
    [int]$SizeMB = 4608,
    # Re-attach the existing VHDX files and run `multiboot update-bootloader --write` instead of a full create
    [switch]$UpdateOnly,
    # After create, copy the first -Iso again into the same category folder under these names (side-by-side test)
    [string[]]$DuplicateAs = @()
)
$ErrorActionPreference = "Stop"
# pwsh -File passes "a","b" as a single "a,b" string
$Iso = @($Iso | ForEach-Object { $_ -split ',' } | Where-Object { $_ })
foreach ($i in $Iso) { if (-not (Test-Path $i)) { throw "ISO not found: $i" } }
$WorkDir = [IO.Path]::GetFullPath($WorkDir)
New-Item -ItemType Directory -Force $WorkDir | Out-Null
$log = Join-Path $WorkDir "make-vhd-test.log"
Start-Transcript -Path $log -Force | Out-Null
$cli = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\..\src\MultiBoot.Cli\bin\Debug\net8.0-windows\multiboot-cli.exe"))
# Always use the repo's bootfiles, not the copy in the CLI's bin folder (only refreshed when the CLI is rebuilt)
$bundle = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\..\bootfiles"))
# Guard against a stale CLI (dotnet test does not rebuild it): its Core.dll must match the freshly built one
$cliCore = Join-Path (Split-Path $cli) "MultiBoot.Core.dll"
$newest = Get-ChildItem (Join-Path $PSScriptRoot "..\..\src\MultiBoot.Core") -Recurse -Filter *.cs | Sort-Object LastWriteTime | Select-Object -Last 1
if ((Get-Item $cliCore).LastWriteTime -lt $newest.LastWriteTime) { throw "CLI is older than $($newest.Name) — run: dotnet build MultiBoot.sln" }

function Invoke-DiskPart([string[]]$lines) {
    $f = Join-Path $WorkDir "dp.txt"; $lines | Set-Content $f -Encoding ascii
    diskpart /s $f | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "diskpart failed: $($lines -join '; ')" }
}

try {
    foreach ($scheme in $Schemes) {
        $vhd = Join-Path $WorkDir "multiboot-$scheme.vhdx"
        if ($UpdateOnly) {
            Write-Host "=== $scheme : update-bootloader on existing $vhd"
            Invoke-DiskPart @("select vdisk file=`"$vhd`"", "attach vdisk")
            try {
                Start-Sleep 3
                $disk = Get-DiskImage -ImagePath $vhd | Get-Disk
                if ($disk.BusType -ne "File Backed Virtual" -or $disk.IsBoot -or $disk.IsSystem) { throw "Disk $($disk.Number) is not a plain VHD — aborting" }
                $dataVol = (Get-Partition -DiskNumber $disk.Number -PartitionNumber 1 | Get-Volume).Path
                $isoBefore = @(Get-ChildItem -LiteralPath $dataVol -Recurse -File -Filter *.iso | Select-Object FullName, Length, LastWriteTime)
                if ($isoBefore.Count -eq 0) { throw "Could not list ISOs on $dataVol before update" }
                Write-Host "ISOs before: $(($isoBefore | ForEach-Object { Split-Path $_.FullName -Leaf }) -join ', ')"
                & $cli update-bootloader --disk $disk.Number --write --allow-vhd-for-testing --require-bus FileBackedVirtual --bundle $bundle
                if ($LASTEXITCODE -ne 0) { throw "update-bootloader failed ($LASTEXITCODE)" }
                & $cli detect --disk $disk.Number --allow-vhd-for-testing
                $isoAfter = @(Get-ChildItem -LiteralPath $dataVol -Recurse -File -Filter *.iso | Select-Object FullName, Length, LastWriteTime)
                Write-Host ("Data partition ISOs unchanged: {0}" -f ((Compare-Object $isoBefore $isoAfter -Property FullName, Length, LastWriteTime) -eq $null))
                Get-Partition -DiskNumber $disk.Number | ForEach-Object { Write-Host ("  part {0} letter '{1}'" -f $_.PartitionNumber, $_.DriveLetter) }
            } finally { Invoke-DiskPart @("select vdisk file=`"$vhd`"", "detach vdisk") }
            continue
        }
        if (Test-Path $vhd) {
            try { Dismount-DiskImage -ImagePath $vhd -ErrorAction SilentlyContinue | Out-Null } catch {}
            Remove-Item $vhd -Force
        }
        Write-Host "=== $scheme : creating $vhd ($SizeMB MB)"
        Invoke-DiskPart @("create vdisk file=`"$vhd`" maximum=$SizeMB type=expandable", "select vdisk file=`"$vhd`"", "attach vdisk")
        try {
            Start-Sleep 2
            $disk = Get-DiskImage -ImagePath $vhd | Get-Disk
            Write-Host "Attached as disk $($disk.Number), bus '$($disk.BusType)', size $($disk.Size)"
            if ($disk.BusType -ne "File Backed Virtual") { throw "Disk $($disk.Number) is '$($disk.BusType)', not a VHD — aborting" }
            if ($disk.IsBoot -or $disk.IsSystem) { throw "Disk $($disk.Number) is boot/system — aborting" }

            $isoArgs = $Iso | ForEach-Object { "--iso"; $_ }
            & $cli create --disk $disk.Number --scheme $scheme --fs exfat @isoArgs --write --allow-vhd-for-testing --require-bus FileBackedVirtual --bundle $bundle
            if ($LASTEXITCODE -ne 0) { throw "multiboot create failed ($LASTEXITCODE)" }
            & $cli detect --disk $disk.Number --allow-vhd-for-testing
            if ($DuplicateAs.Count -gt 0) {
                $dataVol = (Get-Partition -DiskNumber $disk.Number -PartitionNumber 1 | Get-Volume).Path
                $src = Get-ChildItem -LiteralPath $dataVol -Recurse -Filter (Split-Path $Iso[0] -Leaf) | Select-Object -First 1
                foreach ($n in ($DuplicateAs | ForEach-Object { $_ -split ',' })) {
                    Copy-Item -LiteralPath $src.FullName -Destination (Join-Path $src.DirectoryName $n)
                    Write-Host "Duplicated $($src.Name) as $n"
                }
                Get-ChildItem -LiteralPath $dataVol -Recurse -File | Where-Object Extension -eq ".iso" | ForEach-Object { Write-Host ("  {0}  {1:N0}" -f $_.FullName.Substring($dataVol.Length), $_.Length) }
            }
            Get-Partition -DiskNumber $disk.Number | Format-Table PartitionNumber, Offset, Size, Type, GptType, MbrType -AutoSize | Out-Host
            Get-Partition -DiskNumber $disk.Number | Get-Volume -ErrorAction SilentlyContinue | Format-Table FileSystem, FileSystemLabel, Size, SizeRemaining -AutoSize | Out-Host
        }
        finally {
            Invoke-DiskPart @("select vdisk file=`"$vhd`"", "detach vdisk")
        }
    }
    Write-Host "ALL DONE"
}
catch { Write-Host "FAILED: $_" }
finally { Stop-Transcript | Out-Null }
