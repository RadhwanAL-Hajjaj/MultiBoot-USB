<#
.SYNOPSIS
  Builds a MultiBoot USB release: self-contained single-file builds of the GUI and CLI, the boot files,
  and the Inno Setup installer, plus SHA256SUMS.txt.
  Requires: .NET 8 SDK, Inno Setup 6 (ISCC.exe), and an up-to-date bootfiles/ (tools/build-bootfiles.ps1).
#>
param(
    [string]$RepoUrl = "https://github.com",
    [string]$Iscc
)
$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
Set-Location $root
if (-not (Test-Path "bootfiles\esp\EFI\BOOT\BOOTX64.EFI") -or -not (Test-Path "bootfiles\esp\winpe\mbmount.exe")) {
    throw "bootfiles/ is incomplete — run tools\wimboot\build.sh (WSL) and tools\build-bootfiles.ps1 first"
}
if (-not $Iscc) {
    $Iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
        Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $Iscc) { throw "Inno Setup 6 not found (winget install JRSoftware.InnoSetup)" }
}

Remove-Item -Recurse -Force artifacts -ErrorAction SilentlyContinue
$common = @("-c", "Release", "-r", "win-x64", "--self-contained", "true", "-p:PublishSingleFile=true",
            "-p:IncludeNativeLibrariesForSelfExtract=true", "-p:EnableCompressionInSingleFile=true", "-p:DebugType=none")
dotnet test MultiBoot.sln -c Release | Select-String "Passed!|Failed!"
if ($LASTEXITCODE -ne 0) { throw "tests failed" }
# Separate output folders: MultiBoot.exe and multiboot-cli.exe must not overwrite each other
dotnet publish src\MultiBoot.App\MultiBoot.App.csproj @common -o artifacts\pub-app | Out-Null; if ($LASTEXITCODE) { throw "publish app failed" }
dotnet publish src\MultiBoot.Cli\MultiBoot.Cli.csproj @common -o artifacts\pub-cli | Out-Null; if ($LASTEXITCODE) { throw "publish cli failed" }

$stage = "artifacts\stage"
New-Item -ItemType Directory -Force $stage | Out-Null
Copy-Item artifacts\pub-app\* $stage -Recurse -Force
Copy-Item artifacts\pub-cli\multiboot-cli.exe $stage -Force
foreach ($f in Get-ChildItem bootfiles -Recurse -File) {
    $rel = $f.FullName.Substring($root.Length + 1)
    if ((Get-FileHash $f.FullName).Hash -ne (Get-FileHash (Join-Path $stage $rel)).Hash) { throw "staged $rel differs from bootfiles/" }
}

& $Iscc "/DRepoUrl=$RepoUrl" "installer\MultiBoot.iss" | Select-String "Successful|Error"
if ($LASTEXITCODE -ne 0) { throw "ISCC failed" }

$out = "artifacts\installer"
Compress-Archive -Path "$stage\*" -DestinationPath "$out\MultiBoot-USB-1.0.0-portable-win-x64.zip" -Force
Get-ChildItem $out -File | Where-Object Name -ne "SHA256SUMS.txt" | ForEach-Object {
    "{0}  {1}" -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.Name
} | Set-Content "$out\SHA256SUMS.txt" -Encoding ascii
Get-ChildItem $out -File | ForEach-Object { "{0,-50} {1,12:N0}" -f $_.Name, $_.Length }
