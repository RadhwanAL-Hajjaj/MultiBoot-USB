param(
    [Parameter(Mandatory)][string]$Disk,
    [ValidateSet("bios","uefi","uefi32")][string]$Firmware = "bios",
    [string]$OutPrefix,
    # Sequence of steps: "wait:N", "shot:name", "key:down", "key:ret", "key:esc"
    [string[]]$Steps = @("wait:6","shot:menu"),
    [int]$MemoryMB = 512,
    [string]$Format = "raw",
    [switch]$Accel,
    [string]$Cdrom
)
$ErrorActionPreference = "Stop"
$qemuDir = "C:\Program Files\qemu"
$port = Get-Random -Minimum 20000 -Maximum 40000
$exe = if ($Firmware -eq "uefi32") { "qemu-system-i386.exe" } else { "qemu-system-x86_64.exe" }
$qargs = @("-m","$MemoryMB","-smp","2","-display","none","-monitor","tcp:127.0.0.1:${port},server,nowait","-no-reboot",
           "-drive","file=$Disk,format=$Format,if=ide,snapshot=on")
if ($Cdrom) { $qargs += @("-drive","file=$Cdrom,media=cdrom,readonly=on,if=ide") }
if ($Accel) { $qargs = @("-accel","whpx,kernel-irqchip=off","-accel","tcg,thread=multi") + $qargs }
if ($Firmware -eq "uefi") {
    $vars = "$env:TEMP\mb_vars_$port.fd"; Copy-Item "$qemuDir\share\edk2-i386-vars.fd" $vars
    $qargs = @("-machine","q35","-drive","if=pflash,format=raw,readonly=on,file=$qemuDir\share\edk2-x86_64-code.fd",
               "-drive","if=pflash,format=raw,file=$vars") + $qargs
}
if ($Firmware -eq "uefi32") {
    $vars = "$env:TEMP\mb_vars_$port.fd"; Copy-Item "$qemuDir\share\edk2-i386-vars.fd" $vars
    $qargs = @("-machine","q35","-drive","if=pflash,format=raw,readonly=on,file=$qemuDir\share\edk2-i386-code.fd",
               "-drive","if=pflash,format=raw,file=$vars") + $qargs
}
$quoted = $qargs | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }
$p = Start-Process -FilePath "$qemuDir\$exe" -ArgumentList ($quoted -join " ") -PassThru -WindowStyle Hidden
Start-Sleep -Milliseconds 1500
$client = [Net.Sockets.TcpClient]::new("127.0.0.1", $port)
$stream = $client.GetStream(); $w = [IO.StreamWriter]::new($stream); $w.AutoFlush = $true
function Send([string]$cmd) { $w.WriteLine($cmd); Start-Sleep -Milliseconds 300 }
Add-Type -AssemblyName System.Drawing
function Shot([string]$name) {
    $ppm = "$OutPrefix-$name.ppm"; Send "screendump `"$($ppm.Replace('\','/'))`""; Start-Sleep -Milliseconds 700
    $b = [IO.File]::ReadAllBytes($ppm)
    # parse P6 header
    $i = 0; $fields = @()
    while ($fields.Count -lt 4) {
        while ([char]$b[$i] -match '\s') { $i++ }
        $s = $i; while (-not ([char]$b[$i] -match '\s')) { $i++ }
        $fields += [Text.Encoding]::ASCII.GetString($b, $s, $i - $s)
    }
    $i++; $wd = [int]$fields[1]; $ht = [int]$fields[2]
    $bmp = [Drawing.Bitmap]::new($wd, $ht)
    for ($y = 0; $y -lt $ht; $y++) { for ($x = 0; $x -lt $wd; $x++) { $o = $i + 3 * ($y * $wd + $x); $bmp.SetPixel($x, $y, [Drawing.Color]::FromArgb($b[$o], $b[$o+1], $b[$o+2])) } }
    $bmp.Save("$OutPrefix-$name.png"); $bmp.Dispose(); Remove-Item $ppm
    Write-Host "screenshot $OutPrefix-$name.png ($wd x $ht)"
}
try {
    foreach ($s in $Steps) {
        $kind, $arg = $s.Split(":", 2)
        switch ($kind) {
            "wait" { Start-Sleep -Seconds ([double]$arg) }
            "shot" { Shot $arg }
            "key"  { Send "sendkey $arg"; Start-Sleep -Milliseconds 400 }
            "type" {
                foreach ($ch in $arg.ToCharArray()) {
                    $k = switch -CaseSensitive ($ch) {
                        " " { "spc" } ":" { "shift-semicolon" } "(" { "shift-9" } ")" { "shift-0" } "$" { "shift-4" } "=" { "equal" } ";" { "semicolon" } "`"" { "shift-apostrophe" } "\" { "backslash" } "." { "dot" } "-" { "minus" } "/" { "slash" } "_" { "shift-minus" }
                        { $_ -cmatch "[A-Z]" } { "shift-" + $ch.ToString().ToLower() }
                        default { $ch.ToString() }
                    }
                    Send "sendkey $k"
                }
                Send "sendkey ret"; Start-Sleep -Milliseconds 500
            }
        }
    }
} finally {
    Send "quit"; $client.Dispose()
    if (-not $p.HasExited) { $p.Kill() }
}

