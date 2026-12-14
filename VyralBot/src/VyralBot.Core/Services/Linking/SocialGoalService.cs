using Microsoft.Extensions.Logging;
using VyralBot.Core.Services.Currency;
using VyralBot.Core.Services.EventBus;
using VyralBot.Core.Services.EventBus.Events;
using VyralBot.Data;
using VyralBot.Data.Entities;

namespace VyralBot.Core.Services.Linking;

/// <summary>
/// Static evaluator deciding whether a SocialGoal's completion condition is met
/// from aggregate viewer counters (public test target).
/// </summary>
public static class GoalEvaluator
{
    /// <summary>
    /// Returns true when the goal is satisfied by the supplied aggregates.
    /// Supported goal types: "LinkedPlatforms", "FollowPlatforms",
    /// "SubAnyPlatform", "SubTier". Unknown goal types are never met.
    /// </summary>
    public static bool IsMet(SocialGoal goal, int linkedPlatformCount, int followedPlatformCount, int subbedPlatformCount, int bestSubTier)
    {
        var type = goal.GoalType?.Trim() ?? string.Empty;

        if (type.Equals("LinkedPlatforms", StringComparison.OrdinalIgnoreCase))
        {
            return linkedPlatformCount >= goal.TargetCount;
        }

        if (type.Equals("FollowPlatforms", StringComparison.OrdinalIgnoreCase))
        {
            return followedPlatformCount >= goal.TargetCount;
        }

        if (type.Equals("SubAnyPlatform", StringComparison.OrdinalIgnoreCase))
        {
            return subbedPlatformCount >= goal.TargetCount;
        }

        if (type.Equals("SubTier", StringComparison.OrdinalIgnoreCase))
        {
            return bestSubTier >= goal.TargetCount;
        }

        return false;
    }
}

/// <summary>
/// Default ISocialGoalService: seeds default goals on first run, evaluates
/// viewers against goal conditions and grants rewards (currency directly;
/// badge/multiplier goals are declarative only).
/// </summary>
public class SocialGoalService : ISocialGoalService
{
    private const string CurrencyRewardType = "Currency";
    private const string MultiplierRewardType = "Multiplier";
    private const string BadgeRewardType = "Badge";
    private const string BonusTransactionType = "Bonus";

    private static readonly SemaphoreSlim SeedLock = new(1, 1);

    private const string GoalsEnabledKey = "Goals.Enabled";
    private static readonly TimeSpan SettingsCacheTtl = TimeSpan.FromSeconds(30);

    private readonly ILogger<SocialGoalService> _logger;
    private readonly IDataService _dataService;
    private readonly IViewerStatusService _viewerStatus;
    private readonly ICurrencyService _currencyService;
    private readonly ILinkedAccountService _linkedAccounts;
    private readonly IEventBus _eventBus;

    // 30s-cached "Goals.Enabled" config (default true): evaluation gate only —
    // GetGoalsAsync intentionally stays ungated so the admin UI always lists goals.
    private readonly SemaphoreSlim _enabledLock = new(1, 1);
    private bool _goalsEnabled = true;
    private DateTime _goalsEnabledLoadedAtUtc = DateTime.MinValue;

    // Serializes the credit-then-persist sequence (issue #499): the completion
    // row is re-read under this gate so two concurrent evaluations for the same
    // viewer cannot both credit before either persists RewardApplied=true.
    // A single gate (rather than per-viewer gates) keeps this leak-free;
    // evaluations are event-driven and infrequent, and the completion
    // announcement is published outside the gate so bus handlers that call
    // back into EvaluateViewerAsync cannot deadlock on it.
    private readonly SemaphoreSlim _rewardGate = new(1, 1);

    // "goalId|viewerId" keys whose currency reward has landed in this process
    // but whose RewardApplied=true save has not yet succeeded (issue #499).
    // Marked BEFORE the save and removed only after the save succeeds: the
    // in-process fast path that lets a retry skip both the credit and the
    // ledger check. Guarded by _rewardGate.
    //
    // Restart durability is NOT carried by this set any more (issue #518):
    // the durable guard is the RewardCreditPending marker persisted BEFORE
    // the credit (write-ahead). A restart between credit and applied-save
    // leaves the marker in the completion row; the next evaluation recovers
    // it exactly once (ledger-checked) instead of crediting blindly.
    private readonly HashSet<string> _creditedAwaitingPersist = new(StringComparer.OrdinalIgnoreCase);

    // Subscription id for the ViewerStatusUpdatedEvent handler. SubscribeAsync
    // returns Task<Guid> and constructors cannot await, so the Guid becomes
    // available once the bus registers the handler; the task is kept so a
    // cleanup host can unsubscribe via Unsubscribe(await _statusSubscriptionTask).
    private readonly Task<Guid> _statusSubscriptionTask;

    // Same pattern for AccountsLinkedEvent: linking platforms changes
    // linkedPlatformCount, which drives the "LinkedPlatforms" goal type
    // (e.g. the seeded "Bridge Builder") — without this, those goals would
    // only be evaluated on the viewer's NEXT sub/follow status update.
    private readonly Task<Guid> _linkedSubscriptionTask;

    public SocialGoalService(
        ILogger<SocialGoalService> logger,
        IDataService dataService,
        IViewerStatusService viewerStatus,
        ICurrencyService currencyService,
        ILinkedAccountService linkedAccounts,
        IEventBus eventBus)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _dataService = dataService ?? throw new ArgumentNullException(nameof(dataService));
        _viewerStatus = viewerStatus ?? throw new ArgumentNullException(nameof(viewerStatus));
        _currencyService = currencyService ?? throw new ArgumentNullException(nameof(currencyService));
        _linkedAccounts = linkedAccounts ?? throw new ArgumentNullException(nameof(linkedAccounts));
        _eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));

        // ViewerStatusService publishes ViewerStatusUpdatedEvent on every
        // RecordSubscription/RecordFollow — evaluate this viewer's goals then.
        // No recursion: EvaluateViewerAsync only ever publishes
        // ViewerGoalCompletedEvent, which this handler does not subscribe to.
        _statusSubscriptionTask = _eventBus.SubscribeAsync<ViewerStatusUpdatedEvent>(OnViewerStatusUpdatedAsync);

        // LinkCodeService publishes AccountsLinkedEvent after every link/delink
        // merge — evaluate the merged identity's goals right away. The event
        // carries the ViewerId directly, so no re-resolution is needed.
        _linkedSubscriptionTask = _eventBus.SubscribeAsync<AccountsLinkedEvent>(OnAccountsLinkedAsync);
    }

    /// <summary>
    /// Evaluates goals for the viewer identity behind a link/delink merge.
    /// Delinks can only lower counts and completions are permanent rows, so
    /// re-evaluating after a delink is a harmless no-op. Exceptions are
    /// contained so they never propagate back into the event bus.
    /// </summary>
    private async Task OnAccountsLinkedAsync(AccountsLinkedEvent evt)
    {
        try
        {
            await EvaluateViewerAsync(evt.ViewerId, evt.Username, evt.Platform);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to evaluate social goals after link event for {Username} ({Platform})",
                evt.Username, evt.Platform);
        }
    }

    /// <summary>
    /// Evaluates goals for the viewer behind a sub/follow status update.
    /// Unlinked accounts (no unified viewer id yet) are skipped; exceptions are
    /// contained so they never propagate back into the event bus.
    /// </summary>
    private async Task OnViewerStatusUpdatedAsync(ViewerStatusUpdatedEvent evt)
    {
        try
        {
            var viewerId = await _linkedAccounts.GetViewerIdAsync(evt.Username, evt.Platform);
            if (viewerId == null)
            {
                return;
            }

            await EvaluateViewerAsync(viewerId, evt.Username, evt.Platform);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to evaluate social goals after status update for {Username} ({Platform})",
                evt.Username, evt.Platform);
        }
    }

    /// <summary>
    /// 30s-cached read of the "Goals.Enabled" config key (default true when
    /// unset or unparsable), matching the other settings caches.
    /// </summary>
    private async Task<bool> IsGoalsEnabledAsync()
    {
        await _enabledLock.WaitAsync();
        try
        {
            if (DateTime.UtcNow - _goalsEnabledLoadedAtUtc < SettingsCacheTtl)
            {
                return _goalsEnabled;
            }

            var raw = await _dataService.GetConfigValueAsync(GoalsEnabledKey);
            _goalsEnabled = !bool.TryParse(raw?.Trim(), out var enabled) || enabled;
            _goalsEnabledLoadedAtUtc = DateTime.UtcNow;

            return _goalsEnabled;
        }
        finally
        {
            _enabledLock.Release();
        }
    }

    public async Task SeedDefaultsAsync()
    {
        await SeedLock.WaitAsync();
        try
        {
            var existing = await _dataService.GetSocialGoalsAsync();
            if (existing.Any())
            {
                // Idempotent: never touch the table once any goal exists.
                return;
            }

            var defaults = new[]
            {
                new SocialGoal
                {
                    Name = "Bridge Builder",
                    Description = "Link 2 platforms to your viewer identity.",
                    GoalType = "LinkedPlatforms",
                    TargetCount = 2,
                    RewardType = CurrencyRewardType,
                    RewardValue = 500,
                    SortOrder = 1
                },
                new SocialGoal
                {
                    Name = "Everywhere At Once",
                    Description = "Link 4 platforms to your viewer identity.",
                    GoalType = "LinkedPlatforms",
                    TargetCount = 4,
                    RewardType = BadgeRewardType,
                    RewardValue = 0,
                    SortOrder = 2
                },
                new SocialGoal
                {
                    Name = "Loyal Follower",
                    Description = "Follow the stream on 3 platforms.",
                    GoalType = "FollowPlatforms",
                    TargetCount = 3,
                    RewardType = CurrencyRewardType,
                    RewardValue = 250,
                    SortOrder = 3
                },
                new SocialGoal
                {
                    Name = "Tier 2 Supporter",
                    Description = "Reach Tier 2 subscriber on any linked platform.",
                    GoalType = "SubTier",
                    TargetCount = 2,
                    RewardType = CurrencyRewardType,
                    RewardValue = 1000,
                    SortOrder = 4
                },
            };

            foreach (var goal in defaults)
            {
                await _dataService.SaveSocialGoalAsync(goal);
            }

            _logger.LogInformation("Seeded {Count} default social goals", defaults.Length);
        }
        finally
        {
            SeedLock.Release();
        }
    }

    public async Task EvaluateViewerAsync(string viewerId, string username, string platform)
    {
        // Master gate: the Viewer Hub "Goals.Enabled" toggle (default true)
        // stops new completions/rewards. GetGoalsAsync stays ungated on purpose.
        if (!await IsGoalsEnabledAsync())
        {
            return;
        }

        var linkedAccounts = (await _dataService.GetLinkedAccountsByViewerIdAsync(viewerId)).ToList();
        var linkedPlatforms = linkedAccounts
            .Select(a => a.Platform)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var statuses = (await _dataService.GetViewerStatusesByViewerIdAsync(viewerId)).ToList();
        var bestSubTierUnfiltered = await _viewerStatus.GetBestSubTierAcrossLinkedAsync(viewerId);

        var goals = await _dataService.GetSocialGoalsAsync();
        foreach (var goal in goals.Where(g => g.IsEnabled))
        {
            var rewardKey = $"{goal.Id}|{viewerId}";

            // Credit + persist are serialized per evaluation and the completion
            // is re-read under the gate (issue #499), so concurrent evaluations
            // for the same viewer cannot both credit. The announcement below
            // runs outside the gate (only the completing path reaches it — every
            // other path continues from inside the try, releasing via finally).
            await _rewardGate.WaitAsync();
            try
            {
                // Idempotent: completions are unique per GoalId+ViewerId. A row
                // with RewardApplied=true is done; a row with RewardApplied=false
                // is a previously failed reward credit (issue #466) and falls
                // through so the reward is retried below.
                var completion = await _dataService.GetViewerGoalCompletionAsync(goal.Id, viewerId);
                if (completion?.RewardApplied == true)
                {
                    continue;
                }

                // RequiredPlatforms restricts which platforms count toward THIS goal
                // ("All" or empty → every platform counts).
                var required = ParseRequiredPlatforms(goal.RequiredPlatforms);

                var linkedPlatformCount = required is null
                    ? linkedPlatforms.Count
                    : linkedPlatforms.Count(required.Contains);

                var followedPlatformCount = CountStatusPlatforms(statuses, s => s.IsFollower, required);
                var subbedPlatformCount = CountStatusPlatforms(statuses, s => s.IsSubscriber, required);

                var bestSubTier = required is null
                    ? bestSubTierUnfiltered
                    : statuses
                        .Where(s => !string.IsNullOrEmpty(s.ViewerId))
                        .Where(s => s.Platform != null && required.Contains(s.Platform))
                        .Select(s => s.SubTier)
                        .DefaultIfEmpty(0)
                        .Max();

                // An unapplied completion row (RewardApplied=false, with or
                // without the pending marker) means the goal was already met
                // and recorded earlier — retry/discharge the reward even if
                // the aggregates have since dropped (e.g. a delink). A goal
                // with no row must still satisfy IsMet now.
                if (completion == null
                    && !_creditedAwaitingPersist.Contains(rewardKey)
                    && !GoalEvaluator.IsMet(goal, linkedPlatformCount, followedPlatformCount, subbedPlatformCount, bestSubTier))
                {
                    continue;
                }

                // Currency reward protocol (issues #466/#499/#518):
                // 1. Write-ahead: persist RewardCreditPending=true BEFORE any
                //    credit attempt, so the intent survives a process restart.
                //    If that save throws, no credit is attempted at all.
                // 2. Credit (bool checked — AddCurrencyAsync reports failure by
                //    false, never throws). On failure the marker is rolled back
                //    to a plain RewardApplied=false row (#466 shape) and the
                //    next evaluation retries; a lost rollback leaves the marker
                //    pending, which the recovery branch below discharges via
                //    the ledger (no credit row there → credit again).
                // 3. Persist RewardApplied=true (marker cleared). A failure
                //    here keeps BOTH guards: the durable pending marker and
                //    the in-memory _creditedAwaitingPersist mark (#499), so a
                //    retry in this process — or after a restart — finalizes
                //    without ever re-crediting.
                // The RewardValue > 0 guard short-circuits zero-cost rewards
                // here; AddCurrencyAsync's <= 0 guard stays for other callers.
                var rewardAmount = (int)goal.RewardValue;
                var isCurrencyReward = goal.RewardType.Equals(CurrencyRewardType, StringComparison.OrdinalIgnoreCase) && rewardAmount > 0;
                if (isCurrencyReward)
                {
                    var creditedInThisProcess = _creditedAwaitingPersist.Contains(rewardKey);
                    var pendingOnEntry = completion?.RewardCreditPending == true;
                    var mustCredit = false;

                    if (!creditedInThisProcess && !pendingOnEntry)
                    {
                        // Fresh attempt: durable intent first, credit second.
                        try
                        {
                            await _dataService.SaveViewerGoalCompletionAsync(new ViewerGoalCompletion
                            {
                                GoalId = goal.Id,
                                ViewerId = viewerId,
                                Username = username,
                                Platform = platform,
                                RewardApplied = false,
                                RewardCreditPending = true
                            });
                        }
                        catch (Exception ex)
                        {
                            _logger.LogCritical(ex,
                                "CRITICAL: failed to persist the pending-credit marker for social goal {Goal} (viewer {ViewerId}) — the currency reward of {Amount} was NOT credited to {Username} ({Platform}) and will be retried on the next evaluation",
                                goal.Name, viewerId, rewardAmount, username, platform);
                            continue;
                        }

                        mustCredit = true;
                    }
                    else if (!creditedInThisProcess && pendingOnEntry)
                    {
                        // Recovery (#518): a previous process died between the
                        // marker save and the applied save. The ledger decides
                        // whether the credit landed — never guess-credit.
                        var ledger = await GoalRewardCreditInLedgerAsync(
                            linkedAccounts, username, platform, goal, rewardAmount);
                        if (ledger == true)
                        {
                            // Credit already landed: finalize only.
                            _creditedAwaitingPersist.Add(rewardKey);
                        }
                        else if (ledger == false)
                        {
                            // Marker written but no credit row: the process
                            // died before (or the credit itself failed and the
                            // rollback save was lost). Discharge the intent.
                            mustCredit = true;
                        }
                        else
                        {
                            // Ledger unavailable: never double-pay on a guess.
                            _logger.LogWarning(
                                "Could not verify the currency ledger while recovering a pending social-goal reward for social goal {Goal} (viewer {ViewerId}) — assuming the credit already landed and finalizing without re-crediting",
                                goal.Name, viewerId);
                            _creditedAwaitingPersist.Add(rewardKey);
                        }
                    }
                    // creditedInThisProcess: #499 fast path — the credit landed
                    // in this process and only the final save is outstanding.

                    if (mustCredit)
                    {
                        var rewardApplied = await _currencyService.AddCurrencyAsync(
                            username, platform, rewardAmount, "Vyral goal: " + goal.Name, BonusTransactionType);
                        if (!rewardApplied)
                        {
                            _logger.LogCritical(
                                "CRITICAL: currency reward of {Amount} for social goal {Goal} was not applied to {Username} ({Platform}, viewer {ViewerId}) — completion recorded with RewardApplied=false and the reward will be retried on the next evaluation",
                                rewardAmount, goal.Name, username, platform, viewerId);
                            try
                            {
                                await _dataService.SaveViewerGoalCompletionAsync(new ViewerGoalCompletion
                                {
                                    GoalId = goal.Id,
                                    ViewerId = viewerId,
                                    Username = username,
                                    Platform = platform,
                                    RewardApplied = false,
                                    RewardCreditPending = false
                                });
                            }
                            catch (Exception ex)
                            {
                                // The pending marker survives: the next
                                // evaluation recovers it via the ledger (no
                                // credit row → the credit is retried there).
                                _logger.LogError(ex,
                                    "Failed to roll back the pending-credit marker for social goal {Goal} (viewer {ViewerId}) — the reward will be retried on the next evaluation",
                                    goal.Name, viewerId);
                            }

                            continue;
                        }

                        // Mark the credit as landed BEFORE the final save
                        // (#499): a retry in this process then skips both the
                        // credit and the ledger check. Removed only once the
                        // final save succeeds.
                        _creditedAwaitingPersist.Add(rewardKey);
                    }
                }

                try
                {
                    await _dataService.SaveViewerGoalCompletionAsync(new ViewerGoalCompletion
                    {
                        GoalId = goal.Id,
                        ViewerId = viewerId,
                        Username = username,
                        Platform = platform,
                        RewardApplied = true,
                        RewardCreditPending = false
                    });
                }
                catch (Exception ex)
                {
                    if (isCurrencyReward)
                    {
                        // Credit landed but the applied-save did not persist.
                        // The durable pending marker (and the in-memory mark)
                        // stay: the next evaluation — in this process or after
                        // a restart — retries only this save (and then
                        // announces once), never the credit. No announcement
                        // now: it must match the single credit and the
                        // persisted completion.
                        _logger.LogCritical(ex,
                            "CRITICAL: currency reward of {Amount} for social goal {Goal} was credited to {Username} ({Platform}, viewer {ViewerId}) but persisting RewardApplied=true failed — the pending-credit marker is held durably so the next evaluation retries only the save and will not credit again",
                            rewardAmount, goal.Name, username, platform, viewerId);
                    }
                    else
                    {
                        _logger.LogError(ex,
                            "Failed to persist completion for social goal {Goal} (viewer {ViewerId}) — will be retried on the next evaluation",
                            goal.Name, viewerId);
                    }

                    continue;
                }

                _creditedAwaitingPersist.Remove(rewardKey);
            }
            finally
            {
                _rewardGate.Release();
            }

            // Badge/Multiplier rewards are declarative — no direct action here.

            _logger.LogInformation("Viewer {ViewerId} completed social goal {Goal}", viewerId, goal.Name);

            try
            {
                await _eventBus.PublishAsync(new ViewerGoalCompletedEvent
                {
                    Source = platform,
                    ViewerId = viewerId,
                    Username = username,
                    Platform = platform,
                    GoalName = goal.Name,
                    RewardDescription = DescribeReward(goal)
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to publish ViewerGoalCompletedEvent for goal {Goal} (viewer {ViewerId})",
                    goal.Name, viewerId);
            }
        }
    }

    /// <summary>
    /// Recovery check (issue #518): did a Bonus credit for this goal already
    /// land in the currency ledger? Returns true when a matching transaction
    /// (type, amount and "Vyral goal: {name}" reason) exists, false when the
    /// ledger was searched and no match exists, and null when the ledger
    /// could not be fully searched (caller must not guess-credit).
    /// Identities searched: the triggering (username, platform) plus every
    /// linked account — unified balances may have routed the original credit
    /// to a linked account's canonical row under a different pair.
    /// Residual: a goal renamed/repriced while its marker was pending makes
    /// the original credit unmatchable; recovery then credits at the current
    /// goal settings. (The audit row itself is best-effort in CurrencyService,
    /// so recovery also relies on the marker + in-memory mark when the row
    /// check comes back empty in the same process.)
    /// </summary>
    private async Task<bool?> GoalRewardCreditInLedgerAsync(
        IEnumerable<LinkedAccount> linkedAccounts, string username, string platform, SocialGoal goal, int rewardAmount)
    {
        var reason = "Vyral goal: " + goal.Name;
        var candidates = new List<(string Username, string Platform)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? u, string? p)
        {
            if (!string.IsNullOrWhiteSpace(u) && !string.IsNullOrWhiteSpace(p)
                && seen.Add($"{u}|{p}"))
            {
                candidates.Add((u, p));
            }
        }

        AddCandidate(username, platform);
        foreach (var account in linkedAccounts)
        {
            AddCandidate(account.Username, account.Platform);
        }

        var anyError = false;
        foreach (var (candidateUsername, candidatePlatform) in candidates)
        {
            try
            {
                var history = await _currencyService.GetTransactionHistoryAsync(
                    candidateUsername, candidatePlatform, 200);
                if (history.Any(t =>
                        t.Amount == rewardAmount
                        && string.Equals(t.TransactionType, BonusTransactionType, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(t.Reason?.Trim(), reason, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                anyError = true;
                _logger.LogWarning(ex,
                    "Failed to read currency history for {Username} ({Platform}) while recovering a pending social-goal reward for {Goal}",
                    candidateUsername, candidatePlatform, goal.Name);
            }
        }

        return anyError ? null : false;
    }

    /// <summary>
    /// Parses a goal's <see cref="SocialGoal.RequiredPlatforms"/> csv
    /// ("All", empty or whitespace → null = no platform restriction).
    /// Comparisons are case-insensitive.
    /// </summary>
    private static HashSet<string>? ParseRequiredPlatforms(string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv))
        {
            return null;
        }

        var tokens = csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0 || tokens.Any(t => t.Equals("All", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return tokens.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Distinct platforms among the statuses matching <paramref name="predicate"/>,
    /// restricted to <paramref name="required"/> when it is not null.
    /// </summary>
    private static int CountStatusPlatforms(
        IEnumerable<ViewerPlatformStatus> statuses,
        Func<ViewerPlatformStatus, bool> predicate,
        HashSet<string>? required)
    {
        return statuses
            .Where(predicate)
            .Select(s => s.Platform)
            .Where(p => !string.IsNullOrWhiteSpace(p) && (required is null || required.Contains(p)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
    }

    public Task<IEnumerable<SocialGoal>> GetGoalsAsync()
    {
        return _dataService.GetSocialGoalsAsync();
    }

    public async Task SaveGoalAsync(SocialGoal goal)
    {
        goal.UpdatedAt = DateTime.UtcNow;
        await _dataService.SaveSocialGoalAsync(goal);
    }

    public Task DeleteGoalAsync(Guid id)
    {
        return _dataService.DeleteSocialGoalAsync(id);
    }

    public Task<int> GetCompletionCountAsync(Guid goalId)
    {
        return _dataService.GetGoalCompletionCountAsync(goalId);
    }

    private static string DescribeReward(SocialGoal goal)
    {
        if (goal.RewardType.Equals(CurrencyRewardType, StringComparison.OrdinalIgnoreCase))
        {
            return $"{(int)goal.RewardValue} points";
        }

        if (goal.RewardType.Equals(MultiplierRewardType, StringComparison.OrdinalIgnoreCase))
        {
            return $"{goal.RewardValue:0.##}x earnings multiplier";
        }

        if (goal.RewardType.Equals(BadgeRewardType, StringComparison.OrdinalIgnoreCase))
        {
            return "a new badge";
        }

        return goal.RewardType;
    }
}
