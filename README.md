# MultiBoot USB — multi-OS bootable USB creator for Windows

Put several unmodified Windows and Linux ISOs on one USB stick and pick one from a boot menu — on legacy BIOS and
UEFI PCs. Ventoy-style layout (large exFAT/NTFS data partition holding raw ISOs + small hidden FAT ESP with
GRUB2/wimboot), with Rufus-style safety (USB drives only, internal disks never offered) and per-ISO Windows Setup
options (skip TPM/Secure Boot checks, no Microsoft account, local account, language, privacy).

## Install

Download **`MultiBoot-USB-Setup-1.0.0.exe`** from the Releases page and run it (Windows 10 1809+ / 11, x64; the app
needs administrator rights because it writes raw disks). A portable zip is also attached. Verify downloads against
`SHA256SUMS.txt`. The installer is not code-signed yet, so Windows SmartScreen may warn — choose *More info → Run anyway*.

**Using it:** pick the USB drive → choose MBR (BIOS + UEFI) or GPT (UEFI) → drag ISOs in (optionally
*Windows options…* per Windows ISO) → untick *Dry run* → **Create USB**. Boot the stick, choose *Windows* or *Linux*
in the menu, then the ISO. **Secure Boot must be off** (bootloaders are not signed yet).

**Erasing:** *Create USB* erases the whole stick. *Update bootloader only* keeps your ISOs.

**Privacy:** this program will not transfer any information to other networked systems unless specifically requested
by the user or the person installing or operating it — no telemetry, update checks or accounts.
**Code signing:** see [CODE_SIGNING.md](CODE_SIGNING.md) (free signing by SignPath.io / SignPath Foundation, pending approval).

Website: https://radhwanal-hajjaj.github.io/MultiBoot-USB/

## Build a release

```powershell
.\tools\build-bootfiles.ps1 -Download        # GRUB + wimboot bundle (needs tools\wimboot\build.sh in WSL first)
.\tools\make-release.ps1 -RepoUrl https://github.com/RadhwanAL-Hajjaj/MultiBoot-USB
```

Produces `artifacts\installer\` (setup .exe, portable zip, SHA256SUMS.txt). Licensing: GPL-3.0-or-later; bundled
GRUB and modified wimboot are listed with their sources in `THIRD-PARTY-NOTICES.md`.

## Build & test

```powershell
dotnet build MultiBoot.sln
dotnet test MultiBoot.sln
```

Run `src/MultiBoot.App/bin/Debug/net8.0-windows/MultiBoot.exe` (prompts for UAC — `requireAdministrator`).
**Dry run is on by default**; un-tick it to actually write a partition table.

## Layout

| Path | What |
|---|---|
| `src/MultiBoot.Core/Disk/DiskEnumerator.cs` | Enumerates `\\.\PhysicalDriveN` via `IOCTL_STORAGE_QUERY_PROPERTY` / geometry / layout IOCTLs; maps volumes → disks. |
| `src/MultiBoot.Core/Disk/DriveSafetyPolicy.cs` | Pure rules: USB bus only, never the Windows/boot/app disk, no empty/tiny media. |
| `src/MultiBoot.Core/Disk/VolumeLocker.cs` | `FSCTL_LOCK_VOLUME` + `FSCTL_DISMOUNT_VOLUME` on every volume of the target, held until disposed. |
| `src/MultiBoot.Core/Disk/LayoutPlanner.cs` | 1 MiB-aligned plan: data partition first, 32–64 MiB ESP at the end (GPT ESP GUID / MBR `0xEF` active). |
| `src/MultiBoot.Core/Disk/DriveLayoutSerializer.cs` | Hand-built x64 `CREATE_DISK` / `DRIVE_LAYOUT_INFORMATION_EX` buffers (offsets unit-tested). |
| `src/MultiBoot.Core/Disk/DiskPartitioner.cs` | Re-validates target + fingerprint, locks, `CREATE_DISK` → `SET_DRIVE_LAYOUT_EX` → `UPDATE_PROPERTIES`. |
| `src/MultiBoot.Core/Iso/IsoInspector.cs` | ISO9660 PVD + UDF VRS parsing, directory probing, OS/distro/arch classification. |
| `src/MultiBoot.Core/Boot/GrubConfigGenerator.cs` | grub.cfg with loopback + `iso-scan/filename=`, `findiso=`, `img_dev=`, `root=live:CDLABEL=`; wimboot for Windows. |
| `src/MultiBoot.Core/Copy/IsoCopier.cs` | Copy with MB/s + ETA progress and SHA-256 verification. |
| `src/MultiBoot.App` | WPF shell: drive bar, scheme/FS options, drag-and-drop ISO queue, grub.cfg export, partition button. |

## Boot files

The app needs a `bootfiles/` bundle (GRUB images + wimboot) at the repo root; it is copied next to the exe on build.

```powershell
.\tools\build-bootfiles.ps1 -Download          # fetches grub-2.12-for-windows.zip (12.7 MB, ftp.gnu.org) + wimboot (76 KB, github.com/ipxe)
.\tools\build-bootfiles.ps1 -GrubDir C:\grub-2.12-for-windows -Wimboot C:\dl\wimboot   # or use files you already have
```

## Status

**Milestone 1 (safe foundation) ✅** — enumeration, safety policy, locking, partition writer, ISO inspector, grub.cfg, copy+SHA-256.

**Milestone 2 (format + bootloader staging) ✅ code / ⚠ not yet hardware-tested**

Bundle built from grub-2.12-for-windows (SHA-256 `E98BF808…A9BD`) + wimboot (`5F067CCD…E8E3`): UEFI x64, UEFI ia32, BIOS, wimboot.
The official Windows GRUB release ships no `arm64-efi`, so ARM64 UEFI needs GRUB built elsewhere.
Verified with GRUB's own tools: `grub-script-check` accepts both generated configs; `grub-fstest` (GRUB's FAT driver)
reads the 32/64 MiB ESP images and a full 1 GiB MBR disk image via `(loop0,msdos2)`, and every file compares
byte-identical (negative controls fail as expected).

**QEMU boot tests (QEMU 11.1, test disks with fake ISOs on a `MULTIBOOT` data volume):**

| Firmware | Disk | Result |
|---|---|---|
| Legacy BIOS (SeaBIOS) | MBR | ✅ MBR boot code → core.img in gap → GRUB menu; boot-time scan lists `/Linux` ISOs; loop-mount + casper detection reached |
| UEFI ia32 (OVMF) | GPT | ✅ GRUB menu incl. UEFI-only entries |
| UEFI x64 (OVMF) | GPT | ✅ GRUB menu + scan; Fedora entry reaches pxeboot branch (label probe OK); Windows entry loads wimboot and requests `bootmgfw.efi` from the ISO |
| UEFI arm64 | — | built (Debian modules), not boot-tested |

The official grub-2.12-for-windows **x86_64-efi** modules are broken: 104 of them import `_stack_chk_guard`, which
the kernel doesn't export ("symbol not found" at boot). `build-bootfiles.ps1 -Download` therefore takes x86_64-efi and
arm64-efi modules from Debian's `grub-efi-amd64-bin` / `grub-efi-arm64-bin` 2.12-9+deb13u4 (SHA-256 `6C8FC627…39F4`,
`D2E8AE88…2E86`), still packed by the same `grub-mkimage.exe`, and refuses any module folder with that defect.

**End-to-end with real ISOs (2026-11-27).** `tools/boot-test/make-vhd-test.ps1` (elevated) creates 4.5 GB VHDX
files and runs the real `multiboot create --write` path on them (partition IOCTLs → raw ESP + BIOS code → exFAT
format → copy + SHA-256). Windows itself mounts the generated ESP as `FAT MBOOT-EFI`. Booted in QEMU:

| ISO (official SHA-256 verified) | BIOS / MBR | UEFI x64 / GPT |
|---|---|---|
| archlinux-2026.11.01-x86_64.iso (`img_dev=` + `img_loop=` on exFAT) | ✅ root shell | ✅ root shell |
| debian-live-13.8.0-amd64-standard.iso (`findiso=` on exFAT) | ✅ user shell | ✅ user shell |

Issues found by this test, all fixed and re-verified (`tools/boot-test/diagnose-vhd.ps1` holds the diagnosis):
- **FormatEx `Done(False)`** — root cause: FormatEx rejects `\\?\Volume{…}\` *with* a trailing backslash (works
  without it, or with a drive letter). Paths are now normalized; the media flag follows the device's RemovableMedia bit
  (a mismatched flag fails with `CantQuickFormat`). `format.com` stays as a fallback.
- **MBR ESP got a drive letter** — Windows assigns one to the `0xEF` partition; it is now removed after create and
  after update, and stayed removed across detach/re-attach on this PC. Another PC may assign one again (MBR has no
  on-disk "no drive letter" attribute); GPT ESPs never get one.
- **SHA-256 verify read the cache** — verification now re-reads with `FILE_FLAG_NO_BUFFERING` into aligned memory.
- **GRUB auto-booted a submenu** — with the default 10 s timeout, GRUB tried to boot the "Windows" submenu and failed
  ("Failed to boot both default and fallback entries"). The scanning menu now waits (`timeout=-1`) unless a default
  entry is configured.

### Milestone 3 — Windows ISOs side by side ✅ (BIOS + UEFI verified in Hyper-V)

| Hyper-V VM | Disk | Result (Windows Server 2025 ISO stored twice; second copy selected) |
|---|---|---|
| Gen 1 (BIOS) | MBR | GRUB → wimboot → WinPE → `mbmount: attached D:\Windows\A-copy-server.iso` → install media on F: → Setup reaches "Select setup option" |
| Gen 2 (UEFI, Secure Boot off) | GPT | GRUB 2.12 → **patched** wimboot (LoadFile2 initrd) → WinPE → ISO attached → install media on D: → Setup "Select language settings" |

Native pieces (built in WSL by `tools/wimboot/build.sh` → `.downloads/native-build`, picked up by `build-bootfiles.ps1`):
- `src/native/mbmount/mbmount.c` → `winpe/mbmount.exe` (x64) and `mbmount32.exe` (x86): `AttachVirtualDisk(ISO, read-only, permanent lifetime)`.
- `tools/wimboot/` — patch to wimboot v2.9.0 (GPL-2.0-or-later; patch sources ship here): fetch the initrd through the
  Linux EFI LoadFile2 protocol and set `MajorImageVersion = 1` so GRUB 2.12 uses LoadImage + LoadFile2.

Build environment: WSL2 distro `MultiBootBuild` imported from Canonical's Ubuntu 24.04 WSL image (root-only, no account),
with `build-essential`, `gcc-mingw-w64`, `python3`.

Test harness lessons: always `dotnet build MultiBoot.sln` (not just `dotnet test`) before the elevated harness, and the
harness passes `--bundle <repo>/bootfiles` — a stale CLI/bundle copy once produced a misleading "old script" result.

<details><summary>Earlier investigation notes</summary>

Design (`Boot/WindowsIsoHook.cs`): GRUB `save_env`s the chosen ISO path into `/MultiBoot/grubenv` on the data partition;
wimboot injects `winpeshl.ini` + `mbsetup.cmd` into WinPE's System32; the script finds the MULTIBOOT volume, reads the
path, attaches that ISO as a virtual DVD and starts Setup. ISOs and boot.wim are never modified.

Verified in a Hyper-V **Gen 1 (BIOS)** VM with the Windows Server 2025 ISO stored twice on the stick: GRUB → wimboot →
WinPE → hook ran → read `D:\Windows\A-copy-server.iso` (the second, selected copy) → Setup started.

Also fixed on the way:
- The inspector now reads **UDF** (`Iso/UdfReader.cs`): Microsoft ISOs keep only a README in ISO9660, so Windows ISOs
  were classified as Unknown and filed under `Utilities/`.
- `\efi\boot\bootx64.efi` on Microsoft ISOs is the "Press any key to boot from CD" stub, not bootmgfw.efi; the menu no
  longer passes it to wimboot (wimboot extracts bootmgfw.efi from boot.wim instead).

Open:
- **ISO attach in WinPE**: `diskpart attach vdisk` rejects .iso ("The parameter is incorrect"). Needs a small native
  helper calling `AttachVirtualDisk(VIRTUAL_STORAGE_TYPE_DEVICE_ISO)` (WinPE has no PowerShell/.NET) — needs a C toolchain.
- **UEFI**: GRUB 2.12 cannot hand files to wimboot v2.9.0 — wimboot's EFI-stub version is 0, so GRUB uses its legacy
  x86 path, but wimboot's bzImage header is protocol 2.03 with no EFI handover entry, and the VM resets. Fix options:
  patch wimboot to accept GRUB's LoadFile2 initrd, or a Ventoy-style EFI virtual-CD driver.
- QEMU here cannot run Windows guests (WHPX is disabled, TCG too slow), so Windows testing uses Hyper-V
  (`tools/boot-test/hyperv-test.ps1`, elevated; throwaway VM on a differencing disk).

</details>

### Milestone 4 — per-ISO Windows Setup options ✅ (windowsPE pass verified in Hyper-V)

`WinSetup/AutounattendGenerator.cs` writes `<name>.iso.unattend.xml` next to the ISO (the ISO is untouched); the WinPE
hook copies it to `X:\unattend.xml` and starts Setup with `/unattend:X:\unattend.xml`. Options (all off by default):

| Option | Answer-file mechanism | Pass |
|---|---|---|
| Skip TPM 2.0 / Secure Boot / RAM / CPU / storage checks | `reg add HKLM\SYSTEM\Setup\LabConfig /v Bypass…Check` | windowsPE |
| No Microsoft account / internet required | `OOBE\BypassNRO = 1`, `HideOnlineAccountScreens`, `HideWirelessSetupInOOBE` | specialize + oobeSystem |
| Local administrator account | `LocalAccount` with **no stored password**; `net user … /logonpasswordchg:yes` at first logon | oobeSystem |
| Skip privacy questions | `ProtectYourPC = 3` | oobeSystem |
| Language / keyboard / time zone | International-Core(-WinPE), `TimeZone` | windowsPE + oobeSystem |

UI: select a Windows ISO → **Windows options…**. CLI: `--win-bypass-checks --win-no-online-account --win-local-user NAME
--win-privacy --win-locale en-US --win-keyboard … --win-timezone …` on `create`, or `multiboot set-unattend --data E:\
--iso Windows/x.iso …` for an ISO already on the stick (no options = remove).

Verified (Hyper-V Gen 2, Server 2025 ISO): hook log "using answer file …unattend.xml", all five LabConfig keys present
in WinPE, and Setup skipped the language/keyboard screens straight to "Select Image" listing the four editions from
install.wim. **Not yet verified on a real install**: the specialize/oobeSystem parts (BypassNRO, local account, privacy,
time zone) only run after Windows is installed, and a Server ISO's OOBE differs from Windows 11's — test with a
Windows 11 ISO + a VM target disk.

### Physical USB stick ✅ (SanDisk 3.2Gen1, 61.5 GB, 2026-11-27)

`multiboot create --scheme mbr --fs exfat` with Arch, Debian live and Windows Server 2025 (9.3 GB at 14–15 MB/s, all
three SHA-256 verified with unbuffered read-back). Booted read-only from `\\.\PhysicalDrive1` in QEMU:
UEFI → GRUB → Arch root shell; BIOS → stick's MBR boot code → GRUB menu → Arch kernel started (slow under TCG).
The Windows path is verified on VHDs in Hyper-V (Hyper-V cannot pass through a removable USB disk: "Not Supported").

Real-hardware bugs found and fixed:
- **ESP write raced Windows' mount**: the ESP volume appeared mid-write and the FAT driver modified it, and the
  read-back ran after the lock was released. Now: wait for the ESP volume, lock it, write **and verify under the lock**.
- **Re-partitioning failed with error 50 (ERROR_NOT_SUPPORTED)** on a stick that still carried a MultiBoot layout.
  Now the first and last MiB are zeroed (as Rufus does) between delete-layout and create-disk; a VHD matrix
  (fresh, MBR→MBR, MBR→GPT, GPT→GPT, GPT→MBR) passes.
- Volume locker skips volumes that vanish mid-run; IOCTL errors carry the Win32 code and message.

Known issue (found on the physical stick): after re-plugging an **MBR** stick, Windows may assign a drive letter to the
hidden boot partition again (the letter removal does not persist across replugs on real USB hardware). Harmless, but the
boot partition shows up in Explorer. GPT sticks are not affected.

Still open for Windows ISOs: Secure Boot (wimboot/GRUB unsigned), ARM64 WinPE helper (needs an aarch64 mingw
toolchain), Windows 7 (no native ISO attach in its WinPE), and testing on a physical USB stick.

**Update bootloader only** was verified on both VHDX layouts: ESP (+ MBR boot code) rewritten and read back, ISO list
(names, sizes, timestamps) identical before/after, and Arch boots afterwards under BIOS and UEFI x64.

The CLI (`src/MultiBoot.Cli`, `multiboot.exe list|inspect|detect|create|update-bootloader`) is dry run unless `--write`.
`--allow-vhd-for-testing` admits only attached VHD/VHDX files (bus FileBackedVirtual), never internal disks;
`--require-bus` adds a hard bus-type assertion for scripted runs.

Re-run the boot tests any time (needs QEMU: `winget install SoftwareFreedomConservancy.QEMU`):

```powershell
.\tools\boot-test\run.ps1
```

| Path | What |
|---|---|
| `Fat/FatImageBuilder.cs`, `Fat/FatReader.cs` | In-memory FAT16 ESP image (LFN, subdirs, 2 FATs) and a reader for detection/verification. |
| `Boot/BootBundle.cs` | Loads `bootfiles/` (UEFI x64/ia32/arm64 GRUB, BIOS boot.img/core.img, wimboot, optional shim). |
| `Boot/EspImageFactory.cs` | ESP = bundle + `grub/grub.cfg` + `MBOOT.VER` version stamp. |
| `Boot/BiosBootInstaller.cs` | grub-setup equivalent: patches boot.img into the MBR and core.img into the 1 MiB gap (MBR disks). |
| `Boot/GrubConfigGenerator.GenerateDynamic` | Boot-time scan of `/Windows /Linux /Utilities /Antivirus` and root; distro detected by probing the loop-mounted ISO; per-ISO persistence via `/persistence/<isoname>/`. |
| `Disk/VolumeFormatter.cs` | exFAT/NTFS quick format through `fmifs!FormatEx`, with cluster size. |
| `Disk/RawDisk.cs` | Sector-aligned raw I/O that refuses writes outside explicitly allowed boot regions. |
| `UsbBuilder.cs` | Full create (partition → ESP + BIOS code → format → folders → copy+verify), **Update bootloader only** (ESP + MBR code only, data untouched), and installed-version detection. |

Secure Boot: `-ShimDir` installs a Microsoft-signed shim + MokManager; enroll the GRUB hash on first boot. Kernels must
also be trusted by shim (distro-signed kernels need that distro's shim) — full Secure Boot support is still open.

Remaining, in suggested order:

3. **Windows side-by-side** — virtual-DVD hook injected into `boot.wim` in memory so Setup finds the right `install.wim`.
4. **Per-ISO autounattend.xml** (TPM/SecureBoot/RAM bypass, BypassNRO, local account) delivered in-memory via wimboot `newc:`.
5. **Linux persistence** `.dat` image creation (ext4 inside a file).
6. **Bad-block / fake-capacity check**, USB speed (2.0/3.x) via `IOCTL_USB_GET_NODE_CONNECTION_INFORMATION_EX`.
7. **QEMU "Test boot"** — launch `qemu-system-x86_64` with OVMF against the raw `\\.\PhysicalDriveN` (read-only snapshot).

Known limitations: Thunderbolt NVMe enclosures report bus type NVMe and are therefore hidden (by design for now);
ISO file names with spaces are rejected by the grub.cfg generator (they break `iso-scan/filename=`).
