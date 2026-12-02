// A column the driver returns as a byte array never passes in db-assert.mysql: the step fails
// whatever text is expected, naming the column and the driver's type name, and the observation never
// reports System.Byte[] as the actual value. A binary column holding SQL NULL still compares as "null".
//
// These run the helper code the provider EMITS (MysqlHelperProbe). The refusal is one statement in
// the read-to-comparison stretch every relational helper shares (pinned by
// DbAssertHelperReadPathIdentityTests): it asks RefusalObservation and, when that returns an
// observation, fails the step before any text is compared. The real-server verdicts are pinned by
// DbAssertMysqlDockerTests.
using System.Text.Json;
using Xunit;

namespace Vouchfx.Steps.DbAssert.Mysql.Tests;

[Collection(MysqlPinCollectionDefinition.Name)]
public sealed class DbAssertMysqlBinaryColumnTests
{
    private static readonly byte[] s_bytes = { 0x01, 0x02 };

    [Theory]
    [InlineData("BLOB", "System.Byte[]")]
    [InlineData("BLOB", "null")]
    [InlineData("BLOB", "0x0102")]
    [InlineData("BINARY", "System.Byte[]")]
    [InlineData("VARBINARY", "null")]
    [InlineData("LONGBLOB", "System.Byte[]")]
    public async Task ABinaryValue_IsRefused_WhateverTheExpectedText(string typeName, string expected)
    {
        var evaluation = await MysqlHelperProbe.EvaluateAsync(s_bytes, typeName, expected);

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
        var evaluation = await MysqlHelperProbe.EvaluateAsync(s_bytes, "BLOB", "System.Byte[]");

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
    [InlineData("BLOB")]
    [InlineData("BINARY")]
    [InlineData("VARBINARY")]
    [InlineData("LONGBLOB")]
    public async Task ABinaryColumnHoldingSqlNull_IsNotRefused_AndComparesAsNull(string typeName)
    {
        var evaluation = await MysqlHelperProbe.EvaluateAsync(DBNull.Value, typeName, "null");

        Assert.Null(evaluation.Refusal);
        Assert.Equal("null", evaluation.Actual);
    }

    [Theory]
    [InlineData(42, "INT")]
    [InlineData("abc", "VARCHAR")]
    [InlineData(true, "BOOL")]
    [InlineData(1UL, "BIT")]
    public async Task ANonBinaryValue_IsNotRefused(object value, string typeName)
    {
        var evaluation = await MysqlHelperProbe.EvaluateAsync(value, typeName);

        Assert.Null(evaluation.Refusal);
    }
}
