using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Octopus.IntegrationTesting.SqlServer.Backups;

namespace Octopus.IntegrationTesting.SqlServer;

/// <summary>
/// Brings up the databases in a pool using a <see cref="SqlServerDatabaseBackup"/>: BACKUP DATABASE and
/// RESTORE DATABASE with a backup file on the SQL Server's own disk, which is kept between test runs.
/// </summary>
/// <remarks>
/// The schema state identifier is stored in the backup file as its description, which is how a later test run
/// tells whether the backup is still current.
/// </remarks>
/// <param name="backupName">The name of the backup file, without an extension.</param>
/// <param name="backupDirectory">
/// Returns a directory, on the machine running SQL Server, that SQL Server is able to write to, or null to use the
/// server's default backup directory.
/// </param>
public sealed class DiskBackupStrategy(
    string backupName,
    Func<SqlServerHostPlatform, string?> backupDirectory)
    : IDatabaseBackupStrategy
{
    public async Task<bool> TryRestore(PooledDatabaseInfo database, string schemaStateIdentifier, CancellationToken cancellationToken)
    {
        var backup = SqlServerDatabaseBackup.FromExisting(database.ConnectionString, backupName, backupDirectory);
        if (await backup.FindDescription(cancellationToken) != ToBackupDescription(schemaStateIdentifier)) return false;

        try
        {
            await backup.RestoreTo(database.Name, cancellationToken);
            return true;
        }
        catch (SqlException) when (!cancellationToken.IsCancellationRequested)
        {
            // The backup is there but could not be restored. Report that there is no usable backup, so that the
            // database is created from scratch and backed up again, replacing the one which didn't work.
            return false;
        }
    }

    public async Task Backup(PooledDatabaseInfo database, string schemaStateIdentifier, CancellationToken cancellationToken) =>
        await SqlServerDatabaseBackup.BackupToDisk(
            database.ConnectionString,
            database.Name,
            backupName,
            backupDirectory,
            cancellationToken,
            ToBackupDescription(schemaStateIdentifier));

    /// <summary>
    /// A schema state identifier can be any length, but a backup description cannot. One which is too long is cut
    /// short, and ends with a hash of the whole identifier so that it still changes whenever the identifier does.
    /// </summary>
    internal static string ToBackupDescription(string schemaStateIdentifier)
    {
        if (schemaStateIdentifier.Length <= SqlServerDatabaseBackup.MaxDescriptionLength) return schemaStateIdentifier;

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(schemaStateIdentifier))).ToLowerInvariant();
        var prefixLength = SqlServerDatabaseBackup.MaxDescriptionLength - hash.Length - 1;
        return $"{schemaStateIdentifier[..prefixLength]}-{hash}";
    }
}
