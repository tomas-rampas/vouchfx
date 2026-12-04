// The value matrix shared by the fake-server (non-Docker) and real-server (Docker) rendering pins.
//
// Every row is ONE query returning ONE value in a column named "v", plus what Npgsql 8.0.9 hands
// back for it through the non-generic read the emitted helper uses (reader.GetValue) and the exact
// text the helper then compares under each culture. That text is the same under every culture:
//   - date, time, timetz, timestamp, timestamptz and numeric compare as psql writes them in the ISO
//     date style: timestamptz in UTC ending "+00", a zone offset as +HH or +HH:MM, fractional
//     seconds only when not zero (one to six digits, no trailing zeros), numeric with its scale.
//     IsoTable below lists these rows with their text; the Docker twin checks each against the
//     server's own ::text.
//   - every other type is formatted with the invariant culture ("null" for SQL NULL). A range is
//     not IFormattable, so the helper runs its ToString() under the invariant culture, and its text
//     is the driver's .NET text. For an integer or numeric range that is the server's spelling; for
//     a date or timestamp range it is NOT: a daterange compares as
//     "[01/05/2024 00:00:00,01/07/2024 00:00:00)" where the server's ::text is
//     "[2024-01-05,2024-01-07)". No range row is in IsoTable.
//
// RECORDED DEFECTS. These are pinned as today's behaviour, NOT endorsed, and not fixed here: a
// change to any of them is a product decision, not a test edit. Each has a test marked
// [Trait("pins", "defect")], so `dotnet test --list-tests --filter "pins=defect"` lists them all,
// and each affected row below ends with a "// defect" comment naming the ids. All the tests named
// here are in DbAssertPostgresRenderingPinTests (they run against the fake, without Docker).
//
//   R3  bytea and arrays render as CLR type names.
//       What: "System.Byte[]" and "System.Int32[]", so their content is never compared.
//       Pinned by: ByteaAndArrays_RenderAsClrTypeNames_TheirContentIsNeverCompared
//       A driver upgrade: unchanged on 9.0.5 and 10.0.4.
//
// A value the driver cannot read (the interval with a months part below, whose read throws on
// Npgsql 8) has no compared text: the step fails with an "unreadableValue" observation naming the
// column and the exception type, whatever expect.row says. DbAssertPostgresFalsePassTests covers it,
// together with a column the result does not have and a query that returns no row.
//
// What a reviewer measured on a scratch copy (22 November 2026), before the compared text became
// the ISO form above: on Npgsql 9.0.5 the CLR types read here do not change; on 10.0.4 the date rows
// (DateTime becomes DateOnly) and the time rows (TimeSpan becomes TimeOnly) change type. Those type
// changes are the reason the driver is held (.github/dependabot.yml); how the ISO text holds up on
// 10.0.4 has not been measured.
//
// The TLS weaknesses (T1 one diagnostic for four different causes, T2 the default connection
// encrypts without validating, T3 SSL Mode=Require ignores a provided root) are listed in the header
// of DbAssertPostgresTlsPinDockerTests.cs; they carry the same trait.
using System.Globalization;
using NpgsqlTypes;

namespace Vouchfx.Steps.DbAssert.Postgres.Tests;

internal sealed record RenderCase(
    string Type,
    string Label,
    string Sql,
    uint Oid,
    Func<byte[]?> Binary,
    Type ClrType,
    IReadOnlyDictionary<string, string> Rendered,
    string Alternative)
{
    /// <summary>The CLR type of the value reader[col] returns when it differs from <see cref="ClrType"/> (the field type).</summary>
    public Type? ValueClrType { get; init; }

    /// <summary>
    /// True when the non-generic read itself throws (Npgsql 8 cannot hand back an interval with a
    /// months component as a TimeSpan). Such a row has no compared text (<see cref="Rendered"/> is
    /// empty): the step fails with the unreadable-value observation whatever is expected.
    /// </summary>
    public bool ReadThrows { get; init; }

    /// <summary>
    /// The type modifier the wire fake sends in RowDescription, as the server does for a column
    /// declared with a precision (-1 when none). timestamp, timestamptz, time and timetz: the
    /// precision itself; numeric: <c>((precision &lt;&lt; 16) | scale) + 4</c>.
    /// </summary>
    public int TypeModifier { get; init; } = -1;

    /// <summary>
    /// The name Npgsql 8 gives <c>GetDataTypeName</c> for a column declared with a precision (it
    /// carries the precision, e.g. <c>timestamp(3) without time zone</c>), or null when the row is
    /// not pinned for it. The fake and the real server must report the same name.
    /// </summary>
    public string? DriverTypeName { get; init; }

    public override string ToString() => $"{Type} / {Label}";

    /// <summary>Rendered text under the culture named <paramref name="culture"/> ("" is the invariant culture).</summary>
    public string RenderedUnder(string culture) => Rendered[culture];
}

internal static class PostgresRenderCases
{
    /// <summary>The cultures the engine can plausibly run under; "" is <see cref="CultureInfo.InvariantCulture"/>.</summary>
    public static readonly string[] Cultures = { "en-US", "en-GB", "cs-CZ", string.Empty };

    private static Dictionary<string, string> Same(string text) =>
        Cultures.ToDictionary(c => c, _ => text, StringComparer.Ordinal);

    /// <summary>No compared text under any culture: the read throws (see <see cref="RenderCase.ReadThrows"/>).</summary>
    private static Dictionary<string, string> NoText() => new(StringComparer.Ordinal);

    private static RenderCase Case(
        string type,
        string label,
        string literal,
        uint oid,
        Func<byte[]?> binary,
        Type clr,
        IReadOnlyDictionary<string, string> rendered) =>
        new(type, label, $"SELECT {literal} AS v", oid, binary, clr, rendered, s_alternatives[type + " / " + label]);

    /// <summary>
    /// A plausible alternative spelling an author might write instead of the exact text. For the ISO
    /// types it is usually the text the step compared before it used the ISO form (under the
    /// invariant culture), which must now fail. Each must FAIL against the step.
    /// </summary>
    private static readonly Dictionary<string, string> s_alternatives = new(StringComparer.Ordinal)
    {
        ["date / single-digit day and month"] = "01/05/2024 00:00:00",
        ["date / before 1970"] = "12/31/1969 00:00:00",
        ["date / NULL"] = "NULL",
        ["time / zero time of day"] = "00:00:00.000000",
        ["time / fractional seconds"] = "13:45:30.1234560",
        ["time / trailing zeros in the fraction"] = "13:45:30.500000",
        ["time / NULL"] = "NULL",
        ["time with time zone / zero time of day, UTC"] = "01/02/0001 00:00:00 +00:00",
        ["time with time zone / fractional seconds, +02"] = "01/02/0001 13:45:30 +02:00",
        ["time with time zone / offset with minutes, +05:30"] = "13:45:30+0530",
        ["time with time zone / negative offset, -03"] = "13:45:30-03:00",
        ["time with time zone / NULL"] = "NULL",
        ["timestamp / zero time of day"] = "01/05/2024 00:00:00",
        ["timestamp / fractional seconds"] = "01/05/2024 13:45:30",
        ["timestamp / zero fractional seconds"] = "2024-01-05 13:45:30.000000",
        ["timestamp / before 1970"] = "12/31/1969 23:59:59",
        ["timestamp / NULL"] = "NULL",
        ["timestamp with time zone / zero time of day, UTC"] = "01/05/2024 00:00:00",
        ["timestamp with time zone / fractional seconds, +02"] = "2024-01-05T11:45:30.123456Z",
        ["timestamp with time zone / offset with minutes, +05:30"] = "2024-01-05 13:45:30+05:30",
        ["timestamp with time zone / NULL"] = "NULL",
        ["real / negative fraction"] = "-2,5",
        ["double precision / negative fraction"] = "-1,5",
        ["money / negative"] = "-$1,234.56",
        ["integer / negative"] = "−5",
        ["interval / zero"] = "0",
        ["interval / days and fractional seconds"] = "1 day 02:03:04.5",
        ["interval / months, days and time"] = "1 mon 2 days 03:04:05",
        ["interval / NULL"] = "NULL",
        ["numeric / trailing zeros"] = "12.34",
        ["numeric / negative fraction"] = "-.5000",
        ["numeric / NULL"] = "NULL",
        ["timestamp(3) / fractional seconds"] = "01/05/2024 13:45:30",
        ["timestamp with time zone(0) / UTC instant, +02"] = "01/05/2024 11:45:30",
        ["time(2) / fractional seconds"] = "13:45:30.1200000",
        ["time with time zone(1) / fractional seconds, +02"] = "01/02/0001 13:45:30 +02:00",
        ["numeric(10,2) / scale 2"] = "12,50",
        ["boolean / true"] = "true",
        ["boolean / NULL"] = "NULL",
        ["uuid / value"] = "0F8FAD5B-D9CB-469F-A165-70867728950E",
        ["bytea / value"] = "\\xdeadbeef",
        ["json / value"] = "{\"a\":1,\"b\":[true]}",
        ["jsonb / value"] = "{\"a\":1,\"b\":[true]}",
        ["integer[] / value"] = "{1,2,3}",
        ["daterange / single-digit day and month"] = "[1/5/2024 12:00:00 AM,1/7/2024 12:00:00 AM)",
        ["numrange / fractional bounds"] = "[1,5,2,5)",
        ["int8range / negative bounds"] = "[−10,−5)",
        ["int4range / negative bounds"] = "[−10,−5)",
        ["tsrange / fractional seconds dropped"] = "[1/5/2024 1:45:30 PM,1/7/2024 1:02:03 AM)",
        ["tstzrange / UTC instants"] = "[1/5/2024 11:45:30 AM,1/7/2024 1:02:03 AM)",
    };

    public static IReadOnlyList<RenderCase> All { get; } = Build();

    /// <summary>
    /// The ISO-style compared text, as a query and the exact text it compares as under every culture:
    /// the table of the specification, then the fractional-second trimming cases, then the zone-offset
    /// cases. Every query is a matrix row (<c>SELECT &lt;query&gt; AS v</c>). The Docker twin also checks
    /// each text against the server's own <c>(&lt;query&gt;)::text</c> with TimeZone UTC and DateStyle ISO.
    /// </summary>
    public static readonly (string Query, string Text)[] IsoTable =
    {
        ("'2024-01-05'::date", "2024-01-05"),
        ("'1969-12-31'::date", "1969-12-31"),
        ("'00:00:00'::time", "00:00:00"),
        ("'13:45:30.123456'::time", "13:45:30.123456"),
        ("'00:00:00+00'::timetz", "00:00:00+00"),
        ("'13:45:30.123456+02'::timetz", "13:45:30.123456+02"),
        ("'2024-01-05 00:00:00'::timestamp", "2024-01-05 00:00:00"),
        ("'2024-01-05 13:45:30.123456'::timestamp", "2024-01-05 13:45:30.123456"),
        ("'1969-12-31 23:59:59'::timestamp", "1969-12-31 23:59:59"),
        ("'2024-01-05 00:00:00+00'::timestamptz", "2024-01-05 00:00:00+00"),
        ("'2024-01-05 13:45:30.123456+02'::timestamptz", "2024-01-05 11:45:30.123456+00"),
        ("12.3400::numeric", "12.3400"),
        ("'-0.5000'::numeric", "-0.5000"),
        ("'13:45:30.500000'::time", "13:45:30.5"),
        ("'2024-01-05 13:45:30.000000'::timestamp", "2024-01-05 13:45:30"),
        ("'13:45:30+05:30'::timetz", "13:45:30+05:30"),
        ("'13:45:30-03'::timetz", "13:45:30-03"),
        ("'2024-01-05 13:45:30+05:30'::timestamptz", "2024-01-05 08:15:30+00"),
        ("'2024-01-05 13:45:30.123'::timestamp(3)", "2024-01-05 13:45:30.123"),
        ("'2024-01-05 13:45:30+02'::timestamptz(0)", "2024-01-05 11:45:30+00"),
        ("'13:45:30.12'::time(2)", "13:45:30.12"),
        ("'13:45:30.1+02'::timetz(1)", "13:45:30.1+02"),
        ("12.5::numeric(10,2)", "12.50"),
    };

    /// <summary>The matrix row whose query is <c>SELECT <paramref name="query"/> AS v</c>.</summary>
    public static RenderCase ForQuery(string query) => All.Single(c => c.Sql == $"SELECT {query} AS v");

    /// <summary>Theory rows: each <see cref="IsoTable"/> entry under each culture.</summary>
    public static IEnumerable<object[]> IsoTableByCultureTheory() =>
        IsoTable.SelectMany(row => Cultures.Select(culture => new object[] { row.Query, row.Text, culture }));

    /// <summary>The same timestamp as "timestamp / fractional seconds" but 530865 microseconds later.</summary>
    public const string TimestampOtherMicrosecondsSql = "SELECT '2024-01-05 13:45:30.654321'::timestamp AS v";

    /// <summary>A bytea with different content from "bytea / value" (R3).</summary>
    public const string ByteaOtherContentSql = "SELECT '\\xcafebabe'::bytea AS v";

    /// <summary>
    /// Extra canned results for the defect tests that need a second value beside a matrix row. They are
    /// not matrix rows: the rendering matrix and its Docker twin stay one row per behaviour.
    /// </summary>
    public static IReadOnlyDictionary<string, FakeColumn> ExtraResults { get; } =
        new Dictionary<string, FakeColumn>(StringComparer.Ordinal)
        {
            [TimestampOtherMicrosecondsSql] = new FakeColumn(
                "v", PgBinary.OidTimestamp,
                PgBinary.Timestamp(new DateTime(2024, 1, 5, 13, 45, 30).AddTicks(6543210))),
            [ByteaOtherContentSql] = new FakeColumn("v", PgBinary.OidBytea, new byte[] { 0xca, 0xfe, 0xba, 0xbe }),
        };

    /// <summary>Theory rows carry the case NAME (serialisable, so each row is its own test).</summary>
    public static IEnumerable<object[]> Theory() => All.Select(c => new object[] { c.ToString() });

    public static RenderCase Find(string name) => All.Single(c => c.ToString() == name);

    private static List<RenderCase> Build()
    {
        var cases = new List<RenderCase>
        {
            Case("date", "single-digit day and month", "'2024-01-05'::date", PgBinary.OidDate, () => PgBinary.Date(2024, 1, 5), typeof(DateTime), Same("2024-01-05")),
            Case("date", "before 1970", "'1969-12-31'::date", PgBinary.OidDate, () => PgBinary.Date(1969, 12, 31), typeof(DateTime), Same("1969-12-31")),
            Case("date", "NULL", "NULL::date", PgBinary.OidDate, () => null, typeof(DateTime), Same("null")),
            Case("time", "zero time of day", "'00:00:00'::time", PgBinary.OidTime, () => PgBinary.Time(0), typeof(TimeSpan), Same("00:00:00")),
            Case("time", "fractional seconds", "'13:45:30.123456'::time", PgBinary.OidTime, () => PgBinary.Time(((13L * 3600) + (45 * 60) + 30) * 1_000_000 + 123456), typeof(TimeSpan), Same("13:45:30.123456")),
            Case("time", "trailing zeros in the fraction", "'13:45:30.500000'::time", PgBinary.OidTime, () => PgBinary.Time(((13L * 3600) + (45 * 60) + 30) * 1_000_000 + 500000), typeof(TimeSpan), Same("13:45:30.5")),
            Case("time", "NULL", "NULL::time", PgBinary.OidTime, () => null, typeof(TimeSpan), Same("null")),
            Case("time with time zone", "zero time of day, UTC", "'00:00:00+00'::timetz", PgBinary.OidTimeTz, () => PgBinary.TimeTz(0, 0), typeof(DateTimeOffset), Same("00:00:00+00")),
            Case("time with time zone", "fractional seconds, +02", "'13:45:30.123456+02'::timetz", PgBinary.OidTimeTz, () => PgBinary.TimeTz(((13L * 3600) + (45 * 60) + 30) * 1_000_000 + 123456, -7200), typeof(DateTimeOffset), Same("13:45:30.123456+02")),
            Case("time with time zone", "offset with minutes, +05:30", "'13:45:30+05:30'::timetz", PgBinary.OidTimeTz, () => PgBinary.TimeTz(((13L * 3600) + (45 * 60) + 30) * 1_000_000, -19800), typeof(DateTimeOffset), Same("13:45:30+05:30")),
            Case("time with time zone", "negative offset, -03", "'13:45:30-03'::timetz", PgBinary.OidTimeTz, () => PgBinary.TimeTz(((13L * 3600) + (45 * 60) + 30) * 1_000_000, 10800), typeof(DateTimeOffset), Same("13:45:30-03")),
            Case("time with time zone", "NULL", "NULL::timetz", PgBinary.OidTimeTz, () => null, typeof(DateTimeOffset), Same("null")),
            Case("timestamp", "zero time of day", "'2024-01-05 00:00:00'::timestamp", PgBinary.OidTimestamp, () => PgBinary.Timestamp(new DateTime(2024, 1, 5)), typeof(DateTime), Same("2024-01-05 00:00:00")),
            Case("timestamp", "fractional seconds", "'2024-01-05 13:45:30.123456'::timestamp", PgBinary.OidTimestamp, () => PgBinary.Timestamp(new DateTime(2024, 1, 5, 13, 45, 30).AddTicks(1234560)), typeof(DateTime), Same("2024-01-05 13:45:30.123456")),
            Case("timestamp", "zero fractional seconds", "'2024-01-05 13:45:30.000000'::timestamp", PgBinary.OidTimestamp, () => PgBinary.Timestamp(new DateTime(2024, 1, 5, 13, 45, 30)), typeof(DateTime), Same("2024-01-05 13:45:30")),
            Case("timestamp", "before 1970", "'1969-12-31 23:59:59'::timestamp", PgBinary.OidTimestamp, () => PgBinary.Timestamp(new DateTime(1969, 12, 31, 23, 59, 59)), typeof(DateTime), Same("1969-12-31 23:59:59")),
            Case("timestamp", "NULL", "NULL::timestamp", PgBinary.OidTimestamp, () => null, typeof(DateTime), Same("null")),
            Case("timestamp with time zone", "zero time of day, UTC", "'2024-01-05 00:00:00+00'::timestamptz", PgBinary.OidTimestampTz, () => PgBinary.Timestamp(new DateTime(2024, 1, 5)), typeof(DateTime), Same("2024-01-05 00:00:00+00")),
            Case("timestamp with time zone", "fractional seconds, +02", "'2024-01-05 13:45:30.123456+02'::timestamptz", PgBinary.OidTimestampTz, () => PgBinary.Timestamp(new DateTime(2024, 1, 5, 11, 45, 30).AddTicks(1234560)), typeof(DateTime), Same("2024-01-05 11:45:30.123456+00")),
            Case("timestamp with time zone", "offset with minutes, +05:30", "'2024-01-05 13:45:30+05:30'::timestamptz", PgBinary.OidTimestampTz, () => PgBinary.Timestamp(new DateTime(2024, 1, 5, 8, 15, 30)), typeof(DateTime), Same("2024-01-05 08:15:30+00")),
            Case("timestamp with time zone", "NULL", "NULL::timestamptz", PgBinary.OidTimestampTz, () => null, typeof(DateTime), Same("null")),
            Case("interval", "zero", "'0'::interval", PgBinary.OidInterval, () => PgBinary.Interval(0, 0, 0), typeof(TimeSpan), Same("00:00:00")),
            Case("interval", "days and fractional seconds", "'1 day 02:03:04.5'::interval", PgBinary.OidInterval, () => PgBinary.Interval(((2L * 3600) + (3 * 60) + 4) * 1_000_000 + 500_000, 1, 0), typeof(TimeSpan), Same("1.02:03:04.5000000")),
            Case("interval", "months, days and time", "'1 mon 2 days 03:04:05'::interval", PgBinary.OidInterval, () => PgBinary.Interval(((3L * 3600) + (4 * 60) + 5) * 1_000_000, 2, 1), typeof(TimeSpan), NoText()) with { ReadThrows = true },
            Case("interval", "NULL", "NULL::interval", PgBinary.OidInterval, () => null, typeof(TimeSpan), Same("null")),
            Case("numeric", "trailing zeros", "12.3400::numeric", PgBinary.OidNumeric, () => PgBinary.Numeric("12.3400"), typeof(decimal), Same("12.3400")),
            Case("numeric", "negative fraction", "'-0.5000'::numeric", PgBinary.OidNumeric, () => PgBinary.Numeric("-0.5000"), typeof(decimal), Same("-0.5000")),
            Case("timestamp(3)", "fractional seconds", "'2024-01-05 13:45:30.123'::timestamp(3)", PgBinary.OidTimestamp, () => PgBinary.Timestamp(new DateTime(2024, 1, 5, 13, 45, 30).AddTicks(1230000)), typeof(DateTime), Same("2024-01-05 13:45:30.123")) with { TypeModifier = 3, DriverTypeName = "timestamp(3) without time zone" },
            Case("timestamp with time zone(0)", "UTC instant, +02", "'2024-01-05 13:45:30+02'::timestamptz(0)", PgBinary.OidTimestampTz, () => PgBinary.Timestamp(new DateTime(2024, 1, 5, 11, 45, 30)), typeof(DateTime), Same("2024-01-05 11:45:30+00")) with { TypeModifier = 0, DriverTypeName = "timestamp(0) with time zone" },
            Case("time(2)", "fractional seconds", "'13:45:30.12'::time(2)", PgBinary.OidTime, () => PgBinary.Time(((13L * 3600) + (45 * 60) + 30) * 1_000_000 + 120000), typeof(TimeSpan), Same("13:45:30.12")) with { TypeModifier = 2, DriverTypeName = "time(2) without time zone" },
            Case("time with time zone(1)", "fractional seconds, +02", "'13:45:30.1+02'::timetz(1)", PgBinary.OidTimeTz, () => PgBinary.TimeTz(((13L * 3600) + (45 * 60) + 30) * 1_000_000 + 100000, -7200), typeof(DateTimeOffset), Same("13:45:30.1+02")) with { TypeModifier = 1, DriverTypeName = "time(1) with time zone" },
            Case("numeric(10,2)", "scale 2", "12.5::numeric(10,2)", PgBinary.OidNumeric, () => PgBinary.Numeric("12.50"), typeof(decimal), Same("12.50")) with { TypeModifier = ((10 << 16) | 2) + 4, DriverTypeName = "numeric(10, 2)" },
            Case("numeric", "NULL", "NULL::numeric", PgBinary.OidNumeric, () => null, typeof(decimal), Same("null")),
            Case("real", "negative fraction", "'-2.5'::real", PgBinary.OidFloat4, () => PgBinary.Float4(-2.5f), typeof(float), Same("-2.5")),
            Case("double precision", "negative fraction", "'-1.5'::float8", PgBinary.OidFloat8, () => PgBinary.Float8(-1.5), typeof(double), Same("-1.5")),
            Case("money", "negative", "'-1234.56'::money", PgBinary.OidMoney, () => PgBinary.Money(-123456), typeof(decimal), Same("-1234.56")),
            Case("integer", "negative", "'-5'::int4", PgBinary.OidInt4, () => PgBinary.Int4(-5), typeof(int), Same("-5")),
            Case("boolean", "true", "true", PgBinary.OidBool, () => PgBinary.Boolean(true), typeof(bool), Same("True")),
            Case("boolean", "NULL", "NULL::boolean", PgBinary.OidBool, () => null, typeof(bool), Same("null")),
            Case("uuid", "value", "'0f8fad5b-d9cb-469f-a165-70867728950e'::uuid", PgBinary.OidUuid, () => PgBinary.Uuid(Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e")), typeof(Guid), Same("0f8fad5b-d9cb-469f-a165-70867728950e")),
            Case("bytea", "value", "'\\xdeadbeef'::bytea", PgBinary.OidBytea, () => new byte[] { 0xde, 0xad, 0xbe, 0xef }, typeof(byte[]), Same("System.Byte[]")), // defect R3: see table
            Case("json", "value", "'{\"a\": 1,  \"b\": [true]}'::json", PgBinary.OidJson, () => PgBinary.Text("{\"a\": 1,  \"b\": [true]}"), typeof(string), Same("{\"a\": 1,  \"b\": [true]}")),
            Case("jsonb", "value", "'{\"b\": [true],  \"a\": 1}'::jsonb", PgBinary.OidJsonb, () => PgBinary.Jsonb("{\"a\": 1, \"b\": [true]}"), typeof(string), Same("{\"a\": 1, \"b\": [true]}")),
            Case("integer[]", "value", "'{1,2,3}'::int4[]", PgBinary.OidInt4Array, () => PgBinary.Int4Array(1, 2, 3), typeof(Array), Same("System.Int32[]")) with { ValueClrType = typeof(int[]) }, // defect R3: see table
            Case("daterange", "single-digit day and month", "'[2024-01-05,2024-01-07)'::daterange", PgBinary.OidDateRange, () => PgBinary.Range(PgBinary.RangeLowerInclusive, PgBinary.Date(2024, 1, 5), PgBinary.Date(2024, 1, 7)), typeof(NpgsqlRange<DateTime>), Same("[01/05/2024 00:00:00,01/07/2024 00:00:00)")) with { DriverTypeName = "daterange" }, // not the server's spelling: see the header
            Case("numrange", "fractional bounds", "'[1.5,2.5)'::numrange", PgBinary.OidNumRange, () => PgBinary.Range(PgBinary.RangeLowerInclusive, PgBinary.Numeric("1.5"), PgBinary.Numeric("2.5")), typeof(NpgsqlRange<decimal>), Same("[1.5,2.5)")) with { DriverTypeName = "numrange" },
            Case("int8range", "negative bounds", "'[-10,-5)'::int8range", PgBinary.OidInt8Range, () => PgBinary.Range(PgBinary.RangeLowerInclusive, PgBinary.Int8(-10), PgBinary.Int8(-5)), typeof(NpgsqlRange<long>), Same("[-10,-5)")) with { DriverTypeName = "int8range" },
            Case("int4range", "negative bounds", "'[-10,-5)'::int4range", PgBinary.OidInt4Range, () => PgBinary.Range(PgBinary.RangeLowerInclusive, PgBinary.Int4(-10), PgBinary.Int4(-5)), typeof(NpgsqlRange<int>), Same("[-10,-5)")) with { DriverTypeName = "int4range" },
            Case("tsrange", "fractional seconds dropped", "'[2024-01-05 13:45:30.5,2024-01-07 01:02:03)'::tsrange", PgBinary.OidTsRange, () => PgBinary.Range(PgBinary.RangeLowerInclusive, PgBinary.Timestamp(new DateTime(2024, 1, 5, 13, 45, 30).AddTicks(5000000)), PgBinary.Timestamp(new DateTime(2024, 1, 7, 1, 2, 3))), typeof(NpgsqlRange<DateTime>), Same("[01/05/2024 13:45:30,01/07/2024 01:02:03)")) with { DriverTypeName = "tsrange" }, // not the server's spelling: see the header
            Case("tstzrange", "UTC instants", "'[2024-01-05 13:45:30+02,2024-01-07 01:02:03+00)'::tstzrange", PgBinary.OidTsTzRange, () => PgBinary.Range(PgBinary.RangeLowerInclusive, PgBinary.Timestamp(new DateTime(2024, 1, 5, 11, 45, 30)), PgBinary.Timestamp(new DateTime(2024, 1, 7, 1, 2, 3))), typeof(NpgsqlRange<DateTime>), Same("[01/05/2024 11:45:30,01/07/2024 01:02:03)")) with { DriverTypeName = "tstzrange" }, // not the server's spelling: see the header
        };
        return cases;
    }
}
