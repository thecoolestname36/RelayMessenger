# RelayMessenger.RegressionTests

End-to-end regression run: the real relay and web client in headless Chromium, plus fake Meshtastic radios. The checklist
(what each check proves) is [REGRESSION.md](REGRESSION.md). Unit tests stay in the `*.UnitTests` projects; this
project has no xUnit tests and `dotnet test` does not run it.

## Run it

```bash
RelayMessenger.RegressionTests/scripts/run-all.sh           # fresh stack, all scripts, stop, summary (exit 1 on a FAIL)
RelayMessenger.RegressionTests/scripts/run-all.sh --keep    # leave the stack running to look around afterwards
RelayMessenger.RegressionTests/scripts/start-stack.sh       # or by hand: start, then run scripts one by one
node RelayMessenger.RegressionTests/browser/01-identity.mjs
RelayMessenger.RegressionTests/scripts/stop-stack.sh
```

Needs: .NET 10 SDK, Node 22+ (built-in `fetch` and `WebSocket`), Chromium (`chromium`, `chromium-browser` or
`google-chrome`, or set `CHROME`), `ss` and `setsid`. Ports 5000 (relay web), 1883 (relay radio), 5001 (client) and
9333 (DevTools, `CDP_PORT`) must be free. A full run takes about four minutes.

## What is here

- `Program.cs`: the tool. `keygen <dir>` makes the run's admin key pair; `key`, `nodeinfo`, `text`, `dm`, `position` are
  the fake radio (seeded keys, so every run uses the same radios; `canon` = the key's crc32 node number, as firmware
  2.8). `--channel <name>:<pskBase64>` sends on another channel than LongFast, `--short <name>` sets a NodeInfo short name.
- `browser/lib.mjs`: DevTools helpers (`open`, `identity`, `access`, `nodeCards`, `openConversation`, `keepHistory`,
  `openAdmin`, `radio`, `ok`). `browser/NN-*.mjs`: the checks, in order (run-all.sh runs `[0-9][0-9]-*.mjs`).
- `scripts/`: `start-stack.sh`, `stop-stack.sh`, `run-all.sh`. `CHROME_GPU` replaces the Chromium GPU flags (default: SwiftShader software WebGL, which the map needs; the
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
- **Radio safety** still holds for the relay under test: the run only uses `history.fetch` from web sessions; keep the
  server's `ReplayEndToEndTests.RadioSafety_*` unit tests passing too.
- **Secrets:** the radio login is read at run time from the relay's `appsettings.Development.json` (or `RADIO_USER` /
  `RADIO_PASS`); never copy it into scripts or output. The admin key is made fresh for each run in `run/`.
- Browser A is `http://localhost:5001/` and B is `http://127.0.0.1:5001/`: two origins, so two identities.
- A real browser you have open on `localhost:5001` joins the test relay too and shows up as an extra node. Close it, or
  read node lists with that in mind.
- Snap Chromium has a private `/tmp`: keep the profile under the repository (`run/chrome-profile`), as start-stack.sh does.
- The app has no test hooks except `window.relayMessenger.meshMap.inspect()` (a read-only map snapshot, since a WebGL canvas
  cannot be read): scripts otherwise read what the UI shows. When the UI changes, fix the selector in `lib.mjs` or the
  script, and keep the check's meaning; record a changed expectation in REGRESSION.md.
- Context hygiene as everywhere: never read `bin/`, `obj/` or `run/chrome-profile/`.
