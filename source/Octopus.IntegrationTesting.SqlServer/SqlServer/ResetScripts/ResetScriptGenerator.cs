using Microsoft.Data.SqlClient;

namespace Octopus.IntegrationTesting.SqlServer.ResetScripts;

/// <summary>
/// Generates a script that can be used to reset the contents of a SQL Server database back to how they were when the
/// script was generated, assuming that the only changes are added/modified/deleted rows i.e. the schema has not been
/// modified.
/// </summary>
/// <remarks>
/// This doesn't reset the state of counters like auto-incrementing integer primary keys.
/// </remarks>
public sealed class ResetScriptGenerator(SqlConnection sqlConnection, SqlTransaction sqlTransaction, ISqlGenerationHelper utils)
{
    readonly SqlConnection sqlConnection = sqlConnection;
    readonly SqlTransaction sqlTransaction = sqlTransaction;
    readonly ISqlGenerationHelper utils = utils;
    readonly InsertScriptGenerator insertScriptGenerator = new(sqlConnection, sqlTransaction, utils);

    /// <param name="excludedTables">Tables which are neither emptied nor restored by the script.</param>
    /// <param name="rowFilters">
    /// Optional SQL predicates (the body of a WHERE clause), keyed by table, selecting which of the table's
    /// existing rows the script should restore. Tables without a filter have all their rows restored.
    /// </param>
    /// <param name="cancellationToken"></param>
    /// <param name="truncateWherePossible">Use TRUNCATE rather than DELETE for tables nothing else refers to.</param>
    public async Task<(string DeleteScript, string InsertScript)> GenerateResetScript(
        IReadOnlySet<Table> excludedTables,
        IReadOnlyDictionary<Table, string> rowFilters,
        CancellationToken cancellationToken,
        bool truncateWherePossible = false)
    {
        return await GenerateResetScript(
            table => !excludedTables.Contains(table),
            rowFilters,
            cancellationToken,
            truncateWherePossible);
    }

    public async Task<(string DeleteScript, string InsertScript)> GenerateResetScript(
        Func<Table, bool> tablesToIncludePredicate,
        IReadOnlyDictionary<Table, string> rowFilters,
        CancellationToken cancellationToken,
        bool truncateWherePossible = false)
    {
        var (safeDeleteOrder, deleteScript) = await GenerateDeleteScript(
            tablesToIncludePredicate,
            cancellationToken,
            truncateWherePossible);

        var safeInsertOrder = Enumerable.Reverse(safeDeleteOrder);
        var insertScripts = await insertScriptGenerator.GenerateInserts(
            tablesToIncludePredicate,
            rowFilters,
            cancellationToken);

        var insertScript = string.Join("\n",
            safeInsertOrder
                .Select(table => insertScripts.GetValueOrDefault(table))
                .Where(script => script is not null)); // Tables without any rows have no need for an insert script

        return (deleteScript, insertScript);
    }

    public async Task<(List<Table> SafeDeleteOrder, string DeleteScript)> GenerateDeleteScript(
        Func<Table, bool> tablesToIncludePredicate,
        CancellationToken cancellationToken,
        bool truncateWherePossible = false)
    {
        var tablesWithDependencies = await GetTablesAndTheirDependencies(cancellationToken);
        var safeDeleteOrder = CalculateSafeDeleteOrderForTablesWithDependencies(tablesWithDependencies);

        var deleteScript = string.Join("\n", safeDeleteOrder
            .Where(tablesToIncludePredicate)
            .Select(table =>
            {
                if (truncateWherePossible && !tablesWithDependencies[table].Any())
                {
                    return $"TRUNCATE TABLE {utils.TableIdentifier(table)}";
                }

                return $"DELETE FROM {utils.TableIdentifier(table)}";
            }));

        return (safeDeleteOrder, deleteScript);
    }

    async Task<IReadOnlyDictionary<Table, IReadOnlySet<Table>>> GetTablesAndTheirDependencies(CancellationToken cancellationToken)
    {
        await using var getTableDependenciesCommand = new SqlCommand(
            """
            SELECT
              [Schema].[name] AS [SchemaName],
              [Table].[name] AS [TableName],
              [ParentSchema].[name] AS [DependencySchemaName],
              [ParentTable].[name] AS [DependencyTableName]
            FROM sys.tables AS [Table]
            INNER JOIN sys.schemas [Schema] ON [Table].[schema_id] = [Schema].[schema_id]
            LEFT OUTER JOIN sys.foreign_keys [FK] ON [Table].[object_id] = [FK].[referenced_object_id]
            LEFT OUTER JOIN sys.tables [ParentTable] ON [FK].[parent_object_id] = [ParentTable].[object_id]
            LEFT OUTER JOIN sys.schemas [ParentSchema] ON [ParentTable].[schema_id] = [ParentSchema].[schema_id]
            """,
            sqlConnection,
            sqlTransaction);

        var rows = new List<(Table Table, Table? Dependency)>();

        await using var reader = await getTableDependenciesCommand.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var table = new Table(reader.GetString(0), reader.GetString(1));
            var dependency = await reader.IsDBNullAsync(2, cancellationToken)
                ? (Table?)null
                : new Table(reader.GetString(2), reader.GetString(3));

            rows.Add((table, dependency));
        }

        return BuildDependencyGraph(rows);
    }

    /// <summary>
    /// Builds the dependency graph from one row per foreign key referencing each table, or a single row with no
    /// dependency for a table that nothing references.
    /// </summary>
    internal static IReadOnlyDictionary<Table, IReadOnlySet<Table>> BuildDependencyGraph(IEnumerable<(Table Table, Table? Dependency)> rows)
    {
        var tablesWithDependencies = new Dictionary<Table, HashSet<Table>>();

        foreach (var (table, dependency) in rows)
        {
            if (!tablesWithDependencies.TryGetValue(table, out var dependencies))
            {
                dependencies = [];
                tablesWithDependencies.Add(table, dependencies);
            }

            // A reference from a table to itself is kept, as the delete order allows for it. It also means the
            // table is always cleared with DELETE, which is safe whatever the foreign keys, rather than TRUNCATE.
            if (dependency is { } d) dependencies.Add(d);
        }

        return tablesWithDependencies.ToDictionary(kv => kv.Key, kv => (IReadOnlySet<Table>)kv.Value);
    }

    internal static List<Table> CalculateSafeDeleteOrderForTablesWithDependencies(IReadOnlyDictionary<Table, IReadOnlySet<Table>> tablesWithDependencies)
    {
        // Super naive and inefficient way to get a reliable deletion order respecting foreign key
        // relationships, definitely possible to do something better although probably not important as the
        // number of tables isn't huge
        var safeDeleteOrder = new List<Table>();
        var remainingTables = tablesWithDependencies.ToDictionary(t => t.Key, t => t.Value.ToHashSet());

        while (remainingTables.Count is not 0)
        {
            // If a table has no dependencies remaining or a dependency on only itself, it's now safe to delete
            var noDependencies = remainingTables
                .Where(kv => kv.Value.Count is 0 || (kv.Value.Count is 1 && kv.Value.Single() == kv.Key))
                .Select(kv => kv.Key)
                // Produce an output with a consistent order, descending to allow the inserts to be A-Z
                .OrderByDescending(table => table.Schema)
                .ThenByDescending(table => table.Name)
                .ToArray();

            if (noDependencies.Length is 0)
            {
                // If we reach this point, it means there are circular dependencies or some other issue.
                // If we are deliberately introducing circular dependencies, we need to update the deletion logic to
                // account for that.
                throw new InvalidOperationException(
                    "Unable to determine a safe delete order for database tables with dependencies.");
            }

            foreach (var dependencies in remainingTables.Values)
            {
                foreach (var dependency in noDependencies)
                {
                    dependencies.Remove(dependency);
                }
            }

            safeDeleteOrder.AddRange(noDependencies);

            foreach (var table in noDependencies)
            {
                remainingTables.Remove(table);
            }
        }

        return safeDeleteOrder;
    }
}
