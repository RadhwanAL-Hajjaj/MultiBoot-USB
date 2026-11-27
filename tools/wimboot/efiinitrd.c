/*
 * MultiBoot addition to wimboot (GPL-2.0-or-later, same licence as wimboot).
 *
 * Accept the initrd from the Linux EFI "LoadFile2" initrd protocol.
 *
 * GRUB 2.12+ boots EFI-stub images via LoadImage/StartImage and no longer passes the initrd in memory; instead it
 * installs EFI_LOAD_FILE2_PROTOCOL on a device path consisting of a single vendor media node with
 * LINUX_EFI_INITRD_MEDIA_GUID. Stock wimboot 2.9.0 does not look for it and falls back to scanning the file system
 * it was loaded from (the ESP), finds no boot files and dies. Here we fetch the cpio ("newc:") archive GRUB built,
 * and register its members exactly like efi_extract() registers files from a file system.
 */

#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "wimboot.h"
#include "vdisk.h"
#include "cpio.h"
#include "efi.h"
#include "efifile.h"
#include "efiinitrd.h"

/** Linux initrd media device path vendor GUID */
#define MB_LINUX_EFI_INITRD_MEDIA_GUID \
	{ 0x5568e427, 0x68fc, 0x4f3d, \
	  { 0xac, 0x74, 0xca, 0x55, 0x52, 0x31, 0xcc, 0x68 } }

/** EFI_LOAD_FILE2_PROTOCOL GUID */
#define MB_LOAD_FILE2_PROTOCOL_GUID \
	{ 0x4006c0c1, 0xfcb3, 0x403e, \
	  { 0x99, 0x6d, 0x4a, 0x6c, 0x87, 0x24, 0xe0, 0x6d } }

typedef struct mb_load_file2 MB_LOAD_FILE2;
typedef EFI_STATUS ( EFIAPI * MB_LOAD_FILE ) ( MB_LOAD_FILE2 *this,
					       EFI_DEVICE_PATH_PROTOCOL *path,
					       BOOLEAN boot_policy,
					       UINTN *size, VOID *buffer );
struct mb_load_file2 {
	MB_LOAD_FILE load_file;
};

/** Initrd media device path: VenMedia(LINUX_EFI_INITRD_MEDIA_GUID)/End */
static struct {
	VENDOR_DEVICE_PATH vendor;
	EFI_DEVICE_PATH_PROTOCOL end;
} __attribute__ (( packed )) efi_initrd_path = {
	.vendor = {
		.Header = {
			.Type = MEDIA_DEVICE_PATH,
			.SubType = MEDIA_VENDOR_DP,
			.Length = { sizeof ( VENDOR_DEVICE_PATH ), 0 },
		},
		.Guid = MB_LINUX_EFI_INITRD_MEDIA_GUID,
	},
	.end = {
		.Type = END_DEVICE_PATH_TYPE,
		.SubType = END_ENTIRE_DEVICE_PATH_SUBTYPE,
		.Length = { sizeof ( EFI_DEVICE_PATH_PROTOCOL ), 0 },
	},
};

/**
 * Read from in-memory initrd file
 */
static void efi_read_initrd_file ( struct vdisk_file *vfile, void *data,
				   size_t offset, size_t len ) {
	memcpy ( data, ( vfile->opaque + offset ), len );
}

/**
 * Register one cpio member
 */
static int efi_add_initrd_file ( const char *name, void *data, size_t len ) {
	struct vdisk_file *vfile;

	vfile = vdisk_add_file ( name, data, len, efi_read_initrd_file );
	efi_classify_file ( name, vfile );
	return 0;
}

/**
 * Extract files from a LoadFile2 initrd, if the loader provided one
 *
 * @ret found		Non-zero if an initrd was found and extracted
 */
int efi_extract_initrd ( void ) {
	EFI_BOOT_SERVICES *bs = efi_systab->BootServices;
	EFI_GUID load_file2_guid = MB_LOAD_FILE2_PROTOCOL_GUID;
	EFI_DEVICE_PATH_PROTOCOL *path = &efi_initrd_path.vendor.Header;
	EFI_HANDLE handle;
	union {
		MB_LOAD_FILE2 *lf2;
		void *interface;
	} u;
	EFI_PHYSICAL_ADDRESS phys;
	UINTN size = 0;
	void *data;
	EFI_STATUS efirc;

	/* Look for the initrd media device path */
	if ( ( efirc = bs->LocateDevicePath ( &load_file2_guid, &path,
					      &handle ) ) != 0 ) {
		DBG ( "...no LoadFile2 initrd (%#lx)\n",
		      ( ( unsigned long ) efirc ) );
		return 0;
	}
	if ( ( efirc = bs->HandleProtocol ( handle, &load_file2_guid,
					    &u.interface ) ) != 0 ) {
		die ( "Could not open LoadFile2 initrd: %#lx\n",
		      ( ( unsigned long ) efirc ) );
	}

	/* Get size */
	efirc = u.lf2->load_file ( u.lf2, path, FALSE, &size, NULL );
	if ( ( efirc != EFI_BUFFER_TOO_SMALL ) || ( size == 0 ) ) {
		die ( "Could not size LoadFile2 initrd: %#lx\n",
		      ( ( unsigned long ) efirc ) );
	}

	/* Allocate and load */
	if ( ( efirc = bs->AllocatePages ( AllocateAnyPages, EfiLoaderData,
					   EFI_SIZE_TO_PAGES ( size ),
					   &phys ) ) != 0 ) {
		die ( "Could not allocate %#zx bytes for initrd: %#lx\n",
		      ( ( size_t ) size ), ( ( unsigned long ) efirc ) );
	}
	data = ( ( void * ) ( intptr_t ) phys );
	if ( ( efirc = u.lf2->load_file ( u.lf2, path, FALSE, &size,
					  data ) ) != 0 ) {
		die ( "Could not load LoadFile2 initrd: %#lx\n",
		      ( ( unsigned long ) efirc ) );
	}
	printf ( "Using initrd from LoadFile2 (%#zx bytes)\n",
		 ( ( size_t ) size ) );

	/* Extract and register files */
	if ( cpio_extract ( data, size, efi_add_initrd_file ) != 0 )
		die ( "FATAL: could not extract initrd files\n" );
	efi_finish_extract();
	return 1;
}
