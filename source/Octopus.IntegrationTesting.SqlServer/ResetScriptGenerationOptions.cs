namespace Octopus.IntegrationTesting;

/// <summary>
/// Hooks for customising the clean state that each database is returned to between tests.
/// </summary>
/// <remarks>
/// The clean state starts out as whatever the database contained once it was created from scratch. It is captured
/// as a script, which is cached and re-used by later test runs, so anything that must not be frozen into that cache
/// (unique identifiers, dates relative to "now", secrets) needs to be filtered out here, and put back with
/// <see cref="AfterResetAdditionalSql"/> if the application needs it.
/// </remarks>
public class ResetScriptGenerationOptions
{
    /// <summary>
    /// Pass this as the row filters when every row of every included table should be restored.
    /// </summary>
    public static readonly IReadOnlyDictionary<Table, string> NoRowFilters = new Dictionary<Table, string>();

    /// <summary>
    /// Selects the tables that are emptied and restored between tests. Tables that are not included are left
    /// completely alone, so only exclude tables that tests never modify.
    /// </summary>
    public Func<Table, bool> IncludeTable { get; init; } = _ => true;

    /// <summary>
    /// SQL predicates (the body of a WHERE clause), keyed by table, selecting which of the table's rows belong to
    /// the clean state. Rows that don't match are deleted from freshly created databases and are never restored.
    /// </summary>
    public IReadOnlyDictionary<Table, string> RowFilters { get; init; } = NoRowFilters;

    /// <summary>
    /// SQL to run once the clean rows are in place, both on a freshly created database and after every reset.
    /// Use it to insert rows whose values are only decided at the start of each test run. It is never cached.
    /// </summary>
    public string? AfterResetAdditionalSql { get; init; }

    /// <summary>
    /// Allows callers to specify a custom ISqlGenerationHelper.
    /// Example: If the default reset script generator cannot determine the correct Table/Column identifiers itself,
    /// you can use this to control the values, or to customize SQL values generated into the reset script.
    /// </summary>
    public ISqlGenerationHelper? SqlGenerationHelper { get; init; }
}
