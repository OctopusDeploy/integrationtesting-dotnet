# Configuring test frameworks

The IsolatedApplicationPool will only create and hand out a fixed number of environments/databases at a time.
If more tests run in parallel than this, the extra tests wait until an environment is returned and reset, which can easily lead to test timeouts.

This page shows how to configure xUnit and NUnit, and explains which settings can hang a test run.

## How to configure the parallelism level

1. Pick how many tests to run at once, `N`. Lease environments where the framework's own limit applies: per test, or per test class if the framework limits whole classes.
2. Make sure the framework never has more than `N` of those units in progress at once. The limit has to count tests or classes that have *started and not finished*, not threads.
3. Create the pool with `N + 1` environments, so that one can be reset in the background while the next test is already running.

**Note:** A limit on *threads* isn't enough. A test or class that has leased an environment, and is waiting on I/O, doesn't hold a thread. The framework can then start another one, which leases another environment. Once the pool is empty, the next one waits for an environment. If the waiting blocks a thread the framework counts towards its limit, the tests holding environments may not get a thread to finish on, so nothing is ever returned. See [xUnit: Why the aggressive algorithm hangs](#why-the-aggressive-algorithm-hangs).

## Choosing the level of parallelism

More isn't always faster. Every environment is a database and an application instance, and they all compete for the same SQL Server.

We have found through experimentation across several codebases of varying size, the optimal number seems to be between 4 and 6. As with all things performance-related, tune it for your application's needs.

## xUnit.net v3

### Recommended configuration

Run one test collection per class, and use the **conservative** parallel algorithm with `MaxThreads` set to the number of tests you want to run at once:

```csharp
using Xunit;
using Xunit.Sdk;
using Xunit.v3;

[assembly: CollectionBehavior(CollectionBehavior.CollectionPerClass)]

// The conservative algorithm holds one of MaxThreads slots for the whole of each test collection's run, including
// its class fixtures, so at most this many test classes hold an environment at once.
[assembly: Parallelization(MaxThreads = TestPool.MaxConcurrentTests, Algorithm = ParallelAlgorithm.Conservative)]

[assembly: AssemblyFixture(typeof(TestPool))]
```

`Parallelization` was added in xUnit.net v3 4.0. On earlier versions, set the same values on `CollectionBehavior`:

```csharp
[assembly: CollectionBehavior(CollectionBehavior.CollectionPerClass, MaxParallelThreads = TestPool.MaxConcurrentTests, ParallelAlgorithm = ParallelAlgorithm.Conservative)]
```

Conservative is the default algorithm, but set it explicitly anyway. The whole design depends on it, and an explicit setting helps make this clear to readers.

Leave the parallel mode as `Collections`, the default. Don't use `ParallelMode.All` (4.0 and later): it limits individual tests rather than collections, so class fixtures are no longer covered by the limit.

### Creating the pool

Create the pool once for the test run, in an assembly fixture:

```csharp
public sealed class TestPool : IAsyncLifetime
{
    public const int MaxConcurrentTests = 4;

    static readonly CancellationTokenSource Shutdown = new();
    static IsolatedEnvironmentPool<ServiceProvider>? pool;

    public static IsolatedEnvironmentPool<ServiceProvider> Pool =>
        pool ?? throw new InvalidOperationException("The pool has not been initialized. Is the assembly fixture registered?");

    public async ValueTask InitializeAsync()
    {
        var newPool = new IsolatedEnvironmentPool<ServiceProvider>(
            new SqlServerTestDatabaseProvider(MyDatabaseOptions.Create()),
            new MyApplicationFactory(),
            Shutdown.Token);

        // One more than the number of tests running at once, so a returned environment can be reset while the next test runs
        await newPool.Initialize(MaxConcurrentTests + 1, TestContext.Current.CancellationToken);
        pool = newPool;
    }

    public async ValueTask DisposeAsync()
    {
        await Shutdown.CancelAsync();
        if (pool is not null) await pool.DisposeAsync();
    }
}
```

### Leasing for each test

xUnit creates a new instance of the test class for every test, so the instance can hold the environment. Lease in `InitializeAsync` rather than the constructor, so that waiting for an environment doesn't block a thread:

```csharp
public abstract class IsolatedTest : IAsyncLifetime
{
    IsolatedEnvironment<ServiceProvider>? environment;

    protected ServiceProvider Application => environment!.Application;

    public virtual async ValueTask InitializeAsync()
    {
        environment = await TestPool.Pool.Lease(TestContext.Current.CancellationToken);
    }

    public virtual ValueTask DisposeAsync()
    {
        // Returns immediately. The reset happens in the background.
        var leased = Interlocked.Exchange(ref environment, null);
        if (leased is not null) TestPool.Pool.Return(leased);
        return ValueTask.CompletedTask;
    }
}
```

**Beware:** A type which implements both `IAsyncDisposable` and `IDisposable` only has `DisposeAsync` called by xUnit.net v3. If a derived class adds an explicit `IAsyncDisposable.DisposeAsync` of its own, the base class's is never called, its environment is never returned, and the pool eventually runs dry. Make the base implementation `virtual`, and have derived classes override it and call it.

### Leasing for a test class

To share one environment between every test in a class, lease in a class fixture instead. Under the configuration above, the class fixture is created inside its collection's slot, so it counts towards `MaxThreads` like a test does:

```csharp
public class IsolatedClassFixture : IAsyncLifetime
{
    IsolatedEnvironment<ServiceProvider>? environment;

    public ServiceProvider Application => environment!.Application;

    public virtual async ValueTask InitializeAsync()
    {
        environment = await TestPool.Pool.Lease(TestContext.Current.CancellationToken);
    }

    public virtual ValueTask DisposeAsync()
    {
        var leased = Interlocked.Exchange(ref environment, null);
        if (leased is not null) TestPool.Pool.Return(leased);
        return ValueTask.CompletedTask;
    }
}

public class OrderTests(IsolatedClassFixture fixture) : IClassFixture<IsolatedClassFixture>
{
    // ...
}
```

A class must hold at most one environment at a time. Don't combine a class fixture lease with per-test leases in the same class.

### Why the conservative algorithm works

The conservative algorithm limits the number of test collections in progress with a semaphore. It takes a slot before it starts running a collection, and gives it back when the collection's run has finished. Class fixtures are created and disposed as part of that run, and a test that's awaiting something keeps its collection's slot. With one collection per class, at most `MaxThreads` classes hold an environment at once, whatever the tests are doing.

This has been the case since the conservative algorithm was added, in xUnit.net v2 2.8. The semaphore lives in:

- v2: `XunitTestAssemblyRunner.RunTestCollectionAsync`
- v3 before 4.0: `XunitTestAssemblyRunnerBaseContext.RunTestCollection`
- v3 4.0 and later: `ExecutionScheduler`, which `CoreTestAssemblyRunner.RunTestCollections` uses to run each collection in `Collections` mode

The xUnit.net documentation describes the conservative algorithm as limiting the number of *tests* it starts. It doesn't promise that a collection's slot covers its class fixtures. That's how all three implementations work, but check it again when you upgrade xUnit.net.

### Why the aggressive algorithm hangs

The aggressive algorithm starts every test collection at once. It limits work with a `SynchronizationContext` that has `MaxThreads` threads, rather than limiting how many collections are in progress. Async code which awaits something gives its thread back, and continues later on whichever thread is free.

Suppose the pool has 5 environments, `MaxThreads` is 4, and there are 50 test classes:

1. All 50 collections start. The first five to ask lease the five environments.
2. The remaining collections ask for environments too, and wait.
3. When a test returns its environment, the pool resets it in the background. The reset is async, and its continuations are posted to the current `SynchronizationContext`: the same four threads.

If the waiting is synchronous, e.g. a constructor calling `Lease(...).GetAwaiter().GetResult()`, each waiting test blocks one of those four threads. Once all four are blocked, nothing can run the reset's continuations, or the tests that hold environments. Nothing is ever returned. **The run hangs.**

If the waiting is asynchronous, the run doesn't deadlock, but:

- Up to `MaxThreads` collections run at once, but many more are in progress, holding the resources set up by their class fixtures, and with the time spent waiting counted against their test timeouts.
- The xUnit.net documentation warns that `[Fact(Timeout = ...)]` isn't reliable with the aggressive algorithm. A test that's slow to get an environment can time out even though it ran quickly.
- A single sync-over-async lease anywhere, in a constructor or a helper, brings the deadlock back.

The same problems apply to these settings, which also start every collection at once:

- `MaxThreads = -1` (unlimited), with either algorithm.
- xUnit.net v2 before 2.8, which only has the aggressive algorithm.

### Settings outside your code can override this

Runner settings take precedence over the assembly attributes. Any of these turn the protection off:

- `xunit.runner.json`: `"parallelAlgorithm": "aggressive"`, or `"maxParallelThreads"` set to `-1` or a value bigger than your pool.
- The command line: `-parallelAlgorithm aggressive`, `-maxThreads` or `-parallelMode all` for the console runner, or `--parallel-algorithm aggressive`, `--max-threads` or `--parallel` on Microsoft Testing Platform.
- `testconfig.json` (Microsoft Testing Platform) or a `.runsettings` file (VSTest) with the same settings.
- IDE test runner settings.

Make sure lease waits are bounded, so that a misconfigured run fails rather than hangs: pass `Lease` a cancellation token with a timeout. Once one lease has timed out, environments have leaked, and every later lease would wait the full timeout too. Have later leases fail straight away instead.

### Custom test frameworks

Some codebases replace xUnit.net's test assembly runner with their own, which runs collections through a `SemaphoreSlim`. These custom runners were written because the only algorithm when they were written, aggressive, limits threads rather than tests in progress.

A custom runner is still useful when you need more than a single limit, e.g. different limits for different kinds of test in the same assembly, or starting known slow test classes first. Otherwise, the conservative algorithm does the same job with no code to maintain, and it doesn't depend on runner internals that change between major xUnit.net versions.

## NUnit

### Recommended configuration

Run fixtures in parallel with each other, `N` at a time:

```csharp
using NUnit.Framework;

// Fixtures run in parallel with one another, but the tests within a fixture run one at a time, because a fixture
// keeps each test's state in its fields. Each running test has an environment of its own from the pool.
[assembly: Parallelizable(ParallelScope.Fixtures)]
[assembly: LevelOfParallelism(TestParallelism.LevelOfParallelism)]

public static class TestParallelism
{
    public const int LevelOfParallelism = 5;
}
```

Create the pool in a `[SetUpFixture]` outside any namespace, so it covers the whole assembly:

```csharp
[SetUpFixture]
public class TestPool
{
    static readonly CancellationTokenSource Shutdown = new();
    static IsolatedEnvironmentPool<ServiceProvider>? pool;

    public static IsolatedEnvironmentPool<ServiceProvider> Pool =>
        pool ?? throw new InvalidOperationException("The pool has not been initialized.");

    [OneTimeSetUp]
    public async Task CreatePool()
    {
        var newPool = new IsolatedEnvironmentPool<ServiceProvider>(
            new SqlServerTestDatabaseProvider(MyDatabaseOptions.Create()),
            new MyApplicationFactory(),
            Shutdown.Token);

        await newPool.Initialize(TestParallelism.LevelOfParallelism + 1, CancellationToken.None);
        pool = newPool;
    }

    [OneTimeTearDown]
    public async Task DisposePool()
    {
        await Shutdown.CancelAsync();
        if (pool is not null) await pool.DisposeAsync();
    }
}
```

Lease in `[SetUp]` and return in `[TearDown]`, in a base class:

```csharp
public abstract class IsolatedTestFixture
{
    IsolatedEnvironment<ServiceProvider>? environment;

    protected ServiceProvider Application => environment!.Application;

    [SetUp]
    public async Task LeaseEnvironment()
    {
        environment = await TestPool.Pool.Lease(CancellationToken.None);
    }

    [TearDown]
    public void ReturnEnvironment()
    {
        // The pool disposes the application and resets the database in the background
        if (environment is not null) TestPool.Pool.Return(environment);
        environment = null;
    }
}
```

NUnit runs a base class's `[SetUp]` methods before a derived class's, and its `[TearDown]` methods after. Keeping the lease in the base class means the environment is still returned when a derived class's setup fails.

### Why per-test leasing works

NUnit runs tests on `LevelOfParallelism` worker threads. A test, including its `[SetUp]` and `[TearDown]`, runs on one worker from start to finish. An async test or setup method blocks the worker until it completes. So at most `LevelOfParallelism` tests hold an environment at once.

To run the tests within a fixture in parallel too, use `ParallelScope.All` or `ParallelScope.Children`. Then also add `[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]`, so that each test has its own fixture instance and its own `environment` field.

### Don't lease in `[OneTimeSetUp]`

NUnit doesn't hold a worker for the whole of a fixture's run. A worker runs the fixture's `[OneTimeSetUp]`, queues its tests, and is then free to start the next fixture. `[OneTimeTearDown]` is queued as a separate piece of work once the fixture's tests have all finished. See `CompositeWorkItem` in NUnit's source.

So more fixtures than `LevelOfParallelism` can be past `[OneTimeSetUp]` at once. If each one leases an environment there:

1. The first `N + 1` fixtures lease the whole pool, and queue their tests.
2. The next fixtures' `[OneTimeSetUp]` methods wait for an environment, each blocking a worker.
3. Once every worker is waiting, the tests of the fixtures holding environments never get a worker. Their `[OneTimeTearDown]` never runs, and nothing is returned. **The run hangs.**

To share expensive setup between the tests of a fixture, lease per test, and use [snapshots](reference.md#snapshots) to restore the state after the setup.

## Summary

| | Safe | Hangs, or can hang |
| - | - | - |
| xUnit.net v3 4.0 and later | `Parallelization(MaxThreads = N, Algorithm = Conservative)`, `Collections` mode | `Algorithm = Aggressive`, `MaxThreads = -1`, `ParallelMode.All` with class fixture leases |
| xUnit.net v3 before 4.0, v2 2.8 and later | `CollectionBehavior(MaxParallelThreads = N, ParallelAlgorithm = Conservative)` | `ParallelAlgorithm = Aggressive`, `MaxParallelThreads = -1` |
| xUnit.net v2 before 2.8 | A custom test assembly runner which limits collections | Anything else with a limited pool |
| NUnit | `Parallelizable(ParallelScope.Fixtures)`, `LevelOfParallelism(N)`, lease in `[SetUp]` | Leasing in `[OneTimeSetUp]` with parallel fixtures |

In every case, create the pool with `N + 1` environments, and give lease waits a timeout.
