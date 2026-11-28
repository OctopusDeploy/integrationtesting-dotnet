using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;

namespace Octopus.IntegrationTesting.Tests;

public class IsolatedEnvironmentPoolTests
{
    readonly List<string> events = [];

    [Fact]
    public async Task ReturnedEnvironment_IsResetAndGivenAFreshApplication_BeforeItIsLeasedAgain()
    {
        await using var pool = CreatePool();
        await pool.Initialize(1, TestContext.Current.CancellationToken);

        var firstLease = await pool.Lease(TestContext.Current.CancellationToken);
        var firstApplication = firstLease.Application;
        var database = (FakeDatabase)firstLease.Database;
        events.Should().Equal(["create application"], "a freshly provisioned database is already clean");
        events.Clear();

        pool.Return(firstLease);

        // The pool only holds one environment, so this waits for the reset to finish
        var secondLease = await pool.Lease(TestContext.Current.CancellationToken);

        secondLease.Database.Should().BeSameAs(database);
        secondLease.Application.Should().NotBeSameAs(firstApplication);
        secondLease.Application.IsDisposed.Should().BeFalse();

        // The old application must be gone before the reset, or anything it still has running could write to the
        // database after it has been reset
        events.Should().Equal("dispose application", "restore clean state", "create application");
    }

    [Fact]
    public async Task Lease_WhenCancelledWhileWaitingForAnEnvironment_ThrowsOperationCanceled()
    {
        await using var pool = CreatePool();
        await pool.Initialize(1, TestContext.Current.CancellationToken);
        await pool.Lease(TestContext.Current.CancellationToken);

        using var cancellationTokenSource = new CancellationTokenSource();
        var secondLease = pool.Lease(cancellationTokenSource.Token);
        await cancellationTokenSource.CancelAsync();

        await secondLease.Invoking(async lease => await lease).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Lease_WhenAReturnedEnvironmentFailsToReset_ThrowsTheFailureRatherThanWaitingForever()
    {
        await using var pool = CreatePool();
        await pool.Initialize(1, TestContext.Current.CancellationToken);
        var lease = await pool.Lease(TestContext.Current.CancellationToken);
        ((FakeDatabase)lease.Database).RestoreFailure = new InvalidOperationException("Reset failed");

        pool.Return(lease);

        await pool.Invoking(p => p.Lease(TestContext.Current.CancellationToken))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("Reset failed");
    }

    [Fact]
    public async Task Initialize_WhenProvisioningFails_Throws()
    {
        await using var pool = CreatePool(provisionFailure: new InvalidOperationException("Provisioning failed"));

        await pool.Invoking(p => p.Initialize(2, TestContext.Current.CancellationToken).AsTask())
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("Provisioning failed");
    }

    IsolatedEnvironmentPool<FakeApplication> CreatePool(Exception? provisionFailure = null) =>
        new(new FakeDatabaseProvider(events, provisionFailure), new FakeApplicationFactory(events), TestContext.Current.CancellationToken);

    sealed class FakeApplication(List<string> events) : IAsyncDisposable
    {
        public bool IsDisposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            events.Add("dispose application");
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }
    }

    sealed class FakeApplicationFactory(List<string> events) : IApplicationFactory<FakeApplication>
    {
        public ValueTask<FakeApplication> CreateApplication(ITestDatabase database, CancellationToken cancellationToken)
        {
            events.Add("create application");
            return ValueTask.FromResult(new FakeApplication(events));
        }
    }

    sealed class FakeDatabaseProvider(List<string> events, Exception? provisionFailure) : ITestDatabaseProvider
    {
        public Task<ITestDatabase> ProvisionCleanDatabase(int poolIndex, CancellationToken cancellationToken) =>
            provisionFailure is null
                ? Task.FromResult<ITestDatabase>(new FakeDatabase(poolIndex, events))
                : Task.FromException<ITestDatabase>(provisionFailure);
    }

    sealed class FakeDatabase(int poolIndex, List<string> events) : ITestDatabase
    {
        public Exception? RestoreFailure { get; set; }

        public int PoolIndex => poolIndex;

        public string Name => $"fake-{poolIndex}";

        public string ConnectionString => "";

        public Task RestoreCleanState(CancellationToken cancellationToken)
        {
            if (RestoreFailure is not null) return Task.FromException(RestoreFailure);

            events.Add("restore clean state");
            return Task.CompletedTask;
        }

        public Task<IDatabaseSnapshot> CaptureSnapshot(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task RestoreSnapshot(IDatabaseSnapshot snapshot, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
