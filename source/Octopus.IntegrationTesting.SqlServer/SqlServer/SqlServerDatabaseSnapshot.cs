namespace Octopus.IntegrationTesting.SqlServer;

/// <summary>
/// The contents of a SQL Server database, held as a script which deletes every row and then re-inserts the
/// captured ones.
/// </summary>
/// <param name="RestoreScript">The SQL to run, inside a single transaction, to restore the contents.</param>
public sealed record SqlServerDatabaseSnapshot(string RestoreScript) : IDatabaseSnapshot;
