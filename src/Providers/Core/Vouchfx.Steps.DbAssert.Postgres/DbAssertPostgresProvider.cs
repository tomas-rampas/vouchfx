// Vouchfx.Steps.DbAssert.Postgres — db-assert.postgres step provider (DSL §5, §13.10).
//
// F-01 implementation: IStepProvider + IStepBinder<T> + IStepValidator<T>.
// F-02 adds: IStepCompiler<T> + IResourceContributor<T> + ICompileReferenceContributor.
//
// Substitution model (S04-B-03, H1 security fix — blast-radius containment):
//   • Parameter VALUES    — Substitute_Helpers.Resolve(Vars, …); the resolved value is
//     passed to cmd.Parameters.AddWithValue (parameterised SQL — never concatenated).
//   • Expect-row VALUES   — Substitute_Helpers.Resolve(Vars, …); compared in-memory.
//   • SQL query TEXT      — emitted as a raw template literal; inside ExecuteAsync the
//     helper calls Substitute_Helpers.ResolveIdentifier(Vars, …) in its own try so that
//     an unsafe resolved value writes Verdict.EnvironmentError for this step only (not a
//     scenario-level abort).  Each resolved value is validated against [A-Za-z0-9_.]
//     before being spliced into the query text.  This permits dynamic table/schema
//     identifiers (DSL §6.2) while blocking injection.  Untrusted or non-identifier data
//     MUST be bound through a SQL parameter instead.
//
// Schema composition invariants (§13.3.1, §13.6):
//   • SchemaFragment describes ONLY the provider's own fields (target, query,
//     parameters, expect).  The type const discriminator is injected by the
//     SchemaComposer from Kind — never from the fragment text.
//   • CsxFragment rules: RequiredUsings are bare namespace strings; RequiredHelpers
//     contains the full provider-id-prefixed static class definition; StatementBlock
//     is a C# 11 $$"""…""" block; 'using var' is illegal.
using System.Globalization;
using System.Text.Json;
using Vouchfx.Engine.Abstractions;
using Vouchfx.Sdk;
using YamlDotNet.RepresentationModel;

// SubstituteHelper.Source is sourced from Vouchfx.Sdk (S04-B-03).

namespace Vouchfx.Steps.DbAssert.Postgres;

/// <summary>
/// Core provider for the <c>db-assert.postgres</c> step kind (DSL §5).
/// Executes a parameterised SQL query against a declared Postgres dependency
/// and asserts on the row count and/or individual column values.
/// </summary>
/// <remarks>
/// <para>
/// The <see cref="SchemaFragment"/> describes the provider's own fields only.
/// The engine's <c>SchemaComposer</c> assembles the unified schema by injecting
/// a <c>const</c>-keyed <c>if</c>/<c>then</c> discriminator derived from
/// <see cref="Kind"/> — the fragment text never repeats that discriminator (§13.6).
/// </para>
/// <para>
/// The <see cref="Emit"/> method produces a <see cref="CsxFragment"/> whose emitted
/// CSX executes a parameterised Npgsql query, evaluates row-count and/or column-value
/// expectations, and writes a typed <see cref="StepOutcome"/> into <c>Vars</c> for
/// the runner to read after execution (§13.3.1).  The SQL query text is emitted as a
/// raw template literal; the helper resolves <c>{placeholder}</c> substitution inside
/// its own <c>try</c> (via <c>Substitute_Helpers.ResolveIdentifier</c>), limiting the
/// blast radius of an unsafe resolved value to a step-scoped
/// <see cref="Verdict.EnvironmentError"/> rather than a scenario-level abort.
/// Parameter values and expect-row values support arbitrary substitution (via
/// <c>Substitute_Helpers.Resolve</c>) because parameters are bound via
/// <c>AddWithValue</c> (never concatenated into SQL) and expect values are compared
/// in-memory only.
/// </para>
/// </remarks>
[StepProvider]
public sealed class DbAssertPostgresProvider
    : IStepProvider,
      IStepBinder<DbAssertPostgresModel>,
      IStepValidator<DbAssertPostgresModel>,
      IStepCompiler<DbAssertPostgresModel>,
      IResourceContributor<DbAssertPostgresModel>,
      ICompileReferenceContributor,
      IStepDiffRenderer
{
    // ── IStepProvider ─────────────────────────────────────────────────────────

    /// <inheritdoc />
    public StepKindId Kind { get; } = new StepKindId("db-assert", "postgres");

    /// <inheritdoc />
    public ProviderMetadata Metadata { get; } = new ProviderMetadata(
        Version: "1.0.0",
        MinEngineVersion: "1.0.0",
        License: "Apache-2.0",
        Authors: new[] { "vouchfx-contributors" });

    // ── IStepBinder<DbAssertPostgresModel> ────────────────────────────────────

    /// <summary>
    /// Gets the JSON Schema fragment that describes the <c>db-assert.postgres</c>
    /// provider's own fields.
    /// </summary>
    /// <remarks>
    /// The fragment does NOT include the <c>type</c> const discriminator — the
    /// <c>SchemaComposer</c> derives that from <see cref="Kind"/> and injects it
    /// as an <c>if</c>/<c>then</c> clause (§13.6).
    /// </remarks>
    public JsonSchemaFragment SchemaFragment { get; } = new JsonSchemaFragment(
        """
        {
          "description": "Runs a parameterised SQL query against a Postgres dependency and asserts on the returned row count and/or first row's column values.",
          "type": "object",
          "required": ["target", "query", "expect"],
          "properties": {
            "target": {
              "description": "Logical name of the postgres dependency to query, as declared under environment.dependencies.",
              "type": "string",
              "minLength": 1
            },
            "query": {
              "description": "The SQL query to execute.  May be a multi-line literal.",
              "type": "string",
              "minLength": 1
            },
            "parameters": {
              "description": "Optional map of SQL parameter names (without leading '@') to their values, passed as text - a bare numeric or boolean scalar is read as its literal text.",
              "type": "object",
              "additionalProperties": { "type": ["string", "integer", "number", "boolean"] }
            },
            "expect": {
              "description": "Assertion block declaring the expected query outcome.  At least one of rowCount or row must be specified.",
              "type": "object",
              "anyOf": [
                { "required": ["rowCount"] },
                { "required": ["row"] }
              ],
              "properties": {
                "rowCount": {
                  "description": "Expected number of rows returned by the query. When written as a string it must be all digits (e.g. \"1\"); a non-digit string is always a mistake, since the value is never {placeholder}-substituted.",
                  "type": ["integer", "string"],
                  "pattern": "^[0-9]+$"
                },
                "row": {
                  "description": "Map of column name to expected value, compared as text against the first row - a bare numeric or boolean scalar is read as its literal text.",
                  "type": "object",
                  "additionalProperties": { "type": ["string", "integer", "number", "boolean"] }
                }
              },
              "additionalProperties": false
            }
          }
        }
        """);

    /// <inheritdoc />
    public DbAssertPostgresModel Bind(YamlNode node, IBindingContext ctx)
    {
        if (node is not YamlMappingNode mapping)
        {
            return new DbAssertPostgresModel(
                Target: string.Empty,
                Query: string.Empty,
                Parameters: null,
                Expect: new PostgresExpectation(RowCount: null, Row: null));
        }

        var target = GetScalar(mapping, "target");
        var query = GetScalar(mapping, "query");

        IReadOnlyDictionary<string, string>? parameters = null;
        if (mapping.Children.TryGetValue(new YamlScalarNode("parameters"), out var paramsNode)
            && paramsNode is YamlMappingNode paramsMap)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (k, v) in paramsMap.Children)
            {
                if (k is YamlScalarNode ks && v is YamlScalarNode vs)
                    dict[ks.Value ?? string.Empty] = vs.Value ?? string.Empty;
            }
            parameters = dict;
        }

        int? rowCount = null;
        IReadOnlyDictionary<string, string>? row = null;

        if (mapping.Children.TryGetValue(new YamlScalarNode("expect"), out var expectNode)
            && expectNode is YamlMappingNode expectMap)
        {
            if (expectMap.Children.TryGetValue(new YamlScalarNode("rowCount"), out var rowCountNode)
                && rowCountNode is YamlScalarNode rowCountScalar
                && int.TryParse(rowCountScalar.Value, out var parsedRowCount))
            {
                rowCount = parsedRowCount;
            }

            if (expectMap.Children.TryGetValue(new YamlScalarNode("row"), out var rowNode)
                && rowNode is YamlMappingNode rowMap)
            {
                var rowDict = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (k, v) in rowMap.Children)
                {
                    if (k is YamlScalarNode ks && v is YamlScalarNode vs)
                        rowDict[ks.Value ?? string.Empty] = vs.Value ?? string.Empty;
                }
                row = rowDict;
            }
        }

        return new DbAssertPostgresModel(
            Target: target,
            Query: query,
            Parameters: parameters,
            Expect: new PostgresExpectation(RowCount: rowCount, Row: row));
    }

    // ── IStepValidator<DbAssertPostgresModel> ─────────────────────────────────

    /// <inheritdoc />
    public ValidationResult Validate(DbAssertPostgresModel model, IProjectContext ctx)
    {
        var errors = new List<string>();

        // (a) target must not be empty.
        if (string.IsNullOrWhiteSpace(model.Target))
            errors.Add("db-assert.postgres: 'target' must not be empty.");

        // (b) query must not be empty.
        if (string.IsNullOrWhiteSpace(model.Query))
            errors.Add("db-assert.postgres: 'query' must not be empty.");

        // (c) expect must declare at least one assertion.
        if (model.Expect.RowCount is null
            && (model.Expect.Row is null || model.Expect.Row.Count == 0))
        {
            errors.Add(
                "db-assert.postgres: 'expect' must specify rowCount and/or row.");
        }

        // (d) dependency reconciliation: target must name a declared postgres dependency.
        if (!string.IsNullOrWhiteSpace(model.Target))
        {
            if (!ctx.DeclaredDependencies.TryGetValue(model.Target, out var depType))
            {
                errors.Add(
                    $"db-assert.postgres: 'target' '{model.Target}' is not a " +
                    "postgres dependency declared in environment.dependencies.");
            }
            else if (!string.Equals(depType, "postgres", StringComparison.Ordinal))
            {
                errors.Add(
                    $"db-assert.postgres: 'target' '{model.Target}' is not a " +
                    "postgres dependency declared in environment.dependencies.");
            }
        }

        return errors.Count == 0
            ? ValidationResult.Success
            : ValidationResult.Failure(errors.ToArray());
    }

    // ── CsxFragment components ────────────────────────────────────────────────

    /// <summary>
    /// Required namespaces for the emitted step block.  Bare strings only (§13.3.1).
    /// </summary>
    private static readonly IReadOnlyList<string> s_usings =
        new[]
        {
            "System",
            "System.Collections.Generic",
            "System.Diagnostics",
            "System.Threading.Tasks",
            "Npgsql",
            "Vouchfx.Engine.Abstractions",
        };

    /// <summary>
    /// Full source of the provider-id-prefixed helper class (§13.3.1).
    /// <para>
    /// The class name begins with <c>DbAssertPostgres_</c> to prevent collisions when
    /// multiple providers contribute helpers to the same Roslyn submission.
    /// All types are fully-qualified so the helper compiles independently of
    /// the spliced <c>using</c> ordering.  <c>using var</c> is absent — explicit
    /// <c>.Dispose()</c> calls in <c>finally</c> blocks are used throughout.
    /// </para>
    /// <para>
    /// The helper must be byte-identical across every instance of the same
    /// provider within a suite (§13.3.1 dedup rule); it contains no
    /// per-step interpolation.
    /// </para>
    /// </summary>
    private static readonly IReadOnlyList<string> s_helpers = new[]
    {
        "static class DbAssertPostgres_Helpers\n" +
        "{\n" +
        "    /// <summary>\n" +
        "    /// Executes a parameterised SQL query via Npgsql, evaluates the\n" +
        "    /// row-count and/or column-value expectations, and writes a typed\n" +
        "    /// StepOutcome into Vars.\n" +
        "    /// Missing connection string = EnvironmentError (§12.1).\n" +
        "    /// Row-count or column mismatch = Fail.\n" +
        "    /// An expect.row column the result does not have, a value the driver\n" +
        "    /// cannot read, or no row returned while expect.row is declared = Fail;\n" +
        "    /// none of these is ever compared as text.\n" +
        "    /// Successful assertion = Pass.\n" +
        "    /// </summary>\n" +
        "    public static async System.Threading.Tasks.Task ExecuteAsync(\n" +
        "        System.Collections.Generic.IDictionary<string, object?> vars,\n" +
        "        string outcomeKey,\n" +
        "        string connKey,\n" +
        "        string query,\n" +
        "        string[] paramNames,\n" +
        "        string[] paramValues,\n" +
        "        int? expectedRowCount,\n" +
        "        string[] expectColumns,\n" +
        "        string[] expectValues,\n" +
        "        System.Threading.CancellationToken ct,\n" +
        "        bool budgetGoverned)\n" +
        "    {\n" +
        "        var sw = System.Diagnostics.Stopwatch.StartNew();\n" +
        "        Vouchfx.Engine.Abstractions.Verdict verdict;\n" +
        "        string observation;\n" +
        "        // Read the connection string staged by the orchestrator (VarKeys.Connection pattern).\n" +
        "        // A null or empty string means the dependency was not discovered → EnvironmentError (§12.1).\n" +
        "        var connStr = vars.TryGetValue(connKey, out var c) && c is string s ? s : null;\n" +
        "        if (string.IsNullOrEmpty(connStr))\n" +
        "        {\n" +
        "            sw.Stop();\n" +
        "            vars[outcomeKey] = new Vouchfx.Engine.Abstractions.StepOutcome(\n" +
        "                Vouchfx.Engine.Abstractions.Verdict.EnvironmentError,\n" +
        "                sw.ElapsedMilliseconds,\n" +
        "                \"{\\\"error\\\":\" + System.Text.Json.JsonSerializer.Serialize(\"connection string not found for key '\" + connKey + \"'\") + \"}\" );\n" +
        "            return;\n" +
        "        }\n" +
        "        // H1 security fix (blast-radius containment): resolve the query template INSIDE\n" +
        "        // its own try so an unsafe resolved value (non-identifier) writes EnvironmentError\n" +
        "        // for THIS step only and returns normally — subsequent steps still run.\n" +
        "        // Callers MUST NOT invoke ResolveIdentifier outside a try; exceptions must map to\n" +
        "        // their error verdict (this is the canonical pattern for db-assert.postgres).\n" +
        "        string resolvedQuery;\n" +
        "        try\n" +
        "        {\n" +
        "            resolvedQuery = Substitute_Helpers.ResolveIdentifier(vars, query);\n" +
        "        }\n" +
        "        catch (System.Exception ex)\n" +
        "        {\n" +
        "            sw.Stop();\n" +
        "            vars[outcomeKey] = new Vouchfx.Engine.Abstractions.StepOutcome(\n" +
        "                Vouchfx.Engine.Abstractions.Verdict.EnvironmentError,\n" +
        "                sw.ElapsedMilliseconds,\n" +
        "                \"{\\\"error\\\":\" + System.Text.Json.JsonSerializer.Serialize(RedactCredentials(connStr ?? string.Empty, ex.Message)) + \"}\");\n" +
        "            return;\n" +
        "        }\n" +
        "        Npgsql.NpgsqlConnection? conn = null;\n" +
        "        try\n" +
        "        {\n" +
        "            conn = new Npgsql.NpgsqlConnection(connStr);\n" +
        "            await conn.OpenAsync(ct).ConfigureAwait(false);\n" +
        "            var cmd = conn.CreateCommand();\n" +
        "            try\n" +
        "            {\n" +
        "                // When the step budget governs, lift the ADO default 30-second\n" +
        "                // CommandTimeout (0 = infinite) so the step token is the sole\n" +
        "                // bound and a budget longer than 30s is honoured (#232).\n" +
        "                cmd.CommandTimeout = budgetGoverned ? 0 : 30;\n" +
        "                cmd.CommandText = resolvedQuery;\n" +
        "                for (int i = 0; i < paramNames.Length; i++)\n" +
        "                {\n" +
        "                    cmd.Parameters.AddWithValue(paramNames[i], (object)paramValues[i]);\n" +
        "                }\n" +
        "                var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);\n" +
        "                try\n" +
        "                {\n" +
        "                    int actualRowCount = 0;\n" +
        "                    string? failObservation = null;\n" +
        "                    bool firstRow = true;\n" +
        "                    while (await reader.ReadAsync(ct).ConfigureAwait(false))\n" +
        "                    {\n" +
        "                        actualRowCount++;\n" +
        "                        // Evaluate column expectations against the first row only.\n" +
        "                        if (firstRow && expectColumns.Length > 0 && failObservation is null)\n" +
        "                        {\n" +
        "                            for (int ci = 0; ci < expectColumns.Length; ci++)\n" +
        "                            {\n" +
        "                                var colName = expectColumns[ci];\n" +
        "                                var expectedVal = expectValues[ci];\n" +
        "                                // The driver's own lookup decides whether the column exists\n" +
        "                                // (reader[name] is GetValue(GetOrdinal(name))); only the name it\n" +
        "                                // reports absent is a missing column.\n" +
        "                                int ordinal;\n" +
        "                                try\n" +
        "                                {\n" +
        "                                    ordinal = reader.GetOrdinal(colName);\n" +
        "                                }\n" +
        "                                catch (System.IndexOutOfRangeException)\n" +
        "                                {\n" +
        "                                    var resultColumns = new string[reader.FieldCount];\n" +
        "                                    for (int fi = 0; fi < resultColumns.Length; fi++)\n" +
        "                                    {\n" +
        "                                        resultColumns[fi] = reader.GetName(fi);\n" +
        "                                    }\n" +
        "                                    failObservation =\n" +
        "                                        \"{\\\"missingColumn\\\":{\\\"column\\\":\" + System.Text.Json.JsonSerializer.Serialize(colName) +\n" +
        "                                        \",\\\"expected\\\":\" + System.Text.Json.JsonSerializer.Serialize(expectedVal) +\n" +
        "                                        \",\\\"resultColumns\\\":\" + System.Text.Json.JsonSerializer.Serialize(resultColumns) + \"}}\";\n" +
        "                                    break;\n" +
        "                                }\n" +
        "                                catch (System.Exception ex) when (!(ex is System.OperationCanceledException))\n" +
        "                                {\n" +
        "                                    failObservation = UnreadableValueObservation(colName, expectedVal, ex);\n" +
        "                                    break;\n" +
        "                                }\n" +
        "                                // A value that cannot be read or rendered as text is a Fail; it is\n" +
        "                                // never compared as text.\n" +
        "                                object? rawVal;\n" +
        "                                string typeName;\n" +
        "                                string actualVal;\n" +
        "                                try\n" +
        "                                {\n" +
        "                                    rawVal = reader.GetValue(ordinal);\n" +
        "                                    typeName = reader.GetDataTypeName(ordinal);\n" +
        "                                    actualVal = RenderValue(rawVal, typeName);\n" +
        "                                }\n" +
        "                                catch (System.Exception ex) when (!(ex is System.OperationCanceledException))\n" +
        "                                {\n" +
        "                                    failObservation = UnreadableValueObservation(colName, expectedVal, ex);\n" +
        "                                    break;\n" +
        "                                }\n" +
        "                                // A value this provider refuses to compare as text (RefusalObservation) fails here,\n" +
        "                                // whatever the expected text.\n" +
        "                                if (RefusalObservation(colName, expectedVal, rawVal, typeName) is string refusal)\n" +
        "                                {\n" +
        "                                    failObservation = refusal;\n" +
        "                                    break;\n" +
        "                                }\n" +
        "                                if (!string.Equals(actualVal, expectedVal, System.StringComparison.Ordinal))\n" +
        "                                {\n" +
        "                                    failObservation = ColumnMismatchObservation(colName, expectedVal, actualVal, rawVal, typeName);\n" +
        "                                    break;\n" +
        "                                }\n" +
        "                            }\n" +
        "                        }\n" +
        "                        firstRow = false;\n" +
        "                    }\n" +
        "                    // expect.row with no row returned is a Fail whether or not a row count is\n" +
        "                    // expected (rowCount 0 included); it takes precedence over a row-count mismatch.\n" +
        "                    if (failObservation is null && expectColumns.Length > 0 && actualRowCount == 0)\n" +
        "                    {\n" +
        "                        failObservation =\n" +
        "                            \"{\\\"noRow\\\":{\\\"rowCount\\\":0,\\\"expectedColumns\\\":\" + System.Text.Json.JsonSerializer.Serialize(expectColumns) + \"}}\";\n" +
        "                    }\n" +
        "                    // Evaluate row-count expectation.\n" +
        "                    if (failObservation is null && expectedRowCount.HasValue && actualRowCount != expectedRowCount.Value)\n" +
        "                    {\n" +
        "                        failObservation =\n" +
        "                            \"{\\\"rowCount\\\":{\\\"expected\\\":\" + expectedRowCount.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) +\n" +
        "                            \",\\\"actual\\\":\" + actualRowCount.ToString(System.Globalization.CultureInfo.InvariantCulture) + \"}}\";\n" +
        "                    }\n" +
        "                    if (failObservation is not null)\n" +
        "                    {\n" +
        "                        verdict = Vouchfx.Engine.Abstractions.Verdict.Fail;\n" +
        "                        observation = failObservation;\n" +
        "                    }\n" +
        "                    else\n" +
        "                    {\n" +
        "                        verdict = Vouchfx.Engine.Abstractions.Verdict.Pass;\n" +
        "                        observation = \"{\\\"rowCount\\\":\" + actualRowCount.ToString(System.Globalization.CultureInfo.InvariantCulture) + \"}\";\n" +
        "                    }\n" +
        "                }\n" +
        "                finally\n" +
        "                {\n" +
        "                    reader.Dispose();  // explicit Dispose() in finally (§13.3.1).\n" +
        "                }\n" +
        "            }\n" +
        "            finally\n" +
        "            {\n" +
        "                cmd.Dispose();  // explicit Dispose() in finally (§13.3.1).\n" +
        "            }\n" +
        "        }\n" +
        "        catch (Npgsql.NpgsqlException ex)\n" +
        "        {\n" +
        "            // Npgsql-specific exception: network failure, auth error, etc. = EnvironmentError (§12.1).\n" +
        "            verdict = Vouchfx.Engine.Abstractions.Verdict.EnvironmentError;\n" +
        "            observation = \"{\\\"error\\\":\" +\n" +
        "                System.Text.Json.JsonSerializer.Serialize(RedactCredentials(connStr ?? string.Empty, ex.Message)) + \"}\";\n" +
        "        }\n" +
        "        catch (System.OperationCanceledException) when (ct.IsCancellationRequested)\n" +
        "        {\n" +
        "            // Step-token cut (#232): rethrow past this provider's own error handling so\n" +
        "            // the assembler's wrapper classifies it as Inconclusive(step-timeout) instead\n" +
        "            // of the connection/protocol EnvironmentError branch below misclassifying it.\n" +
        "            throw;\n" +
        "        }\n" +
        "        catch (System.Exception ex)\n" +
        "        {\n" +
        "            // Any other connection or protocol failure = EnvironmentError (§12.1).\n" +
        "            verdict = Vouchfx.Engine.Abstractions.Verdict.EnvironmentError;\n" +
        "            observation = \"{\\\"error\\\":\" +\n" +
        "                System.Text.Json.JsonSerializer.Serialize(RedactCredentials(connStr ?? string.Empty, ex.Message)) + \"}\";\n" +
        "        }\n" +
        "        finally\n" +
        "        {\n" +
        "            sw.Stop();\n" +
        "            conn?.Dispose();  // explicit Dispose() in finally (§13.3.1).\n" +
        "        }\n" +
        "        vars[outcomeKey] = new Vouchfx.Engine.Abstractions.StepOutcome(\n" +
        "            verdict, sw.ElapsedMilliseconds, observation);\n" +
        "    }\n" +
        "\n" +
        "    /// <summary>\n" +
        "    /// The text a value read from the result is compared as: SQL NULL is \"null\". It never\n" +
        "    /// depends on the process culture or time zone. date, time, timetz, timestamp, timestamptz\n" +
        "    /// and numeric are written as psql writes them in the ISO date style (timestamptz in UTC,\n" +
        "    /// fractional seconds only when not zero, at most six digits, no trailing zeros); every\n" +
        "    /// other value, and a value whose CLR type is not the one its type name promises, is\n" +
        "    /// formatted with the invariant culture: through IFormattable when the value has it, and\n" +
        "    /// otherwise through ToString() with the current culture set to the invariant one for that\n" +
        "    /// call alone and restored afterwards.\n" +
        "    /// </summary>\n" +
        "    private static string RenderValue(object? rawVal, string typeName)\n" +
        "    {\n" +
        "        if (rawVal is System.DBNull || rawVal is null)\n" +
        "        {\n" +
        "            return \"null\";\n" +
        "        }\n" +
        "        var invariant = System.Globalization.CultureInfo.InvariantCulture;\n" +
        "        typeName = BaseTypeName(typeName);\n" +
        "        switch (typeName)\n" +
        "        {\n" +
        "            case \"date\":\n" +
        "                if (rawVal is System.DateTime date)\n" +
        "                {\n" +
        "                    return date.ToString(\"yyyy'-'MM'-'dd\", invariant);\n" +
        "                }\n" +
        "                break;\n" +
        "            case \"time without time zone\":\n" +
        "                if (rawVal is System.TimeSpan time && time.Ticks >= 0)\n" +
        "                {\n" +
        "                    return TimeOfDayText(time.Ticks);\n" +
        "                }\n" +
        "                break;\n" +
        "            case \"time with time zone\":\n" +
        "                if (rawVal is System.DateTimeOffset timeTz)\n" +
        "                {\n" +
        "                    return TimeOfDayText(timeTz.TimeOfDay.Ticks) + OffsetText(timeTz.Offset);\n" +
        "                }\n" +
        "                break;\n" +
        "            case \"timestamp without time zone\":\n" +
        "                if (rawVal is System.DateTime timestamp)\n" +
        "                {\n" +
        "                    return DateTimeText(timestamp);\n" +
        "                }\n" +
        "                break;\n" +
        "            case \"timestamp with time zone\":\n" +
        "                if (rawVal is System.DateTime timestampTz)\n" +
        "                {\n" +
        "                    // The driver hands back the UTC instant; a Local value is converted back to it.\n" +
        "                    var utc = timestampTz.Kind == System.DateTimeKind.Local ? timestampTz.ToUniversalTime() : timestampTz;\n" +
        "                    return DateTimeText(utc) + \"+00\";\n" +
        "                }\n" +
        "                break;\n" +
        "            case \"numeric\":\n" +
        "                if (rawVal is decimal number)\n" +
        "                {\n" +
        "                    return number.ToString(invariant);\n" +
        "                }\n" +
        "                break;\n" +
        "        }\n" +
        "        var formattable = rawVal as System.IFormattable;\n" +
        "        if (formattable != null)\n" +
        "        {\n" +
        "            return formattable.ToString(null, invariant);\n" +
        "        }\n" +
        "        // A value that is not IFormattable (a range, for one) formats its parts with the current\n" +
        "        // culture inside its own ToString(), so the culture is set to the invariant one for this\n" +
        "        // call alone. No await sits between the swap and the restore, and the current culture is\n" +
        "        // scoped to the async flow.\n" +
        "        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;\n" +
        "        try\n" +
        "        {\n" +
        "            System.Globalization.CultureInfo.CurrentCulture = invariant;\n" +
        "            return rawVal.ToString() ?? \"null\";\n" +
        "        }\n" +
        "        finally\n" +
        "        {\n" +
        "            System.Globalization.CultureInfo.CurrentCulture = previousCulture;\n" +
        "        }\n" +
        "    }\n" +
        "\n" +
        "    /// <summary>\n" +
        "    /// The type name without a parenthesised modifier: the driver reports a column declared with a\n" +
        "    /// precision as <c>timestamp(3) without time zone</c> or <c>numeric(10, 2)</c>. A name without a\n" +
        "    /// modifier is returned unchanged. It never throws.\n" +
        "    /// </summary>\n" +
        "    private static string BaseTypeName(string typeName)\n" +
        "    {\n" +
        "        if (typeName == null)\n" +
        "        {\n" +
        "            return string.Empty;\n" +
        "        }\n" +
        "        var open = typeName.IndexOf('(');\n" +
        "        var close = open < 0 ? -1 : typeName.IndexOf(')', open);\n" +
        "        return close > open ? typeName.Remove(open, close - open + 1) : typeName;\n" +
        "    }\n" +
        "\n" +
        "    /// <summary>yyyy-MM-dd HH:mm:ss and the fractional seconds of <paramref name=\"value\"/>, as it stands.</summary>\n" +
        "    private static string DateTimeText(System.DateTime value)\n" +
        "    {\n" +
        "        return value.ToString(\"yyyy'-'MM'-'dd' 'HH':'mm':'ss\", System.Globalization.CultureInfo.InvariantCulture) +\n" +
        "            FractionText(value.Ticks % System.TimeSpan.TicksPerSecond);\n" +
        "    }\n" +
        "\n" +
        "    /// <summary>HH:mm:ss and the fractional seconds of a time of day given in ticks.</summary>\n" +
        "    private static string TimeOfDayText(long ticks)\n" +
        "    {\n" +
        "        var invariant = System.Globalization.CultureInfo.InvariantCulture;\n" +
        "        var hours = ticks / System.TimeSpan.TicksPerHour;\n" +
        "        var minutes = (ticks / System.TimeSpan.TicksPerMinute) % 60;\n" +
        "        var seconds = (ticks / System.TimeSpan.TicksPerSecond) % 60;\n" +
        "        return hours.ToString(\"00\", invariant) + \":\" + minutes.ToString(\"00\", invariant) + \":\" +\n" +
        "            seconds.ToString(\"00\", invariant) + FractionText(ticks % System.TimeSpan.TicksPerSecond);\n" +
        "    }\n" +
        "\n" +
        "    /// <summary>\n" +
        "    /// The fractional seconds of a sub-second tick count: empty when zero, else a full stop and\n" +
        "    /// the microseconds with trailing zeros removed (one to six digits).\n" +
        "    /// </summary>\n" +
        "    private static string FractionText(long subSecondTicks)\n" +
        "    {\n" +
        "        var microseconds = subSecondTicks / 10;\n" +
        "        if (microseconds == 0)\n" +
        "        {\n" +
        "            return string.Empty;\n" +
        "        }\n" +
        "        return \".\" + microseconds.ToString(\"000000\", System.Globalization.CultureInfo.InvariantCulture).TrimEnd('0');\n" +
        "    }\n" +
        "\n" +
        "    /// <summary>A zone offset as +HH, or +HH:MM when its minutes are not zero; the sign is always written.</summary>\n" +
        "    private static string OffsetText(System.TimeSpan offset)\n" +
        "    {\n" +
        "        var invariant = System.Globalization.CultureInfo.InvariantCulture;\n" +
        "        var magnitude = offset.Duration();\n" +
        "        var text = (offset < System.TimeSpan.Zero ? \"-\" : \"+\") + ((long)magnitude.TotalHours).ToString(\"00\", invariant);\n" +
        "        return magnitude.Minutes == 0 ? text : text + \":\" + magnitude.Minutes.ToString(\"00\", invariant);\n" +
        "    }\n" +
        "\n" +
        "    /// <summary>\n" +
        "    /// Builds the Fail observation for an expect.row column whose value does not match the\n" +
        "    /// expected text. For a non-null date, time, timetz, timestamp, timestamptz or numeric value\n" +
        "    /// whose expected text is not in the canonical form of its type, it adds a \"hint\" that\n" +
        "    /// states the form and the actual value in it. It is called outside the read's try, so it\n" +
        "    /// must never throw: a hint that cannot be worked out is left out.\n" +
        "    /// </summary>\n" +
        "    private static string ColumnMismatchObservation(string colName, string expectedVal, string actualVal, object? rawVal, string typeName)\n" +
        "    {\n" +
        "        var observation = \"{\\\"column\\\":\" + System.Text.Json.JsonSerializer.Serialize(colName) +\n" +
        "            \",\\\"expected\\\":\" + System.Text.Json.JsonSerializer.Serialize(expectedVal) +\n" +
        "            \",\\\"actual\\\":\" + System.Text.Json.JsonSerializer.Serialize(actualVal);\n" +
        "        string? hint;\n" +
        "        try\n" +
        "        {\n" +
        "            hint = CanonicalFormHint(expectedVal, actualVal, rawVal, typeName);\n" +
        "        }\n" +
        "        catch (System.Exception)\n" +
        "        {\n" +
        "            hint = null;\n" +
        "        }\n" +
        "        if (hint != null)\n" +
        "        {\n" +
        "            observation += \",\\\"hint\\\":\" + System.Text.Json.JsonSerializer.Serialize(hint);\n" +
        "        }\n" +
        "        return observation + \"}\";\n" +
        "    }\n" +
        "\n" +
        "    /// <summary>\n" +
        "    /// The hint for a mismatch whose expected text is not in the canonical form of the column's\n" +
        "    /// type, or null: for SQL NULL, for a type outside the six, when the actual text is itself\n" +
        "    /// not canonical, and when the expected text is canonical (then it is simply another value).\n" +
        "    /// </summary>\n" +
        "    private static string? CanonicalFormHint(string expectedVal, string actualVal, object? rawVal, string typeName)\n" +
        "    {\n" +
        "        if (rawVal is System.DBNull || rawVal is null)\n" +
        "        {\n" +
        "            return null;\n" +
        "        }\n" +
        "        typeName = BaseTypeName(typeName);\n" +
        "        string form;\n" +
        "        switch (typeName)\n" +
        "        {\n" +
        "            case \"date\":\n" +
        "                form = \"YYYY-MM-DD\";\n" +
        "                break;\n" +
        "            case \"time without time zone\":\n" +
        "                form = \"HH:MM:SS on a 24-hour clock, with fractional seconds only when they are not zero (one to six digits, no trailing zeros)\";\n" +
        "                break;\n" +
        "            case \"time with time zone\":\n" +
        "                form = \"HH:MM:SS on a 24-hour clock, with fractional seconds only when they are not zero, then the offset as +HH, or +HH:MM when its minutes are not zero, and no date\";\n" +
        "                break;\n" +
        "            case \"timestamp without time zone\":\n" +
        "                form = \"YYYY-MM-DD HH:MM:SS on a 24-hour clock, with fractional seconds only when they are not zero (one to six digits, no trailing zeros)\";\n" +
        "                break;\n" +
        "            case \"timestamp with time zone\":\n" +
        "                form = \"YYYY-MM-DD HH:MM:SS in UTC on a 24-hour clock, with fractional seconds only when they are not zero, then +00\";\n" +
        "                break;\n" +
        "            case \"numeric\":\n" +
        "                form = \"digits with a full stop as the decimal separator, a leading minus sign when negative, no group separators, and every decimal place of the column's scale\";\n" +
        "                break;\n" +
        "            default:\n" +
        "                return null;\n" +
        "        }\n" +
        "        if (!IsCanonicalText(typeName, actualVal) || IsCanonicalText(typeName, expectedVal))\n" +
        "        {\n" +
        "            return null;\n" +
        "        }\n" +
        "        return \"The expected text is not written the way db-assert.postgres compares a \" + typeName +\n" +
        "            \" value: \" + form + \", whatever the machine's culture. Written that way, the actual value is \" +\n" +
        "            actualVal + \".\";\n" +
        "    }\n" +
        "\n" +
        "    /// <summary>\n" +
        "    /// Whether <paramref name=\"text\"/> is exactly in the canonical form RenderValue writes for\n" +
        "    /// <paramref name=\"typeName\"/>. Decided from the text alone, so it does not depend on the\n" +
        "    /// culture the text was written under.\n" +
        "    /// </summary>\n" +
        "    private static bool IsCanonicalText(string typeName, string text)\n" +
        "    {\n" +
        "        switch (BaseTypeName(typeName))\n" +
        "        {\n" +
        "            case \"date\":\n" +
        "                return text.Length == 10 && IsCanonicalDate(text);\n" +
        "            case \"time without time zone\":\n" +
        "                return CanonicalTimeLength(text, 0, true) == text.Length;\n" +
        "            case \"time with time zone\":\n" +
        "                {\n" +
        "                    var end = CanonicalTimeLength(text, 0, false);\n" +
        "                    return end > 0 && IsCanonicalOffset(text, end);\n" +
        "                }\n" +
        "            case \"timestamp without time zone\":\n" +
        "                return text.Length > 11 && IsCanonicalDate(text.Substring(0, 10)) && text[10] == ' ' &&\n" +
        "                    CanonicalTimeLength(text, 11, false) == text.Length;\n" +
        "            case \"timestamp with time zone\":\n" +
        "                return text.Length > 14 && text.EndsWith(\"+00\", System.StringComparison.Ordinal) &&\n" +
        "                    IsCanonicalText(\"timestamp without time zone\", text.Substring(0, text.Length - 3));\n" +
        "            case \"numeric\":\n" +
        "                {\n" +
        "                    var i = text.Length > 0 && text[0] == '-' ? 1 : 0;\n" +
        "                    var digitsStart = i;\n" +
        "                    while (i < text.Length && text[i] >= '0' && text[i] <= '9') i++;\n" +
        "                    if (i == digitsStart || (i - digitsStart > 1 && text[digitsStart] == '0'))\n" +
        "                    {\n" +
        "                        return false;\n" +
        "                    }\n" +
        "                    var fractionStart = i + 1;\n" +
        "                    if (i < text.Length && (text[i] != '.' || fractionStart == text.Length || !IsDigits(text, fractionStart, text.Length - fractionStart)))\n" +
        "                    {\n" +
        "                        return false;\n" +
        "                    }\n" +
        "                    // The server never prints a negative zero, whatever the scale.\n" +
        "                    return !(digitsStart == 1 && text.Substring(1).Trim('0', '.').Length == 0);\n" +
        "                }\n" +
        "            default:\n" +
        "                return false;\n" +
        "        }\n" +
        "    }\n" +
        "\n" +
        "    /// <summary>A real calendar date written exactly as yyyy-MM-dd.</summary>\n" +
        "    private static bool IsCanonicalDate(string text)\n" +
        "    {\n" +
        "        return text.Length == 10 && IsDigits(text, 0, 4) && text[4] == '-' && IsDigits(text, 5, 2) && text[7] == '-' &&\n" +
        "            IsDigits(text, 8, 2) && System.DateTime.TryParseExact(text, \"yyyy'-'MM'-'dd\",\n" +
        "                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _);\n" +
        "    }\n" +
        "\n" +
        "    /// <summary>\n" +
        "    /// The index just past a canonical HH:mm:ss[.ffffff] starting at <paramref name=\"start\"/>, or -1.\n" +
        "    /// The fraction has one to six digits and no trailing zero; 24:00:00 only where allowed.\n" +
        "    /// </summary>\n" +
        "    private static int CanonicalTimeLength(string text, int start, bool allowTwentyFour)\n" +
        "    {\n" +
        "        if (!IsDigits(text, start, 2) || start + 8 > text.Length || text[start + 2] != ':' ||\n" +
        "            !IsDigits(text, start + 3, 2) || text[start + 5] != ':' || !IsDigits(text, start + 6, 2))\n" +
        "        {\n" +
        "            return -1;\n" +
        "        }\n" +
        "        var hours = (text[start] - '0') * 10 + (text[start + 1] - '0');\n" +
        "        var minutes = (text[start + 3] - '0') * 10 + (text[start + 4] - '0');\n" +
        "        var seconds = (text[start + 6] - '0') * 10 + (text[start + 7] - '0');\n" +
        "        if (minutes > 59 || seconds > 59 || hours > 24)\n" +
        "        {\n" +
        "            return -1;\n" +
        "        }\n" +
        "        var end = start + 8;\n" +
        "        if (end < text.Length && text[end] == '.')\n" +
        "        {\n" +
        "            var digits = 0;\n" +
        "            while (end + 1 + digits < text.Length && text[end + 1 + digits] >= '0' && text[end + 1 + digits] <= '9') digits++;\n" +
        "            if (digits < 1 || digits > 6 || text[end + digits] == '0')\n" +
        "            {\n" +
        "                return -1;\n" +
        "            }\n" +
        "            end += 1 + digits;\n" +
        "        }\n" +
        "        if (hours == 24 && (!allowTwentyFour || minutes != 0 || seconds != 0 || end != start + 8))\n" +
        "        {\n" +
        "            return -1;\n" +
        "        }\n" +
        "        return end;\n" +
        "    }\n" +
        "\n" +
        "    /// <summary>Whether the text from <paramref name=\"start\"/> to its end is exactly a canonical offset.</summary>\n" +
        "    private static bool IsCanonicalOffset(string text, int start)\n" +
        "    {\n" +
        "        if (start + 3 > text.Length || (text[start] != '+' && text[start] != '-') || !IsDigits(text, start + 1, 2))\n" +
        "        {\n" +
        "            return false;\n" +
        "        }\n" +
        "        var zeroHours = text[start + 1] == '0' && text[start + 2] == '0';\n" +
        "        if (start + 3 == text.Length)\n" +
        "        {\n" +
        "            return !(zeroHours && text[start] == '-');\n" +
        "        }\n" +
        "        return start + 6 == text.Length && text[start + 3] == ':' && IsDigits(text, start + 4, 2) &&\n" +
        "            text[start + 4] <= '5' && !(text[start + 4] == '0' && text[start + 5] == '0');\n" +
        "    }\n" +
        "\n" +
        "    /// <summary>Whether <paramref name=\"count\"/> characters from <paramref name=\"start\"/> are all ASCII digits.</summary>\n" +
        "    private static bool IsDigits(string text, int start, int count)\n" +
        "    {\n" +
        "        if (start < 0 || count < 0 || start + count > text.Length)\n" +
        "        {\n" +
        "            return false;\n" +
        "        }\n" +
        "        for (var i = start; i < start + count; i++)\n" +
        "        {\n" +
        "            if (text[i] < '0' || text[i] > '9')\n" +
        "            {\n" +
        "                return false;\n" +
        "            }\n" +
        "        }\n" +
        "        return true;\n" +
        "    }\n" +
        "\n" +
        "    /// <summary>\n" +
        "    /// A column whose value must never be compared is refused here, before the text comparison, with\n" +
        "    /// the Fail observation it earns; null means there is nothing to refuse. This provider refuses\n" +
        "    /// nothing. It is called outside the read's try, so it must never throw.\n" +
        "    /// </summary>\n" +
        "    private static string? RefusalObservation(string colName, string expectedVal, object? rawVal, string typeName)\n" +
        "    {\n" +
        "        return null;\n" +
        "    }\n" +
        "\n" +
        "    /// <summary>\n" +
        "    /// The Fail observation for an expect.row column whose value the driver could not read.\n" +
        "    /// Carries the exception's type name only: its message can carry data.\n" +
        "    /// </summary>\n" +
        "    private static string UnreadableValueObservation(string colName, string expectedVal, System.Exception ex)\n" +
        "    {\n" +
        "        var exceptionType = ex.GetType().FullName ?? ex.GetType().Name;\n" +
        "        return \"{\\\"unreadableValue\\\":{\\\"column\\\":\" + System.Text.Json.JsonSerializer.Serialize(colName) +\n" +
        "            \",\\\"expected\\\":\" + System.Text.Json.JsonSerializer.Serialize(expectedVal) +\n" +
        "            \",\\\"exceptionType\\\":\" + System.Text.Json.JsonSerializer.Serialize(exceptionType) + \"}}\";\n" +
        "    }\n" +
        "\n" +
        "    /// <summary>\n" +
        "    /// Redacts credential material from an exception message (§17 — no secrets in observations).\n" +
        "    /// Removes: (1) the full connection string if it appears literally;\n" +
        "    ///          (2) ADO-style Password=/Pwd= key-value pairs.\n" +
        "    /// </summary>\n" +
        "    internal static string RedactCredentials(string connStr, string message)\n" +
        "    {\n" +
        "        if (!string.IsNullOrEmpty(connStr))\n" +
        "            message = message.Replace(connStr, \"***\", System.StringComparison.Ordinal);\n" +
        "        message = System.Text.RegularExpressions.Regex.Replace(\n" +
        "            message,\n" +
        "            \"(?:Password|Pwd)\\\\s*=\\\\s*[^;]+\",\n" +
        "            \"Password=***\",\n" +
        "            System.Text.RegularExpressions.RegexOptions.IgnoreCase);\n" +
        "        return message;\n" +
        "    }\n" +
        "}",
    };

    // ── IStepCompiler<DbAssertPostgresModel> ──────────────────────────────────

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Emits a CSX block whose execution opens an Npgsql connection keyed by
    /// <c>VarKeys.Connection(model.Target)</c>, runs <c>model.Query</c> with the
    /// declared parameters bound as <c>NpgsqlParameter</c> instances via
    /// <c>AddWithValue</c> (parameterised SQL — parameter values are never
    /// concatenated into the query text), evaluates the <c>expect.rowCount</c>
    /// and/or <c>expect.row</c> assertions, and writes a typed
    /// <see cref="StepOutcome"/> into
    /// <c>Vars[VarKeys.Outcome(sanitisedStepId)]</c> for the runner to read
    /// after the script returns.
    /// </para>
    /// <para>
    /// Substitution model (S04-B-03, H1 security fix):
    /// <list type="bullet">
    ///   <item>
    ///     <b>Query TEXT</b> — emitted as a raw template literal (the static
    ///     query string, JSON-escaped).
    ///     <c>Substitute_Helpers.ResolveIdentifier(Vars, …)</c> is called
    ///     <em>inside</em> the <c>DbAssertPostgres_Helpers.ExecuteAsync</c> helper,
    ///     inside its own <c>try</c>, so if any resolved placeholder value fails the
    ///     <c>[A-Za-z0-9_.]</c> identifier check the helper writes
    ///     <see cref="Verdict.EnvironmentError"/> for this step only and returns
    ///     normally — subsequent steps continue to run (step-scoped blast-radius).
    ///     This is the H1 security fix: calling <c>ResolveIdentifier</c> in the
    ///     StatementBlock outside the helper's try would propagate the throw to the
    ///     scenario-level handler and abort all later steps.
    ///   </item>
    ///   <item>
    ///     <b>Parameter VALUES</b> — wrapped in
    ///     <c>Substitute_Helpers.Resolve(Vars, …)</c>; the resolved value is
    ///     passed to <c>cmd.Parameters.AddWithValue</c> (parameterised — never
    ///     concatenated into SQL).
    ///   </item>
    ///   <item>
    ///     <b>Expect-row VALUES</b> — wrapped in
    ///     <c>Substitute_Helpers.Resolve(Vars, …)</c>; compared in-memory only.
    ///   </item>
    /// </list>
    /// </para>
    /// <para>
    /// CsxFragment rules observed (§13.3.1):
    /// <list type="bullet">
    ///   <item><see cref="CsxFragment.RequiredUsings"/> — bare namespace strings.</item>
    ///   <item><see cref="CsxFragment.RequiredHelpers"/> — full <c>static class DbAssertPostgres_Helpers</c> definition; byte-identical across instances.</item>
    ///   <item><see cref="CsxFragment.StatementBlock"/> — C# 11 <c>$$"""…"""</c> block; no <c>using var</c>.</item>
    ///   <item>Model values are emitted as <c>JsonSerializer.Serialize</c>-escaped C# string literals.</item>
    ///   <item>The step id is sanitised via <c>CsxFragment.SanitiseId</c> before splicing.</item>
    /// </list>
    /// </para>
    /// </remarks>
    public CsxFragment Emit(DbAssertPostgresModel model, ICompileContext ctx)
    {
        var safeId = CsxFragment.SanitiseId(ctx.StepId);

        // Expand the parameters map into parallel arrays for the helper signature.
        // Using parallel arrays avoids a Dictionary dependency inside the CSX body.
        string[] paramNames;
        string[] paramValues;
        if (model.Parameters is { Count: > 0 } parameters)
        {
            paramNames = parameters.Keys.ToArray();
            paramValues = parameters.Values.ToArray();
        }
        else
        {
            paramNames = Array.Empty<string>();
            paramValues = Array.Empty<string>();
        }

        // Expand the row-expectation map into parallel arrays for the helper signature.
        string[] expectColumns;
        string[] expectValues;
        if (model.Expect.Row is { Count: > 0 } row)
        {
            expectColumns = row.Keys.ToArray();
            expectValues = row.Values.ToArray();
        }
        else
        {
            expectColumns = Array.Empty<string>();
            expectValues = Array.Empty<string>();
        }

        // Emit expectedRowCount as a bare integer literal or 'null' — not a quoted string.
        // Safe because it is a bounded integer value, not user-controlled text.
        var rowCountLiteral = model.Expect.RowCount is int rc
            ? rc.ToString(CultureInfo.InvariantCulture)
            : "null";

        // S04-B-03 / H1 (security fix — blast-radius containment):
        // Pass the raw query template as a plain string literal to ExecuteAsync.
        // ResolveIdentifier is called INSIDE the helper, inside its own try, so a
        // non-identifier placeholder value writes Verdict.EnvironmentError for THIS step
        // only and returns normally — subsequent steps continue to run.
        // (Previously, ResolveIdentifier was called in the StatementBlock BEFORE entering
        // ExecuteAsync's try, which propagated the throw to the scenario-level handler and
        // aborted all later steps.)
        // The JSON-escape ensures embedded quotes or backslashes in the static query text
        // do not break the C# string literal.
        // Parameter values and expect-row values continue to use Resolve (not ResolveIdentifier)
        // because they are passed via AddWithValue (parameterised SQL) or compared in-memory.
        var resolvedQuery = JsonSerializer.Serialize(model.Query);

        // S04-B-03: wrap each parameter VALUE in Substitute_Helpers.Resolve.  Parameter
        // NAMES are SQL identifiers and are not subject to substitution.  The substituted
        // value is still passed via AddWithValue (parameterised SQL), so the query itself
        // is never string-concatenated — SQL injection safety is preserved.
        var resolvedParamValues = new string[paramValues.Length];
        for (int i = 0; i < paramValues.Length; i++)
        {
            resolvedParamValues[i] = $"Substitute_Helpers.Resolve(Vars, {JsonSerializer.Serialize(paramValues[i])})";
        }

        // S04-B-03: wrap each expected-column VALUE in Substitute_Helpers.Resolve so a
        // {placeholder} in an expect.row value (e.g. a captured var or a variables-block
        // constant) resolves against Vars at runtime, exactly as for parameter values.
        // Column NAMES are identifiers and are not substituted.
        var resolvedExpectValues = new string[expectValues.Length];
        for (int i = 0; i < expectValues.Length; i++)
        {
            resolvedExpectValues[i] = $"Substitute_Helpers.Resolve(Vars, {JsonSerializer.Serialize(expectValues[i])})";
        }

        // Emit parameter/column/value arrays as JSON-encoded individual string literals
        // inside C# array initialisers, following the same discipline as http.rest:
        // each element is wrapped with JsonSerializer.Serialize so embedded quotes,
        // backslashes, and control characters are escaped before splicing into CSX.
        var paramNamesLiteral = BuildStringArrayLiteral(paramNames);
        // paramValues are emitted as Substitute_Helpers.Resolve(…) call expressions.
        var paramValuesLiteral = BuildResolvedArrayLiteral(resolvedParamValues);
        var expectColumnsLiteral = BuildStringArrayLiteral(expectColumns);
        // expectValues are emitted as Substitute_Helpers.Resolve(…) call expressions (B-03).
        var expectValuesLiteral = BuildResolvedArrayLiteral(resolvedExpectValues);

        // StatementBlock is a C# 11 double-dollar raw string ($$"""…"""):
        //   { }       → literal brace in the emitted CSX (the block's own braces)
        //   {{expr}}  → interpolation hole filled here at emit time.
        // 'using var' is explicitly prohibited in Roslyn script bodies (§13.3.1).
        //
        // Outcome key and connection key are emitted via JsonSerializer.Serialize.
        // Query and param values are emitted as Substitute_Helpers.Resolve(…) calls (B-03).
        var block = $$"""
            {
                await DbAssertPostgres_Helpers.ExecuteAsync(
                    Vars,
                    {{JsonSerializer.Serialize(VarKeys.Outcome(safeId))}},
                    {{JsonSerializer.Serialize(VarKeys.Connection(model.Target))}},
                    {{resolvedQuery}},
                    {{paramNamesLiteral}},
                    {{paramValuesLiteral}},
                    {{rowCountLiteral}},
                    {{expectColumnsLiteral}},
                    {{expectValuesLiteral}},
                    __stepCt_{{safeId}}, __stepBudgetGoverned_{{safeId}});
            }
            """;

        // Add SubstituteHelper.Source to RequiredHelpers (B-03).
        // CsxAssembler deduplicates by class name so it is included at most once.
        var helpers = new List<string>(s_helpers) { SubstituteHelper.Source };

        return new CsxFragment(
            RequiredUsings: s_usings,
            RequiredHelpers: helpers,
            StatementBlock: block);
    }

    // ── IResourceContributor<DbAssertPostgresModel> ───────────────────────────

    /// <inheritdoc />
    /// <remarks>
    /// Yields a single <see cref="ResourceRequirement"/> with
    /// <c>Family="postgres"</c> and <c>Name=model.Target</c>.
    /// The engine maps the <c>Name</c> to the database resource (not the server)
    /// so the connection string is resolved from the most-specific Aspire resource
    /// (§4 WaitFor invariant).
    /// </remarks>
    public IEnumerable<ResourceRequirement> Resources(DbAssertPostgresModel model)
    {
        yield return new ResourceRequirement(
            Family: "postgres",
            Name: model.Target,
            Image: null);
    }

    // ── ICompileReferenceContributor ──────────────────────────────────────────

    /// <inheritdoc />
    /// <remarks>
    /// Returns the <c>Npgsql</c> assembly so the Roslyn compiler can resolve
    /// <c>NpgsqlConnection</c> and related types in the emitted helper class.
    /// The assembly is already loaded in the Default ALC (the provider project
    /// references it directly) and must never be loaded into the collectible ALC
    /// (§5 memory-model invariant).
    /// </remarks>
    public IEnumerable<System.Reflection.Assembly> CompileReferenceAssemblies
    {
        get
        {
            yield return typeof(Npgsql.NpgsqlConnection).Assembly;
        }
    }

    // ── IStepDiffRenderer ─────────────────────────────────────────────────────

    /// <summary>
    /// Determines whether <paramref name="observation"/> is one of the
    /// <c>db-assert.postgres</c> Fail-observation shapes that this provider can render
    /// as an expected-vs-observed diff.
    /// </summary>
    /// <remarks>
    /// Recognised shapes (emitted by <c>DbAssertPostgres_Helpers</c> on a Fail verdict):
    /// <list type="bullet">
    ///   <item><description><c>{"column":…,"expected":…,"actual":…}</c> — a column-value mismatch, optionally with a
    ///   <c>"hint"</c> string when the expected text is not in the canonical form of the column's type; the hint
    ///   is rendered on its own line after the table.</description></item>
    ///   <item><description><c>{"rowCount":{"expected":…,"actual":…}}</c> — a row-count mismatch.</description></item>
    ///   <item><description><c>{"missingColumn":{"column":…,"expected":…,"resultColumns":[…]}}</c> — an
    ///   <c>expect.row</c> column the result does not have (as the driver's own lookup reports it),
    ///   with the column names the result does have.</description></item>
    ///   <item><description><c>{"unreadableValue":{"column":…,"expected":…,"exceptionType":…}}</c> — a
    ///   column whose value the driver could not read; only the exception's type name is carried.</description></item>
    ///   <item><description><c>{"noRow":{"rowCount":0,"expectedColumns":[…]}}</c> — <c>expect.row</c> was
    ///   declared and the query returned no row.</description></item>
    /// </list>
    /// The Pass shape <c>{"rowCount":&lt;n&gt;}</c> (scalar) and the EnvironmentError shape
    /// <c>{"error":…}</c> are intentionally NOT renderable — there is no expected-vs-observed
    /// diff to draw — so <see cref="CanRender"/> returns <see langword="false"/> for them.
    /// </remarks>
    /// <inheritdoc cref="IStepDiffRenderer.CanRender" />
    public bool CanRender(JsonElement observation) =>
        TryReadColumnDiff(observation, out _, out _, out _)
        || TryReadRowCountDiff(observation, out _, out _)
        || TryReadMissingColumn(observation, out _, out _, out _)
        || TryReadUnreadableValue(observation, out _, out _, out _)
        || TryReadNoRow(observation, out _);

    /// <summary>
    /// Renders a faithful expected-vs-observed diff for a <c>db-assert.postgres</c>
    /// Fail observation as a small plain-text relational table, or returns
    /// <see langword="null"/> when <paramref name="observation"/> is not a recognised
    /// diff shape (see <see cref="CanRender"/>).
    /// </summary>
    /// <inheritdoc cref="IStepDiffRenderer.RenderDiff" />
    public string? RenderDiff(JsonElement observation)
    {
        if (TryReadColumnDiff(observation, out var column, out var expected, out var actual))
        {
            var table = RenderColumnTable(column, expected, actual);
            return observation.TryGetProperty("hint", out var hintEl) && hintEl.ValueKind == JsonValueKind.String
                ? table + "hint: " + Cell(hintEl.GetString() ?? string.Empty) + "\n"
                : table;
        }

        if (TryReadRowCountDiff(observation, out var expectedCount, out var actualCount))
        {
            return RenderRowCountTable(expectedCount, actualCount);
        }

        if (TryReadMissingColumn(observation, out var missing, out var missingExpected, out var resultColumns))
        {
            return RenderMissingColumnTable(missing, missingExpected, resultColumns);
        }

        if (TryReadUnreadableValue(observation, out var unreadable, out var unreadableExpected, out var exceptionType))
        {
            return RenderUnreadableValueTable(unreadable, unreadableExpected, exceptionType);
        }

        if (TryReadNoRow(observation, out var expectedColumns))
        {
            return RenderNoRowTable(expectedColumns);
        }

        return null;
    }

    /// <summary>
    /// Renders a single-row table for an <c>expect.row</c> column the result does not have.
    /// </summary>
    private static string RenderMissingColumnTable(string column, string expected, string resultColumns)
    {
        var headers = new[] { "missing column", "expected", "result columns" };
        var values = new[] { column, expected, resultColumns };
        return RenderTable(headers, values);
    }

    /// <summary>
    /// Renders a single-row table for a column whose value the driver could not read.
    /// </summary>
    private static string RenderUnreadableValueTable(string column, string expected, string exceptionType)
    {
        var headers = new[] { "column", "expected", "unreadable value" };
        var values = new[] { column, expected, "read failed: " + exceptionType };
        return RenderTable(headers, values);
    }

    /// <summary>
    /// Renders a single-row table for <c>expect.row</c> over a result with no row.
    /// </summary>
    private static string RenderNoRowTable(string expectedColumns)
    {
        var headers = new[] { "row", "expected columns", "actual" };
        var values = new[] { "(first row)", expectedColumns, "no row returned" };
        return RenderTable(headers, values);
    }

    // ── IStepDiffRenderer helpers ─────────────────────────────────────────────

    /// <summary>
    /// Attempts to read the column-mismatch shape
    /// <c>{"column":…,"expected":…,"actual":…}</c> from <paramref name="observation"/>.
    /// </summary>
    private static bool TryReadColumnDiff(
        JsonElement observation,
        out string column,
        out string expected,
        out string actual)
    {
        column = string.Empty;
        expected = string.Empty;
        actual = string.Empty;

        if (observation.ValueKind != JsonValueKind.Object)
            return false;

        if (!observation.TryGetProperty("column", out var columnEl)
            || columnEl.ValueKind != JsonValueKind.String
            || !observation.TryGetProperty("expected", out var expectedEl)
            || !observation.TryGetProperty("actual", out var actualEl))
        {
            return false;
        }

        column = columnEl.GetString() ?? string.Empty;
        expected = ScalarText(expectedEl);
        actual = ScalarText(actualEl);
        return true;
    }

    /// <summary>
    /// Attempts to read the row-count-mismatch shape
    /// <c>{"rowCount":{"expected":&lt;n&gt;,"actual":&lt;m&gt;}}</c> from
    /// <paramref name="observation"/>.  A scalar <c>rowCount</c> (the Pass shape) is
    /// deliberately rejected.
    /// </summary>
    private static bool TryReadRowCountDiff(
        JsonElement observation,
        out string expected,
        out string actual)
    {
        expected = string.Empty;
        actual = string.Empty;

        if (observation.ValueKind != JsonValueKind.Object)
            return false;

        if (!observation.TryGetProperty("rowCount", out var rowCountEl)
            || rowCountEl.ValueKind != JsonValueKind.Object
            || !rowCountEl.TryGetProperty("expected", out var expectedEl)
            || !rowCountEl.TryGetProperty("actual", out var actualEl))
        {
            return false;
        }

        expected = ScalarText(expectedEl);
        actual = ScalarText(actualEl);
        return true;
    }

    /// <summary>
    /// Attempts to read the missing-column shape
    /// <c>{"missingColumn":{"column":…,"expected":…,"resultColumns":[…]}}</c>; the result's
    /// column names are returned joined with <c>", "</c>.
    /// </summary>
    private static bool TryReadMissingColumn(
        JsonElement observation,
        out string column,
        out string expected,
        out string resultColumns)
    {
        column = string.Empty;
        expected = string.Empty;
        resultColumns = string.Empty;

        if (observation.ValueKind != JsonValueKind.Object
            || !observation.TryGetProperty("missingColumn", out var body)
            || body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("column", out var columnEl)
            || columnEl.ValueKind != JsonValueKind.String
            || !body.TryGetProperty("expected", out var expectedEl)
            || !body.TryGetProperty("resultColumns", out var resultColumnsEl)
            || resultColumnsEl.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        column = columnEl.GetString() ?? string.Empty;
        expected = ScalarText(expectedEl);
        resultColumns = JoinNames(resultColumnsEl);
        return true;
    }

    /// <summary>
    /// Attempts to read the unreadable-value shape
    /// <c>{"unreadableValue":{"column":…,"expected":…,"exceptionType":…}}</c>.
    /// </summary>
    private static bool TryReadUnreadableValue(
        JsonElement observation,
        out string column,
        out string expected,
        out string exceptionType)
    {
        column = string.Empty;
        expected = string.Empty;
        exceptionType = string.Empty;

        if (observation.ValueKind != JsonValueKind.Object
            || !observation.TryGetProperty("unreadableValue", out var body)
            || body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("column", out var columnEl)
            || columnEl.ValueKind != JsonValueKind.String
            || !body.TryGetProperty("expected", out var expectedEl)
            || !body.TryGetProperty("exceptionType", out var exceptionTypeEl))
        {
            return false;
        }

        column = columnEl.GetString() ?? string.Empty;
        expected = ScalarText(expectedEl);
        exceptionType = ScalarText(exceptionTypeEl);
        return true;
    }

    /// <summary>
    /// Attempts to read the no-row shape <c>{"noRow":{"rowCount":0,"expectedColumns":[…]}}</c>;
    /// the expected column names are returned joined with <c>", "</c>.
    /// </summary>
    private static bool TryReadNoRow(JsonElement observation, out string expectedColumns)
    {
        expectedColumns = string.Empty;

        if (observation.ValueKind != JsonValueKind.Object
            || !observation.TryGetProperty("noRow", out var body)
            || body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("expectedColumns", out var expectedColumnsEl)
            || expectedColumnsEl.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        expectedColumns = JoinNames(expectedColumnsEl);
        return true;
    }

    /// <summary>Joins the elements of a JSON array of names with <c>", "</c> for one diff cell.</summary>
    private static string JoinNames(JsonElement names)
    {
        var parts = new List<string>();
        foreach (var name in names.EnumerateArray())
        {
            parts.Add(ScalarText(name));
        }

        return string.Join(", ", parts);
    }

    /// <summary>
    /// Returns a plain-text representation of a JSON scalar (string, number, boolean,
    /// or null) for display inside a diff cell, without the surrounding quotes a
    /// raw <c>GetRawText</c> would add to a string value.
    /// </summary>
    private static string ScalarText(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString() ?? "null",
        JsonValueKind.Null => "null",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => element.GetRawText(),
    };

    /// <summary>
    /// Renders a two-data-column relational table for a column-value mismatch, using
    /// the same ASCII style as the terminal renderer.
    /// </summary>
    private static string RenderColumnTable(string column, string expected, string actual)
    {
        var headers = new[] { "column", "expected", "actual" };
        var values = new[] { column, expected, actual };
        return RenderTable(headers, values);
    }

    /// <summary>
    /// Renders a single-row table for a row-count mismatch.
    /// </summary>
    private static string RenderRowCountTable(string expected, string actual)
    {
        var headers = new[] { "rowCount", "expected", "actual" };
        var values = new[] { "(rows)", expected, actual };
        return RenderTable(headers, values);
    }

    private static string Cell(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                case '|':
                case '\v':
                case '\f':
                case '\u0085':
                case '\u2028':
                case '\u2029':
                    sb.Append("\\u").Append(((int)ch).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                    break;
                default:
                    sb.Append(ch);
                    break;
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Renders a single-row, fixed-column ASCII table: a header row, a separator
    /// rule, then one value row.  Column widths size to the widest of header/value.
    /// </summary>
    private static string RenderTable(string[] headers, string[] values)
    {
        // Escape line and column separators before measuring cells; user Unicode is preserved.
        values = Array.ConvertAll(values, Cell);

        var widths = new int[headers.Length];
        for (int i = 0; i < headers.Length; i++)
        {
            widths[i] = Math.Max(headers[i].Length, values[i].Length);
        }

        var sb = new System.Text.StringBuilder();

        // Header row.
        AppendRow(sb, headers, widths);

        // Separator rule: - segments joined by + at each column boundary.
        for (int i = 0; i < widths.Length; i++)
        {
            if (i > 0)
                sb.Append('+');
            sb.Append('-', widths[i] + 2);
        }
        sb.Append('\n');

        // Value row.
        AppendRow(sb, values, widths);

        return sb.ToString();
    }

    /// <summary>
    /// Appends one padded, ' | '-separated table row terminated by a newline.
    /// </summary>
    private static void AppendRow(System.Text.StringBuilder sb, string[] cells, int[] widths)
    {
        for (int i = 0; i < cells.Length; i++)
        {
            if (i > 0)
                sb.Append('|');
            sb.Append(' ');
            sb.Append(cells[i].PadRight(widths[i]));
            sb.Append(' ');
        }
        sb.Append('\n');
    }

    // ── Private helpers ───────────────────────────────────────────────────────

    /// <summary>
    /// Builds a C# array-initialiser literal from a string array, with each
    /// element individually JSON-serialised to escape embedded quotes, backslashes,
    /// and control characters before splicing into the CSX StatementBlock.
    /// </summary>
    /// <remarks>
    /// Example: <c>["a", "b\"c"]</c> →
    /// <c>new string[] { "a", "b\"c" }</c>
    /// where the inner quotes are escaped by <see cref="JsonSerializer.Serialize{TValue}(TValue, JsonSerializerOptions)"/>.
    /// </remarks>
    private static string BuildStringArrayLiteral(string[] values)
    {
        if (values.Length == 0)
        {
            return "new string[] { }";
        }

        var sb = new System.Text.StringBuilder("new string[] { ");
        for (int i = 0; i < values.Length; i++)
        {
            if (i > 0)
                sb.Append(", ");
            // JsonSerializer.Serialize produces a JSON string literal including the
            // surrounding double-quotes, e.g. "\"hello\"" for the value hello.
            // This is a valid C# string literal so it can be spliced directly.
            sb.Append(JsonSerializer.Serialize(values[i]));
        }
        sb.Append(" }");
        return sb.ToString();
    }

    /// <summary>
    /// Builds a C# array-initialiser literal from an array of pre-formed C# expression
    /// strings (e.g. <c>Substitute_Helpers.Resolve(Vars, "…")</c>).  Unlike
    /// <see cref="BuildStringArrayLiteral"/>, the elements are spliced directly as
    /// code — they are already valid C# expressions, not string values to be quoted.
    /// </summary>
    private static string BuildResolvedArrayLiteral(string[] expressions)
    {
        if (expressions.Length == 0)
        {
            return "new string[] { }";
        }

        var sb = new System.Text.StringBuilder("new string[] { ");
        for (int i = 0; i < expressions.Length; i++)
        {
            if (i > 0)
                sb.Append(", ");
            sb.Append(expressions[i]);
        }
        sb.Append(" }");
        return sb.ToString();
    }

    private static string GetScalar(YamlMappingNode mapping, string key)
    {
        return mapping.Children.TryGetValue(new YamlScalarNode(key), out var node)
            && node is YamlScalarNode scalar
            ? scalar.Value ?? string.Empty
            : string.Empty;
    }
}
