using System.Text;

namespace MultiBoot.Core.Boot;

/// <summary>
/// Lets several unmodified Windows ISOs live side by side on the data partition.
///
/// 1. GRUB writes the chosen ISO's path into a GRUB environment block on the data partition
///    (<c>save_env -f ($isopart)/MultiBoot/grubenv mb_iso</c>).
/// 2. wimboot boots the ISO's boot.wim and injects <c>winpeshl.ini</c> + <c>mbsetup.cmd</c> into its
///    \Windows\System32 (wimboot injects any non-special newc file there) — boot.wim and the ISO are never modified.
/// 3. In WinPE, mbsetup.cmd finds the MULTIBOOT volume, reads the path, attaches the ISO read-only as a virtual
///    DVD with mbmount.exe (src/native/mbmount — AttachVirtualDisk; diskpart rejects .iso) and starts Windows Setup,
///    which then finds sources\install.wim on that drive.
/// </summary>
public static class WindowsIsoHook
{
    public const string EspDir = "winpe";
    /// <summary>Native helper shipped in the boot bundle at esp/winpe/mbmount.exe.</summary>
    public const string MountHelperEspPath = "winpe/mbmount.exe";
    public const string GrubEnvRelativePath = "MultiBoot/grubenv";
    public const int GrubEnvSize = 1024;

    /// <summary>An empty GRUB environment block, byte-identical to what grub-editenv creates.</summary>
    public static byte[] EmptyGrubEnv()
    {
        var b = new byte[GrubEnvSize];
        Array.Fill(b, (byte)'#');
        Encoding.ASCII.GetBytes("# GRUB Environment Block\n").CopyTo(b, 0);
        return b;
    }

    /// <summary>Creates /MultiBoot/grubenv on the data partition if it is missing (GRUB can only rewrite, not create, it).</summary>
    public static void EnsureGrubEnv(string dataRoot, Action<string>? log = null)
    {
        string path = Path.Combine(dataRoot, GrubEnvRelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(path) && new FileInfo(path).Length == GrubEnvSize) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, EmptyGrubEnv());
        log?.Invoke($"Created {GrubEnvRelativePath} (Windows ISO hand-off).");
    }

    public static string WinpeshlIni => Crlf("""
        [LaunchApps]
        %SYSTEMROOT%\System32\cmd.exe, /c %SYSTEMROOT%\System32\mbsetup.cmd
        """);

    public static string MbSetupCmd => Crlf("""
        @echo off
        rem MultiBoot WinPE hook: mount the ISO chosen in GRUB as a virtual DVD, then start Windows Setup.
        title MultiBoot
        set LOG=X:\mbsetup.log
        echo MultiBoot: starting WinPE... > %LOG%
        wpeinit
        set DATA=
        set ISO=
        set DVD=
        for %%d in (C D E F G H I J K L M N O P Q R S T U V W Y Z) do if not defined DATA if exist "%%d:\MultiBoot\grubenv" set DATA=%%d:
        if not defined DATA (echo MultiBoot: data partition not found >> %LOG% & goto setup)
        for /f "usebackq tokens=1,* delims==" %%a in ("%DATA%\MultiBoot\grubenv") do if "%%a"=="mb_iso" set "ISO=%%b"
        if not defined ISO (echo MultiBoot: no ISO recorded by GRUB >> %LOG% & goto setup)
        set "ISO=%ISO:/=\%"
        echo MultiBoot: attaching %DATA%%ISO% >> %LOG%
        echo MultiBoot: attaching %DATA%%ISO%
        rem Attach the ISO as a DVD: mbmount.exe calls AttachVirtualDisk(ISO, read-only, permanent lifetime)
        set MBM=mbmount.exe
        if /i "%PROCESSOR_ARCHITECTURE%"=="x86" set MBM=mbmount32.exe
        %MBM% "%DATA%%ISO%" >> %LOG% 2>&1
        if errorlevel 1 (echo MultiBoot: mbmount failed, errorlevel %ERRORLEVEL% >> %LOG%)
        set /a TRIES=0
        :waitdvd
        for %%d in (C D E F G H I J K L M N O P Q R S T U V W Y Z) do (
          if /i not "%%d:"=="%DATA%" if exist "%%d:\sources\install.wim" set DVD=%%d:
          if /i not "%%d:"=="%DATA%" if exist "%%d:\sources\install.esd" set DVD=%%d:
          if /i not "%%d:"=="%DATA%" if exist "%%d:\sources\install.swm" set DVD=%%d:
        )
        if defined DVD goto found
        set /a TRIES+=1
        if %TRIES% GEQ 30 (echo MultiBoot: ISO did not appear as a drive >> %LOG% & goto setup)
        ping -n 2 127.0.0.1 > nul
        goto waitdvd
        :found
        echo MultiBoot: install media on %DVD% >> %LOG%
        :setup
        rem Per-ISO answer file (name.iso.unattend.xml next to the ISO) -> RAM disk -> Setup /unattend
        set UNATTEND=
        if defined DATA if defined ISO if exist "%DATA%%ISO%.unattend.xml" copy /y "%DATA%%ISO%.unattend.xml" X:\unattend.xml > nul && set UNATTEND=/unattend:X:\unattend.xml
        if defined UNATTEND (echo MultiBoot: using answer file %DATA%%ISO%.unattend.xml >> %LOG%) else (echo MultiBoot: no answer file >> %LOG%)
        if exist X:\setup.exe (X:\setup.exe %UNATTEND%) else if defined DVD ("%DVD%\setup.exe" %UNATTEND%) else (X:\sources\setup.exe %UNATTEND%)
        """);

    private static string Crlf(string s) => s.Replace("\r\n", "\n").Replace("\n", "\r\n") + "\r\n";
}
