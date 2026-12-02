using System.Data;
using System.Text;
using Microsoft.Data.SqlClient;
using Octopus.IntegrationTesting.SqlServer.ResetScripts;

namespace Octopus.IntegrationTesting.SqlServer;

/// <summary>
/// Brings up a pool of SQL Server databases. The first is created from scratch (or restored from a backup left
/// by an earlier test run), the rest are restored from a backup of the first, and all of them are returned to
/// their clean state between tests by a script which deletes every row and re-inserts the clean ones.
/// </summary>
public sealed class SqlServerTestDatabaseProvider(PooledDatabaseOptions options) : ITestDatabaseProvider
{
    readonly LetFirstConsumerThroughAloneThenLetEveryoneThrough provisioningGate = new();

    string? cleanStateScript;

    internal PooledDatabaseOptions Options => options;

    internal string CleanStateScript =>
        cleanStateScript ?? throw new InvalidOperationException("The clean state script is not available until the first database has been provisioned");

    public async Task<ITestDatabase> ProvisionCleanDatabase(int poolIndex, CancellationToken cancellationToken)
    {
        var name = options.DatabaseName(poolIndex);
        var info = new PooledDatabaseInfo(poolIndex, name, options.ConnectionString(name));
        var database = new SqlServerTestDatabase(info, this);

        await provisioningGate.Wait(cancellationToken);
        try
        {
            if (!await TryRestoreFromBackup(info, cancellationToken))
            {
                await options.CreateCleanDatabase(info, cancellationToken);

                using var activity = options.ActivitySource?.StartActivity($"{nameof(ProvisionCleanDatabase)}.CreateDatabaseBackup");
                await options.BackupStrategy.Backup(info, options.SchemaStateIdentifier, cancellationToken);
            }

            cleanStateScript ??= await LoadOrGenerateCleanStateScript(database, cancellationToken);

            // A freshly created or restored database still holds the rows which the row filters leave out of the
            // clean state, and is yet to be given its volatile state. Running the whole clean state script would
            // be wasteful, so apply just those differences to make it match a database which has been reset.
            var differences = FreshDatabaseDifferencesScript();
            if (differences.Length > 0)
            {
                await database.ExecuteInTransaction(differences, cancellationToken);
            }
        }
        catch
        {
            // If something went wrong there may be no backup, so let the next attempt go alone, otherwise everyone
            // could end up racing to create their own backup
            provisioningGate.LetNextConsumerThroughAlone();
            throw;
        }

        // Once we know one db is up successfully we can let everyone through, as there should be a backup available
        provisioningGate.LetEveryoneThrough();

        return database;
    }

    async Task<bool> TryRestoreFromBackup(PooledDatabaseInfo info, CancellationToken cancellationToken)
    {
        using var activity = options.ActivitySource?.StartActivity($"{nameof(SqlServerTestDatabase)}.{nameof(TryRestoreFromBackup)}");
        return await options.BackupStrategy.TryRestore(info, options.SchemaStateIdentifier, cancellationToken);
    }

    async Task<string> LoadOrGenerateCleanStateScript(SqlServerTestDatabase database, CancellationToken cancellationToken)
    {
        var storedScript = await options.ResetScriptStore.TryLoad(options.SchemaStateIdentifier, cancellationToken);
        if (storedScript is null)
        {
            using var activity = options.ActivitySource?.StartActivity($"{nameof(database.GenerateRestoreScript)}");

            var contents = await database.GenerateRestoreScript(options.ResetScriptGenerationOptions.RowFilters, cancellationToken);
            storedScript = $"-- Reset script generated for schema state identifier {options.SchemaStateIdentifier} ---\n\n{contents}";

            await options.ResetScriptStore.Save(options.SchemaStateIdentifier, storedScript, cancellationToken);
        }

        // The volatile state is decided afresh by each test run, so it must not end up in the store
        return new StringBuilder(storedScript).AppendLine(options.ResetScriptGenerationOptions.AfterResetAdditionalSql).ToString();
    }

    string FreshDatabaseDifferencesScript()
    {
        var sqlHelper = Options.ResetScriptGenerationOptions.SqlGenerationHelper ?? SqlServerSqlGenerationHelper.Instance;
        var script = new StringBuilder();
        foreach (var (table, rowFilter) in options.ResetScriptGenerationOptions.RowFilters)
        {
            // Not "WHERE NOT (filter)": a filter which is UNKNOWN because of a NULL would leave the row behind, but the
            // reset script leaves it out, so the first test would see a different database to every later one
            script.AppendLine($"DELETE FROM {sqlHelper.TableIdentifier(table)} WHERE CASE WHEN ({rowFilter}) THEN 0 ELSE 1 END = 1");
        }

        if (!string.IsNullOrWhiteSpace(options.ResetScriptGenerationOptions.AfterResetAdditionalSql))
        {
            script.AppendLine(options.ResetScriptGenerationOptions.AfterResetAdditionalSql);
        }

        return script.ToString();
    }

    /// <summary>
    /// We want the first to provision a database to go through that process alone, because it may have to set up
    /// a fresh database and take the initial backup, and we don't want multiple competing consumers all doing
    /// that same thing at the same time. Once that's done though, we can let everyone and everything through as
    /// there will be a backup available they can take advantage of.
    /// </summary>
    sealed class LetFirstConsumerThroughAloneThenLetEveryoneThrough
    {
        readonly SemaphoreSlim semaphore = new(1);
        readonly TaskCompletionSource taskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Await the winner too, so that a cancelled wait throws rather than letting the caller through
        public async Task Wait(CancellationToken cancellationToken) =>
            await await Task.WhenAny(taskCompletionSource.Task, semaphore.WaitAsync(cancellationToken));

        public void LetEveryoneThrough() => taskCompletionSource.TrySetResult();

        // In case of an error, this can be used to keep going one-at-a-time
        public void LetNextConsumerThroughAlone()
        {
            if (taskCompletionSource.Task.IsCompleted) return;

            semaphore.Release();
        }
    }
}

sealed class SqlServerTestDatabase(PooledDatabaseInfo info, SqlServerTestDatabaseProvider provider) : ITestDatabase
{
    PooledDatabaseOptions Options => provider.Options;

    public int PoolIndex => info.PoolIndex;

    public string Name => info.Name;

    public string ConnectionString => info.ConnectionString;

    public async Task RestoreCleanState(CancellationToken cancellationToken)
    {
        using var activity = Options.ActivitySource?.StartActivity($"{nameof(SqlServerTestDatabase)}.{nameof(RestoreCleanState)}");

        try
        {
            await ExecuteReset(provider.CleanStateScript, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Have the next test run generate the script again, in case it has anything to do with the problem.
            // Not when cancelled: the pool cancels resets in progress at the end of every test run.
            Options.ResetScriptStore.Invalidate();
            throw;
        }
    }

    public async Task<IDatabaseSnapshot> CaptureSnapshot(CancellationToken cancellationToken)
    {
        using var activity = Options.ActivitySource?.StartActivity($"{nameof(SqlServerTestDatabase)}.{nameof(CaptureSnapshot)}");

        // The row filters only exist to keep unwanted rows out of the cached clean state. A snapshot is never
        // cached, so it's safe (and expected) for it to capture everything.
        var contents = await GenerateRestoreScript(ResetScriptGenerationOptions.NoRowFilters, cancellationToken);
        return new SqlServerDatabaseSnapshot($"-- Snapshot of {Name} ---\n\n{contents}");
    }

    public async Task RestoreSnapshot(IDatabaseSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (snapshot is not SqlServerDatabaseSnapshot sqlServerSnapshot)
        {
            throw new ArgumentException($"Expected a {nameof(SqlServerDatabaseSnapshot)} but was given a {snapshot.GetType().Name}", nameof(snapshot));
        }

        using var activity = Options.ActivitySource?.StartActivity($"{nameof(SqlServerTestDatabase)}.{nameof(RestoreSnapshot)}");

        await ExecuteReset(sqlServerSnapshot.RestoreScript, cancellationToken);
    }

    internal async Task<string> GenerateRestoreScript(IReadOnlyDictionary<Table, string> rowFilters, CancellationToken cancellationToken)
    {
        await using var sqlConnection = new SqlConnection(ConnectionString);
        await sqlConnection.OpenAsync(cancellationToken);
        await using var sqlTransaction = (SqlTransaction)await sqlConnection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        var sqlHelper = Options.ResetScriptGenerationOptions.SqlGenerationHelper ?? SqlServerSqlGenerationHelper.Instance;
        var generator = new ResetScriptGenerator(sqlConnection, sqlTransaction, sqlHelper);
        var (deleteScript, insertScript) = await generator.GenerateResetScript(Options.ResetScriptGenerationOptions.IncludeTable, rowFilters, cancellationToken);
        return $"{deleteScript}\n{insertScript}";
    }

    internal async Task ExecuteInTransaction(string sql, CancellationToken cancellationToken)
    {
        await using var sqlConnection = new SqlConnection(ConnectionString);
        await sqlConnection.OpenAsync(cancellationToken);
        await using var sqlTransaction = (SqlTransaction)await sqlConnection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        await using var command = new SqlCommand(sql, sqlConnection, sqlTransaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await sqlTransaction.CommitAsync(cancellationToken);
    }

    async Task ExecuteReset(string resetScript, CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteInTransaction(resetScript, cancellationToken);
        }
        catch (SqlException sqlException) when (DatabaseResetTimeoutException.IsTimeout(sqlException) && !cancellationToken.IsCancellationRequested)
        {
            // A timeout here looks like a database performance problem, but it almost always means a test left
            // something behind that is still holding locks. Wrap it up with an explanation and whatever we can
            // find out about who is holding those locks.
            var blockingSessions = await DescribeBlockingSessions(cancellationToken);
            throw new DatabaseResetTimeoutException(Name, blockingSessions, sqlException);
        }
    }

    /// <summary>
    /// Best-effort description of any other session holding locks in this database. Uses its own connection and
    /// timeout, because the caller's connection and cancellation token are in a bad way by the time we get here.
    /// </summary>
    async Task<string> DescribeBlockingSessions(CancellationToken cancellationToken)
    {
        const string query =
            """
            SELECT s.session_id,
                   s.status,
                   s.program_name,
                   s.last_request_start_time,
                   r.command,
                   r.wait_type,
                   r.blocking_session_id,
                   SUBSTRING(t.text, 1, 1000) AS sql_text
            FROM sys.dm_exec_sessions s
            LEFT JOIN sys.dm_exec_requests r ON r.session_id = s.session_id
            LEFT JOIN sys.dm_exec_connections c ON c.session_id = s.session_id
            OUTER APPLY sys.dm_exec_sql_text(COALESCE(r.sql_handle, c.most_recent_sql_handle)) t
            WHERE s.session_id <> @@SPID
              AND s.is_user_process = 1
              AND EXISTS (SELECT 1
                          FROM sys.dm_tran_locks l
                          WHERE l.request_session_id = s.session_id
                            AND l.resource_database_id = DB_ID())
            """;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));

            await using var sqlConnection = new SqlConnection(ConnectionString);
            await sqlConnection.OpenAsync(timeout.Token);

            await using var command = new SqlCommand(query, sqlConnection);
            command.CommandTimeout = 30;
            await using var reader = await command.ExecuteReaderAsync(timeout.Token);

            var sessions = new StringBuilder();
            while (await reader.ReadAsync(timeout.Token))
            {
                sessions.Append("  - ");
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    if (i > 0) sessions.Append(", ");
                    var value = reader.GetValue(i);
                    sessions.Append(reader.GetName(i)).Append(": ").Append(value is DBNull ? "(null)" : value.ToString());
                }

                sessions.AppendLine();
            }

            return sessions.Length == 0
                ? "  (none found; the blocking session may have finished or disconnected by now)"
                : sessions.ToString().TrimEnd();
        }
        catch (Exception exception)
        {
            return $"  (could not be determined: {exception.Message})";
        }
    }
}
