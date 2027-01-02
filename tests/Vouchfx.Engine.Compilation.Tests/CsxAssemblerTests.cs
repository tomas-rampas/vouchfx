// S03-B-04 — CsxAssembler tests.
//
// Validates the production CSX splice/dedup logic promoted from the test-helper
// pattern (seen in ReferenceProviderEndToEndTests / HttpRestEmitTests) into the
// permanent CsxAssembler type in Vouchfx.Engine.Compilation.
//
// Covers:
//   • using dedup with first-seen order preserved
//   • identical helper dedup (keep one copy)
//   • same helper class name / different body → CsxAssemblyException
//   • statement blocks concatenated in step order
//   • inline-using guard (bare namespaces only)
//   • no "using var" in assembled output
//   • end-to-end: assembled script compiles once and runs via collectible ALC
//   • CompileScenario sugar helper round-trip
//   • a step with an unmet upstream capture is skipped as Inconclusive
//   • a failed step stops the scenario when its plan opts in, as the YAML pipeline does
//   • the later steps of a direct caller run after a failed step
using Vouchfx.Engine.Abstractions;
using Vouchfx.Engine.Abstractions.Secrets;
using Vouchfx.Engine.Abstractions.Traces;
using Vouchfx.Engine.Abstractions.Webhooks;
using Vouchfx.Engine.Compilation;
using Vouchfx.Sdk;
using Xunit;

namespace Vouchfx.Engine.Compilation.Tests;

/// <summary>
/// S03-B-04: unit tests for <see cref="CsxAssembler"/> and the
/// <see cref="RoslynScriptCompiler.CompileScenario"/> convenience helper.
/// </summary>
public sealed class CsxAssemblerTests
{
    // ── static arrays shared across tests (avoids CA1861) ─────────────────────

    private static readonly string[] SystemOnly = new[] { "System" };
    private static readonly string[] SystemAndText = new[] { "System", "System.Text" };
    private static readonly string[] SystemAndLinq = new[] { "System", "System.Linq" };
    private static readonly string[] AlphaHelpers = new[] { "internal static class Alpha_Helpers { }" };
    private static readonly string[] BetaHelpers = new[] { "internal static class Beta_Helpers { }" };
    private static readonly string[] EmptyStrings = Array.Empty<string>();

    private static readonly string[] SharedHelperArray = new[]
    {
        "internal static class Shared_Helpers { public static int Echo(int v) => v; }",
    };

    private static readonly string[] FooHelperV1Array = new[]
    {
        "internal static class Foo_Helpers { public static int A() => 1; }",
    };

    private static readonly string[] FooHelperV2Array = new[]
    {
        "internal static class Foo_Helpers { public static int B() => 2; }",
    };

    // Inline using directive (violates §13.3.1 — not a bare namespace).
    private static readonly string[] InlineUsingArray = new[] { "using System;" };

    // ── helpers ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Builds a minimal <see cref="CsxFragment"/> that writes <c>1</c> into
    /// <c>Vars[&quot;step_&lt;sanitisedId&gt;&quot;]</c> and declares a tiny prefixed
    /// helper class so the helper-dedup paths are exercised as well.
    /// </summary>
    private static CsxFragment MakeFragment(
        string stepId,
        string helperClassName,
        IReadOnlyList<string>? extraUsings = null)
    {
        var sanitised = CsxFragment.SanitiseId(stepId);
        var usings = new List<string> { "System", "System.Collections.Generic" };
        if (extraUsings is not null)
            usings.AddRange(extraUsings);

        // The statement block uses the $$"""…""" raw-string form (C# 11, §13.3.1).
        // Single { / } = literal brace; {{expr}} = interpolation hole.
        var block = $$"""
            {
                Vars["step_{{sanitised}}"] = 1;
            }
            """;

        var helper = $"internal static class {helperClassName} {{ public static int Echo(int v) => v; }}";

        return new CsxFragment(
            RequiredUsings: usings,
            RequiredHelpers: new[] { helper },
            StatementBlock: block);
    }

    // ── Assemble_MultipleSteps_DedupsUsings_Ordered ────────────────────────────

    /// <summary>
    /// Two fragments share <c>System</c> and each adds a unique using.
    /// The assembled source must contain each <c>using X;</c> exactly once,
    /// in first-seen order.
    /// </summary>
    [Fact]
    public void Assemble_MultipleSteps_DedupsUsings_Ordered()
    {
        var frag1 = new CsxFragment(
            RequiredUsings: SystemAndText,
            RequiredHelpers: AlphaHelpers,
            StatementBlock: "{ }");

        var frag2 = new CsxFragment(
            RequiredUsings: SystemAndLinq,      // "System" is a duplicate
            RequiredHelpers: BetaHelpers,
            StatementBlock: "{ }");

        var steps = new (string StepId, CsxFragment Fragment)[]
        {
            ("step-a", frag1),
            ("step-b", frag2),
        };

        var assembled = CsxAssembler.Assemble(steps);

        // Each using appears exactly once.
        Assert.Equal(1, CountOccurrences(assembled.CsxSource, "using System;"));
        Assert.Equal(1, CountOccurrences(assembled.CsxSource, "using System.Text;"));
        Assert.Equal(1, CountOccurrences(assembled.CsxSource, "using System.Linq;"));

        // First-seen order: System before System.Text before System.Linq.
        var idxSystem = assembled.CsxSource.IndexOf("using System;", StringComparison.Ordinal);
        var idxText = assembled.CsxSource.IndexOf("using System.Text;", StringComparison.Ordinal);
        var idxLinq = assembled.CsxSource.IndexOf("using System.Linq;", StringComparison.Ordinal);

        Assert.True(idxSystem < idxText, "System must appear before System.Text (first-seen order).");
        Assert.True(idxText < idxLinq, "System.Text must appear before System.Linq (first-seen order).");
    }

    // ── Assemble_DedupsIdenticalHelpers ───────────────────────────────────────

    /// <summary>
    /// Two fragments with a byte-identical helper class → the class appears once.
    /// </summary>
    [Fact]
    public void Assemble_DedupsIdenticalHelpers()
    {
        var frag1 = new CsxFragment(
            RequiredUsings: SystemOnly,
            RequiredHelpers: SharedHelperArray,
            StatementBlock: "{ }");

        var frag2 = new CsxFragment(
            RequiredUsings: SystemOnly,
            RequiredHelpers: SharedHelperArray,     // identical source
            StatementBlock: "{ }");

        var assembled = CsxAssembler.Assemble(new (string, CsxFragment)[]
        {
            ("s1", frag1),
            ("s2", frag2),
        });

        Assert.Equal(1, CountOccurrences(assembled.CsxSource, "static class Shared_Helpers"));
    }

    // ── Assemble_SameHelperClassNameDifferentBody_Throws ──────────────────────

    /// <summary>
    /// Two fragments declare <c>static class Foo_Helpers</c> with different bodies.
    /// This is a provider collision; the assembler must throw
    /// <see cref="CsxAssemblyException"/>.
    /// </summary>
    [Fact]
    public void Assemble_SameHelperClassNameDifferentBody_Throws()
    {
        var frag1 = new CsxFragment(
            RequiredUsings: SystemOnly,
            RequiredHelpers: FooHelperV1Array,
            StatementBlock: "{ }");

        var frag2 = new CsxFragment(
            RequiredUsings: SystemOnly,
            RequiredHelpers: FooHelperV2Array,
            StatementBlock: "{ }");

        Assert.Throws<CsxAssemblyException>(
            () => CsxAssembler.Assemble(new (string, CsxFragment)[]
            {
                ("s1", frag1),
                ("s2", frag2),
            }));
    }

    // ── Assemble_ConcatenatesStatementBlocksInOrder ───────────────────────────

    /// <summary>
    /// The assembled source must contain each block in the input step order.
    /// Sentinel comments inside each block are used as markers.
    /// </summary>
    [Fact]
    public void Assemble_ConcatenatesStatementBlocksInOrder()
    {
        var frag1 = new CsxFragment(
            RequiredUsings: EmptyStrings,
            RequiredHelpers: EmptyStrings,
            StatementBlock: "{ /* BLOCK_ONE */ }");

        var frag2 = new CsxFragment(
            RequiredUsings: EmptyStrings,
            RequiredHelpers: EmptyStrings,
            StatementBlock: "{ /* BLOCK_TWO */ }");

        var frag3 = new CsxFragment(
            RequiredUsings: EmptyStrings,
            RequiredHelpers: EmptyStrings,
            StatementBlock: "{ /* BLOCK_THREE */ }");

        var assembled = CsxAssembler.Assemble(new (string, CsxFragment)[]
        {
            ("s1", frag1),
            ("s2", frag2),
            ("s3", frag3),
        });

        var src = assembled.CsxSource;
        var idx1 = src.IndexOf("BLOCK_ONE", StringComparison.Ordinal);
        var idx2 = src.IndexOf("BLOCK_TWO", StringComparison.Ordinal);
        var idx3 = src.IndexOf("BLOCK_THREE", StringComparison.Ordinal);

        Assert.True(idx1 >= 0, "BLOCK_ONE not found.");
        Assert.True(idx2 >= 0, "BLOCK_TWO not found.");
        Assert.True(idx3 >= 0, "BLOCK_THREE not found.");
        Assert.True(idx1 < idx2, "BLOCK_ONE must precede BLOCK_TWO.");
        Assert.True(idx2 < idx3, "BLOCK_TWO must precede BLOCK_THREE.");
    }

    // ── Assemble_RejectsInlineUsingInRequiredUsings ───────────────────────────

    /// <summary>
    /// A <see cref="CsxFragment.RequiredUsings"/> entry of <c>"using System;"</c>
    /// is an inline directive, not a bare namespace.  The assembler must throw
    /// <see cref="CsxAssemblyException"/>.
    /// </summary>
    [Fact]
    public void Assemble_RejectsInlineUsingInRequiredUsings()
    {
        var badFrag = new CsxFragment(
            RequiredUsings: InlineUsingArray,          // violates §13.3.1
            RequiredHelpers: EmptyStrings,
            StatementBlock: "{ }");

        Assert.Throws<CsxAssemblyException>(
            () => CsxAssembler.Assemble(new (string, CsxFragment)[] { ("s1", badFrag) }));
    }

    // ── Assemble_OutputContainsNoUsingVar ─────────────────────────────────────

    /// <summary>
    /// The assembled output must not contain <c>using var</c> for standard
    /// fragments produced by <see cref="MakeFragment"/>.
    /// §13.3.1: <c>using var</c> is a parse error in a Roslyn script body.
    /// </summary>
    [Fact]
    public void Assemble_OutputContainsNoUsingVar()
    {
        var frag1 = MakeFragment("step-one", "StepOne_Helpers");
        var frag2 = MakeFragment("step-two", "StepTwo_Helpers");

        var assembled = CsxAssembler.Assemble(new (string, CsxFragment)[]
        {
            ("step-one", frag1),
            ("step-two", frag2),
        });

        Assert.DoesNotContain("using var", assembled.CsxSource, StringComparison.Ordinal);
    }

    // ── Assemble_CompilesAndRunsEndToEnd (B-04 proof) ─────────────────────────

    /// <summary>
    /// End-to-end B-04 proof: two <see cref="CsxFragment"/>s are assembled by
    /// <see cref="CsxAssembler.Assemble(IReadOnlyList{ValueTuple{string, CsxFragment}})"/>, compiled once by
    /// <see cref="RoslynScriptCompiler.CompileOnce"/>, and run through the
    /// collectible ALC via <see cref="RoslynScriptCompiler.RunIsolatedAsync"/>.
    /// Both steps' <c>Vars</c> keys must be written, confirming the multi-step
    /// assembled script runs through the delegate successfully.
    /// </summary>
    [Fact]
    public async Task Assemble_CompilesAndRunsEndToEnd()
    {
        // ── Arrange ───────────────────────────────────────────────────────────
        var frag1 = MakeFragment("step-alpha", "Alpha_Helpers");
        var frag2 = MakeFragment("step-beta", "Beta_Helpers");

        // ── Act: assemble ─────────────────────────────────────────────────────
        var assembled = CsxAssembler.Assemble(new (string, CsxFragment)[]
        {
            ("step-alpha", frag1),
            ("step-beta", frag2),
        });

        Assert.Equal(2, assembled.StepIds.Count);
        Assert.Equal("step-alpha", assembled.StepIds[0]);
        Assert.Equal("step-beta", assembled.StepIds[1]);

        // Guard: no "using var" in the assembled source.
        Assert.DoesNotContain("using var", assembled.CsxSource, StringComparison.Ordinal);

        // ── Act: compile once + run ───────────────────────────────────────────
        var compiled = RoslynScriptCompiler.CompileOnce(assembled.CsxSource);
        Assert.NotEmpty(compiled.Image);

        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);
        var globals = new ScriptGlobalVariables(vars);

        await RoslynScriptCompiler.RunIsolatedAsync(compiled, globals);

        // ── Assert ────────────────────────────────────────────────────────────
        // MakeFragment writes Vars["step_<sanitised-id>"] = 1.
        // "step-alpha" → "step_alpha", "step-beta" → "step_beta".
        Assert.True(globals.Vars.ContainsKey("step_step_alpha"),
            $"Expected key 'step_step_alpha'. Actual keys: [{string.Join(", ", globals.Vars.Keys)}]");
        Assert.True(globals.Vars.ContainsKey("step_step_beta"),
            $"Expected key 'step_step_beta'. Actual keys: [{string.Join(", ", globals.Vars.Keys)}]");

        Assert.Equal(1, globals.Vars["step_step_alpha"]);
        Assert.Equal(1, globals.Vars["step_step_beta"]);
    }

    // ── CompileScenario_ReturnsStepIdsAndRunnableImage ────────────────────────

    /// <summary>
    /// <see cref="RoslynScriptCompiler.CompileScenario"/> must return a
    /// <see cref="CompiledScenario"/> whose <see cref="CompiledScenario.StepIds"/>
    /// matches the assembled input and whose <see cref="CompiledScenario.Compiled"/>
    /// image is executable via <see cref="RoslynScriptCompiler.RunIsolatedAsync"/>.
    /// </summary>
    [Fact]
    public async Task CompileScenario_ReturnsStepIdsAndRunnableImage()
    {
        var frag = MakeFragment("gamma", "Gamma_Helpers");

        var assembled = CsxAssembler.Assemble(new (string, CsxFragment)[] { ("gamma", frag) });

        // ── Act ───────────────────────────────────────────────────────────────
        var scenario = RoslynScriptCompiler.CompileScenario(assembled);

        // ── Assert: StepIds round-trip ────────────────────────────────────────
        Assert.Equal(assembled.StepIds, scenario.StepIds);

        // ── Assert: image is runnable ─────────────────────────────────────────
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);
        var globals = new ScriptGlobalVariables(vars);

        await RoslynScriptCompiler.RunIsolatedAsync(scenario.Compiled, globals);

        Assert.True(globals.Vars.ContainsKey("step_gamma"),
            $"Expected key 'step_gamma'. Actual keys: [{string.Join(", ", globals.Vars.Keys)}]");
    }

    // ── Unmet upstream capture (§12.1) ────────────────────────────────────────

    /// <summary>
    /// A step whose captured dependency is absent is not executed: its block leaves no side
    /// effect, and the Inconclusive outcome names the variable and the step that should have
    /// captured it. The step after it, which depends on nothing, still runs.
    /// </summary>
    [Fact]
    public async Task Assemble_StepUsingUnmetCapture_IsInconclusiveAndNotExecuted()
    {
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal) { ["present"] = "x" };

        await RunAsync(
            vars,
            sink: null,
            DependentPlan(
                "use-order",
                retry: false,
                timeoutMs: null,
                new StepCaptureDependency("present", "first-step"),
                new StepCaptureDependency("orderId", "create-order"),
                new StepCaptureDependency("alsoMissing", "other-step")),
            DependentPlan("independent", retry: false, timeoutMs: null));

        Assert.False(vars.ContainsKey("ran_use_order"));
        AssertSkipped(vars, "use_order", "orderId", "create-order");
        Assert.Equal(true, vars["ran_independent"]);
    }

    /// <summary>
    /// Skips chain: a skipped step writes none of its captures, so a step that depends on one
    /// of them is skipped too, and names the skipped step as the origin.
    /// </summary>
    [Fact]
    public async Task Assemble_StepUsingCaptureOfASkippedStep_IsSkippedToo()
    {
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);

        await RunAsync(
            vars,
            sink: null,
            DependentPlan(
                "use-order", retry: false, timeoutMs: null, new StepCaptureDependency("orderId", "create-order")),
            DependentPlan(
                "use-result", retry: false, timeoutMs: null, new StepCaptureDependency("ran_use_order", "use-order")));

        AssertSkipped(vars, "use_order", "orderId", "create-order");
        AssertSkipped(vars, "use_result", "ran_use_order", "use-order");
        Assert.False(vars.ContainsKey("ran_use_result"));
    }

    /// <summary>
    /// A step runs when its dependency has a value, the empty string included, and when it has
    /// no dependency at all; without one the assembled source carries no guard.
    /// </summary>
    [Theory]
    [InlineData("ord-1", false)]
    [InlineData("", false)]
    [InlineData("ord-1", true)]
    public async Task Assemble_StepWithoutUnmetCapture_StillExecutes(string captured, bool retry)
    {
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal) { ["orderId"] = captured };
        var independent = DependentPlan("independent", retry, timeoutMs: null);

        await RunAsync(
            vars,
            sink: null,
            DependentPlan(
                "use-order", retry, timeoutMs: null, new StepCaptureDependency("orderId", "create-order")),
            independent);

        foreach (var safeId in new[] { "use_order", "independent" })
        {
            Assert.Equal(true, vars["ran_" + safeId]);
            var outcome = Assert.IsType<StepOutcome>(vars[VarKeys.Outcome(safeId)]);
            Assert.Equal(Verdict.Pass, outcome.Verdict);
        }

        Assert.DoesNotContain(
            "upstream-capture-unmet",
            CsxAssembler.Assemble(new[] { independent }).CsxSource,
            StringComparison.Ordinal);
    }

    /// <summary>A skipped RETRY step never polls: no block run and no attempts entry.</summary>
    [Fact]
    public async Task Assemble_RetryStepUsingUnmetCapture_NeverPolls()
    {
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);

        await RunAsync(
            vars,
            sink: null,
            DependentPlan(
                "use-order", retry: true, timeoutMs: 5000, new StepCaptureDependency("orderId", "create-order")));

        Assert.False(vars.ContainsKey("ran_use_order"));
        Assert.False(vars.ContainsKey(VarKeys.Attempts("use_order")));
        AssertSkipped(vars, "use_order", "orderId", "create-order");
    }

    /// <summary>
    /// A null value is unmet, and the declared timeout plays no part: the observation is the
    /// unmet capture, not <c>step-timeout</c>.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(5000L)]
    public async Task Assemble_StepUsingNullCapture_IsSkippedWithoutArmingTheTimeout(long? timeoutMs)
    {
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal) { ["orderId"] = null };

        await RunAsync(
            vars,
            sink: null,
            DependentPlan(
                "use-order", retry: false, timeoutMs, new StepCaptureDependency("orderId", "create-order")));

        Assert.False(vars.ContainsKey("ran_use_order"));
        AssertSkipped(vars, "use_order", "orderId", "create-order");
    }

    /// <summary>
    /// The live sink sees a skipped step start once and complete once, with the outcome that
    /// <c>Vars</c> holds, and sees no attempt.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Assemble_SkippedStep_ReportsOneStartAndOneCompletion(bool retry)
    {
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);
        var sink = new RecordingSink();

        await RunAsync(
            vars,
            sink,
            DependentPlan(
                "use-order", retry, timeoutMs: 5000, new StepCaptureDependency("orderId", "create-order")));

        Assert.Equal(SkippedStepEvents, sink.Events);
        Assert.Same(vars[VarKeys.Outcome("use_order")], sink.Completed);
    }

    /// <summary>
    /// A run cancelled as the previous step completes stops there: the step with the unmet
    /// capture is neither started nor recorded as skipped.
    /// </summary>
    [Fact]
    public async Task Assemble_StepUsingUnmetCapture_InCancelledRun_IsNotRecordedAsSkipped()
    {
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);
        using var cancellation = new CancellationTokenSource();
        var sink = new RecordingSink { CancelOnCompletion = cancellation };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(
            vars,
            sink,
            cancellation.Token,
            DependentPlan("independent", retry: false, timeoutMs: null),
            DependentPlan(
                "use-order", retry: false, timeoutMs: null, new StepCaptureDependency("orderId", "create-order"))));

        Assert.Equal(CancelledRunEvents, sink.Events);
        Assert.False(vars.ContainsKey(VarKeys.Outcome("use_order")));
    }

    // ── Failed step stops the scenario (§4 continueOnFailure, §12.1) ──────────

    /// <summary>
    /// A Fail stops the scenario: no later step is executed, and each one is Inconclusive and
    /// names the step that failed, not the skipped step before it. A later step's own
    /// <c>continueOnFailure</c> does not make it run.
    /// </summary>
    [Fact]
    public async Task Assemble_FailedStep_DoesNotRunLaterSteps()
    {
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);

        await RunAsync(
            vars,
            sink: null,
            VerdictPlan("passes-first", Verdict.Pass),
            VerdictPlan("check-order", Verdict.Fail),
            VerdictPlan("later-one", Verdict.Pass),
            VerdictPlan("later-two", Verdict.Fail),
            VerdictPlan("later-three", Verdict.Pass, continueOnFailure: true));

        AssertRan(vars, "passes_first", Verdict.Pass);
        AssertRan(vars, "check_order", Verdict.Fail);
        AssertStoppedBy(vars, "later_one", "check-order");
        AssertStoppedBy(vars, "later_two", "check-order");
        AssertStoppedBy(vars, "later_three", "check-order");
    }

    /// <summary>
    /// With <c>continueOnFailure: true</c> the step keeps its Fail and the next step runs. The
    /// flag covers its own step only: a later step without it still stops the scenario.
    /// </summary>
    [Fact]
    public async Task Assemble_FailedStepWithContinueOnFailure_RunsLaterSteps()
    {
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);

        await RunAsync(
            vars,
            sink: null,
            VerdictPlan("tolerated", Verdict.Fail, continueOnFailure: true),
            VerdictPlan("runs", Verdict.Pass),
            VerdictPlan("stops-here", Verdict.Fail),
            VerdictPlan("skipped", Verdict.Pass));

        AssertRan(vars, "tolerated", Verdict.Fail);
        AssertRan(vars, "runs", Verdict.Pass);
        AssertRan(vars, "stops_here", Verdict.Fail);
        AssertStoppedBy(vars, "skipped", "stops-here");
    }

    /// <summary>
    /// A step that would end EnvironmentError never runs after a Fail, so it cannot outrank it.
    /// </summary>
    [Fact]
    public async Task Assemble_FailThenStepThatWouldBeEnvironmentError_KeepsFail()
    {
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);

        await RunAsync(
            vars,
            sink: null,
            VerdictPlan("check-order", Verdict.Fail),
            VerdictPlan("broken-infra", Verdict.EnvironmentError));

        AssertRan(vars, "check_order", Verdict.Fail);
        AssertStoppedBy(vars, "broken_infra", "check-order");
        Assert.DoesNotContain(
            vars.Values.OfType<StepOutcome>(), outcome => outcome.Verdict == Verdict.EnvironmentError);
    }

    /// <summary>Only Fail stops the scenario.</summary>
    [Theory]
    [InlineData(Verdict.EnvironmentError)]
    [InlineData(Verdict.Inconclusive)]
    public async Task Assemble_StepThatDidNotFail_DoesNotStopTheScenario(Verdict verdict)
    {
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);

        await RunAsync(vars, sink: null, VerdictPlan("first", verdict), VerdictPlan("second", Verdict.Pass));

        AssertRan(vars, "first", verdict);
        AssertRan(vars, "second", Verdict.Pass);
    }

    /// <summary>
    /// The final outcome counts: a Fail that is superseded because the step exceeded its timeout
    /// is Inconclusive, and a RETRY step that fails every attempt ends Inconclusive. Neither
    /// stops the scenario.
    /// </summary>
    [Theory]
    [InlineData(false, 1L)]
    [InlineData(true, 100L)]
    public async Task Assemble_FailSupersededByInconclusive_DoesNotStopTheScenario(bool retry, long timeoutMs)
    {
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);

        await RunAsync(
            vars,
            sink: null,
            VerdictPlan(
                "slow", Verdict.Fail, retry: retry, timeoutMs: timeoutMs,
                prologue: "await System.Threading.Tasks.Task.Delay(30);"),
            VerdictPlan("second", Verdict.Pass));

        AssertRan(vars, "slow", Verdict.Inconclusive);
        AssertRan(vars, "second", Verdict.Pass);
    }

    /// <summary>
    /// A step skipped after a Fail reports one start and one completion to the live sink, with
    /// the outcome that <c>Vars</c> holds. A RETRY step does not poll and records no attempt.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Assemble_StepAfterFailedStep_ReportsOneStartAndOneCompletionAndNoAttempt(bool retry)
    {
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);
        var sink = new RecordingSink();

        await RunAsync(
            vars,
            sink,
            VerdictPlan("check-order", Verdict.Fail),
            VerdictPlan("later", Verdict.Pass, retry: retry, timeoutMs: 5000));

        Assert.Equal(StoppedRunEvents, sink.Events);
        Assert.Same(vars[VarKeys.Outcome("later")], sink.Completed);
        Assert.False(vars.ContainsKey(VarKeys.Attempts("later")));
        AssertStoppedBy(vars, "later", "check-order");
    }

    /// <summary>A step that also has an unmet capture reports the failed step.</summary>
    [Fact]
    public async Task Assemble_StepAfterFailedStepWithUnmetCapture_ReportsTheFailedStep()
    {
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);

        await RunAsync(
            vars,
            sink: null,
            VerdictPlan("create-order", Verdict.Fail),
            DependentPlan(
                "use-order", retry: false, timeoutMs: null, new StepCaptureDependency("orderId", "create-order")));

        AssertStoppedBy(vars, "use_order", "create-order");
    }

    /// <summary>
    /// The stopped state belongs to one invocation: a second invocation of the same loaded
    /// script, in which the first step passes, runs every step.
    /// </summary>
    [Fact]
    public async Task Assemble_SecondInvocationAfterAStoppedOne_StartsClean()
    {
        var assembled = CsxAssembler.Assemble(new[]
        {
            VerdictPlan(
                "first", Verdict.Pass,
                epilogue: $$"""
                    if (Vars.ContainsKey("fail"))
                        Vars["{{VarKeys.Outcome("first")}}"] = new Vouchfx.Engine.Abstractions.StepOutcome(
                            Vouchfx.Engine.Abstractions.Verdict.Fail, 1L, null);
                    """),
            VerdictPlan("second", Verdict.Pass),
        });
        using var loaded = RoslynScriptCompiler.Load(RoslynScriptCompiler.CompileOnce(assembled.CsxSource));

        var stopped = new Dictionary<string, object?>(StringComparer.Ordinal) { ["fail"] = true };
        await loaded.InvokeAsync(new ScriptGlobalVariables(stopped));
        AssertStoppedBy(stopped, "second", "first");

        var clean = new Dictionary<string, object?>(StringComparer.Ordinal);
        await loaded.InvokeAsync(new ScriptGlobalVariables(clean));
        AssertRan(clean, "first", Verdict.Pass);
        AssertRan(clean, "second", Verdict.Pass);
    }

    /// <summary>
    /// Caller cancellation wins: a run cancelled as the failed step completes throws, and the
    /// next step is neither started nor recorded as skipped.
    /// </summary>
    [Fact]
    public async Task Assemble_StepAfterFailedStep_InCancelledRun_IsNotRecordedAsSkipped()
    {
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);
        using var cancellation = new CancellationTokenSource();
        var sink = new RecordingSink { CancelOnCompletion = cancellation };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(
            vars,
            sink,
            cancellation.Token,
            VerdictPlan("independent", Verdict.Fail),
            VerdictPlan("later", Verdict.Pass)));

        Assert.Equal(CancelledRunEvents, sink.Events);
        Assert.False(vars.ContainsKey(VarKeys.Outcome("later")));
    }

    /// <summary>
    /// The stop logic is emitted only where it can matter: not for a single step, and not when
    /// every step that has a later step continues on failure.
    /// </summary>
    [Fact]
    public void Assemble_WhenNoStepCanStopALaterOne_EmitsNoStopLogic()
    {
        var single = CsxAssembler.Assemble(new[] { VerdictPlan("only", Verdict.Fail) });
        var continuing = CsxAssembler.Assemble(new[]
        {
            VerdictPlan("first", Verdict.Fail, continueOnFailure: true),
            VerdictPlan("last", Verdict.Fail),
        });
        var stopping = CsxAssembler.Assemble(new[]
        {
            VerdictPlan("first", Verdict.Fail),
            VerdictPlan("last", Verdict.Fail),
        });

        Assert.DoesNotContain("__vouchfxStopped", single.CsxSource, StringComparison.Ordinal);
        Assert.DoesNotContain("__vouchfxStopped", continuing.CsxSource, StringComparison.Ordinal);
        Assert.Contains("__vouchfxStopped", stopping.CsxSource, StringComparison.Ordinal);
    }

    /// <summary>
    /// Plans built with the public constructor alone, as a caller outside the engine builds them,
    /// do not stop: the steps after a failed one run and keep their own verdicts.
    /// </summary>
    [Fact]
    public async Task Assemble_DirectPlans_FailedStep_RunsLaterSteps()
    {
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);

        await RunAsync(
            vars,
            sink: null,
            new StepCompilePlan(
                "check-order", VerdictFragment("check-order", Verdict.Fail),
                Retry: false, TimeoutMs: null, PollIntervalMs: null),
            new StepCompilePlan(
                "later-one", VerdictFragment("later-one", Verdict.Pass),
                Retry: false, TimeoutMs: null, PollIntervalMs: null),
            new StepCompilePlan(
                "later-two", VerdictFragment("later-two", Verdict.EnvironmentError),
                Retry: false, TimeoutMs: null, PollIntervalMs: null));

        AssertRan(vars, "check_order", Verdict.Fail);
        AssertRan(vars, "later_one", Verdict.Pass);
        AssertRan(vars, "later_two", Verdict.EnvironmentError);
    }

    /// <summary>The <c>(stepId, fragment)</c> overload does not stop after a failed step either.</summary>
    [Fact]
    public async Task Assemble_TupleOverload_FailedStep_RunsLaterSteps()
    {
        var vars = new Dictionary<string, object?>(StringComparer.Ordinal);

        var assembled = CsxAssembler.Assemble(new (string, CsxFragment)[]
        {
            ("check-order", VerdictFragment("check-order", Verdict.Fail)),
            ("later-one", VerdictFragment("later-one", Verdict.Pass)),
            ("later-two", VerdictFragment("later-two", Verdict.EnvironmentError)),
        });
        await RunAssembledAsync(vars, sink: null, assembled, CancellationToken.None);

        AssertRan(vars, "check_order", Verdict.Fail);
        AssertRan(vars, "later_one", Verdict.Pass);
        AssertRan(vars, "later_two", Verdict.EnvironmentError);
    }

    // ── helpers ────────────────────────────────────────────────────────────────

    private static readonly string[] StoppedRunEvents = new[]
    {
        "started:check-order", "completed:check-order", "started:later", "completed:later",
    };

    private static readonly string[] SkippedStepEvents = new[] { "started:use-order", "completed:use-order" };

    private static readonly string[] CancelledRunEvents = new[] { "started:independent", "completed:independent" };

    /// <summary>A plan whose block records that it ran and passes.</summary>
    private static StepCompilePlan DependentPlan(
        string stepId, bool retry, long? timeoutMs, params StepCaptureDependency[] dependencies)
    {
        var safeId = CsxFragment.SanitiseId(stepId);
        var block = $$"""
            {
                Vars["ran_{{safeId}}"] = true;
                Vars["{{VarKeys.Outcome(safeId)}}"] = new Vouchfx.Engine.Abstractions.StepOutcome(
                    Vouchfx.Engine.Abstractions.Verdict.Pass, 1L, null);
            }
            """;
        return new StepCompilePlan(
            stepId, new CsxFragment(EmptyStrings, EmptyStrings, block), retry, timeoutMs, PollIntervalMs: 10)
        {
            CaptureDependencies = dependencies,
        };
    }

    /// <summary>
    /// A plan with <see cref="VerdictFragment"/>'s block that, like a step the YAML pipeline
    /// compiles, stops the scenario on Fail unless <paramref name="continueOnFailure"/> is set.
    /// </summary>
    private static StepCompilePlan VerdictPlan(
        string stepId,
        Verdict verdict,
        bool continueOnFailure = false,
        bool retry = false,
        long? timeoutMs = null,
        string prologue = "",
        string epilogue = "") =>
        new(stepId, VerdictFragment(stepId, verdict, prologue, epilogue), retry, timeoutMs, PollIntervalMs: 10)
        {
            StopsScenarioOnFail = !continueOnFailure,
        };

    /// <summary>A fragment whose block records that it ran and ends with <paramref name="verdict"/>.</summary>
    private static CsxFragment VerdictFragment(
        string stepId, Verdict verdict, string prologue = "", string epilogue = "")
    {
        var safeId = CsxFragment.SanitiseId(stepId);
        var block = $$"""
            {
                Vars["ran_{{safeId}}"] = true;
                {{prologue}}
                Vars["{{VarKeys.Outcome(safeId)}}"] = new Vouchfx.Engine.Abstractions.StepOutcome(
                    Vouchfx.Engine.Abstractions.Verdict.{{verdict}}, 1L, null);
                {{epilogue}}
            }
            """;
        return new CsxFragment(EmptyStrings, EmptyStrings, block);
    }

    private static void AssertRan(Dictionary<string, object?> vars, string safeId, Verdict expected)
    {
        Assert.Equal(true, vars["ran_" + safeId]);
        Assert.Equal(expected, Assert.IsType<StepOutcome>(vars[VarKeys.Outcome(safeId)]).Verdict);
    }

    private static void AssertStoppedBy(Dictionary<string, object?> vars, string safeId, string failedStepId)
    {
        Assert.False(vars.ContainsKey("ran_" + safeId), $"Step '{safeId}' ran after '{failedStepId}' failed.");
        var outcome = Assert.IsType<StepOutcome>(vars[VarKeys.Outcome(safeId)]);
        Assert.Equal(Verdict.Inconclusive, outcome.Verdict);
        Assert.Equal(0L, outcome.DurationMs);
        Assert.Equal(
            $$"""{"reason":"upstream-step-failed","failedStepId":"{{failedStepId}}"}""", outcome.Observation);
    }

    private static Task RunAsync(
        Dictionary<string, object?> vars, IStepEventSink? sink, params StepCompilePlan[] plans) =>
        RunAsync(vars, sink, CancellationToken.None, plans);

    private static Task RunAsync(
        Dictionary<string, object?> vars,
        IStepEventSink? sink,
        CancellationToken cancellationToken,
        params StepCompilePlan[] plans) =>
        RunAssembledAsync(vars, sink, CsxAssembler.Assemble(plans), cancellationToken);

    private static async Task RunAssembledAsync(
        Dictionary<string, object?> vars,
        IStepEventSink? sink,
        AssembledScript assembled,
        CancellationToken cancellationToken)
    {
        Assert.DoesNotContain("using var", assembled.CsxSource, StringComparison.Ordinal);

        var globals = new ScriptGlobalVariables(
            vars,
            new Dictionary<string, object>(StringComparer.Ordinal),
            NullSecretAccessor.Instance,
            NullWebhookCaptureAccessor.Instance,
            NullTraceCaptureAccessor.Instance,
            sink);
        await RoslynScriptCompiler.RunIsolatedAsync(
            RoslynScriptCompiler.CompileOnce(assembled.CsxSource, cancellationToken: cancellationToken),
            globals,
            cancellationToken: cancellationToken);
    }

    private static void AssertSkipped(
        Dictionary<string, object?> vars, string safeId, string variable, string originStepId)
    {
        var outcome = Assert.IsType<StepOutcome>(vars[VarKeys.Outcome(safeId)]);
        Assert.Equal(Verdict.Inconclusive, outcome.Verdict);
        Assert.Equal(0L, outcome.DurationMs);
        Assert.Equal(
            $$"""{"captureUnmet":"{{variable}}","reason":"upstream-capture-unmet","originStepId":"{{originStepId}}"}""",
            outcome.Observation);
    }

    private sealed class RecordingSink : IStepEventSink
    {
        internal List<string> Events { get; } = new();
        internal StepOutcome? Completed { get; private set; }
        internal CancellationTokenSource? CancelOnCompletion { get; init; }

        public void OnStepStarted(string stepId) => Events.Add("started:" + stepId);

        public void OnStepAttempt(string stepId, Vouchfx.Engine.Abstractions.Retry.AttemptRecord attempt) =>
            Events.Add("attempt:" + stepId);

        public void OnStepCompleted(string stepId, StepOutcome? outcome, string? captureStatus)
        {
            Events.Add("completed:" + stepId);
            Completed = outcome;
            CancelOnCompletion?.Cancel();
        }
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }

        return count;
    }
}
