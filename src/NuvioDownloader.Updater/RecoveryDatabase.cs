using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace NuvioDownloader.Updater;

internal static class RecoveryDatabase
{
    private const string Root = "/opt/nuvio-downloader";
    private const int ExpectedSchemaVersion = 2;

    public static async Task<string> CreateAsync(CancellationToken cancellationToken)
    {
        EnsureRoot();
        var state = Path.Combine(Root, "state");
        var backupDirectory = Path.Combine(Root, "control", "backups");
        EnsureDirectory(state, 1000, 1000, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        EnsureDirectory(backupDirectory, 0, 0, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var source = Path.Combine(state, "nuvio.db");
        EnsureFile(source, 1000, 1000, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var target = Path.Combine(backupDirectory, $"nuvio-state-pre-cutover-{stamp}.db");
        var temporary = target + ".tmp";
        var verification = Path.Combine(backupDirectory, $".restore-check-{Guid.NewGuid():N}.db");
        if (File.Exists(target) || File.Exists(temporary) || File.Exists(verification)) throw new UpdaterOperationException("RecoveryBackupUnavailable");
        try
        {
            await CopyDatabaseAsync(source, temporary, cancellationToken);
            await VerifyDatabaseAsync(temporary, cancellationToken);
            await CopyDatabaseAsync(temporary, verification, cancellationToken);
            await VerifyDatabaseAsync(verification, cancellationToken);
            File.Delete(verification);
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, target);
            using (var stream = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) stream.Flush(flushToDisk: true);
            NativeFileLock.SyncDirectory(backupDirectory);
            await using var input = File.OpenRead(target);
            var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, cancellationToken));
            return $"recovery-db={target}\nrecovery-db-sha256={digest}";
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
            if (File.Exists(verification)) File.Delete(verification);
        }
    }

    public static async Task VerifyAsync(string path, string expectedDigest, CancellationToken cancellationToken)
    {
        EnsureRoot();
        var backupDirectory = Path.GetFullPath(Path.Combine(Root, "control", "backups"));
        EnsureDirectory(backupDirectory, 0, 0, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(backupDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Path.GetDirectoryName(full) != backupDirectory
            || !Path.GetFileName(full).StartsWith("nuvio-state-pre-cutover-", StringComparison.Ordinal)
            || !Path.GetFileName(full).EndsWith(".db", StringComparison.Ordinal)
            || !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(full),
                @"^nuvio-state-pre-cutover-[0-9]{8}T[0-9]{6}Z\.db$", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            throw new UpdaterOperationException("RecoveryBackupUnavailable");
        EnsureFile(full, 0, 0, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await using var input = File.OpenRead(full);
        var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, cancellationToken));
        if (!string.Equals(digest, expectedDigest, StringComparison.Ordinal)) throw new UpdaterOperationException("RecoveryBackupUnavailable");
        await VerifyDatabaseAsync(full, cancellationToken);
    }

    private static async Task CopyDatabaseAsync(string source, string destination, CancellationToken cancellationToken)
    {
        if (File.Exists(destination)) throw new UpdaterOperationException("RecoveryBackupUnavailable");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (OperatingSystem.IsLinux()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (new FileStream(destination, options)) { }
        await using var sourceConnection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await using var destinationConnection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = destination, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        await sourceConnection.OpenAsync(cancellationToken);
        await destinationConnection.OpenAsync(cancellationToken);
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(destination, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        sourceConnection.BackupDatabase(destinationConnection);
        await VerifyConnectionAsync(destinationConnection, cancellationToken);
    }

    private static async Task VerifyDatabaseAsync(string path, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await connection.OpenAsync(cancellationToken);
        await VerifyConnectionAsync(connection, cancellationToken);
    }

    private static async Task VerifyConnectionAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check;";
        if (!string.Equals(Convert.ToString(await command.ExecuteScalarAsync(cancellationToken)), "ok", StringComparison.OrdinalIgnoreCase))
            throw new UpdaterOperationException("RecoveryBackupUnavailable");
        command.CommandText = "PRAGMA user_version;";
        if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) != ExpectedSchemaVersion)
            throw new UpdaterOperationException("RecoveryBackupUnavailable");
    }

    private static void EnsureRoot()
    {
        if (Environment.UserName != "root" || !OperatingSystem.IsLinux()) throw new UpdaterOperationException("RecoveryBackupUnavailable");
        var info = new DirectoryInfo(Root);
        if (!info.Exists || info.LinkTarget is not null) throw new UpdaterOperationException("RecoveryBackupUnavailable");
    }

    private static void EnsureDirectory(string path, uint owner, uint group, UnixFileMode mode)
    {
        var info = new DirectoryInfo(path);
        if (!info.Exists || info.LinkTarget is not null || !LinuxFileMetadata.HasIdentity(path, owner, group, mode))
            throw new UpdaterOperationException("RecoveryBackupUnavailable");
    }

    private static void EnsureFile(string path, uint owner, uint group, UnixFileMode mode)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0
            || !LinuxFileMetadata.HasIdentity(path, owner, group, mode))
            throw new UpdaterOperationException("RecoveryBackupUnavailable");
    }
}
