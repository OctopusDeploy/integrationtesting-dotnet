namespace Octopus.IntegrationTesting;

/// <summary>
/// A database owned by an <see cref="IsolatedEnvironmentPool{TApplication}"/>, which can be returned to a known
/// state between tests.
/// </summary>
public interface ITestDatabase
{
    /// <summary>The position of this database within the pool. Stable for the lifetime of the pool.</summary>
    int PoolIndex { get; }

    string Name { get; }

    string ConnectionString { get; }

    /// <summary>
    /// Returns the contents of the database to the clean state it was in when it was first added to the pool.
    /// </summary>
    Task RestoreCleanState(CancellationToken cancellationToken);

    /// <summary>
    /// Captures the current contents of the database so they can later be restored with
    /// <see cref="RestoreSnapshot"/>. Only the contents are captured, not the schema.
    /// </summary>
    Task<IDatabaseSnapshot> CaptureSnapshot(CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the contents of the database with those held in <paramref name="snapshot"/>.
    /// </summary>
    Task RestoreSnapshot(IDatabaseSnapshot snapshot, CancellationToken cancellationToken);
}
