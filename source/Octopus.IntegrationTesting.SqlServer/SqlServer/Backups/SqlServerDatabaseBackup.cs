using Microsoft.Data.SqlClient;

namespace Octopus.IntegrationTesting.SqlServer.Backups;

/// <summary>
/// A full backup of a database, held in a file on the SQL Server's own disk. Restore it as many times as you
/// like, under whatever database names you like.
/// </summary>
/// <remarks>
/// This can be used entirely on its own; it has nothing to do with pooling. To skip taking the backup when a
/// usable one is already there from an earlier run, give the backup a description which identifies its contents,
/// then compare it with <see cref="FindDescription"/> before deciding whether to restore.
/// </remarks>
/// <example>
/// <code>
/// var backup = await SqlServerDatabaseBackup.BackupToDisk(connectionString, "MyApp-Template", "my-app-clean", "/var/opt/mssql/data/", cancellationToken);
/// await backup.RestoreTo("MyApp-Test-1", cancellationToken);
/// await backup.RestoreTo("MyApp-Test-2", cancellationToken);
/// </code>
/// </example>
public sealed class SqlServerDatabaseBackup
{
    readonly string masterConnectionString;
    readonly Func<SqlServerHostPlatform, string?> backupDirectory;

    SqlServerDatabaseBackup(string serverConnectionString, string name, Func<SqlServerHostPlatform, string?> backupDirectory)
    {
        // We disable pooling to make switching the single user mode faster.
        // If this is not the first connection to the DB then this will take an extra 2s
        // Also specify "master" for InitialCatalog; we don't want to select the database we're about to restore.
        masterConnectionString = new SqlConnectionStringBuilder(serverConnectionString) { Pooling = false, InitialCatalog = "master" }.ToString();
        this.backupDirectory = backupDirectory;
        Name = name;
    }

    /// <summary>
    /// The longest description a backup can be given. SQL Server itself allows 255 characters.
    /// </summary>
    public const int MaxDescriptionLength = 200;

    /// <summary>The name of the backup file, without an extension.</summary>
    public string Name { get; }

    /// <summary>
    /// Backs up <paramref name="databaseName"/> to a file on the SQL Server's disk, overwriting any backup
    /// previously taken under the same name.
    /// </summary>
    /// <param name="serverConnectionString">
    /// A connection string for the SQL Server. Its initial catalog is ignored, so the connection string of any
    /// database on the server will do, whether or not that database exists yet.
    /// </param>
    /// <param name="databaseName">The database to back up.</param>
    /// <param name="backupName">The name of the backup file, without an extension.</param>
    /// <param name="backupDirectory">
    /// A directory, on the machine running SQL Server, that SQL Server is able to write to. Pass null to use the
    /// server's default backup directory.
    /// </param>
    /// <param name="cancellationToken"></param>
    /// <param name="description">
    /// Stored inside the backup file, and read back by <see cref="FindDescription"/>. Use it to record what the
    /// backup contains, such as a hash of the schema migrations. At most <see cref="MaxDescriptionLength"/> characters.
    /// </param>
    public static Task<SqlServerDatabaseBackup> BackupToDisk(
        string serverConnectionString,
        string databaseName,
        string backupName,
        string? backupDirectory,
        CancellationToken cancellationToken,
        string? description = null)
        => BackupToDisk(serverConnectionString, databaseName, backupName, _ => backupDirectory, cancellationToken, description);

    /// <summary>
    /// Backs up <paramref name="databaseName"/> to a file on the SQL Server's disk, overwriting any backup
    /// previously taken under the same name.
    /// </summary>
    /// <param name="serverConnectionString">
    /// A connection string for the SQL Server. Its initial catalog is ignored, so the connection string of any
    /// database on the server will do, whether or not that database exists yet.
    /// </param>
    /// <param name="databaseName">The database to back up.</param>
    /// <param name="backupName">The name of the backup file, without an extension.</param>
    /// <param name="backupDirectory">
    /// Returns a directory, on the machine running SQL Server, that SQL Server is able to write to. Use this when
    /// the answer depends on which operating system SQL Server turns out to be running on. Return null to use the
    /// server's default backup directory.
    /// </param>
    /// <param name="cancellationToken"></param>
    /// <param name="description">
    /// Stored inside the backup file, and read back by <see cref="FindDescription"/>. Use it to record what the
    /// backup contains, such as a hash of the schema migrations. At most <see cref="MaxDescriptionLength"/> characters.
    /// </param>
    public static async Task<SqlServerDatabaseBackup> BackupToDisk(
        string serverConnectionString,
        string databaseName,
        string backupName,
        Func<SqlServerHostPlatform, string?> backupDirectory,
        CancellationToken cancellationToken,
        string? description = null)
    {
        if (description?.Length > MaxDescriptionLength)
        {
            throw new ArgumentException($"A backup description can be at most {MaxDescriptionLength} characters, but this one is {description.Length}", nameof(description));
        }

        var backup = new SqlServerDatabaseBackup(serverConnectionString, backupName, backupDirectory);

        await using var sqlConnection = new SqlConnection(backup.masterConnectionString);
        await sqlConnection.OpenAsync(cancellationToken);

        var backupFilePath = await backup.GetBackupFilePath(sqlConnection, cancellationToken);

        var backupSql = $"BACKUP DATABASE [{databaseName}] TO DISK = N'{backupFilePath}' WITH INIT, SKIP, NOFORMAT, NAME = N'{databaseName}-Full', DESCRIPTION = N'{description?.Replace("'", "''")}', REWIND, NOUNLOAD, STATS = 10";
        await using var backupCommand = new SqlCommand(backupSql, sqlConnection);
        await backupCommand.ExecuteNonQueryAsync(cancellationToken);

        return backup;
    }

    /// <summary>
    /// Refers to a backup file which is already on the SQL Server's disk, such as one left behind by an earlier
    /// call to BackupToDisk. Nothing checks that the file is there until the backup is restored.
    /// </summary>
    /// <param name="serverConnectionString">
    /// A connection string for the SQL Server. Its initial catalog is ignored, so the connection string of any
    /// database on the server will do, whether or not that database exists yet.
    /// </param>
    /// <param name="backupName">The name of the backup file, without an extension.</param>
    /// <param name="backupDirectory">
    /// The directory, on the machine running SQL Server, which holds the backup file. Pass null to use the
    /// server's default backup directory.
    /// </param>
    public static SqlServerDatabaseBackup FromExisting(string serverConnectionString, string backupName, string? backupDirectory)
        => FromExisting(serverConnectionString, backupName, _ => backupDirectory);

    /// <summary>
    /// Refers to a backup file which is already on the SQL Server's disk, such as one left behind by an earlier
    /// call to BackupToDisk. Nothing checks that the file is there until the backup is restored.
    /// </summary>
    /// <param name="serverConnectionString">
    /// A connection string for the SQL Server. Its initial catalog is ignored, so the connection string of any
    /// database on the server will do, whether or not that database exists yet.
    /// </param>
    /// <param name="backupName">The name of the backup file, without an extension.</param>
    /// <param name="backupDirectory">
    /// Returns the directory, on the machine running SQL Server, which holds the backup file. Use this when the
    /// answer depends on which operating system SQL Server turns out to be running on. Return null to use the
    /// server's default backup directory.
    /// </param>
    public static SqlServerDatabaseBackup FromExisting(string serverConnectionString, string backupName, Func<SqlServerHostPlatform, string?> backupDirectory)
        => new(serverConnectionString, backupName, backupDirectory);

    /// <summary>
    /// Reads the description the backup was given when it was taken, without restoring anything. Returns null if
    /// it was not given one, or if there is no readable backup file.
    /// </summary>
    public async Task<string?> FindDescription(CancellationToken cancellationToken)
    {
        await using var sqlConnection = new SqlConnection(masterConnectionString);
        await sqlConnection.OpenAsync(cancellationToken);

        var backupFilePath = await GetBackupFilePath(sqlConnection, cancellationToken);

        try
        {
            // Returns a row for each backup held in the file. We always overwrite the file, so there is only one.
            await using var command = new SqlCommand($"RESTORE HEADERONLY FROM DISK = N'{backupFilePath}'", sqlConnection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;

            return reader["BackupDescription"] as string is { Length: > 0 } description ? description : null;
        }
        catch (SqlException exception) when (exception.Errors.Cast<SqlError>().Any(error => error.Number == RestoreTerminatedAbnormally))
        {
            // The backup file is missing, or is not something SQL Server can read
            return null;
        }
    }

    /// <summary>
    /// Restores the backup as a database called <paramref name="databaseName"/>, replacing any existing database
    /// of that name and disconnecting anyone using it.
    /// </summary>
    /// <param name="databaseName"></param>
    /// <param name="cancellationToken"></param>
    /// <param name="onlyIfDatabaseDoesNotExist">Leave an existing database alone rather than replacing it.</param>
    public async Task RestoreTo(string databaseName, CancellationToken cancellationToken, bool onlyIfDatabaseDoesNotExist = false)
    {
        await using var sqlConnection = new SqlConnection(masterConnectionString);
        await sqlConnection.OpenAsync(cancellationToken);

        var backupFilePath = await GetBackupFilePath(sqlConnection, cancellationToken);

        // We need to get the name of the database stored in the backup, for the upcoming restore command.
        // Unfortunately you can't really SELECT from the result of this command, so we need to do a roundtrip.
        string backupLogicalName;
        {
            var sql = $"RESTORE FILELISTONLY FROM DISK = N'{backupFilePath}'";
            await using var command = new SqlCommand(sql, sqlConnection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);

            // We only care about the first column in the first row, which should contain the backup name
            await reader.ReadAsync(cancellationToken);
            backupLogicalName = reader.GetString(0);
        }

        // Restore the database to the target database name and location.
        // The MOVE lines don't actually "move" anything, they just specify the target location for the new db.
        // Without them, the backup will always be restored to the same location the backup came from.
        // Sometimes that's fine, but if you want to take one backup and create more than one database from it,
        // you need to explicitly specify the target location.
        var restoreDatabaseSql =
            $"""
             DECLARE @restoreDataTarget nvarchar(max) = CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(128)) + N'{databaseName}.mdf';
             DECLARE @restoreLogTarget nvarchar(max) = CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(128)) + N'{databaseName}_log.ldf';

             RESTORE DATABASE [{databaseName}] FROM DISK = N'{backupFilePath}' WITH replace,
                 MOVE N'{backupLogicalName}' TO @restoreDataTarget,
                 MOVE N'{backupLogicalName}_log' TO @restoreLogTarget,
                 FILE = 1, NOUNLOAD, STATS = 5;
             """;

        string commandText;
        if (onlyIfDatabaseDoesNotExist)
        {
            commandText = $"""
                          if DB_ID('{databaseName}') IS NULL begin
                              {restoreDatabaseSql}
                          end
                          """;
        }
        else
        {
            commandText = $"""
                          if DB_ID('{databaseName}') IS NOT NULL begin
                              ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                          end
                          {restoreDatabaseSql}
                          """;
        }

        await using var restoreCommand = new SqlCommand(commandText, sqlConnection);
        await restoreCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    // SQL Server reports this alongside the specific reason whenever a RESTORE statement cannot read its backup file
    const int RestoreTerminatedAbnormally = 3013;

    async Task<string> GetBackupFilePath(SqlConnection sqlConnection, CancellationToken cancellationToken)
    {
        await using var versionCommand = new SqlCommand("SELECT @@Version", sqlConnection);
        var sqlVersion = await versionCommand.ExecuteScalarAsync(cancellationToken);
        var platform = sqlVersion is string sqlVersionString && sqlVersionString.Contains("windows", StringComparison.OrdinalIgnoreCase)
            ? SqlServerHostPlatform.Windows
            : SqlServerHostPlatform.Linux;

        var directory = backupDirectory(platform) ?? await GetServerDefaultBackupDirectory(sqlConnection, cancellationToken);
        return CombineServerPath(directory, Name + ".bak");
    }

    /// <summary>
    /// The directory SQL Server backs up to when not told otherwise. It is set up at install time, so the server
    /// can always write to it, wherever the server is and whatever operating system it is running on.
    /// </summary>
    static async Task<string> GetServerDefaultBackupDirectory(SqlConnection sqlConnection, CancellationToken cancellationToken)
    {
        // Available from SQL Server 2019
        await using var command = new SqlCommand("SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(260))", sqlConnection);
        return await command.ExecuteScalarAsync(cancellationToken) as string is { Length: > 0 } directory
            ? directory
            : throw new InvalidOperationException("The SQL Server did not report a default backup directory, which needs SQL Server 2019 or later. Supply a backup directory instead.");
    }

    // We can't use Path.Join or Path.Combine here as the SQL server is not necessarily running on the same OS as us
    internal static string CombineServerPath(string directoryPath, string fileName)
    {
        var separator = directoryPath.Contains('/') ? '/' : '\\';
        return directoryPath.EndsWith(separator) ? $"{directoryPath}{fileName}" : $"{directoryPath}{separator}{fileName}";
    }
}
