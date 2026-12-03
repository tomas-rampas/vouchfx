// Tests of how db-assert.mongodb evaluates expect.document and expect.count.
//
// They run the REAL emitted code: the provider's Emit supplies the helper class, the real
// CsxAssembler and Roslyn compile it, and a probe block calls
// DbAssertMongodb_Helpers.EvaluateExpectations, the method ExecuteAsync itself calls with the
// first matched document. No server is needed: the document is built in memory and round-tripped
// through BSON bytes, as a document read from a server is.
//
// The expected literals of the compared text are what the helper's own expression
// (null -> "null", string -> itself, anything else -> BsonValue.ToString()) gives under the
// invariant culture. The text of a Double stays what the driver gives (1234567.891 is
// 1234567.8910000001); it is pinned here so that a change would be seen, not endorsed.
using System.Globalization;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Vouchfx.Engine.Abstractions;
using Vouchfx.Engine.Compilation;
using Vouchfx.Sdk;
using Vouchfx.Steps.DbAssert.Mongodb;
using Xunit;

#pragma warning disable CA1861 // Each expectation list is written out at its single use, which is what makes the case readable.

namespace Vouchfx.Steps.DbAssert.Mongodb.Tests;

/// <summary>Compiles the emitted helper once and evaluates expectations through it.</summary>
internal static class MongodbEvaluationHarness
{
    private sealed class ProbeCompileContext : ICompileContext
    {
        public string SuiteDirectory => Directory.GetCurrentDirectory();

        public string StepId => "probe";

        public string SuiteNamespace => "Generated";

        public IReadOnlyDictionary<string, string> Captures { get; } =
            new Dictionary<string, string>(StringComparer.Ordinal);

        public IReadOnlyDictionary<string, CaptureExpr> CaptureExprs { get; } =
            new Dictionary<string, CaptureExpr>(StringComparer.Ordinal);
    }

    private const string ProbeBlock = """
        {
            Vars["culture-before"] = System.Globalization.CultureInfo.CurrentCulture.Name;
            Vars["result"] = DbAssertMongodb_Helpers.EvaluateExpectations(
                (MongoDB.Bson.BsonDocument?)Vars["doc"],
                (long)Vars["actualCount"],
                (long?)Vars["expectedCount"],
                (string[])Vars["fields"],
                (string[])Vars["values"]);
            Vars["culture-after"] = System.Globalization.CultureInfo.CurrentCulture.Name;
        }
        """;

    private static readonly Lazy<CompiledScript> s_compiled = new(() =>
    {
        var model = new DbAssertMongodbModel(
            Target: "probe-db",
            Collection: "orders",
            Filter: "{}",
            Expect: new MongoExpectation(Count: 1L, Document: null));
        var emitted = new DbAssertMongodbProvider().Emit(model, new ProbeCompileContext());
        var probe = new CsxFragment(emitted.RequiredUsings, emitted.RequiredHelpers, ProbeBlock);
        var assembled = CsxAssembler.Assemble(new[] { ("probe", probe) });
        return RoslynScriptCompiler.CompileOnce(
            assembled.CsxSource,
            additionalReferencePaths: new[]
            {
                typeof(MongoDB.Driver.MongoClient).Assembly.Location,
                typeof(MongoDB.Bson.BsonDocument).Assembly.Location,
                typeof(System.Text.Json.JsonSerializer).Assembly.Location,
                typeof(System.Text.RegularExpressions.Regex).Assembly.Location,
                typeof(System.Globalization.CultureInfo).Assembly.Location,
            });
    });

    /// <summary>The outcome of one evaluation: the Fail observation (null for none) and the culture seen around the call.</summary>
    internal readonly record struct Evaluation(string? Observation, string? CultureBefore, string? CultureAfter);

    /// <summary>
    /// Runs the emitted evaluation under <paramref name="culture"/>. The document is round-tripped
    /// through BSON bytes first.
    /// </summary>
    internal static async Task<Evaluation> EvaluateAsync(
        CultureInfo culture,
        BsonDocument? document,
        string[] fields,
        string[] values,
        long actualCount = 1,
        long? expectedCount = null)
    {
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["doc"] = document is null ? null : BsonSerializer.Deserialize<BsonDocument>(document.ToBson()),
            ["actualCount"] = actualCount,
            ["expectedCount"] = expectedCount,
            ["fields"] = fields,
            ["values"] = values,
        };

        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = culture;
            await RoslynScriptCompiler.RunIsolatedAsync(s_compiled.Value, new ScriptGlobalVariables(vars));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }

        return new Evaluation(
            (string?)vars["result"],
            (string?)vars["culture-before"],
            (string?)vars["culture-after"]);
    }

    /// <summary>The compared text of <paramref name="field"/>: runs an expectation that cannot match and reads <c>actual</c>.</summary>
    internal static async Task<string> ComparedTextAsync(CultureInfo culture, BsonDocument document, string field)
    {
        var result = await EvaluateAsync(culture, document, new[] { field }, new[] { "\u0001 matches nothing" });
        Assert.NotNull(result.Observation);
        using var json = JsonDocument.Parse(result.Observation!);
        return json.RootElement.GetProperty("actual").GetString()!;
    }

    /// <summary>
    /// A culture built to differ from the invariant culture in everything a careless renderer could pick
    /// up: decimal separator <c>,</c>, group separator <c>.</c>, negative sign U+2212, date separator
    /// <c>.</c>, non-default AM/PM designators, and a non-Gregorian (Thai Buddhist) calendar.
    /// </summary>
    internal static CultureInfo SyntheticCulture()
    {
        var culture = (CultureInfo)CultureInfo.GetCultureInfo("th-TH").Clone();
        var numbers = culture.NumberFormat;
        numbers.NumberDecimalSeparator = ",";
        numbers.NumberGroupSeparator = ".";
        numbers.CurrencyDecimalSeparator = ",";
        numbers.CurrencyGroupSeparator = ".";
        numbers.PercentDecimalSeparator = ",";
        numbers.PercentGroupSeparator = ".";
        numbers.NegativeSign = "\u2212";
        var dates = culture.DateTimeFormat;
        dates.DateSeparator = ".";
        dates.AMDesignator = "vorm.";
        dates.PMDesignator = "nachm.";
        dates.TimeSeparator = ".";
        return culture;
    }

    /// <summary>The six cultures of the date theory, by name.</summary>
    internal static readonly string[] CultureNames = { "ar-SA", "th-TH", "en-US", "cs-CZ", "invariant", "synthetic" };

    internal static CultureInfo CultureFor(string name) => name switch
    {
        "invariant" => CultureInfo.InvariantCulture,
        "synthetic" => SyntheticCulture(),
        "ar-SA" => ArabicSaudiArabiaUmmAlQuraCulture(),
        _ => CultureInfo.GetCultureInfo(name),
    };

    /// <summary>
    /// <c>ar-SA</c> with the Umm al-Qura calendar set explicitly: the default calendar of <c>ar-SA</c>
    /// depends on the platform's ICU data (Gregorian with ICU 78, Umm al-Qura with ICU 74, macOS and Windows).
    /// </summary>
    internal static CultureInfo ArabicSaudiArabiaUmmAlQuraCulture()
    {
        var culture = (CultureInfo)CultureInfo.GetCultureInfo("ar-SA").Clone();
        culture.DateTimeFormat.Calendar = new UmAlQuraCalendar();
        return culture;
    }

    internal static bool IsGregorian(CultureInfo culture) =>
        culture.DateTimeFormat.Calendar is GregorianCalendar;
}

/// <summary>Non-Docker tests of the document and count evaluation of the emitted helper.</summary>
public sealed class DbAssertMongodbDocumentEvaluationTests
{
    private static readonly DateTime s_instant = new(2024, 1, 5, 13, 45, 30, 123, DateTimeKind.Utc);
    private static readonly DateTime s_instantNoMilliseconds = new(2024, 1, 5, 13, 45, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime s_instantHundredMilliseconds = new(2024, 1, 5, 13, 45, 30, 100, DateTimeKind.Utc);

    public static IEnumerable<object[]> Cultures() =>
        MongodbEvaluationHarness.CultureNames.Select(name => new object[] { name });

    public static IEnumerable<object[]> DateCasesByCulture()
    {
        foreach (var culture in MongodbEvaluationHarness.CultureNames)
        {
            foreach (var caseName in new[] { "date", "date-zero-milliseconds", "date-hundred-milliseconds", "date-in-array", "date-in-document", "date-in-document-before-1970", "date-before-1900" })
            {
                yield return new object[] { caseName, culture };
            }
        }
    }

    private static BsonDocument DateDocument() => new()
    {
        { "date", new BsonDateTime(s_instant) },
        { "date-zero-milliseconds", new BsonDateTime(s_instantNoMilliseconds) },
        { "date-hundred-milliseconds", new BsonDateTime(s_instantHundredMilliseconds) },
        { "date-in-array", new BsonArray { new BsonDateTime(s_instant) } },
        { "date-in-document", new BsonDocument("d", new BsonDateTime(s_instant)) },
        { "date-in-document-before-1970", new BsonDocument("d", new BsonDateTime(new DateTime(1960, 1, 1, 0, 0, 0, DateTimeKind.Utc))) },
        { "date-before-1900", new BsonDateTime(new DateTime(1899, 1, 1, 0, 0, 0, DateTimeKind.Utc)) },
    };

    // What origin/main gives for each case under the invariant culture.
    private static readonly Dictionary<string, string> s_dateText = new(StringComparer.Ordinal)
    {
        ["date"] = "2024-01-05T13:45:30.123Z",
        ["date-zero-milliseconds"] = "2024-01-05T13:45:30Z",
        ["date-hundred-milliseconds"] = "2024-01-05T13:45:30.1Z",
        ["date-in-array"] = "[2024-01-05T13:45:30.123Z]",
        ["date-in-document"] = "{ \"d\" : { \"$date\" : \"2024-01-05T13:45:30.123Z\" } }",
        ["date-in-document-before-1970"] = "{ \"d\" : { \"$date\" : { \"$numberLong\" : \"-315619200000\" } } }",
        ["date-before-1900"] = "1899-01-01T00:00:00Z",
    };

    [Theory]
    [InlineData("ar-SA")]
    [InlineData("th-TH")]
    public void NonGregorianCultures_AreNonGregorianAsTheTestsBuildThem(string name)
    {
        // Without a non-Gregorian calendar the date tests would pass without testing anything.
        var culture = MongodbEvaluationHarness.CultureFor(name);
        Assert.False(
            MongodbEvaluationHarness.IsGregorian(culture),
            $"{name}, as the tests build it, does not have a non-Gregorian calendar.");
        if (name == "ar-SA")
        {
            Assert.IsType<UmAlQuraCalendar>(culture.DateTimeFormat.Calendar);
        }
    }

    [Fact]
    public void SyntheticCulture_HasANonGregorianCalendarAndTheExpectedSeparators()
    {
        var synthetic = MongodbEvaluationHarness.SyntheticCulture();

        Assert.False(MongodbEvaluationHarness.IsGregorian(synthetic));
        Assert.Equal("\u22121,5", (-1.5).ToString(synthetic));
    }

    [Theory]
    [MemberData(nameof(DateCasesByCulture))]
    public async Task BsonDate_ComparesTheSameText_UnderEveryCulture(string caseName, string cultureName)
    {
        var culture = MongodbEvaluationHarness.CultureFor(cultureName);
        if (cultureName is "ar-SA" or "th-TH" or "synthetic")
        {
            Assert.False(MongodbEvaluationHarness.IsGregorian(culture), $"{cultureName}, as the tests build it, is Gregorian; the test would prove nothing.");
        }

        var expected = s_dateText[caseName];

        var text = await MongodbEvaluationHarness.ComparedTextAsync(culture, DateDocument(), caseName);
        Assert.Equal(expected, text);

        var exact = await MongodbEvaluationHarness.EvaluateAsync(culture, DateDocument(), new[] { caseName }, new[] { expected });
        Assert.Null(exact.Observation);
    }

    [Fact]
    public async Task BsonDate_UnderTheGregorianCultures_KeepsTheTextMainGives()
    {
        // The text of the date 2024-01-05T13:45:30.123Z, as before this change.
        foreach (var name in new[] { "en-US", "cs-CZ", "invariant" })
        {
            var text = await MongodbEvaluationHarness.ComparedTextAsync(
                MongodbEvaluationHarness.CultureFor(name), DateDocument(), "date");
            Assert.Equal("2024-01-05T13:45:30.123Z", text);
        }
    }

    // The eleven types of the requirement, plus negative numbers (the culture's negative sign is the
    // most likely thing to leak). Each literal is what origin/main gives under the invariant culture.
    public static IEnumerable<object[]> TypeCases()
    {
        var cases = new (string Name, string Text)[]
        {
            ("int32", "42"),
            ("int32-negative", "-5"),
            ("int64", "4200000000"),
            ("int64-negative", "-5000000000"),
            ("double", "1234567.8910000001"),
            ("double-negative", "-1.5"),
            ("decimal128", "1234.50"),
            ("decimal128-negative", "-1.50"),
            ("timestamp", "7320609964613959687"),
            ("timestamp-negative", "-5"),
            ("boolean", "true"),
            ("objectid", "65986d3a0123456789abcdef"),
            ("binary", "Binary:0x010203"),
            ("array", "[1.5, -2]"),
            ("document", "{ \"x\" : -1.5 }"),
            ("document-negative-int", "{ \"x\" : -5 }"),
            ("string", "hello"),
        };
        foreach (var name in MongodbEvaluationHarness.CultureNames)
        {
            foreach (var (caseName, text) in cases)
            {
                yield return new object[] { caseName, name, text };
            }
        }
    }

    private static BsonValue TypeValue(string caseName) => caseName switch
    {
        "int32" => new BsonInt32(42),
        "int32-negative" => new BsonInt32(-5),
        "int64" => new BsonInt64(4200000000L),
        "int64-negative" => new BsonInt64(-5000000000L),
        "double" => new BsonDouble(1234567.891),
        "double-negative" => new BsonDouble(-1.5),
        "decimal128" => new BsonDecimal128(1234.50m),
        "decimal128-negative" => new BsonDecimal128(-1.50m),
        "timestamp" => new BsonTimestamp(1704462330, 7),
        "timestamp-negative" => new BsonTimestamp(-5L),
        "boolean" => BsonBoolean.True,
        "objectid" => new BsonObjectId(new ObjectId("65986d3a0123456789abcdef")),
        "binary" => new BsonBinaryData(new byte[] { 1, 2, 3 }),
        "array" => new BsonArray { 1.5, -2 },
        "document" => new BsonDocument("x", -1.5),
        "document-negative-int" => new BsonDocument("x", -5),
        "string" => new BsonString("hello"),
        _ => throw new ArgumentOutOfRangeException(nameof(caseName)),
    };

    [Theory]
    [MemberData(nameof(TypeCases))]
    public async Task OtherBsonTypes_CompareTheirInvariantText_UnderEveryCulture(string caseName, string cultureName, string expected)
    {
        var culture = MongodbEvaluationHarness.CultureFor(cultureName);
        var document = new BsonDocument("v", TypeValue(caseName));

        // Strings are returned as they are, so a string never reaches the failure's actual text through
        // an expectation that cannot match unless the text differs; the helper does that for every type.
        var text = await MongodbEvaluationHarness.ComparedTextAsync(culture, document, "v");
        Assert.Equal(expected, text);

        var exact = await MongodbEvaluationHarness.EvaluateAsync(culture, document, new[] { "v" }, new[] { expected });
        Assert.Null(exact.Observation);
    }

    [Fact]
    public async Task Evaluation_RestoresTheCallersCulture()
    {
        var culture = CultureInfo.GetCultureInfo("th-TH");

        var result = await MongodbEvaluationHarness.EvaluateAsync(
            culture, DateDocument(), new[] { "date" }, new[] { "2024-01-05T13:45:30.123Z" });

        Assert.Null(result.Observation);
        Assert.Equal("th-TH", result.CultureBefore);
        Assert.Equal("th-TH", result.CultureAfter);
    }

    // ── A field the document does not contain ──────────────────────────────────────

    private static BsonDocument StatusDocument() => new() { { "_id", 7 }, { "status", "x" } };

    [Theory]
    [InlineData("null")]
    [InlineData("x")]
    public async Task MissingField_Fails_WhateverTheExpectedText_NamingTheFieldsPresent(string expected)
    {
        var result = await MongodbEvaluationHarness.EvaluateAsync(
            CultureInfo.InvariantCulture, StatusDocument(), new[] { "statuz" }, new[] { expected });

        Assert.NotNull(result.Observation);
        using var json = JsonDocument.Parse(result.Observation!);
        var body = json.RootElement.GetProperty("missingField");
        Assert.Equal("statuz", body.GetProperty("field").GetString());
        Assert.Equal(expected, body.GetProperty("expected").GetString());
        var names = body.GetProperty("documentFields").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(new[] { "_id", "status" }, names);
        Assert.False(json.RootElement.TryGetProperty("actual", out _));
        Assert.False(body.TryGetProperty("actual", out _));

        // The document's value x appears only as the expected text, never as a listed value.
        Assert.Contains("statuz", result.Observation, StringComparison.Ordinal);
        Assert.Contains("status", result.Observation, StringComparison.Ordinal);
        Assert.Contains("_id", result.Observation, StringComparison.Ordinal);
        var withoutExpected = result.Observation!.Replace(
            "\"expected\":" + JsonSerializer.Serialize(expected), string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("\"x\"", withoutExpected, StringComparison.Ordinal);
        Assert.DoesNotContain("\"7\"", withoutExpected, StringComparison.Ordinal);
        Assert.DoesNotContain(":7", withoutExpected, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FieldNames_AreCaseSensitive_SoADifferingCaseIsAMissingField()
    {
        var document = new BsonDocument("status", "x");

        var result = await MongodbEvaluationHarness.EvaluateAsync(
            CultureInfo.InvariantCulture, document, new[] { "Status" }, new[] { "x" });

        Assert.NotNull(result.Observation);
        using var json = JsonDocument.Parse(result.Observation!);
        var body = json.RootElement.GetProperty("missingField");
        Assert.Equal("Status", body.GetProperty("field").GetString());
        Assert.Equal(new[] { "status" }, body.GetProperty("documentFields").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    [Fact]
    public async Task MissingField_AfterAMatchingField_IsStillReported()
    {
        var result = await MongodbEvaluationHarness.EvaluateAsync(
            CultureInfo.InvariantCulture, StatusDocument(), new[] { "status", "statuz" }, new[] { "x", "x" });

        Assert.NotNull(result.Observation);
        using var json = JsonDocument.Parse(result.Observation!);
        Assert.Equal("statuz", json.RootElement.GetProperty("missingField").GetProperty("field").GetString());
    }

    // ── An explicit BSON null ──────────────────────────────────────────────────────

    [Fact]
    public async Task ExplicitBsonNull_PassesExpectedNull()
    {
        var result = await MongodbEvaluationHarness.EvaluateAsync(
            CultureInfo.InvariantCulture, new BsonDocument("f", BsonNull.Value), new[] { "f" }, new[] { "null" });

        Assert.Null(result.Observation);
    }

    [Fact]
    public async Task ExplicitBsonNull_FailsAnyOtherText_WithActualNull()
    {
        var result = await MongodbEvaluationHarness.EvaluateAsync(
            CultureInfo.InvariantCulture, new BsonDocument("f", BsonNull.Value), new[] { "f" }, new[] { "x" });

        Assert.NotNull(result.Observation);
        using var json = JsonDocument.Parse(result.Observation!);
        Assert.Equal(new[] { "field", "expected", "actual" }, json.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("f", json.RootElement.GetProperty("field").GetString());
        Assert.Equal("x", json.RootElement.GetProperty("expected").GetString());
        Assert.Equal("null", json.RootElement.GetProperty("actual").GetString());
    }

    // ── No document matched ────────────────────────────────────────────────────────

    private static void AssertNoDocument(string? observation, params string[] expectedFields)
    {
        Assert.NotNull(observation);
        using var json = JsonDocument.Parse(observation!);
        Assert.Equal(new[] { "noDocument" }, json.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
        var body = json.RootElement.GetProperty("noDocument");
        Assert.Equal(0, body.GetProperty("matched").GetInt32());
        Assert.Equal(
            expectedFields,
            body.GetProperty("expectedFields").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.DoesNotContain("\"actual\"", observation, StringComparison.Ordinal);
        Assert.DoesNotContain("\"field\"", observation, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoDocument_WithADocumentExpectation_FailsWithItsOwnObservation()
    {
        var result = await MongodbEvaluationHarness.EvaluateAsync(
            CultureInfo.InvariantCulture, null, new[] { "status", "orderId" }, new[] { "null", "1" }, actualCount: 0);

        AssertNoDocument(result.Observation, "status", "orderId");
    }

    [Theory]
    [InlineData(1L)]
    [InlineData(0L)]
    public async Task NoDocument_TakesPrecedenceOverTheCountExpectation(long expectedCount)
    {
        var result = await MongodbEvaluationHarness.EvaluateAsync(
            CultureInfo.InvariantCulture, null, new[] { "status" }, new[] { "null" }, actualCount: 0, expectedCount: expectedCount);

        AssertNoDocument(result.Observation, "status");
    }

    [Fact]
    public async Task CountZero_WithNoDocumentExpectation_StillPassesOverAnEmptyMatch()
    {
        var result = await MongodbEvaluationHarness.EvaluateAsync(
            CultureInfo.InvariantCulture, null, Array.Empty<string>(), Array.Empty<string>(), actualCount: 0, expectedCount: 0);

        Assert.Null(result.Observation);
    }

    // ── Shapes that stay as they are ───────────────────────────────────────────────

    [Fact]
    public async Task CountMismatch_KeepsItsShape_AndIsCheckedAfterTheFields()
    {
        var countOnly = await MongodbEvaluationHarness.EvaluateAsync(
            CultureInfo.InvariantCulture, null, Array.Empty<string>(), Array.Empty<string>(), actualCount: 3, expectedCount: 1);
        Assert.Equal("{\"count\":{\"expected\":1,\"actual\":3}}", countOnly.Observation);

        var afterFields = await MongodbEvaluationHarness.EvaluateAsync(
            CultureInfo.InvariantCulture, StatusDocument(), new[] { "status" }, new[] { "x" }, actualCount: 3, expectedCount: 1);
        Assert.Equal("{\"count\":{\"expected\":1,\"actual\":3}}", afterFields.Observation);

        var fieldFirst = await MongodbEvaluationHarness.EvaluateAsync(
            CultureInfo.InvariantCulture, StatusDocument(), new[] { "status" }, new[] { "y" }, actualCount: 3, expectedCount: 1);
        Assert.Equal("{\"field\":\"status\",\"expected\":\"y\",\"actual\":\"x\"}", fieldFirst.Observation);
    }

    [Fact]
    public void ExecuteAsync_EvaluatesThroughTheSameMethodTheTestsCall()
    {
        var model = new DbAssertMongodbModel(
            Target: "probe-db",
            Collection: "orders",
            Filter: "{}",
            Expect: new MongoExpectation(Count: null, Document: new Dictionary<string, string>(StringComparer.Ordinal) { ["status"] = "x" }));
        var emitted = new DbAssertMongodbProvider().Emit(model, new ProbeStubContext());
        var helper = Assert.Single(emitted.RequiredHelpers, h => h.Contains("DbAssertMongodb_Helpers", StringComparison.Ordinal));

        Assert.Contains("string? failObservation = EvaluateExpectations(", helper, StringComparison.Ordinal);
    }

    private sealed class ProbeStubContext : ICompileContext
    {
        public string SuiteDirectory => Directory.GetCurrentDirectory();

        public string StepId => "probe";

        public string SuiteNamespace => "Generated";

        public IReadOnlyDictionary<string, string> Captures { get; } =
            new Dictionary<string, string>(StringComparer.Ordinal);

        public IReadOnlyDictionary<string, CaptureExpr> CaptureExprs { get; } =
            new Dictionary<string, CaptureExpr>(StringComparer.Ordinal);
    }
}
