namespace Octopus.IntegrationTesting;

/// <summary>
/// A database paired with an instance of the application that is using it. A test leases one of these from an
/// <see cref="IsolatedEnvironmentPool{TApplication}"/> and has exclusive use of it until it is returned.
/// </summary>
public sealed class IsolatedEnvironment<TApplication> where TApplication : IAsyncDisposable
{
    readonly IApplicationFactory<TApplication> applicationFactory;

    internal IsolatedEnvironment(
        ITestDatabase database,
        TApplication application,
        IApplicationFactory<TApplication> applicationFactory)
    {
        this.applicationFactory = applicationFactory;
        Database = database;
        Application = application;
    }

    public ITestDatabase Database { get; }

    /// <summary>
    /// The current instance of the application. This is replaced every time the environment is reset, so don't hold
    /// on to it across a reset.
    /// </summary>
    public TApplication Application { get; private set; }

    /// <summary>
    /// Returns the database to its clean state, and replaces <see cref="Application"/> with a fresh instance.
    /// The pool does this itself when an environment is returned; tests only need to call it to reset part-way through.
    /// </summary>
    public async Task Reset(CancellationToken cancellationToken) =>
        await ReplaceApplication(async () => await Database.RestoreCleanState(cancellationToken), cancellationToken);

    /// <summary>
    /// Restores the database contents from <paramref name="snapshot"/>, and replaces <see cref="Application"/>
    /// with a fresh instance.
    /// </summary>
    public async Task Reset(IDatabaseSnapshot snapshot, CancellationToken cancellationToken) =>
        await ReplaceApplication(async () => await Database.RestoreSnapshot(snapshot, cancellationToken), cancellationToken);

    async Task ReplaceApplication(Func<Task> resetDatabase, CancellationToken cancellationToken)
    {
        // The old application goes first. Anything it is still doing, such as background work or connections held
        // open, would otherwise run alongside the reset: blocking it, or writing rows into the database once it has
        // been reset, which the next test would then see.
        await Application.DisposeAsync();

        await resetDatabase();
        Application = await applicationFactory.CreateApplication(Database, cancellationToken);
    }
}
