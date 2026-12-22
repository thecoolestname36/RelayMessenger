# RelayMessenger.RegressionTests

End-to-end regression run: the real relay, Relay Services and web client in headless Chromium, plus fake Meshtastic radios and a fake push service. The checklist
(what each check proves) is [REGRESSION.md](REGRESSION.md). Unit tests stay in the `*.UnitTests` projects; this
project has no xUnit tests and `dotnet test` does not run it.

## Run it

```bash
RelayMessenger.RegressionTests/scripts/run-all.sh           # fresh stacks, all scripts in groups side by side, stop, summary (exit 1 on a FAIL)
RelayMessenger.RegressionTests/scripts/run-all.sh --serial  # one stack, every script in name order
RelayMessenger.RegressionTests/scripts/run-all.sh --keep    # leave the stack running to look around afterwards
RelayMessenger.RegressionTests/scripts/start-stack.sh       # or by hand: start, then run scripts one by one
node RelayMessenger.RegressionTests/browser/01-identity.mjs
RelayMessenger.RegressionTests/scripts/stop-stack.sh
```

`run-all.sh` runs its groups side by side, each on its own stack: relay 5000, 5010, ..., radio port 1883, 1893, ..., Relay Services
5100, 5110, ..., fake push service 5199, 5209, ..., DevTools 9333, 9343, ... and run folder `run/g1`, `run/g2`, ...; they share one build
and the client host on 5001. The variables `RELAY_PORT`, `RADIO_PORT`, `SERVICES_PORT`, `FAKEPUSH_PORT`, `CDP_PORT`, `REG_RUN`,
`RADIO_HOST` and `RELAY_WS` tell the stacks apart (`stack()` in `run-all.sh`; `NO_BUILD=1 NO_CLIENT=1` for all but the first). The tool
also reads `SERVICES_URL` (default `http://127.0.0.1:$SERVICES_PORT`, loopback only). Browser helpers read `SERVICES_PORT` to redirect the app's
Services requests (the app asks for `RelayServices:Url`, port 5100 in the dev client, as it asks for relay port 5000). The app always asks for port 5000: `lib.mjs` sends a page's WebSocket to its own relay, so scripts keep
writing `:5000`. Each group starts with 01-03 (counted once). 26 and 27 measure time and run alone at the end. Put a new script in a
group in `run-all.sh` (one that is not named runs in the first), after the scripts it builds on.

When several agents may use the stack (it owns the ports above), always wrap the whole use in the lock and
turn off the shared build servers:

```bash
UseSharedCompilation=false MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 flock /tmp/claude-1000/relaymessenger-stack.lock -c '
  RelayMessenger.RegressionTests/scripts/start-stack.sh &&
  node RelayMessenger.RegressionTests/browser/01-identity.mjs;
  RelayMessenger.RegressionTests/scripts/stop-stack.sh'
```

Needs: .NET 10 SDK, Node 22+ (built-in `fetch` and `WebSocket`), Chromium (`chromium`, `chromium-browser` or
`google-chrome`, or set `CHROME`), `ss` and `setsid`. The ports above must be free, and 5080 (31 serves the Release
build there). A full run takes about 18 minutes, about 50 with `--serial` (12 and 25 send and stream thousands of texts, 18 waits out the app's 30 s "No reply yet" twice, 16 its 30 s update gap, 21 the reconnect backoffs and a 31 s silence).

## What is here

- `Program.cs`: the tool. `keygen <dir>` makes the run's admin key pair; `key`, `nodeinfo`, `text`, `dm`, `position`,
  `neighbors`, `posreq`, `inforeq` are the fake radio (`crowd` and `fill` send many; `crowd` prints `... senders: !node:publicKeyBase64 ...`, so a script has each radio's key) (seeded keys, so every run uses the same radios; `canon` = the key's
  crc32 node number, as firmware 2.8). `--channel <name>:<pskBase64>` sends on another channel than LongFast, `--short <name>`
  sets a NodeInfo short name. `posreq` / `inforeq` send a position / NodeInfo request addressed to one node; with
  `--await <seconds>` the radio also subscribes to the channel (as a radio does) and prints the first reply addressed to it,
  decoded (`reply POSITION_APP ... request_id N sent N ...`), or `no reply` and exit code 3.
  Web-client commands (REST on Relay Services; the identity is the key file's, `run/admin.key` for the admin; `/auth/challenge` + `/auth/token`):
  `convid <name>:<psk>` (prints the channel's conversation id, `ch:{hash}:{public signing key}:{name}`; a keyless one has 64 zeros),
  `weblease [--keyfile f] [--noproof] <conversation>...` (`POST /history/leases`; `dm:{keyLo}:{keyHi}` must include the identity's key; a channel is written `channel:<name>:<psk>` (an empty psk is keyless) and goes with the identity's member certificate, made by the tool from the PSK as the app does; `--noproof` sends none; prints `leased N`, exit 3 if refused),
  `webkeep --keyfile f --member <publicKeyBase64> [--noproof] channel:<name>:<psk>` (the admin keeps a channel, `POST /history/admin/keep`, with that member's certificate; prints `kept`, exit 3 on a refusal),
  `webstream --channel name:psk [--noproof] | --dm <peerPublicKeyBase64> | --conv <conversationId> [--starts N] [--keyfile f]` (pages the stored history from `/history/page`: a channel with the identity's member certificate (`--noproof`: none), a DM of the identity and that peer, or any id as written with no certificate; prints `paged: N starts, P packets per start`, exit 4 on a refusal),
  `webusage <keyA> <keyB> --keyfile <adminKey> [--seconds S [--buckets N]]` (the admin's storage numbers of the DM of two public keys, `GET /history/admin`: prints `peak keys K nodes N, last keys K nodes N`, the packets in its key-pair and node-pair buckets; with `--seconds` it watches every 250 ms until `--buckets` buckets have each held a packet and all read 0 again; 51 uses it),
  `weblisten [--keyfile f] [--seconds N]` (an MQTT web session on `RELAY_WS` counting live mesh packets; no `relay/req` exists any more).
  `dmwait <from> <seed> <peerPubKey> <ack|nokey|silent>[,...] --await <seconds>` is a radio that answers DMs sent to it as firmware does (docs/dm-confirmation-plan.md): `ack` is an acknowledgment (`NONE`) on the channel with `want_ack`, `nokey` is `PKI_UNKNOWN_PUBKEY`, `silent` says nothing; one answer for each DM in turn, the last repeats. It prints each DM (`want_ack`, hop limit, the text when it can read it), the app's acknowledgment of its own answer (`ack None of packet N hops H`) and every NodeInfo sent to it, then `N dms, N acks, N nodeinfos`. `radioListen(...)` in `lib.mjs` starts it and returns `{ ready, done }` (`ready` once it is subscribed, `done` the lines).
  `dmwait` prints every PKI packet it reads with its port (`... hop_start N port TEXT_MESSAGE_APP text T` or `... port POSITION_APP lat L lon L bits B`); only a packet with `want_ack` is answered and uses up an answer of the list (a position goes unanswered, as on firmware), but "N dms" counts all of them. `dm` takes `--position <lat> <lon> [--precision <bits>]` (default 32): a PKI POSITION_APP to the node (no `want_ack`, no `want_response`) goes first, then the text as usual, so a script can prove receiving a share from the mesh (`49-location-share.mjs`).
  `text` and `dm` take `--reply <id>` (the message it answers, Meshtastic's `reply_id`) and `--emoji` (then it is a reaction to that message, `emoji = 1`), as Meshtastic-Android sends them.
  `--keyfile f` also works on the radio commands (`nodeinfo`, `text`, `dm`, `position`, ...): the radio then holds that web app's key instead of the seed's (one person on a radio and in the app; the seed argument is not used, `canon` is that key's node).
  Push: `fakepush [--out f]` is the fake push service (the stack starts it on `FAKEPUSH_PORT`; it answers 201, or 410 under `/gone`, and records
  `{at, path, topic, ttl, urgency, encoding, bytes}` per POST in `run/fakepush.jsonl`; the body is encrypted so only its size is kept;
  `GET http://127.0.0.1:$FAKEPUSH_PORT/received` lists them, `DELETE` clears; use `127.0.0.1`, not `localhost`), `pushlog [--topic t] [--path p]` prints them and
  `N pushes`, and `pushsub --keyfile f [--endpoint name] [--directs] [--muted <peerPublicKeyHex>] [--channel name:psk]` stubs a browser subscription over `POST /push/subscribe` (the channel goes with its member certificate; a mute is the other person's public key)
  (endpoint `http://127.0.0.1:$FAKEPUSH_PORT/push/<name>`, a made-up P-256 `p256dh` and 16-byte `auth`).
- `browser/lib.mjs`: DevTools helpers (`open`, `identity`, `access`, `nodeCards` (draws the whole list first: the app shows 50 cards at a time; `drawAllNodes` does only that), `channelConversation(name, psk)` / `channelKeyId(psk)` (a channel's id and public signing key, derived as the app does), `channelSpec(name, psk)` (the tool's `channel:<name>:<psk>`), `dmConversation(keyA, keyB)` (`dm:{keyLo}:{keyHi}` from two base64 public keys), `openConversation`, `openGroup(p, group)` (expands a Settings or Connection group by its `SettingsGroup` name, `data-group`; an open one stays open), `openAdmin`, `radio`, `radios` (many at once), `radioTry`, `ok`, and the history and responsiveness helpers below).
  `open(url, { seed, init, geo })`: `init` is JavaScript run before the app starts
  (it runs again on every reload of that tab: guard a one-time staging with `sessionStorage`), `geo` allows location for the
  origin and gives the tab a DevTools fix before the app starts (the app reads the permission at load). `browser/NN-*.mjs`: the checks, in order (run-all.sh runs `[0-9][0-9]-*.mjs`).
  - History is synced, not fetched (`docs/history-sync-plan.md`): the app streams missing history newest first on every
    connect, opening a thread fetches nothing, and there is no "Loading history" banner, map notice, activity dot or
    "Load earlier". `openConversation(p, text)` opens the card, waits for the thread and for its loading row to go (10 s at most) and returns the page text.
  - History settings (a conversation's settings page, `Shared/HistoryControls`): `openHistory(p)` opens the open thread's
    settings page (the header pill: a channel's editor or a DM's page) and waits for the History section's status,
    `closeHistory(p)` goes Back to the thread, `historyState(p)` reads the section (status, load switch, keeper button,
    note, confirm, error, warning), `pillCloud(p)` the header pill's cloud, `keepHistory(p, confirmText)` taps the keeper and
    confirms ("Keep history", "Ask the admin", "Stop keeping"), `accentRgb(p)` the accent colour.
  - Sync state: `syncState(p, { stay })` opens the Connection tab (the row is only mounted there), reads the sync row and goes
    back to the tab it came from (unless `stay`); returns `{ state: 'uptodate' | 'loading' | 'failed' | null, text, retry, syncing }`
    (`null` = no row, not connected; `syncing` = the Connection icon's sync arrows show, which takes a stream of about 0.4 s). `waitSynced(p, timeoutMs = 60000, settleMs = 1500)`
    waits until the row has said "Up to date" for `settleMs` in a row (right after a connect it can say so before the stream
    starts) and returns whether it did. `loadingEarlier(p)`: whether the open thread shows "Loading earlier messages…" (the conversation has a hole).
  - Responsiveness: `open(url, { init: LONGTASK_INIT })` installs a `PerformanceObserver('longtask')` before the app starts
    (concatenate it with another init script if needed); `longTasks(p, { reset })` returns `{ count, max, total, tasks: [{ start, duration }] }`
    in ms (`null` when the recorder is not installed; `reset` clears it after reading, e.g. to drop start-up). `throttleCpu(p, rate)`
    slows the tab's CPU (`Emulation.setCPUThrottlingRate`; 4 = four times slower, 1 = off); it belongs to the tab and is not undone by a reload of other tabs.
  - Direct messages (`docs/direct-delivery-plan.md`; `browser/direct.mjs` stages them for 42-44 and 51; `person(url, ..., { gate: true })` wraps the page's WebSocket and fetch so that `goOffline(p)` and `goOnline(p)` take one app off the relay and Relay Services and back): `open(url, { context: true })` is a tab in a browser context of its own (own storage and identity) on the same origin, which is how a third web client gets an allowed origin; closing it disposes the context. `RX_INIT` (init script) makes a tab record the topic of every PUBLISH it receives and `received(p)` reads them. `named(url, long, short, opts)` opens a tab, sets its names and reloads. `direct.mjs`: `person(url, long, short, { context, admin })` (a tab with `.who` = node, pub, key), `watch(radio, clients)` (`mark()`, `since()`: the topics a fake radio listening as a gateway and the clients received over a window), `isPki`, `isWeb`, `keyFile(p, name)`, `openDm(p, other)`, `dmTitles(p)`. In `lib.mjs`: `say`, `thread` (composer placeholder, the mode's icon in the settings pill `modeIcon` = `{ mode, icon }` or null, `fieldIcon` (the text field has an icon: never), own messages' status line: `data-mode`, the icon's classes and words, header pill, whether it is a request), `openCard`, `messageNode`, `approveRequest`, `denyRequest`, `deliveryState` (opens the DM settings page: switch, mode, text), `toggleDirect`, `backToThread`, `contactLink`, `openContactLink`, `skipNotifyAsk`. A count that "does not move" is read together with a control in the same window: a message that does reach them. `45-dm-confirm.mjs` (delivery confirmation) opens Bob and Alice in the shared profile of their origin (`{ context: false }`) so a tab opened again is the same person, and first empties both origins with `Storage.clearDataForOrigin` (the app keeps who is approved in IndexedDB, which `localStorage.clear()` leaves). A fake-radio listener (`keyless-radio.mjs` `connect`) sends no keep-alive, so it stays connected for the whole script.
  - There is no browser-script helper for talking to the relay or Services directly: use the tool's commands above (`radioTry`);
    the browser scripts read what the UI shows.
- `scripts/`: `start-stack.sh`, `stop-stack.sh`, `start-relay.sh` (the relay alone; `--stop`, `--start`, `--wait`, `--restart`; add `--with-services` to do
  Services too, stopped first and started after the relay), `start-services.sh` (Relay Services alone, same options; `--stop` for the services-down check; its state in `run/state/` and VAPID key in `run/vapid.key` survive restarts), `run-all.sh`. `CHROME_GPU` replaces the Chromium GPU flags (default: SwiftShader software WebGL, which the map needs; the
  showcase passes the same flags).
- `showcase/`: the README picture (`docs/images/showcase.png`). `make-showcase.sh` starts a fresh stack, `showcase.mjs`
  stages a made-up mesh (four channels, five fake radios around a public park in Boulder, CO, channel chatter and DMs,
  replies typed as "Bob" (who has the admin key, and turns on notifications for one channel and the DM), "Alice" a second web app on the other origin whose DM with Bob is Direct), takes phone screenshots, and `compose.html` lays them out. The map tiles come from OpenFreeMap over the
  internet (no key; the regression run itself stubs them). Any node that is not part of the demo (a real browser left open on
  `localhost:5001` joins the local relay) is removed before the map is shot. Use made-up names and places only.
- `run/` (git-ignored): the admin key, Services' state (`state/`), logs, the browser profile, `results.log`.

To test against the real firmware by hand (`meshtasticd`), see "Testing Against Real Firmware" in the root [AGENTS.md](../AGENTS.md).

## Rules

- **Never against a real relay or mesh.** The fake radio refuses any non-loopback `RADIO_HOST`: a real relay's gateway
  radios would put its packets on the air. The stack is always local and thrown away.
- **Radio safety** still holds for the stack under test: stored history leaves Services only as an HTTPS response to a proven client and is
  never published to the broker; keep the unit tests of that (the relay's and Services' `RadioSafety_*`) passing too.
- **Secrets:** the radio login is read at run time from `RelayMessenger.Server.Relay/appsettings.Development.json` (or `RADIO_USER` /
  `RADIO_PASS`); never copy it into scripts or output. The admin key is made fresh for each run in `run/`.
- Our own map pin and position replies come from the browser's current fix: a script that needs location grants the
  permission and sets the fix *before* the app loads (`open(..., { geo })`), then taps the header location icon (or stages
  `location_sharing`).
- Browser A is `http://localhost:5001/` and B is `http://127.0.0.1:5001/`: two origins, so two identities.
- A real browser you have open on `localhost:5001` joins the test relay too and shows up as an extra node. Close it, or
  read node lists with that in mind.
- Snap Chromium has a private `/tmp`: keep the profile under the repository (`run/chrome-profile`), as start-stack.sh does.
- The app has no test hooks except `window.relayMessenger.meshMap.inspect()` (a read-only map snapshot, since a WebGL canvas
  cannot be read): scripts otherwise read what the UI shows. When the UI changes, fix the selector in `lib.mjs` or the
  script, and keep the check's meaning; record a changed expectation in REGRESSION.md.
- Context hygiene as everywhere: never read `bin/`, `obj/` or `run/chrome-profile/`.
