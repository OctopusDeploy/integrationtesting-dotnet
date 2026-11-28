namespace Octopus.IntegrationTesting;

/// <summary>
/// Keeps the reset script for the lifetime of the test process only.
/// Appropriate for tests, or where the database isn't large, and it doesn't take long to generate the reset script.
/// For larger databases, FileResetScriptStore persists the reset script across test runs and can meaningfully
/// reduce startup time for local developer workflows
/// </summary>
public sealed class InMemoryResetScriptStore : IResetScriptStore
{
    (string SchemaStateIdentifier, string ResetScript)? stored;

    public Task<string?> TryLoad(string schemaStateIdentifier, CancellationToken cancellationToken) =>
        Task.FromResult(stored is { } s && s.SchemaStateIdentifier == schemaStateIdentifier ? s.ResetScript : null);

    public Task Save(string schemaStateIdentifier, string resetScript, CancellationToken cancellationToken)
    {
        stored = (schemaStateIdentifier, resetScript);
        return Task.CompletedTask;
    }

    public void Invalidate() => stored = null;
}
