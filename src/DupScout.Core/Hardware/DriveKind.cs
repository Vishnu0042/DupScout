using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DupScout.Core.Hardware;

/// <summary>
/// 5.1.3: is a folder on a spinning hard disk? Asks Windows whether the drive "incurs a seek penalty" (the same question the Windows drive optimiser asks).
/// The volume is opened with NO access rights (metadata query only: nothing can be read or written through that handle) and no administrator rights are needed.
/// </summary>
public static class DriveKind
{
    /// <summary>True for a hard disk (HDD), false for an SSD, null when Windows does not say (network share, some USB adapters, a volume over several disks).</summary>
    public static bool? IsHardDisk(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (root is not { Length: >= 2 } || root[1] != ':') return null;                  // \\server\share and other non-drive-letter paths: unknown
            using var h = CreateFileW(@"\\.\" + root[..2], 0, 3 /* share read|write */, IntPtr.Zero, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);
            if (h.IsInvalid) return null;
            var q = new PropertyQuery { PropertyId = 7 /* StorageDeviceSeekPenaltyProperty */, QueryType = 0 /* PropertyStandardQuery */ };
            if (!DeviceIoControl(h, 0x2D1400 /* IOCTL_STORAGE_QUERY_PROPERTY */, ref q, Marshal.SizeOf<PropertyQuery>(), out var d, Marshal.SizeOf<SeekPenalty>(), out _, IntPtr.Zero)) return null;
            return d.IncursSeekPenalty != 0;
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)] private struct PropertyQuery { public int PropertyId, QueryType; public int Additional; }
    [StructLayout(LayoutKind.Sequential)] private struct SeekPenalty { public uint Version, Size; public byte IncursSeekPenalty; }       // DEVICE_SEEK_PENALTY_DESCRIPTOR (BOOLEAN = 1 byte)

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, ref PropertyQuery inBuf, int inSize, out SeekPenalty outBuf, int outSize, out int returned, IntPtr overlapped);
}
