using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Data.SqlClient;

namespace Octopus.IntegrationTesting.SqlServer.ResetScripts;

/// <summary>
/// Generates scripts to INSERT near-identical copies of the existing rows in database tables.
/// </summary>
sealed class InsertScriptGenerator
{
    // SQL Server accepts at most this many rows in one VALUES clause
    const int MaxRowsPerInsert = 1000;

    readonly SqlConnection sqlConnection;
    readonly SqlTransaction sqlTransaction;
    readonly ISqlGenerationHelper utils;
    readonly IGetRowValues getRowValues;

    public InsertScriptGenerator(
        SqlConnection sqlConnection,
        SqlTransaction sqlTransaction,
        ISqlGenerationHelper utils)
    {
        this.sqlConnection = sqlConnection;
        this.sqlTransaction = sqlTransaction;
        this.utils = utils;

        getRowValues = new GetRowValues(sqlConnection, sqlTransaction, utils);
    }

    // Internal constructor to facilitate testing
    internal InsertScriptGenerator(
        SqlConnection sqlConnection,
        SqlTransaction sqlTransaction,
        ISqlGenerationHelper utils,
        IGetRowValues getRowValues)
    {
        this.sqlConnection = sqlConnection;
        this.sqlTransaction = sqlTransaction;
        this.utils = utils;
        this.getRowValues = getRowValues;
    }

    public async Task<Dictionary<Table, string>> GenerateInserts(
        Func<Table, bool> predicate,
        IReadOnlyDictionary<Table, string> rowFilters,
        CancellationToken cancellationToken)
    {
        // Get the shape of the schema: tables, columns, column types, and whether it's an identity column
        var tables = await LoadSchema(cancellationToken);

        // Figure out which tables actually have data
        var tablesWithRows = new List<Table>();
        {
            var tablesToInclude = tables.Keys.Where(predicate);

            await using var command = new SqlCommand(HasRowsQuery(tablesToInclude), sqlConnection, sqlTransaction);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                tablesWithRows.Add(new(reader.GetString(0), reader.GetString(1)));
            }
        }

        // For each table with rows, generate an insert script
        var insertScripts = new Dictionary<Table, string>();
        foreach (var table in tablesWithRows)
        {
            var columns = tables[table];
            var insertScript = await GenerateInsertScript(table, columns, rowFilters.GetValueOrDefault(table), cancellationToken);
            if (insertScript is not null) insertScripts.Add(table, insertScript);
        }

        return insertScripts;
    }

    async Task<Dictionary<Table, List<Column>>> LoadSchema(CancellationToken cancellationToken)
    {
        var tables = new Dictionary<Table, List<Column>>();

        await using var command = new SqlCommand(
            """
            SELECT
              [Schema].[name] AS [SchemaName],
              [Table].[name] AS [TableName],
              [Column].[name] AS [ColumnName],
              [Type].[name] AS [Type],
              [Column].[is_identity] AS [IsIdentity]
            FROM sys.tables [Table]
            INNER JOIN sys.schemas [Schema] ON [Schema].[schema_id] = [Table].[schema_id]
            INNER JOIN sys.columns [Column] ON [Column].[object_id] = [Table].[object_id]
            INNER JOIN sys.types [Type] ON [Type].[user_type_id] = [Column].[user_type_id]
            WHERE [Type].[name] != 'timestamp'
            """,
            sqlConnection,
            sqlTransaction);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var table = new Table(reader.GetString(0), reader.GetString(1));
            var column = new Column(reader.GetString(2), reader.GetString(3), reader.GetBoolean(4));

            if (tables.TryGetValue(table, out var columns))
            {
                columns.Add(column);
            }
            else
            {
                tables.Add(table, [column]);
            }
        }

        return tables;
    }

    internal string HasRowsQuery(IEnumerable<Table> tablesToInclude)
    {
        var hasRowsQueries = tablesToInclude
            .Select(table =>
                $"""
                   SELECT {utils.SqlLiteral("nvarchar", table.Schema)} AS [Schema], {utils.SqlLiteral("nvarchar", table.Name)} AS [Table],
                     IIF(EXISTS(SELECT * FROM {utils.TableIdentifier(table)}), 1, 0) AS [HasRows]
                 """);

        return $"""
                SELECT [Schema], [Table] FROM (
                {string.Join("\nUNION ALL\n", hasRowsQueries)}
                ) AS [Tables]
                WHERE [HasRows] = 1
                """;
    }

    /// <summary>
    /// Returns null if there are no rows to insert, which happens when a row filter excludes all of them.
    /// </summary>
    internal async Task<string?> GenerateInsertScript(
        Table table,
        List<Column> columns,
        string? optionalWhereClause,
        CancellationToken cancellationToken)
    {
        var rowValueLiterals = new List<string>();
        await foreach (var values in
                       getRowValues.Get(table, columns, optionalWhereClause, cancellationToken))
        {
            var valueLiterals = values.Select((value, index) =>
                value is DBNull ? "NULL" : utils.SqlLiteral(columns[index].Type, value));

            rowValueLiterals.Add(string.Join(", ", valueLiterals));
        }

        if (rowValueLiterals.Count == 0) return null;

        var hasIdentityColumn = columns.Any(c => c.IsIdentity);
        var insertScript = new StringBuilder();

        if (hasIdentityColumn) insertScript.AppendLine($"SET IDENTITY_INSERT {utils.TableIdentifier(table)} ON");

        foreach (var batch in rowValueLiterals.Chunk(MaxRowsPerInsert))
        {
            insertScript
                .Append($"INSERT {utils.TableIdentifier(table)} (")
                .AppendJoin(", ", columns.Select(utils.ColumnIdentifier))
                .Append(") VALUES\n  (")
                .AppendJoin("),\n  (", batch)
                .AppendLine(")");
        }

        if (hasIdentityColumn) insertScript.AppendLine($"SET IDENTITY_INSERT {utils.TableIdentifier(table)} OFF");

        return insertScript.ToString();
    }

    internal interface IGetRowValues
    {
        IAsyncEnumerable<IReadOnlyCollection<object>> Get(
            Table table,
            IReadOnlyCollection<Column> columns,
            string? optionalWhereClause,
            CancellationToken cancellationToken);
    }

    sealed class GetRowValues(SqlConnection sqlConnection, SqlTransaction sqlTransaction, ISqlGenerationHelper utils) : IGetRowValues
    {
        public async IAsyncEnumerable<IReadOnlyCollection<object>> Get(
            Table table,
            IReadOnlyCollection<Column> columns,
            string? optionalWhereClause,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var columnIdentifiers = string.Join(", ", columns.Select(utils.ColumnIdentifier));

            var sql = optionalWhereClause is not null
                ? $"""
                   SELECT {columnIdentifiers}
                   FROM {utils.TableIdentifier(table)}
                   WHERE {optionalWhereClause}
                   ORDER BY {columnIdentifiers}
                   """
                : $"SELECT {columnIdentifiers} FROM {utils.TableIdentifier(table)} ORDER BY {columnIdentifiers}";

            await using var command = new SqlCommand(sql, sqlConnection, sqlTransaction);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var values = new object[columns.Count];
                reader.GetValues(values);

                yield return values;
            }
        }
    }
}
