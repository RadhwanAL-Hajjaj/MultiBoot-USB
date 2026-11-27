<#
  Boots a MultiBoot VHDX in a throwaway Hyper-V VM (must run elevated), drives it with keystrokes and saves
  screenshots. The VHDX is attached through a differencing disk, so the original is never modified.
  Steps: "wait:N", "shot:name", "key:enter|down|up|esc|f10|shift-f10", "type:text" (text + Enter)
#>
param(
    [string]$Vhd,
    # Boot a physical disk instead (pass-through). It must be offline on the host; the caller handles that.
    [int]$PhysicalDisk = -1,
    [Parameter(Mandatory)][string]$OutDir,
    [ValidateSet(1, 2)][int]$Generation = 2,
    [string[]]$Steps = @("wait:20", "shot:menu"),
    [string]$Name = "MultiBoot-Test-$(Get-Random)"
)
$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force $OutDir | Out-Null
Start-Transcript -Path (Join-Path $OutDir "hyperv-test.log") -Force | Out-Null
Add-Type -AssemblyName System.Drawing
$ns = "root\virtualization\v2"
$diff = Join-Path $OutDir "$Name-diff.vhdx"

function Get-Keyboard($vm) { Get-CimInstance -Namespace $ns -ClassName Msvm_Keyboard | Where-Object SystemName -eq $vm.Id }
function Send-Key([int]$vk, [int]$modifier = 0) {
    $kb = Get-Keyboard $script:vm
    if ($modifier) { Invoke-CimMethod -InputObject $kb -MethodName PressKey -Arguments @{ keyCode = [uint32]$modifier } | Out-Null }
    Invoke-CimMethod -InputObject $kb -MethodName TypeKey -Arguments @{ keyCode = [uint32]$vk } | Out-Null
    if ($modifier) { Invoke-CimMethod -InputObject $kb -MethodName ReleaseKey -Arguments @{ keyCode = [uint32]$modifier } | Out-Null }
    Start-Sleep -Milliseconds 400
}
function Save-Shot([string]$label) {
    $vmms = Get-CimInstance -Namespace $ns -ClassName Msvm_VirtualSystemManagementService
    $vssd = Get-CimInstance -Namespace $ns -ClassName Msvm_VirtualSystemSettingData |
        Where-Object { $_.ConfigurationID -eq $script:vm.Id -and $_.VirtualSystemType -eq "Microsoft:Hyper-V:System:Realized" }
    $w = 1024; $h = 768
    $r = Invoke-CimMethod -InputObject $vmms -MethodName GetVirtualSystemThumbnailImage -Arguments @{ TargetSystem = $vssd; WidthPixels = [uint16]$w; HeightPixels = [uint16]$h }
    $data = [byte[]]$r.ImageData
    $pin = [Runtime.InteropServices.GCHandle]::Alloc($data, "Pinned")
    try {
        $bmp = [Drawing.Bitmap]::new($w, $h, $w * 2, [Drawing.Imaging.PixelFormat]::Format16bppRgb565, $pin.AddrOfPinnedObject())
        $file = Join-Path $OutDir "$label.png"; $bmp.Save($file, [Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
        Write-Host "screenshot $file"
    } finally { $pin.Free() }
}

$vkMap = @{ enter = 0x0D; down = 0x28; up = 0x26; esc = 0x1B; f10 = 0x79; tab = 0x09; space = 0x20 }
try {
    if ($PhysicalDisk -ge 0) {
        $pd = Get-Disk -Number $PhysicalDisk
        if (-not $pd.IsOffline) { throw "Disk $PhysicalDisk must be offline on the host for pass-through" }
        if ($pd.IsBoot -or $pd.IsSystem) { throw "Refusing to pass through the boot/system disk" }
        $script:vm = New-VM -Name $Name -Generation $Generation -MemoryStartupBytes 4GB -NoVHD
        $hdd = Add-VMHardDiskDrive -VM $vm -DiskNumber $PhysicalDisk -Passthru
        if ($Generation -eq 2) { Set-VMFirmware -VM $vm -FirstBootDevice $hdd }
        Write-Host "Pass-through physical disk $PhysicalDisk ($($pd.FriendlyName), $([math]::Round($pd.Size/1GB,1)) GB)"
    } else {
        if (-not $Vhd) { throw "Give -Vhd or -PhysicalDisk" }
        if (Test-Path $diff) { Remove-Item $diff -Force }
        New-VHD -Path $diff -ParentPath $Vhd -Differencing | Out-Null
        $script:vm = New-VM -Name $Name -Generation $Generation -MemoryStartupBytes 4GB -VHDPath $diff
    }
    Set-VMProcessor -VM $vm -Count 2
    if ($Generation -eq 2) { Set-VMFirmware -VM $vm -EnableSecureBoot Off }
    Set-VM -VM $vm -AutomaticCheckpointsEnabled $false
    # The parent VHDX may still be held briefly after Dismount-DiskImage / diskpart detach: retry the start
    foreach ($attempt in 1..6) {
        try { Start-VM -VM $vm -ErrorAction Stop; break }
        catch { if ($attempt -eq 6) { throw }; Write-Host "Start-VM attempt $attempt failed ($($_.Exception.Message.Split([Environment]::NewLine)[0])); retrying in 10 s"; Start-Sleep 10 }
    }
    Write-Host "Started $Name (Gen $Generation) on $diff"
    foreach ($s in $Steps) {
        $kind, $arg = $s.Split(":", 2)
        switch ($kind) {
            "wait" { Start-Sleep -Seconds ([double]$arg) }
            "shot" { Save-Shot $arg }
            "key" {
                if ($arg -like "shift-*") { Send-Key $vkMap[$arg.Substring(6)] 0x10 } else { Send-Key $vkMap[$arg] }
            }
            "type" {
                Invoke-CimMethod -InputObject (Get-Keyboard $vm) -MethodName TypeText -Arguments @{ asciiText = $arg } | Out-Null
                Start-Sleep -Milliseconds 300; Send-Key 0x0D
            }
        }
    }
    Write-Host "STEPS DONE"
}
catch { Write-Host "FAILED: $_" }
finally {
    if ($script:vm) { Stop-VM -VM $vm -TurnOff -Force -ErrorAction SilentlyContinue; Remove-VM -VM $vm -Force -ErrorAction SilentlyContinue }
    if (Test-Path $diff) { Remove-Item $diff -Force -ErrorAction SilentlyContinue }
    Write-Host "Cleaned up VM and differencing disk"
    Stop-Transcript | Out-Null
}
