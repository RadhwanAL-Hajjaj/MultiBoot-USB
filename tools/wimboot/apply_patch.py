#!/usr/bin/env python3
"""
Apply the MultiBoot changes to a pristine wimboot v2.9.0 source tree (GPL-2.0-or-later).

  1. efiinitrd.c/.h  : fetch the initrd via the Linux EFI LoadFile2 protocol (GRUB 2.12+)
  2. efifile.c       : split file classification + post-processing out of efi_extract() so efiinitrd.c can reuse it
  3. efimain.c       : try the LoadFile2 initrd before scanning the boot file system
  4. elf2efi.c       : MajorImageVersion = 1 so GRUB 2.12 uses LoadImage + LoadFile2 instead of its legacy
                       x86 path (which jumps to a non-existent EFI handover entry in wimboot's 2.03 bzImage header)
  5. Makefile        : build efiinitrd.o

Usage: apply_patch.py <wimboot-2.9.0/src>
Every edit asserts that the exact original text is present, so a mismatched source version fails loudly.
"""
import pathlib, shutil, sys

src = pathlib.Path(sys.argv[1])
here = pathlib.Path(__file__).resolve().parent


def edit(name, old, new, count=1):
    p = src / name
    text = p.read_text()
    n = text.count(old)
    if n != count:
        sys.exit(f"{name}: expected {count} occurrence(s) of:\n{old}\nfound {n}")
    p.write_text(text.replace(old, new))
    print(f"patched {name}")


# 1. new files
shutil.copy(here / "efiinitrd.c", src / "efiinitrd.c")
(src / "efiinitrd.h").write_text(
    "#ifndef _EFIINITRD_H\n#define _EFIINITRD_H\n\n"
    "/** @file EFI LoadFile2 initrd support (MultiBoot) */\n\n"
    "extern int efi_extract_initrd ( void );\n\n#endif /* _EFIINITRD_H */\n")
print("added efiinitrd.c, efiinitrd.h")

# 2. efifile.c — make classification and the post-processing reusable
edit("efifile.h",
     "extern void efi_extract ( EFI_HANDLE handle );",
     "extern void efi_extract ( EFI_HANDLE handle );\n"
     "extern void efi_classify_file ( const char *name, struct vdisk_file *vfile );\n"
     "extern void efi_finish_extract ( void );")

edit("efifile.c",
     "/** bootmgfw_EX.efi file */\nstruct vdisk_file *bootmgfw_ex;\n",
     "/** bootmgfw_EX.efi file */\nstruct vdisk_file *bootmgfw_ex;\n\n"
     "/** WIM file and boot<arch>.efi file found during extraction */\n"
     "static struct vdisk_file *efi_wim;\nstatic struct vdisk_file *efi_bootarch;\n")

edit("efifile.c",
     "\tstruct vdisk_file *wim = NULL;\n\tstruct vdisk_file *bootarch = NULL;\n",
     "")

old_classify = """		/* Check for special-case files */
		if ( wcscasecmp ( wname, efi_bootarch_wname() ) == 0 ) {
			DBG ( "...found bootloader file %ls\\n", wname );
			bootarch = vfile;
		} else if ( wcscasecmp ( wname, L"bootmgfw.efi" ) == 0 ) {
			DBG ( "...found bootloader file %ls\\n", wname );
			bootmgfw = vfile;
		} else if ( wcscasecmp ( wname, L"bootmgfw_EX.efi" ) == 0 ) {
			DBG ( "...found bootloader file %ls\\n", wname );
			bootmgfw_ex = vfile;
		} else if ( wcscasecmp ( wname, L"BCD" ) == 0 ) {
			DBG ( "...found BCD\\n" );
			vdisk_patch_file ( vfile, efi_patch_bcd );
		} else if ( wcscasecmp ( ( wname + ( wcslen ( wname ) - 4 ) ),
					 L".wim" ) == 0 ) {
			DBG ( "...found WIM file %ls\\n", wname );
			wim = vfile;
		}
	}
"""
edit("efifile.c", old_classify, "\t\t/* Check for special-case files */\n\t\tefi_classify_file ( name, vfile );\n\t}\n")

old_tail = """	/* Use only boot<arch>.efi if provided */
	if ( bootarch ) {"""
tail_start = (src / "efifile.c").read_text().index(old_tail)
text = (src / "efifile.c").read_text()
tail_end = text.index("}\n", text.index('die ( "FATAL: no bootloader file found\\n" );')) + 2  # closes the if
tail = text[tail_start:tail_end]
text = text[:tail_start] + "\tefi_finish_extract();\n" + text[tail_end:]
tail = tail.replace("bootarch", "efi_bootarch").replace("( wim", "( efi_wim").replace("( ! wim", "( ! efi_wim") \
           .replace("if ( wim )", "if ( efi_wim )").replace("wim_add_file ( wim,", "wim_add_file ( efi_wim,") \
           .replace("vdisk_patch_file ( wim,", "vdisk_patch_file ( efi_wim,").replace("wim_add_files ( wim,", "wim_add_files ( efi_wim,") \
           .replace("if ( wim && ", "if ( efi_wim && ")
helpers = """
/**
 * Classify an extracted file (bootloader, BCD, WIM)
 *
 * @v name		File name
 * @v vfile		Virtual file
 */
void efi_classify_file ( const char *name, struct vdisk_file *vfile ) {
	size_t len = strlen ( name );

	if ( strcasecmp ( name, efi_bootarch_name() ) == 0 ) {
		DBG ( "...found bootloader file %s\\n", name );
		efi_bootarch = vfile;
	} else if ( strcasecmp ( name, "bootmgfw.efi" ) == 0 ) {
		DBG ( "...found bootloader file %s\\n", name );
		bootmgfw = vfile;
	} else if ( strcasecmp ( name, "bootmgfw_EX.efi" ) == 0 ) {
		DBG ( "...found bootloader file %s\\n", name );
		bootmgfw_ex = vfile;
	} else if ( strcasecmp ( name, "BCD" ) == 0 ) {
		DBG ( "...found BCD\\n" );
		vdisk_patch_file ( vfile, efi_patch_bcd );
	} else if ( ( len >= 4 ) &&
		    ( strcasecmp ( ( name + len - 4 ), ".wim" ) == 0 ) ) {
		DBG ( "...found WIM file %s\\n", name );
		efi_wim = vfile;
	}
}

/**
 * Finish extraction: pick bootloader, process WIM, check we can boot
 */
void efi_finish_extract ( void ) {
""" + tail + "}\n"
(src / "efifile.c").write_text(text + helpers)
print("patched efifile.c (efi_classify_file, efi_finish_extract)")

# 3. efimain.c
edit("efimain.c", '#include "efiboot.h"\n', '#include "efiboot.h"\n#include "efiinitrd.h"\n')
edit("efimain.c",
     "\t/* Extract files from file system */\n\tefi_extract ( loaded.image->DeviceHandle );\n",
     "\t/* Extract files from a LoadFile2 initrd (GRUB 2.12+), else from the file system */\n"
     "\tif ( ! efi_extract_initrd() )\n\t\tefi_extract ( loaded.image->DeviceHandle );\n")

# 4. elf2efi.c
edit("elf2efi.c",
     ".MinorLinkerVersion = 42,\n",
     ".MinorLinkerVersion = 42,\n\t\t\t/* MultiBoot: advertise LoadFile2 initrd support (GRUB 2.12+) */\n\t\t\t.MajorImageVersion = 1,\n",
     count=(src / "elf2efi.c").read_text().count(".MinorLinkerVersion = 42,\n"))

# 5. Makefile
edit("Makefile", "OBJECTS += paging.o memmap.o\n", "OBJECTS += paging.o memmap.o efiinitrd.o\n")
print("done")
