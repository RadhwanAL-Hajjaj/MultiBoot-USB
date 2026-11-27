using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MultiBoot.Core.Disk;

/// <summary>
/// Formats a volume with Windows' own formatter: first fmifs.dll!FormatEx (the entry point used by Explorer
/// and Rufus), falling back to format.com if FormatEx reports failure. Supports exFAT and NTFS, quick format,
/// explicit cluster size.
/// </summary>
public static class VolumeFormatter
{
    private enum FmifsCommand
    {
        Progress = 0, DoneWithStructure = 1, IncompatibleFileSystem = 3, AccessDenied = 6, MediaWriteProtected = 7,
        VolumeInUse = 8, CantQuickFormat = 9, Done = 11, BadLabel = 12, Output = 14, StructureProgress = 15,
        ClusterSizeTooSmall = 16, ClusterSizeTooBig = 17, VolumeTooSmall = 18, VolumeTooBig = 19, NoMediaInDrive = 20,
        DeviceNotReady = 24, ReadOnlyMode = 28,
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.U1)]
    private delegate bool FmifsCallback(FmifsCommand command, int subAction, IntPtr actionInfo);

    private const int FMIFS_HARDDISK = 0x0C;   // MEDIA_TYPE FixedMedia
    private const int FMIFS_REMOVABLE = 0x0B;  // MEDIA_TYPE RemovableMedia

    [DllImport("fmifs.dll", CharSet = CharSet.Unicode)]
    private static extern void FormatEx(string driveRoot, int mediaFlag, string format, string label,
        [MarshalAs(UnmanagedType.Bool)] bool quickFormat, int clusterSize, FmifsCallback callback);

    private static readonly object Gate = new(); // FormatEx reports through a process-wide callback; serialize calls

    /// <summary>Windows' own spelling of the filesystem names (as used by format.com / Rufus).</summary>
    internal static string FsName(DataFileSystem fs) => fs switch
    {
        DataFileSystem.ExFat => "exFAT",
        DataFileSystem.Ntfs => "NTFS",
        _ => throw new ArgumentOutOfRangeException(nameof(fs)),
    };

    /// <param name="volumePath">Volume GUID path with trailing backslash ("\\?\Volume{…}\") or a drive root ("E:\").</param>
    /// <param name="clusterSize">Bytes per cluster, or 0 for the Windows default.</param>
    /// <param name="removableMedia">Pass the device's RemovableMedia flag; FormatEx rejects a mismatched media type.</param>
    public static void Format(string volumePath, DataFileSystem fs, string label, int clusterSize = 0,
                              IProgress<int>? progress = null, Action<string>? log = null, bool removableMedia = false)
    {
        volumePath = NormalizeForFormatEx(volumePath);
        if (clusterSize != 0 && (clusterSize < 512 || (clusterSize & (clusterSize - 1)) != 0))
            throw new ArgumentOutOfRangeException(nameof(clusterSize), "Cluster size must be a power of two ≥ 512");

        string? why = TryFormatEx(volumePath, fs, label, clusterSize, removableMedia ? FMIFS_REMOVABLE : FMIFS_HARDDISK, progress, log);
        if (why is null) return;

        log?.Invoke($"FormatEx failed ({why}); falling back to format.com");
        FormatWithFormatCom(volumePath, fs, label, clusterSize, log);
    }

    /// <returns>null on success, otherwise a description of the failure.</returns>
    /// <summary>
    /// FormatEx returns Done(FALSE) with no other events for "\\?\Volume{…}\" (trailing backslash) but works for
    /// "\\?\Volume{…}" and for drive letters — found by tools/boot-test/diagnose-vhd.ps1 on Windows 11 26300.
    /// </summary>
    internal static string NormalizeForFormatEx(string path) =>
        path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) ? path.TrimEnd('\\')
        : path.Length == 2 && path[1] == ':' ? path + "\\" : path;

    private static string? TryFormatEx(string volumePath, DataFileSystem fs, string label, int clusterSize, int mediaFlag,
                                       IProgress<int>? progress, Action<string>? log)
    {
        lock (Gate)
        {
            bool? success = null;
            var events = new List<string>();
            FmifsCallback cb = (cmd, sub, info) =>
            {
                switch (cmd)
                {
                    case FmifsCommand.Progress:
                        progress?.Report(Marshal.ReadInt32(info));
                        break;
                    case FmifsCommand.Done:
                        success = Marshal.ReadByte(info) != 0;
                        events.Add($"Done({success})");
                        break;
                    case FmifsCommand.Output:
                        break;
                    default:
                        events.Add($"{cmd}({sub})");
                        break;
                }
                return true; // continue
            };

            log?.Invoke($"Formatting {volumePath} as {FsName(fs)} (label {label}, cluster {(clusterSize == 0 ? "default" : clusterSize.ToString())})…");
            FormatEx(volumePath, mediaFlag, FsName(fs), label, quickFormat: true, clusterSize, cb);
            GC.KeepAlive(cb);

            string trace = events.Count == 0 ? "no callbacks" : string.Join(", ", events);
            log?.Invoke($"FormatEx events: {trace}");
            return success == true ? null : trace;
        }
    }

    /// <summary>Diagnostics only: one raw FormatEx call with explicit parameters; returns (success, event trace).</summary>
    public static (bool Success, string Trace) DiagnoseFormatEx(string path, string fsName, string label, int mediaFlag, bool quick)
    {
        lock (Gate)
        {
            bool? success = null;
            var events = new List<string>();
            FmifsCallback cb = (cmd, sub, info) =>
            {
                if (cmd == FmifsCommand.Done) success = Marshal.ReadByte(info) != 0;
                if (cmd == FmifsCommand.Output)
                {
                    // TEXTOUTPUT { DWORD Lines; PCHAR Output; }
                    var text = Marshal.PtrToStringAnsi(Marshal.ReadIntPtr(info, IntPtr.Size));
                    events.Add($"Output('{text?.Trim()}')");
                }
                else if (cmd != FmifsCommand.Progress) events.Add($"{cmd}({sub})" + (cmd == FmifsCommand.Done ? $"={success}" : ""));
                return true;
            };
            FormatEx(path, mediaFlag, fsName, label, quick, 0, cb);
            GC.KeepAlive(cb);
            return (success == true, events.Count == 0 ? "no callbacks" : string.Join(", ", events));
        }
    }

    private static void FormatWithFormatCom(string volumePath, DataFileSystem fs, string label, int clusterSize, Action<string>? log)
    {
        string exe = Path.Combine(Environment.SystemDirectory, "format.com");
        var args = new List<string> { volumePath.TrimEnd('\\'), $"/FS:{FsName(fs)}", $"/V:{label}", "/Q", "/Y" };
        if (clusterSize != 0) args.Add($"/A:{clusterSize}");

        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new IOException("Could not start format.com");
        p.StandardInput.Close();
        string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        foreach (var line in output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.Contains("percent completed", StringComparison.OrdinalIgnoreCase)))
            log?.Invoke($"format.com: {line}");
        if (p.ExitCode != 0)
            throw new IOException($"format.com failed with exit code {p.ExitCode}");
    }
}
