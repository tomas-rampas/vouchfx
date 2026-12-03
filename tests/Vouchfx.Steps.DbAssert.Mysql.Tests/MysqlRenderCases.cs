// The value matrix of the db-assert.mysql rendering pins.
//
// Every row is one query or column, the CLR value MySqlConnector hands back for it through the
// non-generic read the emitted helper uses (reader.GetValue), the driver's own name for the column's
// type (reader.GetDataTypeName), and the exact text the helper compares. The value and the type name
// were measured against a real MySQL 9.7 container; DbAssertMysqlDockerTests runs the same queries and
// asserts the CLR type and type name again, so a driver that changes either shows there.
using System.Globalization;

namespace Vouchfx.Steps.DbAssert.Mysql.Tests;

internal sealed record MysqlRenderCase(string Query, object Value, string TypeName, string Text)
{
    public override string ToString() => Query;
}

internal static class MysqlRenderCases
{
    private static readonly DateTime s_clock = new(2024, 1, 5, 13, 45, 30, DateTimeKind.Unspecified);

    private static readonly TimeSpan s_timeOfDay = new(13, 45, 30);

    /// <summary>Every row of the canonical-text table, and the two TIME rows of the negative-fraction edge case.</summary>
    public static readonly IReadOnlyList<MysqlRenderCase> IsoTable = new MysqlRenderCase[]
    {
        new("CAST('2024-01-05' AS DATE)", new DateTime(2024, 1, 5), "DATE", "2024-01-05"),
        new("CAST('2024-01-05 13:45:30' AS DATETIME)", s_clock, "DATETIME", "2024-01-05 13:45:30"),
        new("CAST('2024-01-05 13:45:30.123456' AS DATETIME(6))", s_clock.AddTicks(1234560), "DATETIME", "2024-01-05 13:45:30.123456"),
        new("CAST('2024-01-05 13:45:30.120000' AS DATETIME(6))", s_clock.AddTicks(1200000), "DATETIME", "2024-01-05 13:45:30.12"),
        new("a TIMESTAMP(6) column holding 2024-01-05 13:45:30.123456", s_clock.AddTicks(1234560), "TIMESTAMP", "2024-01-05 13:45:30.123456"),
        new("a TIMESTAMP column holding 2024-01-05 13:45:30", s_clock, "TIMESTAMP", "2024-01-05 13:45:30"),
        new("CAST('13:45:30' AS TIME)", s_timeOfDay, "TIME", "13:45:30"),
        new("CAST('13:45:30.120000' AS TIME(6))", s_timeOfDay + TimeSpan.FromTicks(1200000), "TIME", "13:45:30.12"),
        new("CAST('-01:30:00' AS TIME)", new TimeSpan(-1, -30, 0), "TIME", "-01:30:00"),
        new("CAST('25:00:00' AS TIME)", TimeSpan.FromHours(25), "TIME", "25:00:00"),
        new("CAST('-838:59:59' AS TIME)", -(TimeSpan.FromHours(838) + new TimeSpan(0, 59, 59)), "TIME", "-838:59:59"),
        new("CAST('-00:00:01.5' AS TIME(6))", TimeSpan.FromTicks(-15000000), "TIME", "-00:00:01.5"),
        new("CAST('00:00:00' AS TIME)", TimeSpan.Zero, "TIME", "00:00:00"),
        new("CAST(12.34 AS DECIMAL(10,4))", 12.3400m, "DECIMAL", "12.3400"),
        new("CAST(-0.5 AS DECIMAL(10,4))", -0.5000m, "DECIMAL", "-0.5000"),
    };

    /// <summary>
    /// What the driver returns for DATE, DATETIME and TIMESTAMP on a connection with AllowZeroDateTime=true
    /// (a MySqlDateTime rather than a DateTime), measured against the driver: the text each compares is the
    /// one the same column gives without the option.
    /// </summary>
    public static readonly IReadOnlyList<MysqlRenderCase> AllowZeroDateTimeRows = new MysqlRenderCase[]
    {
        new("AllowZeroDateTime: CAST('2024-01-05' AS DATE)", new MySqlConnector.MySqlDateTime(new DateTime(2024, 1, 5)), "DATE", "2024-01-05"),
        new("AllowZeroDateTime: CAST('2024-01-05 13:45:30' AS DATETIME)", new MySqlConnector.MySqlDateTime(s_clock), "DATETIME", "2024-01-05 13:45:30"),
        new("AllowZeroDateTime: CAST('2024-01-05 13:45:30.123456' AS DATETIME(6))", new MySqlConnector.MySqlDateTime(s_clock.AddTicks(1234560)), "DATETIME", "2024-01-05 13:45:30.123456"),
        new("AllowZeroDateTime: CAST('2024-01-05 13:45:30.120000' AS DATETIME(6))", new MySqlConnector.MySqlDateTime(s_clock.AddTicks(1200000)), "DATETIME", "2024-01-05 13:45:30.12"),
        new("AllowZeroDateTime: a TIMESTAMP(6) column holding 2024-01-05 13:45:30.123456", new MySqlConnector.MySqlDateTime(s_clock.AddTicks(1234560)), "TIMESTAMP", "2024-01-05 13:45:30.123456"),
    };

    /// <summary>The zero date under AllowZeroDateTime=true: not a valid date, so it keeps the text its own ToString() gives, the same under every culture.</summary>
    public static readonly IReadOnlyList<MysqlRenderCase> ZeroDates = new MysqlRenderCase[]
    {
        new("AllowZeroDateTime: CAST('0000-00-00' AS DATE)", new MySqlConnector.MySqlDateTime(0, 0, 0, 0, 0, 0, 0), "DATE", "0000-00-00"),
        new("AllowZeroDateTime: a DATETIME column holding 0000-00-00 00:00:00", new MySqlConnector.MySqlDateTime(0, 0, 0, 0, 0, 0, 0), "DATETIME", "0000-00-00"),
    };

    /// <summary>The cases beyond the table that the culture-independence test adds.</summary>
    public static readonly IReadOnlyList<MysqlRenderCase> Extras = new MysqlRenderCase[]
    {
        new("a DOUBLE column holding 1234567.891", 1234567.891d, "DOUBLE", "1234567.891"),
        new("a FLOAT column holding 1234.5", 1234.5f, "FLOAT", "1234.5"),
        new("a DOUBLE column holding -1.5", -1.5d, "DOUBLE", "-1.5"),
        new("an INT column holding -5", -5, "INT", "-5"),
        new("CAST(-5 AS SIGNED)", -5L, "BIGINT", "-5"),
        // A year below 1000 keeps its leading zero: the format is four digits, not "as many as the year has".
        new("CAST('0999-12-31' AS DATE)", new DateTime(999, 12, 31), "DATE", "0999-12-31"),
        // Floating point in exponent form compares as .NET's round-trip text: capital E, explicit sign.
        new("1e20", 1e20d, "DOUBLE", "1E+20"),
    };

    /// <summary>The types whose text is not rewritten: the text each compares today, measured on the unmodified provider under the invariant culture.</summary>
    public static readonly IReadOnlyList<MysqlRenderCase> Unchanged = new MysqlRenderCase[]
    {
        new("a TINYINT(1) column holding 1", true, "BOOL", "True"),
        new("a BIT(1) column holding b'1'", 1UL, "BIT", "1"),
        new("a YEAR column holding 2024", 2024, "YEAR", "2024"),
        new("an INT column holding 42", 42, "INT", "42"),
        new("a BIGINT column holding 42", 42L, "BIGINT", "42"),
        new("a SMALLINT column holding 7", (short)7, "SMALLINT", "7"),
        new("a TINYINT column holding 7", (sbyte)7, "TINYINT", "7"),
        new("a MEDIUMINT column holding 7", 7, "MEDIUMINT", "7"),
        new("an INT UNSIGNED column holding 42", 42u, "INT", "42"),
        new("a JSON column holding {\"a\": 1}", "{\"a\": 1}", "JSON", "{\"a\": 1}"),
        new(
            "a CHAR(36) column holding 6f9619ff-8b86-d011-b42d-00c04fc964ff",
            new Guid("6f9619ff-8b86-d011-b42d-00c04fc964ff"),
            "CHAR(36)",
            "6f9619ff-8b86-d011-b42d-00c04fc964ff"),
        new("an ENUM column holding 'a'", "a", "ENUM", "a"),
        new("a CHAR(5) column holding 'abc'", "abc", "CHAR(5)", "abc"),
        new("a VARCHAR(10) column holding 'abc'", "abc", "VARCHAR", "abc"),
    };

    /// <summary>The cultures of the canonical-text acceptance: en-US, en-GB, cs-CZ and the invariant culture.</summary>
    public static readonly string[] Cultures = { "en-US", "en-GB", "cs-CZ", string.Empty };

    public static CultureInfo Culture(string name) => CultureInfo.GetCultureInfo(name);
}
