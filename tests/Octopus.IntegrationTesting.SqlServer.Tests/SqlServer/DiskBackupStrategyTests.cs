using Octopus.IntegrationTesting.SqlServer;
using Octopus.IntegrationTesting.SqlServer.Backups;

namespace Octopus.IntegrationTesting.Tests.SqlServer;

public class DiskBackupStrategyTests
{
    [Fact]
    public void ToBackupDescription_LeavesAnIdentifierWhichFitsAlone()
    {
        var identifier = new string('a', SqlServerDatabaseBackup.MaxDescriptionLength);

        DiskBackupStrategy.ToBackupDescription(identifier).Should().Be(identifier);
    }

    // The schema state identifier is stored as the description of the backup, which SQL Server limits in length
    [Fact]
    public void ToBackupDescription_ShortensAnIdentifierWhichIsTooLong_KeepingItDistinct()
    {
        var sharedStart = new string('a', 1000);

        var first = DiskBackupStrategy.ToBackupDescription(sharedStart + "1");
        var second = DiskBackupStrategy.ToBackupDescription(sharedStart + "2");

        first.Length.Should().Be(SqlServerDatabaseBackup.MaxDescriptionLength);
        second.Length.Should().Be(SqlServerDatabaseBackup.MaxDescriptionLength);
        first.Should().NotBe(second);
        DiskBackupStrategy.ToBackupDescription(sharedStart + "1").Should().Be(first);
    }
}
