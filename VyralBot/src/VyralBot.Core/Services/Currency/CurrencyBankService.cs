using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using VyralBot.Data;
using VyralBot.Data.Entities;

namespace VyralBot.Core.Services.Currency;

/// <summary>
/// Service for managing user bank accounts with deposits, withdrawals, and interest.
/// </summary>
public class CurrencyBankService : ICurrencyBankService
{
    private readonly ILogger<CurrencyBankService> _logger;
    private readonly IDataService _dataService;
    private readonly ICurrencyService _currencyService;

    // Session-scoped map of the last successful withdrawal per viewer. Keyed on
    // the lower-cased "username:platform" identity the bank was called with, so
    // the cooldown cannot be bypassed by casing changes. Durable across app
    // restarts via the CurrencyTransactions audit trail (see GetLastWithdrawalUtcAsync).
    private readonly ConcurrentDictionary<string, DateTime> _lastWithdrawalUtc = new();

    // Bank rows are mutated read-modify-write (read BankBalance, add/subtract,
    // save the whole row). Two concurrent !withdraw commands would both read
    // the same balance and double-withdraw (the wallet credit makes it real
    // money creation); two concurrent deposits can lose one. These per-account
    // gates serialize bank mutations for one viewer while different viewers
    // proceed in parallel. Lock order is always bank gate -> currency gate
    // (Deposit/Withdraw call into CurrencyService while holding it), so it can
    // never deadlock against CurrencyService's own account gates.
    // Bounded eviction (mirrors CurrencyService._accountGates, issue #130):
    // this static map would otherwise grow forever — one semaphore per viewer
    // ever seen — in a 24/7 process. Each entry is a holder whose RefCount
    // pins it while any caller has issued it and not yet finished (the whole
    // issue -> WaitAsync -> work -> release span); the sweep may only evict
    // by CAS-claiming RefCount 0 -> -1, so a just-issued gate can never be
    // orphaned and split one account across two semaphores (double-withdraw).
    // An evicted idle viewer simply gets a fresh gate on its next operation.
    private sealed class BankGateHolder
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        /// <summary>0 = mapped and unpinned (evictable), &gt; 0 = pinned by that
        /// many callers between issue and release, -1 = claimed by the evictor.</summary>
        public int RefCount;
    }

    private static readonly ConcurrentDictionary<string, BankGateHolder> _bankAccountGates = new();
    private const int BankGateEvictionThreshold = 10_000;
    private static readonly long BankGateSweepIntervalTicks = TimeSpan.FromMinutes(1).Ticks;
    private static long _nextBankGateSweepTicksUtc;

    /// <summary>Issues and pins the viewer's gate holder; balance every pin
    /// with <see cref="ReleaseBankAccountGate"/> (normally via
    /// <see cref="AcquireBankAccountGateAsync"/>).</summary>
    private static BankGateHolder GetBankAccountGate(string username, string platform)
    {
        var key = $"{username.ToLowerInvariant()}:{platform.ToLowerInvariant()}";
        while (true)
        {
            var holder = _bankAccountGates.GetOrAdd(key, static _ => new BankGateHolder());
            if (Interlocked.Increment(ref holder.RefCount) > 0)
            {
                EvictIdleBankGatesIfNeeded();
                return holder;
            }

            // Evictor claimed this holder (-1) between GetOrAdd and the pin:
            // undo and retry on a fresh holder.
            Interlocked.Decrement(ref holder.RefCount);
            Thread.Yield();
        }
    }

    /// <summary>Waits on the pinned gate; drops the pin if the wait fails.</summary>
    private static async Task<BankGateHolder> AcquireBankAccountGateAsync(string username, string platform)
    {
        var holder = GetBankAccountGate(username, platform);
        try
        {
            await holder.Semaphore.WaitAsync();
            return holder;
        }
        catch
        {
            Interlocked.Decrement(ref holder.RefCount);
            throw;
        }
    }

    /// <summary>Releases the semaphore, then drops the pin (semaphore first,
    /// so the sweep cannot claim the holder while it is still held).</summary>
    private static void ReleaseBankAccountGate(BankGateHolder holder)
    {
        holder.Semaphore.Release();
        Interlocked.Decrement(ref holder.RefCount);
    }

    /// <summary>
    /// Trims <see cref="_bankAccountGates"/> when it grows past
    /// <see cref="BankGateEvictionThreshold"/>: at most one sweep per minute
    /// (Interlocked claim on the next-sweep timestamp), removing only holders
    /// nobody has pinned — claimed atomically via CAS RefCount 0 -&gt; -1
    /// (issue #130). Best-effort and allocation-free when idle.
    /// </summary>
    private static void EvictIdleBankGatesIfNeeded()
    {
        if (_bankAccountGates.Count <= BankGateEvictionThreshold)
        {
            return;
        }

        var now = DateTime.UtcNow.Ticks;
        var next = Interlocked.Read(ref _nextBankGateSweepTicksUtc);
        if (now < next)
        {
            return;
        }

        // Claim the sweep slot; concurrent callers keep using their gates.
        if (Interlocked.CompareExchange(
                ref _nextBankGateSweepTicksUtc, now + BankGateSweepIntervalTicks, next) != next)
        {
            return;
        }

        foreach (var pair in _bankAccountGates)
        {
            if (Interlocked.CompareExchange(ref pair.Value.RefCount, -1, 0) == 0)
            {
                ((System.Collections.Generic.ICollection<KeyValuePair<string, BankGateHolder>>)_bankAccountGates).Remove(pair);
            }
        }
    }

    public CurrencyBankService(
        ILogger<CurrencyBankService> logger,
        IDataService dataService,
        ICurrencyService currencyService)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _dataService = dataService ?? throw new ArgumentNullException(nameof(dataService));
        _currencyService = currencyService ?? throw new ArgumentNullException(nameof(currencyService));
    }

    /// <summary>
    /// Validates the configured withdrawal-penalty percent (issue #196).
    /// A percent outside [0, 100] or non-finite (NaN / ±Infinity — the
    /// "non-numeric" values a corrupted DB row or a failed UI parse can
    /// carry) must never reach the penalty arithmetic in
    /// <see cref="WithdrawAsync"/>: a negative penalty would credit the
    /// wallet MORE than the bank was deducted (minted points). Finite
    /// values clamp into [0, 100]; non-finite values fall back to the
    /// 0 default (no penalty). Applied at both seams — here on read
    /// (covers legacy DB rows however they got there) and in
    /// <see cref="CurrencyService.SaveSettingsAsync"/> on write — so an
    /// invalid stored value can never do arithmetic, and a newly saved
    /// invalid value is corrected instead of persisted.
    /// </summary>
    internal static double SanitizeWithdrawalPenaltyPercent(double configured)
        => !double.IsFinite(configured) ? 0.0 : Math.Clamp(configured, 0.0, 100.0);

    public async Task<BankSettings> GetBankSettingsAsync()
    {
        var settings = await _currencyService.GetSettingsAsync();
        var configuredPenalty = settings?.BankWithdrawalPenalty ?? 0.0;
        var penaltyPercent = SanitizeWithdrawalPenaltyPercent(configuredPenalty);
        if (penaltyPercent != configuredPenalty)
        {
            _logger.LogWarning(
                "Stored BankWithdrawalPenalty {Configured} is outside the valid percent range — using {Sanitized} (finite values clamp to [0, 100], non-finite fall back to 0); re-save the currency settings to persist the correction",
                configuredPenalty, penaltyPercent);
        }

        return new BankSettings(
            Enabled: settings?.BankEnabled ?? false,
            DailyInterestRate: settings?.BankInterestRate ?? 1.0,
            MaxBankBalance: settings?.BankMaxBalance ?? 1000000,
            WithdrawalPenaltyPercent: penaltyPercent,
            WithdrawalCooldownMinutes: settings?.BankWithdrawalCooldownMinutes ?? 0,
            // Same single read as the math above (issue #213): carried on the
            // snapshot so Deposit/Withdraw never re-read settings after the
            // transfer lands just to name the currency in the reply.
            CurrencyName: settings?.CurrencyName ?? "Points"
        );
    }

    public async Task<(bool Success, string Message)> DepositAsync(string username, string platform, int amount)
    {
        if (amount <= 0)
            return (false, "Deposit amount must be positive.");

        var bankSettings = await GetBankSettingsAsync();
        if (!bankSettings.Enabled)
            return (false, "Banking is currently disabled.");

        var gate = await AcquireBankAccountGateAsync(username, platform);
        try
        {
            // Check wallet balance
            var balance = await _currencyService.GetBalanceAsync(username, platform);
            if (balance < amount)
                return (false, $"Insufficient wallet balance (have {balance:N0}, need {amount:N0}).");

            // Check max bank balance
            UserBankAccount account;
            try
            {
                account = await GetOrCreateAccountAsync(username, platform);
            }
            catch (Exception ex)
            {
                // No money has moved yet (the wallet debit below has not run),
                // so the deposit simply fails retryable.
                _logger.LogError(ex,
                    "Failed to load or create the bank account for deposit of {Amount} by {Username} ({Platform}) — no wallet debit issued, retry is safe",
                    amount, username, platform);
                return (false, "Deposit failed — please try again in a moment.");
            }

            if (bankSettings.MaxBankBalance > 0 && (long)account.BankBalance + amount > bankSettings.MaxBankBalance)
                return (false, $"Deposit would exceed bank cap of {bankSettings.MaxBankBalance:N0}.");

            // Remove from wallet (the claim). RemoveCurrencyAsync reports
            // failure by returning false (it never throws in production) —
            // the bool MUST be checked, and a throw from any other
            // implementation is treated the same way (issue #196, mirror of
            // the #162 wallet-credit check in WithdrawAsync): no bank
            // credit has been issued yet, so the deposit simply fails
            // retryable — never report success for money that did not move.
            var bankBalanceBefore = account.BankBalance;
            var totalDepositedBefore = account.TotalDeposited;
            bool removed;
            try
            {
                removed = await _currencyService.RemoveCurrencyAsync(
                    username, platform, amount, "Bank deposit", "BankDeposit");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Wallet debit of {Amount} for deposit by {Username} ({Platform}) threw — no bank credit issued, retry is safe",
                    amount, username, platform);
                return (false, "Deposit failed — please try again in a moment.");
            }

            if (!removed)
                return (false, "Failed to deduct from wallet.");

            // Add to bank. The wallet debit above has landed, so a failed
            // bank-credit save must refund the wallet debit (checked bool +
            // catch, same pattern as WithdrawAsync's revert): an unchecked
            // failed credit would silently destroy the deposited points
            // while the exception propagated as if the deposit had failed
            // cleanly (issue #196).
            account.BankBalance += amount;
            account.TotalDeposited += amount;
            account.UpdatedAt = DateTime.UtcNow;
            try
            {
                await _dataService.SaveUserBankAccountAsync(account);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Failed to save bank credit of {Amount} for {Username} ({Platform}) after the wallet debit landed — refunding the wallet debit",
                    amount, username, platform);
                account.BankBalance = bankBalanceBefore;
                account.TotalDeposited = totalDepositedBefore;

                var refunded = false;
                try
                {
                    refunded = await _currencyService.AddCurrencyAsync(
                        username, platform, amount, "Bank deposit refund", "BankDepositRefund");
                }
                catch (Exception refundEx)
                {
                    _logger.LogCritical(refundEx,
                        "CRITICAL: wallet refund of {Amount} for failed deposit by {Username} ({Platform}) threw after the bank credit save failed — the wallet debit landed without a bank credit, manual adjustment may be needed",
                        amount, username, platform);
                }

                if (!refunded)
                {
                    _logger.LogCritical(
                        "CRITICAL: wallet refund of {Amount} for failed deposit by {Username} ({Platform}) did not land after the bank credit save failed — the wallet debit landed without a bank credit, manual adjustment may be needed",
                        amount, username, platform);
                }

                // A landed refund leaves the deposit retryable; a failed
                // refund is the CRITICAL-logged manual-adjustment case
                // above. Either way the deposit never reports success.
                return (false, "Deposit failed — please try again in a moment.");
            }

            // Issue #213: no trailing GetSettingsAsync here — the reply names
            // the currency from the same pre-transfer snapshot (bankSettings)
            // that gated the cap check, so one operation = one settings read.
            _logger.LogInformation("{Username} ({Platform}) deposited {Amount} to bank", username, platform, amount);
            return (true, $"🏦 Deposited {amount:N0} {bankSettings.CurrencyName}. Bank balance: {account.BankBalance:N0}");
        }
        finally
        {
            ReleaseBankAccountGate(gate);
        }
    }

    public async Task<(bool Success, string Message)> WithdrawAsync(string username, string platform, int amount)
    {
        if (amount <= 0)
            return (false, "Withdrawal amount must be positive.");

        var bankSettings = await GetBankSettingsAsync();
        if (!bankSettings.Enabled)
            return (false, "Banking is currently disabled.");

        var gate = await AcquireBankAccountGateAsync(username, platform);
        try
        {
            var account = await _dataService.GetUserBankAccountAsync(username, platform);
            if (account == null || account.BankBalance < amount)
                return (false, $"Insufficient bank balance (have {account?.BankBalance ?? 0:N0}).");

            // Enforce the configured withdrawal cooldown: reject while the viewer's
            // last successful withdrawal is still inside the cooldown window.
            // A setting of 0 (or unset) keeps withdrawals permissive (no cooldown).
            if (bankSettings.WithdrawalCooldownMinutes > 0)
            {
                var lastWithdrawal = await GetLastWithdrawalUtcAsync(username, platform);
                if (lastWithdrawal.HasValue)
                {
                    var cooldownEnd = lastWithdrawal.Value.AddMinutes(bankSettings.WithdrawalCooldownMinutes);
                    if (cooldownEnd > DateTime.UtcNow)
                    {
                        var minutesLeft = (int)Math.Ceiling((cooldownEnd - DateTime.UtcNow).TotalMinutes);
                        _logger.LogInformation(
                            "Withdrawal for {Username} ({Platform}) rejected: cooldown active for {Minutes} more minute(s)",
                            username, platform, minutesLeft);
                        return (false, $"🏦 Withdrawal on cooldown — try again in ~{minutesLeft} min.");
                    }
                }
            }

            // Calculate penalty
            var penalty = (int)(amount * bankSettings.WithdrawalPenaltyPercent / 100.0);
            var netAmount = Math.Max(0, amount - penalty);

            // Deduct from bank (the claim). If the save faults, no wallet
            // credit has been issued yet, so the withdrawal simply fails
            // retryable — never report success for money that did not move.
            var bankBalanceBefore = account.BankBalance;
            var totalWithdrawnBefore = account.TotalWithdrawn;
            account.BankBalance -= amount;
            account.TotalWithdrawn += amount;
            account.UpdatedAt = DateTime.UtcNow;
            try
            {
                await _dataService.SaveUserBankAccountAsync(account);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Failed to save bank deduction for withdrawal of {Amount} by {Username} ({Platform}) — no wallet credit issued, retry is safe",
                    amount, username, platform);
                account.BankBalance = bankBalanceBefore;
                account.TotalWithdrawn = totalWithdrawnBefore;
                return (false, "Withdrawal failed — please try again in a moment.");
            }

            // Add net amount to wallet. AddCurrencyAsync reports failure by
            // returning false (it never throws) — the bool MUST be checked
            // (issue #162, same pattern as auction refunds in #130): the
            // bank deduction above already landed, so an unchecked failed
            // credit would silently destroy the viewer's banked points
            // while reporting a successful withdrawal. A net amount of 0
            // (penalty consumed the whole withdrawal) needs no credit.
            var credited = netAmount <= 0;
            if (!credited)
            {
                try
                {
                    credited = await _currencyService.AddCurrencyAsync(
                        username, platform, netAmount, "Bank withdrawal", "BankWithdrawal");
                }
                catch (Exception ex)
                {
                    _logger.LogCritical(ex,
                        "CRITICAL: wallet credit of {NetAmount} for withdrawal by {Username} ({Platform}) threw after the bank deduction of {Amount} landed — reverting the bank deduction",
                        netAmount, username, platform, amount);
                }
            }

            if (!credited)
            {
                _logger.LogCritical(
                    "CRITICAL: wallet credit of {NetAmount} for withdrawal by {Username} ({Platform}) did not land after the bank deduction of {Amount} — reverting the bank deduction so the withdrawal stays retryable",
                    netAmount, username, platform, amount);

                account.BankBalance = bankBalanceBefore;
                account.TotalWithdrawn = totalWithdrawnBefore;
                account.UpdatedAt = DateTime.UtcNow;
                try
                {
                    await _dataService.SaveUserBankAccountAsync(account);
                }
                catch (Exception revertEx)
                {
                    _logger.LogCritical(revertEx,
                        "CRITICAL: could not revert bank deduction of {Amount} for {Username} ({Platform}) after its wallet credit failed — bank row is deducted without a wallet credit, manual adjustment may be needed",
                        amount, username, platform);
                }

                // The cooldown stamp below is only set on a landed credit,
                // so this failed attempt stays immediately retryable.
                return (false, "Withdrawal failed — please try again in a moment.");
            }

            _lastWithdrawalUtc[GetWithdrawalKey(username, platform)] = DateTime.UtcNow;

            // Issue #213: no trailing GetSettingsAsync here — penalty,
            // cooldown and the currency name all come from the one
            // pre-transfer snapshot (bankSettings) taken above.
            var penaltyText = penalty > 0 ? $" (penalty: {penalty:N0})" : "";
            _logger.LogInformation("{Username} ({Platform}) withdrew {Amount} from bank (penalty: {Penalty})",
                username, platform, amount, penalty);

            return (true, $"🏦 Withdrew {netAmount:N0} {bankSettings.CurrencyName}{penaltyText}. Bank balance: {account.BankBalance:N0}");
        }
        finally
        {
            ReleaseBankAccountGate(gate);
        }
    }

    private static string GetWithdrawalKey(string username, string platform)
        => $"{username.ToLowerInvariant()}:{platform.ToLowerInvariant()}";

    /// <summary>
    /// Resolve the viewer's last successful withdrawal time. The in-memory map
    /// covers the current session (including unified-balance redirected users,
    /// whose audit row is written under the canonical identity); the
    /// "BankWithdrawal" transaction trail backs it up across app restarts.
    /// </summary>
    private async Task<DateTime?> GetLastWithdrawalUtcAsync(string username, string platform)
    {
        if (_lastWithdrawalUtc.TryGetValue(GetWithdrawalKey(username, platform), out var recent))
            return recent;

        var transactions = await _dataService.GetCurrencyTransactionsAsync(username, platform, 100);
        var lastBankWithdrawal = transactions
            .FirstOrDefault(t => t.TransactionType == "BankWithdrawal");
        return lastBankWithdrawal?.Timestamp;
    }

    public async Task<UserBankAccount?> GetBankAccountAsync(string username, string platform)
    {
        return await _dataService.GetUserBankAccountAsync(username, platform);
    }

    public async Task<int> ProcessInterestPayoutsAsync()
    {
        var bankSettings = await GetBankSettingsAsync();
        if (!bankSettings.Enabled || bankSettings.DailyInterestRate <= 0)
            return 0;

        var accounts = await _dataService.GetAllBankAccountsAsync();
        int processed = 0;

        foreach (var account in accounts)
        {
            if (account.BankBalance <= 0)
                continue;

            // Only pay once per day
            if (account.LastInterestPayout.HasValue &&
                account.LastInterestPayout.Value.Date == DateTime.UtcNow.Date)
                continue;

            var interest = (int)(account.BankBalance * bankSettings.DailyInterestRate / 100.0);
            if (interest <= 0)
                continue;

            // Cap interest payout if it would exceed max
            if (bankSettings.MaxBankBalance > 0 &&
                account.BankBalance + interest > bankSettings.MaxBankBalance)
            {
                interest = bankSettings.MaxBankBalance - account.BankBalance;
                if (interest <= 0) continue;
            }

            var bankBalanceBefore = account.BankBalance;

            account.BankBalance += interest;
            account.TotalInterestEarned += interest;
            account.LastInterestPayout = DateTime.UtcNow;
            account.UpdatedAt = DateTime.UtcNow;
            await _dataService.SaveUserBankAccountAsync(account);

            // Record the interest in the transaction audit trail, consistent with
            // the other award paths (positive amount, balance before/after).
            await _dataService.SaveCurrencyTransactionAsync(new CurrencyTransaction
            {
                Username = account.Username,
                Platform = account.Platform,
                Amount = interest,
                TransactionType = "Interest",
                Reason = $"Bank interest ({bankSettings.DailyInterestRate}% daily)",
                BalanceBefore = bankBalanceBefore,
                BalanceAfter = account.BankBalance,
                Timestamp = DateTime.UtcNow
            });

            processed++;
        }

        if (processed > 0)
        {
            _logger.LogInformation("Processed interest payouts for {Count} bank accounts", processed);
        }

        return processed;
    }

    private async Task<UserBankAccount> GetOrCreateAccountAsync(string username, string platform)
    {
        var account = await _dataService.GetUserBankAccountAsync(username, platform);
        if (account != null)
            return account;

        account = new UserBankAccount
        {
            Username = username,
            Platform = platform
        };
        await _dataService.SaveUserBankAccountAsync(account);
        return account;
    }
}
