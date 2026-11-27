using System.ComponentModel;
using Microsoft.Win32.SafeHandles;

namespace MultiBoot.Core.Disk;

/// <summary>
/// Locks and dismounts every volume on a disk and keeps the handles open until disposed, so Explorer,
/// AutoPlay and the "You need to format the disk" prompt cannot grab the volumes while we rewrite the layout.
/// </summary>
public sealed class VolumeLocker : IDisposable
{
    private readonly List<SafeFileHandle> _handles = [];
    public IReadOnlyList<string> LockedVolumes { get; }

    private VolumeLocker(List<string> locked) => LockedVolumes = locked;

    public static VolumeLocker LockAll(int diskNumber, Action<string>? log = null, int retries = 20, int retryDelayMs = 250) =>
        Lock(diskNumber, null, log, retries, retryDelayMs);

    /// <summary>Locks only the volumes that overlap [start, start+length) on the disk — e.g. just the ESP for "Update bootloader only".</summary>
    public static VolumeLocker LockRange(int diskNumber, long start, long length, Action<string>? log = null) =>
        Lock(diskNumber, (start, length), log, 20, 250);

    private static VolumeLocker Lock(int diskNumber, (long Start, long Length)? range, Action<string>? log, int retries, int retryDelayMs)
    {
        var locked = new List<string>();
        var locker = new VolumeLocker(locked);
        try
        {
            var targets = DiskEnumerator.EnumerateVolumes().Where(v => v.Extents.Any(e => e.DiskNumber == diskNumber &&
                (range is not { } r || (e.StartingOffset < r.Start + r.Length && r.Start < e.StartingOffset + e.Length))));
            var list = targets.ToList();
            log?.Invoke($"Found {list.Count} volume(s) on disk {diskNumber}{(range is null ? "" : " in the target range")} to lock");
            foreach (var v in list)
            {
                if (v.DiskNumbers.Count > 1)
                    throw new InvalidOperationException($"Volume {v.VolumeGuidPath} spans multiple disks (dynamic/spanned). Refusing to touch it.");

                string path = v.VolumeGuidPath.TrimEnd('\\');
                SafeFileHandle h;
                try { h = DiskIo.Open(path, write: true); }
                catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3 or 21 or 433 or 1167)
                {
                    // Volume disappeared between enumeration and open (partition table just changed) — nothing to lock.
                    log?.Invoke($"Skipped {path}: it went away ({ex.NativeErrorCode})");
                    continue;
                }
                locker._handles.Add(h);

                bool ok = false; int err = 0;
                for (int i = 0; i < retries && !ok; i++)
                {
                    ok = DiskIo.TryControl(h, NativeMethods.FSCTL_LOCK_VOLUME, out err);
                    if (!ok) Thread.Sleep(retryDelayMs);
                }
                if (!ok)
                    throw new Win32Exception(err, $"Could not lock {string.Join(",", v.MountPoints)} {path} — close any programs using the drive");

                DiskIo.Control(h, NativeMethods.FSCTL_DISMOUNT_VOLUME);
                locked.Add(v.MountPoints.FirstOrDefault() ?? path);
                log?.Invoke($"Locked and dismounted {locked[^1]}");
            }
            return locker;
        }
        catch
        {
            locker.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var h in _handles)
        {
            if (!h.IsClosed && !h.IsInvalid)
                DiskIo.TryControl(h, NativeMethods.FSCTL_UNLOCK_VOLUME, out _);
            h.Dispose();
        }
        _handles.Clear();
    }
}
