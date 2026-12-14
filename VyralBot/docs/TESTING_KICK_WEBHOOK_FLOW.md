# Testing Kick Chat and Webhook Flows

> The filename is retained for existing links. The architecture it originally
> described has changed: **Kick chat no longer arrives via webhook at all.**
> This guide covers the two transports that exist today — Pusher chat and the
> webhook events the app still subscribes to.

## Current architecture

Both transports run inside the single desktop process and publish onto the
shared `IEventBus`.

| Transport | What it carries | Entry point |
|---|---|---|
| **Pusher WebSocket** (KickLib) | Chat messages, plus subscription/gift-sub notifications, stream status/host, follower-count changes, reward redemptions and gifted Kicks | `KickLibChatService.ConnectInternalAsync` calls `IKickClient.ListenToChatRoomAsync(chatroomId)` then `ConnectAsync()`; `OnChatMessage` publishes `KickChatMessageEvent` + `ChatMessageReceivedEvent`, which `ChatViewModel.OnKickChatMessageReceivedAsync` displays |
| **Webhooks** | Only the events `WebhookCoordinatorService.EnableKickWebhooksAsync` subscribes to: `ChannelFollowed` (`channel.followed`) and `ModerationUserBanned` (`moderation.banned`) | `POST /webhooks/kick` on the embedded web server → `KickWebhookValidationMiddleware` (RSA signature, timestamp freshness, replay and body-size checks) → `WebhooksController.KickWebhook` |

Things that are **not** true anymore (do not test for them):

- Sending a Kick chat message does **not** produce a webhook. The
  `chat.message.sent` case in `WebhooksController` only logs
  `Received chat.message.sent webhook (ignoring - using Pusher WebSocket)`
  and publishes nothing, and `WebhookCoordinatorService` actively cleans up
  leftover `ChatMessageSent` subscriptions from older versions.
- Chat needs **no tunnel and no web server**. The ngrok tunnel and embedded
  server exist for webhooks (and the Control API / overlays), not for chat.
- The tunnel is started by the app (`NgrokService`, driven by
  `WebhookCoordinatorService`), not by hand. Use the in-app webhook server
  controls described below so the subscription URL matches the tunnel.

Overlap handling: subscriptions, gift subs and follows can be delivered by
both transports when a matching webhook subscription exists (for example one
registered manually in the Kick developer portal). `KickEventRouting`
deduplicates them (15-second window), and while webhook follows are confirmed
active (`WebhookFollowsActive`) the Pusher count-only follow event — which
carries no username — is suppressed in favour of the webhook's real username.

`WebhooksController` also handles `channel.unfollowed`/`channel.unfollow`,
`channel.subscription.new`/`renewal`, `channel.subscription.gifts`,
`livestream.status.updated`, `kicks.gifted` and
`livestream.metadata.updated` (acknowledged, no consumer yet) if such a
webhook is delivered, and acknowledges unknown event types with 200. The
coordinator does **not** subscribe to those types itself — subscriptions,
gifts, Kicks and stream status stay on Pusher, which already carries full
usernames.

## 1. Test Pusher chat (no tunnel needed)

### Build and launch

From `VyralBot/src/` (the app targets `net10.0-windows`):

```powershell
dotnet build VyralBot.UI/VyralBot.UI.csproj -c Debug
dotnet run --project VyralBot.UI/VyralBot.UI.csproj -c Debug
```

### Connect Kick

1. Connect Kick from the Platforms/Connections hub and complete the Kick
   setup so the stored platform has a channel ID and chatroom ID —
   `KickLibChatService` refuses to connect without them
   (`Channel ID or Chatroom ID not found in database`).
2. Open the Chat view so `ChatViewModel` subscribes before messages arrive.
   Expect a log line containing
   `Subscribed to KickChatMessageEvent (ID: ...)`.
3. Expected connection logs (log substrings):

   ```
   Connecting to Kick using KickLib - Username: ..., Channel: ...
   Starting to listen to chatroom ID: ...
   Now listening to chatroom ID: ...
   Connecting to Pusher WebSocket...
   Pusher WebSocket connected! IsConnected: True
   Successfully connected to Kick chat (KickLib) - Chatroom: ...
   KickLib client connected to Pusher (Socket ID: ...)
   ```

   The embedded web server is **not** started by connecting Kick — it starts
   on demand via the webhook infrastructure (section 2). If the log says
   `Application host started successfully (the Kestrel web server starts on demand via WebhookCoordinatorService)`,
   that is normal.

### Send a test message

1. From a **different** Kick account (or a logged-out/second browser
   session), send a message in the channel, e.g.
   `Hello from Kick! This is a test message.`
   Testing as your own broadcaster account is fine too, but note
   `ChatViewModel` suppresses the echo of your own recently sent message
   for 10 seconds.
2. **Success:** the message appears in the Chat view with the sender's
   username colour and badges, and the Kick platform shows as connected.
   `OnChatMessage` itself does not log at Information level (the
   `ChatViewModel` receipt log is Debug), so judge this path by the UI,
   not by an info-level "message received" line.
3. Repeat with a second message to confirm the flow is stable, and try a
   command (e.g. the currency balance command) to confirm the generic
   `ChatMessageReceivedEvent` pipeline sees Kick too.

## 2. Test webhooks (follows and bans)

Webhook testing needs a public URL Kick can reach, which the app provides:
`WebhookCoordinatorService` starts the embedded server on the configured
web-server port (`WebServerSettings.Port` — read the actual port from the
startup log or Settings → API & Webhooks) and starts the ngrok tunnel for
that port. Subscriptions are registered against
`{tunnel public URL}/webhooks/kick`.

### Setup

1. In **Settings → API & Webhooks**, complete ngrok setup if prompted
   (install ngrok, save the auth token), then start the webhook server —
   or enable its auto-start-on-launch setting. Expected logs:

   ```
   Starting Kestrel web server on port ...
   Web server started successfully on http://localhost:...
   Ngrok tunnel started successfully: ...
   Webhook infrastructure started successfully. Public URL: ...
   ```

   If ngrok fails to start, the coordinator keeps the local server running
   and logs that public webhook delivery is unavailable — local-only
   testing (section 3) still works, real follows will not arrive.
2. In **Platforms → Kick** settings, turn on **Enable Webhooks** (Webhook
   Settings section). The toggle requires the webhook server to be running
   and a stored Kick access token/broadcaster ID; otherwise it reports the
   problem in the webhook status text instead of enabling. Expected logs:

   ```
   Enabling Kick webhooks for broadcaster ...
   Subscribing to ChannelFollowed...
   Subscribed to ... , ID: ...
   Subscribing to ModerationUserBanned...
   Subscribed to ... , ID: ...
   Successfully enabled Kick webhooks with ... subscriptions
   ```

   Enabling follows also sets `KickEventRouting.WebhookFollowsActive`, so
   from this point the Pusher side stops publishing count-only
   `Unknown`-user follows. On later launches, existing active subscriptions
   in the database are re-enabled automatically
   (`MainViewModel.AutoEnableKickWebhooksAsync`) provided the webhook
   server is running.

### Send a real follow test

1. From a second Kick account, follow the channel.
2. **Success:** logs show

   ```
   Received Kick webhook: Type=channel.followed, ...
   Publishing KickFollowEvent: <username> (ID: ...)
   Follow event published to EventBus
   ```

   and the follow alert/notification fires with the real username. The
   Pusher follower-count update logs
   `Follower count updated to ... (follow event delivered via webhooks)`
   and does not publish a second, username-less follow.
3. Unfollow/refollow from the same account within ~15 seconds may be
   swallowed by the cross-transport dedup window — wait, or use a different
   account, before judging a missing alert as a failure.

A `moderation.banned` delivery follows the same path
(`Received moderation event ...` → published as a `KickChatMessageEvent`
system line, `<target> was banned by <moderator>`), but triggering a real
ban just to test it is usually impractical — prefer the local test below.

## 3. Optional: local manual webhook test (developers only)

Real webhooks are RSA-SHA256 signed
(`{messageId}.{timestamp}.{body}` against Kick's published public key) and
`KickWebhookValidationMiddleware` rejects unsigned deliveries with 401, as
well as stale timestamps (older than 10 minutes or more than 2 minutes in
the future), oversized bodies (256 KB cap), and replayed message IDs.

For local testing only, the middleware honours an opt-in bypass: when a
config value `Kick.AllowTestWebhooks` is `true`/`1` (Configs table, via
`IDataService.SetConfigValueAsync`) **and** the delivery is test-shaped
(message ID starting with `test-`, or the body containing `"test":true`),
signature validation is skipped. The flag is cached for 60 seconds, is off
by default, and must never be left on for a tunnel-exposed instance — while
it is on, anyone who can reach the public URL can inject forged events.
All three validation headers (`Kick-Event-Signature`,
`Kick-Event-Message-Id`, `Kick-Event-Message-Timestamp`) must still be
present, and the timestamp must be fresh.

With the webhook server running locally and the bypass on, a follow can be
exercised without a second account:

```powershell
$port = <configured web-server port, from the startup log or Settings -> API & Webhooks>

$headers = @{
    "Content-Type"                 = "application/json"
    "Kick-Event-Type"              = "channel.followed"
    "Kick-Event-Version"           = "v1"
    "Kick-Event-Signature"         = "test-signature"
    "Kick-Event-Message-Id"        = "test-follow-001"
    "Kick-Event-Message-Timestamp" = (Get-Date).ToUniversalTime().ToString("o")
}

$body = @{
    follower = @{
        username = "testfollower"
        slug     = "testfollower"
        id       = 12345
    }
} | ConvertTo-Json -Depth 5

Invoke-RestMethod -Uri "http://localhost:$port/webhooks/kick" -Method POST -Headers $headers -Body $body
```

Expected: HTTP 200, then `Publishing KickFollowEvent: testfollower`.
Use a fresh message ID (and, for repeat runs, a fresh username or a wait
past the 15-second dedup window) on every attempt — the middleware
acknowledges duplicate message IDs with 200 `Duplicate ignored` without
reprocessing.

Negative test — the retired chat path: the same request with
`Kick-Event-Type: chat.message.sent` returns 200, logs
`Received chat.message.sent webhook (ignoring - using Pusher WebSocket)`,
and no chat message appears. That is correct behaviour, not a failure.

## Troubleshooting

| Symptom | Likely cause / check |
|---|---|
| Chat message sent in Kick never appears, connection logs look fine | You are watching the webhook path — chat is Pusher-only. Confirm the `connected to Pusher` / `Now listening to chatroom` logs, that the Chat view was opened before connecting, and that you did not send as the broadcaster within the 10-second own-echo suppression window. |
| `Channel ID or Chatroom ID not found in database` | Kick platform was never fully set up. Re-run the Kick connection/setup so both IDs are stored, then reconnect. |
| `KickLib client disconnected from Pusher` | The Pusher socket dropped. Reconnect Kick; chat resumes (there is no webhook fallback for chat). |
| Follow arrives as `Unknown`, log says `New follower! Total followers: ...` | Webhook follows are not active, so the Pusher count-only fallback published. Start the webhook server and enable **Enable Webhooks** in Kick settings. |
| Follow alert missing, but log says `follow event delivered via webhooks` / `already delivered` | Expected dedup: the webhook copy (with the real username) already fired, or the same user re-followed inside the 15-second window. |
| Manual webhook POST returns 401 | Missing validation header, stale timestamp, invalid signature, or the test bypass is off. Check the `Kick.AllowTestWebhooks` config and the log line naming the reason. |
| Manual webhook POST returns 200 but nothing is published | Duplicate message ID (`Duplicate ignored`), an unknown event type (acknowledged `Acknowledged unknown Kick webhook event type: ...`), `livestream.metadata.updated` (acknowledged, no consumer), or `chat.message.sent` (deliberately ignored). |
| Enable Webhooks refuses / status says the webhook server is not running | Start the webhook server in Settings → API & Webhooks first; the toggle needs it running plus a stored Kick token and broadcaster ID. |
| ngrok tunnel URL rotated (free-plan restart) | The coordinator resubscribes Kick webhooks to the new URL automatically; if it logs that recovery failed, toggle **Enable Webhooks** off and on in Kick settings. |

## Success criteria

- [ ] Chat: a message from another Kick account appears in the Chat view
      with correct colour/badges, repeatedly, with no tunnel or webhook
      server running.
- [ ] Webhooks: with the server and tunnel running and **Enable Webhooks**
      on, a real follow publishes `KickFollowEvent` (real username) exactly
      once, and the Pusher count-only follow is suppressed.
- [ ] Negative path: a `chat.message.sent` webhook is acknowledged and
      ignored — no chat UI message, no error.
- [ ] No errors in the logs for the flows above, and a second round of
      each test behaves the same as the first.
