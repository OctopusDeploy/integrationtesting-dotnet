using System.Diagnostics.CodeAnalysis;

namespace Octopus.IntegrationTesting;

/// <summary>
/// A pool of <see cref="IsolatedEnvironment{TApplication}"/> instances that tests can obtain exclusive access to.
/// Each environment is reset to a clean state before it is handed to the next test.
/// </summary>
/// <param name="databaseProvider">Brings up the databases in the pool.</param>
/// <param name="applicationFactory">Creates a fresh instance of the application for each test.</param>
/// <param name="shutdownToken">Cancelled when the test run is ending, to abandon any work still in progress.</param>
/// <param name="maxConcurrentProvisioning">How many databases may be brought up at the same time.</param>
public sealed class IsolatedEnvironmentPool<TApplication>(
    ITestDatabaseProvider databaseProvider,
    IApplicationFactory<TApplication> applicationFactory,
    CancellationToken shutdownToken,
    int maxConcurrentProvisioning = 2)
    : IAsyncDisposable
    where TApplication : IAsyncDisposable
{
    readonly List<IsolatedEnvironment<TApplication>> pool = [];

    // The available count in this semaphore is kept in sync with the amount of available items in the pool, which
    // allows us to wait for an available environment in an async way
    readonly SemaphoreSlim poolSemaphore = new(0);

    // If initialisation or a reset fails in the background we need to surface it
    readonly TaskCompletionSource backgroundFailureTaskCompletionSource = new();

    Task? initializationTask;

    bool initializeSucceeded;

    /// <summary>
    /// Start populating the pool. This returns as soon as the first environment is ready to be leased; the rest
    /// are added in the background.
    /// </summary>
    public async ValueTask Initialize(int size, CancellationToken cancellationToken)
    {
        try
        {
            // Limit how much initialisation work we're doing at a time with a semaphore
            var semaphore = new SemaphoreSlim(maxConcurrentProvisioning);

            async Task AddOneToPool(int poolIndex) => await Task.Run(
                async () =>
                {
                    await semaphore.WaitAsync(cancellationToken);

                    try
                    {
                        var database = await databaseProvider.ProvisionCleanDatabase(poolIndex, cancellationToken);
                        var application = await applicationFactory.CreateApplication(database, cancellationToken);
                        var environment = new IsolatedEnvironment<TApplication>(database, application, applicationFactory);

                        lock (pool)
                        {
                            pool.Add(environment);
                            poolSemaphore.Release();
                        }
                    }
                    catch (Exception exception)
                    {
                        backgroundFailureTaskCompletionSource.TrySetException(exception);
                        throw;
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                },
                cancellationToken);

            var tasks = Enumerable.Range(0, size).Select(AddOneToPool).ToArray();

            initializationTask = Task.WhenAll(tasks);

            // Start running tests as soon as there's one in the pool. The rest will be added in the background.
            // Task.WhenAny doesn't throw, so await the winner as well to surface a failure or cancellation
            await await Task.WhenAny(tasks);

            initializeSucceeded = true;
        }
        catch (Exception)
        {
            await WaitForInitializationToFinish();
            throw;
        }
    }

    /// <summary>
    /// Lease exclusive access to an environment, waiting for one to become available if necessary.
    /// It must be handed back with <see cref="Return"/>, or the pool will eventually run dry.
    /// </summary>
    public async Task<IsolatedEnvironment<TApplication>> Lease(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdownToken);

        var waitForEnvironment = poolSemaphore.WaitAsync(cts.Token);
        var winner = await Task.WhenAny(waitForEnvironment, backgroundFailureTaskCompletionSource.Task);

        // Abandon the wait if a background failure won, so it can't take an environment that nobody will lease
        if (winner != waitForEnvironment) await cts.CancelAsync();

        // Task.WhenAny doesn't throw, so await the winner as well. That surfaces a background failure, or a
        // cancellation, rather than going on to take an environment that the semaphore never handed out.
        await winner;

        lock (pool)
        {
            var lease = pool.First();
            pool.Remove(lease);
            return lease;
        }
    }

    /// <summary>
    /// Hand an environment back. This returns immediately; the environment is reset in the background and
    /// becomes available to the next test as soon as that is done.
    /// </summary>
    public void Return(IsolatedEnvironment<TApplication> environment)
    {
        async Task ResetThenReturn()
        {
            try
            {
                await environment.Reset(shutdownToken);

                lock (pool)
                {
                    pool.Add(environment);
                    poolSemaphore.Release();
                }
            }
            catch (Exception) when (shutdownToken.IsCancellationRequested)
            {
                // Common scenario: the last test of the run returns its environment, and the test framework then
                // tells everyone to shut down while the reset is still running. Database clients report that
                // cancellation in a variety of ways, and nobody is waiting on this environment, so discard it.
            }
            catch (Exception exception)
            {
                backgroundFailureTaskCompletionSource.TrySetException(exception);
                throw;
            }
        }

        // Fire-and-forget, the environment will make its way back to the pool once ready
        _ = ResetThenReturn();
    }

    public async ValueTask DisposeAsync()
    {
        // Initialize handles its own cleanup if it throws
        if (!initializeSucceeded) return;

        await WaitForInitializationToFinish();
    }

    [SuppressMessage("Octopus", "OCT1029:AsyncMethodsMustTakeACancellationToken",
        Justification = "Not applicable for disposal")]
    async Task WaitForInitializationToFinish()
    {
        if (initializationTask is not null)
        {
            try
            {
                // Make sure initialisation is fully complete or cancelled
                await initializationTask;
            }
            catch (OperationCanceledException)
            {
                // If we cancelled during initialisation that's fine, no need to throw
            }
        }
    }
}
