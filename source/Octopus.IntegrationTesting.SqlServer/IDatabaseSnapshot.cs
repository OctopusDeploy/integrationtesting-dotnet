namespace Octopus.IntegrationTesting;

/// <summary>
/// The captured contents of an <see cref="ITestDatabase"/>. Snapshots are opaque, and can only be restored into
/// databases which came from the same kind of <see cref="ITestDatabaseProvider"/> that captured them.
/// </summary>
public interface IDatabaseSnapshot;
