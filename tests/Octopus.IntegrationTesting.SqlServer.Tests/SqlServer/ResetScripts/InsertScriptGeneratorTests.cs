using System.Collections.Generic;
using System.Threading;
using Octopus.IntegrationTesting.SqlServer.ResetScripts;

namespace Octopus.IntegrationTesting.Tests.SqlServer.ResetScripts;

public class InsertScriptGeneratorTests
{
    [Fact]
    public void HasRowsQuery_GeneratesExpectedSql()
    {
        var generator = new InsertScriptGenerator(null!, null!, new SqlServerSqlGenerationHelper(), new FakeGetRowValues([]));

        generator.HasRowsQuery([new("dbo", "Team"), new("Other", "Something"), new("dbo", "User")])
            .Should()
            .Be("""
                SELECT [Schema], [Table] FROM (
                  SELECT N'dbo' AS [Schema], N'Team' AS [Table],
                    IIF(EXISTS(SELECT * FROM [dbo].[Team]), 1, 0) AS [HasRows]
                UNION ALL
                  SELECT N'Other' AS [Schema], N'Something' AS [Table],
                    IIF(EXISTS(SELECT * FROM [Other].[Something]), 1, 0) AS [HasRows]
                UNION ALL
                  SELECT N'dbo' AS [Schema], N'User' AS [Table],
                    IIF(EXISTS(SELECT * FROM [dbo].[User]), 1, 0) AS [HasRows]
                ) AS [Tables]
                WHERE [HasRows] = 1
                """);
    }

    [Fact]
    public async Task GenerateInsertScript_GeneratesExpectedSql()
    {
        List<List<object>> fakeRows =
        [
            [1, 2, 3, true, "test", new DateTime(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc)],
            [4, 5, 6, false, "test2", new DateTime(2022, 3, 4, 5, 6, 7, DateTimeKind.Utc)],
        ];

        var generator = new InsertScriptGenerator(null!, null!, new SqlServerSqlGenerationHelper(), new FakeGetRowValues(fakeRows));

        var sql = await generator.GenerateInsertScript(
            new("MySchema", "Something"),
            [
                new("SomeInteger", "int", false),
                new("SomeTinyint", "tinyint", false),
                new("SomeBigint", "bigint", false),
                new("SomeBool", "bit", false),
                new("SomeString", "nvarchar", false),
                new("SomeDateTimeOffset", "datetimeoffset", false),
            ],
            optionalWhereClause: null,
            TestContext.Current.CancellationToken);

        sql.Should()
            .Be( // Lang=TSQL
                """
                INSERT [MySchema].[Something] ([SomeInteger], [SomeTinyint], [SomeBigint], [SomeBool], [SomeString], [SomeDateTimeOffset]) VALUES
                  (1, 2, 3, 1, N'test', '2021-02-03T04:05:06.0000000+00:00'),
                  (4, 5, 6, 0, N'test2', '2022-03-04T05:06:07.0000000+00:00')

                """);
    }

    [Fact]
    public async Task GenerateInsertScript_WhenIdentityColumnIsPresent_TogglesIdentityInsert()
    {
        List<List<object>> fakeRows =
        [
            [1, 2],
        ];

        var generator = new InsertScriptGenerator(null!, null!, new SqlServerSqlGenerationHelper(), new FakeGetRowValues(fakeRows));

        var sql = await generator.GenerateInsertScript(
            new("Other", "Something"),
            [
                new("SomeInteger", "int", false),
                new("SomeTinyint", "tinyint", true),
            ],
            optionalWhereClause: null,
            TestContext.Current.CancellationToken);

        sql.Should()
            .Be( // Lang=TSQL
                """
                SET IDENTITY_INSERT [Other].[Something] ON
                INSERT [Other].[Something] ([SomeInteger], [SomeTinyint]) VALUES
                  (1, 2)
                SET IDENTITY_INSERT [Other].[Something] OFF

                """);
    }

    [Fact]
    public async Task GenerateInsertScript_WhenTheRowFilterExcludesEveryRow_ReturnsNull()
    {
        var generator = new InsertScriptGenerator(null!, null!, new SqlServerSqlGenerationHelper(), new FakeGetRowValues([]));

        var sql = await generator.GenerateInsertScript(new("dbo", "Something"), [new("Id", "int", false)], "1 = 0", TestContext.Current.CancellationToken);

        sql.Should().BeNull("an INSERT with no rows is not valid SQL");
    }

    [Fact]
    public async Task GenerateInsertScript_WhenThereAreMoreRowsThanOneInsertAccepts_SplitsThemAcrossInserts()
    {
        var fakeRows = Enumerable.Range(1, 1001).Select(i => new List<object> { i }).ToList();
        var generator = new InsertScriptGenerator(null!, null!, new SqlServerSqlGenerationHelper(), new FakeGetRowValues(fakeRows));

        var sql = await generator.GenerateInsertScript(new("dbo", "Something"), [new("Id", "int", true)], optionalWhereClause: null, TestContext.Current.CancellationToken);

        // SQL Server accepts at most 1000 rows in one VALUES clause
        sql!.ReplaceLineEndings("\n").Should().StartWith("SET IDENTITY_INSERT [dbo].[Something] ON\nINSERT [dbo].[Something] ([Id]) VALUES\n  (1),")
            .And.Contain("  (1000)\nINSERT [dbo].[Something] ([Id]) VALUES\n  (1001)\n")
            .And.EndWith("SET IDENTITY_INSERT [dbo].[Something] OFF\n");
    }

    sealed class FakeGetRowValues(IEnumerable<IReadOnlyCollection<object>> fakeRowValues) : InsertScriptGenerator.IGetRowValues
    {
        public IAsyncEnumerable<IReadOnlyCollection<object>> Get(
            Table table,
            IReadOnlyCollection<Column> columns,
            string? optionalWhereClause,
            CancellationToken cancellationToken)
        {
            return fakeRowValues.ToAsyncEnumerable();
        }
    }
}
