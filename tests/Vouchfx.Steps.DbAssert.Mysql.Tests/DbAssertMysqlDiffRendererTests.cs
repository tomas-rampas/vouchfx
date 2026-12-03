// Tests for DbAssertMysqlProvider's IStepDiffRenderer implementation (S07-G-01).
//
// The provider computes a faithful expected-vs-observed diff at RENDER time from a
// step's structured observation.  These tests exercise CanRender / RenderDiff directly
// against each Fail-observation JSON shape the provider's helper emits:
//   • {"column":"<name>","expected":"<e>","actual":"<a>"}      → column diff table
//   • {"rowCount":{"expected":<n>,"actual":<m>}}               → rowCount diff table
//   • {"missingColumn":{"column","expected","resultColumns"}}   → missing-column table
//   • {"unreadableValue":{"column","expected","exceptionType"}} → unreadable-value table
//   • {"noRow":{"rowCount":0,"expectedColumns"}}                → no-row table
//   • {"binaryColumn":{"column","expected","typeName"}}         → binary-column table
//   • a column observation with a "hint"                        → the table, then the hint line
//   • {"rowCount":<n>}            (pass shape)                  → CanRender false
//
// All tests are non-docker.  No topology is started.
using System.Text.Json;
using Vouchfx.Sdk;
using Vouchfx.Steps.DbAssert.Mysql;
using Xunit;

namespace Vouchfx.Steps.DbAssert.Mysql.Tests;

/// <summary>
/// Non-docker unit tests for the <see cref="IStepDiffRenderer"/> implementation on
/// <see cref="DbAssertMysqlProvider"/>.
/// </summary>
public sealed class DbAssertMysqlDiffRendererTests
{
    private readonly DbAssertMysqlProvider _provider = new();

    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    // ── The provider implements the optional contract ──────────────────────────

    /// <summary>
    /// The provider must implement <see cref="IStepDiffRenderer"/> so the renderer's
    /// diff-lookup delegate can resolve it from the registry.
    /// </summary>
    [Fact]
    public void Provider_Implements_IStepDiffRenderer()
    {
        Assert.IsAssignableFrom<IStepDiffRenderer>(_provider);
    }

    // ── Column-mismatch observation ────────────────────────────────────────────

    /// <summary>
    /// A column-mismatch observation is renderable.
    /// </summary>
    [Fact]
    public void CanRender_ColumnObservation_IsTrue()
    {
        var obs = Parse("""{"column":"status","expected":"SHIPPED","actual":"PENDING"}""");
        Assert.True(_provider.CanRender(obs));
    }

    /// <summary>
    /// Rendering a column-mismatch observation produces a relational table that names
    /// the column and contains both the expected and the actual values.
    /// </summary>
    [Fact]
    public void RenderDiff_ColumnObservation_ContainsColumnExpectedActual()
    {
        var obs = Parse("""{"column":"status","expected":"SHIPPED","actual":"PENDING"}""");

        var diff = _provider.RenderDiff(obs);

        Assert.NotNull(diff);
        Assert.Contains("column", diff!, StringComparison.Ordinal);
        Assert.Contains("expected", diff, StringComparison.Ordinal);
        Assert.Contains("actual", diff, StringComparison.Ordinal);
        Assert.Contains("status", diff, StringComparison.Ordinal);
        Assert.Contains("SHIPPED", diff, StringComparison.Ordinal);
        Assert.Contains("PENDING", diff, StringComparison.Ordinal);
    }

    // ── Row-count-mismatch observation ─────────────────────────────────────────

    /// <summary>
    /// A row-count-mismatch observation (object-valued rowCount) is renderable.
    /// </summary>
    [Fact]
    public void CanRender_RowCountObjectObservation_IsTrue()
    {
        var obs = Parse("""{"rowCount":{"expected":1,"actual":0}}""");
        Assert.True(_provider.CanRender(obs));
    }

    /// <summary>
    /// Rendering a row-count-mismatch observation produces a table containing both the
    /// expected and the actual counts.
    /// </summary>
    [Fact]
    public void RenderDiff_RowCountObjectObservation_ContainsExpectedActualCounts()
    {
        var obs = Parse("""{"rowCount":{"expected":3,"actual":7}}""");

        var diff = _provider.RenderDiff(obs);

        Assert.NotNull(diff);
        Assert.Contains("rowCount", diff!, StringComparison.Ordinal);
        Assert.Contains("expected", diff, StringComparison.Ordinal);
        Assert.Contains("actual", diff, StringComparison.Ordinal);
        Assert.Contains("3", diff, StringComparison.Ordinal);
        Assert.Contains("7", diff, StringComparison.Ordinal);
    }

    // ── Missing column, unreadable value, no row ───────────────────────────────

    /// <summary>
    /// A missing-column observation renders a table naming the missing column, the
    /// expected text and the columns the result does have.
    /// </summary>
    [Fact]
    public void RenderDiff_MissingColumnObservation_NamesTheMissingAndTheResultColumns()
    {
        var obs = Parse("""{"missingColumn":{"column":"stauts","expected":"SHIPPED","resultColumns":["id","status"]}}""");

        Assert.True(_provider.CanRender(obs));
        var diff = _provider.RenderDiff(obs);

        Assert.False(string.IsNullOrEmpty(diff));
        Assert.Contains("missing column", diff!, StringComparison.Ordinal);
        Assert.Contains("stauts", diff, StringComparison.Ordinal);
        Assert.Contains("SHIPPED", diff, StringComparison.Ordinal);
        Assert.Contains("id, status", diff, StringComparison.Ordinal);
    }

    /// <summary>
    /// An unreadable-value observation renders a table naming the column and the
    /// exception type.
    /// </summary>
    [Fact]
    public void RenderDiff_UnreadableValueObservation_NamesTheColumnAndTheExceptionType()
    {
        var obs = Parse("""{"unreadableValue":{"column":"span","expected":"null","exceptionType":"System.InvalidCastException"}}""");

        Assert.True(_provider.CanRender(obs));
        var diff = _provider.RenderDiff(obs);

        Assert.False(string.IsNullOrEmpty(diff));
        Assert.Contains("span", diff!, StringComparison.Ordinal);
        Assert.Contains("System.InvalidCastException", diff, StringComparison.Ordinal);
    }

    /// <summary>
    /// A no-row observation renders a table that states no row was returned and names
    /// the expected columns.
    /// </summary>
    [Fact]
    public void RenderDiff_NoRowObservation_StatesThatNoRowWasReturned()
    {
        var obs = Parse("""{"noRow":{"rowCount":0,"expectedColumns":["status","total"]}}""");

        Assert.True(_provider.CanRender(obs));
        var diff = _provider.RenderDiff(obs);

        Assert.False(string.IsNullOrEmpty(diff));
        Assert.Contains("no row returned", diff!, StringComparison.Ordinal);
        Assert.Contains("status, total", diff, StringComparison.Ordinal);
    }

    // ── Malformed new shapes and a pipe inside a cell ──────────────────────────

    /// <summary>
    /// A malformed missing-column observation (wrong value kind for the root key, a
    /// non-string column, a missing required member or a non-array resultColumns) is
    /// refused: CanRender is false, RenderDiff is null and neither throws.
    /// </summary>
    [Theory]
    [InlineData("""{"missingColumn":"x"}""")]
    [InlineData("""{"missingColumn":{"column":1,"expected":"null","resultColumns":["v"]}}""")]
    [InlineData("""{"missingColumn":{"expected":"null","resultColumns":["v"]}}""")]
    [InlineData("""{"missingColumn":{"column":"vv","resultColumns":["v"]}}""")]
    [InlineData("""{"missingColumn":{"column":"vv","expected":"null"}}""")]
    [InlineData("""{"missingColumn":{"column":"vv","expected":"null","resultColumns":"v"}}""")]
    public void MalformedMissingColumnObservation_IsRefusedWithoutThrowing(string json)
    {
        var obs = Parse(json);

        var ex = Record.Exception(() =>
        {
            Assert.False(_provider.CanRender(obs));
            Assert.Null(_provider.RenderDiff(obs));
        });

        Assert.Null(ex);
    }

    /// <summary>
    /// A malformed unreadable-value observation (wrong value kind for the root key, a
    /// non-string column or a missing required member) is refused: CanRender is false,
    /// RenderDiff is null and neither throws.
    /// </summary>
    [Theory]
    [InlineData("""{"unreadableValue":"x"}""")]
    [InlineData("""{"unreadableValue":{"column":1,"expected":"null","exceptionType":"System.InvalidCastException"}}""")]
    [InlineData("""{"unreadableValue":{"expected":"null","exceptionType":"System.InvalidCastException"}}""")]
    [InlineData("""{"unreadableValue":{"column":"v","exceptionType":"System.InvalidCastException"}}""")]
    [InlineData("""{"unreadableValue":{"column":"v","expected":"null"}}""")]
    public void MalformedUnreadableValueObservation_IsRefusedWithoutThrowing(string json)
    {
        var obs = Parse(json);

        var ex = Record.Exception(() =>
        {
            Assert.False(_provider.CanRender(obs));
            Assert.Null(_provider.RenderDiff(obs));
        });

        Assert.Null(ex);
    }

    /// <summary>
    /// A malformed no-row observation (wrong value kind for the root key, a missing
    /// expectedColumns or a non-array expectedColumns) is refused: CanRender is false,
    /// RenderDiff is null and neither throws.
    /// </summary>
    [Theory]
    [InlineData("""{"noRow":"x"}""")]
    [InlineData("""{"noRow":{"rowCount":0}}""")]
    [InlineData("""{"noRow":{"rowCount":0,"expectedColumns":"v"}}""")]
    public void MalformedNoRowObservation_IsRefusedWithoutThrowing(string json)
    {
        var obs = Parse(json);

        var ex = Record.Exception(() =>
        {
            Assert.False(_provider.CanRender(obs));
            Assert.Null(_provider.RenderDiff(obs));
        });

        Assert.Null(ex);
    }

    /// <summary>
    /// A pipe in a column name of a new shape is shown with the existing escape for a
    /// literal pipe in a cell, and the table's own separators stay intact.
    /// </summary>
    [Fact]
    public void RenderDiff_MissingColumnWithPipeInName_EscapesThePipeAndKeepsTheSeparators()
    {
        var obs = Parse("""{"missingColumn":{"column":"a|b","expected":"x","resultColumns":["c|d","e"]}}""");

        var diff = _provider.RenderDiff(obs);

        Assert.NotNull(diff);
        Assert.Contains("a\\u007cb", diff!, StringComparison.Ordinal);
        Assert.Contains("c\\u007cd, e", diff, StringComparison.Ordinal);
        var lines = diff.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Equal(2, lines[0].Count(c => c == '|'));
        Assert.Equal(2, lines[1].Count(c => c == '+'));
        Assert.Equal(2, lines[2].Count(c => c == '|'));
    }

    /// <summary>
    /// A pipe in an expected column name of the no-row shape is shown with the existing
    /// escape, and the table's own separator stays intact.
    /// </summary>
    [Fact]
    public void RenderDiff_NoRowWithPipeInExpectedColumn_EscapesThePipeAndKeepsTheSeparators()
    {
        var obs = Parse("""{"noRow":{"rowCount":0,"expectedColumns":["a|b"]}}""");

        var diff = _provider.RenderDiff(obs);

        Assert.NotNull(diff);
        Assert.Contains("a\\u007cb", diff!, StringComparison.Ordinal);
        var lines = diff.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.All(new[] { lines[0], lines[2] }, line => Assert.Equal(2, line.Count(c => c == '|')));
    }

    // ── Pass / non-diff shapes ─────────────────────────────────────────────────

    /// <summary>
    /// The pass-shape observation (scalar rowCount) is NOT a diff: CanRender is false
    /// and RenderDiff returns null.
    /// </summary>
    [Fact]
    public void CanRender_ScalarRowCountObservation_IsFalse()
    {
        var obs = Parse("""{"rowCount":5}""");

        Assert.False(_provider.CanRender(obs));
        Assert.Null(_provider.RenderDiff(obs));
    }

    /// <summary>
    /// An EnvironmentError observation ({"error":...}) is not a diff shape.
    /// </summary>
    [Fact]
    public void CanRender_ErrorObservation_IsFalse()
    {
        var obs = Parse("""{"error":"connection refused"}""");

        Assert.False(_provider.CanRender(obs));
        Assert.Null(_provider.RenderDiff(obs));
    }

    /// <summary>
    /// A wholly unrelated JSON object is not renderable.
    /// </summary>
    [Fact]
    public void CanRender_UnrelatedObservation_IsFalse()
    {
        var obs = Parse("""{"foo":"bar"}""");

        Assert.False(_provider.CanRender(obs));
        Assert.Null(_provider.RenderDiff(obs));
    }

    /// <summary>
    /// A non-object JSON value (e.g. a bare array) is not renderable and never throws.
    /// </summary>
    [Fact]
    public void CanRender_NonObservationValue_IsFalseAndDoesNotThrow()
    {
        var obs = Parse("""[1,2,3]""");

        var ex = Record.Exception(() =>
        {
            Assert.False(_provider.CanRender(obs));
            Assert.Null(_provider.RenderDiff(obs));
        });

        Assert.Null(ex);
    }

    // ── Column-mismatch observation with a hint ────────────────────────────────

    /// <summary>
    /// A column-mismatch observation that carries a <c>hint</c> renders the hint text.
    /// </summary>
    [Fact]
    public void RenderDiff_ColumnObservationWithAHint_ContainsTheHintText()
    {
        const string Hint = "The expected text is not written the way db-assert.mysql compares a DATE value: YYYY-MM-DD, whatever the machine's culture. Written that way, the actual value is 2024-01-05.";
        var obs = Parse(
            "{\"column\":\"d\",\"expected\":\"1/5/2024 12:00:00 AM\",\"actual\":\"2024-01-05\",\"hint\":" +
            JsonSerializer.Serialize(Hint) + "}");

        Assert.True(_provider.CanRender(obs));
        var diff = _provider.RenderDiff(obs);

        Assert.NotNull(diff);
        Assert.Contains(Hint, diff!, StringComparison.Ordinal);
        Assert.Contains("1/5/2024 12:00:00 AM", diff, StringComparison.Ordinal);
        Assert.Contains("2024-01-05", diff, StringComparison.Ordinal);
    }

    /// <summary>
    /// A column-mismatch observation without a hint renders exactly the table, as before.
    /// </summary>
    [Fact]
    public void RenderDiff_ColumnObservationWithoutAHint_RendersNoHintLine()
    {
        var obs = Parse("""{"column":"d","expected":"2024-01-06","actual":"2024-01-05"}""");

        var diff = _provider.RenderDiff(obs);

        Assert.NotNull(diff);
        Assert.DoesNotContain("hint", diff!, StringComparison.Ordinal);
    }

    /// <summary>
    /// A hint with a pipe, a line break or a non-ASCII character is escaped like a cell and does not
    /// add a line to the output.
    /// </summary>
    [Fact]
    public void RenderDiff_ColumnObservationWithAHintHoldingALineBreak_KeepsTheHintOnOneLine()
    {
        var obs = Parse("""{"column":"d","expected":"x","actual":"y","hint":"a|b\nc"}""");

        var diff = _provider.RenderDiff(obs);

        Assert.NotNull(diff);
        Assert.Contains("hint: a\\u007cb\\nc", diff!, StringComparison.Ordinal);
        Assert.Equal(4, diff.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    // ── Binary-column observation ──────────────────────────────────────────────

    /// <summary>
    /// A binary-column observation is renderable, and its rendering names the column, the expected
    /// text and the driver's type name, and is not empty.
    /// </summary>
    [Fact]
    public void RenderDiff_BinaryColumnObservation_NamesTheColumnTheExpectedTextAndTheTypeName()
    {
        var obs = Parse("""{"binaryColumn":{"column":"payload","expected":"System.Byte[]","typeName":"BLOB"}}""");

        Assert.True(_provider.CanRender(obs));
        var diff = _provider.RenderDiff(obs);

        Assert.False(string.IsNullOrWhiteSpace(diff));
        Assert.Contains("payload", diff!, StringComparison.Ordinal);
        Assert.Contains("System.Byte[]", diff, StringComparison.Ordinal);
        Assert.Contains("BLOB", diff, StringComparison.Ordinal);
        Assert.All(diff, ch => Assert.True(ch < 128, $"non-ASCII character U+{(int)ch:X4} in the rendering"));
    }

    /// <summary>
    /// A binary-column observation missing a part of its shape is not renderable and never throws.
    /// </summary>
    [Fact]
    public void CanRender_BinaryColumnObservationMissingItsTypeName_IsFalse()
    {
        var obs = Parse("""{"binaryColumn":{"column":"payload","expected":"x"}}""");

        Assert.False(_provider.CanRender(obs));
        Assert.Null(_provider.RenderDiff(obs));
    }
}
