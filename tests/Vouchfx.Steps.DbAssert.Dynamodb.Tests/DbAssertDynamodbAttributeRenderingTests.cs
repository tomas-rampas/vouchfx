// Pins how the emitted db-assert.dynamodb helper treats each DynamoDB attribute kind for an
// expect.item comparison. Each case compiles and runs the real emitted script against a loopback
// fake that answers GetItem with a hand-written wire response.
//
// Contract: S as-is; N as the number string the service returns (its normalised form, measured
// against dynamodb-local in the Docker tests); BOOL as "true"/"false"; NULL as the literal "null".
// An attribute of type B, SS, NS, BS, L or M (empty or not) and an attribute the item does not
// contain fail whatever the expected text is, with observations that carry names and a type code
// but never a value.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Vouchfx.Engine.Abstractions;
using Vouchfx.Engine.Compilation;
using Vouchfx.Sdk;
using Xunit;

namespace Vouchfx.Steps.DbAssert.Dynamodb.Tests;

public sealed class DbAssertDynamodbAttributeRenderingTests
{
    private const string StepId = "dyn-render";
    private const string Field = "f";

    private static readonly IReadOnlyList<string> s_additionalRefs = new[]
    {
        typeof(Amazon.DynamoDBv2.AmazonDynamoDBClient).Assembly.Location,
        typeof(Amazon.Runtime.BasicAWSCredentials).Assembly.Location,
        typeof(System.Text.Json.JsonSerializer).Assembly.Location,
        typeof(System.Text.RegularExpressions.Regex).Assembly.Location,
        typeof(System.Globalization.CultureInfo).Assembly.Location,
    };

    private sealed class StubCompileContext : ICompileContext
    {
        public string SuiteDirectory => Directory.GetCurrentDirectory();
        public string StepId => DbAssertDynamodbAttributeRenderingTests.StepId;
        public string SuiteNamespace => "Generated";
        public IReadOnlyDictionary<string, string> Captures { get; } =
            new Dictionary<string, string>(StringComparer.Ordinal);
        public IReadOnlyDictionary<string, CaptureExpr> CaptureExprs { get; } =
            new Dictionary<string, CaptureExpr>(StringComparer.Ordinal);
    }

    private static readonly string[] s_expectedTexts = { "null", "x" };
    private static readonly string[] s_itemAttributeNames = { "orderId", "status" };

    public static TheoryData<string, string> Kinds => new()
    {
        { "{\"S\":\"abc\"}", "abc" },
        { "{\"S\":\"\"}", "" },
        { "{\"N\":\"42\"}", "42" },
        { "{\"N\":\"42.5\"}", "42.5" },
        { "{\"BOOL\":true}", "true" },
        { "{\"BOOL\":false}", "false" },
        { "{\"NULL\":true}", "null" },
    };

    private static readonly string[] s_missingRoot = { "missingAttribute" };
    private static readonly string[] s_missingBody = { "attribute", "expected", "itemAttributes" };
    private static readonly string[] s_unsupportedRoot = { "unsupportedType" };
    private static readonly string[] s_unsupportedBody = { "attribute", "expected", "type" };

    public static TheoryData<string, string> UnsupportedKinds => new()
    {
        { "{\"B\":\"AQID\"}", "B" },
        { "{\"SS\":[\"a\",\"b\"]}", "SS" },
        { "{\"NS\":[\"1\",\"2\"]}", "NS" },
        { "{\"BS\":[\"AQID\"]}", "BS" },
        { "{\"L\":[{\"S\":\"secret\"},{\"N\":\"1\"}]}", "L" },
        { "{\"M\":{\"k\":{\"S\":\"secret\"}}}", "M" },
        { "{\"SS\":[]}", "SS" },
        { "{\"NS\":[]}", "NS" },
        { "{\"BS\":[]}", "BS" },
        { "{\"L\":[]}", "L" },
        { "{\"M\":{}}", "M" },
        { "{\"B\":\"\"}", "B" },
    };

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Attribute_RendersAsPinnedText(string attributeJson, string expectedActual)
    {
        var outcome = await RunAsync("{\"pk\":{\"S\":\"1\"},\"" + Field + "\":" + attributeJson + "}");

        Assert.Equal(Verdict.Fail, outcome.Verdict);
        Assert.Equal(expectedActual, ActualCell(outcome));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("x")]
    public async Task MissingAttribute_Fails_NamesTheItemsAttributesAndNoValue(string expected)
    {
        // Item { status: S "x", orderId: S } is written out of order so the sorted listing is checked;
        // the author misspells the attribute as "statuz".
        // The step used to render a missing attribute as "null", so expected "null" passed and
        // expected "x" gave a mismatch with actual "null".
        var outcome = await RunAsync(
            "{\"status\":{\"S\":\"x\"},\"orderId\":{\"S\":\"1001\"}}", expected, field: "statuz");

        Assert.Equal(Verdict.Fail, outcome.Verdict);
        using var doc = JsonDocument.Parse(outcome.Observation!);
        Assert.Equal(s_missingRoot, doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
        var body = doc.RootElement.GetProperty("missingAttribute");
        Assert.Equal(s_missingBody,
            body.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Equal("statuz", body.GetProperty("attribute").GetString());
        Assert.Equal(expected, body.GetProperty("expected").GetString());
        Assert.Equal(s_itemAttributeNames,
            body.GetProperty("itemAttributes").EnumerateArray().Select(e => e.GetString()).ToArray());
        // Names only: neither attribute's value (the "x" of status, the "1001" of orderId) appears
        // anywhere but in the expected text the author wrote.
        Assert.DoesNotContain("1001", outcome.Observation, StringComparison.Ordinal);
        var withoutExpected = outcome.Observation!.Replace(
            "\"expected\":" + JsonSerializer.Serialize(expected), string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("\"x\"", withoutExpected, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingAttribute_IsCheckedBeforeLaterExpectations()
    {
        // The first expectation fails, so the second (which would pass) never hides it, and the
        // reported attribute is the first missing one in declaration order.
        var outcome = await RunAsync(
            "{\"pk\":{\"S\":\"1\"},\"f\":{\"S\":\"abc\"}}",
            new[] { ("absent", "null"), ("f", "abc") });

        Assert.Equal(Verdict.Fail, outcome.Verdict);
        using var doc = JsonDocument.Parse(outcome.Observation!);
        Assert.Equal("absent", doc.RootElement.GetProperty("missingAttribute").GetProperty("attribute").GetString());
    }

    [Theory]
    [MemberData(nameof(UnsupportedKinds))]
    public async Task UnsupportedType_FailsForExpectedNullAndForExpectedText_AndReportsExactlyTheTypeCode(
        string attributeJson, string typeCode)
    {
        // The step used to render each of these as "null", so expected "null" passed and
        // expected "x" gave a mismatch with actual "null" and no type.
        foreach (var expected in s_expectedTexts)
        {
            var outcome = await RunAsync("{\"pk\":{\"S\":\"1\"},\"" + Field + "\":" + attributeJson + "}", expected);

            Assert.Equal(Verdict.Fail, outcome.Verdict);
            using var doc = JsonDocument.Parse(outcome.Observation!);
            Assert.Equal(s_unsupportedRoot, doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
            var body = doc.RootElement.GetProperty("unsupportedType");
            Assert.Equal(s_unsupportedBody,
                body.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
            Assert.Equal(Field, body.GetProperty("attribute").GetString());
            Assert.Equal(expected, body.GetProperty("expected").GetString());
            Assert.Equal(typeCode, body.GetProperty("type").GetString());
            Assert.False(doc.RootElement.TryGetProperty("actual", out _));
            Assert.DoesNotContain("secret", outcome.Observation, StringComparison.Ordinal);
            Assert.DoesNotContain("AQID", outcome.Observation, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task NullAttribute_PassesExpectedNull_AndFailsExpectedText_WithActualNull()
    {
        var item = "{\"pk\":{\"S\":\"1\"},\"" + Field + "\":{\"NULL\":true}}";

        var pass = await RunAsync(item, "null");
        Assert.Equal(Verdict.Pass, pass.Verdict);

        var fail = await RunAsync(item, "x");
        Assert.Equal(Verdict.Fail, fail.Verdict);
        Assert.Equal("null", ActualCell(fail));
    }

    [Fact]
    public async Task StringAttributeHoldingTheFourCharactersNull_PassesExpectedNull()
    {
        // The ambiguity with a NULL attribute is known and not resolved.
        var outcome = await RunAsync("{\"pk\":{\"S\":\"1\"},\"" + Field + "\":{\"S\":\"null\"}}", "null");

        Assert.Equal(Verdict.Pass, outcome.Verdict);
    }

    [Fact]
    public async Task EmptyStringAttribute_PassesExpectedEmptyString()
    {
        var outcome = await RunAsync("{\"pk\":{\"S\":\"1\"},\"" + Field + "\":{\"S\":\"\"}}", "");

        Assert.Equal(Verdict.Pass, outcome.Verdict);
    }

    [Theory]
    [InlineData("{\"S\":\"abc\"}", "abc")]
    [InlineData("{\"N\":\"42\"}", "42")]
    [InlineData("{\"BOOL\":true}", "true")]
    [InlineData("{\"BOOL\":false}", "false")]
    public async Task MatchingAttribute_Passes(string attributeJson, string expected)
    {
        var outcome = await RunAsync("{\"pk\":{\"S\":\"1\"},\"" + Field + "\":" + attributeJson + "}", expected);

        Assert.Equal(Verdict.Pass, outcome.Verdict);
        Assert.Equal("{\"exists\":true}", outcome.Observation);
    }

    [Fact]
    public async Task AbsentItem_IsReportedAbsent()
    {
        // An absent item: the response has no Item member, so the SDK reports none (null under
        // AWSSDK 4, empty under 3.7).
        var outcome = await RunAsync(itemJson: null);

        Assert.Equal(Verdict.Fail, outcome.Verdict);
        Assert.Equal("{\"exists\":false}", outcome.Observation);
    }

    [Fact]
    public async Task ItemWithNoAttributes_IsReportedAbsent()
    {
        // The other shape: an Item member that is present and empty ({"Item":{}}).
        var outcome = await RunAsync(itemJson: "{}");

        Assert.Equal(Verdict.Fail, outcome.Verdict);
        Assert.Equal("{\"exists\":false}", outcome.Observation);
    }

    [Theory]
    [InlineData(Fault.Close)]
    [InlineData(Fault.Reset)]
    public async Task DroppedOrResetConnection_IsOneGetItemRequestAndAnEnvironmentError(Fault fault)
    {
        // AWSSDK 4 retries a dropped or reset connection up to MaxStaleConnectionRetries (default
        // 10) times, whatever MaxErrorRetry says (MaxErrorRetry = 0 alone still gives 11 requests).
        // The helper sets MaxStaleConnectionRetries to 0, so exactly one request reaches the peer
        // and the engine-owned retry runner keeps the polling cadence. Both a clean close and an
        // RST after the status line are pinned.
        await using var peer = new GetItemPeer("{}", fault);
        var model = new DbAssertDynamodbModel("orders", "Orders", "{\"pk\":\"1\"}", new DynamoExpectation(true, null));
        var fragment = new DbAssertDynamodbProvider().Emit(model, new StubCompileContext());
        var compiled = RoslynScriptCompiler.CompileOnce(
            CsxAssembler.Assemble(new[] { (StepId, fragment) }).CsxSource, additionalReferencePaths: s_additionalRefs);
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [VarKeys.Connection("orders")] = "ServiceURL=" + peer.Url + ";AccessKey=local;SecretKey=local",
        };

        await RoslynScriptCompiler.RunIsolatedAsync(compiled, new ScriptGlobalVariables(vars));

        var outcome = Assert.IsType<StepOutcome>(vars[VarKeys.Outcome(CsxFragment.SanitiseId(StepId))]);
        Assert.Equal(Verdict.EnvironmentError, outcome.Verdict);
        Assert.Equal(1, peer.RequestCount);
    }

    public enum Fault { None, Close, Reset }

    private static string ActualCell(StepOutcome outcome)
    {
        using var doc = JsonDocument.Parse(outcome.Observation!);
        Assert.Equal(Field, doc.RootElement.GetProperty("field").GetString());
        return doc.RootElement.GetProperty("actual").GetString()!;
    }

    private static Task<StepOutcome> RunAsync(string? itemJson, string expected = "never-matches", string field = Field) =>
        RunAsync(itemJson, new[] { (field, expected) });

    private static async Task<StepOutcome> RunAsync(string? itemJson, (string Field, string Expected)[] expectations)
    {
        await using var peer = new GetItemPeer(itemJson is null ? "{}" : "{\"Item\":" + itemJson + "}");
        var item = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in expectations)
        {
            item[name] = value;
        }

        var model = new DbAssertDynamodbModel("orders", "Orders", "{\"pk\":\"1\"}", new DynamoExpectation(true, item));
        var fragment = new DbAssertDynamodbProvider().Emit(model, new StubCompileContext());
        var assembled = CsxAssembler.Assemble(new[] { (StepId, fragment) });
        var compiled = RoslynScriptCompiler.CompileOnce(assembled.CsxSource, additionalReferencePaths: s_additionalRefs);

        var vars = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [VarKeys.Connection("orders")] = "ServiceURL=" + peer.Url + ";AccessKey=local;SecretKey=local",
        };
        await RoslynScriptCompiler.RunIsolatedAsync(compiled, new ScriptGlobalVariables(vars));
        return Assert.IsType<StepOutcome>(vars[VarKeys.Outcome(CsxFragment.SanitiseId(StepId))]);
    }

    /// <summary>Answers every request with one fixed DynamoDB JSON body.</summary>
    private sealed class GetItemPeer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly byte[] _body;
        private readonly Fault _fault;
        private readonly ConcurrentBag<Task> _handlers = new();
        private readonly Task _accept;
        private int _requestCount;

        public string Url { get; }

        public int RequestCount => Volatile.Read(ref _requestCount);

        public GetItemPeer(string body, Fault fault = Fault.None)
        {
            _fault = fault;
            _body = Encoding.UTF8.GetBytes(body);
            _listener.Start();
            Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port;
            _accept = AcceptAsync();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _handlers.Add(HandleAsync(client));
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (SocketException) when (_stop.IsCancellationRequested) { }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var seen = new List<byte>();
                    var one = new byte[1];
                    while (seen.Count < 65536)
                    {
                        if (await stream.ReadAsync(one, _stop.Token) == 0) return;
                        seen.Add(one[0]);
                        if (seen.Count >= 4 && Encoding.ASCII.GetString(seen.TakeLast(4).ToArray()) == "\r\n\r\n") break;
                    }

                    Interlocked.Increment(ref _requestCount);

                    // Drain the request body so the client is never reset mid-write.
                    var head = Encoding.ASCII.GetString(seen.ToArray());
                    var marker = "Content-Length:";
                    var at = head.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                    if (at >= 0)
                    {
                        var end = head.IndexOf('\r', at);
                        var length = int.Parse(head.AsSpan(at + marker.Length, end - at - marker.Length).Trim(),
                            System.Globalization.CultureInfo.InvariantCulture);
                        var buffer = new byte[length];
                        var read = 0;
                        while (read < length)
                        {
                            var n = await stream.ReadAsync(buffer.AsMemory(read), _stop.Token);
                            if (n == 0) return;
                            read += n;
                        }
                    }

                    if (_fault != Fault.None)
                    {
                        // A parsed status line stops HttpClient's own transparent pre-response retry.
                        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n"), _stop.Token);
                        // A reset sends an RST (zero-timeout linger) instead of a FIN.
                        if (_fault == Fault.Reset) client.LingerState = new LingerOption(true, 0);
                        return;
                    }

                    var header = "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: application/x-amz-json-1.0\r\n" +
                        "x-amzn-RequestId: fixture\r\nContent-Length: " + _body.Length + "\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(header), _stop.Token);
                    await stream.WriteAsync(_body, _stop.Token);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
                catch (IOException) { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            await _accept;
            await Task.WhenAll(_handlers);
            _stop.Dispose();
        }
    }
}
