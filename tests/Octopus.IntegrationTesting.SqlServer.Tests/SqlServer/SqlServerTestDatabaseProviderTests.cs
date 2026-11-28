using System.Threading;
using Octopus.IntegrationTesting.SqlServer;

namespace Octopus.IntegrationTesting.Tests.SqlServer;

public class SqlServerTestDatabaseProviderTests
{
    const string SchemaStateIdentifier = "schema-v1";

    [Fact]
    public async Task ProvisionCleanDatabase_WhenProvisioningConcurrently_CreatesAndBacksUpOnlyTheFirstDatabase()
    {
        var backupStrategy = new FakeBackupStrategy();
        var createdDatabases = new List<string>();
        var firstCreationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirstCreation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // A stored reset script, and no row filters or additional SQL, means provisioning never connects to SQL Server
        var resetScriptStore = new InMemoryResetScriptStore();
        await resetScriptStore.Save(SchemaStateIdentifier, "-- reset script", TestContext.Current.CancellationToken);

        var provider = new SqlServerTestDatabaseProvider(new PooledDatabaseOptions
        {
            DatabaseName = poolIndex => $"test-{poolIndex}",
            ConnectionString = name => $"Database={name}",
            CreateCleanDatabase = async (database, cancellationToken) =>
            {
                lock (createdDatabases) createdDatabases.Add(database.Name);
                firstCreationStarted.TrySetResult();
                await finishFirstCreation.Task.WaitAsync(cancellationToken);
            },
            SchemaStateIdentifier = SchemaStateIdentifier,
            BackupStrategy = backupStrategy,
            ResetScriptStore = resetScriptStore,
        });

        var first = provider.ProvisionCleanDatabase(0, TestContext.Current.CancellationToken);
        await firstCreationStarted.Task.WaitAsync(TestContext.Current.CancellationToken);

        // These start while the first database is still being created, when there is no backup to restore from yet
        var others = Enumerable.Range(1, 3).Select(i => provider.ProvisionCleanDatabase(i, TestContext.Current.CancellationToken)).ToArray();
        finishFirstCreation.SetResult();
        await Task.WhenAll([first, ..others]);

        createdDatabases.Should().Equal("test-0");
        backupStrategy.BackupCount.Should().Be(1);
        backupStrategy.RestoredDatabases.Should().BeEquivalentTo("test-1", "test-2", "test-3");
    }

    sealed class FakeBackupStrategy : IDatabaseBackupStrategy
    {
        volatile bool hasBackup;
        int backupCount;

        public int BackupCount => backupCount;

        public List<string> RestoredDatabases { get; } = [];

        public Task<bool> TryRestore(PooledDatabaseInfo database, string schemaStateIdentifier, CancellationToken cancellationToken)
        {
            if (!hasBackup) return Task.FromResult(false);

            lock (RestoredDatabases) RestoredDatabases.Add(database.Name);
            return Task.FromResult(true);
        }

        public Task Backup(PooledDatabaseInfo database, string schemaStateIdentifier, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref backupCount);
            hasBackup = true;
            return Task.CompletedTask;
        }
    }
}
