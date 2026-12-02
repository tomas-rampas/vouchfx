// Runs the rendering, mismatch and refusal code that db-assert.sqlserver EMITS, without a server.
//
// The emitted helper class is assembled and compiled exactly as the engine does it (provider.Emit,
// CsxAssembler, Roslyn), with a probe block in place of the step block. The probe calls the helper's
// private RenderValue, ColumnMismatchObservation and RefusalObservation by reflection, on a value and a
// driver type name the test supplies. So what is tested is the emitted code itself, not a copy of it,
// and the culture and time zone the test sets are the ones the code runs under.
using System.Globalization;
using Vouchfx.Engine.Abstractions;
using Vouchfx.Engine.Compilation;
using Vouchfx.Sdk;
using Vouchfx.Steps.DbAssert.SqlServer;
using Xunit;

namespace Vouchfx.Steps.DbAssert.SqlServer.Tests;

/// <summary>What the emitted helper makes of one value: its compared text, the column-mismatch observation, and the refusal.</summary>
internal sealed record HelperEvaluation(string Actual, string Mismatch, string? Refusal);

internal static class SqlServerHelperProbe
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

    private static readonly IReadOnlyList<string> s_additionalRefs = new[]
    {
        typeof(Microsoft.Data.SqlClient.SqlConnection).Assembly.Location,
        typeof(System.Text.Json.JsonSerializer).Assembly.Location,
        typeof(CultureInfo).Assembly.Location,
        typeof(System.Text.RegularExpressions.Regex).Assembly.Location,
    };

    private const string ProbeBlock = """
        {
            var __flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            var __helper = typeof(DbAssertSqlServer_Helpers);
            var __render = __helper.GetMethod("RenderValue", __flags)!;
            var __mismatch = __helper.GetMethod("ColumnMismatchObservation", __flags)!;
            var __refusal = __helper.GetMethod("RefusalObservation", __flags)!;
            var __calls = (System.Collections.Generic.List<object?[]>)Vars["calls"]!;
            var __results = new System.Collections.Generic.List<string?[]>();
            foreach (var __call in __calls)
            {
                var __raw = __call[0];
                var __typeName = (string)__call[1]!;
                var __expected = (string)__call[2]!;
                var __actual = (string)__render.Invoke(null, new object?[] { __raw, __typeName })!;
                var __mismatchObservation = (string)__mismatch.Invoke(
                    null, new object?[] { "v", __expected, __actual, __raw, __typeName })!;
                var __refusalObservation = (string?)__refusal.Invoke(
                    null, new object?[] { "v", __expected, __raw, __typeName });
                __results.Add(new string?[] { __actual, __mismatchObservation, __refusalObservation });
            }
            Vars["results"] = __results;
        }
        """;

    private static readonly Lazy<CompiledScript> s_compiled = new(Compile);

    private static CompiledScript Compile() => CompileHelperProbe(ProbeBlock);

    /// <summary>Compiles the emitted helper with <paramref name="probeBlock"/> in place of the step block.</summary>
    public static CompiledScript CompileHelperProbe(string probeBlock)
    {
        const string stepId = "probe";
        var model = new DbAssertSqlServerModel(
            Target: "probe-db",
            Query: "select 1",
            Parameters: null,
            Expect: new SqlServerExpectation(RowCount: 1, Row: null));
        var emitted = new DbAssertSqlServerProvider().Emit(model, new ProbeCompileContext());
        var probe = new CsxFragment(emitted.RequiredUsings, emitted.RequiredHelpers, probeBlock);
        var assembled = CsxAssembler.Assemble(new[] { (stepId, probe) });
        return RoslynScriptCompiler.CompileOnce(assembled.CsxSource, additionalReferencePaths: s_additionalRefs);
    }

    /// <summary>
    /// Runs the emitted helper on each (value, driver type name, expected text) under the CURRENT
    /// culture and time zone of the caller, and returns what it made of each.
    /// </summary>
    public static async Task<IReadOnlyList<HelperEvaluation>> EvaluateAsync(
        IReadOnlyList<(object? Value, string TypeName, string Expected)> inputs)
    {
        var calls = inputs.Select(i => new object?[] { i.Value, i.TypeName, i.Expected }).ToList();
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal) { ["calls"] = calls };
        await RoslynScriptCompiler.RunIsolatedAsync(s_compiled.Value, new ScriptGlobalVariables(vars));
        var results = Assert.IsType<List<string?[]>>(vars["results"]);
        return results.Select(r => new HelperEvaluation(r[0]!, r[1]!, r[2])).ToList();
    }

    /// <summary>The single-value form of the list overload.</summary>
    public static async Task<HelperEvaluation> EvaluateAsync(object? value, string typeName, string expected = "\u0001 matches nothing") =>
        (await EvaluateAsync(new[] { (value, typeName, expected) }))[0];

    /// <summary>Runs <paramref name="body"/> with <see cref="CultureInfo.CurrentCulture"/> set to <paramref name="culture"/>, then restores it.</summary>
    public static async Task<T> UnderCultureAsync<T>(CultureInfo culture, Func<Task<T>> body)
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = culture;
            return await body();
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    /// <summary>
    /// A culture built to differ from the invariant culture in everything a careless renderer could
    /// pick up: decimal separator <c>,</c>, group separator <c>.</c>, negative sign U+2212, date
    /// separator <c>.</c>, non-default AM/PM designators, and a calendar that is not Gregorian (it is
    /// cloned from th-TH, whose calendar is the Thai Buddhist one, so a year is written 2567).
    /// </summary>
    public static CultureInfo SyntheticCulture()
    {
        var culture = (CultureInfo)CultureInfo.GetCultureInfo("th-TH").Clone();
        var numbers = culture.NumberFormat;
        numbers.NumberDecimalSeparator = ",";
        numbers.NumberGroupSeparator = ".";
        numbers.CurrencyDecimalSeparator = ",";
        numbers.CurrencyGroupSeparator = ".";
        numbers.PercentDecimalSeparator = ",";
        numbers.PercentGroupSeparator = ".";
        numbers.NegativeSign = "−";
        var dates = culture.DateTimeFormat;
        dates.DateSeparator = ".";
        dates.AMDesignator = "vorm.";
        dates.PMDesignator = "nachm.";
        dates.LongTimePattern = "h:mm:ss tt";
        dates.TimeSeparator = ".";
        return culture;
    }
}

/// <summary>
/// One serial collection for the tests that change process-wide state (the current culture, the TZ
/// environment variable), so they cannot interleave with each other.
/// </summary>
[CollectionDefinition(Name)]
public sealed class SqlServerPinCollectionDefinition
{
    public const string Name = "db-assert-sqlserver-pins";
}
