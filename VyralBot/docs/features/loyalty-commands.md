# Loyalty Commands (currency + watchtime chat surface)

The daily-driver chat economy commands. Two Core services own them, both DI
singletons invoked **directly from `ChatViewModel`** for every `!` message —
not through the DB-backed `CommandService` cooldown pipeline.

| Service | File |
|---|---|
| `CurrencyCommandService` | `src/VyralBot.Core/Services/Currency/CurrencyCommandService.cs` |
| `WatchtimeCommandService` | `src/VyralBot.Core/Services/WatchtimeCommandService.cs` |

## Command inventory

| Command (aliases) | Permission | Availability |
|---|---|---|
| `!points` / `!balance` / `!currency` (optional `@user`) | everyone | all platforms |
| `!leaderboard` / `!top` (optional count, max 10) | everyone | all platforms (currency) |
| `!watchtime` (optional `@user` / `top` / `leaderboard` / `lb`) | everyone | all platforms (watchtime) |
| `!give @user amount`, `!take @user amount` | moderator | all platforms |
| `!gamble` / `!bet`, `!slots`, `!duel`, `!accept`, `!heist`, `!roulette` | everyone | all platforms |
| `!daily`, `!rank` / `!tier` | everyone | all platforms |
| `!store` / `!shop`, `!rewards`, `!redeem` | everyone | all platforms |
| `!bank`, `!deposit`, `!withdraw` | everyone | all platforms |
| `!season` | everyone | all platforms (loyalty seasons — see `services/season-service.md`) |
| `!link`, `!linkcode`, `!linked`, `!delink` | everyone | all platforms |
| `!goals`, `!mystatus`, `!mp` / `!multiplatform` | everyone | all platforms |
| `!boost`, `!auction` (start/end/cancel/info) | moderator | all platforms |
| `!bid` | everyone | all platforms |

There is **no `!gift`** command — gifting to viewers is the moderator-only
`!give`. Replies contain no hardcoded platform names (the `!link` flow mentions
the Discord bot only in its non-Discord variant, which is correct there).

## Rate limiting (added W10)

The ChatViewModel direct-invocation path has no DB cooldowns, so both services
carry an **in-memory per-user cooldown (10 s, silent skip)**:

- `WatchtimeCommandService`: all `!watchtime` forms, keyed `platform|username`.
- `CurrencyCommandService`: read-only informational commands only
  (`!points`/`!balance`/`!currency`, `!leaderboard`/`!top`, `!rewards`,
  `!store`/`!shop`, `!rank`/`!tier`, `!bank`, `!linked`, `!goals`,
  `!mystatus`, `!season`), keyed `command|platform|username`. State-changing commands
  (games, bank transfers, redeem, link codes, mod tools) are deliberately not
  throttled here — they rely on their own protections (per-game DB cooldowns
  via `CurrencyGameService.CanPlayAsync`, escrowed stakes, daily stamps), and
  silently swallowing them could hide a real action.

Cooldown maps are bounded (cleared at 10k entries). Games register cooldowns
through `CurrencyGameService` (`MarkPlayed`); `!gamble` registers its own when
a `Gamble` game-settings row exists, else falls back to the legacy min-bet-10
path with no cooldown.

## Game payouts (`!slots` / `!duel` / `!heist` / `!roulette`) — checked results

`ICurrencyService.AddCurrencyAsync`/`RemoveCurrencyAsync` report failure by
returning `false` (they never throw for DB faults), so every balance move in
`CurrencyGameService` checks its result (issue #456):

- **Slots/roulette win payout fails:** chat is told the payout failed and no
  points were credited (`GameResult.Won == false`, amount change 0) — the win
  is never announced as paid.
- **Slots/roulette loss debit fails:** chat is told the loss could not be
  applied; no charge is claimed.
- **Duel winner credit fails (loser debit already landed):** the duel is
  voided and the loser's stake is refunded; if the refund also fails, the
  message says so and points at a moderator instead of announcing a win.
- **Heist winner shares are credited in full.** Stakes are deducted on join,
  so resolution credits each winner their full proportional share of the pot
  (their deducted stake included; net profit is share − stake). In the
  all-winners outcome every share equals its stake, so crediting the full
  share returns the stake and leaves winners whole — balances are unchanged
  by the stake round-trip, matching the "split the pot" announcement
  (issue #474; previously the `share <= stake` case credited nothing and
  destroyed winners' stakes).
- **Heist partial-winner rounding (issue #498):** shares are apportioned by
  the largest-remainder method — each winner gets their floored proportional
  share, and the leftover points (fewer than the winner count, e.g. bets
  10+10+11 against a 31 pot) go one each to the winners with the largest
  fractional remainders (ties: larger bet, then join order). Credited shares
  therefore sum to exactly the pot when every share lands, and the
  announcement's split amount is the sum actually credited to the paid
  winners — never a pot total that includes points nobody received.
- **Heist winner share credit fails:** that winner is excluded from the paid
  split announcement and their stake is refunded (also honestly reported if
  the refund fails). The failed share (including any rounding bonus) is not
  reallocated to the other winners; the announced split sum drops by the
  failed share so it still equals the credits that landed.

## Redeem behavior (`!redeem`) — atomic + workflow fan-out

`CurrencyRewardsService.RedeemRewardAsync` (the `!redeem` path) is atomic and
publishes onto the event bus:

- **Charge only on the gates.** Insufficient balance, cooldown, per-user
  limit, disabled or missing reward, or a negative `Cost` (corrupt
  legacy/imported row — `CanRedeemAsync` rejects it explicitly with a
  "negative cost" reason, issue #312, so chat shows that reason instead of
  only the generic redeem failure): no charge, no redemption row, no event.
- **Refund on save failure.** The cost is deducted first; if saving the
  redemption row or the reward counter then throws, the cost is refunded
  exactly once (`Refund` transaction) and any partially-saved row is deleted
  — the viewer does not stay charged for a redeem that did not durably
  happen, *unless the refund itself reports failure* (`AddCurrencyAsync`
  returns `false`): that case is CRITICAL-logged for manual adjustment (the
  viewer may stay charged) and is never *reported* as refunded. A refund is
  only claimed when it actually landed. Exception (issues #169/#253): a
  zero `Cost` (legacy/imported reward) is never charged, so the charge step
  itself short-circuits as a no-op success before calling
  `RemoveCurrencyAsync` — whose `<= 0` guard stays in place for other
  callers — and the redeem proceeds to its saves and publish normally; a
  *negative* `Cost` is rejected explicitly (warning logged) before any
  charge or save instead of relying on that guard incidentally blocking
  it — and `CanRedeemAsync` applies the same rejection up front (#312),
  with the charge-step guard kept as defence-in-depth. Both refund paths
  likewise short-circuit for `Cost <= 0` as a no-op
  success before calling `AddCurrencyAsync`, and a failed zero-cost redeem
  cleans up its partial row silently.
- **`rewardredeemed` fan-out.** Only after the charge and both saves are
  durable does the service publish `CurrencyRewardRedeemedEvent`, which
  `WorkflowTriggerService` dispatches onto the same canonical
  `rewardredeemed` workflow key native Twitch/Kick channel-point redeems use
  (variables `{username}`, `{platform}`, `{reward}`, `{cost}`, `{args}` =
  the viewer's input; no platform `userId` exists on this path). A chat
  redeem can therefore fire the same overlay/workflow/device flows as a
  native redeem.
- **Publish ordering (issue #129).** The publish happens *inside* the same
  per-reward gate that serializes the saves (previously it ran just after
  the gate was released, so a rapid second redeem of the same reward could
  durable-save second but publish — and thus dispatch `rewardredeemed`
  workflows — first whenever the first publish did not complete instantly).
  Same-reward publish order now matches durable-save order, for both
  auto-approved redeems and approvals. Different rewards are not serialized
  against each other (each publish still follows its own durable save), and
  downstream EventBus handler/workflow execution remains concurrent by
  design. Pinned by
  `CurrencyRedeemAtomicityTests.ConcurrentRedeems_PublishOrderMatchesDurableSaveOrder`
  and `ConcurrentApprovals_PublishOrderMatchesDurableSaveOrder` (gated first
  publish; second redeem/approval given every chance to overtake).
- **Approval-gated rewards** (`RequiresApproval`) publish nothing at redeem
  time (the row stays `Pending`); `ApproveRedemptionAsync` publishes exactly
  one event once the approval is saved. Rejection refunds and publishes
  nothing; completion never re-publishes.
- **Approve/Reject/Complete are fault-checked and serialized per redemption.**
  `AddCurrencyAsync` reports failure by returning `false` (it never throws),
  so every refund/payout result is checked: a failed-redeem compensating
  refund or a reject refund that returns `false` is CRITICAL-logged and never
  reported as refunded. Reject claims the `Rejected` save BEFORE refunding
  (if that save throws, nothing was refunded and the retry is safe); a failed
  refund reverts the claim to its previous status so the rejection stays
  retryable (a `Cost <= 0` rejection skips the refund as a no-op success and
  persists `Rejected` — see the #169 note above). Only `Pending` rows can be
  approved or rejected — an approved redemption has already published its
  effects, so refunding it would reward
  the viewer twice. A per-redemption gate serializes the three moderator
  actions, guaranteeing exactly one outcome (and at most one refund/publish)
  when two moderators race. `!daily` follows the same claim-first pattern:
  the streak claim is saved first (if that save throws, nothing is paid and
  the attempt stays retryable), the payout bool is then checked, and a
  failed payout reverts the claim fields so the attempt stays retryable the
  same day. A failed revert leaves the claim consumed with no payout
  (CRITICAL-logged) — never a second payment on retry.

## Auction refunds and account-gate eviction (issue #130)

`CurrencyAuctionService` follows the same checked-refund rules: an outbid
refund or a cancel refund that returns `false` is CRITICAL-logged and never
reported as refunded. A failed outbid refund compensates the new bidder's
deduction and leaves the stored auction unchanged (previous bidder still
current), so the bid stays retryable; a failed cancel refund reverts the
`Cancelled` claim back to `Active`. Cancel claims the status save before
refunding, mirroring redemption Reject.

The per-account currency gates (`CurrencyService._accountGates`, mirrored in
`CurrencyBankService`) are refcount-pinned holders: the bounded-eviction
sweep (past 10,000 entries) may only evict a holder by CAS-claiming its
refcount from 0, so a gate between issue and `WaitAsync` — or held by an
in-flight mutation — can never be evicted and orphaned onto a second
semaphore for the same account. Pinned by
`tests/VyralBot.UI.Tests/Issue130GateAndAuctionRefundTests.cs`.

**Follow-ups (issue #162).** `PlaceBidAsync` now claims first, like Cancel:
the new bidder is saved as current *before* any money moves, so a failed
auction save issues no charge and no refund and the bid stays retryable.
(Previously the save ran after deduct+refund, and a save fault left a
retry that could refund/charge both sides a second time.) The deduction and
the outbid refund follow the claim; either failing compensates/reverts the
claim back to the previous bidder (a failed revert save is CRITICAL-logged,
the same double-fault residual as Cancel's revert). No auction save follows
the refund any more; the bid-history row is saved last, and if that save
faults the bid is still reported placed (the auction row already landed
with money moved exactly once) and the missing history row is logged. Bank
withdrawal likewise checks the wallet-credit bool (issue #162): the bank
deduction is saved first, and a credit that returns `false` or throws
CRITICAL-logs, reverts the bank deduction, and reports failure — never
success — without consuming the withdrawal cooldown, so the withdrawal
stays immediately retryable; a failed revert save is CRITICAL-logged for
manual adjustment. Gate pins were extended in
`tests/VyralBot.UI.Tests/Issue162BankWithdrawPlaceBidAndGatePinTests.cs`:
refcount/semaphore balance back to idle on the new fault exits, and the
bank gate's eviction CAS under 32-way concurrent issue (one pinned holder,
evictable again once all pins drop).

**Follow-ups (issue #196).** `DepositAsync` mirrors the withdrawal fix:
the wallet debit (the claim) is checked — a `false` result or a throw
issues no bank credit and reports failure — and if the bank-credit save
then faults, the in-memory bank credit is restored and the wallet debit
is refunded through a checked `AddCurrencyAsync`; a refund that returns
`false` or throws is CRITICAL-logged (debit landed without a bank
credit, manual adjustment may be needed) and the deposit never reports
success. A landed refund leaves the deposit immediately retryable. The
`BankWithdrawalPenalty` percent is validated at both seams:
`GetBankSettingsAsync` (read — finite values clamp to [0, 100],
non-finite NaN/±Infinity fall back to the 0 default, so a legacy invalid
stored row can never mint points through a negative penalty) and
`CurrencyService.SaveSettingsAsync` (write — the same sanitization
corrects the value before it is persisted). Pinned by
`tests/VyralBot.UI.Tests/Issue196DepositMirrorAndPenaltyValidationTests.cs`.

**Follow-ups (issue #213).** Each `DepositAsync`/`WithdrawAsync` now uses
exactly one settings snapshot per operation: `GetBankSettingsAsync` carries
`CurrencyName` from the same pre-transfer read that feeds the cap/penalty/
cooldown math, and the success replies use it instead of a trailing
`GetSettingsAsync` re-read after the transfer lands (which could swap
values mid-operation; the #196 both-legs checked semantics are unchanged).
The write-seam penalty correction also now notifies the bound UI:
`CurrencySetting.BankWithdrawalPenalty` raises `PropertyChanged` when
sanitized in place, so the Bank & Decay tab cannot keep showing the stale
out-of-range entry. Pinned by
`tests/VyralBot.UI.Tests/Issue213TrailingSettingsAndPenaltyNotifyTests.cs`.

**Follow-ups (issue #222).** The per-redemption gates
(`CurrencyRewardsService._redemptionGates`, and `_rewardGates` audited in
the same pass) are now bounded the same way: each entry is a
refcount-pinned holder pinned for the whole issue → `WaitAsync` → work →
release span at all three moderator-action sites (Approve/Reject/Complete,
plus the inner reward gate in Approve and the reward gate in Redeem), and
the sweep past 10,000 entries (at most one per minute) evicts only
unpinned holders by CAS-claiming the refcount from 0 — so a busy channel
no longer leaks one semaphore per redemption ever processed, and a
just-issued gate can never be orphaned onto a second semaphore for the
same redemption. Pinned by
`tests/VyralBot.UI.Tests/Issue222RedemptionGateEvictionTests.cs` (map
shrinks below threshold on sweep for both maps, concurrent
Approve+Reject under eviction pressure still yields exactly one outcome,
and pin/semaphore balance on success, fault, and wait-failure exits).

**Follow-ups (issue #466).** The two remaining discarded `AddCurrencyAsync`
bools outside `CurrencyGameService` now follow the same checked pattern.
`!gamble` checks its win-payout credit: a failed payout does not announce a
win — the escrowed stake is refunded and the failure is reported in chat; if
the refund also fails, it is CRITICAL-logged for manual adjustment and chat
says the stake could not be refunded. `SocialGoalService` credits a currency
goal reward *before* persisting `RewardApplied=true`: a failed credit is
CRITICAL-logged, the completion is recorded with `RewardApplied=false` (no
completion log or `ViewerGoalCompletedEvent`), and the next evaluation
retries the credit — so the reward is never lost behind a row claiming it
was already applied. Pinned by
`tests/VyralBot.UI.Tests/Issue466DiscardedCreditFailureTests.cs`.

**Follow-ups (issue #499).** The gamble payout-fails/refund-succeeds branch
is pinned (stake restored exactly once, chat reports the payout failure
instead of a win, `Warning` rather than `Critical` — `Critical` stays reserved
for payout *and* refund both failing). For `SocialGoalService`, the inverse
fault is now covered too: if the currency credit lands but persisting
`RewardApplied=true` throws, the credit is marked in memory *before* the save
(and the completion row is re-read under a serialization gate, so concurrent
evaluations cannot both credit); the failed save is CRITICAL-logged and the
next evaluation retries only the save and the single completion announcement —
never the credit. The mark is dropped once the save succeeds. Pinned by
`tests/VyralBot.UI.Tests/Issue499PayoutRefundAndSocialGoalSaveRetryTests.cs`.

**Follow-up (issue #518).** The #499 in-memory mark did not survive a process
restart between credit and successful save, so the reward could credit twice
across a restart. `SocialGoalService` now persists a durable write-ahead
intent marker first (`ViewerGoalCompletions.RewardCreditPending=true`, saved
*before* any credit attempt; if that save fails, no credit is attempted),
credits, then persists `RewardApplied=true` with the marker cleared. A failed
credit rolls the marker back to a plain `RewardApplied=false` row (#466
shape). A row left pending by a dead process is recovered on that viewer's
next evaluation exactly once: the currency ledger (searched across the
triggering account and every linked identity, matching type/amount/reason)
decides — credit found → finalize without re-crediting; no credit row →
discharge the intent with one credit; ledger unreadable → finalize without
crediting (never double-pay on a guess). The in-process #499 gate/mark
semantics are unchanged. Residuals: a goal renamed/repriced while its marker
was pending makes the original credit unmatchable (recovery credits at the
current settings), and the ledger audit row is best-effort in
`CurrencyService`. Pinned by
`tests/VyralBot.UI.Tests/Issue518SocialGoalRestartDurabilityTests.cs`.

## Watchtime behavior

- Accrual is per `(username, platform)` row; Discord **never** accrues
  (`WatchtimeService.ShouldAccrueWatchtime`), stream platforms accrue only
  while live (`IStreamLiveRegistry`).
- `!watchtime` on Discord replies with an explicit "does not accrue on
  Discord" message instead of the generic "keep watching" text.
- `!watchtime top` uses `GetTopWatchtimeUsersAsync`: `ORDER BY TotalMinutes
  DESC, Username COLLATE NOCASE ASC, Platform ASC LIMIT @Limit`, **combined
  across platforms** (one row per platform-account; a linked viewer can appear
  once per platform). Tie-breakers match the currency leaderboard
  (`Username COLLATE NOCASE`, then `Platform`) so ties are deterministic; the
  all-viewers and active-viewers queries use the same tie-breakers.
- Leaderboard replies truncate display names at 20 chars so a max-size board
  fits platform message limits (YouTube clips ~200 chars).

## Chat hot-path throttling (issue #91)

Every non-command chat message used to do inline SQLite read-modify-write in
the generic handler (~3 SELECTs + 1 UPDATE per message). The three hot paths
now answer repeat messages from bounded in-memory stamps (4096-entry prune,
same pattern as `FirstTimeChatterService`'s burst dedup; pruning only ever
costs one DB re-check, never a wrong award). All stamps are cleared when the
active profile switches.

- **Watchtime** (`WatchtimeService.RecordUserActivityAsync`): persists at most
  once per minute per viewer. A viewer's **first** message always persists
  immediately (row creation is never delayed), and a changed non-empty
  `streamId` bypasses the throttle so stream restarts still reset the session.
  DB `LastSeenAt` can lag the real last message by under a minute — the
  5-minute inactive threshold absorbs that. A failed persist drops its stamp
  so the next message retries.
- **Chat activity** (`CurrencyService.AwardChatActivityAsync`): the cooldown
  is checked against an in-memory stamp under the existing per-account gate
  **before** any SELECT, so cooled-down repeats touch no SQLite. On a stamp
  miss the persisted `LastChatActivityUpdate` decides exactly as before and
  seeds the stamp — so a restart mid-cooldown still honors the persisted
  cooldown. When due, the award and the persisted stamp write are unchanged.
  A **failed** payout records no stamp at all (persisted or in-memory), so
  the next message retries the award (issue #140). If the payout lands but
  persisting the cooldown timestamp afterwards fails, the award stands, the
  failure is logged, and the in-memory stamp is still set to the award time
  for this process — so repeats inside the cooldown are answered from memory
  and never double-paid; the persisted stamp catches up on the next
  successful award.
- **First-chat bonus** (`CurrencyService.AwardFirstChatBonusAsync`): once a
  viewer's decision is known (bonus paid, or a currency row already existed)
  it is remembered and later messages return without a SELECT (re-checked
  under the account gate, so concurrent first messages still pay exactly
  once). A **failed** payout is deliberately not remembered — the next
  message retries, as before.

Pinned by `tests/VyralBot.UI.Tests/ChatHotPathDbThrottlingTests.cs` (counting
fake `IDataService`: DB-call counts per repeated message, window-expiry
credits, stream-id bypass, concurrent-exactly-once; issue #140 adds
failed-payout retry/no-double-credit pins and profile-switch pins proving
no stamp leaks into the new profile — watchtime first-message persistence
included).

## Known gaps (W10 audit, not fixed here — outside file ownership)

- `!top` currency leaderboard is combined per platform-account row, not a
  unified-wallet sum: a linked viewer with balances on two platforms shows as
  two entries rather than one combined total.
