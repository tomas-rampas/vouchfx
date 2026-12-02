// A column the driver returns as a byte array never passes in db-assert.sqlserver: the step fails
// whatever text is expected, naming the column and the driver's type name, and the observation never
// reports System.Byte[] as the actual value. A binary column holding SQL NULL still compares as "null".
//
// These run the helper code the provider EMITS (SqlServerHelperProbe). The refusal is one statement in
// the read-to-comparison stretch every relational helper shares (pinned by
// DbAssertHelperReadPathIdentityTests): it asks RefusalObservation and, when that returns an
// observation, fails the step before any text is compared. The real-server verdicts are pinned by
// DbAssertSqlServerDockerTests.
using System.Text.Json;
using Xunit;

namespace Vouchfx.Steps.DbAssert.SqlServer.Tests;

[Collection(SqlServerPinCollectionDefinition.Name)]
public sealed class DbAssertSqlServerBinaryColumnTests
{
    private static readonly byte[] s_bytes = { 0x01, 0x02 };

    [Theory]
    [InlineData("varbinary", "System.Byte[]")]
    [InlineData("varbinary", "null")]
    [InlineData("varbinary", "0x0102")]
    [InlineData("binary", "System.Byte[]")]
    [InlineData("image", "null")]
    [InlineData("timestamp", "System.Byte[]")]
    public async Task ABinaryValue_IsRefused_WhateverTheExpectedText(string typeName, string expected)
    {
        var evaluation = await SqlServerHelperProbe.EvaluateAsync(s_bytes, typeName, expected);

        Assert.NotNull(evaluation.Refusal);
        using var document = JsonDocument.Parse(evaluation.Refusal!);
        var body = document.RootElement.GetProperty("binaryColumn");
        Assert.Equal("v", body.GetProperty("column").GetString());
        Assert.Equal(expected, body.GetProperty("expected").GetString());
        Assert.Equal(typeName, body.GetProperty("typeName").GetString());
        Assert.False(document.RootElement.TryGetProperty("actual", out _));
        Assert.False(body.TryGetProperty("actual", out _));
    }

    [Fact]
    public async Task TheRefusal_NeverReportsTheClrTypeNameOutsideTheExpectedValue()
    {
        var evaluation = await SqlServerHelperProbe.EvaluateAsync(s_bytes, "varbinary", "System.Byte[]");

        using var document = JsonDocument.Parse(evaluation.Refusal!);
        var body = document.RootElement.GetProperty("binaryColumn");
        foreach (var property in body.EnumerateObject())
        {
            if (!string.Equals(property.Name, "expected", StringComparison.Ordinal))
            {
                Assert.DoesNotContain("System.Byte[]", property.Value.GetString(), StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData("varbinary")]
    [InlineData("binary")]
    [InlineData("image")]
    [InlineData("timestamp")]
    public async Task ABinaryColumnHoldingSqlNull_IsNotRefused_AndComparesAsNull(string typeName)
    {
        var evaluation = await SqlServerHelperProbe.EvaluateAsync(DBNull.Value, typeName, "null");

        Assert.Null(evaluation.Refusal);
        Assert.Equal("null", evaluation.Actual);
    }

    [Theory]
    [InlineData(42, "int")]
    [InlineData("abc", "varchar")]
    [InlineData(true, "bit")]
    public async Task ANonBinaryValue_IsNotRefused(object value, string typeName)
    {
        var evaluation = await SqlServerHelperProbe.EvaluateAsync(value, typeName);

        Assert.Null(evaluation.Refusal);
    }
}
