# Third-party components

MultiBoot USB is licensed under the GNU General Public License v3.0 or later (see `LICENSE`).
The installer and the `bootfiles/` folder also contain the following separately licensed programs. They are
written to the USB drive's boot partition and run on the target PC; they are not linked into MultiBoot.

| Component | Version | Files | License | Corresponding source |
|---|---|---|---|---|
| GNU GRUB (BIOS i386-pc, UEFI i386-efi images; built with `grub-mkimage` from the official Windows release) | 2.12 | `bios/boot.img`, `bios/core.img`, `esp/EFI/BOOT/BOOTIA32.EFI` | GPL-3.0-or-later | `grub-2.12.tar.xz` from https://ftp.gnu.org/gnu/grub/ (also attached to each GitHub release) |
| GNU GRUB as packaged by Debian (x86_64-efi and arm64-efi modules) | 2.12-9+deb13u4 | `esp/EFI/BOOT/BOOTX64.EFI`, `esp/EFI/BOOT/BOOTAA64.EFI` | GPL-3.0-or-later | Debian source package `grub2` 2.12-9+deb13u4 (https://snapshot.debian.org/package/grub2/2.12-9%2Bdeb13u4/; also attached to each GitHub release) |
| iPXE wimboot, **modified** (LoadFile2 initrd support for GRUB 2.12 UEFI) | 2.9.0 + MultiBoot patch | `esp/wimboot` | GPL-2.0-or-later | upstream `wimboot-2.9.0.tar.gz` (https://github.com/ipxe/wimboot) + `tools/wimboot/` in this repository (attached to each GitHub release) |
| Syslinux memdisk (BIOS generic ISO boot) | 6.03 | `esp/memdisk` | GPL-2.0-or-later | `syslinux-6.03.tar.xz` from kernel.org (also attached to each GitHub release) |
| mbmount (WinPE ISO-attach helper) | 1.0.0 | `esp/winpe/mbmount.exe`, `mbmount32.exe` | GPL-3.0-or-later (part of this project) | `src/native/mbmount/` |
| .NET 8 runtime (bundled in the self-contained executables) | 8.0 | `MultiBoot.exe`, `multiboot-cli.exe` | MIT | https://github.com/dotnet/runtime |

How the boot files are built is documented in `tools/build-bootfiles.ps1` and `tools/wimboot/build.sh`.
"GNU GRUB" and "iPXE" are names of their respective projects; MultiBoot USB is not affiliated with them.
