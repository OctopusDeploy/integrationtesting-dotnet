namespace Octopus.IntegrationTesting;

/// <summary>
/// Creates the instance of the application under test that each test runs against.
/// </summary>
/// <remarks>
/// An "application" is whatever holds all the in-memory state of the system under test: typically a fresh root scope
/// from an IoC container, or a service provider. The pool creates a new one for every test and disposes the old
/// one, so that no singleton or cached state can leak from one test into the next.
/// </remarks>
/// <typeparam name="TApplication">The type which represents a running instance of the application.</typeparam>
public interface IApplicationFactory<TApplication> where TApplication : IAsyncDisposable
{
    /// <summary>
    /// Creates a new instance of the application, configured to use <paramref name="database"/>.
    /// </summary>
    ValueTask<TApplication> CreateApplication(ITestDatabase database, CancellationToken cancellationToken);
}
