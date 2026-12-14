using System.IO;
using System.Text.RegularExpressions;
using VyralBot.Core.Services.Currency;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #274 pin: production <see cref="CurrencyService"/> rejects a
/// non-positive amount on every balance move — AddCurrencyAsync
/// (CurrencyService.cs:513-517), RemoveCurrencyAsync (:610-614) and
/// TransferCurrencyAsync (:806-810) all return false with no balance
/// change, no Success record and no transaction/audit row. (#253 happened
/// because a test fake accepted the 0 production rejected, hiding the bug
/// until it shipped.)
///
/// Inventory of every ICurrencyService fake in this test project and its
/// amount&lt;=0 shape after #274:
///   production-shaped (in-memory balances, used as the wallet stand-in
///   for the system under test — aligned to production, pinned here):
///   - <see cref="Wave2TestCurrencyService"/> (MarathonWave2Fakes.cs;
///     shared base of Issue162's FaultingBankCurrency, which delegates to
///     it in Normal mode)
///   - <see cref="FakeCurrencyService"/> (ModCommandEngineTests.cs)
///   private nested fakes carrying the same
///   <c>if (amount &lt;= 0) return Task.FromResult(false);</c> guard as
///   first statement (private nested types, so not directly callable
///   from this file — source-scan pinned for #305 by
///   <c>NestedFake_Method_FirstStatementIsNonPositiveGuard</c>
///   below, so deleting or weakening a guard fails a test):
///   FaultCurrencyService (CurrencyRefundFaultTests),
///   FaultAuctionCurrency (Issue130GateAndAuctionRefundTests),
///   FakeAuctionCurrency (Issue162BankWithdrawPlaceBidAndGatePinTests),
///   FaultingDepositCurrency (Issue196DepositMirrorAndPenaltyValidationTests),
///   SnapshotSwappingCurrency (Issue213TrailingSettingsAndPenaltyNotifyTests),
///   GateCurrencyService (Issue222RedemptionGateEvictionTests).
///   already faithful before #274: FaithfulGuardCurrencyService
///   (CurrencyZeroCostRedemptionTests) mirrors both production guards.
///   intentional non-production-shaped stub (documented at its
///   definition): <see cref="Wave14CurrencyService"/> throws
///   NotImplementedException for Add/Remove on ANY amount — a loud stub
///   for the read-only leaderboard controller, never a silent success.
///
/// TransferCurrencyAsync and GiveCurrencyToAllAsync throw
/// NotImplementedException in every fake above (loud, not a silent
/// divergence); #274 scope is the Add/Remove amount&lt;=0 guard.
/// </summary>
public class CurrencyFakeNonPositiveAmountPinTests
{
    private const string User = "alice";
    private const string Platform = "Twitch";
    private const int SeedBalance = 100;

    // ================= Wave2TestCurrencyService =================

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-50)]
    public async Task Wave2_AddNonPositive_ReturnsFalseAndChangesNothing(int amount)
    {
        var data = new Wave2TestDataService();
        var currency = new Wave2TestCurrencyService(data);
        currency.Balances[$"{User}|{Platform}"] = SeedBalance;

        Assert.False(await currency.AddCurrencyAsync(User, Platform, amount, "pin"));
        Assert.Equal(SeedBalance, await currency.GetBalanceAsync(User, Platform));
        Assert.Empty(currency.Adds);
        Assert.Empty(data.Transactions);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-50)]
    public async Task Wave2_RemoveNonPositive_ReturnsFalseAndChangesNothing(int amount)
    {
        var data = new Wave2TestDataService();
        var currency = new Wave2TestCurrencyService(data);
        currency.Balances[$"{User}|{Platform}"] = SeedBalance;

        Assert.False(await currency.RemoveCurrencyAsync(User, Platform, amount, "pin"));
        Assert.Equal(SeedBalance, await currency.GetBalanceAsync(User, Platform));
        Assert.Empty(currency.Removes);
        Assert.Empty(data.Transactions);
    }

    [Fact]
    public async Task Wave2_PositiveAddRemove_StillWork()
    {
        var data = new Wave2TestDataService();
        var currency = new Wave2TestCurrencyService(data);
        currency.Balances[$"{User}|{Platform}"] = SeedBalance;

        Assert.True(await currency.AddCurrencyAsync(User, Platform, 10, "pin"));
        Assert.True(await currency.RemoveCurrencyAsync(User, Platform, 30, "pin"));
        Assert.Equal(80, await currency.GetBalanceAsync(User, Platform));
        Assert.Single(currency.Adds);
        Assert.Single(currency.Removes);
        Assert.Equal(2, data.Transactions.Count);
    }

    // ================= FakeCurrencyService =================

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-50)]
    public async Task Fake_AddNonPositive_ReturnsFalseAndChangesNothing(int amount)
    {
        var currency = new FakeCurrencyService();
        currency.Balances[$"{User}|{Platform}"] = SeedBalance;

        Assert.False(await currency.AddCurrencyAsync(User, Platform, amount, "pin"));
        Assert.Equal(SeedBalance, await currency.GetBalanceAsync(User, Platform));
        Assert.Empty(currency.Adds);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-50)]
    public async Task Fake_RemoveNonPositive_ReturnsFalseAndChangesNothing(int amount)
    {
        var currency = new FakeCurrencyService();
        currency.Balances[$"{User}|{Platform}"] = SeedBalance;

        Assert.False(await currency.RemoveCurrencyAsync(User, Platform, amount, "pin"));
        Assert.Equal(SeedBalance, await currency.GetBalanceAsync(User, Platform));
        Assert.Empty(currency.Removes);
    }

    [Fact]
    public async Task Fake_PositiveAddRemove_StillWork()
    {
        var currency = new FakeCurrencyService();
        currency.Balances[$"{User}|{Platform}"] = SeedBalance;

        Assert.True(await currency.AddCurrencyAsync(User, Platform, 10, "pin"));
        Assert.True(await currency.RemoveCurrencyAsync(User, Platform, 30, "pin"));
        Assert.Equal(80, await currency.GetBalanceAsync(User, Platform));
        Assert.Single(currency.Adds);
        Assert.Single(currency.Removes);
    }

    // ================= private nested fakes (source-scan pin, #305) =================
    //
    // The six fakes below are private nested types, so this file cannot
    // call them behaviourally (the two production-shaped fakes above can).
    // Before #305 their amount<=0 guards were only "aligned at the fake
    // definition" plus documented here — deleting a guard failed no test,
    // the exact fake/production divergence shape behind #253/#274. These
    // cases pin each fake's AddCurrencyAsync/RemoveCurrencyAsync in source
    // (ReasonPhraseEchoAudit-style: comments/strings stripped, class and
    // method bodies brace-matched): the guard must be the method's FIRST
    // executable statement, so it still precedes fault injection/recording
    // exactly as production precedes DB work.
    //
    // Wave14CurrencyService is deliberately NOT in this list: it is the
    // documented loud-stub exception below (throws on any amount), pinned
    // behaviourally by Wave14_AddRemove_ThrowNotImplemented_ByDesign.

    [Theory]
    [InlineData("CurrencyRefundFaultTests.cs", "FaultCurrencyService", "AddCurrencyAsync")]
    [InlineData("CurrencyRefundFaultTests.cs", "FaultCurrencyService", "RemoveCurrencyAsync")]
    [InlineData("Issue130GateAndAuctionRefundTests.cs", "FaultAuctionCurrency", "AddCurrencyAsync")]
    [InlineData("Issue130GateAndAuctionRefundTests.cs", "FaultAuctionCurrency", "RemoveCurrencyAsync")]
    [InlineData("Issue162BankWithdrawPlaceBidAndGatePinTests.cs", "FakeAuctionCurrency", "AddCurrencyAsync")]
    [InlineData("Issue162BankWithdrawPlaceBidAndGatePinTests.cs", "FakeAuctionCurrency", "RemoveCurrencyAsync")]
    [InlineData("Issue196DepositMirrorAndPenaltyValidationTests.cs", "FaultingDepositCurrency", "AddCurrencyAsync")]
    [InlineData("Issue196DepositMirrorAndPenaltyValidationTests.cs", "FaultingDepositCurrency", "RemoveCurrencyAsync")]
    [InlineData("Issue213TrailingSettingsAndPenaltyNotifyTests.cs", "SnapshotSwappingCurrency", "AddCurrencyAsync")]
    [InlineData("Issue213TrailingSettingsAndPenaltyNotifyTests.cs", "SnapshotSwappingCurrency", "RemoveCurrencyAsync")]
    [InlineData("Issue222RedemptionGateEvictionTests.cs", "GateCurrencyService", "AddCurrencyAsync")]
    [InlineData("Issue222RedemptionGateEvictionTests.cs", "GateCurrencyService", "RemoveCurrencyAsync")]
    public void NestedFake_Method_FirstStatementIsNonPositiveGuard(string fileName, string fakeName, string methodName)
    {
        var root = FindRepoRoot()
            ?? throw new InvalidOperationException(
                "Could not locate the repo root (tests/VyralBot.UI.Tests) from " + AppContext.BaseDirectory);
        var path = Path.Combine(root, "tests", "VyralBot.UI.Tests", fileName);
        Assert.True(File.Exists(path), $"Expected source file at {path}");
        var source = File.ReadAllText(path);

        Assert.True(
            TryMethodStartsWithNonPositiveGuard(source, fakeName, methodName, out var detail),
            $"{fileName}::{fakeName}.{methodName} (#305): {detail}");
    }

    // Scanner self-tests: the pin above is only worth having if the audit
    // itself cannot pass vacuously (guard in a comment, guard after other
    // statements, or a weakened < 0 check must all fail the scan).
    [Theory]
    [InlineData("if (amount <= 0) return Task.FromResult(false);", true)]
    [InlineData("if (amount <= 0)\n                return Task.FromResult(false);", true)]
    [InlineData("if (amount <= 0) { return Task.FromResult(false); }", true)]
    [InlineData("if (amount < 0) return Task.FromResult(false);", false)]
    [InlineData("if (FailAdds) return Task.FromResult(false);", false)]
    [InlineData("Record(amount);\n            if (amount <= 0) return Task.FromResult(false);", false)]
    [InlineData("// if (amount <= 0) return Task.FromResult(false);\n            Record(amount);", false)]
    public void Scanner_MethodBody_FirstStatementClassification(string methodBody, bool expectPass)
    {
        var source =
            "private sealed class SnippetFake : ICurrencyService\n" +
            "{\n" +
            "    public Task<bool> AddCurrencyAsync(string u, string p, int amount, string r, string t = \"Earn\")\n" +
            "    {\n" +
            "            " + methodBody + "\n" +
            "        return Task.FromResult(true);\n" +
            "    }\n" +
            "}\n";

        var ok = TryMethodStartsWithNonPositiveGuard(source, "SnippetFake", "AddCurrencyAsync", out _);
        Assert.Equal(expectPass, ok);
    }

    private static bool TryMethodStartsWithNonPositiveGuard(string sourceText, string fakeName, string methodName, out string detail)
    {
        var stripped = StripCommentsAndStrings(sourceText);
        var classMatch = Regex.Match(stripped, $@"\bclass\s+{Regex.Escape(fakeName)}\b");
        if (!classMatch.Success) { detail = $"fake class {fakeName} not found"; return false; }
        var classOpen = stripped.IndexOf('{', classMatch.Index);
        if (classOpen < 0) { detail = $"fake class {fakeName} has no body"; return false; }
        var classClose = FindMatching(stripped, classOpen, '{', '}');
        if (classClose < 0) { detail = $"fake class {fakeName} body is unterminated"; return false; }
        var classBody = stripped.Substring(classOpen + 1, classClose - classOpen - 1);

        var methodMatch = Regex.Match(classBody, $@"Task<bool>\s+{Regex.Escape(methodName)}\s*\(");
        if (!methodMatch.Success) { detail = $"{methodName} definition not found inside {fakeName}"; return false; }
        var sigOpenParen = classBody.IndexOf('(', methodMatch.Index);
        var sigCloseParen = sigOpenParen >= 0 ? FindMatching(classBody, sigOpenParen, '(', ')') : -1;
        if (sigCloseParen < 0) { detail = $"{methodName} signature is unterminated"; return false; }
        var bodyOpen = classBody.IndexOf('{', sigCloseParen);
        if (bodyOpen < 0) { detail = $"{methodName} is not block-bodied"; return false; }
        var bodyClose = FindMatching(classBody, bodyOpen, '{', '}');
        if (bodyClose < 0) { detail = $"{methodName} body is unterminated"; return false; }
        var body = classBody.Substring(bodyOpen + 1, bodyClose - bodyOpen - 1).TrimStart();

        if (Regex.IsMatch(body, @"^if\s*\(\s*amount\s*<=\s*0\s*\)\s*(?:\{\s*)?return\s+Task\.FromResult\(\s*false\s*\)\s*;"))
        {
            detail = "amount<=0 guard is the first statement";
            return true;
        }

        var firstLine = body.Split('\n')[0].Trim();
        detail = $"first statement is not the amount<=0 guard: '{firstLine}'";
        return false;
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 12 && dir != null; i++)
            {
                if (File.Exists(Path.Combine(dir.FullName, "tests", "VyralBot.UI.Tests", "CurrencyRefundFaultTests.cs")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }

        return null;
    }

    // Justified exception to the SourcePin migration (#533): FindMatching
    // runs only on StripCommentsAndStrings output (position-preserving
    // blanking of comments and string/char literals, interpolation holes
    // blanked too), so counting here is already string-aware, and it also
    // matches parens, which SourcePin does not offer.
    private static int FindMatching(string text, int open, char openCh, char closeCh)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == openCh) depth++;
            else if (text[i] == closeCh && --depth == 0) return i;
        }

        return -1;
    }

    // Position-preserving strip of comments and string/char literals
    // (interpolation holes are blanked too: no guard or fake structure
    // lives inside a literal in the pinned files, and blanking holes
    // keeps literal braces from being read as structure).
    private static string StripCommentsAndStrings(string text)
    {
        var buf = text.ToCharArray();

        void Blank(int start, int count)
        {
            for (int k = start; k < start + count && k < buf.Length; k++)
                if (buf[k] is not ('\n' or '\r')) buf[k] = ' ';
        }

        int i = 0;
        while (i < text.Length)
        {
            if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '/')
            {
                int start = i;
                while (i < text.Length && text[i] != '\n') i++;
                Blank(start, i - start);
                continue;
            }

            if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*')
            {
                int start = i;
                i += 2;
                while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                i = Math.Min(text.Length, i + 2);
                Blank(start, i - start);
                continue;
            }

            if (text[i] == '"')
            {
                int quotes = 0;
                while (i + quotes < text.Length && text[i + quotes] == '"') quotes++;
                int start = i;
                if (quotes >= 3)
                {
                    // Raw string: blank until a closing run of >= quotes.
                    i += quotes;
                    while (i < text.Length)
                    {
                        int run = 0;
                        while (i + run < text.Length && text[i + run] == '"') run++;
                        if (run >= quotes) { i += run; break; }
                        i += Math.Max(1, run);
                    }
                    Blank(start, i - start);
                    continue;
                }

                i++;
                while (i < text.Length)
                {
                    if (text[i] == '\\') { i += 2; continue; }
                    if (text[i] == '"')
                    {
                        // Doubled quote inside a verbatim string is an escape.
                        if (i + 1 < text.Length && text[i + 1] == '"') { i += 2; continue; }
                        i++;
                        break;
                    }
                    i++;
                }
                Blank(start, i - start);
                continue;
            }

            if (text[i] == '\'')
            {
                int start = i;
                i++;
                if (i < text.Length && text[i] == '\\') i += 2;
                else if (i < text.Length && text[i] != '\n') i++;
                if (i < text.Length && text[i] == '\'') i++;
                Blank(start, i - start);
                continue;
            }

            i++;
        }

        return new string(buf);
    }

    // ================= Wave14CurrencyService (intentional throw stub) =================

    [Fact]
    public async Task Wave14_AddRemove_ThrowNotImplemented_ByDesign()
    {
        // Intentional divergence, pinned: the read-only leaderboard stub
        // throws on any amount instead of returning production's false.
        // No SUT in the wave-14 tests calls these members.
        ICurrencyService currency = new Wave14CurrencyService();

        await Assert.ThrowsAsync<NotImplementedException>(
            () => currency.AddCurrencyAsync(User, Platform, 0, "pin"));
        await Assert.ThrowsAsync<NotImplementedException>(
            () => currency.RemoveCurrencyAsync(User, Platform, -50, "pin"));
    }
}
