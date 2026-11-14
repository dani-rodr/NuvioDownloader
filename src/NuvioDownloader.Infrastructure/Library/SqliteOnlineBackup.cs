using Microsoft.Data.Sqlite;

namespace NuvioDownloader.Infrastructure.Library;

/// <summary>Creates or restores a consistent SQLite database using SQLite's online backup API.</summary>
public static class SqliteOnlineBackup
{
    public static async Task CreateAsync(string databasePath, string backupDirectory, string backupFileName, CancellationToken cancellationToken = default)
    {
        var source = Path.GetFullPath(databasePath);
        var directory = Path.GetFullPath(backupDirectory);
        ValidateSource(source);
        ValidateBackupTarget(directory, backupFileName, source);
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, backupFileName);
        if (File.Exists(target) || Directory.Exists(target))
        {
            throw new IOException("The SQLite backup target already exists.");
        }

        var temporary = target + ".tmp";
        try
        {
            using (new FileStream(temporary, NewPrivateFileOptions())) { }
            SetPrivateMode(temporary);
            await using (var sourceConnection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            await using (var destinationConnection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temporary, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
            {
                await sourceConnection.OpenAsync(cancellationToken);
                await destinationConnection.OpenAsync(cancellationToken);
                SetPrivateMode(temporary);
                sourceConnection.BackupDatabase(destinationConnection);
                await ValidateIntegrityAsync(destinationConnection, cancellationToken);
            }
            File.Move(temporary, target);
            SetPrivateMode(target);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public static async Task RestoreAndValidateAsync(string backupPath, string isolatedDatabasePath, CancellationToken cancellationToken = default)
    {
        var backup = Path.GetFullPath(backupPath);
        var target = Path.GetFullPath(isolatedDatabasePath);
        ValidateSource(backup);
        if (File.Exists(target) || Directory.Exists(target) || string.Equals(backup, target, StringComparison.Ordinal))
        {
            throw new IOException("The isolated SQLite restore target is not empty or is not separate from the backup.");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        RejectLink(Path.GetDirectoryName(target)!);
        try
        {
            using (new FileStream(target, NewPrivateFileOptions())) { }
            SetPrivateMode(target);
            await using (var sourceConnection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backup, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            await using (var destinationConnection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = target, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
            {
                await sourceConnection.OpenAsync(cancellationToken);
                await destinationConnection.OpenAsync(cancellationToken);
                SetPrivateMode(target);
                sourceConnection.BackupDatabase(destinationConnection);
                await ValidateIntegrityAsync(destinationConnection, cancellationToken);
            }
        }
        catch
        {
            if (File.Exists(target)) File.Delete(target);
            throw;
        }
    }

    private static void ValidateBackupTarget(string directory, string fileName, string source)
    {
        if (string.IsNullOrWhiteSpace(fileName) || Path.GetFileName(fileName) != fileName || fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The SQLite backup filename is invalid.", nameof(fileName));
        }
        if (string.Equals(Path.GetFullPath(Path.Combine(directory, fileName)), source, StringComparison.Ordinal))
        {
            throw new IOException("The SQLite backup must not overwrite the active database.");
        }
        RejectLink(directory);
    }

    private static void ValidateSource(string path)
    {
        RejectLink(path);
        if (!File.Exists(path)) throw new FileNotFoundException("The SQLite database was not found.");
    }

    private static void RejectLink(string path)
    {
        var file = new FileInfo(path);
        var directory = new DirectoryInfo(path);
        if (file.LinkTarget is not null || directory.LinkTarget is not null
            || (file.Exists && (file.Attributes & FileAttributes.ReparsePoint) != 0)
            || (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0))
        {
            throw new IOException("SQLite backup paths must not contain symbolic links.");
        }
    }

    private static async Task ValidateIntegrityAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check;";
        var result = Convert.ToString(await command.ExecuteScalarAsync(cancellationToken));
        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The SQLite backup did not pass its integrity check.");
        }
    }

    private static void SetPrivateMode(string path)
    {
        if (OperatingSystem.IsLinux() && File.Exists(path))
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static FileStreamOptions NewPrivateFileOptions()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None
        };
        if (OperatingSystem.IsLinux())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        return options;
    }
}
