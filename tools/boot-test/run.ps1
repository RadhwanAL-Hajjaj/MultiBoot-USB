# Builds MBR + GPT test disks (real bootfiles/ bundle, fake ISOs on a MULTIBOOT data volume) and boots them in QEMU.
param([string]$Out = (Join-Path $env:TEMP "multiboot-boot-test"))
$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force $Out | Out-Null
$bundle = (Resolve-Path (Join-Path $PSScriptRoot "..\..\bootfiles")).Path
dotnet run --project (Join-Path $PSScriptRoot "boot-test.csproj") -- $Out $bundle
if ($LASTEXITCODE -ne 0) { throw "image build failed" }
$drive = Join-Path $PSScriptRoot "qemu-drive.ps1"
& $drive -Disk "$Out\qemu-mbr.img" -Firmware bios   -OutPrefix "$Out\bios"   -Steps @("wait:7","shot:menu","key:down","key:ret","wait:1","shot:linux")
& $drive -Disk "$Out\qemu-gpt.img" -Firmware uefi   -OutPrefix "$Out\uefi64" -Steps @("wait:12","shot:menu","key:down","key:ret","wait:1","shot:linux")
& $drive -Disk "$Out\qemu-gpt.img" -Firmware uefi32 -OutPrefix "$Out\uefi32" -Steps @("wait:12","shot:menu","key:down","key:ret","wait:1","shot:linux")
Write-Host "Screenshots in $Out — each *-linux.png should list ubuntu-test.iso and fedora-test.iso."
