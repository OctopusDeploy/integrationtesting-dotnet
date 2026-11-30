# Reference

## Isolated environments

A test is isolated when nothing it does can be seen by another test. Two things make that hard for an integration test: the data it leaves in the database, and the state it leaves in memory (singletons, caches, configuration). This library resets the database, and manages the application's lifecycle by creating a fresh instance for each test and disposing it afterwards. Making sure the application keeps no state outside that instance is up to you.

An `IsolatedEnvironmentPool<TApplication>` holds a number of *environments*. Each `IsolatedEnvironment<TApplication>` pairs:

- a **database**, in a known clean state, and
- an **application**: an instance of the system under test, holding all of its in-memory state. This is typically a root scope from an IoC container, or a service provider. You tell the library how to create one.

A test leases an environment, has exclusive use of it, and returns it. The pool then, in the background:

1. Disposes the application, so that nothing it is still doing can get in the way of the reset or write to the database afterwards.
2. Returns the database to its clean state, by deleting every row and re-inserting the clean ones.
3. Creates a fresh application.
4. Makes the environment available to the next test.

Bringing up the pool is made fast by doing the expensive work once:

- The first database is created from scratch, by you. This is usually slow, as it runs every schema migration.
- That database is backed up. Every other database in the pool is restored from the backup, and so are the databases of later test runs.
- The script which returns a database to its clean state is generated once, and can be kept for later test runs too.

Both caches are tied to a *schema state identifier* that you provide, such as a hash of your schema migrations. When it changes, they are rebuilt.

## Database backup and restore

The backup and restore code is useful by itself, and does not depend on the pool:

- `SqlServerDatabaseBackup` takes a full backup of a database, and restores it under as many database names as you like.
- A backup can carry a description of what it contains, so a backup left by an earlier run can be re-used while it is current and replaced when it goes stale.

## Using the pool

### 1. Say how to create the application

Implement `IApplicationFactory<TApplication>`. It is called once for each test, and is given the database that test will use. `TApplication` can be any type which is `IAsyncDisposable`.

This example uses Microsoft.Extensions.DependencyInjection, building a new service provider for each test:

```csharp
public sealed class MyApplicationFactory : IApplicationFactory<ServiceProvider>
{
    public ValueTask<ServiceProvider> CreateApplication(ITestDatabase database, CancellationToken cancellationToken)
    {
        var services = new ServiceCollection();
        services.AddMyApplication(connectionString: database.ConnectionString);
        return ValueTask.FromResult(services.BuildServiceProvider());
    }
}
```

Every singleton must be created afresh by `CreateApplication`. Anything shared between the applications it returns is shared between tests.

### 2. Describe the databases

```csharp
var databaseOptions = new PooledDatabaseOptions
{
    // One database for each position in the pool
    DatabaseName = poolIndex => $"MyApp-Tests-{poolIndex}",
    ConnectionString = databaseName =>
        $"Server=localhost;Database={databaseName};User Id=sa;Password=...;TrustServerCertificate=true",

    // Called for the first database only, when there is no usable backup
    CreateCleanDatabase = async (database, cancellationToken) =>
    {
        await MyDatabase.DropAndCreate(database.ConnectionString, cancellationToken);
        await MyDatabase.RunMigrations(database.ConnectionString, cancellationToken);
        await MyDatabase.InsertSeedData(database.ConnectionString, cancellationToken);
    },

    // Backups and reset scripts from earlier runs are only re-used while this is unchanged
    SchemaStateIdentifier = MyDatabase.HashOfAllMigrations(),
};
```

Those four properties are required. With only those set, every database in the pool is created from scratch and nothing is kept between test runs, which is correct but slow. See [Speeding up later test runs](#speeding-up-later-test-runs).

### 3. Create the pool

Create one pool for the whole test run, and dispose it at the end.

```csharp
var pool = new IsolatedEnvironmentPool<ServiceProvider>(
    new SqlServerTestDatabaseProvider(databaseOptions),
    new MyApplicationFactory(),
    shutdownToken: testRunCancellationToken);

// Returns as soon as the first environment is ready. The rest are added in the background.
await pool.Initialize(size: 6, cancellationToken);
```

A pool one larger than the number of tests you run concurrently works well, because resetting happens in the background while the next test is already running.

Your test framework must limit how many tests hold an environment at once, not just how many threads are running, and some parallelism settings can hang the run. See [Configuring test frameworks](configuring-test-frameworks.md).

### 4. Lease an environment in each test

```csharp
var environment = await pool.Lease(cancellationToken);
try
{
    var orders = environment.Application.GetRequiredService<IOrderService>();
    await orders.PlaceOrder(...);

    // Assert against the application, or directly against environment.Database.ConnectionString
}
finally
{
    // Returns immediately. The reset happens in the background.
    pool.Return(environment);
}
```

**Always return what you lease**, including when the test or its setup fails. An environment which is never returned is gone for the rest of the run, and once they are all gone every remaining test waits forever. In practice, put the lease and the return in your test framework's per-test setup and teardown, in a base class, so that test authors can't get it wrong. [Configuring test frameworks](configuring-test-frameworks.md) has examples for xUnit.net and NUnit.

Make sure the test has finished all of its work before returning. The reset needs to lock the tables it empties, so a transaction or background task which is still running will block it. When that happens the reset fails with a `DatabaseResetTimeoutException`, which lists the sessions holding locks and the SQL they last ran.

A reset which fails in the background has nobody waiting on it, so the pool holds on to the exception and surfaces it from `Lease`. The environment it failed on never comes back to the pool. While other environments are free, `Lease` keeps handing them out; any `Lease` which would have to wait for one throws the exception instead. Environments which fail to be created in the background, after `Initialize` has returned, are reported the same way. That way the rest of the run fails quickly rather than hanging. A reset which fails because the test run is shutting down is ignored.

## Speeding up later test runs

### Backups

Set `BackupStrategy` to have the first database backed up, and the others restored from it:

```csharp
BackupStrategy = new DiskBackupStrategy(
    backupName: "MyApp-Tests-clean",
    backupDirectory: platform => platform switch
    {
        // The standard SQL Server container can always write here
        SqlServerHostPlatform.Linux => "/var/opt/mssql/data/",
        SqlServerHostPlatform.Windows => @"C:\SqlBackups",
        _ => throw new NotSupportedException(),
    }),
```

`backupDirectory` is a path on the machine running SQL Server, which SQL Server must be able to write to. It is given the operating system SQL Server is running on, since that may differ from the one running the tests. Return null to use the server's default backup directory, which needs SQL Server 2019 or later.

The schema state identifier is stored inside the backup file, as its description. A later test run reads it back to decide whether the backup is still current, so nothing needs to be kept on the machine running the tests. SQL Server limits the length of a description, so an identifier longer than 200 characters is shortened to its first characters followed by a hash of the whole identifier.

To copy databases some other way, implement `IDatabaseBackupStrategy`.

### Reset scripts

Set `ResetScriptStore` to keep the clean state script between test runs:

```csharp
ResetScriptStore = new FileResetScriptStore(
    directory: Path.Combine(Path.GetTempPath(), "MyApp.Tests"),
    name: "MyApp-Tests"),
```

The default is `InMemoryResetScriptStore`, which regenerates the script on every run. To keep it somewhere else, implement `IResetScriptStore`.

If a stored script fails when it is run, `SqlServerTestDatabase` calls `Invalidate` on the store before the failure is reported, in case the script itself is the problem. This happens for any failure other than cancellation, including a `DatabaseResetTimeoutException`, so a test which leaves locks behind also causes the next run to regenerate the script. An `IResetScriptStore` must make sure that `TryLoad` returns null after `Invalidate`, so that the next test run generates the script again. It doesn't have to affect the script the current run has already loaded.

## Customising the clean state

The clean state starts out as whatever your database contains after `CreateCleanDatabase`. Because it is captured once and then cached, it must not include anything which should differ between test runs or between installations. `ResetScriptGenerationOptions` has a hook for each way of dealing with that.

```csharp
ResetScriptGenerationOptions = new ResetScriptGenerationOptions
{
    // Tables which tests never modify can be left alone entirely
    IncludeTable = table => table != new Table("dbo", "SchemaVersions"),

    // Keep rows out of the clean state. The value is the body of a WHERE clause selecting the rows to keep.
    RowFilters = new Dictionary<Table, string>
    {
        [new Table("dbo", "Settings")] = "[Key] NOT IN (N'license', N'installation-id')",
    },

    // Runs after every reset, and is never cached. Use it for values decided at the start of each test run.
    AfterResetAdditionalSql =
        $"INSERT INTO [dbo].[Settings] ([Key], [Value]) VALUES (N'license', N'{CreateLicenseValidFromToday()}')",

    // Formats every identifier and literal in the script. Wrap it to rewrite values as they are captured.
    SqlGenerationHelper = new FixedDatesSqlHelper(),
},
```

Excluded tables are not emptied by a reset, but they still take part in working out the order to delete tables in. Circular foreign keys between excluded tables are still not supported, and an excluded table with a foreign key to an included table will make the reset fail when it deletes the referenced rows.

Rows excluded by `RowFilters` are also deleted from each freshly created or restored database, and `AfterResetAdditionalSql` is run against it, so a database looks the same on its first use as it does after a reset.

### Rewriting values as they are captured

`ISqlGenerationHelper` formats every value written into a captured script, which makes it the place to rewrite them. Wrap `SqlServerSqlGenerationHelper`, the default implementation.

The same helper is used to capture [snapshots](#snapshots), so a rewrite applies to them too. The example below would replace every date written by a test's setup with the epoch when that state is snapshotted. If that matters, make the rewrite selective, e.g. by checking the column or the value.

```csharp
public sealed class FixedDatesSqlHelper : ISqlGenerationHelper
{
    static readonly DateTimeOffset Epoch = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

    readonly SqlServerSqlGenerationHelper inner = SqlServerSqlGenerationHelper.Instance;

    public string TableIdentifier(Table table) => inner.TableIdentifier(table);

    public string ColumnIdentifier(Column column) => inner.ColumnIdentifier(column);

    public string SqlLiteral(string sqlType, object value) =>
        value switch
        {
            // Don't freeze the moment the clean database happened to be created into the cached script
            DateTimeOffset => inner.SqlLiteral(sqlType, Epoch),
            DateTime => inner.SqlLiteral(sqlType, Epoch.UtcDateTime),
            _ => inner.SqlLiteral(sqlType, value),
        };
}
```

An `ISqlGenerationHelper` is shared by every database in the pool, so it must be safe to call concurrently.

## Snapshots

A group of tests often shares expensive setup. Rather than repeating it, capture the database once the setup is done, and restore that between the tests in the group:

```csharp
var environment = await pool.Lease(cancellationToken);

await ExpensiveSetup(environment.Application, cancellationToken);
var snapshot = await environment.Database.CaptureSnapshot(cancellationToken);

// ... run a test ...

// Restores the snapshotted rows, and replaces environment.Application with a fresh instance
await environment.Reset(snapshot, cancellationToken);

// ... run the next test ...

pool.Return(environment);
```

A snapshot holds the contents of the database but not its schema, and does not reset counters such as identity columns. It is captured with the same `IncludeTable` and `SqlGenerationHelper` as the clean state, so excluded tables are not captured, but `RowFilters` are ignored. `environment.Reset(cancellationToken)`, without a snapshot, returns to the clean state part-way through a test.

`environment.Application` is replaced by every reset, so read it from the environment each time rather than holding on to it.

## Using backup and restore on its own

### Copying a database

```csharp
using Octopus.IntegrationTesting.SqlServer.Backups;

var backup = await SqlServerDatabaseBackup.BackupToDisk(
    serverConnectionString,
    databaseName: "MyApp-Template",
    backupName: "my-app-template",
    backupDirectory: "/var/opt/mssql/data/",
    cancellationToken);

await backup.RestoreTo("MyApp-Copy-1", cancellationToken);
await backup.RestoreTo("MyApp-Copy-2", cancellationToken);
```

To restore a backup file which is already on the server's disk, without taking the backup again, use `FromExisting`:

```csharp
var backup = SqlServerDatabaseBackup.FromExisting(
    serverConnectionString,
    backupName: "my-app-template",
    backupDirectory: "/var/opt/mssql/data/");

await backup.RestoreTo("MyApp-Copy-3", cancellationToken);
```

- The initial catalog of `serverConnectionString` is ignored, so the connection string of any database on the server will do, including one which doesn't exist yet.
- `BackupToDisk` overwrites any backup previously taken under the same name.
- `FromExisting` does not check that the backup file is there. If it is missing, `RestoreTo` fails.
- `RestoreTo` replaces an existing database of that name, disconnecting anyone using it. Pass `onlyIfDatabaseDoesNotExist: true` to leave an existing database alone instead.
- `backupDirectory` is a path on the machine running SQL Server. Pass null to use the server's default backup directory, which needs SQL Server 2019 or later. There are overloads which take a `Func<SqlServerHostPlatform, string?>`, for when the path depends on the operating system SQL Server is running on.

### Re-using a backup between runs

Give the backup a description which identifies what it contains, such as a hash of your schema migrations. It is stored inside the backup file, and `FindDescription` reads it back without restoring anything.

```csharp
var version = MyDatabase.HashOfAllMigrations();

var backup = SqlServerDatabaseBackup.FromExisting(
    serverConnectionString,
    backupName: "my-app-template",
    backupDirectory: "/var/opt/mssql/data/");

if (await backup.FindDescription(cancellationToken) == version)
{
    await backup.RestoreTo("MyApp-Test", cancellationToken);
}
else
{
    await MyDatabase.DropAndCreate(connectionString, cancellationToken);
    await MyDatabase.RunMigrations(connectionString, cancellationToken);

    await SqlServerDatabaseBackup.BackupToDisk(
        serverConnectionString,
        databaseName: "MyApp-Test",
        backupName: "my-app-template",
        backupDirectory: "/var/opt/mssql/data/",
        cancellationToken,
        description: version);
}
```

The first run creates the database from scratch and backs it up. Later runs restore the backup instead, until the version changes.

- `FindDescription` returns null when the backup has no description, and when there is no readable backup file.
- A description can be at most 200 characters. `BackupToDisk` throws an `ArgumentException` if it is longer.

## Requirements and limitations

- Restoring the clean state deletes and re-inserts rows. It does not undo schema changes, and does not reset counters such as identity columns, so tests must not depend on specific generated IDs.
- Tables must be deletable in an order which satisfies their foreign keys. Circular foreign key relationships between tables are not supported.
- Backups use `BACKUP DATABASE ... TO DISK`, which needs a SQL Server whose disk you control. It is not available on Azure SQL Database; use `NoBackupStrategy`, the default, or your own `IDatabaseBackupStrategy` there.
- `SqlServerSqlGenerationHelper` formats the built-in scalar column types. It does not support `sql_variant`, `vector`, or CLR types such as `geography` and `hierarchyid`; capturing a table with a column of one of those types throws. Supply your own `ISqlGenerationHelper` to handle them.
- Rows are captured with an `ORDER BY` on every column, which SQL Server does not allow for `xml`, `text`, `ntext` and `image` columns. Capturing a table which has rows and a column of one of those types fails.
- Database and backup names are written into SQL as they are given. They are expected to come from your test code, not from anything untrusted.
