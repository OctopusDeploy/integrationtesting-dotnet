namespace Octopus.IntegrationTesting;

/// <summary>
/// Copies a clean database, so that the rest of the pool (and later test runs) can start from a copy rather than
/// being created from scratch.
/// </summary>
public interface IDatabaseBackupStrategy
{
    /// <summary>
    /// Makes <paramref name="database"/> a copy of the backed up database, creating or replacing it as needed.
    /// Returns false, having done nothing, if there is no backup for <paramref name="schemaStateIdentifier"/>.
    /// </summary>
    Task<bool> TryRestore(PooledDatabaseInfo database, string schemaStateIdentifier, CancellationToken cancellationToken);

    /// <summary>
    /// Backs up <paramref name="database"/>, which has just been created from scratch.
    /// </summary>
    Task Backup(PooledDatabaseInfo database, string schemaStateIdentifier, CancellationToken cancellationToken);
}

/// <summary>
/// Never backs up or restores; every database is created from scratch.
/// </summary>
public sealed class NoBackupStrategy : IDatabaseBackupStrategy
{
    public static readonly NoBackupStrategy Instance = new();

    public Task<bool> TryRestore(PooledDatabaseInfo database, string schemaStateIdentifier, CancellationToken cancellationToken) =>
        Task.FromResult(false);

    public Task Backup(PooledDatabaseInfo database, string schemaStateIdentifier, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}
