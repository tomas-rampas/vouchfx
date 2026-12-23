using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Vouchfx.Engine.Orchestration.Tests;

/// <summary>
/// Source census over the calls that connect <see cref="StartupReadinessReporter"/> to a topology
/// start.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="StartupReadinessReporterTests"/> calls the reporter directly, so it stays green when a
/// production call is removed: no ready line, no last error, or health-check errors hidden for the
/// whole run. The real call sites need containers to execute; this census reads them instead.
/// </para>
/// <para>
/// It checks that each call is present and in order, not that it runs. The last-error call sits
/// under a test of the caller's token, and a syntax census cannot judge that condition. Every rule
/// asserts that it found its subject before it judges it.
/// </para>
/// </remarks>
public sealed class StartupReadinessWiringCensusTests
{
    private const string Wait = "WaitForResourceHealthyAsync";

    [Theory]
    [InlineData("SuiteTopology.cs", "SuiteTopology", 1)]
    [InlineData("StubTopology.cs", "StubTopology", 2)]
    public void PostStartRegion_HoldsTheExpectedGateWaits(string fileName, string typeName, int expected)
    {
        Assert.Equal(expected, InvocationsOf(PostStartTry(fileName, typeName).Block, Wait).Count);
    }

    [Fact]
    public void DependencyGates_ReportReadyAfterTheWait_AndTheServiceGateDoesNot()
    {
        AssertReportsReadyAfterTheWait(
            Assert.Single(InvocationsOf(PostStartTry("SuiteTopology.cs", "SuiteTopology").Block, Wait)));

        var stubWaits = InvocationsOf(PostStartTry("StubTopology.cs", "StubTopology").Block, Wait);
        AssertReportsReadyAfterTheWait(Assert.Single(stubWaits, w => WaitsFor(w, "appdb")));

        // A service under test is gated too, but gets no ready line.
        var serviceGate = InnermostTry(Assert.Single(stubWaits, w => WaitsFor(w, "web")));
        Assert.Empty(InvocationsOf(serviceGate.Block, "ReportGatePassed"));
    }

    [Theory]
    [InlineData("SuiteTopology.cs", "SuiteTopology", 1)]
    [InlineData("StubTopology.cs", "StubTopology", 2)]
    public void GateCatches_FlushThenAttachTheLastErrorThenClassify(
        string fileName, string typeName, int expected)
    {
        var waits = InvocationsOf(PostStartTry(fileName, typeName).Block, Wait);
        Assert.Equal(expected, waits.Count);

        foreach (var wait in waits)
        {
            var clause = Assert.Single(
                InnermostTry(wait).Catches,
                c => FirstInvocationPosition(c, "Classify").HasValue);

            var flush = FirstInvocationPosition(clause, "FlushDiagnosticsAsync");
            var attach = FirstInvocationPosition(clause, "AttachLastHealthCheckError");
            var classify = FirstInvocationPosition(clause, "Classify");

            // A missing call is null, and a comparison with null is false.
            Assert.True(
                flush < attach && attach < classify,
                $"the gate catch at {fileName} line {LineOf(clause)} must call FlushDiagnosticsAsync, "
                + "AttachLastHealthCheckError and Classify in that order. The classifier reads the "
                + "last health-check error off the exception, so attaching it later, or not at all, "
                + "leaves it out of the environment error.");
        }
    }

    [Theory]
    [InlineData("SuiteTopology.cs", "SuiteTopology", new[] { "ResolveServices", "ConfirmAsync", "ApplySeedAsync" })]
    [InlineData("StubTopology.cs", "StubTopology", new string[0])]
    public void StartupIsMarkedCompleted_AfterTheLastGateAndBeforeWhatFollows(
        string fileName, string typeName, string[] laterCalls)
    {
        var block = PostStartTry(fileName, typeName).Block;

        // Searched at any depth, so that an early call inside the gate loop is refused as well.
        var marks = InvocationsOf(block, "MarkStartupCompleted");
        Assert.True(
            marks.Count == 1,
            $"expected one MarkStartupCompleted call in {fileName}'s post-start region, found "
            + marks.Count.ToString(CultureInfo.InvariantCulture)
            + ". Without it every health-check error stays hidden for the whole run.");

        var mark = marks[0].Parent as ExpressionStatementSyntax;
        Assert.NotNull(mark);
        Assert.Same(block, mark.Parent);
        var markIndex = block.Statements.IndexOf(mark);

        Assert.All(
            StatementIndexesOf(block, Wait),
            i => Assert.True(i < markIndex, $"{fileName} marks start-up completed before its last gate."));

        foreach (var call in laterCalls)
        {
            Assert.All(
                StatementIndexesOf(block, call),
                i => Assert.True(markIndex < i, $"{fileName} marks start-up completed after {call}."));
        }

        var handOver = Assert.Single(
            block.Statements.OfType<ReturnStatementSyntax>(), r => Creates(r, typeName));
        Assert.True(
            markIndex < block.Statements.IndexOf(handOver),
            $"{fileName} marks start-up completed after it returns the topology.");
    }

    [Fact]
    public void HeadlessTopology_BindsTheLoggerRegistersTheFilterAndHandsTheReporterOver()
    {
        var constructor = Assert.Single(
            Parse("HeadlessTopology.cs").DescendantNodes().OfType<ConstructorDeclarationSyntax>(),
            c => c.Modifiers.Any(SyntaxKind.PrivateKeyword)
                && c.ParameterList.Parameters.Any(
                    p => p.Type?.ToString() == nameof(StartupReadinessReporter)));
        Assert.True(
            InvocationsOf(constructor, "BindLogger").Count == 1,
            "HeadlessTopology's constructor must call BindLogger once: without a logger the "
            + "reporter writes no ready line.");

        var start = PublicStartAsync("HeadlessTopology.cs");
        Assert.Single(
            InvocationsOf(start, "Register"),
            i => i.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.Text: "readiness" },
            });

        var handOver = Assert.Single(
            start.DescendantNodes().OfType<ReturnStatementSyntax>(),
            r => Creates(r, "HeadlessTopology"));
        var creation = (ObjectCreationExpressionSyntax)handOver.Expression!;
        Assert.NotNull(creation.ArgumentList);
        Assert.Contains(creation.ArgumentList.Arguments, a => a.ToString() == "readiness");
    }

    [Fact]
    public void HeadlessTopology_AttachLastHealthCheckError_PassesTheResourcesHealthReportsOn()
    {
        var method = Assert.Single(
            Parse("HeadlessTopology.cs").DescendantNodes().OfType<MethodDeclarationSyntax>(),
            m => m.Identifier.Text == "AttachLastHealthCheckError");

        var read = Assert.Single(InvocationsOf(method, "TryGetCurrentState"));
        Assert.Equal("resourceName", read.ArgumentList.Arguments[0].ToString());

        var attach = Assert.Single(InvocationsOf(method, "AttachLastError"));
        Assert.Equal("StartupReadinessReporter.AttachLastError", attach.Expression.ToString());
        Assert.Equal(2, attach.ArgumentList.Arguments.Count);
        Assert.Equal("failure", attach.ArgumentList.Arguments[0].ToString());
        Assert.EndsWith(
            ".Snapshot.HealthReports",
            attach.ArgumentList.Arguments[1].ToString(),
            StringComparison.Ordinal);
    }

    // -----------------------------------------------------------------------
    // Rule helpers
    // -----------------------------------------------------------------------

    private static void AssertReportsReadyAfterTheWait(InvocationExpressionSyntax wait)
    {
        var block = InnermostTry(wait).Block;
        var waitIndex = Assert.Single(StatementIndexesOf(block, Wait));

        Assert.True(
            block.Statements
                .Skip(waitIndex + 1)
                .OfType<ExpressionStatementSyntax>()
                .Any(s => s.Expression is InvocationExpressionSyntax i && NameOf(i) == "ReportGatePassed"),
            $"the dependency gate at line {LineOf(wait)} of {Path.GetFileName(wait.SyntaxTree.FilePath)} "
            + "is not followed by ReportGatePassed in the same block, so the dependency gets no "
            + "ready line.");
    }

    /// <summary>The innermost <c>try</c> whose own block, not a catch, holds the node.</summary>
    private static TryStatementSyntax InnermostTry(SyntaxNode node) =>
        node.Ancestors()
            .OfType<TryStatementSyntax>()
            .First(t => t.Block.Span.Contains(node.Span));

    private static bool WaitsFor(InvocationExpressionSyntax wait, string resourceName) =>
        wait.ArgumentList.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax literal
        && literal.Token.ValueText == resourceName;

    private static bool Creates(ReturnStatementSyntax statement, string typeName) =>
        statement.Expression is ObjectCreationExpressionSyntax creation
        && creation.Type.ToString() == typeName;

    private static List<InvocationExpressionSyntax> InvocationsOf(SyntaxNode node, string methodName) =>
        node.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Where(i => NameOf(i) == methodName)
            .ToList();

    /// <summary>
    /// The indexes of the block's own statements that contain a call to the method, at any depth.
    /// Fails when there is none, so that no ordering rule passes on an empty set.
    /// </summary>
    private static List<int> StatementIndexesOf(BlockSyntax block, string methodName)
    {
        var indexes = Enumerable.Range(0, block.Statements.Count)
            .Where(i => InvocationsOf(block.Statements[i], methodName).Count > 0)
            .ToList();

        Assert.True(
            indexes.Count > 0,
            $"no statement calls {methodName} any more - re-aim this census rather than deleting it.");
        return indexes;
    }

    private static string LineOf(SyntaxNode node) =>
        (node.SyntaxTree.GetLineSpan(node.Span).StartLinePosition.Line + 1)
            .ToString(CultureInfo.InvariantCulture);

    // -----------------------------------------------------------------------
    // Syntax helpers, adapted from DcpArmingWindowCensusTests
    // -----------------------------------------------------------------------

    /// <summary>
    /// The one <c>try</c> that returns a <paramref name="typeName"/>: everything between
    /// <c>HeadlessTopology.StartAsync</c> returning and the topology reaching its caller.
    /// </summary>
    private static TryStatementSyntax PostStartTry(string fileName, string typeName)
    {
        var candidates = Parse(fileName).DescendantNodes()
            .OfType<TryStatementSyntax>()
            .Where(t => t.Block.DescendantNodes()
                .OfType<ReturnStatementSyntax>()
                .Any(r => Creates(r, typeName)))
            .ToList();

        Assert.True(
            candidates.Count == 1,
            $"expected exactly one try block in {fileName} returning a {typeName}; found "
            + candidates.Count.ToString(CultureInfo.InvariantCulture)
            + ". The post-start region moved - re-aim this census rather than deleting it.");

        return candidates[0];
    }

    private static MethodDeclarationSyntax PublicStartAsync(string fileName) =>
        Parse(fileName)
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.Text == "StartAsync"
                && m.Modifiers.Any(SyntaxKind.PublicKeyword));

    private static int? FirstInvocationPosition(SyntaxNode node, string methodName) =>
        InvocationsOf(node, methodName).FirstOrDefault()?.SpanStart;

    private static string? NameOf(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        MemberAccessExpressionSyntax m => m.Name.Identifier.Text,
        IdentifierNameSyntax i => i.Identifier.Text,
        MemberBindingExpressionSyntax b => b.Name.Identifier.Text,
        _ => null,
    };

    private static CompilationUnitSyntax Parse(string fileName)
    {
        var path = Path.Combine(
            RepositoryRoot(), "src", "Engine", "Vouchfx.Engine.Orchestration", fileName);

        // The file name only: an absolute host path does not belong in a public job log.
        Assert.True(File.Exists(path), $"census target moved or was renamed: {fileName}");

        return (CompilationUnitSyntax)CSharpSyntaxTree
            .ParseText(File.ReadAllText(path), path: path)
            .GetRoot();
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "vouchfx.sln")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir.FullName;
    }
}
