namespace Octopus.IntegrationTesting.SqlServer;

/// <summary>
/// Keeps the reset script in a file so that later test runs on the same machine can re-use it. A marker file
/// alongside it records which schema state identifier the script was generated for.
/// </summary>
/// <param name="directory">The directory to keep the files in. It is created if it doesn't exist.</param>
/// <param name="name">Distinguishes this script from those of other pools sharing the same directory.</param>
public sealed class FileResetScriptStore(string directory, string name) : IResetScriptStore
{
    string MarkerFilePath => Path.Combine(directory, $"reset_script_marker-{name}.txt");

    string ResetScriptFilePath => Path.Combine(directory, $"reset_script.sql-{name}.txt");

    public async Task<string?> TryLoad(string schemaStateIdentifier, CancellationToken cancellationToken)
    {
        if (!File.Exists(ResetScriptFilePath) || !File.Exists(MarkerFilePath)) return null;
        if (await File.ReadAllTextAsync(MarkerFilePath, cancellationToken) != schemaStateIdentifier) return null;

        return await File.ReadAllTextAsync(ResetScriptFilePath, cancellationToken);
    }

    public async Task Save(string schemaStateIdentifier, string resetScript, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(ResetScriptFilePath, resetScript, cancellationToken);
        await File.WriteAllTextAsync(MarkerFilePath, schemaStateIdentifier, cancellationToken);
    }

    public void Invalidate() => File.Delete(MarkerFilePath);
}
