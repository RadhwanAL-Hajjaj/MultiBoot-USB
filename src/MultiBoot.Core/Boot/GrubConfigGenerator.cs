using System.Text;
using MultiBoot.Core.Iso;

namespace MultiBoot.Core.Boot;

public sealed record BootEntry
{
    /// <summary>Path on the data partition with forward slashes, e.g. "Linux/ubuntu-24.04-desktop-amd64.iso".</summary>
    public required string RelativePath { get; init; }
    public required IsoInfo Info { get; init; }
    public string? Title { get; init; }
    /// <summary>Optional persistence image path on the data partition (casper / Debian-live only).</summary>
    public string? PersistenceDir { get; init; }
}

public sealed record GrubMenuOptions
{
    public int TimeoutSeconds { get; init; } = 10;
    /// <summary>Index into the flattened entry list, or null for the first entry.</summary>
    public int? DefaultEntry { get; init; }
    public string DataVolumeLabel { get; init; } = "MULTIBOOT";
    public bool GroupByFolder { get; init; } = true;
    public string? ThemePath { get; init; }
}

/// <summary>
/// Generates grub.cfg for the ESP. Linux ISOs boot via GRUB loopback + distro-specific ISO-scan parameters.
/// Windows ISOs boot via wimboot (bootmgr/BCD/boot.sdi/boot.wim fed from the loop-mounted ISO).
/// </summary>
public static class GrubConfigGenerator
{
    public static readonly string[] DefaultScanFolders = ["Windows", "Linux", "Utilities", "Antivirus"];

    /// <summary>
    /// Boot-time scanning config: the menu is built by GRUB itself from whatever *.iso files are on the data
    /// partition, and the distro is detected by probing the loop-mounted ISO. The ESP never needs regenerating
    /// when ISOs are added or removed — this is what gets installed on the stick.
    /// </summary>
    public static string GenerateDynamic(GrubMenuOptions? options = null, IReadOnlyList<string>? folders = null)
    {
        options ??= new GrubMenuOptions();
        folders ??= DefaultScanFolders;
        ValidateLabel(options.DataVolumeLabel);
        foreach (var f in folders)
            if (f.Length == 0 || !f.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                throw new ArgumentException($"Folder name not allowed: {f}");

        var sb = new StringBuilder();
        // The top level is only folder submenus, and GRUB cannot auto-boot a submenu ("Failed to boot both default
        // and fallback entries" — seen in QEMU). Without an explicit default, wait for the user.
        AppendHeader(sb, options.DefaultEntry is null ? options with { TimeoutSeconds = -1 } : options);
        string L = options.DataVolumeLabel;
        sb.Append($$"""
            export isopart

            # $1 = ISO path relative to the data partition, e.g. /Linux/ubuntu.iso
            function mb_boot {
                set isofile="$1"
                # re-binding "loop" replaces any previous mapping (deleting it first errors when none exists yet)
                loopback loop ($isopart)$isofile
                regexp --set=1:isoname '/([^/]*)\.[iI][sS][oO]$' "$isofile"
                set persist=""
                if [ -d ($isopart)/persistence/$isoname ]; then set haspersist=1; else set haspersist=0; fi

                if [ -f (loop)/sources/boot.wim ]; then
                    # Hand the ISO path to WinPE (mbsetup.cmd mounts it as a DVD so Setup finds install.wim)
                    set mb_iso="$isofile"
                    if [ -f ($isopart)/MultiBoot/grubenv ]; then save_env -f ($isopart)/MultiBoot/grubenv mb_iso; fi
                    if [ "$grub_platform" = "efi" ]; then
                        linux ($root)/wimboot
                        # Microsoft ISOs have no loose bootmgfw.efi (\efi\boot\bootx64.efi is the "Press any key"
                        # CD stub, NOT the boot manager); without one, wimboot extracts bootmgfw.efi from boot.wim.
                        if [ -f (loop)/efi/microsoft/boot/bootmgfw.efi ]; then
                            initrd newc:bootmgfw.efi:(loop)/efi/microsoft/boot/bootmgfw.efi newc:bcd:(loop)/efi/microsoft/boot/bcd newc:boot.sdi:(loop)/boot/boot.sdi newc:winpeshl.ini:($root)/winpe/winpeshl.ini newc:mbsetup.cmd:($root)/winpe/mbsetup.cmd newc:mbmount.exe:($root)/winpe/mbmount.exe newc:mbmount32.exe:($root)/winpe/mbmount32.exe newc:boot.wim:(loop)/sources/boot.wim
                        else
                            initrd newc:bcd:(loop)/efi/microsoft/boot/bcd newc:boot.sdi:(loop)/boot/boot.sdi newc:winpeshl.ini:($root)/winpe/winpeshl.ini newc:mbsetup.cmd:($root)/winpe/mbsetup.cmd newc:mbmount.exe:($root)/winpe/mbmount.exe newc:mbmount32.exe:($root)/winpe/mbmount32.exe newc:boot.wim:(loop)/sources/boot.wim
                        fi
                    else
                        linux16 ($root)/wimboot
                        initrd16 newc:bootmgr:(loop)/bootmgr newc:bcd:(loop)/boot/bcd newc:boot.sdi:(loop)/boot/boot.sdi newc:winpeshl.ini:($root)/winpe/winpeshl.ini newc:mbsetup.cmd:($root)/winpe/mbsetup.cmd newc:mbmount.exe:($root)/winpe/mbmount.exe newc:mbmount32.exe:($root)/winpe/mbmount32.exe newc:boot.wim:(loop)/sources/boot.wim
                    fi
                elif [ -d (loop)/casper ]; then
                    if [ $haspersist = 1 ]; then set persist="persistent persistent-path=/persistence/$isoname/"; fi
                    if [ -f (loop)/casper/vmlinuz.efi ]; then set k=/casper/vmlinuz.efi; else set k=/casper/vmlinuz; fi
                    if [ -f (loop)/casper/initrd.lz ]; then set i=/casper/initrd.lz; else set i=/casper/initrd; fi
                    linux (loop)$k boot=casper iso-scan/filename=$isofile quiet splash $persist ---
                    initrd (loop)$i
                elif [ -d (loop)/arch ]; then
                    linux (loop)/arch/boot/x86_64/vmlinuz-linux img_dev=/dev/disk/by-label/{{L}} img_loop=$isofile earlymodules=loop
                    initrd (loop)/arch/boot/x86_64/initramfs-linux.img
                elif [ -d (loop)/live ]; then
                    if [ $haspersist = 1 ]; then set persist="persistence persistence-path=/persistence/$isoname/"; fi
                    linux (loop)/live/vmlinuz boot=live components findiso=$isofile quiet splash $persist
                    initrd (loop)/live/initrd.img
                elif [ -d (loop)/boot/x86_64/loader ]; then
                    probe --set=isolabel --label (loop)
                    linux (loop)/boot/x86_64/loader/linux root=live:CDLABEL=$isolabel rd.live.image iso-scan/filename=$isofile
                    initrd (loop)/boot/x86_64/loader/initrd
                elif [ -d (loop)/images/pxeboot ]; then
                    probe --set=isolabel --label (loop)
                    linux (loop)/images/pxeboot/vmlinuz root=live:CDLABEL=$isolabel rd.live.image iso-scan/filename=$isofile quiet
                    initrd (loop)/images/pxeboot/initrd.img
                elif [ -d (loop)/sysresccd ]; then
                    # SystemRescue (archiso, same as Arch): find the data partition by label, loop-mount the ISO.
                    # img_dev + img_loop is what SystemRescue's own loopback.cfg sets; archisolabel alone is not enough.
                    linux (loop)/sysresccd/boot/x86_64/vmlinuz archisobasedir=sysresccd img_dev=/dev/disk/by-label/{{L}} img_loop=$isofile earlymodules=loop
                    initrd (loop)/sysresccd/boot/x86_64/sysresccd.img
                elif [ -f (loop)/boot/grub/loopback.cfg ]; then
                    # The ISO ships its own GRUB loopback config (the author's blessed loop-boot method).
                    # Covers Kaspersky Rescue Disk, Debian, Kali, … — it sets img_dev/img_loop itself.
                    set iso_path="$isofile"
                    export iso_path
                    configfile (loop)/boot/grub/loopback.cfg
                elif [ "$grub_platform" = "efi" -a -f (loop)/efi/boot/bootx64.efi ]; then
                    # Generic UEFI fallback: chainload the ISO's own 64-bit boot manager
                    chainloader (loop)/efi/boot/bootx64.efi
                elif [ "$grub_platform" = "efi" -a -f (loop)/efi/boot/bootia32.efi ]; then
                    chainloader (loop)/efi/boot/bootia32.efi
                elif [ "$grub_platform" = "pc" -a -f ($root)/memdisk ]; then
                    # Generic BIOS fallback: load the whole ISO into memory (needs RAM >= the ISO size)
                    linux16 ($root)/memdisk iso raw
                    initrd16 ($isopart)$isofile
                else
                    echo "MultiBoot: don't know how to boot $isofile"
                    echo "No recognised layout; no (loop)/efi/boot/bootx64.efi to chainload on UEFI, or memdisk missing on BIOS."
                    sleep 8
                fi
            }

            # $1 = folder with leading slash ("/Linux"), or "" for the partition root
            function mb_scan {
                for iso in ($isopart)$1/*.iso ($isopart)$1/*.ISO; do
                    if [ -f "$iso" ]; then
                        regexp --set=1:rel '^\([^)]*\)(/.*)$' "$iso"
                        regexp --set=1:title '/([^/]*)$' "$rel"
                        menuentry "$title" "$rel" { mb_boot "$2" }
                    fi
                done
            }

            if [ -z "$isopart" ]; then
                menuentry "MultiBoot: data partition '{{L}}' not found" { echo "Data partition missing"; sleep 5 }
            fi

            """.Replace("\r\n", "\n"));
        sb.Append('\n');

        foreach (var folder in folders)
            sb.Append($"submenu \"{folder}\" {{ mb_scan /{folder} }}\n");
        sb.Append("mb_scan \"\"\n\n");

        AppendFooter(sb);
        return sb.ToString().Replace("\r\n", "\n");
    }

    private static void AppendHeader(StringBuilder sb, GrubMenuOptions options)
    {
        sb.AppendLine("# Generated by MultiBoot — do not edit by hand; regenerate from the app.");
        sb.AppendLine("insmod part_gpt");
        sb.AppendLine("insmod part_msdos");
        sb.AppendLine("insmod exfat");
        sb.AppendLine("insmod ntfs");
        sb.AppendLine("insmod fat");
        sb.AppendLine("insmod loopback");
        sb.AppendLine("insmod iso9660");
        sb.AppendLine("insmod udf");
        sb.AppendLine("insmod all_video");
        sb.AppendLine($"search --no-floppy --set=isopart --label {options.DataVolumeLabel}");
        sb.AppendLine($"set timeout={Math.Max(-1, options.TimeoutSeconds)}");
        sb.AppendLine($"set default={options.DefaultEntry ?? 0}");
        if (options.ThemePath is { } theme)
        {
            sb.AppendLine("insmod gfxterm");
            sb.AppendLine("terminal_output gfxterm");
            sb.AppendLine($"set theme={Quote(theme)}");
        }
        sb.AppendLine();
    }

    private static void AppendFooter(StringBuilder sb)
    {
        sb.AppendLine("menuentry \"Reboot\" { reboot }");
        sb.AppendLine("menuentry \"Power off\" { halt }");
        sb.AppendLine("if [ \"$grub_platform\" = \"efi\" ]; then");
        sb.AppendLine("    menuentry \"UEFI firmware settings\" { fwsetup }");
        sb.AppendLine("fi");
    }

    /// <summary>Static config listing exactly the given ISOs (useful for preview/export and for fixed-content sticks).</summary>
    public static string Generate(IReadOnlyList<BootEntry> entries, GrubMenuOptions? options = null)
    {
        options ??= new GrubMenuOptions();
        ValidateLabel(options.DataVolumeLabel);
        var sb = new StringBuilder();
        AppendHeader(sb, options);

        if (options.GroupByFolder)
        {
            foreach (var group in entries.GroupBy(e => FolderOf(e.RelativePath)))
            {
                if (group.Key.Length == 0)
                {
                    foreach (var e in group) AppendEntry(sb, e, options, indent: "");
                    continue;
                }
                sb.AppendLine($"submenu {Quote(group.Key)} {{");
                foreach (var e in group) AppendEntry(sb, e, options, indent: "    ");
                sb.AppendLine("}");
                sb.AppendLine();
            }
        }
        else
        {
            foreach (var e in entries) AppendEntry(sb, e, options, indent: "");
        }

        AppendFooter(sb);
        return sb.ToString().Replace("\r\n", "\n");
    }

    private static void AppendEntry(StringBuilder sb, BootEntry e, GrubMenuOptions o, string indent)
    {
        ValidatePath(e.RelativePath);
        string iso = "/" + e.RelativePath.TrimStart('/');
        string title = e.Title ?? $"{e.Info.DisplayName} — {Path.GetFileName(e.RelativePath)}";
        string label = e.Info.VolumeId;
        var body = BodyFor(e, iso, label, o);
        if (body is null)
        {
            sb.AppendLine($"{indent}# Skipped {Quote(iso)}: unrecognized image ({e.Info.VolumeId})");
            return;
        }

        sb.AppendLine($"{indent}menuentry {Quote(title)} {{");
        sb.AppendLine($"{indent}    set isofile={Quote(iso)}");
        sb.AppendLine($"{indent}    loopback loop ($isopart)$isofile");
        foreach (var line in body) sb.AppendLine($"{indent}    {line}");
        sb.AppendLine($"{indent}}}");
    }

    private static IReadOnlyList<string>? BodyFor(BootEntry e, string iso, string label, GrubMenuOptions o)
    {
        string persist(string kind) => e.PersistenceDir is { } dir
            ? kind switch
            {
                "casper" => $" persistent persistent-path={SafeArg(dir)}",
                "live" => $" persistence persistence-path={SafeArg(dir)}",
                _ => "",
            }
            : "";

        switch (e.Info.Distro)
        {
            case Distro.Ubuntu:
            case Distro.Mint:
                return
                [
                    "if [ -f (loop)/casper/vmlinuz.efi ]; then set k=/casper/vmlinuz.efi; else set k=/casper/vmlinuz; fi",
                    "if [ -f (loop)/casper/initrd.lz ]; then set i=/casper/initrd.lz; else set i=/casper/initrd; fi",
                    $"linux (loop)$k boot=casper iso-scan/filename=$isofile quiet splash{persist("casper")} ---",
                    "initrd (loop)$i",
                ];

            case Distro.Debian:
            case Distro.Kali:
                return
                [
                    $"linux (loop)/live/vmlinuz boot=live components findiso=$isofile quiet splash{persist("live")}",
                    "initrd (loop)/live/initrd.img",
                ];

            case Distro.Fedora:
                RequireLabel(label, e);
                return
                [
                    $"linux (loop)/images/pxeboot/vmlinuz root=live:CDLABEL={SafeArg(label)} rd.live.image iso-scan/filename=$isofile quiet",
                    "initrd (loop)/images/pxeboot/initrd.img",
                ];

            case Distro.Arch:
                return
                [
                    $"linux (loop)/arch/boot/x86_64/vmlinuz-linux img_dev=/dev/disk/by-label/{o.DataVolumeLabel} img_loop=$isofile earlymodules=loop",
                    "initrd (loop)/arch/boot/x86_64/initramfs-linux.img",
                ];

            case Distro.OpenSuse:
                RequireLabel(label, e);
                return
                [
                    $"linux (loop)/boot/x86_64/loader/linux root=live:CDLABEL={SafeArg(label)} rd.live.image iso-scan/filename=$isofile",
                    "initrd (loop)/boot/x86_64/loader/initrd",
                ];

            case Distro.WindowsClient:
            case Distro.WindowsServer:
            case Distro.Windows7:
            case Distro.WinPE:
                // wimboot lives at the ESP root. Setup still has to find install.wim — the virtual-DVD hook that
                // makes multiple Windows ISOs coexist is injected into boot.wim at boot (later milestone).
                return
                [
                    "set mb_iso=\"$isofile\"",
                    "if [ -f ($isopart)/MultiBoot/grubenv ]; then save_env -f ($isopart)/MultiBoot/grubenv mb_iso; fi",
                    "if [ \"$grub_platform\" = \"efi\" ]; then",
                    "    linux ($root)/wimboot",
                    "    if [ -f (loop)/efi/microsoft/boot/bootmgfw.efi ]; then",
                    "        initrd newc:bootmgfw.efi:(loop)/efi/microsoft/boot/bootmgfw.efi newc:bcd:(loop)/efi/microsoft/boot/bcd newc:boot.sdi:(loop)/boot/boot.sdi newc:winpeshl.ini:($root)/winpe/winpeshl.ini newc:mbsetup.cmd:($root)/winpe/mbsetup.cmd newc:mbmount.exe:($root)/winpe/mbmount.exe newc:mbmount32.exe:($root)/winpe/mbmount32.exe newc:boot.wim:(loop)/sources/boot.wim",
                    "    else",
                    "        initrd newc:bcd:(loop)/efi/microsoft/boot/bcd newc:boot.sdi:(loop)/boot/boot.sdi newc:winpeshl.ini:($root)/winpe/winpeshl.ini newc:mbsetup.cmd:($root)/winpe/mbsetup.cmd newc:mbmount.exe:($root)/winpe/mbmount.exe newc:mbmount32.exe:($root)/winpe/mbmount32.exe newc:boot.wim:(loop)/sources/boot.wim",
                    "    fi",
                    "else",
                    "    linux16 ($root)/wimboot",
                    "    initrd16 newc:bootmgr:(loop)/bootmgr newc:bcd:(loop)/boot/bcd newc:boot.sdi:(loop)/boot/boot.sdi newc:winpeshl.ini:($root)/winpe/winpeshl.ini newc:mbsetup.cmd:($root)/winpe/mbsetup.cmd newc:mbmount.exe:($root)/winpe/mbmount.exe newc:mbmount32.exe:($root)/winpe/mbmount32.exe newc:boot.wim:(loop)/sources/boot.wim",
                    "fi",
                ];

            default:
                return null;
        }
    }

    internal static string FolderOf(string relativePath)
    {
        var p = relativePath.Replace('\\', '/').Trim('/');
        int slash = p.IndexOf('/');
        return slash < 0 ? "" : p[..slash];
    }

    internal static string Quote(string s)
    {
        if (s.IndexOfAny(['"', '\n', '\r']) >= 0) throw new ArgumentException($"Unsupported character in {s}");
        return "\"" + s.Replace("\\", "\\\\").Replace("$", "\\$") + "\"";
    }

    private static void ValidatePath(string p)
    {
        // Spaces break both GRUB word-splitting of $isofile and the kernel command line (iso-scan/filename=).
        if (p.Contains("..") || p.IndexOfAny(['"', '\n', '\r', '$', '\\', '\'', ' ']) >= 0)
            throw new ArgumentException($"Path not allowed in boot menu (rename the file without spaces/quotes): {p}");
    }

    private static void ValidateLabel(string label)
    {
        if (label.Length is 0 or > 11 || !label.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            throw new ArgumentException("Data volume label must be 1–11 chars of A–Z, 0–9, '_' or '-'");
    }

    private static void RequireLabel(string label, BootEntry e)
    {
        if (string.IsNullOrWhiteSpace(label))
            throw new InvalidOperationException($"{e.RelativePath}: ISO has no volume label; cannot build root=live:CDLABEL=");
    }

    // Kernel cmdline values can't be quoted reliably across initramfs implementations; spaces → \x20 is the
    // dracut/udev convention for labels.
    private static string SafeArg(string v)
    {
        if (v.IndexOfAny(['"', '\n', '\r', '$', ';']) >= 0) throw new ArgumentException($"Unsupported character in {v}");
        return v.Replace(" ", "\\x20");
    }
}
