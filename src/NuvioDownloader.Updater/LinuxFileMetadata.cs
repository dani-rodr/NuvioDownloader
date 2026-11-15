using System.Runtime.InteropServices;

namespace NuvioDownloader.Updater;

internal static partial class LinuxFileMetadata
{
    private const int CurrentWorkingDirectory = -100;
    private const int NoFollow = 0x100;
    private const uint BasicStats = 0x7ff;

    public static bool HasIdentity(string path, uint expectedOwner, uint expectedGroup, UnixFileMode expectedMode)
    {
        if (!OperatingSystem.IsLinux()) return false;
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            for (var index = 0; index < 256; index += sizeof(long)) Marshal.WriteInt64(buffer, index, 0);
            if (Statx(CurrentWorkingDirectory, path, NoFollow, BasicStats, buffer) != 0) return false;
            var mode = unchecked((ushort)Marshal.ReadInt16(buffer, 28));
            var owner = unchecked((uint)Marshal.ReadInt32(buffer, 20));
            var group = unchecked((uint)Marshal.ReadInt32(buffer, 24));
            const ushort permissionMask = 0x0fff;
            return owner == expectedOwner && group == expectedGroup
                && (mode & permissionMask) == (ushort)expectedMode;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static bool SetOwnerGroup(string path, uint owner, uint group) =>
        OperatingSystem.IsLinux() && Chown(path, owner, group) == 0;

    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Statx(int directoryFileDescriptor, string path, int flags, uint mask, IntPtr buffer);

    [LibraryImport("libc", EntryPoint = "chown", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Chown(string path, uint owner, uint group);
}
