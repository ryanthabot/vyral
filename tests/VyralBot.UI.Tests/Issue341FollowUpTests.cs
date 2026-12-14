using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VyralBot.Data;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #341 follow-ups from the PR #334 + #340 reviews:
/// (1) the FixedDelay300 guard detector must tokenise the whole file,
///     not mask per line, so multi-line constructs (a Task.Delay call
///     split across lines, a block comment / verbatim / raw string
///     spanning lines) are neither missed nor false-flagged;
/// (2) readers of the in-memory WorkflowExecutions collection in
///     <see cref="IntegrationWave8DataService"/> must not race the
///     Save lock — concurrent save/read must not throw
///     collection-modified errors;
/// (3) workflow-runtime.md must list the quadruple-encoded separator
///     bound from #307/PR340, not stop at triple-encoded.
/// </summary>
public class Issue341FollowUpTests
{
    // ------------------------------------------------------------------
    // #341 item 1: multi-line fixed-300 waits must be DETECTED.
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("await Task.Delay(\n300);")]
    [InlineData("await Task.Delay(\n300, ct);")]
    [InlineData("await Task\n.Delay(300);")]
    [InlineData("await Task.\nDelay(300);")]
    [InlineData("await Task.Delay(30 *\n10);")]
    [InlineData("await Task.Delay(TimeSpan.FromMilliseconds(\n300));")]
    [InlineData("await Task.Delay(\nTimeSpan.FromSeconds(0.3));")]
    [InlineData("const int FixedWait =\n30 * 10;\nawait Task.Delay(FixedWait);")]
    [InlineData("await Task.Delay(\n(int)\n300);")]
    [InlineData("var s = $\"{Task.Delay(300)}\";")]
    [InlineData("/* multi\nline */ await Task.Delay(300);")]
    // #423 item 1 (six-quote masker): a closing run longer than the
    // delimiter closes on exactly the delimiter count (maximal-run
    // rule); the excess quotes open the next literal and must not
    // swallow the wait that follows. Plus legal >3-delimiter raw
    // strings (4-quote delimiter) before a real wait.
    [InlineData("var s = \"\"\"x\"\"\"\"\"\"y\"\"\";\nawait Task.Delay(300);")]
    [InlineData("var s = \"\"\"\"x\"\"\"\";\nawait Task.Delay(300);")]
    public void Guard_DetectsFixed300AcrossLines(string code)
    {
        Assert.True(FixedDelay300GuardTests.IsFixedDelay300(code),
            $"detector missed multi-line fixed-300 form: {code}");
    }

    // ------------------------------------------------------------------
    // #341 item 1: banned spellings inside multi-line comments /
    // strings must NOT be false-flagged.
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("/*\nawait Task.Delay(300);\n*/\nawait Task.Delay(10);")]
    [InlineData("await Task.Delay(10); /* start\nTask.Delay(300)\nend */")]
    [InlineData("var s = @\"\nTask.Delay(300)\n\";\nawait Task.Delay(10);")]
    [InlineData("var s = \"\"\"\nTask.Delay(300)\n\"\"\";\nawait Task.Delay(10);")]
    [InlineData("var s = $\"\nTask.Delay(300)\n\";\nawait Task.Delay(10);")]
    [InlineData("/*\nTask.Delay(300)\n*/")]
    // #423 item 1: >3-quote delimiters (4- and 6-quote raw strings)
    // mask their content like the 3-quote form; the wait after the
    // closing delimiter is a benign 10ms, so nothing may flag.
    [InlineData("var s = \"\"\"\"\nTask.Delay(300)\n\"\"\"\";\nawait Task.Delay(10);")]
    [InlineData("var s = \"\"\"\"\"\"\nTask.Delay(300)\n\"\"\"\"\"\";\nawait Task.Delay(10);")]
    public void Guard_IgnoresBannedSpellingInMultiLineNonCode(string code)
    {
        Assert.False(FixedDelay300GuardTests.IsFixedDelay300(code),
            $"detector false-flagged multi-line non-code: {code}");
    }

    // ------------------------------------------------------------------
    // #341 item 2: concurrent save / read / delete on the fake's
    // WorkflowExecutions store must never throw collection-modified.
    // ------------------------------------------------------------------

    [Fact]
    public async Task ConcurrentSaveReadDelete_WorkflowExecutions_NoCollectionModified()
    {
        var data = new IntegrationWave8DataService();
        var errors = new ConcurrentBag<Exception>();
        using var start = new ManualResetEventSlim(false);

        WorkflowExecution Row(int n) => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            WorkflowId = "wf-341",
            WorkflowName = $"wf-{n}",
            Status = "Completed",
            StartedAt = DateTime.UtcNow,
        };

        // Prefill so readers enumerate a non-trivial list immediately.
        for (var i = 0; i < 2_000; i++)
            await data.SaveWorkflowExecutionAsync(Row(i));

        var writers = Enumerable.Range(0, 4).Select(w => Task.Run(async () =>
        {
            try
            {
                start.Wait();
                for (var i = 0; i < 3_000; i++)
                    await data.SaveWorkflowExecutionAsync(Row(10_000 + w * 10_000 + i));
            }
            catch (Exception ex) { errors.Add(ex); }
        }));

        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            try
            {
                start.Wait();
                for (var i = 0; i < 300; i++)
                {
                    var rows = await data.GetWorkflowExecutionsAsync(null, 100_000);
                    foreach (var _row in rows) { /* enumerate fully */ }

                    // Direct-collection readers (the shape existing tests use).
                    var snapshot = data.WorkflowExecutions;
                    var first = snapshot.FirstOrDefault(e => e.Status == "Completed");
                    _ = first is null ? 0 : snapshot.Count;
                }
            }
            catch (Exception ex) { errors.Add(ex); }
        }));

        var deleter = Task.Run(async () =>
        {
            try
            {
                start.Wait();
                for (var i = 0; i < 1_000; i++)
                    await data.DeleteWorkflowExecutionsAsync(olderThan: DateTime.MinValue);
            }
            catch (Exception ex) { errors.Add(ex); }
        });

        start.Set();
        await Task.WhenAll(writers.Concat(readers).Append(deleter));

        Assert.Empty(errors);
        var final = await data.GetWorkflowExecutionsAsync("wf-341", int.MaxValue);
        Assert.Equal(2_000 + 4 * 3_000, final.Count());
    }

    /// <summary>
    /// Deterministic staging of the direct-reader race: an enumerator
    /// obtained from the exposed collection is advanced, a Save lands
    /// (the writer's Add under its lock), then the enumerator advances
    /// again. Against the live list this throws
    /// InvalidOperationException ("Collection was modified"); against a
    /// locked snapshot copy it completes.
    /// </summary>
    [Fact]
    public async Task DirectEnumerationAcrossSave_DoesNotThrowCollectionModified()
    {
        var data = new IntegrationWave8DataService();
        for (var i = 0; i < 10; i++)
        {
            await data.SaveWorkflowExecutionAsync(new WorkflowExecution
            {
                Id = Guid.NewGuid().ToString("N"),
                WorkflowId = "wf-341",
                Status = "Completed",
            });
        }

        using var enumerator = ((System.Collections.Generic.IEnumerable<WorkflowExecution>)data.WorkflowExecutions).GetEnumerator();
        Assert.True(enumerator.MoveNext());

        await data.SaveWorkflowExecutionAsync(new WorkflowExecution
        {
            Id = Guid.NewGuid().ToString("N"),
            WorkflowId = "wf-341",
            Status = "Completed",
        });

        // Must not throw InvalidOperationException.
        var moved = enumerator.MoveNext();
        Assert.True(moved);
    }

    /// <summary>
    /// #341 item 2 source pin (deterministic complement to the stress
    /// test, whose pre-fix failure was probabilistic): every fake
    /// reader/writer of the execution store takes the Save lock — the
    /// snapshot property, Get and Delete included.
    /// </summary>
    [Fact]
    public void WorkflowExecutionsStore_AllAccessesTakeSaveLock()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException("Could not locate the repo root from " + AppContext.BaseDirectory);
        var source = File.ReadAllText(Path.Combine(
            root, "tests", "VyralBot.UI.Tests", "IntegrationWave8Fakes.cs"));

        Assert.Contains("lock (_executionGate) return _workflowExecutions.ToList()", source);

        foreach (var method in new[] { "GetWorkflowExecutionsAsync", "DeleteWorkflowExecutionsAsync", "SaveWorkflowExecutionAsync" })
        {
            var methodAt = source.IndexOf(method + "(", StringComparison.Ordinal);
            Assert.True(methodAt >= 0, $"{method} not found in fake");
            var section = source[methodAt..Math.Min(source.Length, methodAt + 700)];
            Assert.Contains("lock (_executionGate)", section);
        }
    }

    // ------------------------------------------------------------------
    // #341 item 3: workflow-runtime.md lists the quadruple bound.
    // ------------------------------------------------------------------

    [Fact]
    public void WorkflowRuntimeDoc_ListsQuadrupleEncodedBound()
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException("Could not locate the repo root from " + AppContext.BaseDirectory);
        var text = File.ReadAllText(Path.Combine(root, "VyralBot", "docs", "services", "workflow-runtime.md"));

        Assert.Contains("quadruple-encoded", text);
        Assert.Contains("%25252520", text);
    }

    private static string? FindRepoRoot()
    {
        foreach (var s in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(s);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                if (File.Exists(Path.Combine(dir.FullName, "VyralBot/src/VyralBot.Integrations/Discord/DiscordService.cs")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }

        return null;
    }
}
