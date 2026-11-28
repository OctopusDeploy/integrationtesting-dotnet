using Octopus.IntegrationTesting.SqlServer.Backups;

namespace Octopus.IntegrationTesting.Tests.SqlServer.Backups;

public class SqlServerDatabaseBackupTests
{
    // The SQL Server may be on a different operating system to the tests, so the separator comes from the directory
    [Theory]
    [InlineData(@"C:\Backups", @"C:\Backups\clean.bak")]
    [InlineData(@"C:\Backups\", @"C:\Backups\clean.bak")]
    [InlineData("/var/opt/mssql/backup", "/var/opt/mssql/backup/clean.bak")]
    [InlineData("/var/opt/mssql/backup/", "/var/opt/mssql/backup/clean.bak")]
    public void CombineServerPath_UsesTheSeparatorOfTheDirectory(string directory, string expected)
    {
        SqlServerDatabaseBackup.CombineServerPath(directory, "clean.bak").Should().Be(expected);
    }
}
