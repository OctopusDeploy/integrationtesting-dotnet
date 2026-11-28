namespace Octopus.IntegrationTesting;

/// <summary>
/// Identifies one of the databases in the pool.
/// </summary>
/// <param name="PoolIndex">The position of the database within the pool.</param>
/// <param name="Name">The name of the database.</param>
/// <param name="ConnectionString">A connection string which selects the database as its initial catalog.</param>
public sealed record PooledDatabaseInfo(int PoolIndex, string Name, string ConnectionString);
