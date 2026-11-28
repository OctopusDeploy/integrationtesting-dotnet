using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Octopus.IntegrationTesting.SqlServer;
using Octopus.IntegrationTesting.SqlServer.Backups;

namespace Octopus.IntegrationTesting.Tests.SqlServer;

/// <summary>
/// Exercises the library against a real SQL Server, the way a consumer would use it: a small "shop" database,
/// created from scratch by <see cref="CreateShopDatabase"/>, is pooled, modified, reset, snapshotted and backed up.
/// </summary>
/// <remarks>
/// The SQL Server is found through the same environment variables as the Octopus Server integration tests:
/// SQL_IntegrationTest_Instance (defaults to "(local)"), SQL_IntegrationTest_Username and
/// SQL_IntegrationTest_Password. Leave the username and password unset to use Windows authentication.
/// SQL_IntegrationTest_SnapshotPath may name a directory on the SQL Server for backups; otherwise the server's
/// default backup directory is used.
/// </remarks>
public sealed class EndToEndTests : IAsyncLifetime
{
    const string DatabaseNamePrefix = "IntegrationTesting-EndToEnd";

    const string SchemaAndSeedDataSql =
        """
        CREATE TABLE dbo.SchemaVersion (Version int NOT NULL PRIMARY KEY);
        CREATE TABLE dbo.Setting ([Key] nvarchar(50) NOT NULL PRIMARY KEY, [Value] nvarchar(max) NULL);
        CREATE TABLE dbo.Customer (Id int IDENTITY NOT NULL PRIMARY KEY, Name nvarchar(100) NOT NULL);
        CREATE TABLE dbo.[Order] (
            Id int IDENTITY NOT NULL PRIMARY KEY,
            CustomerId int NOT NULL REFERENCES dbo.Customer (Id),
            Total decimal(18, 2) NOT NULL,
            PlacedAt datetimeoffset NOT NULL);

        INSERT INTO dbo.SchemaVersion (Version) VALUES (1);
        INSERT INTO dbo.Setting ([Key], [Value]) VALUES (N'installation-id', N'created-with-the-database'), (N'theme', N'dark');
        INSERT INTO dbo.Customer (Name) VALUES (N'Alice'), (N'Bob');
        INSERT INTO dbo.[Order] (CustomerId, Total, PlacedAt) SELECT Id, 12.50, SYSDATETIMEOFFSET() FROM dbo.Customer WHERE Name = N'Alice';
        """;

    // Touches every table the reset has to deal with: inserts, an update, and deletes on both sides of the foreign key
    const string ModifyEverythingSql =
        """
        INSERT INTO dbo.Customer (Name) VALUES (N'Carol');
        INSERT INTO dbo.[Order] (CustomerId, Total, PlacedAt) SELECT Id, 99.00, SYSDATETIMEOFFSET() FROM dbo.Customer WHERE Name = N'Carol';
        UPDATE dbo.Customer SET Name = N'Robert' WHERE Name = N'Bob';
        DELETE FROM dbo.[Order] WHERE CustomerId IN (SELECT Id FROM dbo.Customer WHERE Name = N'Alice');
        DELETE FROM dbo.Customer WHERE Name = N'Alice';
        UPDATE dbo.Setting SET [Value] = N'light' WHERE [Key] = N'theme';
        """;

    static readonly string[] CleanContents =
    [
        "Customer Alice",
        "Customer Bob",
        "Order Alice 12.50",
        "SchemaVersion 1",
        "Setting installation-id=created-with-the-database",
        "Setting theme=dark",
    ];

    readonly CancellationTokenSource shutdown = new();
    readonly ConcurrentDictionary<string, bool> databasesToDrop = new();
    int databasesCreatedFromScratch;

    static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        // Has the pools abandon any resets still running in the background, as the end of a test run would
        await shutdown.CancelAsync();
        shutdown.Dispose();

        foreach (var databaseName in databasesToDrop.Keys)
        {
            await DropDatabase(databaseName, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Pool_GivesEachLeaseItsOwnDatabase_AndReturnsItToTheCleanStateBeforeTheNextLease()
    {
        await using var pool = CreatePool(DatabaseOptions("pool", withBackups: true));
        await pool.Initialize(2, CancellationToken);

        var first = await pool.Lease(CancellationToken);
        var second = await pool.Lease(CancellationToken);

        first.Database.Name.Should().NotBe(second.Database.Name);
        (await first.Application.Contents(CancellationToken)).Should().Equal(CleanContents);
        (await second.Application.Contents(CancellationToken)).Should().Equal(CleanContents);
        databasesCreatedFromScratch.Should().Be(1, "the second database should have been restored from a backup of the first");

        await first.Application.Execute(ModifyEverythingSql, CancellationToken);

        (await first.Application.Contents(CancellationToken)).Should().NotEqual(CleanContents);
        (await second.Application.Contents(CancellationToken)).Should().Equal(CleanContents, "what one lease does must not be visible to another");

        // The other environment is still leased, so this waits for the returned one to be reset
        pool.Return(first);
        var firstAgain = await pool.Lease(CancellationToken);

        firstAgain.Database.Name.Should().Be(first.Database.Name);
        (await firstAgain.Application.Contents(CancellationToken)).Should().Equal(CleanContents);

        pool.Return(firstAgain);
        pool.Return(second);
    }

    [Fact]
    public async Task Pool_AppliesRowFiltersExcludedTablesAndAdditionalSql_ToFreshDatabasesAndToResetOnes()
    {
        var resetScriptGenerationOptions = new ResetScriptGenerationOptions
        {
            IncludeTable = table => table != new Table("dbo", "SchemaVersion"),
            // UNKNOWN rather than false for installation-id, which must still be left out like any other filtered row
            RowFilters = new Dictionary<Table, string> { [new Table("dbo", "Setting")] = "NULLIF([Key], N'installation-id') <> N''" },
            AfterResetAdditionalSql = "INSERT INTO dbo.Setting ([Key], [Value]) VALUES (N'test-run', N'decided-at-the-start-of-the-run')",
        };
        string[] expectedCleanContents =
        [
            "Customer Alice",
            "Customer Bob",
            "Order Alice 12.50",
            "SchemaVersion 1",
            "Setting test-run=decided-at-the-start-of-the-run",
            "Setting theme=dark",
        ];

        await using var pool = CreatePool(DatabaseOptions("customised", withBackups: true, resetScriptGenerationOptions: resetScriptGenerationOptions));
        await pool.Initialize(2, CancellationToken);

        // One of these was created from scratch and the other restored from its backup. Both must match a reset database.
        var first = await pool.Lease(CancellationToken);
        var second = await pool.Lease(CancellationToken);
        (await first.Application.Contents(CancellationToken)).Should().Equal(expectedCleanContents);
        (await second.Application.Contents(CancellationToken)).Should().Equal(expectedCleanContents);

        await first.Application.Execute(ModifyEverythingSql, CancellationToken);
        await first.Application.Execute("UPDATE dbo.SchemaVersion SET Version = 2; DELETE FROM dbo.Setting;", CancellationToken);
        await first.Reset(CancellationToken);

        (await first.Application.Contents(CancellationToken)).Should().Equal(
            expectedCleanContents.Select(row => row == "SchemaVersion 1" ? "SchemaVersion 2" : row),
            "an excluded table is left completely alone");

        pool.Return(first);
        pool.Return(second);
    }

    [Fact]
    public async Task Snapshot_CanBeRestored_AndTheCleanStateCanStillBeReturnedTo()
    {
        await using var pool = CreatePool(DatabaseOptions("snapshot", withBackups: false));
        await pool.Initialize(1, CancellationToken);
        var environment = await pool.Lease(CancellationToken);

        await environment.Application.Execute("INSERT INTO dbo.Customer (Name) VALUES (N'Carol')", CancellationToken);
        var snapshot = await environment.Database.CaptureSnapshot(CancellationToken);
        var snapshotContents = await environment.Application.Contents(CancellationToken);

        await environment.Application.Execute(ModifyEverythingSql, CancellationToken);
        await environment.Reset(snapshot, CancellationToken);

        snapshotContents.Should().Contain("Customer Carol");
        (await environment.Application.Contents(CancellationToken)).Should().Equal(snapshotContents);

        await environment.Reset(CancellationToken);

        (await environment.Application.Contents(CancellationToken)).Should().Equal(CleanContents);

        pool.Return(environment);
    }

    [Fact]
    public async Task LaterTestRun_RestoresTheBackupLeftByAnEarlierRun_UntilTheSchemaStateChanges()
    {
        // Each provider stands in for a separate test run: nothing is shared between them but the SQL Server's disk
        async Task<ITestDatabase> ProvisionInNewTestRun(string schemaStateIdentifier) =>
            await new SqlServerTestDatabaseProvider(DatabaseOptions("later-run", withBackups: true, schemaStateIdentifier))
                .ProvisionCleanDatabase(0, CancellationToken);

        var schemaState = $"schema-{Guid.NewGuid():N}";

        var firstRun = await ProvisionInNewTestRun(schemaState);
        databasesCreatedFromScratch.Should().Be(1);

        // Left behind in a modified state, as it would be by a test run which was stopped part-way through
        await Execute(firstRun.ConnectionString, ModifyEverythingSql, CancellationToken);

        var secondRun = await ProvisionInNewTestRun(schemaState);
        databasesCreatedFromScratch.Should().Be(1, "the backup from the first run is still current");
        (await Contents(secondRun.ConnectionString, CancellationToken)).Should().Equal(CleanContents);

        var changedSchemaState = $"schema-{Guid.NewGuid():N}";

        var thirdRun = await ProvisionInNewTestRun(changedSchemaState);
        databasesCreatedFromScratch.Should().Be(2, "a backup of a different schema state must not be restored");
        (await Contents(thirdRun.ConnectionString, CancellationToken)).Should().Equal(CleanContents);

        await ProvisionInNewTestRun(changedSchemaState);
        databasesCreatedFromScratch.Should().Be(2, "the stale backup should have been replaced by one of the new schema state");
    }

    [Fact]
    public async Task Reset_WhenSomethingIsStillHoldingLocks_ThrowsDescribingTheBlockingSession()
    {
        // The reset waits for the command timeout before giving up, so shorten it to keep the test quick
        await using var pool = CreatePool(DatabaseOptions("blocked-reset", withBackups: false, commandTimeoutInSeconds: 2));
        await pool.Initialize(1, CancellationToken);
        var environment = await pool.Lease(CancellationToken);

        await using var connection = new SqlConnection(environment.Database.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(CancellationToken);
        await using var command = new SqlCommand("UPDATE dbo.Customer SET Name = N'Left behind by a test'", connection, transaction);
        await command.ExecuteNonQueryAsync(CancellationToken);

        var exception = await environment.Invoking(e => e.Reset(CancellationToken)).Should().ThrowAsync<DatabaseResetTimeoutException>();

        exception.Which.Message.Should().Contain(environment.Database.Name).And.Contain("Left behind by a test");
    }

    [Fact]
    public async Task DatabaseBackup_UsedOnItsOwn_CopiesADatabaseAndCarriesItsDescription()
    {
        var sourceDatabaseName = $"{DatabaseNamePrefix}-backup-source";
        var copyDatabaseName = $"{DatabaseNamePrefix}-backup-copy";
        var copyConnectionString = ConnectionString(copyDatabaseName);
        var backupName = $"{DatabaseNamePrefix}-standalone";
        var description = $"taken-by-{Guid.NewGuid():N}";
        databasesToDrop[copyDatabaseName] = true;
        await CreateShopDatabase(sourceDatabaseName, CancellationToken);

        // Any database's connection string will do, including that of one which doesn't exist yet
        var backup = await SqlServerDatabaseBackup.BackupToDisk(copyConnectionString, sourceDatabaseName, backupName, BackupDirectory, CancellationToken, description);
        await backup.RestoreTo(copyDatabaseName, CancellationToken);

        (await Contents(copyConnectionString, CancellationToken)).Should().Equal(CleanContents);

        var existingBackup = SqlServerDatabaseBackup.FromExisting(copyConnectionString, backupName, BackupDirectory);
        (await existingBackup.FindDescription(CancellationToken)).Should().Be(description);

        await Execute(copyConnectionString, ModifyEverythingSql, CancellationToken);
        await existingBackup.RestoreTo(copyDatabaseName, CancellationToken, onlyIfDatabaseDoesNotExist: true);
        (await Contents(copyConnectionString, CancellationToken)).Should().NotEqual(CleanContents, "the existing database should have been left alone");

        await existingBackup.RestoreTo(copyDatabaseName, CancellationToken);
        (await Contents(copyConnectionString, CancellationToken)).Should().Equal(CleanContents);

        var missingBackup = SqlServerDatabaseBackup.FromExisting(copyConnectionString, $"{DatabaseNamePrefix}-never-taken", BackupDirectory);
        (await missingBackup.FindDescription(CancellationToken)).Should().BeNull();
    }

    IsolatedEnvironmentPool<ShopApplication> CreatePool(PooledDatabaseOptions options) =>
        new(new SqlServerTestDatabaseProvider(options), new ShopApplicationFactory(), shutdown.Token);

    /// <param name="scenario">Keeps the databases and backup of each test apart, so that they can run in any order.</param>
    /// <param name="withBackups">Whether databases after the first are restored from a backup of it.</param>
    /// <param name="schemaStateIdentifier">Unique by default, so that a backup left by an earlier run of these tests is never re-used.</param>
    /// <param name="resetScriptGenerationOptions"></param>
    /// <param name="commandTimeoutInSeconds"></param>
    PooledDatabaseOptions DatabaseOptions(
        string scenario,
        bool withBackups,
        string? schemaStateIdentifier = null,
        ResetScriptGenerationOptions? resetScriptGenerationOptions = null,
        int? commandTimeoutInSeconds = null) =>
        new()
        {
            DatabaseName = poolIndex => $"{DatabaseNamePrefix}-{scenario}-{poolIndex}",
            ConnectionString = databaseName => ConnectionString(databaseName, commandTimeoutInSeconds),
            CreateCleanDatabase = async (database, cancellationToken) => await CreateShopDatabase(database.Name, cancellationToken),
            SchemaStateIdentifier = schemaStateIdentifier ?? $"schema-{Guid.NewGuid():N}",
            BackupStrategy = withBackups
                ? new DiskBackupStrategy($"{DatabaseNamePrefix}-{scenario}", _ => BackupDirectory)
                : NoBackupStrategy.Instance,
            ResetScriptGenerationOptions = resetScriptGenerationOptions ?? new ResetScriptGenerationOptions(),
        };

    async Task CreateShopDatabase(string databaseName, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref databasesCreatedFromScratch);

        await DropDatabase(databaseName, cancellationToken);
        await Execute(ConnectionString("master"), $"CREATE DATABASE [{databaseName}]", cancellationToken);
        await Execute(ConnectionString(databaseName), SchemaAndSeedDataSql, cancellationToken);
    }

    async Task DropDatabase(string databaseName, CancellationToken cancellationToken)
    {
        // Registered before anything is created, so that a database is cleaned up however far its test got. Restored
        // databases are created by the library rather than by us, so they are registered here on their way out too.
        databasesToDrop[databaseName] = true;

        await Execute(
            ConnectionString("master"),
            $"""
             IF DB_ID(N'{databaseName}') IS NOT NULL
             BEGIN
                 ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                 DROP DATABASE [{databaseName}];
             END
             """,
            cancellationToken);
    }

    /// <summary>
    /// A directory on the machine running SQL Server. Null uses the server's default backup directory, which it can
    /// always write to.
    /// </summary>
    static string? BackupDirectory => Environment.GetEnvironmentVariable("SQL_IntegrationTest_SnapshotPath");

    static string ConnectionString(string databaseName, int? commandTimeoutInSeconds = null)
    {
        var instance = Environment.GetEnvironmentVariable("SQL_IntegrationTest_Instance");
        var username = Environment.GetEnvironmentVariable("SQL_IntegrationTest_Username");
        var password = Environment.GetEnvironmentVariable("SQL_IntegrationTest_Password");

        if (string.IsNullOrEmpty(username) != string.IsNullOrEmpty(password))
        {
            throw new InvalidOperationException(
                "To connect to SQL Server with a username and password, set both the SQL_IntegrationTest_Username and SQL_IntegrationTest_Password environment variables. "
                + "To use Windows authentication, set neither of them.");
        }

        var builder = new SqlConnectionStringBuilder
        {
            DataSource = string.IsNullOrEmpty(instance) ? "(local)" : instance,
            InitialCatalog = databaseName,
            TrustServerCertificate = true,
            ConnectTimeout = 15,

            // These tests drop and restore databases over and over. A pooled connection to a database which has since
            // been replaced is broken, and would fail whichever test happened to be handed it next.
            Pooling = false,
        };

        if (commandTimeoutInSeconds is { } commandTimeout) builder.CommandTimeout = commandTimeout;

        if (string.IsNullOrEmpty(username))
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new InvalidOperationException(
                    "These tests need a SQL Server. Windows authentication is only available on Windows, so set the SQL_IntegrationTest_Instance, "
                    + "SQL_IntegrationTest_Username and SQL_IntegrationTest_Password environment variables.");
            }

            builder.IntegratedSecurity = true;
        }
        else
        {
            builder.UserID = username;
            builder.Password = password;
        }

        return builder.ConnectionString;
    }

    static async Task Execute(string connectionString, string sql, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Every row in the database, described without its generated ID, which a reset does not preserve.
    /// </summary>
    static async Task<string[]> Contents(string connectionString, CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT N'SchemaVersion ' + CAST(Version AS nvarchar(10)) FROM dbo.SchemaVersion
            UNION ALL SELECT N'Setting ' + [Key] + N'=' + [Value] FROM dbo.Setting
            UNION ALL SELECT N'Customer ' + Name FROM dbo.Customer
            UNION ALL SELECT N'Order ' + c.Name + N' ' + CAST(o.Total AS nvarchar(20)) FROM dbo.[Order] o INNER JOIN dbo.Customer c ON c.Id = o.CustomerId
            """;

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var rows = new List<string>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(reader.GetString(0));
        }

        return rows.Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Stands in for the system under test. A real one would be a service provider or IoC container scope.
    /// </summary>
    sealed class ShopApplication(string connectionString) : IAsyncDisposable
    {
        public Task Execute(string sql, CancellationToken cancellationToken) => EndToEndTests.Execute(connectionString, sql, cancellationToken);

        public Task<string[]> Contents(CancellationToken cancellationToken) => EndToEndTests.Contents(connectionString, cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class ShopApplicationFactory : IApplicationFactory<ShopApplication>
    {
        public ValueTask<ShopApplication> CreateApplication(ITestDatabase database, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new ShopApplication(database.ConnectionString));
    }
}
