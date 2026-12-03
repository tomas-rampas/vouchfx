// The emitted helpers of db-assert.postgres, db-assert.mysql and db-assert.sqlserver evaluate a
// result with the SAME statements, from the column read to the comparison and the outcome.
//
// Why this is a test of behaviour and not of style: only PostgreSQL has a fake server that can make
// a read throw (DbAssertPostgresFalsePassTests in Vouchfx.Steps.DbAssert.Postgres.Tests runs the
// real emitted step against it). Because the statements are identical here, after provider-specific
// identifiers are normalised, that test proves the behaviour of all three helpers: a missing column,
// an unreadable value and a missing row are each a Fail, and no read exception becomes compared text.
//
// It lives in this project because this is the non-Docker test project that references all three
// providers (and emits through the same CsxFragment contract the engine uses).
using Vouchfx.Sdk;
using Vouchfx.Steps.DbAssert.Mysql;
using Vouchfx.Steps.DbAssert.Postgres;
using Vouchfx.Steps.DbAssert.SqlServer;
using Xunit;

namespace Vouchfx.Engine.Compilation.Tests;

public sealed class DbAssertHelperReadPathIdentityTests
{
    private const string StretchStart = "var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);";
    private const string StretchEnd = "reader.Dispose();";
    private const string UnreadableStart = "private static string UnreadableValueObservation(";
    private const string RenderValueDeclaration = "private static string RenderValue(object? rawVal, string typeName)";

    private sealed class StubCtx : ICompileContext
    {
        public string SuiteDirectory => System.IO.Directory.GetCurrentDirectory();

        public string StepId => "identity";

        public string SuiteNamespace => "Generated";

        public IReadOnlyDictionary<string, string> Captures { get; } =
            new Dictionary<string, string>(StringComparer.Ordinal);

        public IReadOnlyDictionary<string, CaptureExpr> CaptureExprs { get; } =
            new Dictionary<string, CaptureExpr>(StringComparer.Ordinal);
    }

    private static readonly IReadOnlyDictionary<string, string> s_row =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["v"] = "1" };

    /// <summary>Provider-specific identifiers in each helper, mapped to one neutral spelling.</summary>
    private static readonly (string Provider, string Helper, (string From, string To)[] Identifiers)[] s_providers =
    {
        ("postgres", PostgresHelper(), new[]
        {
            ("DbAssertPostgres_Helpers", "DbAssertDriver_Helpers"),
            ("Npgsql.NpgsqlException", "Driver.DriverException"),
            ("Npgsql.NpgsqlConnection", "Driver.DriverConnection"),
            ("db-assert.postgres", "db-assert.driver"),
        }),
        ("mysql", MysqlHelper(), new[]
        {
            ("DbAssertMysql_Helpers", "DbAssertDriver_Helpers"),
            ("MySqlConnector.MySqlException", "Driver.DriverException"),
            ("MySqlConnector.MySqlConnection", "Driver.DriverConnection"),
            ("db-assert.mysql", "db-assert.driver"),
        }),
        ("sqlserver", SqlServerHelper(), new[]
        {
            ("DbAssertSqlServer_Helpers", "DbAssertDriver_Helpers"),
            ("Microsoft.Data.SqlClient.SqlException", "Driver.DriverException"),
            ("Microsoft.Data.SqlClient.SqlConnection", "Driver.DriverConnection"),
            ("db-assert.sqlserver", "db-assert.driver"),
        }),
    };

    private static string PostgresHelper() =>
        new DbAssertPostgresProvider().Emit(
            new DbAssertPostgresModel("db", "SELECT 1 AS v", null, new PostgresExpectation(null, s_row)),
            new StubCtx()).RequiredHelpers[0];

    private static string MysqlHelper() =>
        new DbAssertMysqlProvider().Emit(
            new DbAssertMysqlModel("db", "SELECT 1 AS v", null, new MysqlExpectation(null, s_row)),
            new StubCtx()).RequiredHelpers[0];

    private static string SqlServerHelper() =>
        new DbAssertSqlServerProvider().Emit(
            new DbAssertSqlServerModel("db", "SELECT 1 AS v", null, new SqlServerExpectation(null, s_row)),
            new StubCtx()).RequiredHelpers[0];

    private static string Normalise(string text, (string From, string To)[] identifiers)
    {
        foreach (var (from, to) in identifiers)
        {
            text = text.Replace(from, to, StringComparison.Ordinal);
        }

        return text;
    }

    /// <summary>The helper text from <paramref name="start"/> up to and including the first <paramref name="end"/> after it.</summary>
    private static string Slice(string helper, string start, string end, string provider)
    {
        var from = helper.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"{provider}: the helper has no '{start}'.");
        var to = helper.IndexOf(end, from + start.Length, StringComparison.Ordinal);
        Assert.True(to >= 0, $"{provider}: the helper has no '{end}' after '{start}'.");
        return helper.Substring(from, to + end.Length - from);
    }

    /// <summary>
    /// The read-and-compare stretch: from executing the reader to disposing it. It holds the row
    /// loop, the column lookup, the read, the call that turns a value into text, the comparison,
    /// the no-row check, the row-count check and the verdict.
    /// </summary>
    private static string ReadStretch(string helper, string provider) =>
        Slice(helper, StretchStart, StretchEnd, provider);

    /// <summary>The whole <c>UnreadableValueObservation</c> method (the stretch calls it).</summary>
    private static string UnreadableMethod(string helper, string provider) =>
        Slice(helper, UnreadableStart, "\n    }\n", provider);

    [Fact]
    public void ReadToComparisonStatements_AreIdenticalAcrossTheThreeProviders_AfterNormalisingProviderIdentifiers()
    {
        var (_, postgresHelper, postgresIds) = s_providers[0];
        var expectedStretch = Normalise(ReadStretch(postgresHelper, "postgres"), postgresIds);
        var expectedUnreadable = Normalise(UnreadableMethod(postgresHelper, "postgres"), postgresIds);

        foreach (var (provider, helper, identifiers) in s_providers.Skip(1))
        {
            Assert.Equal(expectedStretch, Normalise(ReadStretch(helper, provider), identifiers));
            Assert.Equal(expectedUnreadable, Normalise(UnreadableMethod(helper, provider), identifiers));
        }
    }

    [Fact]
    public void ReadToComparisonStatements_NameNoProviderSpecificIdentifier()
    {
        // The normalisation above is a safety net: today the stretch needs none.
        foreach (var (provider, helper, identifiers) in s_providers)
        {
            var stretch = ReadStretch(helper, provider) + UnreadableMethod(helper, provider);
            foreach (var (from, _) in identifiers)
            {
                Assert.DoesNotContain(from, stretch, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void ReadToComparisonStatements_ResolveWithTheDriversLookup_AndConvertThroughOneRenderValueCall()
    {
        foreach (var (provider, helper, _) in s_providers)
        {
            var stretch = ReadStretch(helper, provider);

            Assert.Contains("reader.GetOrdinal(colName)", stretch, StringComparison.Ordinal);
            Assert.Contains("catch (System.IndexOutOfRangeException)", stretch, StringComparison.Ordinal);
            Assert.Contains("reader.GetValue(ordinal)", stretch, StringComparison.Ordinal);
            Assert.DoesNotContain("reader[colName]", stretch, StringComparison.Ordinal);
            Assert.Contains("noRow", stretch, StringComparison.Ordinal);
            Assert.Contains("missingColumn", stretch, StringComparison.Ordinal);

            // The value-to-text conversion is ONE call to a private static method of the same name
            // in every helper, so a provider can change how it renders a value (the method body)
            // without touching the statements above.
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(stretch, @"\bRenderValue\("));
            Assert.Contains("actualVal = RenderValue(rawVal, typeName);", stretch, StringComparison.Ordinal);
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(stretch, @"\bRenderValue\(rawVal, typeName\)"));

            // The column's database type name is read beside the value, from the same reader and
            // ordinal, inside the try whose catch makes an unreadable read a Fail.
            Assert.Contains("reader.GetDataTypeName(ordinal)", stretch, StringComparison.Ordinal);
            Assert.DoesNotContain("rawVal = null;", stretch, StringComparison.Ordinal);
            Assert.Contains(RenderValueDeclaration, helper, StringComparison.Ordinal);
            Assert.DoesNotContain(".ToString()", stretch, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RenderValue_IsCalledInsideTheReadsTry_SoARenderingExceptionIsAnUnreadableValueFail()
    {
        // A renderer that throws must not escape to the outer connection/protocol catch (an
        // EnvironmentError, which exits 0 by default). The call sits in the same try as the read,
        // whose catch builds the unreadable-value Fail.
        const string ReadStart = "rawVal = reader.GetValue(ordinal);";
        const string ReadCatch = "catch (System.Exception ex) when (!(ex is System.OperationCanceledException))";
        foreach (var (provider, helper, _) in s_providers)
        {
            var stretch = ReadStretch(helper, provider);
            var tryStart = stretch.IndexOf(ReadStart, StringComparison.Ordinal);
            Assert.True(tryStart >= 0, $"{provider}: no '{ReadStart}' in the stretch.");
            var tryEnd = stretch.IndexOf('}', tryStart);
            Assert.True(tryEnd >= 0, $"{provider}: the read's try block does not close.");
            var tryBody = stretch.Substring(tryStart, tryEnd - tryStart);

            Assert.Contains("typeName = reader.GetDataTypeName(ordinal);", tryBody, StringComparison.Ordinal);
            Assert.Contains("actualVal = RenderValue(rawVal, typeName);", tryBody, StringComparison.Ordinal);
            Assert.DoesNotContain("var actualVal", stretch, StringComparison.Ordinal);

            var afterTry = stretch.Substring(tryEnd + 1).TrimStart();
            Assert.StartsWith(ReadCatch, afterTry, StringComparison.Ordinal);
            var catchBodyEnd = afterTry.IndexOf('}', StringComparison.Ordinal);
            Assert.True(catchBodyEnd >= 0, $"{provider}: the read's catch block does not close.");
            Assert.Contains(
                "failObservation = UnreadableValueObservation(colName, expectedVal, ex);",
                afterTry.Substring(0, catchBodyEnd),
                StringComparison.Ordinal);

            // The mismatch observation is built after the comparison, outside that try.
            var mismatchCall = stretch.IndexOf("ColumnMismatchObservation(", StringComparison.Ordinal);
            Assert.True(mismatchCall > tryEnd, $"{provider}: ColumnMismatchObservation must be called after the read's try.");
        }
    }

    [Fact]
    public void ReadToComparisonStatements_BuildTheColumnMismatchObservationThroughOneCall()
    {
        // The mismatch observation is built by ONE call to a private static method of the same name
        // in every helper, given the raw value and the type name, so a provider can add
        // type-dependent information to it (the method body, which is deliberately not compared
        // here) without touching the statements above.
        const string Call = "ColumnMismatchObservation(colName, expectedVal, actualVal, rawVal, typeName)";
        foreach (var (provider, helper, _) in s_providers)
        {
            var stretch = ReadStretch(helper, provider);

            Assert.Single(System.Text.RegularExpressions.Regex.Matches(stretch, @"\bColumnMismatchObservation\("));
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(stretch, System.Text.RegularExpressions.Regex.Escape(Call)));
            Assert.DoesNotContain("\"{\\\"column\\\":", stretch, StringComparison.Ordinal);
            Assert.Contains(
                "private static string ColumnMismatchObservation(string colName, string expectedVal, string actualVal, object? rawVal, string typeName)",
                helper,
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ReadToComparisonStatements_RefuseThroughOneRefusalCall_AfterTheReadsTry_AndBeforeTheComparison()
    {
        // One statement refuses a column whose value must never be compared as text (today: a byte
        // array in db-assert.sqlserver and db-assert.mysql). It sits after the read's try/catch and before the text
        // comparison, so it needs no change to the statements around it, and its answer is made
        // outside the read's try. The method behind it has the same name and signature in every
        // helper; only the db-assert.sqlserver and db-assert.mysql bodies refuse anything.
        const string Statement =
            "if (RefusalObservation(colName, expectedVal, rawVal, typeName) is string refusal)\n" +
            "{\n" +
            "failObservation = refusal;\n" +
            "break;\n" +
            "}";
        const string UnreadableCall = "failObservation = UnreadableValueObservation(colName, expectedVal, ex);";
        const string Comparison = "if (!string.Equals(actualVal, expectedVal, System.StringComparison.Ordinal))";
        foreach (var (provider, helper, _) in s_providers)
        {
            var stretch = ReadStretch(helper, provider);

            Assert.Single(System.Text.RegularExpressions.Regex.Matches(stretch, @"\bRefusalObservation\("));
            var squeezed = System.Text.RegularExpressions.Regex.Replace(stretch, @"[ \t]+", " ").Replace("\n ", "\n");
            Assert.Contains(Statement, squeezed, StringComparison.Ordinal);

            var readCatchCall = stretch.LastIndexOf(UnreadableCall, StringComparison.Ordinal);
            var refusal = stretch.IndexOf("RefusalObservation(", StringComparison.Ordinal);
            var comparison = stretch.IndexOf(Comparison, StringComparison.Ordinal);
            var mismatch = stretch.IndexOf("ColumnMismatchObservation(", StringComparison.Ordinal);
            Assert.True(readCatchCall >= 0 && refusal > readCatchCall, $"{provider}: the refusal must follow the read's catch.");
            Assert.True(comparison > refusal, $"{provider}: the refusal must come before the text comparison.");
            Assert.True(mismatch > refusal, $"{provider}: the refusal must come before the mismatch observation.");

            Assert.Contains(
                "private static string? RefusalObservation(string colName, string expectedVal, object? rawVal, string typeName)",
                helper,
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OnlyTheSqlServerAndMysqlHelpers_RefuseAnything()
    {
        const string Declaration = "private static string? RefusalObservation(string colName, string expectedVal, object? rawVal, string typeName)";
        foreach (var (provider, helper, _) in s_providers)
        {
            var body = Slice(helper, Declaration, "\n    }\n", provider);
            var squeezed = System.Text.RegularExpressions.Regex.Replace(body, @"\s+", " ");
            if (provider == "sqlserver" || provider == "mysql")
            {
                Assert.Contains("rawVal is byte[]", squeezed, StringComparison.Ordinal);
                Assert.Contains("binaryColumn", squeezed, StringComparison.Ordinal);
            }
            else
            {
                Assert.Equal(Declaration + " { return null; }", squeezed.Replace("{ return null; } ", "{ return null; }").TrimEnd());
            }
        }
    }

    [Fact]
    public void NoHelper_TurnsAReadExceptionIntoTheTextNull()
    {
        foreach (var (provider, helper, _) in s_providers)
        {
            Assert.False(
                helper.Contains("rawVal = null;", StringComparison.Ordinal),
                $"{provider}: the helper must not turn a read exception into compared text ('rawVal = null;').");
        }
    }
}
