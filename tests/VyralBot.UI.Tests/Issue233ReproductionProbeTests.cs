using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace VyralBot.UI.Tests;

/// <summary>
/// Reproduction / regression tests for issue #233 (follow-ups from PR #218),
/// item 1: the junction tests' OS-denied skip path must be exercised with a
/// forced denial, asserting skip-with-reason — not a vacuous pass and not a
/// failure.
///
/// Forcing mechanism: the <c>VYRAL_FORCE_JUNCTION_DENIED=1</c> environment
/// variable. When set, <see cref="JunctionFactDiscoverer"/> must treat
/// junction creation as OS-denied and produce a test case carrying the
/// forced skip reason, regardless of whether the host can really create
/// junctions. The tests below drive the real discoverer + test-case run
/// path (discovery-time skip, then <c>RunAsync</c>) against a dummy test
/// method, and restore the environment variable afterwards.
///
/// Item 2 (obsolete xUnit test-case constructors in
/// <c>SoundServicePathTraversalTests.cs</c>) is a compile-time property —
/// CS0618 warnings on <c>JunctionTestCase</c> — pinned by building the test
/// project warning-free for that file, not by a runtime assertion.
/// </summary>
public class Issue233ReproductionProbeTests
{
    private const string ForceEnvVar = "VYRAL_FORCE_JUNCTION_DENIED";

    /// <summary>
    /// Dummy test subject whose execution is observable. Private nested so
    /// the runner does not discover <see cref="WouldRun"/> as a real test;
    /// the <c>[Fact]</c> is there because <c>XunitTestCase.Initialize</c>
    /// requires the method's Fact attribute to exist.
    /// </summary>
#pragma warning disable xUnit1000 // intentionally non-public: must not be discovered by the runner
    private sealed class DummyJunctionTest
    {
        public static bool Ran;

        [Fact]
        public void WouldRun() => Ran = true;
    }
#pragma warning restore xUnit1000

    private sealed class FakeDiscoveryOptions : ITestFrameworkDiscoveryOptions
    {
        public TValue? GetValue<TValue>(string name) => default;

        public void SetValue<TValue>(string name, TValue value) { }
    }

    private sealed class FakeAttributeInfo : LongLivedMarshalByRefObject, IAttributeInfo
    {
        private readonly string? _skip;

        public FakeAttributeInfo(string? skip) => _skip = skip;

        public IEnumerable<object> GetConstructorArguments() => Array.Empty<object>();

        public IEnumerable<IAttributeInfo> GetCustomAttributes(string assemblyQualifiedAttributeTypeName) =>
            Array.Empty<IAttributeInfo>();

        public TValue? GetNamedArgument<TValue>(string name) =>
            name == "Skip" && typeof(TValue) == typeof(string)
                ? (TValue?)(object?)_skip
                : default;
    }

    private sealed class FakeTestCollection : LongLivedMarshalByRefObject, ITestCollection
    {
        public ITypeInfo? CollectionDefinition => null;

        public string DisplayName => "Issue233FakeCollection";

        public ITestAssembly? TestAssembly => null;

        public Guid UniqueID { get; } = Guid.NewGuid();

        public void Serialize(IXunitSerializationInfo info) { }

        public void Deserialize(IXunitSerializationInfo info) { }
    }

    private sealed class CapturingMessageBus : IMessageBus
    {
        public List<IMessageSinkMessage> Messages { get; } = new();

        public bool QueueMessage(IMessageSinkMessage message)
        {
            Messages.Add(message);
            return true;
        }

        public void Dispose() { }
    }

    /// <summary>Restores the forced-denial env var on dispose.</summary>
    private sealed class ForceEnvScope : IDisposable
    {
        private readonly string? _previous;

        public ForceEnvScope(bool forced)
        {
            _previous = Environment.GetEnvironmentVariable(ForceEnvVar);
            Environment.SetEnvironmentVariable(ForceEnvVar, forced ? "1" : null);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(ForceEnvVar, _previous);
    }

    private static ITestMethod CreateDummyTestMethod() => new TestMethod(
        new TestClass(
            new FakeTestCollection(),
            new ReflectionTypeInfo(typeof(DummyJunctionTest))),
        new ReflectionMethodInfo(
            typeof(DummyJunctionTest).GetMethod(nameof(DummyJunctionTest.WouldRun))!));

    private static IXunitTestCase DiscoverSingle(string? attributeSkip)
    {
        var discoverer = new JunctionFactDiscoverer(new NullMessageSink());
        var cases = discoverer
            .Discover(new FakeDiscoveryOptions(), CreateDummyTestMethod(), new FakeAttributeInfo(attributeSkip))
            .ToList();
        return Assert.Single(cases);
    }

    private static async Task<RunSummary> RunCaseAsync(IXunitTestCase testCase, CapturingMessageBus bus) =>
        await testCase.RunAsync(
            new NullMessageSink(),
            bus,
            Array.Empty<object>(),
            new ExceptionAggregator(),
            new CancellationTokenSource());

    [Fact]
    public async Task ForcedOsDenied_DiscoverySkipsWithReason_AndRunReportsSkippedWithoutRunningBody()
    {
        DummyJunctionTest.Ran = false;
        using var force = new ForceEnvScope(forced: true);

        var testCase = DiscoverSingle(attributeSkip: null);

        // Skip-with-reason: the forced denial must surface as the test
        // case's SkipReason (a vacuous pass would leave it null and run
        // the body; a failure would throw / report Failed below).
        Assert.False(
            string.IsNullOrEmpty(testCase.SkipReason),
            "Forced OS-denied junction creation produced no skip reason — the discovery-time skip path was not exercised (issue #233).");
        Assert.Contains("forced", testCase.SkipReason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OS denied", testCase.SkipReason, StringComparison.OrdinalIgnoreCase);

        var bus = new CapturingMessageBus();
        var summary = await RunCaseAsync(testCase, bus);

        Assert.Equal(1, summary.Skipped);
        Assert.Equal(0, summary.Total - summary.Failed - summary.Skipped);
        Assert.Equal(0, summary.Failed);
        Assert.False(DummyJunctionTest.Ran, "A skipped test case must not execute its body.");

        var skipped = Assert.Single(bus.Messages.OfType<TestSkipped>());
        Assert.Equal(testCase.SkipReason, skipped.Reason);
    }

    [Fact]
    public void ForcedOsDenied_SurvivesSerializationRoundTrip()
    {
        // The runner serializes test cases between discovery and
        // execution; the forced skip reason must survive that round-trip
        // (this is what the parameterless JunctionTestCase ctor exists
        // for — see the CS0618 note there).
        using var force = new ForceEnvScope(forced: true);
        var testCase = DiscoverSingle(attributeSkip: null);
        Assert.False(string.IsNullOrEmpty(testCase.SkipReason));

        var roundTripped = SerializationHelper.Deserialize<IXunitTestCase>(
            SerializationHelper.Serialize(testCase));

        Assert.IsType<JunctionTestCase>(roundTripped);
        Assert.Equal(testCase.SkipReason, roundTripped.SkipReason);
    }

    [JunctionFact]
    public async Task NotForced_DiscoveryProducesRunnableTestCase_AndBodyRuns()
    {
        DummyJunctionTest.Ran = false;
        using var force = new ForceEnvScope(forced: false);

        var testCase = DiscoverSingle(attributeSkip: null);

        Assert.True(
            string.IsNullOrEmpty(testCase.SkipReason),
            $"Unforced discovery on a junction-capable host must not skip, got SkipReason='{testCase.SkipReason}'.");

        var bus = new CapturingMessageBus();
        var summary = await RunCaseAsync(testCase, bus);

        var failures = string.Join(" | ", bus.Messages.OfType<ITestFailed>()
            .Select(f => $"{string.Join(",", f.ExceptionTypes)}: {string.Join(" ", f.Messages)}"));
        var diag = $"Total={summary.Total} Failed={summary.Failed} Skipped={summary.Skipped} " +
                   $"messages=[{string.Join(",", bus.Messages.Select(m => m.GetType().Name))}] failures=[{failures}]";
        Assert.True(summary.Failed == 0 && summary.Skipped == 0 && summary.Total == 1,
            $"Unskipped dummy run must pass exactly once: {diag}");
        Assert.True(DummyJunctionTest.Ran, $"An unskipped test case must execute its body: {diag}");
    }

    [JunctionFact]
    public void AttributeSkip_WithoutForcedDenial_StillSkipsWithAttributeReason()
    {
        using var force = new ForceEnvScope(forced: false);

        // Control for the fallback half of the resolution: with no forced
        // or real OS denial, an explicit [JunctionFact(Skip = ...)] reason
        // still wins.
        var testCase = DiscoverSingle(attributeSkip: "manual junction skip #233");

        Assert.Equal("manual junction skip #233", testCase.SkipReason);
    }
}
