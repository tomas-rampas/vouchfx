// The value matrix of the db-assert.sqlserver rendering pins.
//
// Every row is one query, the CLR value Microsoft.Data.SqlClient hands back for it through the
// non-generic read the emitted helper uses (reader.GetValue), the driver's own name for the column's
// type (reader.GetDataTypeName), and the exact text the helper compares. The value and the type name
// were measured against a real SQL Server 2022 container; DbAssertSqlServerDockerTests runs the same
// queries and asserts the CLR type and type name again, so a driver that changes either shows there.
using System.Globalization;

namespace Vouchfx.Steps.DbAssert.SqlServer.Tests;

internal sealed record SqlServerRenderCase(string Query, object Value, string TypeName, string Text)
{
    public override string ToString() => Query;
}

internal static class SqlServerRenderCases
{
    private static readonly DateTime s_clock = new(2024, 1, 5, 13, 45, 30, DateTimeKind.Unspecified);

    private static readonly TimeSpan s_timeOfDay = new(13, 45, 30);

    /// <summary>Every row of the canonical-text table and the two datetime rows of the precision edge case.</summary>
    public static readonly IReadOnlyList<SqlServerRenderCase> IsoTable = new SqlServerRenderCase[]
    {
        new("CAST('2024-01-05' AS date)", new DateTime(2024, 1, 5), "date", "2024-01-05"),
        new("CAST('13:45:30' AS time(7))", s_timeOfDay, "time", "13:45:30"),
        new("CAST('13:45:30.5' AS time(7))", s_timeOfDay + TimeSpan.FromTicks(5000000), "time", "13:45:30.5"),
        new("CAST('13:45:30.1234567' AS time(7))", s_timeOfDay + TimeSpan.FromTicks(1234567), "time", "13:45:30.1234567"),
        new("CAST('2024-01-05 00:00:00' AS datetime)", new DateTime(2024, 1, 5), "datetime", "2024-01-05 00:00:00"),
        new("CAST('2024-01-05 13:45:30.123' AS datetime)", s_clock.AddTicks(1230000), "datetime", "2024-01-05 13:45:30.123"),
        new("CAST('2024-01-05 13:45:30.127' AS datetime)", s_clock.AddTicks(1270000), "datetime", "2024-01-05 13:45:30.127"),
        new("CAST('2024-01-05 13:45:30.120' AS datetime)", s_clock.AddTicks(1200000), "datetime", "2024-01-05 13:45:30.12"),
        new("CAST('2024-01-05 13:45:00' AS smalldatetime)", new DateTime(2024, 1, 5, 13, 45, 0), "smalldatetime", "2024-01-05 13:45:00"),
        new("CAST('2024-01-05 13:45:30.5' AS datetime2(7))", s_clock.AddTicks(5000000), "datetime2", "2024-01-05 13:45:30.5"),
        new("CAST('2024-01-05 13:45:30.1234567' AS datetime2(7))", s_clock.AddTicks(1234567), "datetime2", "2024-01-05 13:45:30.1234567"),
        new(
            "CAST('2024-01-05 13:45:30.1234567 +02:00' AS datetimeoffset(7))",
            new DateTimeOffset(s_clock.AddTicks(1234567), TimeSpan.FromHours(2)),
            "datetimeoffset",
            "2024-01-05 13:45:30.1234567 +02:00"),
        new(
            "CAST('2024-01-05 13:45:30 -05:30' AS datetimeoffset(7))",
            new DateTimeOffset(s_clock, new TimeSpan(-5, -30, 0)),
            "datetimeoffset",
            "2024-01-05 13:45:30 -05:30"),
        new(
            "CAST('2024-01-05 13:45:30 +00:00' AS datetimeoffset(7))",
            new DateTimeOffset(s_clock, TimeSpan.Zero),
            "datetimeoffset",
            "2024-01-05 13:45:30 +00:00"),
        new("CAST(12.34 AS decimal(10,4))", 12.3400m, "decimal", "12.3400"),
        new("CAST(-0.5 AS numeric(10,4))", -0.5000m, "decimal", "-0.5000"),
        new("CAST(12.34 AS money)", 12.3400m, "money", "12.3400"),
        new("CAST(12.34 AS smallmoney)", 12.3400m, "smallmoney", "12.3400"),
    };

    /// <summary>The cases beyond the table that the culture-independence test adds.</summary>
    public static readonly IReadOnlyList<SqlServerRenderCase> Extras = new SqlServerRenderCase[]
    {
        new("CAST(1234567.891 AS float)", 1234567.891d, "float", "1234567.891"),
        new("CAST(1234.5 AS real)", 1234.5f, "real", "1234.5"),
        new("CAST(-1.5 AS float)", -1.5d, "float", "-1.5"),
        new("CAST(-5 AS int)", -5, "int", "-5"),
        new("CAST(CAST('2024-01-05' AS date) AS sql_variant)", new DateTime(2024, 1, 5), "sql_variant", "2024-01-05 00:00:00"),
        new(
            "CAST(CAST('2024-01-05 13:45:30.5 +02:00' AS datetimeoffset(7)) AS sql_variant)",
            new DateTimeOffset(s_clock.AddTicks(5000000), TimeSpan.FromHours(2)),
            "sql_variant",
            "2024-01-05 13:45:30.5 +02:00"),
        new(
            "CAST(CAST('13:45:30.5' AS time(7)) AS sql_variant)",
            s_timeOfDay + TimeSpan.FromTicks(5000000),
            "sql_variant",
            "13:45:30.5"),
    };

    /// <summary>The types whose text is not rewritten: the text each compares today, measured on the unmodified provider under the invariant culture.</summary>
    public static readonly IReadOnlyList<SqlServerRenderCase> Unchanged = new SqlServerRenderCase[]
    {
        new("CAST(1 AS bit)", true, "bit", "True"),
        new(
            "CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier)",
            new Guid("6f9619ff-8b86-d011-b42d-00c04fc964ff"),
            "uniqueidentifier",
            "6f9619ff-8b86-d011-b42d-00c04fc964ff"),
        new("CAST('<a x=\"1\">t</a>' AS xml)", "<a x=\"1\">t</a>", "xml", "<a x=\"1\">t</a>"),
        new("CAST(42 AS int)", 42, "int", "42"),
        new("CAST(42 AS bigint)", 42L, "bigint", "42"),
        new("CAST(7 AS smallint)", (short)7, "smallint", "7"),
        new("CAST(7 AS tinyint)", (byte)7, "tinyint", "7"),
        new("CAST('abc' AS varchar(10))", "abc", "varchar", "abc"),
        new("CAST(N'abc' AS nvarchar(10))", "abc", "nvarchar", "abc"),
        new("CAST('abc' AS char(5))", "abc  ", "char", "abc  "),
    };

    /// <summary>The cultures of the canonical-text acceptance: en-US, en-GB, cs-CZ and the invariant culture.</summary>
    public static readonly string[] Cultures = { "en-US", "en-GB", "cs-CZ", string.Empty };

    public static CultureInfo Culture(string name) => CultureInfo.GetCultureInfo(name);
}
