namespace Octopus.IntegrationTesting;

/// <summary>
/// Brings up the databases for an <see cref="IsolatedEnvironmentPool{TApplication}"/>. Implement this to add
/// support for a database engine.
/// </summary>
public interface ITestDatabaseProvider
{
    /// <summary>
    /// Creates a database in its clean state. Called once for each position in the pool, potentially concurrently.
    /// </summary>
    Task<ITestDatabase> ProvisionCleanDatabase(int poolIndex, CancellationToken cancellationToken);
}
