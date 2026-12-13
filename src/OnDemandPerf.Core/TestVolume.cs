using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace OnDemandPerf.Core;

internal sealed record TestVolume(DriveInfo Drive, string DirectoryPath)
{
    // Inventory runs before the test directory necessarily exists. Resolve the nearest
    // existing parent through a handle, following junctions and folder mount points.
    internal static TestVolume Resolve(string path)
    {
        var parent = new DirectoryInfo(path);
        if (parent.FullName.StartsWith(@"\\", StringComparison.Ordinal))
            throw new NotSupportedException("Use a local drive-letter path for the disk test.");
        var suffix = new Stack<string>();
        while (true)
        {
            try
            {
                if (!File.GetAttributes(parent.FullName).HasFlag(FileAttributes.Directory))
                    throw new IOException("The disk-test path names a file.");
                break;
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
            {
                suffix.Push(parent.Name);
                parent = parent.Parent ?? throw new IOException("Test volume unavailable.", ex);
            }
        }
        using var handle = CreateFileW(parent.FullName, 0, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, 0x02000000, IntPtr.Zero); // FILE_FLAG_BACKUP_SEMANTICS
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var final = new StringBuilder(32768);
        uint length = GetFinalPathNameByHandleW(handle, final, (uint)final.Capacity, 1); // VOLUME_NAME_GUID
        if (length == 0 || length >= final.Capacity)
            throw new NotSupportedException("Could not resolve a local test volume.");
        var resolved = final.ToString();
        var volume = new StringBuilder(64);
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType != DriveType.Fixed ||
                !GetVolumeNameForVolumeMountPointW(drive.Name, volume, (uint)volume.Capacity) ||
                !resolved.StartsWith(volume.ToString(), StringComparison.OrdinalIgnoreCase)) continue;
            return new(drive, suffix.Aggregate(resolved, Path.Combine));
        }
        throw new NotSupportedException("The target must resolve to a local fixed volume with a drive letter.");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security,
        FileMode creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint size, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mount, StringBuilder volume, uint size);
}
