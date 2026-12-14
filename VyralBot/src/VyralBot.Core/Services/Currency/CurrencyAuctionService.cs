using Microsoft.Extensions.Logging;
using VyralBot.Data;
using VyralBot.Data.Entities;

namespace VyralBot.Core.Services.Currency;

/// <summary>
/// Service for managing currency auctions where viewers bid on items.
/// </summary>
public class CurrencyAuctionService : ICurrencyAuctionService
{
    private readonly ILogger<CurrencyAuctionService> _logger;
    private readonly IDataService _dataService;
    private readonly ICurrencyService _currencyService;

    // Only one auction can be active at a time, and PlaceBid is a multi-step
    // read-modify-write (read current bidder -> refund them -> deduct the new
    // bid -> save). Two bids arriving together would both read the SAME
    // previous bidder and refund them twice, and both save themselves as the
    // current bidder. A single gate serializes create/bid/resolve/cancel.
    // Public entry points take the gate; the *Core helpers assume the caller
    // holds it (PlaceBid resolves an expired auction inline, so nesting the
    // public ResolveAuctionAsync while holding the gate would deadlock).
    private readonly SemaphoreSlim _auctionGate = new(1, 1);

    public CurrencyAuctionService(
        ILogger<CurrencyAuctionService> logger,
        IDataService dataService,
        ICurrencyService currencyService)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _dataService = dataService ?? throw new ArgumentNullException(nameof(dataService));
        _currencyService = currencyService ?? throw new ArgumentNullException(nameof(currencyService));
    }

    public async Task<CurrencyAuction> CreateAuctionAsync(string itemName, string? description, int startingBid, int durationMinutes, int minBidIncrement = 10)
    {
        await _auctionGate.WaitAsync();
        try
        {
            // Check for existing active auction
            var existing = await GetActiveAuctionAsync();
            if (existing != null)
            {
                throw new InvalidOperationException("An auction is already active. End it before starting a new one.");
            }

            var auction = new CurrencyAuction
            {
                ItemName = itemName,
                Description = description,
                StartingBid = Math.Max(1, startingBid),
                MinBidIncrement = Math.Max(1, minBidIncrement),
                CurrentBid = 0,
                DurationMinutes = Math.Max(1, durationMinutes),
                StartedAt = DateTime.UtcNow,
                EndsAt = DateTime.UtcNow.AddMinutes(durationMinutes),
                Status = "Active"
            };

            await _dataService.SaveCurrencyAuctionAsync(auction);

            _logger.LogInformation("Auction started: {ItemName} (starting bid: {StartingBid}, duration: {Duration}m)",
                itemName, startingBid, durationMinutes);

            return auction;
        }
        finally
        {
            _auctionGate.Release();
        }
    }

    public async Task<(bool Success, string Message)> PlaceBidAsync(string username, string platform, int amount)
    {
        await _auctionGate.WaitAsync();
        try
        {
            return await PlaceBidCoreAsync(username, platform, amount);
        }
        finally
        {
            _auctionGate.Release();
        }
    }

    /// <summary>Ungated bid placement — callers hold <see cref="_auctionGate"/>.</summary>
    private async Task<(bool Success, string Message)> PlaceBidCoreAsync(string username, string platform, int amount)
    {
        var auction = await GetActiveAuctionAsync();
        if (auction == null)
            return (false, "No active auction right now.");

        if (DateTime.UtcNow > auction.EndsAt)
        {
            await ResolveAuctionCoreAsync(auction.Id);
            return (false, "The auction has ended!");
        }

        // Validate bid amount
        var minRequired = auction.CurrentBid > 0
            ? auction.CurrentBid + auction.MinBidIncrement
            : auction.StartingBid;

        if (amount < minRequired)
            return (false, $"Minimum bid is {minRequired:N0}. Current highest: {auction.CurrentBid:N0}");

        // Check bidder balance
        var balance = await _currencyService.GetBalanceAsync(username, platform);
        if (balance < amount)
            return (false, $"Insufficient balance (have {balance:N0}, need {amount:N0}).");

        // Capture the previous bidder's stake before overwriting anything:
        // every revert below restores exactly these values.
        var previousBidder = auction.CurrentBidder;
        var previousPlatform = auction.CurrentBidderPlatform;
        var previousBid = auction.CurrentBid;
        var previousEndsAt = auction.EndsAt;

        // CLAIM FIRST (same pattern as CancelAuctionAsync, issue #162):
        // save the new bidder as current BEFORE any money moves. If the
        // save faults, nothing was charged or refunded and the bid stays
        // retryable. Previously the save ran AFTER the deduction and the
        // outbid refund, so a save fault left the previous bidder refunded
        // and the new bidder charged while the stored auction still named
        // the previous bidder — a retry then refunded and charged both a
        // second time.
        auction.CurrentBid = amount;
        auction.CurrentBidder = username;
        auction.CurrentBidderPlatform = platform;
        auction.UpdatedAt = DateTime.UtcNow;

        // Anti-snipe: extend if bid placed near end (part of the claim, so
        // a revert restores the original EndsAt too).
        if (auction.AntiSnipeEnabled)
        {
            var timeRemaining = auction.EndsAt - DateTime.UtcNow;
            if (timeRemaining.TotalSeconds < 60)
            {
                auction.EndsAt = DateTime.UtcNow.AddSeconds(auction.AntiSnipeSeconds);
            }
        }

        try
        {
            await _dataService.SaveCurrencyAuctionAsync(auction);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to save bid of {Amount} by {Username} ({Platform}) for '{ItemName}' — no charge or refund issued, retry is safe",
                amount, username, platform, auction.ItemName);
            return (false, "Bid failed — please try again in a moment.");
        }

        // Deduct from the new bidder. If their balance changed since the
        // check above, the deduction fails and the claim is reverted, so an
        // unpaid bidder never sticks as current and the previous bidder is
        // never refunded for a bid that did not land.
        bool removed;
        try
        {
            removed = await _currencyService.RemoveCurrencyAsync(
                username, platform, amount, $"Auction bid: {auction.ItemName}", "Spend");
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex,
                "CRITICAL: deduction of {Amount} from {Username} ({Platform}) threw for '{ItemName}' after the bid claim saved — reverting the claim",
                amount, username, platform, auction.ItemName);
            removed = false;
        }

        if (!removed)
        {
            await RevertPlaceBidClaimAsync(auction, previousBidder, previousPlatform, previousBid, previousEndsAt);
            return (false, "Failed to place bid.");
        }

        // Refund the previous bidder (exactly once — the gate guarantees no
        // concurrent bid read the same previous bidder).
        if (!string.IsNullOrEmpty(previousBidder) && previousBid > 0)
        {
            var previousBidderPlatform = previousPlatform ?? platform;

            // AddCurrencyAsync reports failure by returning false (it never
            // throws) — the bool MUST be checked (issue #130, same pattern as
            // #92): overwriting the auction while the outbid refund silently
            // failed would destroy the previous bidder's points with no
            // retry left, because their bid would no longer be recorded.
            bool refunded;
            try
            {
                refunded = await _currencyService.AddCurrencyAsync(
                    previousBidder, previousBidderPlatform,
                    previousBid, $"Auction outbid refund: {auction.ItemName}", "Refund");
            }
            catch (Exception ex)
            {
                _logger.LogCritical(ex,
                    "CRITICAL: outbid refund of {PreviousBid} to {PreviousBidder} ({PreviousPlatform}) threw for '{ItemName}' — compensating the new bidder, reverting the bid claim",
                    previousBid, previousBidder, previousBidderPlatform, auction.ItemName);
                refunded = false;
            }

            if (!refunded)
            {
                _logger.LogCritical(
                    "CRITICAL: outbid refund of {PreviousBid} to {PreviousBidder} ({PreviousPlatform}) failed for '{ItemName}' after deducting {Amount} from {Username} ({Platform}) — compensating the new bidder and reverting the bid claim so the bid stays retryable",
                    previousBid, previousBidder, previousBidderPlatform, auction.ItemName, amount, username, platform);

                // Compensate: hand the new bidder their deduction back so the
                // failed bid leaves every balance exactly as it was, then
                // revert the claim so the stored auction names the previous
                // bidder again (their stake record must survive for a
                // retry). If the compensation also fails the bidder is out
                // the amount — CRITICAL-logged for manual adjustment, never
                // silently claimed as placed.
                bool compensated;
                try
                {
                    compensated = await _currencyService.AddCurrencyAsync(
                        username, platform, amount,
                        $"Auction bid refund (outbid refund failed): {auction.ItemName}", "Refund");
                }
                catch (Exception ex)
                {
                    _logger.LogCritical(ex,
                        "CRITICAL: compensation refund of {Amount} to {Username} ({Platform}) threw after the outbid refund failed for '{ItemName}' — manual adjustment may be needed",
                        amount, username, platform, auction.ItemName);
                    compensated = false;
                }

                if (!compensated)
                {
                    _logger.LogCritical(
                        "CRITICAL: compensation refund of {Amount} to {Username} ({Platform}) failed after the outbid refund failed for '{ItemName}' — manual adjustment may be needed",
                        amount, username, platform, auction.ItemName);
                }

                await RevertPlaceBidClaimAsync(auction, previousBidder, previousPlatform, previousBid, previousEndsAt);
                return (false, "Bid failed — please try again in a moment.");
            }
        }

        // Log bid. The auction row saved above is the authoritative bid
        // state and it has landed with money moved exactly once (and no
        // auction save follows the refund any more), so a fault here loses
        // only the history row — log it and still report the placed bid. A
        // user retry of the same amount is rejected by the minimum-bid
        // rule and moves no money again.
        var bid = new CurrencyAuctionBid
        {
            AuctionId = auction.Id,
            Username = username,
            Platform = platform,
            Amount = amount
        };
        try
        {
            await _dataService.SaveCurrencyAuctionBidAsync(bid);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Bid of {Amount} by {Username} ({Platform}) placed for '{ItemName}' but the bid-history row failed to save — auction state is correct, only the history entry is missing",
                amount, username, platform, auction.ItemName);
        }

        var settings = await _currencyService.GetSettingsAsync();
        var currencyName = settings?.CurrencyName ?? "Points";
        var remaining = (int)(auction.EndsAt - DateTime.UtcNow).TotalSeconds;

        return (true, $"🔨 @{username} bids {amount:N0} {currencyName} on '{auction.ItemName}'! ({remaining}s remaining)");
    }

    /// <summary>
    /// Restores the pre-bid bidder and <see cref="CurrencyAuction.EndsAt"/>
    /// after a PlaceBid claim landed but a later money step failed, so the
    /// stored auction is exactly as it was before the attempt. Callers hold
    /// <see cref="_auctionGate"/>. A failed revert save is CRITICAL-logged:
    /// the stored row then names the new bidder without the matching money
    /// movement (the same documented double-fault residual as Cancel's
    /// revert in issue #130).
    /// </summary>
    private async Task RevertPlaceBidClaimAsync(
        CurrencyAuction auction, string? previousBidder, string? previousPlatform, int previousBid, DateTime previousEndsAt)
    {
        auction.CurrentBid = previousBid;
        auction.CurrentBidder = previousBidder;
        auction.CurrentBidderPlatform = previousPlatform;
        auction.EndsAt = previousEndsAt;
        auction.UpdatedAt = DateTime.UtcNow;
        try
        {
            await _dataService.SaveCurrencyAuctionAsync(auction);
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex,
                "CRITICAL: could not revert auction {AuctionId} ('{ItemName}') to previous bidder {PreviousBidder} after a failed bid step — stored row may name an unpaid bidder or an unrefunded previous bidder, manual adjustment may be needed",
                auction.Id, auction.ItemName, previousBidder ?? "(none)");
        }
    }

    public async Task<CurrencyAuction?> GetActiveAuctionAsync()
    {
        return await _dataService.GetActiveAuctionAsync();
    }

    public async Task<(bool Resolved, string Message)> ResolveAuctionAsync(string auctionId)
    {
        await _auctionGate.WaitAsync();
        try
        {
            return await ResolveAuctionCoreAsync(auctionId);
        }
        finally
        {
            _auctionGate.Release();
        }
    }

    /// <summary>Ungated resolution — callers hold <see cref="_auctionGate"/>.</summary>
    private async Task<(bool Resolved, string Message)> ResolveAuctionCoreAsync(string auctionId)
    {
        var auction = await _dataService.GetCurrencyAuctionAsync(auctionId);
        if (auction == null || auction.Status != "Active")
            return (false, "Auction not found or already resolved.");

        auction.Status = "Completed";
        auction.UpdatedAt = DateTime.UtcNow;
        await _dataService.SaveCurrencyAuctionAsync(auction);

        if (string.IsNullOrEmpty(auction.CurrentBidder) || auction.CurrentBid == 0)
        {
            _logger.LogInformation("Auction {AuctionId} ended with no bids", auctionId);
            return (true, $"🔨 Auction for '{auction.ItemName}' ended with no bids.");
        }

        var settings = await _currencyService.GetSettingsAsync();
        var currencyName = settings?.CurrencyName ?? "Points";

        _logger.LogInformation("Auction {AuctionId} won by {Winner} for {Amount}",
            auctionId, auction.CurrentBidder, auction.CurrentBid);

        return (true, $"🔨 @{auction.CurrentBidder} won '{auction.ItemName}' for {auction.CurrentBid:N0} {currencyName}!");
    }

    public async Task<bool> CancelAuctionAsync(string auctionId)
    {
        await _auctionGate.WaitAsync();
        try
        {
            var auction = await _dataService.GetCurrencyAuctionAsync(auctionId);
            if (auction == null || auction.Status != "Active")
                return false;

            // Claim the cancellation FIRST (same pattern as redemption
            // Reject, issue #92): the status save is the claim — if it
            // throws, nothing was refunded and the cancel stays retryable
            // without minting a second refund. The refund happens only
            // after the claim is durable; on refund failure the claim is
            // reverted to Active so the cancel stays retryable.
            var previousStatus = auction.Status;
            auction.Status = "Cancelled";
            auction.UpdatedAt = DateTime.UtcNow;
            try
            {
                await _dataService.SaveCurrencyAuctionAsync(auction);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Failed to save cancellation for auction {AuctionId} — no refund issued, retry is safe",
                    auctionId);
                return false;
            }

            // Refund the current bidder. AddCurrencyAsync reports failure by
            // returning false (it never throws) — the bool MUST be checked
            // (issue #130): never claim "refunded" for a credit that did not
            // land, and never leave the auction Cancelled with the bidder
            // silently out their bid when a retry could still pay them.
            var refundedBidder = false;
            if (!string.IsNullOrEmpty(auction.CurrentBidder) && auction.CurrentBid > 0)
            {
                bool refunded;
                try
                {
                    refunded = await _currencyService.AddCurrencyAsync(
                        auction.CurrentBidder, auction.CurrentBidderPlatform ?? "Unknown",
                        auction.CurrentBid, $"Auction cancelled refund: {auction.ItemName}", "Refund");
                }
                catch (Exception ex)
                {
                    _logger.LogCritical(ex,
                        "CRITICAL: cancel refund of {Bid} to {Bidder} threw for auction {AuctionId} ('{ItemName}') — reverting the cancellation claim",
                        auction.CurrentBid, auction.CurrentBidder, auctionId, auction.ItemName);
                    refunded = false;
                }

                if (!refunded)
                {
                    _logger.LogCritical(
                        "CRITICAL: cancel refund of {Bid} to {Bidder} ({Platform}) failed for auction {AuctionId} ('{ItemName}') — reverting to {PreviousStatus} so the cancellation stays retryable",
                        auction.CurrentBid, auction.CurrentBidder, auction.CurrentBidderPlatform ?? "Unknown",
                        auctionId, auction.ItemName, previousStatus);

                    auction.Status = previousStatus;
                    auction.UpdatedAt = DateTime.UtcNow;
                    try
                    {
                        await _dataService.SaveCurrencyAuctionAsync(auction);
                    }
                    catch (Exception revertEx)
                    {
                        _logger.LogCritical(revertEx,
                            "CRITICAL: could not revert auction {AuctionId} after its cancel refund failed — row is Cancelled without a refund, manual adjustment may be needed",
                            auctionId);
                    }
                    return false;
                }

                refundedBidder = true;
            }

            if (refundedBidder)
            {
                _logger.LogInformation("Auction {AuctionId} cancelled, bidder refunded", auctionId);
            }
            else
            {
                _logger.LogInformation("Auction {AuctionId} cancelled (no bidder to refund)", auctionId);
            }
            return true;
        }
        finally
        {
            _auctionGate.Release();
        }
    }

    public async Task<IEnumerable<CurrencyAuction>> GetAuctionHistoryAsync(int limit = 20)
    {
        return await _dataService.GetAuctionHistoryAsync(limit);
    }

    public async Task<IEnumerable<CurrencyAuctionBid>> GetAuctionBidsAsync(string auctionId)
    {
        return await _dataService.GetAuctionBidsAsync(auctionId);
    }
}
