using System.Runtime.InteropServices;
using NuvioDownloader.Updater;

namespace NuvioDownloader.Tests;

public sealed class LinuxFileMetadataTests
{
    [Fact]
    public void HasIdentity_MatchesPermissionsWithoutComparingFileTypeBits()
    {
        if (!OperatingSystem.IsLinux()) return;
        var path = Path.Combine(Path.GetTempPath(), "nuvio-statx-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(path, "test");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            Assert.True(LinuxFileMetadata.HasIdentity(path, GetEffectiveUserId(), GetEffectiveGroupId(),
                UnixFileMode.UserRead | UnixFileMode.UserWrite));
            Assert.False(LinuxFileMetadata.HasIdentity(path, GetEffectiveUserId(), GetEffectiveGroupId(),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    [DllImport("libc", EntryPoint = "getegid")]
    private static extern uint GetEffectiveGroupId();
}
