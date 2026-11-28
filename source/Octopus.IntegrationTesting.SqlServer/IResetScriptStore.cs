namespace Octopus.IntegrationTesting;

/// <summary>
/// Stores the script which returns a database to its clean state. Generating that script takes a while, so
/// keeping it somewhere which outlives the test process speeds up later test runs.
/// </summary>
public interface IResetScriptStore
{
    /// <summary>
    /// Returns the stored script, or null if there isn't one for <paramref name="schemaStateIdentifier"/>.
    /// </summary>
    Task<string?> TryLoad(string schemaStateIdentifier, CancellationToken cancellationToken);

    Task Save(string schemaStateIdentifier, string resetScript, CancellationToken cancellationToken);

    /// <summary>
    /// Called when the stored script failed to run, so that the next test run generates a new one.
    /// </summary>
    void Invalidate();
}
