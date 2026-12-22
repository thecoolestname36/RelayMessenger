# Push notifications: new channel messages while the app is closed or in the background

> **v0.2 (2026-12-21, `docs/no-server-keys-plan.md`):** no server holds a channel key any more. Push alerts on the app
> headers a web app's text carries and never decrypts, so the service-side channel crypto below is gone.

> **Superseded by `docs/relay-services-plan.md` (2026-12-15):** the POC service `RelayMessenger.Push`, its per-channel API key, `PushProof` and `scripts/release-push.sh` are gone. Push is a module of Relay Services. Kept for its research (Web Push, VAPID, browser behaviour).

Status: **Built (POC)**, 2026-12-12, on branch `push-notifications` (planned the same day, off the build before Relay Services). Uncommitted and not
deployed. Build 0 warnings; unit tests 1600 passed (Client 1222, Server 218, Push 109, Shared 51); full regression 597
passed, 0 failed after the last code change (an earlier run failed two 300 ms timing checks in `26-responsiveness.mjs`,
UR.4 and UR.6, which passed 3 of 3 alone and in the next full run). `scripts/release-push.sh` installs and releases the
service; it was dry-run in a sandbox with stubbed `sudo`, `systemctl` and `git`, not on a server. Not yet checked: the
`wss` path through the tunnel, a real push service, a real device. "Decisions made while building" is at the end.

The goal: a PWA that is in the background or closed is frozen by Android (and paused by iOS) and its relay WebSocket drops, so
a page can never notify about a new message. This adds **Web Push** (RFC 8030, VAPID RFC 8292, payload encryption RFC 8291):
a small service of ours reads the mesh traffic, decrypts the channel packets it holds keys for, and sends a push to the
browser vendors' push services, which wake the service worker, which shows a notification. The message text never leaves the
service.

This replaces the earlier foreground-only attempt (`web-notifications` branch, left as it is). Nothing from it is carried
over except small pieces copied and trimmed (see "Reuse from `web-notifications`").

## Ground rules (binding on every part of this plan)

- **The relay is unchanged.** No new relay request, no relay state, no push code in `RelayMessenger.Server`.
- **The service never publishes to MQTT.** It is a subscriber only. Nothing it does can put a packet on the radio, and radios can
  never reach it. A test asserts that no publish is ever made.
- **Message text never leaves the service.** Payloads carry the kind and the channel name only: no text, no sender name, no
  node id.
- **Channels only.** No direct messages, no sender names, no NodeInfo cache, no throttle.
- **Client work is invisible without `PushService:Url`.** A build with no URL looks exactly like the build before it: no row, no request, no
  prompt.
- **Fail closed.** The service refuses to start on a bad config; every endpoint refuses unknown origins and bad proofs.
- **Git and releases:** no git actions by workers; releases and deploys are asked for (root `AGENTS.md`). The service is
  deployed by the user.
- **Accuracy over heuristics:** a wrong guess may cost a spare notification, never a hidden one; nothing is dropped on a guess.

## Facts the design rests on (checked)

- **Android** freezes a backgrounded PWA and drops its WebSocket; the service worker has no reliable timer. Periodic Background
  Sync is Chromium-only, installed-PWA-only and hours-scale; iOS has none. Web Push is the only reliable wake-up.
- **Visible notification rule:** Chrome and iOS require every push to show a notification (`userVisibleOnly`). Chrome allows
  skipping it only when a window of the site is visible.
- **iPhone:** push works only for a Home Screen web app (iOS 16.4+), and the permission can be asked only from a tap.
- **The relay cannot classify packets** (text, position, NodeInfo and telemetry all arrive encrypted on the same channel).
  Only a holder of the channel key can read the port number, so the service holds the channel keys.
- **Node number** is `crc32(public key)` (`MeshNodeNumber`), as in firmware 2.8. The service derives a subscriber's node from
  the key they prove, never from a claim.
- **Gateways repeat packets:** the same `(from, id)` arrives more than once, so the service dedupes.
- **Channel crypto:** AES-CTR with the expanded PSK, nonce `packetId u64 LE | from u32 LE | 0`, channel hash
  `XOR(name) ^ XOR(key)`. The POC service read channels with the same construction (removed in v0.2: no server decrypts).
- **Invites** are a Meshtastic `ChannelSet` in base64url in the URL fragment (`#channel=...`, `ChannelLink`). The fragment
  never reaches a server or its logs. `ChannelSettings` has no field for custom data, so the notifications key travels in a
  second fragment parameter.
- **The location ask** (`LocationSharingService.BeforeAdding/AskIfNeeded`, `Shared/LocationAsk.razor`) is the pattern the
  notification ask copies: asked after a join or save, Enable acts straight from its tap, Skip changes nothing.
- **RFC 8291 test vector** (Appendix A) is the correctness check for the payload encryption.

## Architecture

```
 Phone (PWA)                  Push service (own server)                 Push services (FCM / Apple)
 -----------                  -------------------------                 ---------------------------
   |  check / subscribe  ----------->  HTTPS API (origin checked)
   |   (identity proof, PSK proof, channel key)
   |                                   |
 Relay (wss://<relay domain>/msh, via Cloudflare) -- msh/{region}/2/e/<channel>/# -->  MQTT subscriber (never publishes)
                                       decrypt channel packets, classify, dedupe
                                       |  alert for each matching subscription
                                       +---- encrypted push (VAPID) ---------------> wake device
   |  <---------------------------- service worker `push` event -> showNotification
   |  tap -> open the app on that channel
```

## Behaviour (decided)

### How the service reads the relay
- It connects to the relay's public **`/msh` WebSocket** (`wss://<relay domain>/msh`, through the Cloudflare tunnel), the same
  door the browsers use. No firewall rule, no extra port, **no radio login**. In dev it is `ws://localhost:<port>/msh`.
- It connects as an **anonymous web client**: MQTT 5 with the relay's authentication method (`RelayProtocol.AuthMethod`),
  **no username, no identity hello** (so the relay sends no challenge). `RelayGuards` treats a CONNECT with a username as a
  radio and one with the auth method as a web session; with no hello that session is anonymous, and may subscribe to the
  channel topics like any browser. This is a **proof of concept** choice: the spike below decides whether it holds.
- It only subscribes, and **only to the channels it pushes for**: one filter per configured channel,
  `msh/{Region}/2/e/{Name}/#`, nothing broader. It never subscribes to `msh/{Region}/2/e/#`, to other channels, to `PKI`
  (direct messages) or to anything outside `msh/`. So it is never sent traffic it has no key for, and a packet that arrives on
  any other topic (a bad filter, a broker quirk) is dropped before it is parsed. Filters are set from the config at start
  (the config is not watched) and renewed on every reconnect.
  - `Region` is required (the root topic after `msh/`, which may itself contain `/`, for example `US/CA`), and a channel name
    that contains `/`, `+`, `#` or a control character is refused at startup, because it cannot be one topic level.
  - Topic matching is exact and case-sensitive, as MQTT's is; the channel name in a packet's topic is the name its gateway
    uses, so the configured `Name` must be that name.
- A web session can publish (the relay would forward that to radios, rate-limited), so the no-publish rule is enforced in the
  service and by test, not by the relay. Nothing about the service holds a radio credential.
- History is never sent to it: history comes only in answer to `history.stream`, which it never sends.
- **Keep-alive 30 s** (Cloudflare closes idle WebSockets), reconnect with backoff (1 s doubling to 30 s), the subscription
  renewed on every connect. Every reconnect leaves a gap whose packets are lost, which is accepted for the POC; the service
  logs each disconnect and its duration, so the real gap rate through the tunnel can be read from its log.
- **Spike first (W1, before anything else):** against a local relay, connect with the auth method and no username, subscribe to
  one `msh/{region}/2/e/{name}/#`, publish a channel packet from a fake radio, and confirm it arrives; confirm the same through
  the real tunnel once. If the relay refuses an anonymous subscription or applies a limit, the fallback is the service's own
  key through the same identity proof the browsers use (the relay then sees an identified web session; nothing else changes).
- **Fallback login (same `wss` connection):** if `Relay:Username` and `Relay:Password` are set, the service sends them and the
  relay treats the session as a radio (a username means a radio wherever it connects), with no auth method. It exists for the
  case where the anonymous session is refused or limited. It is **not the default**: a radio session has no publish rate limit
  and its packets are relayed to radios as they come, so a bug or a leaked config could transmit without bound; an anonymous
  web session is rate-limited and holds no secret. Used only with a login made for the service, never the demo login.
- **Fallback transport:** TCP on the LAN with the radio login (`mqtt://host:1883`), chosen by the scheme of `Relay:Url`, if the
  tunnel proves too unstable. Not built unless needed.

### Who may subscribe (per channel)
A device may get alerts for a channel only if all three hold:
1. **Identity proof:** it proves ownership of its X25519 public key (the same challenge/answer as the relay's identity proof,
   `RelayIdentityProof` in Shared, with the challenge `id` as its `clientId` argument). This gives a proven node number for
   skipping the user's own messages and for position requests, and a key to cap endpoints by.
   - **Challenges are stateless**, so there is no pending store anyone can fill. The `id` is
     `expiry (8 bytes) | random (16) | HMAC-SHA256(serverSecret, expiry | random)[..16]` in base64url; the challenge's one-time
     private key is `HMAC-SHA256(serverSecret, "otk" | id)` (X25519 clamps any 32 bytes), so the service recomputes it from the
     `id` instead of storing it. `serverSecret` is 32 random bytes made at each start (a restart only voids challenges under a
     minute old). A bad MAC or a past expiry is `401`.
   - Not single use: within its minute an answer can be sent again. Replaying your own request is harmless (`/subscribe`
     replaces, `/check` only reads), and nobody else sees it over HTTPS.
2. **PSK proof:** `HMAC-SHA256(expandedPsk, challenge | channelName)` matches the channel's PSK held by the service.
3. **Channel key:** the channel's `ApiKey` (a bearer secret per channel, distributed in invite links) matches, compared in
   constant time.

A wrong or missing part gives `unlisted`, always the same answer, so nobody can probe which channels or keys exist.
Revocation of one person is **not** supported: rotate the channel's `ApiKey` and re-share the link. On restart the service
drops subscriptions registered with an old key (it stores a short hash of the key used).

### Which messages alert
For every packet on a configured channel, after decrypting it:
- **Text** (`TEXT_MESSAGE_APP`): alert every subscriber to that channel except the sender (proven node == `from`). When `to`
  is a node and not broadcast, only the subscriber whose node is `to`.
- **Position request** (`POSITION_APP` with `want_response`, `to` a node): alert the subscriber whose node is `to`, kind
  `position`.
- Everything else (positions, NodeInfo, telemetry, undecryptable packets, DMs, other channels) never alerts. A reaction
  (`TEXT_MESSAGE_APP` with `emoji` set) alerts like any text. (Changed 2026-12-18: a reaction never alerts; docs/reactions-plan.md.)
- Only a packet the service decrypts with the channel's PSK alerts (user, 2026-12-12). A plaintext (`Decoded`) one is ignored,
  since anyone who can publish to the topic can make it, so messages uploaded by a gateway with MQTT encryption off do not
  alert. An encrypted one is decrypted only when its channel hash matches; one that does not decrypt, or decrypts to a text
  with nothing in it, is ignored.
- Dedupe on `(from, id)` for 10 minutes, at most 10,000 entries (oldest dropped first). No throttle. A packet is remembered **only after it was decrypted and classified**,
  so a first copy that cannot be read (another gateway's channel name) does not hide a later good one.
- A packet is classified after decryption only; the service never forwards or stores text.

### The notification
- Payload (JSON, RFC 8291 encrypted): `{ "v": 1, "kind": "text" | "position", "channel": "<name>" }`.
- Title: the channel name. Body: "New message" or "Position requested".
- `tag` is the channel and kind, `renotify: true`, so many messages in a channel collapse into one entry that still alerts.
- Tapping opens the app on that channel, or focuses an open window and sends it a message. The worker names it by the
  app's conversation id, `c:<channel>` (`openWindow('./#open=' + encodeURIComponent(id))`), so `OpenLink` is copied unchanged.
- If a window of the app is visible (`clients.matchAll({ type: 'window', includeUncontrolled: true })`, any with
  `visibilityState === 'visible'`), the worker shows nothing (Chrome allows this), so a message you are reading does not
  notify. **Except on an Apple subscription** (endpoint on `push.apple.com`), where it always shows: Safari allows no silent
  push and revokes the permission of a site that sends them.
- A payload that fails to decode shows a generic "New message".
- Push headers: `TTL: 3600`, `Urgency: high`, `Topic` = a short hash of channel and kind (an undelivered alert is replaced;
  at most 32 base64url characters, RFC 8030).

### Client UI (channel editor, per channel)
A row "Notifications", **not shown at all when the build has no `PushService:Url`**. It shows for a **saved** channel and on the
**single-channel invite page** (part of that draft, saved by Join); not on "New channel" or in the multi-channel join dialog.
- "Android" includes a tablet browser with "desktop site" on (it says Linux): a touch screen tells it apart
  (`relayMessenger.ui.device`).
- On the invite page the switch starts **on** when the link carries a key and notifications are supported and not blocked,
  so the user sees it before tapping Join and can turn it off. Reviewing the import is the user's responsibility.
- **The switch and the key are part of the page's draft**: nothing is saved until **Save** (invite page: Join), and leaving
  with a change asks "Discard changes?". The row's footer says so.
- **Switch "Enable notifications"** (never reaches the mesh). Saving it off unsubscribes that channel and keeps the key.
- **The system permission is asked by Save / Join**, straight from that tap, when the saved channel is on, its key is not
  rejected and the permission is still `default`. Until then the status reads "Allow notifications when you tap Save." (or
  the button's name). A saved channel still waiting for it reads "Allow notifications.", a button that asks.
- **A saved channel without a usable key is never on**: Save writes the switch off, and a record saved that way loads off.
  An unusable typed key stays in the field with the reason, and Save does nothing until it is fixed or cleared.
- **Switch on** reveals the **key field**: masked after commit (dots plus the last 4 characters), full while focused,
  `autocomplete="off"`, with a copy button (`CopyButton`, copies the full key) and a status line under it (`aria-live`).
- **The bell** on the switch row shows the state by shape and colour, like the pin and cloud icons (no badge or circle);
  never the only signal. Filled: on. Outlined: something is still needed. Crossed out: nothing will arrive.

| State | Colour | Text |
|---|---|---|
| Switch off | Grey | "Off" |
| Off, but the stored key was rejected | Red | "Key not accepted. Ask for a new invite." |
| On, no key | Yellow | "Paste a key from an invite." |
| On, checking | Yellow | "Checking…" |
| On, service unreachable | Yellow | "Can't reach the notification service." |
| On, key accepted, permission not granted yet | Yellow | "Allow notifications." (a tap asks) |
| On, key accepted, registered | Green | "On" |
| On, key rejected | Red | "Key not accepted. Ask for a new invite." |
| Disabled: blocked | Grey | "Blocked in browser settings." |
| Disabled: not Android (POC) | Grey | "Not supported on this device." |

- **Switch disabled, with the reason beside it,** when the feature cannot work for a non-key reason: the browser has no push
  (iOS Safari outside the Home Screen: "Add the app to your Home Screen first."), or the permission is blocked
  ("Blocked in browser settings."). An unreachable service or a rejected key never disables it.
- Re-evaluated at load and when the app returns to the front.

### Invites
- `ShareUrl` appends `&push=<key>` when the channel has a `PushKey`. Only single-channel links carry it; multi-channel links
  (from Meshtastic apps) ignore `push`.
- A malformed `push` (not base64url, 16 to 64 characters) makes the whole link "Can't read this invite".
- Joining a new channel stores the key with it. In a build with no URL the key is **still stored**, nothing is shown.
- A link for an already-joined channel (same PSK and position) that would change its notifications (another `push`, or the
  switch off) opens the **channel page** with the switch on and the link's key, applied by **Update**; Cancel changes
  nothing. Where notifications can't work (unsupported, blocked, no URL) there is nothing to review: the key alone is
  saved and the thread opens. It never removes a key; a link with no `push` changes nothing. If the PSK or position also
  differs, the existing dialog and warnings run, and the key is stored with the accepted join.
- An invite opened **while the app is already open** changes only the URL fragment: `history.js` takes it out of the history
  entry and hands the address to the app, which offers it.
- `PushKey` is not part of the channel match and not of the relay conversation id, so rotating it never releases or changes
  history.

## Contracts

### Service config (`RelayMessenger.Push/appsettings.Local.json`, git-ignored)

```json
{
  "Kestrel": { "Endpoints": { "Web": { "Url": "http://0.0.0.0:5100" } } },
  "Push": {
    "Relay": { "Url": "wss://relay.sradzone.com/msh", "Region": "US" },
    "AllowedOrigins": [ "https://messenger.sradzone.com" ],
    "SubscriptionFile": "subscriptions.json",
    "VapidSubject": "mailto:you@example.com",
    "Vapid": { "PrivateKey": "<printed on first run>" },
    "Channels": [
      { "Name": "MediumFast", "Psk": "AQ==", "ApiKey": "<random, 16 to 64 base64url characters>" },
      { "Name": "Hiking", "Psk": "7Hq2m9pL0aVtXz3cYr8JbWnDfE5uKgSi1OeUhB4yTvQ=", "ApiKey": "<random>" }
    ]
  }
}
```
- **Missing `ApiKey`s are generated.** At startup every channel with no `ApiKey` gets a random one (24 bytes from the OS random
  generator, 32 base64url characters), written into `appsettings.Local.json` so it can be copied out, and logged once as
  `Generated ApiKey for channel "<name>": <key> (written to appsettings.Local.json)`.
  - The write keeps every other setting, is atomic (temp file, then rename), and creates the file with mode `600` when it did
    not exist. A key that is already set is never changed or logged.
  - The channel must come from `appsettings.Local.json` (a channel set only through environment variables or another
    source cannot be written back): the service then refuses to start and says so.
  - A file that cannot be written (read-only, no permission) also refuses to start with the reason. It never runs with a
    key it could not save, because the next restart would generate a different one and break every invite.
  - A key that is set but is not 16 to 64 base64url characters (`A-Z a-z 0-9 - _`) is refused, not replaced: the client's
    invite parser takes nothing else, so such a key would break every invite.
- **A missing VAPID private key is generated the same way:** a new P-256 key is written to `Push:Vapid:PrivateKey` in
  `appsettings.Local.json` (same rules: atomic, other settings kept, mode `600`, refuses when it cannot be saved), and the
  service goes on starting. Only the public key is logged (the client gets it from `/vapid`); the private key is never printed.
  An existing key is never replaced, because that would invalidate every subscription.
- Startup refuses (non-zero exit, message names the problem) when: a channel's
  `ApiKey` is not 16 to 64 base64url characters, a channel name is empty or repeated, a PSK is not 1, 16 or 32 bytes (so an
  unencrypted channel, empty or `0x00`, is not supported), `VapidSubject` is not `mailto:` or `https:`, or no channel is
  configured.
- Later (not in the POC): `MaxSubscribersPerChannel` and `TrustedProxyHeader` (the client IP for per-IP limits).
- Environment form `Push__Channels__0__ApiKey=...`; config is not watched, a change needs a restart. The file holds the VAPID
  key, the PSKs and the API keys (no radio password): `chmod 600`, never committed.

### Service HTTP API (JSON; CORS only for `AllowedOrigins`, anything else 403; body limit 16 KB)
- `GET /vapid` → `{ "publicKey": "<base64url P-256>" }`.
- `GET /challenge` → `{ "id": "...", "challenge": "<base64>" }`. Stateless (see "Who may subscribe"), valid 1 minute.
- `POST /check` `{ key, id, answer, channels: [{ name, proof, apiKey }] }` → `{ results: { "<name>": "allowed" | "unlisted" } }`.
  At most 32 channels. A bad identity proof is `401`; everything else is a result, never an error.
- `POST /subscribe` `{ key, id, answer, endpoint, p256dh, auth, channels: [{ name, proof, apiKey }] }` →
  `{ accepted: ["<name>"], rejected: ["<name>"] }`. **Replaces** the channel set for `(key, endpoint)`; an empty set removes the
  endpoint. So the client always sends **every** channel whose switch is on, never only the one that changed. `endpoint` must be `https` on `fcm.googleapis.com`, `*.push.apple.com`, `web.push.apple.com`,
  `*.push.services.mozilla.com` or `*.notify.windows.com`; `p256dh` is 65 bytes and `auth` 16 bytes (base64url).
  At most 10 endpoints per key and `MaxSubscribersPerChannel` per channel (`429`).
  An endpoint belongs to one key: subscribing removes it from every other, so a changed identity leaves no stale entry
  that would alert twice or alert you about your own messages.
- `POST /unsubscribe` `{ key, id, answer, endpoint }` → `204`.
- Rate limits per client IP on `/challenge`, `/check`, `/subscribe` (the IP from `TrustedProxyHeader` only when configured,
  for example `CF-Connecting-IP` behind the tunnel). `413` over the body limit.
- Subscriptions are stored in `subscriptions.json`: `{ key, endpoint, p256dh, auth, channels: [{ name, keyId }], added }`. An
  endpoint the push service answers 404 or 410 for is deleted.

### Shared (`RelayMessenger.Shared`)
- `PushProof.Compute(expandedPsk, challenge, channelName)` and `Verify`, so the client, the service and the tests agree.
- Reuses `RelayIdentityProof`, `MeshNodeNumber` and `MeshEnvelope`.

### Client
- `ChannelConfig` gains `Notify` (bool) and `PushKey` (string?). `ChannelService.TryValidate` accepts a `PushKey` that is empty or
  16 to 64 base64url characters. Old saved channels load with both unset (**`Notify` defaults to false**; the old branch's
  default was true).
- The switch and key write straight to `ChannelService`, but `ChannelEditor`'s Save rebuilds the record from the draft
  (`new ChannelConfig(...)`), so it must take `Notify` and `PushKey` from the stored record, as `MergeHistory` does for history.
  A test saves an edited channel and checks both survive.
- `ChannelLink`: `&push=` read and written as above. A new match outcome for "joined, only the push key differs".
- `PushServiceOptions { Url }` from `wwwroot/appsettings.json` (empty by default); `PushClient` (HTTP, proofs, the calls above).
- `NotificationService` (state per channel, `OnChanged`, `RequestPermissionFor`, `Offers`, key checks at load
  and on change, re-registration at load because endpoints can rotate), with pure helpers in `NotificationText` for the status,
  badge class and texts.
  - Re-registers (the full set) at load, on a switch or key change, and on `ChannelService.OnChannelsChanged`, so a removed,
    renamed or re-keyed channel stops alerting at once, not at the next load.
  - The last switch turned off sends the empty set (the service forgets the endpoint) and then unsubscribes the browser's
    push subscription. Turning a switch on again subscribes anew (`pushManager.subscribe`, new endpoint); a permission that
    is still granted is not asked again, as browsers do not re-prompt.
- `NotificationInterop` and `wwwroot/js/notifications.js`: support and permission state, `requestPermission` and subscribe (called
  before the first await inside a tap), unsubscribe.
  - `pushManager.subscribe` needs the tap too (iOS), so nothing is fetched inside it: the VAPID public key and the worker's
    registration are read ahead (at load and with `/check`), and one JS function does permission then subscribe.
  - An existing browser subscription made with another VAPID key makes `subscribe` throw: compare
    `subscription.options.applicationServerKey`, unsubscribe, subscribe again.
- `wwwroot/service-worker.js`: `push` and `notificationclick` handlers; `index.html` loads the script (cache-busted).
- Later: opening a thread, or coming back to the app with one on screen, closes that thread's notifications (`closeFor` in `notifications.js`, matched by `data.conversation`).
- `#open=<channel>` in the address and the worker's `postMessage` open the thread (`ConversationKey.ForChannel`); an unknown
  channel is ignored.
- `Views/Settings/ChannelEditor.razor` row, `CopyButton` gains `Disabled`.

## POC scope (decided 2026-12-12: as thin as possible)

Where this section and the rest of the plan differ, **this section wins**; the rest stays as the design for later.

**Android only (decided 2026-12-12). iPhone and iPad are out of the POC.**
- The client offers notifications only when `relayMessenger.ui.device()` is `android`. Anywhere else (iOS, desktop) the row
  still shows (when the build has a `PushService:Url`), with the switch **disabled and off**, a grey badge and "Not supported
  on this device." No key field, no `/check`, no prompt; an invite's key is still stored. For testing on a computer, Chrome's
  Android device emulation passes this check.
- Not built: the Apple always-show exception, the "Add the app to your Home Screen first." state, the `ios-browser` support
  case, and fetching the VAPID key ahead for the sake of the subscribe tap (only the permission request has to be in it).
- Device testing is Android Chrome as an installed app.

**Text only (decided 2026-12-12).** Position requests do not alert in the POC: the only kind is `text`, the only body
"New message". (A tapped position alert could not be answered automatically anyway: the request then arrives as history, which
the client never answers.)

**In:** the service (one `Program.cs`) reading the relay over `wss` through the tunnel as an anonymous client, one filter per
channel; decrypt to classify on the service; payload with the kind and the channel name only; per-channel `ApiKey` (generated
when missing) with PSK and identity proofs; `/vapid`, `/challenge`, `/check`, `/subscribe`, `/unsubscribe`; the endpoint host
allowlist, origin check and 10 endpoints per key; the client switch, masked key field with copy, status icon, invite `&push=`; the `push` and `notificationclick` handlers with the **deep link into the channel**.

**Deferred until the POC has worked on real devices:**
- Per-IP rate limits, `TrustedProxyHeader`, `MaxSubscribersPerChannel` and the 32-channel limit. The 16 KB body limit stays;
  challenges are stateless, so they need no cap.
- The TCP and radio-login fallbacks.
- The regression script (W5) and all docs (W6).
- Unit tests beyond these, which stay in the POC: the RFC 8291 Appendix A vector, the alert rules, "never publishes",
  `PushProof`, the stateless challenge (expired, tampered), `ApiKey` validation, the client's link parsing, and `Notify` /
  `PushKey` surviving the editor's Save.
- **Known gap: no per-IP limit** (decided 2026-12-12: ignored for the POC). Anyone who can reach the service can send
  `/challenge`, `/check` and `/subscribe` as fast as they like. Stateless challenges remove the memory risk, but not:
  - CPU: every `/check` and `/subscribe` costs an X25519 and HMACs per channel, so a flood can slow or stall the service;
  - growth of `subscriptions.json`: anyone holding an invite can make any number of identities, each with up to 10
    endpoints, while `MaxSubscribersPerChannel` is deferred too;
  - sends: every stored endpoint gets a push per message, so fake endpoints on an allowed host cost outbound requests.
  The fix later is `TrustedProxyHeader` (`CF-Connecting-IP` behind the tunnel) with ASP.NET Core's rate limiter on those
  three endpoints, plus `MaxSubscribersPerChannel`.
- In the "Tests" section and the work-package table, everything above (rate limits, caps, W5, W6, iPhone)
  is the later design, not POC work.

## Work packages

All of it is built after this plan is approved. The service stays one `Program.cs` for now; its types are `internal` with
`InternalsVisibleTo` for the test project.

| # | Owner files | Tasks |
|---|---|---|
| P0 (orchestrator) | `RelayMessenger.Shared/PushProof.cs`, stubs for every contract, DI, `PushService` config key | Compiling stubs, `PushProof` with tests, clean build |
| W1 service | `RelayMessenger.Push/*`, `RelayMessenger.Push.UnitTests/*` (new) | Spike, then the relay connection (`wss`/`ws`, anonymous web client with the auth method and no username, subscribe only, one filter per channel), keep-alive and backoff, disconnect logging, config validation, per-channel `ApiKey` (generated and written back when missing), `/check`, `/subscribe`, `/unsubscribe`, endpoint caps (rate limits and key-hash pruning are deferred), RFC 8291 encryption against the Appendix A vector, alert rules (text, position request), dedupe, no-publish test |
| W2 client data and invites | `Services/ChannelService.cs`, `Services/ChannelLink.cs`, the join flow (`Shared/ChannelJoinDialog.razor`, invite handling in `ChannelEditor.razor` and `Pages/Index.razor`), their tests | `PushKey`/`Notify`, `&push=`, key-only update, store without URL |
| W3 client push stack | `Services/PushClient.cs`, `Services/NotificationService.cs`, `Interops/NotificationInterop.cs`, `wwwroot/js/notifications.js`, `wwwroot/service-worker.js`, `wwwroot/index.html`, `Program.cs`, `wwwroot/appsettings.json`, tests | Check and subscribe flow, permission from the tap, handlers, `#open=`, load-time re-registration |
| W4 client UI | `ChannelEditor.razor` row, `Shared/NotificationAsk.razor`, `Shared/CopyButton.razor`, `Services/NotificationText.cs`, CSS, tests | Switch, field, badge, texts, ask popup, queued behind the location ask |
| W5 regression | `RelayMessenger.RegressionTests/...` (new script, a small stub of the service, `REGRESSION.md`) | UI states at 412 and 1280 px, invite flows, popup, hidden without URL; headless push delivery only if the spike (CDP `ServiceWorker.deliverPushMessage`) works |
| W6 docs | `docs/architecture.md`, `RelayMessenger.Client/AGENTS.md`, `RelayMessenger.Push/AGENTS.md`, `README.MD` | Markdown only, written against the final code |

Phase 0 is the orchestrator's; W1 to W5 can run in parallel after it. Phase 2: seams, clean build with 0 warnings, all unit-test
projects, diff review (correctness first, then the no-publish rule, then consistency and dead code), then the new regression
script alone, then `run-all.sh`, then screenshots at 412 and 1280 px. Phase 3: docs, Status line.

## Tests

- **Service:** the relay connection (the CONNECT carries the relay's auth method and no username, subscribes to exactly one `msh/{region}/2/e/{name}/#` per configured channel and
  nothing else, resubscribes after a reconnect, backs off, drops a packet from any other topic; refuses a bad region or channel name), checked against the in-process broker with the relay's own guards; every startup refusal; VAPID key generation (written once, the same key after a restart, never printed); `ApiKey` generation (a missing key is written and the other settings survive, an existing
  key is untouched, a second start generates nothing, an unwritable file or an environment-only channel refuses, the key is
  logged once); `/check` and `/subscribe` per state (wrong identity proof, PSK proof, key, endpoint host,
  caps, rate limit, body size, origin); channel-set replacement; alert rules (text to all but the sender, addressed text,
  position request, ignored kinds, dedupe); RFC 8291 vector; key-hash pruning; **no publish ever**.
- **Shared:** `PushProof` round trip and tamper cases.
- **Client:** link parsing and writing (valid, malformed, multi-channel, no push), the key-only update, no change without
  `push`, store without URL; status and badge for every row of the table; switch disabled reasons; ask only after an accepted
  check with permission `default`; Skip keeps the key; the ask queues behind the location ask; masked display; copy.
- **Regression:** the new script against a stub of the service (headless Chromium cannot receive a real push).
- **Real devices (by the user):** Android Chrome as an installed app and an iPhone Home Screen app, against a deployed service.

## Operations

- The service runs on its **own server**, reads the relay through the public `wss://<relay domain>/msh` (outbound only, no
  firewall change on either side), and needs a public HTTPS route of its own (its own tunnel or reverse proxy) with
  `AllowedOrigins` set to the Pages site. The relay's TCP radio port stays closed to the internet; the service does not use it.
- Back up the VAPID private key with the config: losing it invalidates every subscription.
- Restart handling: it reconnects with backoff (1 to 30 seconds); packets in the gap are lost, which is accepted (a push is a
  wake-up and the app syncs history when opened).
- The client production config sets `PushService:Url`; builds without it show nothing.

## Not in scope

- Direct messages, sender names, message text, per-person revocation, per-user mute, throttling, presence, a relay API.
- A foreground notification path (the page never notifies by itself).
- Subscription-change handling inside the worker (the page re-registers at load).

## Open points

- Whether to keep a real-device checklist in `REGRESSION.md` or a separate doc.
- To check while building W2: whether a "key only" update needs a new `ChannelMatch` value at all. `ChannelJoinDialog.razor`
  (line 76) already singles out the case where every offered channel is `Joined`; comparing keys there may be enough.
- A push notification is not cleared when its channel is read (the old branch did that with `close(tag)`); not in the POC.

## Reuse from `web-notifications`

The branch (off the same build) is checked out at `../RelayMessenger-web-notifications-wt`. Copy from there; never
edit it, and do not merge or cherry-pick: its commit mixes wanted pieces with the dropped UI. Paths are under
`RelayMessenger.Client/` unless shown otherwise.

| Source | How | What, and what changes |
|---|---|---|
| `Services/OpenLink.cs`, `UnitTests/OpenLinkTests.cs` (`RelayMessenger.Client.UnitTests/`) | copy as is | `#open=<conversation id>` taken out of the address |
| `Pages/Index.razor` | copy the hunks | `TakeOpen()` (next to `TakeInvite()`, both before `Back.StartAsync()`), `StartNotificationsAsync` (waits for `Channels.EnsureLoadedAsync()` before opening), `RefreshNotificationsAsync` in `OnAppVisible`, the `OnChanged` subscribe and dispose. **Not** the header bell or sidebar item |
| `wwwroot/service-worker.js` | copy `notificationclick` | Keep: post to every window before `focus()`, `openWindow` fallback, the `try`/`catch` around each step. The click data becomes `c:<channel>`. New: the `push` handler; rewrite the header comment |
| `wwwroot/js/notifications.js` | copy and trim | Keep `_permission`, `read` (add a `PushManager` check), `request` (callback and promise forms), `_registration` (with its timeout), `listen`/`unlisten` with `startMessages()`. Drop `show`, `close`, `closeAll`. New: subscribe and unsubscribe |
| `Interops/NotificationInterop.cs` | copy and trim | Keep `NotificationEnv`, the `Unsupported` fallback, `IsJsFailure`, the `DotNetObjectReference` handling and disposal, and the rule that nothing is awaited before the permission call. Drop `NotificationRequest` and show/close; add subscribe/unsubscribe |
| `wwwroot/index.html`, `Program.cs` | copy the hunks | The `js/notifications.js?v={build-version}` script tag; the two registrations |
| `Services/NotificationService.cs` | pattern only | Idempotent `LoadAsync`, `OnChanged`, the `_run` counter that drops an overtaken switch-on, `RefreshPermissionAsync`, `OnOpenedAsync` (unknown channel opens nothing). Everything about showing, visibility, read markers and stored preferences goes |
| `Services/NotificationText.cs` | pattern only | Pure static text and class helpers with table tests; `IosBrowserText` and `InsecureText` wording. The states are this plan's table, not the old ones |
| `Views/Settings/ChannelEditor.razor` | markup only | The `pref-field` / `pref-row` / `pref-switch` row. **Not** its draft, `Dirty` and Save wiring (ours is `NotifyDraft`) |
| `docs/web-notifications-plan.md` (W5), `RegressionTests/browser/37-notifications.mjs` | later | Techniques for the deferred regression script: permission stub plus `Browser.grantPermissions`, a tap dispatched as a `NotificationEvent` in the service-worker target |

Not reused: the settings group and its `SettingsGroup` change, bells and `app.css`, the move of History, the router and
conversation events, the `ChannelConfig.Notify` default and join handling, the text setting and the other tests.

## What exists today (uncommitted on this branch)

`RelayMessenger.Push/` is a first attempt that builds with 0 warnings (it connects over TCP with a radio login, which changes to the `wss`
web-client connection above): MQTT subscriber, VAPID JWT, endpoint policy, channel
crypto, subscription store, empty-body sender. It predates this plan and needs: the DM/PKI branch and the `Approved` list
removed, per-channel `ApiKey` and PSK proof, `/check`, per-channel subscriptions with `p256dh` and `auth`, RFC 8291 payloads,
rate limits and caps, and startup validation.

Keep from it: `EndpointPolicy`, the atomic save and per-key cap of `SubscriptionStore`, the VAPID JWT signing and `PublicKey` (now from a raw generated-and-saved key), the send loop
(bounded queue, delete on 404/410, the push headers), the CORS check, and its packet reading (decryption only on a channel-hash match). Change its dedupe, which remembers a packet before reading it, and replace its
challenge store with the stateless challenge.

## Decisions made while planning

- The service subscribes per configured channel only (`msh/{Region}/2/e/{Name}/#`), never to the whole channel namespace.
- The service reads the relay over `wss` through the Cloudflare tunnel as an anonymous web client (a POC choice): no firewall
  rule and no radio password on the service host. The cost is a gap of lost alerts at every tunnel reconnect, measured from the
  service's log. TCP on the LAN with the radio login stays the fallback, picked by the scheme of `Relay:Url`.
- A separate service on its own server, not in the relay: keeps the relay thin and the SSRF and VAPID key out of the broker.
- Channels only, no DMs, no names: the service has no node cache and sends nothing but the kind and the channel.
- Access by per-channel `ApiKey` plus PSK proof plus identity proof instead of an approved-keys list; revoke by rotating.
- A missing VAPID private key is generated and written the same way at first start, with no print-and-exit step.
- A missing `ApiKey` is generated at startup and written to `appsettings.Local.json`, logged once, so the operator copies it
  from the file or the log into invites. Rotating means clearing the value and restarting.
- Notifications are a per-channel switch that reveals a key field; invites carry the key and can add or update it.
- The permission is asked by Save / Join (the separate "Turn on notifications?" popup was removed).
- No `PushService:Url` means nothing shows; the key is still stored from invites.
- The "Show message text" setting, the bells and the Settings group from the old branch are dropped.
- The POC is Android only; the iPhone parts of this plan are the design for later.
- From the review against `web-notifications` (not yet confirmed by the user): the click id is `c:<channel>` and Apple
  subscriptions (after the POC) always show the notification.
- No position-request alerts in the POC (user, 2026-12-12).
- The row also shows on the single-channel invite page, switched on when the link has a key and the permission is granted:
  the user reviews the import before Join (user, 2026-12-12). A key-only update never changes the switch.
- Challenges are stateless (HMAC-signed `id`, one-time key derived from it), so there is no pending store to fill and no cap
  (user asked for a simple fix, 2026-12-12).
- Reactions alert like text (user, 2026-12-12). Replaced 2026-12-18: they never alert (docs/reactions-plan.md).
- The last switch off clears the browser's push subscription too; turning one on again subscribes anew (user, 2026-12-12).
- No per-IP limit in the POC, written down as a known gap (user, 2026-12-12).

## Decisions made while building

Where the plan did not settle a detail. "What exists today" above describes the tree before the build.

Client
- The row is its own component, `Shared/NotificationRow.razor` (a "Notifications" section between the channel fields and
  History), with a footer: "Saved when you tap Save." or, on an invite, "Saved when you join."
- `Shared/PushMessages.cs` holds the client/service wire records.
- `NotificationService.StartAsync` is awaited before an invite is offered.
- The share dialog says "The link also carries the channel's notifications key" when the channel has one (only in a build
  with `PushService:Url`).
- No new `ChannelMatch` value: the join dialog compares keys. A multi-channel link ignores `push`, even a malformed one. An
  invalid stored `PushKey` is dropped alone. An address with `push` and no channel reads "Can't read this invite".
- The invite row starts on when the permission is granted and the link has a key, or the saved channel already has it on.
  With the permission granted and the key accepted it shows "On" before Join; the registration happens at Join.
- A stored key is checked with the switch off too. Typing on an invite is checked after 600 ms. An invalid typed key is not
  saved and the reason is shown. Accepted but still registering shows "Checking…".
- The last switch off sends `/subscribe` with an empty set; the client has no `/unsubscribe` call.
- A failed browser subscribe shows "Can't reach the notification service.". An unencrypted channel shows as rejected.

Service
- A request without an `Origin` header passes; the check is for browsers.
- A subscribe with every channel rejected removes the endpoint (200). Rate limited (429) changes nothing. Bad input is 400,
  a bad proof 401.
- The VAPID private key is saved as raw base64url. Rewriting `appsettings.Local.json` loses its comments.
- The channel name `PKI` is refused. Packet id 0 is never treated as a repeat. `to == 0` counts as broadcast. The topic picks
  the channel; the envelope's `channel_id` is not checked.
- The push `Topic` header is 24 bytes of a hash. A corrupt `subscriptions.json` starts empty.
- Pruning by key hash, first left out of the POC, is in (user, 2026-12-12): at startup, registrations for a channel that is
  gone or has another `ApiKey` are dropped, so rotating is: change or clear the `ApiKey`, restart. A changed `Psk` with the
  same `ApiKey` drops nothing.
- Deployment (user, 2026-12-12), `scripts/release-push.sh`: laid out like the relay. Settings are
  `RelayMessenger.Push/appsettings.Production.json` in the server's clone, copied into each release under `/var/www`; the
  script generates blank `ApiKey`s and the VAPID key into that file before building. `subscriptions.json` is in
  `/var/lib/relaymessenger-push` (`700`). The service's own generation into `appsettings.Local.json` is for development.

Known gaps
- A real encrypted packet that someone captured and publishes again more than 10 minutes later alerts again.
- No per-IP limit.
- With several app windows, a tap focuses the first. A tap while Blazor is still loading may be lost.
