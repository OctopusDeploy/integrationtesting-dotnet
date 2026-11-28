// The identifier and literal formats in this file are ported from Entity Framework Core's SQL Server provider
// (https://github.com/dotnet/efcore, release/10.0: SqlServerSqlGenerationHelper, SqlServerTypeMappingSource and the
// SqlServer*TypeMapping classes), so that the generated SQL is identical to what EF Core generates.
//
// Entity Framework Core is licensed to the .NET Foundation under the MIT license:
// Copyright (c) .NET Foundation and Contributors. All rights reserved.
// https://github.com/dotnet/efcore/blob/main/LICENSE.txt

using System.Globalization;
using System.Text;

namespace Octopus.IntegrationTesting.SqlServer.ResetScripts;

/// <summary>
/// Delimits identifiers and formats values as T-SQL literals, producing the same SQL as Entity Framework Core's
/// SQL Server provider, without depending on it.
/// </summary>
/// <remarks>
/// Values are expected in the CLR type that <c>SqlDataReader.GetValue</c> returns for the column's type.
/// This class has no state, so one instance can be shared freely between threads.
/// </remarks>
public sealed class SqlServerSqlGenerationHelper : ISqlGenerationHelper
{
    public static SqlServerSqlGenerationHelper Instance { get; } = new();

    // .NET custom format strings, indexed by the number of fractional second digits (the type's precision)
    static readonly string[] DateTime2Formats = FractionalSecondFormats("yyyy-MM-ddTHH:mm:ss", 'f', "K");
    static readonly string[] DateTimeOffsetFormats = FractionalSecondFormats("yyyy-MM-ddTHH:mm:ss", 'f', "zzz");
    static readonly string[] TimeOnlyFormats = FractionalSecondFormats(@"HH\:mm\:ss", 'F', "");
    static readonly string[] TimeSpanFormats = FractionalSecondFormats(@"hh\:mm\:ss", 'F', "");

    const string DecimalFormat = "0.0###########################";
    const int MaxFractionalSecondDigits = 7;

    // CONCAT accepts at most 254 arguments
    const int MaxConcatArguments = 254;

    static readonly Dictionary<string, SqlTypeKind> SqlTypeKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["bit"] = SqlTypeKind.Bit,

        ["tinyint"] = SqlTypeKind.Integer,
        ["smallint"] = SqlTypeKind.Integer,
        ["int"] = SqlTypeKind.Integer,
        ["bigint"] = SqlTypeKind.Integer,

        ["decimal"] = SqlTypeKind.Decimal,
        ["dec"] = SqlTypeKind.Decimal,
        ["numeric"] = SqlTypeKind.Decimal,
        ["money"] = SqlTypeKind.Decimal,
        ["smallmoney"] = SqlTypeKind.Decimal,

        ["float"] = SqlTypeKind.Float,
        ["double precision"] = SqlTypeKind.Float,
        ["real"] = SqlTypeKind.Real,

        ["nvarchar"] = SqlTypeKind.UnicodeString,
        ["nchar"] = SqlTypeKind.UnicodeString,
        ["ntext"] = SqlTypeKind.UnicodeString,
        ["national char varying"] = SqlTypeKind.UnicodeString,
        ["national character varying"] = SqlTypeKind.UnicodeString,
        ["national character"] = SqlTypeKind.UnicodeString,
        // Not in EF Core's list, but it is what sys.types reports for the nvarchar(128) alias
        ["sysname"] = SqlTypeKind.UnicodeString,

        // xml and json hold Unicode, but SQL Server converts the literal, so EF Core does not give them an N prefix
        ["varchar"] = SqlTypeKind.AnsiString,
        ["char"] = SqlTypeKind.AnsiString,
        ["text"] = SqlTypeKind.AnsiString,
        ["char varying"] = SqlTypeKind.AnsiString,
        ["character varying"] = SqlTypeKind.AnsiString,
        ["character"] = SqlTypeKind.AnsiString,
        ["xml"] = SqlTypeKind.AnsiString,
        ["json"] = SqlTypeKind.AnsiString,

        ["varbinary"] = SqlTypeKind.Binary,
        ["binary"] = SqlTypeKind.Binary,
        ["binary varying"] = SqlTypeKind.Binary,
        ["image"] = SqlTypeKind.Binary,
        ["rowversion"] = SqlTypeKind.Binary,
        ["timestamp"] = SqlTypeKind.Binary,

        ["uniqueidentifier"] = SqlTypeKind.Guid,

        ["date"] = SqlTypeKind.Date,
        ["datetime"] = SqlTypeKind.DateTime,
        ["smalldatetime"] = SqlTypeKind.SmallDateTime,
        ["datetime2"] = SqlTypeKind.DateTime2,
        ["datetimeoffset"] = SqlTypeKind.DateTimeOffset,
        ["time"] = SqlTypeKind.Time,
    };

    enum SqlTypeKind
    {
        Bit,
        Integer,
        Decimal,
        Float,
        Real,
        UnicodeString,
        AnsiString,
        Binary,
        Guid,
        Date,
        DateTime,
        SmallDateTime,
        DateTime2,
        DateTimeOffset,
        Time,
    }

    public string TableIdentifier(Table table) => DelimitIdentifier(table.Name, table.Schema);

    public string ColumnIdentifier(Column column) => DelimitIdentifier(column.Name);

    /// <summary>
    /// Wraps an identifier in square brackets, escaping any closing bracket inside it.
    /// </summary>
    public static string DelimitIdentifier(string identifier) => $"[{identifier.Replace("]", "]]")}]";

    /// <summary>
    /// Delimits a schema-qualified identifier, for example <c>[dbo].[Project]</c>. A null or empty schema is left out.
    /// </summary>
    public static string DelimitIdentifier(string name, string? schema) =>
        string.IsNullOrEmpty(schema)
            ? DelimitIdentifier(name)
            : $"{DelimitIdentifier(schema)}.{DelimitIdentifier(name)}";

    /// <summary>
    /// Formats a value as a T-SQL literal for a column of the given type.
    /// </summary>
    /// <param name="sqlType">
    /// The SQL Server type name, as <c>sys.types</c> reports it (<c>nvarchar</c>, <c>datetime2</c>). A precision or
    /// length in parentheses is allowed (<c>datetime2(3)</c>, <c>nvarchar(max)</c>); only the precision of
    /// <c>datetime2</c>, <c>datetimeoffset</c> and <c>time</c> changes the literal.
    /// </param>
    /// <param name="value">The value to format. Must not be null or <see cref="DBNull"/>.</param>
    /// <exception cref="InvalidOperationException">The SQL type is not supported.</exception>
    public string SqlLiteral(string sqlType, object value)
    {
        var (typeName, precision) = ParseSqlType(sqlType);

        if (!SqlTypeKinds.TryGetValue(typeName, out var kind))
        {
            throw new InvalidOperationException($"No mapping found for SQL type {sqlType}");
        }

        return kind switch
        {
            SqlTypeKind.Bit => value is bool b ? b ? "1" : "0" : InvariantFormat(value),
            SqlTypeKind.Integer => InvariantFormat(value),
            SqlTypeKind.Decimal => Format(DecimalFormat, value),
            SqlTypeKind.Float => FloatLiteral(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
            SqlTypeKind.Real => $"CAST({Convert.ToSingle(value, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture)} AS {typeName})",
            SqlTypeKind.UnicodeString => StringLiteral((string)value, isUnicode: true),
            SqlTypeKind.AnsiString => StringLiteral((string)value, isUnicode: false),
            SqlTypeKind.Binary => BinaryLiteral((byte[])value),
            SqlTypeKind.Guid => $"'{InvariantFormat(value)}'",
            SqlTypeKind.Date => Quoted("yyyy-MM-dd", value),
            SqlTypeKind.DateTime => Quoted("yyyy-MM-ddTHH:mm:ss.fff", value),
            SqlTypeKind.SmallDateTime => Quoted("yyyy-MM-ddTHH:mm:ss", value),
            SqlTypeKind.DateTime2 => Quoted(DateTime2Formats[precision], value),
            SqlTypeKind.DateTimeOffset => Quoted(DateTimeOffsetFormats[precision], value),
            SqlTypeKind.Time => TimeLiteral(value, precision),
            _ => throw new InvalidOperationException($"No mapping found for SQL type {sqlType}"),
        };
    }

    /// <summary>
    /// Splits <c>datetime2(3)</c> into the type name and its precision. The precision is the full 7 digits when it is
    /// missing or out of range.
    /// </summary>
    static (string TypeName, int Precision) ParseSqlType(string sqlType)
    {
        var typeName = sqlType.Trim();
        var precision = MaxFractionalSecondDigits;

        var openParenthesis = typeName.IndexOf('(');
        if (openParenthesis >= 0)
        {
            var closeParenthesis = typeName.IndexOf(')', openParenthesis);
            if (closeParenthesis > openParenthesis
                && int.TryParse(typeName.AsSpan(openParenthesis + 1, closeParenthesis - openParenthesis - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                && parsed is >= 0 and <= MaxFractionalSecondDigits)
            {
                precision = parsed;
            }

            typeName = typeName[..openParenthesis].TrimEnd();
        }

        if (typeName.StartsWith('[') && typeName.EndsWith(']'))
        {
            typeName = typeName[1..^1];
        }

        return (typeName, precision);
    }

    static string[] FractionalSecondFormats(string prefix, char digit, string suffix) =>
        Enumerable.Range(0, MaxFractionalSecondDigits + 1)
            .Select(digits => digits == 0
                ? prefix + suffix
                : prefix + (digit == 'F' ? @"\." : ".") + new string(digit, digits) + suffix)
            .ToArray();

    static string InvariantFormat(object value) => string.Format(CultureInfo.InvariantCulture, "{0}", value);

    static string Format(string format, object value) =>
        string.Format(CultureInfo.InvariantCulture, "{0:" + format + "}", value);

    static string Quoted(string format, object value) => $"'{Format(format, value)}'";

    static string FloatLiteral(double value)
    {
        var literal = value.ToString("G17", CultureInfo.InvariantCulture);
        if (double.IsNaN(value) || double.IsInfinity(value) || literal.Contains('E') || literal.Contains('e'))
        {
            return literal;
        }

        // The exponent makes SQL Server read the literal as a float rather than a decimal
        return literal.Contains('.') ? literal + "E0" : literal + ".0E0";
    }

    static string BinaryLiteral(byte[] value) => "0x" + Convert.ToHexString(value);

    static string TimeLiteral(object value, int precision)
    {
        // A whole number of seconds must not leave a trailing decimal separator behind
        return value switch
        {
            TimeOnly timeOnly => Quoted(timeOnly.Ticks % TimeSpan.TicksPerSecond == 0 ? TimeOnlyFormats[0] : TimeOnlyFormats[precision], timeOnly),
            // SqlDataReader returns time columns as TimeSpan. EF Core only checks the milliseconds here, which leaves
            // the separator behind for values such as 00:00:00.0001; checking the ticks avoids that.
            TimeSpan timeSpan => Quoted(timeSpan.Ticks % TimeSpan.TicksPerSecond == 0 ? TimeSpanFormats[0] : TimeSpanFormats[precision], timeSpan),
            _ => throw new InvalidCastException($"A time value must be a TimeOnly or a TimeSpan, not {value.GetType().Name}"),
        };
    }

    /// <summary>
    /// Formats a string as a literal, escaping apostrophes and writing line breaks as <c>char(13)</c> and
    /// <c>char(10)</c> so the literal never spans lines. A string made of several pieces becomes a <c>CONCAT</c>,
    /// nested where there are more pieces than one <c>CONCAT</c> accepts.
    /// </summary>
    static string StringLiteral(string value, bool isUnicode)
    {
        var builder = new StringBuilder();
        var start = 0;
        int i;
        int length;
        var openApostrophe = false;
        var lastConcatStartPoint = 0;
        var concatCount = 1;
        var concatStartList = new List<int>();
        var insideConcat = false;

        for (i = 0; i < value.Length; i++)
        {
            var lineFeed = value[i] == '\n';
            var carriageReturn = value[i] == '\r';
            var apostrophe = value[i] == '\'';
            if (!lineFeed && !carriageReturn && !apostrophe) continue;

            length = i - start;
            if (length != 0)
            {
                OpenApostropheIfNeeded();
                builder.Append(value.AsSpan(start, length));
            }

            if (apostrophe)
            {
                OpenApostropheIfNeeded();
                builder.Append("''");
            }
            else
            {
                if (openApostrophe)
                {
                    builder.Append('\'');
                    openApostrophe = false;
                }

                AddConcatOperatorIfNeeded();

                if (isUnicode) builder.Append('n');

                builder
                    .Append("char(")
                    .Append(lineFeed ? "10" : "13")
                    .Append(')');
            }

            start = i + 1;
        }

        length = i - start;
        if (length != 0)
        {
            OpenApostropheIfNeeded();
            builder.Append(value.AsSpan(start, length));
        }

        if (openApostrophe)
        {
            builder.Append('\'');
        }

        for (var j = concatStartList.Count - 1; j >= 0; j--)
        {
            builder.Insert(concatStartList[j], "CONCAT(CAST(");
            builder.Append(')');
        }

        if (builder.Length == 0)
        {
            if (isUnicode) builder.Append('N');

            builder.Append("''");
        }

        return builder.ToString();

        void OpenApostropheIfNeeded()
        {
            if (openApostrophe) return;

            AddConcatOperatorIfNeeded();

            if (isUnicode) builder.Append('N');

            builder.Append('\'');
            openApostrophe = true;
        }

        void AddConcatOperatorIfNeeded()
        {
            if (builder.Length == 0) return;

            if (!insideConcat)
            {
                // The cast stops CONCAT truncating the result to the length of its first argument's type
                builder.Append(" AS ");
                if (isUnicode) builder.Append('n');

                builder.Append("varchar(max))");
                insideConcat = true;
            }

            builder.Append(", ");
            concatCount++;

            if (concatCount == 2)
            {
                concatStartList.Add(lastConcatStartPoint);
            }

            if (concatCount == MaxConcatArguments)
            {
                lastConcatStartPoint = builder.Length;
                concatCount = 1;
                insideConcat = false;
            }
        }
    }
}
