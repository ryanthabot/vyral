using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using VyralBot.Data;
using VyralBot.Data.Entities;

namespace VyralBot.Core.Services.Currency;

/// <summary>
/// Service for currency mini-games (Slots, Duel, Heist, Roulette).
/// </summary>
public class CurrencyGameService : ICurrencyGameService, IDisposable
{
    private readonly ILogger<CurrencyGameService> _logger;
    private readonly IDataService _dataService;
    private readonly ICurrencyService _currencyService;
    private readonly ConcurrentDictionary<string, DuelChallenge> _pendingDuels = new();
    private readonly ConcurrentDictionary<string, HeistSession> _activeHeists = new();
    private readonly ConcurrentDictionary<string, DateTime> _cooldowns = new();

    // Heist timing: 60s join window, resolved automatically by an internal
    // one-shot timer shortly after the window closes (self-contained — no
    // hosted service or external caller required).
    private static readonly TimeSpan HeistJoinWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan HeistResolutionBuffer = TimeSpan.FromSeconds(2);

    private static readonly string[] SlotSymbols = ["🍒", "🍋", "🔔", "⭐", "💎", "7️⃣"];

    private record DuelChallenge(string Challenger, string Opponent, string Platform, int Amount, DateTime ExpiresAt);
    private record HeistParticipant(string Username, int Amount);

    /// <summary>
    /// A running heist. Participants/list state is mutated under
    /// <see cref="Participants"/> (used as the session lock), the resolution
    /// timer is created exactly once by the first joiner, and the Resolved
    /// flag makes start/join/resolve race-free.
    /// </summary>
    private sealed class HeistSession
    {
        public List<HeistParticipant> Participants { get; } = new();
        public string Platform { get; }
        public DateTime EndsAt { get; }
        public bool Resolved { get; set; }
        public Timer? ResolutionTimer { get; set; }

        public HeistSession(string platform, DateTime endsAt)
        {
            Platform = platform;
            EndsAt = endsAt;
        }
    }

    public CurrencyGameService(
        ILogger<CurrencyGameService> logger,
        IDataService dataService,
        ICurrencyService currencyService)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _dataService = dataService ?? throw new ArgumentNullException(nameof(dataService));
        _currencyService = currencyService ?? throw new ArgumentNullException(nameof(currencyService));
    }

    public async Task<(bool CanPlay, string? Reason)> CanPlayAsync(string username, string platform, string gameType, int amount)
    {
        var gameSetting = await _dataService.GetCurrencyGameSettingAsync(gameType);
        if (gameSetting == null || !gameSetting.IsEnabled)
        {
            return (false, $"{gameType} is currently disabled.");
        }

        if (amount < gameSetting.MinBet)
        {
            return (false, $"Minimum bet is {gameSetting.MinBet:N0}.");
        }

        if (amount > gameSetting.MaxBet)
        {
            return (false, $"Maximum bet is {gameSetting.MaxBet:N0}.");
        }

        var balance = await _currencyService.GetBalanceAsync(username, platform);
        if (balance < amount)
        {
            return (false, $"Insufficient balance (have {balance:N0}, need {amount:N0}).");
        }

        // Check cooldown
        var cooldownKey = $"{gameType}:{username}:{platform}";
        if (_cooldowns.TryGetValue(cooldownKey, out var lastPlayed))
        {
            var elapsed = DateTime.UtcNow - lastPlayed;
            if (elapsed.TotalSeconds < gameSetting.CooldownSeconds)
            {
                var remaining = (int)(gameSetting.CooldownSeconds - elapsed.TotalSeconds);
                return (false, $"On cooldown ({remaining}s remaining).");
            }
        }

        return (true, null);
    }

    private void SetCooldown(string username, string platform, string gameType)
    {
        var key = $"{gameType}:{username}:{platform}";
        _cooldowns[key] = DateTime.UtcNow;
    }

    /// <inheritdoc />
    public void MarkPlayed(string username, string platform, string gameType)
        => SetCooldown(username, platform, gameType);

    public async Task<GameResult> PlaySlotsAsync(string username, string platform, int amount)
    {
        var (canPlay, reason) = await CanPlayAsync(username, platform, "Slots", amount);
        if (!canPlay)
        {
            return new GameResult(false, 0, reason!);
        }

        SetCooldown(username, platform, "Slots");

        // Spin 3 reels
        var reel1 = SlotSymbols[Random.Shared.Next(SlotSymbols.Length)];
        var reel2 = SlotSymbols[Random.Shared.Next(SlotSymbols.Length)];
        var reel3 = SlotSymbols[Random.Shared.Next(SlotSymbols.Length)];

        var display = $"[ {reel1} | {reel2} | {reel3} ]";

        int multiplier;
        if (reel1 == reel2 && reel2 == reel3)
        {
            // Jackpot: 3 of a kind
            multiplier = reel1 == "7️⃣" ? 10 : reel1 == "💎" ? 7 : 5;
        }
        else if (reel1 == reel2 || reel2 == reel3 || reel1 == reel3)
        {
            // Partial match: 2 of a kind
            multiplier = 2;
        }
        else
        {
            multiplier = 0; // Loss
        }

        var settings = await _currencyService.GetSettingsAsync();
        var currencyName = settings?.CurrencyName ?? "Points";

        if (multiplier > 0)
        {
            // long math: amount * 10 on a near-max balance overflows int and
            // silently wraps negative. Clamp the payout delta at int.MaxValue
            // (the balance add itself also saturates) so the economy can never
            // wrap.
            var winnings = (long)amount * multiplier;
            var payout = (int)Math.Min(winnings - amount, int.MaxValue);
            // AddCurrencyAsync reports failure by false (never throws): a
            // discarded result would announce a win that never landed (#456).
            var paidOut = await _currencyService.AddCurrencyAsync(username, platform, payout, "Slots win", "Gamble");
            var newBalance = await _currencyService.GetBalanceAsync(username, platform);
            if (!paidOut)
            {
                _logger.LogWarning("Slots payout of {Payout} to {Username} on {Platform} failed", payout, username, platform);
                return new GameResult(false, 0,
                    $"🎰 {display} — @{username} spun a {multiplier}x win for {winnings:N0} {currencyName}, but the payout failed and no points were credited. Balance: {newBalance:N0}");
            }
            return new GameResult(true, payout,
                $"🎰 {display} — @{username} won {winnings:N0} {currencyName} ({multiplier}x)! Balance: {newBalance:N0}");
        }
        else
        {
            var charged = await _currencyService.RemoveCurrencyAsync(username, platform, amount, "Slots loss", "Gamble");
            var newBalance = await _currencyService.GetBalanceAsync(username, platform);
            if (!charged)
            {
                _logger.LogWarning("Slots loss debit of {Amount} from {Username} on {Platform} failed", amount, username, platform);
                return new GameResult(false, 0,
                    $"🎰 {display} — @{username}'s loss could not be applied. Balance: {newBalance:N0}");
            }
            return new GameResult(false, -amount,
                $"🎰 {display} — @{username} lost {amount:N0} {currencyName}. Balance: {newBalance:N0}");
        }
    }

    public async Task<string> InitiateDuelAsync(string challenger, string platform, string opponent, int amount)
    {
        var (canPlay, reason) = await CanPlayAsync(challenger, platform, "Duel", amount);
        if (!canPlay)
        {
            return reason!;
        }

        var key = $"{opponent.ToLowerInvariant()}:{platform}";

        // TryAdd is atomic — two simultaneous challenges to the same opponent
        // cannot both pass a ContainsKey check and silently overwrite each other.
        var added = _pendingDuels.TryAdd(key,
            new DuelChallenge(challenger, opponent, platform, amount, DateTime.UtcNow.AddSeconds(60)));
        if (!added)
        {
            return $"@{opponent} already has a pending duel. They must !accept or wait for it to expire.";
        }

        return $"⚔️ @{challenger} challenges @{opponent} to a duel for {amount:N0}! Type !accept within 60s to fight!";
    }

    public async Task<GameResult> AcceptDuelAsync(string username, string platform)
    {
        var key = $"{username.ToLowerInvariant()}:{platform}";

        if (!_pendingDuels.TryRemove(key, out var duel))
        {
            return new GameResult(false, 0, "You don't have any pending duel challenges.");
        }

        if (DateTime.UtcNow > duel.ExpiresAt)
        {
            return new GameResult(false, 0, "The duel challenge has expired.");
        }

        // Check both players have enough balance
        var opponentBalance = await _currencyService.GetBalanceAsync(username, platform);
        if (opponentBalance < duel.Amount)
        {
            return new GameResult(false, 0, $"@{username} doesn't have enough balance for the duel.");
        }

        var challengerBalance = await _currencyService.GetBalanceAsync(duel.Challenger, platform);
        if (challengerBalance < duel.Amount)
        {
            return new GameResult(false, 0, $"@{duel.Challenger} no longer has enough balance for the duel.");
        }

        SetCooldown(username, platform, "Duel");
        SetCooldown(duel.Challenger, platform, "Duel");

        // 50/50 outcome
        var challengerWins = Random.Shared.Next(2) == 0;
        var winner = challengerWins ? duel.Challenger : username;
        var loser = challengerWins ? username : duel.Challenger;

        // Pay order matters: deduct the loser's stake FIRST and check the
        // result — RemoveCurrencyAsync re-validates the balance atomically, so
        // if the loser went broke between the check above and now, the duel is
        // voided instead of paying the winner with freshly minted points.
        var paid = await _currencyService.RemoveCurrencyAsync(
            loser, platform, duel.Amount, $"Duel loss vs {winner}", "Gamble");
        if (!paid)
        {
            return new GameResult(false, 0,
                $"⚔️ The duel was voided — @{loser} can no longer cover the {duel.Amount:N0} stake.");
        }

        // AddCurrencyAsync reports failure by false (never throws). The loser
        // debit above already landed, so a failed winner credit must refund
        // the loser's stake instead of announcing a win paid with destroyed
        // points (#456).
        var credited = await _currencyService.AddCurrencyAsync(winner, platform, duel.Amount, $"Duel win vs {loser}", "Gamble");
        if (!credited)
        {
            _logger.LogWarning(
                "Duel winner credit of {Amount} to {Winner} on {Platform} failed; refunding loser {Loser}",
                duel.Amount, winner, platform, loser);
            var refunded = await _currencyService.AddCurrencyAsync(
                loser, platform, duel.Amount, $"Duel refund vs {winner}", "Gamble");
            if (!refunded)
            {
                _logger.LogError(
                    "Duel winner credit and loser stake refund both failed: loser {Loser}, winner {Winner}, amount {Amount}, platform {Platform}",
                    loser, winner, duel.Amount, platform);
                return new GameResult(false, 0,
                    $"⚔️ The duel was voided — @{winner}'s winnings could not be paid and @{loser}'s {duel.Amount:N0} stake refund could not be applied either. Please ask a moderator to check @{loser}'s balance.");
            }
            return new GameResult(false, 0,
                $"⚔️ The duel was voided — @{winner}'s winnings could not be paid, and @{loser}'s {duel.Amount:N0} stake was refunded.");
        }

        var settings = await _currencyService.GetSettingsAsync();
        var currencyName = settings?.CurrencyName ?? "Points";

        return new GameResult(true, 0,
            $"⚔️ @{winner} defeated @{loser} in a duel and won {duel.Amount:N0} {currencyName}!");
    }

    public async Task<string> JoinHeistAsync(string username, string platform, int amount)
    {
        var (canPlay, reason) = await CanPlayAsync(username, platform, "Heist", amount);
        if (!canPlay)
        {
            return reason!;
        }

        var key = platform.ToLowerInvariant();
        var session = _activeHeists.GetOrAdd(key, _ => new HeistSession(platform, DateTime.UtcNow.Add(HeistJoinWindow)));

        lock (session.Participants)
        {
            // Refuse joins once the window closed or a resolution is in flight —
            // the auto-resolution timer will settle this heist shortly, and a
            // fresh heist starts with the next !heist after that.
            if (session.Resolved || DateTime.UtcNow > session.EndsAt)
            {
                return $"@{username}, the heist is already over — the crew is splitting the loot!";
            }

            if (session.Participants.Any(p => p.Username.Equals(username, StringComparison.OrdinalIgnoreCase)))
            {
                return $"@{username}, you're already in the heist!";
            }
            session.Participants.Add(new HeistParticipant(username, amount));

            // The first joiner arms the one-shot self-resolution timer.
            session.ResolutionTimer ??= new Timer(
                OnHeistResolutionTimerElapsed,
                session,
                HeistJoinWindow + HeistResolutionBuffer,
                Timeout.InfiniteTimeSpan);
        }

        // Deduct entry
        var deducted = await _currencyService.RemoveCurrencyAsync(username, platform, amount, "Heist entry", "Gamble");
        if (!deducted)
        {
            // Stake failed — pull the participant back out so they are not in the pot.
            lock (session.Participants)
            {
                session.Participants.RemoveAll(p => p.Username.Equals(username, StringComparison.OrdinalIgnoreCase));
            }
            return $"@{username}, failed to stake {amount:N0} for the heist.";
        }

        var count = session.Participants.Count;
        var remaining = Math.Max(0, (int)(session.EndsAt - DateTime.UtcNow).TotalSeconds);

        return $"🏦 @{username} joined the heist with {amount:N0}! ({count} participants, {remaining}s to join)";
    }

    /// <summary>
    /// Timer callback for the self-contained heist resolution. Disposes the
    /// one-shot timer and resolves the session, logging the outcome.
    /// </summary>
    private void OnHeistResolutionTimerElapsed(object? state)
    {
        if (state is not HeistSession session)
        {
            return;
        }

        var timer = session.ResolutionTimer;
        session.ResolutionTimer = null;
        timer?.Dispose();

        var key = session.Platform.ToLowerInvariant();
        _ = ResolveHeistSessionAsync(key, session, fromTimer: true);
    }

    public Task<HeistResult> ResolveHeistAsync(string platform)
    {
        var key = platform.ToLowerInvariant();

        if (!_activeHeists.TryGetValue(key, out var session))
        {
            return Task.FromResult(new HeistResult(false, 0, 0, "No active heist to resolve."));
        }

        return ResolveHeistSessionAsync(key, session, fromTimer: false);
    }

    private async Task<HeistResult> ResolveHeistSessionAsync(string key, HeistSession session, bool fromTimer)
    {
        try
        {
            var result = await ResolveHeistCoreAsync(key, session);

            if (fromTimer && result.Resolved)
            {
                // The timer path has no chat surface to return to; surface the outcome in the log.
                _logger.LogInformation("Heist on {Platform} auto-resolved: {Message}", session.Platform, result.Message);
            }

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resolve heist on {Platform}", session.Platform);
            return new HeistResult(false, 0, 0, "An error occurred while resolving the heist.");
        }
    }

    private async Task<HeistResult> ResolveHeistCoreAsync(string key, HeistSession session)
    {
        // Claim the session exactly once — joiners check the same flag under the
        // same lock, so no participant can slip in after resolution starts.
        lock (session.Participants)
        {
            if (session.Resolved)
            {
                return new HeistResult(false, 0, 0, "No active heist to resolve.");
            }
            session.Resolved = true;
        }

        // Only remove this exact session (a newer heist may already occupy the key).
        _activeHeists.TryRemove(new KeyValuePair<string, HeistSession>(key, session));

        var participants = session.Participants.ToList();
        var platform = session.Platform;

        if (participants.Count == 0)
        {
            return new HeistResult(false, 0, 0, "No active heist to resolve.");
        }

        var totalPot = participants.Sum(p => p.Amount);

        // Success chance scales with participants: base 30% + 5% per participant, max 80%
        var successChance = Math.Min(0.30 + (participants.Count * 0.05), 0.80);

        var winners = new List<HeistParticipant>();
        var losers = new List<HeistParticipant>();

        foreach (var p in participants)
        {
            if (Random.Shared.NextDouble() < successChance)
            {
                winners.Add(p);
            }
            else
            {
                losers.Add(p);
            }
        }

        var settings = await _currencyService.GetSettingsAsync();
        var currencyName = settings?.CurrencyName ?? "Points";

        if (winners.Count == 0)
        {
            return new HeistResult(true, participants.Count, 0,
                $"🏦 The heist failed! All {participants.Count} participants lost their bets.");
        }

        // Distribute total pot among winners (proportional to bet). Stakes
        // were deducted on join, so each winner is credited their FULL
        // share — the stake comes back as part of the share and the net
        // profit is share - stake. In the all-winners outcome the share
        // equals the stake (totalPot == winnerTotalBet), so crediting the
        // full share is exactly what returns the deducted stake and leaves
        // winners whole; treating share <= stake as "nothing to credit"
        // destroyed every winner's stake (#474).
        // AddCurrencyAsync reports failure by false (never throws): a failed
        // winner share must not be claimed as paid — refund the winner's
        // stake instead and say so in the announcement (#456).
        //
        // Partial-winner rounding (#498): floored shares can sum to less
        // than the pot (e.g. bets 10+10+11, pot 31, two winners: 15+15 or
        // 14+16), silently destroying the remainder while the announcement
        // claimed the full pot was split. Shares are therefore apportioned
        // by the largest-remainder method: each winner gets their floored
        // proportional share, and the leftover points (fewer than the winner
        // count) go one each to the winners with the largest fractional
        // remainders (ties: larger bet, then join order). Credited shares
        // then sum to exactly totalPot when every share lands, matching the
        // announcement; a failed share's points are not reallocated (the
        // winner is stake-refunded per #456) and the announcement names
        // only the sum actually credited to the paid winners.
        var winnerTotalBet = winners.Sum(w => w.Amount);
        var shares = new int[winners.Count];
        var fractionalRemainders = new long[winners.Count];
        long flooredSum = 0;
        for (var i = 0; i < winners.Count; i++)
        {
            // Integer arithmetic: the double form float-truncates exact shares
            // (30/44*44 = 29.999... -> 29), shorting winners in the all-winners
            // case where share must equal stake exactly (#474 review).
            var numerator = (long)winners[i].Amount * totalPot;
            shares[i] = (int)(numerator / winnerTotalBet);
            fractionalRemainders[i] = numerator % winnerTotalBet;
            flooredSum += shares[i];
        }

        var roundingRemainder = (int)(totalPot - flooredSum);
        if (roundingRemainder > 0)
        {
            var bonusIndexes = Enumerable.Range(0, winners.Count)
                .OrderByDescending(i => fractionalRemainders[i])
                .ThenByDescending(i => winners[i].Amount)
                .ThenBy(i => i)
                .Take(roundingRemainder);
            foreach (var bonusIndex in bonusIndexes)
            {
                shares[bonusIndex]++;
            }
        }

        var paidWinners = new List<HeistParticipant>();
        var refundedWinners = new List<HeistParticipant>();
        var unrefundedWinners = new List<HeistParticipant>();
        long paidSum = 0;
        for (var i = 0; i < winners.Count; i++)
        {
            var winner = winners[i];
            var share = shares[i];

            var paid = await _currencyService.AddCurrencyAsync(winner.Username, platform, share, "Heist win", "Gamble");
            if (paid)
            {
                paidWinners.Add(winner);
                paidSum += share;
                continue;
            }

            _logger.LogWarning(
                "Heist winner share credit of {Share} to {Username} on {Platform} failed; refunding stake {Stake}",
                share, winner.Username, platform, winner.Amount);
            var refunded = await _currencyService.AddCurrencyAsync(
                winner.Username, platform, winner.Amount, "Heist stake refund", "Gamble");
            if (refunded)
            {
                refundedWinners.Add(winner);
            }
            else
            {
                _logger.LogError(
                    "Heist winner share credit and stake refund both failed: winner {Username}, stake {Stake}, platform {Platform}",
                    winner.Username, winner.Amount, platform);
                unrefundedWinners.Add(winner);
            }
        }

        var message = $"🏦 Heist complete! {winners.Count}/{participants.Count} survived!";
        if (paidWinners.Count > 0)
        {
            var paidNames = string.Join(", ", paidWinners.Select(w => $"@{w.Username}"));
            // Announce the sum actually credited to the paid winners, not
            // the pot: when a share credit failed above, the paid winners
            // only split paidSum (#498; equals totalPot when all shares land).
            message += $" Winners: {paidNames} split {paidSum:N0} {currencyName}!";
        }
        if (refundedWinners.Count > 0)
        {
            var names = string.Join(", ", refundedWinners.Select(w => $"@{w.Username}"));
            message += $" Payouts to {names} failed — their stakes were refunded.";
        }
        if (unrefundedWinners.Count > 0)
        {
            var names = string.Join(", ", unrefundedWinners.Select(w => $"@{w.Username}"));
            message += $" Payouts to {names} failed and their stake refunds could not be applied either — please ask a moderator to check.";
        }
        return new HeistResult(true, participants.Count, winners.Count, message);
    }

    public async Task<GameResult> PlayRouletteAsync(string username, string platform, int amount, string betType)
    {
        var (canPlay, reason) = await CanPlayAsync(username, platform, "Roulette", amount);
        if (!canPlay)
        {
            return new GameResult(false, 0, reason!);
        }

        SetCooldown(username, platform, "Roulette");

        // Spin: 0-36
        var result = Random.Shared.Next(0, 37);
        var isRed = new HashSet<int> { 1, 3, 5, 7, 9, 12, 14, 16, 18, 19, 21, 23, 25, 27, 30, 32, 34, 36 }.Contains(result);
        var isBlack = result > 0 && !isRed;
        var colorEmoji = result == 0 ? "🟢" : isRed ? "🔴" : "⚫";

        var settings = await _currencyService.GetSettingsAsync();
        var currencyName = settings?.CurrencyName ?? "Points";

        var betLower = betType.ToLowerInvariant();
        bool won;
        int multiplier;

        if (betLower == "red")
        {
            won = isRed;
            multiplier = 2;
        }
        else if (betLower == "black")
        {
            won = isBlack;
            multiplier = 2;
        }
        else if (int.TryParse(betType, out var betNumber) && betNumber >= 0 && betNumber <= 36)
        {
            won = result == betNumber;
            multiplier = 36;
        }
        else
        {
            return new GameResult(false, 0, "Invalid bet. Use: red, black, or a number 0-36.");
        }

        if (won)
        {
            // long math: a straight-number hit pays 36x, which overflows int on
            // large bets. Clamp the payout delta at int.MaxValue.
            var winnings = (long)amount * multiplier;
            var payout = (int)Math.Min(winnings - amount, int.MaxValue);
            // AddCurrencyAsync reports failure by false (never throws): a
            // discarded result would announce a win that never landed (#456).
            var paidOut = await _currencyService.AddCurrencyAsync(username, platform, payout, "Roulette win", "Gamble");
            var newBalance = await _currencyService.GetBalanceAsync(username, platform);
            if (!paidOut)
            {
                _logger.LogWarning("Roulette payout of {Payout} to {Username} on {Platform} failed", payout, username, platform);
                return new GameResult(false, 0,
                    $"🎡 {colorEmoji} {result}! @{username} hit a {multiplier}x win for {winnings:N0} {currencyName}, but the payout failed and no points were credited. Balance: {newBalance:N0}");
            }
            return new GameResult(true, payout,
                $"🎡 {colorEmoji} {result}! @{username} won {winnings:N0} {currencyName} ({multiplier}x)! Balance: {newBalance:N0}");
        }
        else
        {
            var charged = await _currencyService.RemoveCurrencyAsync(username, platform, amount, "Roulette loss", "Gamble");
            var newBalance = await _currencyService.GetBalanceAsync(username, platform);
            if (!charged)
            {
                _logger.LogWarning("Roulette loss debit of {Amount} from {Username} on {Platform} failed", amount, username, platform);
                return new GameResult(false, 0,
                    $"🎡 {colorEmoji} {result}! @{username}'s loss could not be applied. Balance: {newBalance:N0}");
            }
            return new GameResult(false, -amount,
                $"🎡 {colorEmoji} {result}! @{username} lost {amount:N0} {currencyName}. Balance: {newBalance:N0}");
        }
    }

    /// <summary>
    /// Disposes any pending heist resolution timers (best effort, on shutdown).
    /// </summary>
    public void Dispose()
    {
        foreach (var session in _activeHeists.Values)
        {
            session.ResolutionTimer?.Dispose();
        }

        _activeHeists.Clear();
    }
}
