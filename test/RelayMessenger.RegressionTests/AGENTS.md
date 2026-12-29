# RelayMessenger.RegressionTests

End-to-end regression run: the real relay, Relay Services, store and web client in headless Chromium, plus fake Meshtastic radios and a fake push service. The checklist
(what each check proves) is [REGRESSION.md](REGRESSION.md). Unit tests stay in the `*.UnitTests` projects; this
project has no xUnit tests and `dotnet test` does not run it.

## Run it

```bash
test/RelayMessenger.RegressionTests/scripts/run-all.sh           # fresh stacks, all scripts in groups side by side, stop, summary (exit 1 on a FAIL)
test/RelayMessenger.RegressionTests/scripts/run-all.sh --serial  # one stack, every script in name order
test/RelayMessenger.RegressionTests/scripts/run-all.sh --keep    # leave the stack running to look around afterwards
test/RelayMessenger.RegressionTests/scripts/start-stack.sh       # or by hand: start, then run scripts one by one (--registered: see below)
node test/RelayMessenger.RegressionTests/browser/01-identity.mjs
test/RelayMessenger.RegressionTests/scripts/stop-stack.sh
```

There are **two kinds of stack**. On a plain one the relay never asks (`RelayServices:AsksForApproval` false): nothing on `msh/` needs an approval. `start-stack.sh --registered`
leaves it on (the file `run/asks-for-approval`), so what a web app broadcasts needs an admin's approval. On both, Relay Services logs in with a key made for the run (`run/services.key`);
`lib.mjs` exports `REGISTERED`. A script whose name holds `-registered` runs only on such a stack: `run-all.sh` puts those in a group of
their own (`--serial`: on a second stack at the end), after it approved Broadcast for LongFast there, which 01 to 03 need. Every stack has a store.

`run-all.sh` runs its groups side by side, each on its own stack: relay 5000, 5010, ... (its port for Relay Services is 2 higher), radio port 1883, 1893, ..., Relay Services
5100, 5110, ..., store 5200, 5210, ..., fake push service 5199, 5209, ..., DevTools 9333, 9343, ... and run folder `run/g1`, `run/g2`, ...; they share one build
and the client host on 5001. The variables `RELAY_PORT`, `RADIO_PORT`, `SERVICES_PORT`, `STORE_PORT`, `FAKEPUSH_PORT`, `CDP_PORT`, `REG_RUN`,
`RADIO_HOST` and `RELAY_WS` tell the stacks apart (`stack()` in `run-all.sh`; `NO_BUILD=1 NO_CLIENT=1` for all but the first). The tool
also reads `SERVICES_URL` (default `http://127.0.0.1:$SERVICES_PORT`, loopback only). The app always asks for relay port 5000 and Services port 5100: `lib.mjs` sends a page's WebSocket and requests to its stack's ports, so scripts keep
writing `:5000`. Each group starts with 01-03 (counted once). 26 and 27 measure time and run alone at the end. Put a new script in a
group in `run-all.sh` (one that is not named runs in the first), after the scripts it builds on.

When several agents may use the stack (it owns the ports above), always wrap the whole use in the lock and
turn off the shared build servers:

```bash
UseSharedCompilation=false MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 flock /tmp/claude-1000/relaymessenger-stack.lock -c '
  test/RelayMessenger.RegressionTests/scripts/start-stack.sh &&
  node test/RelayMessenger.RegressionTests/browser/01-identity.mjs;
  test/RelayMessenger.RegressionTests/scripts/stop-stack.sh'
```

Needs: .NET 10 SDK, Node 22+ (built-in `fetch` and `WebSocket`), Chromium (`chromium`, `chromium-browser` or
`google-chrome`, or set `CHROME`), `ss` and `setsid`. The ports above must be free, and 5080 (31 serves the Release
build there). A full run takes about 28 minutes, much longer with `--serial` (12 and 25 send and stream thousands of texts, 18 waits out the app's 30 s "No reply yet" twice, 16 its 30 s update gap, 31 the minute in which a page with missing files tries again, 21 the reconnect backoffs and a 31 s silence).

## What is here

- `Program.cs` (with `WebCommands.cs`, `WebSession.cs`, `ServicesClient.cs`, `StampFile.cs`): the tool; the head of `Program.cs` documents every command and option, and running it without one prints the usage. `keygen <dir>` makes the run's admin key pair.
  - The fake radio: `key`, `nodeinfo`, `text`, `dm`, `position`, `waypoint`, `neighbors`, `posreq`, `inforeq`, `crowd` and `fill` (many; `crowd` prints `... senders: !node:publicKeyBase64 ...`). Seeded keys, so every run uses the same radios; `canon` = the key's crc32 node number, as firmware 2.8 (a number in hex instead is a radio whose number is not its key's). `--channel <name>:<pskBase64>` sends on another channel than LongFast, `--short <name>` sets a NodeInfo short name, `--to <node>` addresses one node under the channel's key, `--reply <id>` and `--emoji` make a reply or reaction, `--keyfile f` holds a web app's key. `--await <seconds>` (`posreq` / `inforeq` / `dm`) listens for the answer. `dmwait <from> <seed> <peerPubKey> <ack|nokey|silent>[,...] --await <seconds>` answers DMs as firmware does and prints what it got; `radioListen(...)` in `lib.mjs` starts it and returns `{ ready, done }`.
  - Web client commands (REST and MQTT as an identity: `--keyfile`, `run/admin.key` for the admin): `convid <name>:<psk>` (the channel's two ids, `dc:... ch:...`), `webask <what> <conversation> [--number N]` (asks for `broadcast`, `notifications` or `history`; an admin's own is approved at once), `webanswer <approve|deny|withdraw|forget> <what> <conversation>`, `webstatus <what> <conversation>` (a conversation is `channel:<name>:<psk>`, `dm:<keyA>:<keyB>` or an id as written), `webstream --channel name:psk --side <direct|broadcast> | --dm <peerPublicKey> | --conv <id>` (pages stored history; for a channel it syncs first and shows its stamp, kept beside the key file as `<file>.stamps`, or the one of `--stamp`), `weblink <name>:<psk>` (makes a history link as a member's app does: `stamp <text>`), `webusage <keyA> <keyB>` (the admin's storage numbers of a DM), `websay <name>:<psk> <text>` (a text in a Direct channel), `weblisten [--channel name:psk]` (a web session counting what it receives).
  - Push: `fakepush` is the fake push service (the stack starts it; it records each POST's headers and size in `run/fakepush.jsonl`; `GET /received` lists them, `DELETE` clears; use `127.0.0.1`), `pushlog` prints them, `pushsub --keyfile f [--endpoint name] [--directs] [--muted <hex>] [--channel name:psk]` stubs a browser subscription.
- `browser/lib.mjs`: DevTools helpers. `open(url, { seed, init, geo, context })` waits for the app; a tab with no saved channels gets `LONGFAST` (number 0, on Broadcast, sharing the position) unless `seed: false`. `directChannel`, `broadcastChannel`, `channelsInit` stage channels in `mesh_channels`, where `Mode` is required (0 Broadcast, 1 Direct) and a channel on the air needs `Number`. Ids: `channelConversation`, `directConversation`, `dmConversation`, `channelSpec`, `channelKeyId`. Approvals: `askApproval`, `answerAsAdmin`, `approvalStatus`, `openAdmin`, `pendingRequests`, `answerRequest`, `access`, `setSending(p, channel, 'broadcast'|'direct')`, `deliveryState` / `chooseDelivery` (a message's). History: `openHistory`, `closeHistory`, `historyState`, `pillCloud`, `askHistory`, `endHistory`. Also `identity`, `nodeCards`, `openConversation`, `openGroup`, `shareLocation`, `radio`, `radios`, `radioTry`, `ok`. `browser/NN-*.mjs`: the checks, in order (run-all.sh runs `[0-9][0-9]-*.mjs`).
  - History is synced, not fetched (`docs/history-sync-plan.md`): the app streams missing history newest first on every connect and opening a thread fetches nothing. `openConversation(p, text)` opens the card, waits for the thread and for its loading row to go.
  - A device is served a channel from its stamp on (`docs/history-link-plan.md`), so a script that wants to see stored history again must keep it: `forgetLoaded(p)` clears what was loaded and leaves the stamps, while removing `history_sync` makes the device a newcomer. The same identity in another browser is another device. `ownStamp`, `readStamp` and `movedStamp` (one with a changed time) are for the checks of 58.
  - Sync state: `syncState(p, { stay })` reads the Connection tab's sync row, `waitSynced(p)` waits until it has said "Up to date" for a while, `loadingEarlier(p)`.
  - Responsiveness: `open(url, { init: LONGTASK_INIT })`, `longTasks(p, { reset })`, `throttleCpu(p, rate)`.
  - Direct messages (`browser/direct.mjs`): `person(url, long, short, { context, admin, gate })` (a tab with `.who`; `gate` allows `goOffline` / `goOnline`), `watch(radio, clients)` (`mark()`, `since()`: what a fake radio and the clients received over a window), `isPki`, `isWeb`, `keyFile`, `openDm`, `dmTitles`. In `lib.mjs`: `RX_INIT` and `received`, `named`, `say`, `thread`, `openCard`, `messageNode`, `approveRequest`, `denyRequest`, `backToThread`, `contactLink`, `openContactLink`, `skipNotifyAsk`. A count that "does not move" is read together with a control in the same window.
  - A fake-radio listener (`keyless-radio.mjs` `connect`) sends no keep-alive, so it stays connected for the whole script.
  - There is no browser-script helper for talking to the relay or Services directly: use the tool's commands above (`radioTry`); the browser scripts read what the UI shows.
- `scripts/`: `start-stack.sh`, `stop-stack.sh`, `start-relay.sh` (the relay alone; `--stop`, `--start`, `--wait`, `--restart`; add `--with-services` to do
  Services too, stopped first and started after the relay), `start-services.sh` (Relay Services alone, same options; `--stop` for the services-down check; its state in `run/state/` and VAPID key in `run/vapid.key` survive restarts), `run-all.sh`. `CHROME_GPU` replaces the Chromium GPU flags (default: SwiftShader software WebGL, which the map needs; the
  showcase passes the same flags).
- `showcase/`: the README picture (`docs/images/showcase.png`). `make-showcase.sh` starts a fresh stack, `showcase.mjs`
  stages a made-up mesh (four channels, five fake radios around a public park in Boulder, CO, channel chatter and DMs,
  replies typed as "Bob" (who has the admin key, and turns on notifications for one channel and the DM), "Alice" a second web app on the other origin whose DM with Bob is Direct), takes phone screenshots, and `compose.html` lays them out. The map tiles come from OpenFreeMap over the
  internet (no key; the regression run itself stubs them). Any node that is not part of the demo (a real browser left open on
  `localhost:5001` joins the local relay) is removed before the map is shot. Use made-up names and places only.
- `run/` (git-ignored): the admin key, the key of Relay Services, Services' state (`state/`), logs, the browser profile, `results.log`.

To test against the real firmware by hand (`meshtasticd`), see "Testing Against Real Firmware" in the root [AGENTS.md](../../AGENTS.md).

## Rules

- **Never against a real relay or mesh.** The fake radio refuses any non-loopback `RADIO_HOST`: a real relay's gateway
  radios would put its packets on the air. The stack is always local and thrown away.
- **Radio safety** still holds for the stack under test: stored history leaves Services only as an HTTPS response to a proven client and is
  never published to the broker; keep the unit tests of that (the relay's and Services' `RadioSafety_*`) passing too.
- **Secrets:** the radio login is read at run time from `src/RelayMessenger.Server.RelayBroker/appsettings.Development.json` (or `RADIO_USER` /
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
