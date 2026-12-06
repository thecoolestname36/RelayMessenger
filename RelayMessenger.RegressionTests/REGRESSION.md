# Regression checklist

The end-to-end regression run: the real relay, the real web client in headless Chromium, and fake Meshtastic radios on
the relay's radio port. It covers what unit tests cannot: two browsers with their own identities, the relay's identity
check and state file, history replay after a reload, and radio traffic arriving in any order.

Run it before a commit that touches identity, the relay, history, the node database or saved preferences, and after
any change to the browser-visible flows below. How to run it: [AGENTS.md](AGENTS.md).

Each check has an ID; the scripts print `PASS`/`FAIL` with that ID. Scripts run in order and build on each other.

## 01-identity: identity and node number (`browser/01-identity.mjs`)

Browser A (`http://localhost:5001/`).

| ID | Check | Expected |
|---|---|---|
| ID.1 | First run: the saved identity | localStorage `mesh_identity` holds only `LongName`, `ShortName`, `PrivateKey` |
| ID.2 | Node ID in Settings | `crc32(public key)` (firmware 2.8) |
| ID.3 | Reload | Same node and key |
| ID.4 | Saved form with a stray `NodeNum` and wrong `PublicKey` | Ignored: node and key follow from the private key |
| ID.5 | Paste key warning | Says the node number comes from the key |
| ID.6–ID.7 | Paste the run's admin private key | Public key = admin key, node = `crc32(admin key)` |
| ID.8 | Saved form after the paste | Still the three fields; names kept |
| ID.9 | Relay access | Reconnects as **Admin** |

## 02-access: approval, the relay state file, Regenerate (`browser/02-access.mjs`)

Browser A (admin) and browser B (`http://127.0.0.1:5001/`, another origin, so its own identity).

| ID | Check | Expected |
|---|---|---|
| AC.1 | B's node | `crc32(B's key)` |
| AC.2 | Relay access | A Admin, B Anonymous |
| AC.3 | B turns on Keep history for LongFast | "Ask the admin" request is sent |
| AC.4 | A's request list | Shows B's derived node and key fingerprint |
| AC.5 | A approves | Done |
| AC.6–AC.7 | `run/leases.json` | Approval and lease hold the key only (`key` / `ownerKey`), no `node` / `owner` |
| AC.8 | B | Reconnects as **Approved** |
| AC.9 | A's admin list | B under its derived node |
| AC.10 | B's LongFast | Kept by B |
| AC.11 | Regenerate warning | Says B becomes a new node and loses approval or admin access tied to the old key |
| AC.12 | After Regenerate | New key and node; node = `crc32(new key)` |
| AC.13 | B's access | **Anonymous** (the approval belonged to the old key) |

## 03-radio: fake radios and firmware 2.8 renumbering (`browser/03-radio.mjs`)

Fake radios publish on `127.0.0.1:1883` with the device login. `canon` = the key's `crc32` number; `5eed00xx` = an
old, pre-2.8 number of the same radio.

| ID | Check | Expected |
|---|---|---|
| RA.1 | A taps Keep on LongFast's row (Admin → Kept channels, "Not kept" group) | LongFast moves to the "Kept" group ("By !node"), its Keep button is gone (so 04 can replay it) |
| RA.2 | Radio channel text | Shows in LongFast |
| RA.3 | NodeInfo from an old number | Shown as a node |
| RA.4 | Then NodeInfo from `crc32(key)` with the same key | Only the crc32 number is shown |
| RA.5 | crc32 number first, then the old number | The old number is ignored |
| RA.6 | Old number holding another key; a third key's NodeInfo arrives under it | It keeps its own key and name |
| RA.7–RA.8 | A opens a DM with an old number and keeps it | Lease taken |
| RA.9 | Live DM from the old number | Decrypts |
| RA.10 | The radio is renumbered, then another DM from the old number | Decrypts (the key the old number announced) |
| RA.11 | Nodes | The radio shows once, under its crc32 number |

## 04-reload: everything from relay history (`browser/04-reload.mjs`)

Chat is not saved in the browser, so a reload rebuilds it from relay history.

| ID | Check | Expected |
|---|---|---|
| RL.1 | Open the old number's DM thread first | Both DMs decrypt (the old number's key is saved in `node_db`) |
| RL.2 | LongFast | History replays the radio text |
| RL.3 | Nodes after the old NodeInfos replay | Old numbers stay hidden |
| RL.4 | The number holding another key | Still shown |
| RL.5 | The DM thread again | Still decrypts |

## 05-preferences: saved preferences (`browser/05-preferences.mjs`)

| ID | Check | Expected |
|---|---|---|
| PR.1 | A saved `location_sharing` preference | Loads as saved (20 min, 250 m, 60 s) |
| PR.2 | Map with a removed old key (`map_layers_hidden`) in storage | Map and layers panel work |
| PR.3 | That old key | Ignored, not migrated |
| PR.4 | Nodes tab | The search bar has no database menu |
| PR.5 | Settings | A Node database group with Clean and Reset |
| PR.6 | Settings, bottom | The version, the GitHub link and the credits |
| PR.7 | Connection tab | None of them there any more |
| PR.8 | First visit to Settings | Every accordion collapsed |
| PR.9 | Header profile button | Settings with only User expanded |
| PR.10 | Tap the active Settings tab | Every accordion collapsed again |
| PR.11 | Settings → User → copy Node ID | The button itself shows "Copied" (the clipboard holds the node ID); no "Copied." line at the bottom |
| PR.12 | A moment later | The button is the copy icon again |

## 06-tabs: one active tab per browser (`browser/06-tabs.mjs`)

Only the tab holding the Web Lock runs the app (and so reads and writes the saved identity and node database).

| ID | Check | Expected |
|---|---|---|
| TB.1 | First tab of an origin | Runs the app |
| TB.2 | Second tab of the same origin | "RelayMessenger is open in another tab", no app |
| TB.3–TB.4 | "Use here" in the second tab | It runs the app |
| TB.5 | The first tab | Reloads into "open in another tab" |
| TB.6 | Rename in the active tab | Saved |
| TB.7 | Close the active tab | The waiting tab starts by itself |
| TB.8 | Its identity | The saved one (same node, key and new name), never a stale copy |
| TB.9 | HTTPS or localhost | No HTTP warning |
| TB.10–TB.11 | Plain http on the machine's network address (`INSECURE_URL` to override) | The app runs with a persistent warning: "Not secure (HTTP): use one tab only", and to use HTTPS |

## 07-location: location sharing is opt-in (`browser/07-location.mjs`)

Browser A, with its location preference and prompt dismissal cleared. Permissions and the position are set through
DevTools (`Browser.grantPermissions` / `setPermission`, `Emulation.setGeolocationOverride`); a real permission
prompt cannot be answered in headless Chromium, so the "prompt" state is covered by unit tests.

| ID | Check | Expected |
|---|---|---|
| LO.1 | First run | The banner "Share your location?" with Enable / Not now |
| LO.2 | First run | Sharing is off (nothing saved as enabled, header icon grey) |
| LO.3 | "Not now", then reload | The banner stays gone |
| LO.4 | Header location icon while off, the browser never asked | Its label says location is not shared yet (also right where the browser has no Permissions API) |
| LO.4b | Tap it | Opens Settings → Position; sharing stays off, nothing is asked or saved |
| LO.4c | Permission granted, reload | Its label says a tap shares the location |
| LO.4d | Settings → Position | Share my location is listed before the Channel row |
| LO.5 | Tap it (permission already granted) | Sharing turns on and is saved; the view does not change |
| LO.6 | Tap it while on | Opens Settings → Position |
| LO.7 | Sharing off, site blocked, tap it | The browser refuses; the icon shows Blocked |
| LO.8 | Tap it while Blocked | Asks again, then Settings → Position shows how to allow it |
| LO.8b | Blocked help placement | In Settings → Position it is the last row of the Sharing section, under Send now, not after Last sent |

## 08-map-chat: the conversations docked on the Map tab (`browser/08-map-chat.mjs`)

Browser A, phone-sized, then 1280 px wide. Only the layout and the chat are checked here; the map itself (chips, popups,
layers, Message from a popup) is `11-map`.

| ID | Check | Expected |
|---|---|---|
| MC.1 | Map toolbar | A Chat button; nothing docked at first |
| MC.2 | Tap Chat on a phone | The chat is above the map and takes half the height |
| MC.3 | Docked chat | The conversation list, one pane at a time |
| MC.4 | Map tab | The joined mark and a label that says so |
| MC.5 | Open a conversation in it | The thread opens inside the chat; the map stays |
| MC.6 | Switch to Conversations | The same thread is open there |
| MC.7 | Back in the chat | Returns to the list |
| MC.8 | Tap the active Map tab | The open thread closes |
| MC.9 | 1280 px wide | The chat is left of the map (340–440 px), still one pane at a time |
| MC.10 | 1280 px wide | The sidebar shows the joined mark |
| MC.11 | Reload | Still docked |
| MC.12 | Chat button again | Chat gone, mark gone, saved off |
| MC.13 | iOS user agent, saved "docked" | No button, nothing docked, no mark |
| MC.14 | "Loading history" banner | Overlays the page: the content does not move when it shows |
| MC.15 | 1700 px wide, Conversations | The page fills the content width (no empty side bands) |

## 09-invite: channel invite links (`browser/09-invite.mjs`)

Browser A shares a channel with its own AES-256 key; browser B (its own origin) opens the link.

| ID | Check | Expected |
|---|---|---|
| IN.1 | A's channel thread header | A Share button next to the gear |
| IN.2 | Share dialog | The link is `<origin>/#channel=...` (fragment, no query); a channel with its own key gets the red danger note ("contain the channel's key") |
| IN.3 | Share dialog | The link is not a text box: the whole link is one Copy button (Share… only where `navigator.share` exists) |
| IN.4 | B opens the link | Asks "Join "Invite09"?" and names the key (AES-256 key) |
| IN.5 | B's address bar | The invite is gone from it |
| IN.6 | Join | Added after B's channels (primary unchanged), its thread opens |
| IN.7 | A sends on the channel | B reads it |
| IN.8 | B opens the same link again | No question, the thread opens |
| IN.9 | A damaged link | "Can't read this invite" |
| IN.10 | "+" → Join from a link, a Meshtastic link (default LongFast) | Read; already joined, so the LongFast thread opens |

## 10-radio-setup: Connection → "Set up a radio" (`browser/10-radio-setup.mjs`)

Browser A. The stack runs Development, which sets `MqttSettings:DeviceServer`, so the two-way choice shows.

| ID | Check | Expected |
|---|---|---|
| RS.1 | The section | One card that starts "Settings → Module → MQTT"; no separate "Both" card |
| RS.2 | Row order | MQTT, Address, Username and password, Encryption, TLS, Root topic, Proxy to client, then Uplink and downlink |
| RS.3 | "Through a phone" (first) | The web address (`ws://127.0.0.1:5000/msh`), proxy on |
| RS.4 | "Own Wi-Fi or Ethernet" | `localhost:1883`, plain TCP, proxy off |
| RS.5 | After switching | The other rows are unchanged |
| RS.6 | The whole page | The radio password does not appear (checked, never printed) |
| RS.7 | The choice | Labelled by the visible question "How does your radio reach the internet?" |
| RS.8 | 320 and 360 px wide phones | Both choices fit in the card with their whole label (the longer one wraps); nothing runs past the edge |

## 11-map: the Map tab, MapLibre GL (`browser/11-map.mjs`)

Browser A, phone-sized (some checks at 1280 px). Chromium runs with SwiftShader (software WebGL 2, the stack's default
`CHROME_GPU`). The run never touches the internet: DevTools `Fetch` interception (`stubMapHost` in `lib.mjs`) answers the
two style URLs on `tiles.openfreemap.org` with a minimal MapLibre style (version 8, one background layer; light and dark
differ in colour) and refuses every other outside request; MP.39 shows none left the machine. Fake radios (`position`
with `--precision`, `neighbors` in `Program.cs`) put M1/M2 (named MP1/MP2) and M3 (no NodeInfo) on the map; a DevTools
geolocation override gives "me". The map's layers are read through `window.relayMessenger.meshMap.inspect()` (read-only).

| ID | Check | Expected |
|---|---|---|
| MP.1 | The app started, Map tab not opened | No MapLibre file requested, no MapLibre stylesheet |
| MP.2 | First open of the Map tab | A `.maplibregl-canvas`, no "Map unavailable" overlay |
| MP.3 | The files MapLibre loaded | From `lib/maplibre-gl-6.21.0/` on this origin (module, worker, CSS) |
| MP.4 | The style | The light stub style is applied |
| MP.5–MP.7 | Chips | Positioned nodes show as `.map-node-chip` with their short names; no NodeInfo shows the last four digits of the number |
| MP.6 | Chip colour | The node number's RGB, as the Nodes list |
| MP.8–MP.9 | Me | The "me" chip (title "(you)"); the toolbar counts the nodes |
| MP.10 | First fit | Every chip, mine included, is inside the map |
| MP.11–MP.14 | Chip popup | Name, number, position, Node details, Message; Message disabled without a known key; the close button works |
| MP.15 | Node details | Opens the node on the Nodes tab |
| MP.16 | Message with the chat docked | The DM opens in the docked chat, the Map tab stays |
| MP.17–MP.18 | Chat docked | The map resizes: shorter on a phone, narrower at 1280 px |
| MP.19–MP.23 | Waypoints | Right-click opens the new-waypoint editor at that place; Send shows the waypoint; its popup has Edit; Edit opens the editor; a touch long press opens it too |
| MP.24–MP.26 | KML | An imported KML (file chooser) and the packaged layer add `rm-…` GeoJSON/image sources and layers |
| MP.27–MP.32 | Overlays | Off at first; precision circles, neighbour links and the heatmap each add their layers; the draw order holds; off removes them |
| MP.33–MP.36 | Light/dark (`prefers-color-scheme`) | The style is swapped and every custom layer and chip is back; controls stay dark; back to light likewise |
| MP.37–MP.38 | Leave and return | The map and its chips are kept; MapLibre was requested once |
| MP.39 | Network | Only the stubbed style URLs were asked of the tile host; no other outside request |
| MP.40–MP.41 | Light/dark button | The toolbar button forces the other style, redraws our layers and is remembered (`map_theme`); tapping again returns to the system look and clears it |

## 13-position-channel: which channel carries my position (`browser/13-position-channel.mjs`)

Browser A with two saved channels (LongFast on the default key, "Hike13" with its own key, remembered 17 bits) and
browser B (another origin) on the same channels, which reads what A sent from its saved node database. A's location is set
through DevTools. Rounding is computed in the script as firmware does (`lat_i & (UINT32_MAX << (32 - bits))` plus half a step).

| ID | Check | Expected |
|---|---|---|
| PC.1 | Thread header, position channel | One settings pill (gear + location pin), pin filled in the accent green, "Channel and location settings · your position goes out here"; no other location button |
| PC.2 | Another channel's thread | Muted outline pin, "Channel and location settings" |
| PC.3 | Pill size | About 56 px wide, as tall as Share, inside the header at 412 and 320 px without wrapping; the title keeps room |
| PC.3b | Tap the pill | Opens the channel editor at the top; the Position section comes right after name and key |
| PC.4–PC.5 | Own-key channel | Precise available, slider 10 to 19, showing the remembered precision and its radius |
| PC.6 | Position enabled | A draft: nothing saved, Save turns on; note "Saving moves your position here from "LongFast"." |
| PC.7 | Editor title bar | Make primary, Save, Remove in that order; Save disabled until something changes |
| PC.8 | Slider | Radius label follows; still unsaved |
| PC.9 | Key typed as the default key | Precision capped at 15 on screen; Precise disabled with "Not available on a channel that is not securely encrypted"; slider max 15 |
| PC.10 | Name another channel uses | Refused with an error, also by Save; the saved name stays |
| PC.10g | Typing a name | A live count under the field reads "8/11" for "LongFast"; the field takes at most 11 characters |
| PC.10b | Back with unsaved changes | "Discard changes?"; Keep editing stays in the editor |
| PC.10c | Save | Everything saved (position moves off the other channel, each keeps its precision) and the editor closes |
| PC.10d | Another tab with unsaved changes | Asks too; Discard goes to the tab and nothing is saved |
| PC.10e–PC.10f | Make primary | A draft toggle: nothing moves until Save, which makes the channel the first one |
| PC.11 | Settings → Channels | A pin on the position channel only |
| PC.12 | Settings → Position | "Channel" row: "LongFast · approximate ±2.9 km" |
| PC.13–PC.15 | Picker | Channels + None; picking saves, keeps each channel's precision and says what changed and how it goes out; a secondary channel adds "primary-channel positions only" |
| PC.16 | None | Nothing saved as position channel; the row says "No channel shares your position" |
| PC.17 | "Change precision…" | Opens that channel's editor with the Position section focused |
| PC.18–PC.19 | Send now | B sees A's position on the position channel only, 13 bits, rounded and centred like firmware |
| PC.20 | Switch channel, send | Goes out on the new channel at its remembered 17 bits |
| PC.21 | No position channel, send | Nothing is sent (B still has the old position) |

## Saved messages: `12-saved-messages.mjs` (SM)

Chat is kept in the browser (IndexedDB, newest 500 per conversation) and can be deleted as in the Meshtastic Android app.
B has a channel the relay does not keep, so what it shows after a reload comes from its own storage; A (admin, LongFast
kept on the relay) checks the merge with relay history. Long press is a touch gesture handled in `gestures.js`; the script
uses right-click (`contextmenu`), which selects the same way.

| ID | Check | Expected |
|---|---|---|
| SM.0 | Setup | Channel text and my message show in the thread |
| SM.1–SM.4 | Reload | The channel card shows its last message at once; the DM thread is back and still unread; a thread I had read is still read; the thread holds both messages once |
| SM.5–SM.7 | Not sent | A message still queued when the page closed comes back with the red Not sent icon; its status dialog offers Resend; Resend sends it |
| SM.8–SM.11 | Delete messages | Right-click selects ("1 selected", Delete); "Delete message?"; the message is gone and stays gone after a reload |
| SM.12–SM.16 | Delete conversations | Right-click selects a card, a tap adds one, Cancel leaves; "Delete conversation?"; the DM thread leaves the list, a channel is emptied but stays; both after a reload |
| SM.17–SM.21 | Delete all | New traffic after a deletion shows; Debug has "Delete all saved messages" with a confirm; every thread is empty, DM threads gone, the storage empty, also after a reload |
| SM.22–SM.23 | Cap | 520 saved messages in one conversation show (and stay stored) as the newest 500 |
| SM.24–SM.28 | Relay history | A reload shows the saved LongFast thread at once; the relay's history adds no duplicates; after deleting the conversation, opening the thread (relay fetch) brings nothing back; only newer traffic remains after a reload |
| SM.29 | Reinstall the app | No saved messages and no `mesh_messages_meta` afterwards |

## Not covered yet (manual)

- A real radio: the fake radio speaks the same protocol, but nothing replaces one real device over TLS.
- The real OpenFreeMap tiles and attribution, and a real GPU: the map test stubs the style (a plain background), so roads, labels and tile loading are looked at by hand (`showcase/` draws the real tiles).
- Position sharing with a real fix (headless Chromium has no location; 11-map uses a DevTools override).
- Two tabs over plain http (no Web Locks): a known limitation, not guarded; the app only warns (TB.10).
- The system share sheet (Share… on a phone) and the clipboard (Copy link): headless Chromium has neither for real.
- An invite link opened while the app runs in another tab: the waiting tab keeps the link until "Use here".

## Adding a check

Add it to the script whose state it needs, with the next ID in that group, and add a row here. A new area gets a new
`NN-name.mjs` (run-all.sh runs `browser/[0-9][0-9]-*.mjs` in name order) and a new section. Keep checks independent of timing
where possible: `page.waitFor(expr)` instead of long sleeps.

## 14-channel-order: reorder the channels (`browser/14-channel-order.mjs`)

| ID | Check | Expect |
|---|---|---|
| CO.1–CO.2b | Cards | Outlined, rounded cards with a gap (slot box and lock, the Conversations look), a grip on the left and the chevron on the right where the Settings rows have theirs (CO.2c); Add and Save on the right of the title bar, Save off until the order changes |
| CO.3–CO.6 | Drag by the grip | The card lifts while it moves; dropping it first shows it as primary but saves nothing; Save keeps the order; keys, precision and the position pin travel with each channel; no editor opens |
| CO.7–CO.8 | Keyboard | Arrow Down on the grip moves the channel one place and the grip keeps focus; Save keeps it (CO.7b) |
| CO.12 | Back with an unsaved order | "Discard changes?"; Keep editing stays |
| CO.9 | Reload | The saved order is kept |
| CO.13 | Another tab with an unsaved order | Asks too; Discard goes there and the saved order stays |
| CO.10 | Settings → Channels | No "Add channel" row in the list |
| CO.11 | Tap "Add" | The editor opens for a new channel, with Add (not Save) and no Remove in its title bar |

## 15-sidebar: the sidebar's collapse button (`browser/15-sidebar.mjs`)

| ID | Check | Expect |
|---|---|---|
| SB.1–SB.1b | 1400 px wide | The button is inside the logo header, right of the name, with the sidebar icon (no chevron on the edge); the whole name still fits |
| SB.2 | Tap it | The icon rail: the name is hidden and the button sits under the logo, inside the header and the rail |
| SB.3 | Reload | The rail is kept (`nav_sidebar`) |
| SB.4 | Tap it again | The full sidebar is back, name and button in the header |

## 16-update: the "new version available" banner (`browser/16-update.mjs`)

The stack's client is built as release `20000101000000` (`start-stack.sh`; a `dev` build never offers an update). The script
answers the app's `index.html?t=…` fetches itself, so the "served" release stamp (`?v=`) can change. Takes about two
minutes: the app checks at most once per 30 s, and each foreground event is tried after that gap.

| ID | Check | Expect |
|---|---|---|
| UP.0 | Settings, bottom | `Version 20000101000000` (the stack is stamped) |
| UP.1 | Same release served | No banner |
| UP.2 | `visibilitychange` (tab shown again) | One `index.html` check, still no banner |
| UP.3–UP.3b | `pageshow` | A normal one does nothing; one restored from the back/forward cache (`persisted`) checks |
| UP.4 | `resume` (frozen page thawed) | One check |
| UP.5–UP.5c | Newer release served, window focused | The banner "A new version is available. Tap to reload." appears; `focus` and `visibilitychange` together made one request |

## 17-announce: NodeInfo only once the user commits (`browser/17-announce.mjs`)
B starts from an empty storage (the app's own first-run channel, no saved identity or flags); A is the admin listening.
Every other script's tabs are given LongFast (position on) before the app starts (`lib.mjs` `open`, `{ seed: false }` turns it off).

| ID | Check | Expect |
|---|---|---|
| AN.1–AN.2 | First run | One channel, "Default", not carrying our position |
| AN.3 | Nothing sent yet | `mesh_participating` is not saved |
| AN.4 | Header node pill | Carries the exclamation mark; its label says not announced |
| AN.5 | A's Nodes list | B is not there (no NodeInfo went out) |
| AN.6–AN.8 | Tap the pill | Settings → User with the explanation above the button bar (Announce node yellow, Save off) |
| AN.8b | Same screen | The explanation, Announce and Save sit in one bar: explanation above, the two buttons on one row |
| AN.9 | Type new names | Nothing sent, still not announced |
| AN.10–AN.11 | Save | Flag saved, mark and explanation gone, Announce green |
| AN.12 | A's Nodes list | Shows B (with its new name) |
| AN.13 | Reload | Still announced, no warning |
| AN.14–AN.16 | A new browser, first message | Unannounced until the text is sent; then flagged, warning gone, and A lists it |
