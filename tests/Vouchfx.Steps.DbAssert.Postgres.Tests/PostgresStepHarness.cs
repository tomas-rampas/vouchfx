// Shared harness for the Npgsql behaviour-pin tests of db-assert.postgres.
//
// Runs the REAL emitted step: provider.Emit -> CsxAssembler -> Roslyn (compile once) ->
// RunIsolatedAsync, exactly as the existing provider tests do. The connection string is staged
// in Vars at run time, so one compilation serves every row of a matrix; an expect.row value of
// the form "{name}" is resolved from Vars by the emitted Substitute_Helpers, so one compilation
// also serves every candidate expectation for the same query.
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Npgsql;
using Vouchfx.Engine.Abstractions;
using Vouchfx.Engine.Abstractions.Retry;
using Vouchfx.Engine.Compilation;
using Vouchfx.Sdk;
using Vouchfx.Steps.DbAssert.Postgres;
using Xunit;

namespace Vouchfx.Steps.DbAssert.Postgres.Tests;

/// <summary>A compiled <c>db-assert.postgres</c> step that can be run many times.</summary>
internal sealed class CompiledPostgresStep
{
    private readonly CompiledScript _compiled;
    private readonly string _stepId;

    internal CompiledPostgresStep(CompiledScript compiled, string stepId, string connectionKey)
    {
        _compiled = compiled;
        _stepId = stepId;
        ConnectionKey = connectionKey;
    }

    /// <summary>The <c>Vars</c> key the emitted step reads its connection string from.</summary>
    public string ConnectionKey { get; }

    /// <summary>Runs the compiled step once with the supplied connection string and extra variables.</summary>
    public async Task<StepOutcome> RunAsync(
        string connectionString,
        IReadOnlyDictionary<string, string>? variables = null) =>
        (await RunWithAttemptsAsync(connectionString, variables)).Outcome;

    /// <summary>
    /// As <see cref="RunAsync"/>, also returning the attempt records a RETRY step leaves under
    /// <c>VarKeys.Attempts</c> (the records each <c>step-attempt</c> event is built from; empty for
    /// an IMMEDIATE step).
    /// </summary>
    public async Task<(StepOutcome Outcome, IReadOnlyList<AttemptRecord> Attempts)> RunWithAttemptsAsync(
        string connectionString,
        IReadOnlyDictionary<string, string>? variables = null)
    {
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [ConnectionKey] = connectionString,
        };
        if (variables is not null)
        {
            foreach (var pair in variables)
            {
                vars[pair.Key] = pair.Value;
            }
        }

        await RoslynScriptCompiler.RunIsolatedAsync(_compiled, new ScriptGlobalVariables(vars));

        var safeId = CsxFragment.SanitiseId(_stepId);
        var outcomeKey = VarKeys.Outcome(safeId);
        Assert.True(vars.ContainsKey(outcomeKey), $"Vars must contain the outcome key '{outcomeKey}'.");
        var outcome = Assert.IsType<StepOutcome>(vars[outcomeKey]);
        IReadOnlyList<AttemptRecord> attempts =
            vars.TryGetValue(VarKeys.Attempts(safeId), out var recorded) && recorded is List<AttemptRecord> list
                ? list
                : Array.Empty<AttemptRecord>();
        return (outcome, attempts);
    }
}

internal static class PostgresStepHarness
{
    private const string Target = "pin-db";

    private sealed class PinCompileContext : ICompileContext
    {
        public PinCompileContext(string stepId) => StepId = stepId;

        public string SuiteDirectory => Directory.GetCurrentDirectory();

        public string StepId { get; }

        public string SuiteNamespace => "Generated";

        public IReadOnlyDictionary<string, string> Captures { get; } =
            new Dictionary<string, string>(StringComparer.Ordinal);

        public IReadOnlyDictionary<string, CaptureExpr> CaptureExprs { get; } =
            new Dictionary<string, CaptureExpr>(StringComparer.Ordinal);
    }

    /// <summary>Compile-time references the emitted helper needs; never loaded into the collectible context.</summary>
    private static readonly IReadOnlyList<string> s_additionalRefs = new[]
    {
        typeof(Npgsql.NpgsqlConnection).Assembly.Location,
        typeof(System.Text.Json.JsonSerializer).Assembly.Location,
        typeof(System.Globalization.CultureInfo).Assembly.Location,
        typeof(System.Text.RegularExpressions.Regex).Assembly.Location,
    };

    /// <summary>Compiles a step that runs <paramref name="query"/> and asserts the given row and/or row count.</summary>
    public static CompiledPostgresStep Compile(
        string stepId,
        string query,
        IReadOnlyDictionary<string, string>? expectRow,
        int? expectRowCount = null)
    {
        var model = new DbAssertPostgresModel(
            Target: Target,
            Query: query,
            Parameters: null,
            Expect: new PostgresExpectation(RowCount: expectRowCount, Row: expectRow));

        var fragment = new DbAssertPostgresProvider().Emit(model, new PinCompileContext(stepId));
        var assembled = CsxAssembler.Assemble(new[] { (stepId, fragment) });
        var compiled = RoslynScriptCompiler.CompileOnce(
            assembled.CsxSource, additionalReferencePaths: s_additionalRefs);
        return new CompiledPostgresStep(compiled, stepId, VarKeys.Connection(Target));
    }

    /// <summary>
    /// Compiles a step whose single expectation is <c>column = "{expected}"</c>, so that the
    /// candidate text is supplied per run through <c>Vars["expected"]</c>.
    /// </summary>
    public static CompiledPostgresStep CompileSingleColumn(string stepId, string query, string column) =>
        Compile(
            stepId,
            query,
            new Dictionary<string, string>(StringComparer.Ordinal) { [column] = "{expected}" });

    /// <summary>
    /// Asserts a Fail whose observation is the unreadable-value shape
    /// <c>{"unreadableValue":{"column","expected","exceptionType"}}</c> for the given column.
    /// </summary>
    public static void AssertUnreadableValue(StepOutcome outcome, string column, string expected, Type exceptionType)
    {
        Assert.True(
            outcome.Verdict == Verdict.Fail,
            $"An unreadable value must fail; observed {outcome.Verdict}: {outcome.Observation}");
        using var document = JsonDocument.Parse(outcome.Observation!);
        var root = document.RootElement;
        Assert.False(root.TryGetProperty("actual", out _), "An unreadable value has no compared text.");
        var unreadable = root.GetProperty("unreadableValue");
        Assert.Equal(column, unreadable.GetProperty("column").GetString());
        Assert.Equal(expected, unreadable.GetProperty("expected").GetString());
        Assert.Equal(exceptionType.FullName, unreadable.GetProperty("exceptionType").GetString());
    }

    /// <summary>
    /// Compiles a step like <see cref="Compile"/> but under <c>verifyMode: RETRY</c>: the real
    /// <see cref="CsxAssembler"/> wraps it in <c>RetryRunner.PollAsync</c> with the given budget.
    /// </summary>
    public static CompiledPostgresStep CompileRetry(
        string stepId,
        string query,
        IReadOnlyDictionary<string, string>? expectRow,
        int timeoutMs,
        int pollIntervalMs)
    {
        var model = new DbAssertPostgresModel(
            Target: Target,
            Query: query,
            Parameters: null,
            Expect: new PostgresExpectation(RowCount: null, Row: expectRow));

        var fragment = new DbAssertPostgresProvider().Emit(model, new PinCompileContext(stepId));
        var assembled = CsxAssembler.Assemble(new[]
        {
            new StepCompilePlan(stepId, fragment, Retry: true, TimeoutMs: timeoutMs, PollIntervalMs: pollIntervalMs),
        });
        var compiled = RoslynScriptCompiler.CompileOnce(
            assembled.CsxSource, additionalReferencePaths: s_additionalRefs);
        return new CompiledPostgresStep(compiled, stepId, VarKeys.Connection(Target));
    }

    /// <summary>
    /// Compiles the emitted helper class with <paramref name="probeBlock"/> as the only block, so a
    /// test can call the helper's private members synchronously (by reflection) from the script body.
    /// </summary>
    public static CompiledScript CompileHelperProbe(string probeBlock)
    {
        const string stepId = "probe";
        var model = new DbAssertPostgresModel(
            Target: Target,
            Query: "select 1",
            Parameters: null,
            Expect: new PostgresExpectation(RowCount: 1, Row: null));
        var emitted = new DbAssertPostgresProvider().Emit(model, new PinCompileContext(stepId));
        var probe = new CsxFragment(emitted.RequiredUsings, emitted.RequiredHelpers, probeBlock);
        var assembled = CsxAssembler.Assemble(new[] { (stepId, probe) });
        return RoslynScriptCompiler.CompileOnce(
            assembled.CsxSource, additionalReferencePaths: s_additionalRefs);
    }

    /// <summary>Reads the <c>actual</c> text out of a column-mismatch observation.</summary>
    public static string ActualOf(StepOutcome outcome)
    {
        Assert.Equal(Verdict.Fail, outcome.Verdict);
        using var document = JsonDocument.Parse(outcome.Observation!);
        return document.RootElement.GetProperty("actual").GetString()!;
    }

    private static readonly ConcurrentDictionary<string, CompiledPostgresStep> s_compiled =
        new(StringComparer.Ordinal);

    /// <summary>The single-column "{expected}" step for a rendering case, compiled once per process.</summary>
    public static CompiledPostgresStep CompiledFor(RenderCase renderCase) => CompiledForQuery(renderCase.Sql);

    /// <summary>The "{expected}" step for <paramref name="column"/> of <paramref name="sql"/>, compiled once per process.</summary>
    public static CompiledPostgresStep CompiledForQuery(string sql, string column = "v") =>
        s_compiled.GetOrAdd(column + "|" + sql, _ => CompileSingleColumn("pin", sql, column));

    /// <summary>
    /// What the step compares for <paramref name="renderCase"/>: runs it with an expectation that
    /// cannot match and reads the <c>actual</c> text out of the failure observation.
    /// </summary>
    public static Task<string> RenderedAsync(RenderCase renderCase, string connectionString) =>
        RenderedAsync(renderCase.Sql, connectionString);

    /// <summary>As <see cref="RenderedAsync(RenderCase, string)"/>, for a query that is not a matrix row.</summary>
    public static async Task<string> RenderedAsync(string sql, string connectionString)
    {
        var outcome = await CompiledForQuery(sql).RunAsync(
            connectionString,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["expected"] = "\u0001 matches nothing" });
        return ActualOf(outcome);
    }

    /// <summary>Runs <paramref name="body"/> with <see cref="CultureInfo.CurrentCulture"/> set, then restores it.</summary>
    public static Task<T> UnderCultureAsync<T>(string cultureName, Func<Task<T>> body) =>
        UnderCultureAsync(CultureInfo.GetCultureInfo(cultureName), body);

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
    /// Normalises the narrow no-break space ICU puts before the AM/PM designator (U+202F, ICU 72 and
    /// later) to an ordinary space, so one literal serves every platform. The step itself does NOT
    /// normalise: on ICU 72+ an expectation written with an ordinary space does not match. Only
    /// U+202F is replaced: no pinned literal needs U+00A0.
    /// </summary>
    public static string NormaliseSpaces(string text) => text.Replace('\u202f', ' ');

    /// <summary>
    /// A culture built to differ from the invariant culture in everything a careless renderer could
    /// pick up: decimal separator <c>,</c>, group separator <c>.</c>, negative sign U+2212, date
    /// separator <c>.</c>, and non-default AM/PM designators.
    /// </summary>
    public static CultureInfo SyntheticCulture()
    {
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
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

    /// <summary>
    /// The CLR type Npgsql reports for column 0 and the CLR type of the value the emitted helper's
    /// non-generic read (<c>reader[col]</c>) returns.
    /// </summary>
    public static async Task<(Type FieldType, object? Value, Exception? ReadError)> ReadClrAsync(string connectionString, string sql)
    {
        var connection = new NpgsqlConnection(connectionString);
        try
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            try
            {
                command.CommandText = sql;
                var reader = await command.ExecuteReaderAsync();
                try
                {
                    Assert.True(await reader.ReadAsync());
                    var fieldType = reader.GetFieldType(0);
                    try
                    {
                        return (fieldType, reader["v"], null);
                    }
                    catch (Exception ex) when (ex is InvalidCastException or OverflowException or FormatException)
                    {
                        return (fieldType, null, ex);
                    }
                }
                finally
                {
                    await reader.DisposeAsync();
                }
            }
            finally
            {
                await command.DisposeAsync();
            }
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    /// <summary>The name <c>GetDataTypeName(0)</c> gives for column 0 of the first row of <paramref name="sql"/>.</summary>
    public static async Task<string> DataTypeNameAsync(string connectionString, string sql)
    {
        var connection = new NpgsqlConnection(connectionString);
        try
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            try
            {
                command.CommandText = sql;
                var reader = await command.ExecuteReaderAsync();
                try
                {
                    Assert.True(await reader.ReadAsync());
                    return reader.GetDataTypeName(0);
                }
                finally
                {
                    await reader.DisposeAsync();
                }
            }
            finally
            {
                await command.DisposeAsync();
            }
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    /// <summary>
    /// The three-part pin for one rendering case under one culture: the text the step reports equals
    /// the pinned literal; that exact text makes <c>expect.row</c> pass; and the alternative
    /// spelling makes it fail, reporting the same actual text.
    /// </summary>
    public static async Task AssertRenderingAsync(RenderCase renderCase, string cultureName, string connectionString)
    {
        await UnderCultureAsync(cultureName, async () =>
        {
            var step = CompiledFor(renderCase);
            if (renderCase.ReadThrows)
            {
                // No compared text exists: "null" (SQL NULL's text) and the alternative spelling
                // both fail with the unreadable-value observation.
                foreach (var expected in new[] { "null", renderCase.Alternative })
                {
                    var unreadable = await step.RunAsync(
                        connectionString, new Dictionary<string, string>(StringComparer.Ordinal) { ["expected"] = expected });
                    AssertUnreadableValue(unreadable, "v", expected, typeof(InvalidCastException));
                }

                return 0;
            }

            var actual = await RenderedAsync(renderCase, connectionString);
            Assert.Equal(renderCase.RenderedUnder(cultureName), NormaliseSpaces(actual));

            var exact = await step.RunAsync(
                connectionString, new Dictionary<string, string>(StringComparer.Ordinal) { ["expected"] = actual });
            Assert.Equal(Verdict.Pass, exact.Verdict);
            Assert.Equal("{\"rowCount\":1}", exact.Observation);

            Assert.NotEqual(renderCase.Alternative, actual);
            var alternative = await step.RunAsync(
                connectionString,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["expected"] = renderCase.Alternative });
            Assert.Equal(actual, ActualOf(alternative));
            return 0;
        });
    }

    /// <summary>Asserts the CLR type Npgsql reports, and the value type (DBNull for SQL NULL).</summary>
    public static async Task AssertClrTypeAsync(RenderCase renderCase, string connectionString)
    {
        var (fieldType, value, error) = await ReadClrAsync(connectionString, renderCase.Sql);
        Assert.Equal(renderCase.ClrType, fieldType);
        if (renderCase.DriverTypeName != null)
        {
            Assert.Equal(renderCase.DriverTypeName, await DataTypeNameAsync(connectionString, renderCase.Sql));
        }
        if (renderCase.ReadThrows)
        {
            Assert.NotNull(error);
            Assert.IsType<InvalidCastException>(error);
            return;
        }

        Assert.Null(error);
        Assert.Equal(
            renderCase.Rendered[string.Empty] == "null" ? typeof(DBNull) : renderCase.ValueClrType ?? renderCase.ClrType,
            value!.GetType());
    }
}
