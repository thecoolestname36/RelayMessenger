# RelayMessenger.RegressionTests

End-to-end regression run: the real relay and web client in headless Chromium, plus fake Meshtastic radios. The checklist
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

`run-all.sh` runs its groups side by side, each on its own stack: relay 5000, 5010, ..., radio port 1883, 1893, ..., DevTools 9333,
9343, ... and run folder `run/g1`, `run/g2`, ...; they share one build and the client host on 5001. The variables `RELAY_PORT`,
`RADIO_PORT`, `CDP_PORT`, `REG_RUN`, `RADIO_HOST` and `RELAY_WS` tell the stacks apart (`stack()` in `run-all.sh`; `NO_BUILD=1 NO_CLIENT=1`
for all but the first). The app always asks for port 5000: `lib.mjs` sends a page's WebSocket to its own relay, so scripts keep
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
build there). A full run takes about 16 minutes, about 50 with `--serial` (12 and 25 send and stream thousands of texts, 18 waits out the app's 30 s "No reply yet" twice, 16 its 30 s update gap, 21 the reconnect backoffs and a 31 s silence).

## What is here

- `Program.cs`: the tool. `keygen <dir>` makes the run's admin key pair; `key`, `nodeinfo`, `text`, `dm`, `position`,
  `neighbors`, `posreq`, `inforeq` are the fake radio (seeded keys, so every run uses the same radios; `canon` = the key's
  crc32 node number, as firmware 2.8). `--channel <name>:<pskBase64>` sends on another channel than LongFast, `--short <name>`
  sets a NodeInfo short name. `posreq` / `inforeq` send a position / NodeInfo request addressed to one node; with
  `--await <seconds>` the radio also subscribes to the channel (as a radio does) and prints the first reply addressed to it,
  decoded (`reply POSITION_APP ... request_id N sent N ...`), or `no reply` and exit code 3.
- `browser/lib.mjs`: DevTools helpers (`open`, `identity`, `access`, `nodeCards` (draws the whole list first: the app shows 50 cards at a time; `drawAllNodes` does only that), `openConversation`, `openAdmin`, `radio`, `radios` (many at once), `radioTry`, `ok`, and the history and responsiveness helpers below).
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
  - Notifications (37): there is no helper in `lib.mjs`; `37-notifications.mjs` carries its own. Its init script stages `window.__np` (a pending `Notification.requestPermission` the script answers, `Notification.permission` following it, `none` and `noWorker`; kept in `sessionStorage` over a reload) and `window.__net` (the `visibilityState` stub with `show(v)`, a WebSocket wrapper that goes offline or paces the relay's frames). The real permission is set over DevTools (`Browser.grantPermissions` / `setPermission` with `notifications`, also needed before `showNotification` works); notifications are read back with `registration.getNotifications()`. A tap is a `NotificationEvent('notificationclick')` dispatched in the service worker's target (`/json/list`, `type: 'service_worker'`, the url of the app's `service-worker.js`: other worker targets belong to extensions); the event is untrusted, so `waitUntil`, `focus()` and `openWindow()` throw inside it (the worker catches them): assert on the page's reaction and wait about 500 ms.
  - There is no helper for talking to the relay directly as a web session: a session needs MQTT 5 enhanced auth
    (X25519 proof), which only the app and the server unit tests implement; the browser scripts read what the UI shows.
- `scripts/`: `start-stack.sh`, `stop-stack.sh`, `start-relay.sh` (the relay alone; `--stop`, `--start`, `--wait`, `--restart`), `run-all.sh`. `CHROME_GPU` replaces the Chromium GPU flags (default: SwiftShader software WebGL, which the map needs; the
  showcase passes the same flags).
- `showcase/`: the README picture (`docs/images/showcase.png`). `make-showcase.sh` starts a fresh stack, `showcase.mjs`
  stages a made-up mesh (four channels, five fake radios around a public park in Boulder, CO, channel chatter and DMs,
  replies typed as "Bob", DMs with "Alice"), takes phone screenshots, and `compose.html` lays them out. The map tiles come from OpenFreeMap over the
  internet (no key; the regression run itself stubs them). Any node that is not part of the demo (a real browser left open on
  `localhost:5001` joins the local relay) is removed before the map is shot. Use made-up names and places only.
- `run/` (git-ignored): the admin key, the relay state file (`leases.json`), logs, the browser profile, `results.log`.

## Rules

- **Never against a real relay or mesh.** The fake radio refuses any non-loopback `RADIO_HOST`: a real relay's gateway
  radios would put its packets on the air. The stack is always local and thrown away.
- **Radio safety** still holds for the relay under test: the run only uses `history.set` / `history.stream` from web sessions; keep the
  server's `ReplayEndToEndTests.RadioSafety_*` unit tests passing too.
- **Secrets:** the radio login is read at run time from the relay's `appsettings.Development.json` (or `RADIO_USER` /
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
