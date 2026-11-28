using System.Collections.Generic;
using FluentAssertions.Execution;
using Octopus.IntegrationTesting.SqlServer.ResetScripts;

namespace Octopus.IntegrationTesting.Tests.SqlServer.ResetScripts;

public class SqlServerSqlGenerationHelperTests
{
    static readonly DateTime SomeDateTime = new DateTime(2021, 2, 3, 4, 5, 6).AddTicks(1234567);

    readonly SqlServerSqlGenerationHelper serverSqlGenerationHelper = new();

    [Fact]
    public void Identifiers_AreDelimitedAndEscaped()
    {
        serverSqlGenerationHelper.TableIdentifier(new("dbo", "Project")).Should().Be("[dbo].[Project]");
        serverSqlGenerationHelper.TableIdentifier(new("my]schema", "my]]table")).Should().Be("[my]]schema].[my]]]]table]");
        serverSqlGenerationHelper.TableIdentifier(new("", "Project")).Should().Be("[Project]");
        serverSqlGenerationHelper.ColumnIdentifier(new("Some [odd] \"name\"", "int", false)).Should().Be("[Some [odd]] \"name\"]");
    }

    // The expected literals are what Entity Framework Core's SQL Server provider generates for the same input
    [Fact]
    public void SqlLiteral_FormatsEachSqlType()
    {
        List<(string SqlType, object Value, string Expected)> cases =
        [
            ("bit", true, "1"),
            ("bit", false, "0"),
            ("tinyint", (byte)255, "255"),
            ("smallint", (short)-5, "-5"),
            ("int", -5, "-5"),
            ("bigint", long.MaxValue, "9223372036854775807"),

            ("decimal", 1m, "1.0"),
            ("decimal", 1.50m, "1.5"),
            ("numeric", -0.001m, "-0.001"),
            ("money", 1234567.89m, "1234567.89"),
            ("float", 1d, "1.0E0"),
            ("float", 1.5d, "1.5E0"),
            ("float", 1e20d, "1E+20"),
            ("real", 1.5f, "CAST(1.5 AS real)"),

            ("nvarchar", "", "N''"),
            ("nvarchar", "plain", "N'plain'"),
            ("nvarchar", "it's 'quoted'", "N'it''s ''quoted'''"),
            ("nvarchar", "'", "N''''"),
            ("nvarchar", "no -- comment; DROP TABLE [x]", "N'no -- comment; DROP TABLE [x]'"),
            ("nvarchar(max)", "plain", "N'plain'"),
            ("nchar", "ab", "N'ab'"),
            ("sysname", "dbo", "N'dbo'"),
            ("varchar", "", "''"),
            ("varchar", "it's", "'it''s'"),
            ("char", "ab", "'ab'"),
            ("xml", "<a b='c'/>", "'<a b=''c''/>'"),

            // Line breaks are written as char(13) and char(10), so a literal never spans lines
            ("nvarchar", "\n", "nchar(10)"),
            ("nvarchar", "a\r\nb", "CONCAT(CAST(N'a' AS nvarchar(max)), nchar(13), nchar(10), N'b')"),
            ("nvarchar", "\na'\n", "CONCAT(CAST(nchar(10) AS nvarchar(max)), N'a''', nchar(10))"),
            ("varchar", "a\nb", "CONCAT(CAST('a' AS varchar(max)), char(10), 'b')"),

            ("varbinary", new byte[] { 0x01, 0xAB, 0xFF }, "0x01ABFF"),
            ("binary", Array.Empty<byte>(), "0x"),
            ("uniqueidentifier", Guid.Parse("0A1B2C3D-4E5F-6071-8293-A4B5C6D7E8F9"), "'0a1b2c3d-4e5f-6071-8293-a4b5c6d7e8f9'"),

            ("date", SomeDateTime, "'2021-02-03'"),
            ("datetime", SomeDateTime, "'2021-02-03T04:05:06.123'"),
            ("smalldatetime", SomeDateTime, "'2021-02-03T04:05:06'"),
            ("datetime2", SomeDateTime, "'2021-02-03T04:05:06.1234567'"),
            ("datetime2", new DateTime(2021, 2, 3, 4, 5, 6), "'2021-02-03T04:05:06.0000000'"),
            ("datetime2", DateTime.SpecifyKind(SomeDateTime, DateTimeKind.Utc), "'2021-02-03T04:05:06.1234567Z'"),
            ("datetime2(3)", SomeDateTime, "'2021-02-03T04:05:06.123'"),
            ("datetime2(0)", SomeDateTime, "'2021-02-03T04:05:06'"),
            ("datetimeoffset", new DateTimeOffset(SomeDateTime, TimeSpan.FromHours(13)), "'2021-02-03T04:05:06.1234567+13:00'"),
            ("datetimeoffset", new DateTimeOffset(SomeDateTime, TimeSpan.FromHours(-9.5)), "'2021-02-03T04:05:06.1234567-09:30'"),
            ("datetimeoffset(2)", new DateTimeOffset(SomeDateTime, TimeSpan.Zero), "'2021-02-03T04:05:06.12+00:00'"),
            ("time", new TimeSpan(4, 5, 6), "'04:05:06'"),
            ("time", new TimeSpan(4, 5, 6).Add(TimeSpan.FromTicks(1230000)), "'04:05:06.123'"),
            ("time", new TimeOnly(4, 5, 6), "'04:05:06'"),
            ("time", new TimeOnly(4, 5, 6, 120), "'04:05:06.12'"),
            // EF Core only checks the milliseconds, and would write '04:05:06.' with a trailing separator here
            ("time", new TimeSpan(4, 5, 6).Add(TimeSpan.FromTicks(1)), "'04:05:06.0000001'"),
        ];

        using var scope = new AssertionScope();
        foreach (var (sqlType, value, expected) in cases)
        {
            serverSqlGenerationHelper.SqlLiteral(sqlType, value).Should().Be(expected, "that is the literal for the {0} value {1}", sqlType, value);
        }
    }

    [Fact]
    public void SqlLiteral_WhenStringHasMorePiecesThanConcatAccepts_NestsConcats()
    {
        // 300 lines make 599 pieces, and CONCAT accepts at most 254 arguments
        var value = string.Join("\n", Enumerable.Repeat("x", 300));

        var literal = serverSqlGenerationHelper.SqlLiteral("nvarchar", value);

        var concats = literal.Split("CONCAT(CAST(");
        concats.Should().HaveCount(4, "599 pieces need three CONCATs");
        concats.Skip(1).Should().AllSatisfy(concat => concat.Split(", ").Length.Should().BeLessThanOrEqualTo(254));
        literal.Should().EndWith(")))");
    }

    [Fact]
    public void SqlLiteral_WhenSqlTypeIsNotSupported_Throws()
    {
        var act = () => serverSqlGenerationHelper.SqlLiteral("geography", "POINT(1 1)");

        act.Should().Throw<InvalidOperationException>().WithMessage("No mapping found for SQL type geography");
    }
}
