namespace Octopus.IntegrationTesting.SqlServer.Backups;

/// <summary>
/// The operating system that a SQL Server instance is running on, which is not necessarily the same as the one
/// running the tests.
/// </summary>
public enum SqlServerHostPlatform
{
    Linux,
    Windows,
}
