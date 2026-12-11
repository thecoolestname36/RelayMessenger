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
| ID.5b | Paste key field | Not `type=password` (no browser "save password" prompt), `autocomplete=off`, masked by CSS |
| ID.6–ID.7 | Paste the run's admin private key | Public key = admin key, node = `crc32(admin key)` |
| ID.8 | Saved form after the paste | Still the three fields; names kept |
| ID.9 | Relay access | Reconnects as **Admin** |

## 02-access: approval, the relay state file, Regenerate (`browser/02-access.mjs`)

Browser A (admin) and browser B (`http://127.0.0.1:5001/`, another origin, so its own identity).

| ID | Check | Expected |
|---|---|---|
| AC.1 | B's node | `crc32(B's key)` |
| AC.2 | Relay access | A Admin, B Anonymous |
| AC.2b | B's LongFast header | The settings pill carries a slashed grey cloud; no cloud button (`history-button`), no storage bar under the header |
| AC.2c | The settings page (pill → channel editor, History section) | "Not stored on the relay" and the public default key warning, before anything is turned on; the load switch is grey, off and disabled; the keeper button is the yellow outline bookmark and enabled |
| AC.3 | B taps the yellow bookmark on LongFast's settings page and confirms "Ask the admin" | The request is sent |
| AC.3b | The page again | The keeper button is dimmed and disabled ("Waiting for approval"), the status says the admin has to approve |
| AC.4 | A's request list | Shows B's derived node and key fingerprint |
| AC.5 | A approves | Done |
| AC.6–AC.7 | `run/leases.json` | Approval and lease hold the key only (`key` / `ownerKey`), no `node` / `owner` |
| AC.8 | B | Reconnects as **Approved** |
| AC.8b | B's Connection tab | The history sync row says "Up to date" again after the reconnect (new in wave 5) |
| AC.9 | A's admin list | B under its derived node |
| AC.10b | The pill's cloud | Filled and green (stored, B loads it) |
| AC.10 | B's LongFast settings page | Kept by B: the filled green bookmark (accent colour), the load switch on and enabled |
| AC.11 | Regenerate warning | Says B becomes a new node and loses approval or admin access tied to the old key |
| AC.12 | After Regenerate | New key and node; node = `crc32(new key)` |
| AC.13 | B's access | **Anonymous** (the approval belonged to the old key) |

## 03-radio: fake radios and firmware 2.8 renumbering (`browser/03-radio.mjs`)

Fake radios publish on `127.0.0.1:1883` with the device login. `canon` = the key's `crc32` number; `5eed00xx` = an
old, pre-2.8 number of the same radio. The admin keeps LongFast first, so `04-reload.mjs` can have the history stream bring this
traffic back (newest first: a DM can arrive before its sender's NodeInfo). Unchanged in wave 5: these checks read live traffic.

| ID | Check | Expected |
|---|---|---|
| RA.1 | A taps Keep on LongFast's row (Admin → Kept channels, "Not kept" group) | LongFast moves to the "Kept" group ("By !node"), its Keep button is gone (so 04 can replay it) |
| RA.2 | Radio channel text | Shows in LongFast |
| RA.3 | NodeInfo from an old number | Shown as a node |
| RA.4 | Then NodeInfo from `crc32(key)` with the same key | Only the crc32 number is shown |
| RA.5 | crc32 number first, then the old number | The old number is ignored |
| RA.6 | Old number holding another key; a third key's NodeInfo arrives under it | It keeps its own key and name |
| RA.7–RA.8 | A opens a DM with an old number and keeps it (the DM thread's pill → settings page → yellow bookmark → Keep history) | Lease taken |
| RA.9 | Live DM from the old number | Decrypts |
| RA.10 | The radio is renumbered, then another DM from the old number | Decrypts (the key the old number announced) |
| RA.11 | Nodes | The radio shows once, under its crc32 number |

## 04-reload: everything after a reload, and a page closed mid-stream (`browser/04-reload.mjs`)

Chat, the node database and the history sync state are saved on the device, so a reload shows everything at once; the
history sync then streams only what is missing, newest first, and the Connection tab's row ends on "Up to date"
(`waitSynced`). Changed with history sync: the old wording "everything is rebuilt from relay history" no longer holds
(the thread comes from the device archive plus the resumed stream), and opening a thread fetches nothing.

| ID | Check | Expected |
|---|---|---|
| RL.0 | After the reload | The sync row says "Up to date" |
| RL.1 | Open the old number's DM thread first | Both DMs decrypt (the old number's key is saved in `node_db`) |
| RL.2 | LongFast | Shows the radio text |
| RL.3 | Nodes after the old NodeInfos are handled again | Old numbers stay hidden |
| RL.4 | The number holding another key | Still shown |
| RL.5 | The DM thread again | Still decrypts |
| RL.6 | 200 radios announce themselves while the browser is closed; the next load's socket is wrapped to hold everything after 90 WebSocket messages from the relay (each can carry several packets; the stream stops mid-way, as on a dying link) | The row says loading, some but not all of the 200 nodes are shown; the tab is then closed |
| RL.7 | The next load, unwrapped | The stream resumes and the row ends on "Up to date" |
| RL.8 | The Nodes list | All 200 nodes, none lost (the node database is saved with the hole tops, §6 Persistence) |
| RL.9 | Saved state after the sync | `history_sync` has no hole left and `node_db` holds all 200 |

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

Only the tab holding the Web Lock runs the app (and so reads and writes the saved identity and node database). The newest
tab wins: it takes the lock by itself; the replaced tab waits and does not take it back (`rm_lock_lost` in its
sessionStorage). The manifest's `launch_handler` / `handle_links` (open the installed app first) cannot be driven over
DevTools: check them by hand with an installed app.

| ID | Check | Expected |
|---|---|---|
| TB.1 | First tab of an origin | Runs the app |
| TB.2 | Second tab of the same origin | Runs the app by itself, no prompt |
| TB.3 | The first tab | Reloads into "RelayMessenger moved to another tab", no app |
| TB.4 | 5 s later | The first tab still waits, the second still runs (no steal-back loop) |
| TB.5–TB.5b | "Use here" in the first tab | It runs the app again; the second tab waits |
| TB.6 | Rename in the active tab | Saved |
| TB.7 | Close the active tab | The waiting tab starts by itself |
| TB.8 | Its identity | The saved one (same node, key and new name), never a stale copy |
| TB.9 | HTTPS or localhost | No HTTP warning |
| TB.12–TB.12b | F5 on the active tab | Starts as the active tab again, and stays so |
| TB.13–TB.13b | A tab opened with a channel invite (`#channel=`) while another tab is the node | Runs the app and opens the channel page with "Tab06" filled in and Join; the old tab waits |
| TB.10–TB.11 | Plain http on the machine's network address (`INSECURE_URL` to override) | The app runs with a persistent warning: "Not secure (HTTP): use one tab only", and to use HTTPS |

## 07-location: location sharing is opt-in (`browser/07-location.mjs`)

Browser A, with its location preference and prompt dismissal cleared. Permissions and the position are set through
DevTools (`Browser.grantPermissions` / `setPermission`, `Emulation.setGeolocationOverride`); a real permission
prompt cannot be answered in headless Chromium, so the "prompt" state is covered by unit tests.

| ID | Check | Expected |
|---|---|---|
| LO.1 | New user, no channel shares a position | Grey crossed-out pin; a thin green bar "You can share your location on the map. Settings" |
| LO.1b | Its X; open the app again; then a channel that answers requests | Gone, and stays away; the red bar shows |
| LO.2a-LO.2c | New user, a channel answers requests / broadcasts / broadcasts precisely | Red pin: hollow / filled / with a crosshair; red bar "You're not sharing your location."; nothing is switched on |
| LO.2d | The bar | At most 40 px high, right under the header, an arrow under the pin |
| LO.3-LO.3b | Its X; open the app again | Bar and arrow gone, nothing opens; then it is back |
| LO.4 | Tap the bar elsewhere | Settings → Position: the switch is off and red, its note says to turn it on |
| LO.4d | Settings → Position | Share my location is listed before the "Broadcast position channel" row |
| LO.5 | Tap the pin (the browser allows location) | Opens the same settings, starts nothing |
| LO.6 | Switch on | Switch on and green, saved; pin green with the crosshair; no bar |
| LO.7a-LO.7c | Location works; approximate broadcast / requests only / no channel shares it | Green pin: filled / hollow / hollow (not an error) |
| LO.8a-LO.8c | Switch off | Grey pin, the same shape crossed out; no bar |
| LO.9-LO.9b | Switch on, the browser refuses | Off and red again, the note and the bar say the browser blocks it; the steps to allow it, for this device only, right under the switch |
| LO.9c | Switch on again while blocked, positions noted every frame | Nothing on the page moves |
| LO.10 | Allow it, switch on again | It works |
| LO.11 | Switch on, the device has no location | Off and red again, the note says to check location services |
| LO.12-LO.12b | Location works, then is lost; then back | Yellow, the switch stays on, no bar; green again by itself |

## 08-map-chat: the conversations docked on the Map tab (`browser/08-map-chat.mjs`)

Browser A, phone-sized, then 1280 px wide. Only the layout and the chat are checked here; the map itself (chips, popups,
layers, Message from a popup) is `11-map`.

| ID | Check | Expected |
|---|---|---|
| MC.1 | Map toolbar | A Chat button; nothing docked at first |
| MC.2 | Tap Chat on a phone | The chat is above the map and takes half the height |
| MC.3 | Docked chat | The conversation list, one pane at a time |
| MC.4 | Map tab | Its accessible label says the conversations are docked; no visual mark on the nav |
| MC.5 | Open a conversation in it | The thread opens inside the chat; the map stays |
| MC.6 | Switch to Conversations | The same thread is open there |
| MC.7 | Back in the chat | Returns to the list |
| MC.8 | Tap the active Map tab | The open thread closes |
| MC.9 | 1280 px wide | The chat is left of the map (340–440 px), still one pane at a time |
| MC.11 | Reload | Still docked |
| MC.12 | Chat button again | Chat gone, saved off |
| MC.13 | iOS user agent, saved "docked" | No button, nothing docked, no mark |
| MC.14 | (removed) | The "Loading history" banner is gone (history streams in the background; progress is the Connection icon's sync arrows and the Connection tab's sync row), so there is nothing to overlay; the number is not reused |
| MC.15 | 1700 px wide, Conversations | The page fills the content width (no empty side bands) |

## 09-invite: channel invite links (`browser/09-invite.mjs`)

Browser A shares a channel with its own AES-256 key; browser B (its own origin) opens the link.

| ID | Check | Expected |
|---|---|---|
| IN.1 | A's channel thread header | A Share button next to the gear |
| IN.2 | Share dialog | The link is `<origin>/#channel=...` (fragment, no query); a channel with its own key gets the red danger note ("contain the channel's key") |
| IN.2b | Share dialog of a channel with no position setting | `share-position` says "This link does not share a position" |
| IN.3 | Share dialog | The link is not a text box: the whole link is one Copy button (Share… only where `navigator.share` exists) |
| IN.4–IN.4b | B opens the link; then Cancel | The channel page ("Join channel") with the link's name and key, Cancel in orange instead of the arrow, Join on the right, no popup; Cancel joins nothing and asks nothing |
| IN.5 | B's address bar | The invite is gone from it |
| IN.6–IN.6b | Join; then Back | Added after B's channels (primary unchanged), its thread opens; Back does not return to the invite |
| IN.7 | A sends on the channel | B reads it |
| IN.8 | B opens the same link again | No question, the thread opens |
| IN.9 | A damaged link | "Can't read this invite" |
| IN.10 | "+" → Join from a link, a Meshtastic link (default LongFast) | Read; already joined, so the LongFast thread opens. B's channels share no position here (the link carries none): a link that changed that would ask (IN.13) |
| IN.11 | Share dialog of a channel that answers requests (16 bits) | "Includes position sharing: ±… m/km" |
| IN.12–IN.12d | B opens that link; changes the position switches; leaves | "This channel will share your position (±…)" below the Cancel and Join row and above the fields (`invite-position`); it follows the switches ("precise", gone when off); leaving after a change asks "Discard changes?" |
| IN.12b | B joins | Position requests on at the link's precision, broadcasting never |
| IN.13a | A turns both switches off, shares again | "This link does not share a position" |
| IN.13, IN.13c | B (same channel, same key, requests on) opens that link; types another name | The page says B already has it, with "Position sharing will turn off on this channel" and an Update button; another name makes it Join (a channel of its own) |
| IN.13b | Update | B's position requests are off |
| IN.14 | A link with two channels | The dialog, listing both |
| IN.15-IN.15b | Join a channel that shares a position while location is off; Skip | Joined, "Turn on location?" over its thread; the pin stays grey (hollow, crossed out) and the bar green, with the question open and after Skip |
| IN.15c-IN.15d | Enable, refused; Enable, allowed | One attempt, then the thread: pin red and the bar says the browser blocks it; pin green, no bar |
| IN.15e-IN.15f | Add a channel by hand with requests on, location working; then switched off | Nothing asked; asked, over the new channel's thread |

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

Browser A, phone-sized (some checks at 1280 px). Location is allowed (permission and DevTools fix) before the app starts, because our own pin is the browser's current fix, not the last position sent. Chromium runs with SwiftShader (software WebGL 2, the stack's default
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
| MP.8–MP.9 | Me | The "me" chip (the pin wrapper `.map-node-pin` holds the title "(you)"); the toolbar counts the nodes |
| MP.10 | First fit | Every chip, mine included, is inside the map |
| MP.11–MP.14 | Chip popup | Name, number, position, Node details, Message; Message disabled without a known key; the close button works |
| MP.15 | Node details | Opens the node on the Nodes tab |
| MP.16 | Message with the chat docked | The DM opens in the docked chat, the Map tab stays |
| MP.17–MP.18 | Chat docked | The map resizes: shorter on a phone, narrower at 1280 px |
| MP.19–MP.23 | Waypoints | Right-click opens the new-waypoint editor at that place; Send shows the waypoint; its popup has Edit; Edit opens the editor; a touch long press opens it too |
| MP.24–MP.26 | KML | An imported KML (file chooser) and the packaged layer add `rm-…` GeoJSON/image sources and layers |
| MP.27–MP.32 | Overlays | The precision circles are on at first (MP.27, MP.28: were off before), neighbour links and the heatmap off; links and heatmap add their layers; the draw order holds; switching the circles off removes theirs |
| MP.33–MP.36 | Light/dark (`prefers-color-scheme`) | The style is swapped and every custom layer and chip is back; controls stay dark; back to light likewise |
| MP.37–MP.38 | Leave and return | The map and its chips are kept; MapLibre was requested once |
| MP.39 | Network | Only the stubbed style URLs were asked of the tile host; no other outside request |
| MP.40–MP.41 | Light/dark button | The toolbar button forces the other style, redraws our layers and is remembered (`map_theme`); tapping again returns to the system look and clears it |

## 13-position-channel: broadcast and request switches per channel (`browser/13-position-channel.mjs`)

The pill's label ends with the history cloud's ("History: stored, loading", "stored, not loading" or "not stored"); the checks accept any of them.

Browser A with two saved channels (LongFast on the default key, "Hike13" with its own key, remembered 17 bits) and
browser B (another origin) on the same channels, which reads what A sent from its saved node database. A's location is set
through DevTools. Rounding is computed in the script as firmware does (`lat_i & (UINT32_MAX << (32 - bits))` plus half a step).
Each channel has "Broadcast Position" (`position-enabled`; one channel at most) and "Enable Position Requests"
(`position-requests`; locked on while broadcasting). Pins: filled `channel-position-pin` = broadcasts, outline
`channel-requests-pin` = answers requests only, none = both off (the thread header: `channel-off-pin`, crossed out).

| ID | Check | Expected |
|---|---|---|
| PC.1 | Thread header, broadcast channel | One settings pill (history cloud + location pin + gear), pin filled in the accent green, "Channel and location settings · broadcasts your position here · History: …"; no other location button |
| PC.2 | A channel with both switches off | The grey crossed-out pin, "Channel and location settings · does not share your position here · History: …" |
| PC.3 | Pill size (on the broadcast channel: cloud, pin and gear) | About 90 px wide (86–94), as tall as Share, inside the header at 412 and 320 px without wrapping; the title keeps room |
| PC.3b | Tap the pill | Opens the channel editor at the top; the Position section comes right after name and key |
| PC.4a | Both switches off | The precise switch and slider are hidden |
| PC.4b | Both switches off | "Enable Position Requests" is off and can be changed |
| PC.4d | Requests on alone (a draft) | The precision controls show, nothing broadcasts, no "moves broadcasting" note, nothing saved |
| PC.4e | Requests off again | The precision controls are hidden |
| PC.4c | Broadcast Position on | Requests turn on and are locked on ("On while this channel broadcasts") |
| PC.4–PC.5 | Own-key channel | Precise available, slider 10 to 19, showing the remembered precision and its radius |
| PC.6 | Broadcast on | A draft: nothing saved, Save turns on; note `Saving moves broadcasting here from "LongFast". "LongFast" keeps answering requests.` |
| PC.7 | Editor title bar | Make primary, Save, Remove in that order; Save disabled until something changes |
| PC.8 | Slider | Radius label follows; still unsaved |
| PC.9 | Key typed as the default key | Precision capped at 15 on screen; Precise disabled with "Not available on a channel that is not securely encrypted"; slider max 15 |
| PC.9b | Channel key field | Not `type=password` (no browser "save password" prompt on Save), `autocomplete=off`, masked by CSS |
| PC.10 | Name another channel uses | Refused with an error, also by Save; the saved name stays |
| PC.10g | Typing a name | A live count under the field reads "8/11" for "LongFast"; the field takes at most 11 characters |
| PC.10b | Back with unsaved changes | "Discard changes?"; Keep editing stays in the editor |
| PC.10c | Save | Broadcasting moves to Hike13 (requests on there); LongFast stops broadcasting but keeps answering requests; each keeps its precision; the editor closes |
| PC.10c2 | LongFast's thread header after that | The green outline pin (not the filled one), "Channel and location settings · answers position requests here · History: …" |
| PC.10c3 | Hike13's thread header | The filled pin |
| PC.10c4 | Hike13 at full precision | The filled pin with a crosshair, as large as the gear; "broadcasts your precise position here" |
| PC.10d | Another tab with unsaved changes | Asks too; Discard goes to the tab and nothing is saved |
| PC.10e–PC.10f | Make primary | A draft toggle: nothing moves until Save, which makes the channel the first one |
| PC.11 | Settings → Channels | A filled pin on the broadcast channel only (the other has requests off, so no outline pin) |
| PC.12 | Settings → Position | The row "Broadcast position channel": "LongFast · broadcasting · approximate ±2.9 km" |
| PC.13 | Picker | Titled "Broadcast position channel", channels + None |
| PC.14 | Picking another channel | Saves it, keeps each precision, LongFast keeps requests on; the notice says `Now broadcasting your position on "Hike13" instead of "LongFast". "LongFast" keeps answering requests.` and how it goes out |
| PC.14b | Picker | No map note: the old PC.15 ("primary-channel positions only") is gone, since the map shows every channel |
| PC.16 | None | Nothing broadcasts, both channels keep their requests on, the notice says channels with requests on keep answering them |
| PC.16b | "Change precision…" | Offered only on the broadcast channel (none now) |
| PC.16c | Both switches off on every channel | The row says "No channel shares your position" |
| PC.17 | "Change precision…" | Opens that channel's editor with the Position section focused |
| PC.18–PC.19 | Send now | B sees A's position on the broadcast channel only, 13 bits, rounded and centred like firmware |
| PC.20 | Switch channel, send | Goes out on the new channel at its remembered 17 bits |
| PC.21 | No broadcast channel, send | Nothing is sent (B still has the old position) |
| PC.22 | A requests-only channel | Its thread header shows the outline pin and says it answers requests here |
| PC.23 | Settings → Channels | The outline pin on that channel, no filled pin anywhere |
| PC.24 | Location on, requests on, no broadcast channel | Settings → Position says "Answering requests only" (`position-answering-only`) and lists "LongFast · answering requests · approximate ±2.9 km" |
| PC.25 | Send now there | Nothing is sent; "No channel broadcasts your position" |

## Saved messages: `12-saved-messages.mjs` (SM)

Chat is kept in the browser (IndexedDB, newest 500 per conversation) and can be deleted as in the Meshtastic Android app.
History is synced, not fetched (`docs/history-sync-plan.md`): a busy conversation keeps up to 50,000 texts in memory while
the device saves 500, and scrolling to the top of a reloaded thread streams the older ones back. B has a channel the relay does not keep, so what it shows after a reload comes from its own storage; A (admin, LongFast
kept on the relay) checks the merge with relay history. Long press is a touch gesture handled in `gestures.js`; the script
uses right-click (`contextmenu`), which selects the same way.

| ID | Check | Expected |
|---|---|---|
| SM.0 | Setup | Channel text and my message show in the thread |
| SM.1–SM.4 | Reload | The channel card shows its last message at once; the DM thread is back and still unread; a thread I had read is still read; the thread holds both messages once |
| SM.5–SM.7 | Failed | A message still queued when the page closed comes back as "Failed to deliver to mesh" (red); its status dialog offers Resend; Resend sends it |
| SM.8–SM.11 | Delete messages | Right-click selects ("1 selected", Delete); "Delete message?"; the message is gone and stays gone after a reload |
| SM.12–SM.16 | Delete conversations | Right-click selects a card, a tap adds one, Cancel leaves; "Delete conversation?"; the DM thread leaves the list, a channel is emptied but stays; both after a reload |
| SM.17–SM.21 | Delete all | New traffic after a deletion shows; Debug has "Delete all saved messages" with a confirm; every thread is empty, DM threads gone, the storage empty, also after a reload |
| SM.22–SM.23 | Cap | A thread of 5,020 saved messages opens with its newest 500 drawn; the storage is cut to the newest 5,000 (`MessageArchive.MaxPerConversation`) |
| SM.24–SM.28 | Relay history | A reload shows the saved LongFast thread at once; the relay's history adds no duplicates; after deleting the conversation, opening the thread (which fetches nothing now; was: a relay fetch) brings nothing back; only newer traffic remains after a reload |
| SM.29–SM.32 | Busy conversation (new in the history sync) | A (admin) keeps a new private channel; 600 texts arrive while A is closed (then a minute passes so the next connect's 60 s overlap does not stream them again). Back, the card shows the newest and an unread count of 600; the thread opens with its newest 500 drawn and, scrolled to the top, holds all 600, each once; the device saves all 600 |
| SM.33–SM.35 | Scrolling back past what the device kept | The script trims the saved copy to the newest 500 the way the archive does at its limit (oldest by relay time, noted in `mesh_messages_meta`; reaching the real 5,000 would take thousands of texts). After a reload the thread holds exactly the newest 500 and nothing streams the rest back by itself; at the top of the thread the older texts stream back (all 600, the earlier 500 still there, the older ones above them); the text near the top of the screen (the 12th oldest) does not move, although the cut falls inside a burst, so dropped and kept texts share a second |
| SM.36–SM.38 | Priority | While A is closed 300 more texts arrive. The page starts hidden (no stream; `visibilityState` overridden), the thread is open with its 500; made visible and scrolled to the top in one step, the older texts are in (all of them) before the newer connect hole finishes (a recorder in the page samples the thread every 20 ms; the 300 late ones are not all in yet when the older ones are); in the end the thread has all 300 late and all 600 earlier texts, each once |
| SM.39 | Reinstall the app | A message that exists only on this device is gone, and no `mesh_messages_meta` is left (was SM.29). Changed: it no longer asks for an empty store, because the reinstalled app joins LongFast as a first run and the relay still keeps that history, so LongFast texts stream back in |
| SM.40 | Reinstall the app, the app still saving | Before the reinstall, the app's save on `pagehide` writes `history_sync`; after `relayMessenger.storage.close()` (which the reinstall does before it clears the storage) it writes nothing, so the old install cannot leave state for the new one |

The device trims to the newest 500 by relay time and asks below the lowest relay time it kept, so SM.34 and SM.38 expect every text back even when the radios' clocks or arrival order differ. The 600 and 300 texts are sent by eight fake-radio processes at a time (about 0.13 s per text; one at a time it is 0.64 s, over six minutes), so texts of one wave may swap places or share a second. The old SM.29 (Reinstall) is now SM.39.

## 22-history-switch: the load switch and the keeper button (`browser/22-history-switch.mjs`)

Two controls per conversation on its settings page (a channel's editor, a direct message's page): "Load history" (this
device only) and the keeper bookmark (asks the relay to store it). A is the admin, B a second user (anonymous at first, revoked
again at the end so the script can run twice); fake radios talk on a private channel the admin keeps. Channel names are new on
every run. B stays away (tab closed) while a radio talks, so what it shows then comes from the relay and not from its own
saved copy. The relay's state file (`run/leases.json`) is read to see which keeps exist.

History is synced, not fetched (`docs/history-sync-plan.md`): every connect streams the holes of the loaded conversations,
so a thread is filled before it is opened, a switch decides whether a conversation is in the sync set, and turning it back on
sets a starting point (`fromMs` = now) that older history never crosses. Several checks wait for the Connection row's "Up to
date" (`waitSynced`) so a stream that has not finished cannot make a "not there" check pass by accident. Changed in wave 5:
HS.3 and HS.11-HS.13 used to rely on a fetch when a thread opened (and on the map loading its own history); they now read what
the stream brought.

| ID | Check | Expected |
|---|---|---|
| HS.0 | Setup | A is Admin, B Anonymous; both have the private channel |
| HS.1 | Nothing stored (A's settings page) | Load switch grey, off, disabled (not the muted green); keeper = yellow outline bookmark, enabled; own-key privacy warning |
| HS.1b–HS.2 | A keeps it (bookmark → "Keep history") | Keeper = filled bookmark in the accent green; load switch on, bright and enabled; status "Stored", filled cloud |
| HS.3a | B (it ran before, so this is not a first run) was away when a radio sent a text; B reopens, waits for the sync, and looks at the Conversations list | The stored text streamed in by itself (the card shows it) and counts as unread (badge 1): the time away is unread |
| HS.3–HS.3b | B (not approved) opens the stored channel | Its history is already there (the stream brought it; opening fetches nothing, no "Loading earlier messages…" row) and nobody was asked (no lease or request made); pill cloud filled green; switch on; "Stored · by another user"; keeper yellow and enabled |
| HS.4a–HS.4b | B taps the yellow bookmark | A confirm that says it asks the admin (with the privacy warning); then the button is dimmed "Waiting for approval" |
| HS.4 | The admin's list | The request names B's node and the channel |
| HS.5–HS.5a | The admin denies | B's **open** settings page shows "Not approved by the relay admin. Tap to ask again" at once: yellow, enabled, no reload |
| HS.6–HS.6a | B asks again, the admin approves | The keeper turns green on the page that is open (B reconnects as Approved); a lease holds B's key |
| HS.7–HS.7b | B taps the green bookmark | A confirm "If no one else keeps it, the history is deleted."; Cancel keeps the lease |
| HS.8 | Stop keeping | Yellow again, lease gone, the load switch left alone (still on) |
| HS.9–HS.9b | A, the last keeper, stops | B's open settings page turns the load switch grey (disabled, off) and says "Not stored on the relay" with no reload; B's saved choice is not changed to off |
| HS.9c–HS.9e | A keeps again, then stops again | B's switch comes back on live; B's open **thread** pill cloud follows both ways without a reload |
| HS.10–HS.10b | B turns loading off | Switch off in the muted green (not grey, not bright), still enabled; the pill cloud is the hollow green `bi-cloud-check` ("stored, not loading"); saved `LoadHistory: false` |
| HS.11–HS.11d | B's tab was closed while a radio sent a text and a position; B reopens | **Switch off = no history:** the sync is up to date with no hole for the conversation (no loading row, no unread badge), the thread and the map have no old text or position; a live text still arrives in the open thread; the Layers panel shows the hollow green cloud ("stored, not loading") |
| HS.12–HS.12d | Loading on again | The starting point (`HistoryFromMs`) is saved; the conversation joins with no hole (sync up to date, no loading row); the older text and position do not come back, not on the thread, after a reload (the connect hole reaches back past the starting point, the relay streams nothing older than it) or on the map (what arrived live stays) |
| HS.12e | Off, a text sent while B is away, on again, reload | The text from just before the new starting point is inside the 60 s connect overlap but does not come back (new in wave 5: the exact `fromMs` clip) |
| HS.13a | Another text sent while B is away, B reopens (list, thread not opened) | **Only time away is unread:** the card's badge is 1 and its preview is the new text |
| HS.13–HS.13b | The same | The later text and position stream in; the earlier ones still do not |
| HS.14–HS.14b | Loading off, B taps the yellow bookmark and confirms | B keeps it **and** loading turns on with a new starting point; releasing afterwards leaves a switch B turned off as it is |
| HS.15a–HS.15 | B (approved) joins a stored channel from an invite | No keep is added: the keeper is still yellow ("Tap to keep"), the relay has no lease of B for it |
| HS.15b–HS.15c | The admin keeps a channel and a radio sends a text; B adds the channel in Settings → Channels → Add, without opening it | **A joined channel arrives read:** its stored text streams in by itself and the card shows it with no unread badge |
| HS.15d–HS.15e | A radio sends another text; B opens the channel | The badge is 1 (not 2: only what came after the join is unread); the thread holds both texts |
| HS.16a–HS.16c | A types a new key in the channel editor | The editor warns that the keep is released and its history may be deleted, and the History section is disabled ("Save the channel to change history settings"); saving releases A's lease on the old conversation (B's stays) |
| HS.17–HS.17b | B opens an invite with another key for the same name | The channel page says B has the name with a different key, the button reads "Replace key", and the same release warning (`invite-release`); replacing releases B's lease |
| HS.18a–HS.18 | A removes a kept channel | Its Remove confirm carries the release warning (`channel-remove-release`); the lease is gone |
| HS.19a–HS.19d | A renames a kept channel whose load switch is off and has a starting point | The editor warns (`channel-release-note`) and disables the History section; saving releases the keep on the old name; the new name has no starting point, the switch keeps its position (off); its page says not stored |
| HS.20 | A DM thread header | One settings pill with cloud and gear (no location pin), the encryption lock stays, no cloud button |
| HS.21 | The pill | Opens the DM settings page: the other person's name as title, Back, no Save or other actions, the same History section |
| HS.22–HS.22d | Back; keeping the DM; its load switch | Back returns to the thread in Conversations; the keeper turns green; turning loading off is saved (`history_dm_choice`) and shows muted |
| HS.23–HS.23c | The same from the chat docked on the Map tab | The page opens; Back and the browser's Back return to the Map tab with the thread open in the docked chat |

## 25-history-sync: what the stream brings (`browser/25-history-sync.mjs`)

History is synced, not fetched (`docs/history-sync-plan.md`). A is the admin (the run's admin key) and keeps two private
channels (new names every run): a small one for NodeInfos and a large one for thousands of texts. A is closed while the fake
radios talk, so everything it shows afterwards came from the stream. The tool's `weblease` makes the relay store a DM (a DM is
kept only once someone leases it); `webstream` is a raw web session (relay identity proof over the WebSocket) that keeps
re-streaming a channel, to exercise the per-connection guard. IDs are `HS.S*` because 22 already uses `HS.0`-`HS.23`.

| ID | Check | Expected |
|---|---|---|
| HS.S0 | Setup | A is Admin and keeps both channels (pill cloud filled) |
| HS.S1 | A NodeInfo sent while the tab was closed | On the Nodes tab after reopening, with no thread or map opened first |
| HS.S2 | A first DM from a stranger (its NodeInfo, older, never seen live; the DM leased by the admin) | Arrives through the stream and shows in Conversations (name from the NodeInfo, the text as preview) |
| HS.S3 | 66 DMs from 66 new senders, each newer than its sender's NodeInfo (so the stream brings every DM first and holds it for the key) | All 66 shown: none dropped by the router's 64 hold cap |
| HS.S4 | 8,000 texts stored (`HS_FILL`) while the tab is closed; the tab reloads at 6x CPU throttle (`HS_THROTTLE`), and while the stream runs (the Connection icon's sync arrows show) a live text is sent | The live text shows on the large channel's card within 8 s (including about 1 s for the radio tool to start) and the stream was still running when it did |
| HS.S4b | Afterwards | The sync says "Up to date" again (the hole completes) |
| HS.S5 | Eight channel joins in a row (each a new `history.stream`) and thread opens | The app stays connected and synced (Admin), and the relay log has no `History guard` line |
| HS.S6 | `webstream` on the small channel (under the per-request allowance), 14 starts | Never disconnected |
| HS.S7 | `webstream` on the large channel: the whole set again and again | Disconnected with MQTT 5 reason 0x97 after a few starts; the relay logs `History guard: web-... was sent ...` |
| HS.S7b | The same tool session reconnects (a fresh count) and streams the set once | The whole set arrives and the hole is done |
| HS.S7c | The app, meanwhile | Still connected as Admin |

## 26-responsiveness: using the app while history streams in (`browser/26-responsiveness.mjs`)

A keeps four channels and three DM threads, its tab goes away, and the script's own radio publishes 5,000 packets from 150
nodes. The tab comes back with the CPU slowed 4x and is used (tabs, a thread, scrolling) while they stream in. Targets for a
Release build: no freeze over about 100 ms, every tap answered within about 200 ms. The limits below are for the slower Debug build.

| ID | Step | Expected |
|---|---|---|
| UR.0–2 | Setup | A is the admin, seven conversations are kept, a live text from the script's radio arrives |
| UR.3 | The tab comes back | The app starts, connects, and the sync arrows show the stream |
| UR.4 | Main-thread long tasks during the stream | None over 300 ms |
| UR.5 | The probes | At least 5 tab switches, 2 thread opens and 6 scrolls fell within the stream |
| UR.6–8 | Tab switches, opening a thread, scrolling | Each answered within 300 ms |
| UR.9 | The stream ends | The Connection row says "Up to date" |
| UR.10 | Nodes tab | It counts the radios |
| UR.11 | The Nodes list, then scrolled to its end | Only the first cards are drawn, then all of them |
| UR.12 | The first channel's thread | It holds the streamed texts, the newest included |

## 27-startup: starting with a full message store (`browser/27-startup.mjs`)

The limits on saved messages (5,000 per conversation, 10,000 in all) were chosen by start-up time on an old phone; these
checks fail if loading a full store becomes slow or freezes the page. The client under test is a Debug build at full
speed, which reads messages about as fast as a Release build at 5–6x CPU throttling.

| Check | Action | Expected |
|---|---|---|
| ST.1 | 12,000 saved messages in 12 conversations, reload | Cut to 10,000 in all, spread over the conversations |
| ST.2 | Reload with the full store (median of 3) | Every conversation shows within 5 s of what an empty store takes (measured: about 2 s) |
| ST.3 | The same reloads | The longest main-thread task is at most 500 ms over an empty start's (measured: about 130 ms) |

Release build, 2026-12-10, time until the list shows: empty 2.3 s and full 4.9 s at 4x; empty 3.8 s and full 7.4–8.0 s at
6x; the longest task stays at the empty start's (0.8 s and 1.4 s).

## 28-message-sender: who wrote a message (`browser/28-message-sender.mjs`)

Browser A, phone-sized (the last check at 1280 px), in LongFast. Writes `run/message-sender-*.png`.

| Check | Action | Expected |
|---|---|---|
| MS.1 | Two texts from a named radio, one from a radio that never sent NodeInfo, one more from the first | Name chip and long name above the messages, once for the two in a row; the nameless one shows the end of its id and its id |
| MS.2 | The chip's colour | The node's own (the low 24 bits of its number) |
| MS.3–MS.4 | Tap a message; tap the name chip above it; then the browser's Back | Nothing opens; the sender's details; the channel again |
| MS.5–MS.6 | Tap the sender line, then the arrow in the details; then Back | The channel again; then the conversation list (no extra step) |
| MS.7–MS.8 | Tap the nameless radio's chip; afterwards the Nodes tab | Its id and "Request user info", no "Remove node"; the list does not name it |
| MS.9 | Right-click a message, tap another, tap a third one's name chip | Three messages are selected, nothing opens |
| MS.10 | 1280 px wide: from a name chip, and from the node list | The arrow shows only when it leads back to the conversation |
| MS.11 | Two messages of my own in a row; the sender lines | The time stands above the messages, once per group: beside the sender's name, on the right above mine; none in a bubble |
| MS.12 | The message field: empty, one line, three, ten | Send is inside it, off while empty; one to three lines high, then it scrolls |
| MS.13 | 180 and 201 bytes typed | The count shows only from 180/200; over the limit the field is red and Send is off |

## 29-relay-restart: the relay is replaced while the app is open (`browser/29-relay-restart.mjs`)

What every relay deployment does. `scripts/start-relay.sh --stop` / `--start` ends and starts the stack's own relay: a new process
with the same state file, so kept channels survive and the stored history (memory only) does not.

| Check | Action | Expected |
|---|---|---|
| RR.1–RR.2 | The relay stops; a message is written | Not connected, the thread stays; the message waits ("Sending...") |
| RR.3–RR.5 | The relay starts again; the app is left alone | It reconnects by itself, the sync ends "Up to date", access is Admin again |
| RR.6–RR.8 | The thread | The waiting message went out, live texts arrive, every text is there exactly once |
| RR.9 | A text sent while the app was closed | Arrives on the next load, next to the saved ones |

## 30-history-recovery: history sync out of order (`browser/30-history-recovery.mjs`)

The cases of the 2026-12-10 code review that need a real relay. The page's WebSocket is wrapped to go offline, to slow a stream
down and to count what the relay sends.

| Check | Action | Expected |
|---|---|---|
| HR.1 | Add a channel while offline, then connect | Its older history arrives, already read |
| HR.2 | Turn "Load history" off while only that channel streams (5,000 texts) | The relay stops sending it; the sync is up to date |
| HR.3 | A DM from a node whose key is unknown, reload, then its NodeInfo | The DM shows (nobody leases it, so it cannot come from the relay) |
| HR.4 | Reconnect while hidden, live texts a minute later, then show the page | Only the text missed while away is streamed; every text is there once |

## 31-release: the Release build (`browser/31-release.mjs`)

Publishes the client in Release from a copy of the tracked files (so never with an operator's git-ignored settings), serves it as
static files on `http://localhost:5080` and goes through the basics. The page refuses any WebSocket that is not to this machine.

| Check | Action | Expected |
|---|---|---|
| RB.1 | Publish | One release stamp, no placeholder, a filled import map |
| RB.2–RB.3 | First visit | Starts, connects, "Up to date" |
| RB.4–RB.5 | A radio's text; a message of its own | Shown; arrives in another browser |
| RB.6–RB.7 | Name chip and Back; the Map tab | The sender's details; the map starts |
| RB.8 | Reload | The same identity and messages |
| RB.9–RB.10 | What was loaded | Every script of ours has the release stamp; nothing missing, no error |

## Not covered yet (manual)

- A real radio: the fake radio speaks the same protocol, but nothing replaces one real device over TLS.
- The real OpenFreeMap tiles and attribution, and a real GPU: the map test stubs the style (a plain background), so roads, labels and tile loading are looked at by hand (`showcase/` draws the real tiles).
- Position sharing with a real fix (headless Chromium has no location; 11-map, 13, 18 and 19 use a DevTools override).
- The operator's default map view (`Map:DefaultLatitude/DefaultLongitude/DefaultZoom`, `map_moved`): the stack's appsettings leave them unset; unit tests (`MapStartViewTests`) cover it.
- "Not connected" under Request position (nothing queued while the relay is down): unit tests only; the run does not take the relay down.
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
| CO.3–CO.6 | Drag by the grip | The card lifts while it moves; dropping it first shows it as primary but saves nothing; Save keeps the order; keys, precision and both position switches travel with each channel (CO.5; CO.5b: the filled pin stays on Hike13, the outline pin on Ridge, none on LongFast); no editor opens |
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
Every other script's tabs are given LongFast (Broadcast Position and requests on) before the app starts (`lib.mjs` `open`, `{ seed: false }` turns it off).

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
| AN.13b | Same reload (within 5 minutes of the Save) | `mesh_last_announce` was saved by the Save and is unchanged: the start did not announce again |
| AN.14–AN.16 | A new browser, first message | Unannounced until the text is sent; then flagged, warning gone, and A lists it |

## 18-position-requests: asking for a position (`browser/18-position-requests.mjs`)

Browser A asks browser B (another origin, so another identity) for its position; both browsers have one private channel
("Req18", precise, 32 bits). B's position is a DevTools fix set when its tab opens (every B boot is a new page load, so its
3-minute reply allowance starts fresh). A's node database is given two nodes with no recorded channel / a removed channel
before the app starts. A fake radio (`Program.cs` `posreq` / `inforeq` with `--await`) asks B on the channel and reads the
reply the way a radio would, subscribed to the relay.

| ID | Check | Expected |
|---|---|---|
| RQ.0 | Setup | A lists B; B's node details have Request position and no position yet |
| RQ.1 | Press Request position | "Requested" at once (recorded by an observer: a fast reply can clear it within a quarter second) |
| RQ.2 | B has requests on and location on | A's message clears and B's coordinates show |
| RQ.2b | A's node card for B | "Position on Req18" (`node-position-channel`) |
| RQ.3 | A second request within 3 minutes | B stays silent (one reply per 3 minutes); after 30 s A shows "No reply yet" as an error |
| RQ.4a | Setup | B's channel has requests off and its location on |
| RQ.4b | A radio asks B on that channel | No reply, no error packet (`no reply`, exit 3) |
| RQ.4 | A asks B again | "No reply yet" and A still has the old position (B's new fix was not sent) |
| RQ.5 | B's requests back on (a fresh page load) | A new request is answered: "No reply yet" clears and the new position replaces the old |
| RQ.6 | A node with no recorded channel | "Not heard on a channel yet" at once, as an error |
| RQ.7 | A node last heard on a channel A no longer has | "Last heard on Removed18, which you've removed" at once |
| RQ.8 | A radio's position request to B (requests on) | B replies on the same channel, addressed to the radio, with `request_id` equal to the request's packet id |
| RQ.8b | That reply | B's fix at the channel's precision (32 bits) |
| RQ.9 | A radio's NodeInfo request to B | B replies with its NodeInfo, addressed to the radio (not broadcast), on the channel it came in on, `request_id` set, B's long name |

## 19-map-channels: map channels, pins, node mini map (`browser/19-map-channels.mjs`)

Browser A with LongFast and a private channel "Hike19" (which broadcasts), a DevTools fix, the map style stubbed (no internet).
Fake radios: CH1 on LongFast and CH2 on Hike19 (both with positions), CH3 with a NodeInfo only.

| ID | Check | Expected |
|---|---|---|
| MX.0 | Map tab opened for the first time, after CH4 reported a position on LongFast **while the browser was closed** | CH4's pin is already there: the node came through the connect stream (the history sync is up to date, no map had been drawn before), the map fetches nothing |
| MX.1 | The map | CH1 and CH2 are on it (every channel is shown by default); CH3 has no position and no pin |
| MX.1b | Pins | Each other node is a `.map-node-pin` with its chip and an age line (clock + now / 5m / 3h / 2d) |
| MX.1c | Connection tab (replaces MX.5d, the map's history error bar, which is gone) | The sync row is not "failed" and has no Retry while history loads fine |
| MX.2–MX.3 | Our own pin | None while location is off; with location on it is the browser's fix at full precision (40.00507, -105.25013), "(you)", although Hike19 (staged to answer requests only) sends 13 bits |
| MX.3a | Same, nothing broadcast yet this visit | Our age line (broadcast icon) is hidden; the popup says "Last broadcast: not yet" |
| MX.3b | Make Hike19 the broadcast channel (Position picker): it broadcasts at once | Our line shows "now" with `bi-broadcast` (title "Last position broadcast", no clock); the popup says "Last broadcast: just now" |
| MX.4 | Location switched off | Our pin is gone |
| MX.5 | Layers → Channels | A checkbox per channel, all checked |
| MX.5b–MX.5c | Channels section | The broadcast mark on Hike19 only, a status per channel, "Show all" disabled while all are checked |
| MX.5e | Channels section | One line per channel: the name, then the pin and cloud icons, no other words |
| MX.5f | Channels section | The channel the admin keeps (LongFast, from 03) has the filled cloud (`bi-cloud-check-fill`, loading) in the accent green; the unstored Hike19 the slashed cloud (`bi-cloud-slash`) in grey |
| MX.6 | Uncheck Hike19 | CH2 leaves the map, CH1 stays; the count follows |
| MX.6b–MX.6c | Saved choice | `mesh_channels` has `ShowOnMap: false` on the unchecked channel only; "Show all" is available |
| MX.7 | Reload | Hike19 is still unchecked and CH2 is still off the map |
| MX.8 | Show all | Both checked, CH2 back, the button disabled again |
| MX.9 | CH2's popup | Names the channel, the position's age and last heard |
| MX.10 | Waypoint editor (new) | A channel dropdown with every channel, the broadcast channel (Hike19) preselected |
| MX.11 | Waypoint editor (edit) | The dropdown is locked to the channel the waypoint was made on |
| MX.12 | Node details of CH1 with LongFast unchecked on the main map | A mini map with CH1 on it, zoom in / out and a distance badge; no error note |
| MX.12b | The same details at 1280 x 700 | The mini map is still 180 px high and the details scroll |
| MX.13 | "Show on map" in CH1's details | The Map tab, centred on CH1 (zoom 14) with its popup open; LongFast is checked again |
| MX.13b | Back | CH1's details again |
| MX.14 | Node details of CH3 (no position) | No mini map, no "Show on map", "No position known" |

## 20-keyboard: the on-screen keyboard on a phone (`browser/20-keyboard.mjs`)

Typing must not scroll the app bar and the thread header away: the keyboard takes the bottom tabs' place (and gives it
back when closed, focused or not) and the content shrinks above the keyboard. Headless Chromium has no on-screen keyboard: it is simulated
by shrinking the viewport while the composer has focus (Android Chrome with `interactive-widget=resizes-content`). iOS
Safari (visual viewport, `--app-vh`) is only checked on a real phone.

| ID | Check | Expected |
|---|---|---|
| KB.1 | Viewport meta | `interactive-widget=resizes-content` |
| KB.2 | Thread open, nothing focused | Bottom tabs shown |
| KB.3 | Touch emulation | `(pointer: coarse)` matches |
| KB.4 | Composer focused, no keyboard yet | Bottom tabs stay |
| KB.4b | Keyboard open | Bottom tabs hidden |
| KB.5 | Keyboard open (viewport 412×480) | Page not scrolled, app bar at the top |
| KB.6 | Keyboard open | Thread header at the same place as before (banners above it stay too) |
| KB.7 | Keyboard open | Composer bottom at the viewport bottom: the content shrank |
| KB.8 | Keyboard closed, composer still focused | Bottom tabs back |
| KB.9 | Shorter screen, a button focused | Bottom tabs stay |
| KB.11 | Chat docked on the map, keyboard open | Chat keeps its place and height; the keyboard covers the map |
| KB.12 | Same, less room than the chat's height | Chat shrinks; composer right above the keyboard |
| KB.13 | Keyboard closed | Tabs and split restored |
| KB.14 | Split screen (shorter before typing), keyboard open then closed | Tabs hidden while it is open, back when closed |
| KB.15 | Rotate (a phone below 600 px wide when sideways) with the keyboard up, then close it | Tabs stay hidden, then come back |
| KB.16 | The window gets shorter while typing, then focus leaves | Tabs back within a second or so |
| KB.10 | Mouse only (no touch), shorter window, composer focused | Bottom tabs stay |

## 21-reconnect: coming back to the app (`browser/21-reconnect.mjs`)

A real screen lock cannot be had headless (check that on a phone), so the page's WebSocket to the relay is wrapped: a link
can go silent, be refused or never finish opening, and the relay's messages can be held back (`holdAfter = n`: n mesh
packets pass, then everything from the relay is held, so a history stream stays running). "Coming back" is the
`visibilitychange` / `online` events the app listens for, or a DevTools freeze.

Changed with history sync: the map no longer loads history of its own, so the old map loading bar and "Loading history"
banner checks (RC.7, RC.7b, RC.7c) now check the one place sync shows (the Connection icon's sync arrows and the Connection tab's
row) and that the Map tab shows nothing extra; RC.9 is new.

| ID | Check | Expected |
|---|---|---|
| RC.0 | Start | Connected |
| RC.1 | A link goes silent without closing (the app has heard nothing for over 30 s, its trust window), then the app comes back | Replaced within seconds (not after the keepalive gives up) |
| RC.2a | The link drops and the relay cannot be reached | Disconnected |
| RC.2 | Retries have backed off to 30 s; reachable again and the app comes back | Connected at once |
| RC.3 | A connect attempt never finishes | Given up; a later one connects |
| RC.4 | Same, and the app comes back while it hangs | The old attempt is abandoned; connected at once |
| RC.5 | Page frozen for 40 s, then thawed | Connected within seconds |
| RC.6 | A fresh load that cannot reach the relay; the network comes back (`online`) | Connected at once |
| RC.7 | The app is away while radios send, then wakes with its stream held mid-way | The Connection icon turns into the sync arrows and says "Loading history"; the sync row says loading |
| RC.7b | Same, on the Map tab | No loading bar and no banner there, and the map stage does not move |
| RC.7c | The stream ends | The row says "Up to date", the sync arrows go, the map never moved |
| RC.8 | The first connect of a load hangs | Connects after the 20 s limit, and a radio's message then arrives (start-up finished and subscribed) |
| RC.9.0 / RC.9.1 | A radio sends two texts and a heartbeat text (70 s later); the app is cut off (Debug packet stream open), three texts and a NodeInfo are sent while it is away; it comes back | Away, then connected again |
| RC.9a | The Debug packet stream (shows every packet the relay streamed, tagged "history") | Holds the three missed texts and the NodeInfo |
| RC.9b | Their order of arrival | Newest first: gap 3, then 2, then 1 |
| RC.9c | The two texts from more than 60 s before the last packet the device heard | Not streamed again; at most eight packets in all (the gap plus the 60 s overlap) |
| RC.9d | The LongFast thread | Every text exactly once (old, heartbeat, missed) |
| RC.9e | The Nodes list | The node announced while away is there |

## 32-send-confirm: sent means the relay has it (`browser/32-send-confirm.mjs`)

Browsers A and B in LongFast. A's WebSocket to the relay is wrapped: "dead" = nothing goes in or out and nothing says so (the
signal died); "deaf" = what the app sends arrives, the answers do not. That the relay never passes a repeated packet to a radio
again is tested in `ReplayEndToEndTests.RadioSafety_*`.

| ID | Check | Expected |
|---|---|---|
| SC.1 | A sends on a good link | "Delivered to mesh" at once; B has it |
| SC.2 | The link dies unnoticed, A sends | The message says "Sending...", not delivered |
| SC.3 | The app is left alone | Within seconds it replaces the link and sends the message; B has it once |
| SC.4 | The relay's answers are lost, A sends | B has the message; A's still says "Sending..." |
| SC.5 | The app is left alone | Sent again and confirmed; A and B have every message exactly once |
| SC.6 | The link dies and the relay cannot be reached, A sends | "Failed to deliver to mesh" after about 30 s |
| SC.7 | The relay can be reached again | The message does not go out by itself |
| SC.8 | Tap the status, Resend | The dialog says it failed; then delivered, B has it once |
| SC.9 | The relay got a message but could never confirm it | Failed; then delivered (its copy in the history, or Resend), once on both sides |

## 33-dm-ack: direct messages are acknowledged (`browser/33-dm-ack.mjs`)

The fake radio sends direct messages that ask for an acknowledgment (`dm ... --await <seconds>`), as radios do, and lists every one
it gets. Not covered: a real radio stopping its retries (check by hand).

| ID | Check | Expected |
|---|---|---|
| DA.1 | A radio sends A a direct message | Exactly one acknowledgment: no error, the message's id, hop limit 2 |
| DA.2 | A's thread | Shows the message |
| DA.3 | The relay keeps the conversation; A is closed, the radio sends another, A opens | A shows it; no acknowledgment (it came from history) |

## 23-send-pulse: the light in the Connection icon (`browser/23-send-pulse.mjs`)

Light runs through the icon for each mesh packet: up for one the browser sent, down for a live one that came in
(`IMqttService.OnActivity`, `relayMessenger.connLight` in `ui.js`, drawn by `Shared/ConnLight`); nothing shows when idle. Relay
requests, their answers and streamed history light nothing (unit-tested, `MqttService_RelayTests`). While history streams the
sync arrows (`.conn-sync`) replace the WiFi icon (21-reconnect, 25-history-sync). A recorder in the page notes each run as it
starts. How it looks (smooth glow, no hard edges) is for the eye.

| ID | Check | Expected |
|---|---|---|
| SP.1 | Send a message (phone) | Light runs up through the icon in the bottom tabs |
| SP.1b | Look at it | Drawn exactly over the WiFi symbol; the icon centred in its tab and level with the others; `aria-hidden` |
| SP.1c | A radio sends a text | Light runs down, none up |
| SP.1d | 40 packets from a radio within a few seconds | A run is never cut short: the next starts after it ended |
| SP.2 | A few seconds later | Nothing shows, no animation left |
| SP.2c | Received, stopped at four moments | The arcs light from the top down, then only the dot stays lit |
| SP.2d | Sent, stopped at four moments | The arcs light from the dot up, then the glow lifts off the top |
| SP.2e | Both with the sync arrows showing (class set by the script) | The light rests in, or rises out of, their empty middle; no arcs, no dot |
| SP.2f | Another received packet while the dot is lit | The dot stays lit |
| SP.2g | Reduced motion | Nothing moves: the lit dot shows and fades |
| SP.2b | Hide the bottom tabs and show them again (what the on-screen keyboard does) | Nothing lights |
| SP.3 | Send another | The light runs again |
| SP.4 | Same at 1000 px | In the tablet rail, inside the rail |
| SP.5 | Same at 1400 px | In the desktop sidebar, clear of the label |
| SP.7 | Location granted, tap the Off location pin (sharing starts, first fix broadcast) | A soft glow (`.loc-pulse`, animation `loc-pulse`) runs out of the app bar's location pin |
| SP.8 | Inspect it | No border (not a ring): a green box-shadow from `rgba(75,224,75,.35)` spreading 12 px to transparent; `aria-hidden` |
| SP.9 | Wait | It runs once (~1.2 s) and is gone |
| SP.10 | Send a text message | The light runs up, the location pin does not glow |
| SP.11 | Sharing off, 1400 px, Settings → Position → Send now | The sidebar's location pin glows |

## 24-tablet-layout: small tablets in portrait get the sidebar (`browser/24-tablet-layout.mjs`)

From 600 px wide, in portrait or landscape (small tablets, unfolded foldables, phones turned sideways such as a Samsung A36 at about 750 px), the app uses the sidebar layout, as from 768 px, with a
slim rail (tighter, and scrolling if needed, on a short screen); phones below 600 px wide keep the top bar and bottom tabs.

| ID | Check | Expected |
|---|---|---|
| TL.1 | 640x960 portrait | The sidebar; no top bar, no bottom tabs |
| TL.2 | Same | The rail is 56 px wide; every button in it (tabs, location, profile) is at least 48x48 px |
| TL.2b | Same | No sidebar button |
| TL.3 | A saved `nav_sidebar` "expanded", reloaded | Still the 56 px rail |
| TL.4 | Map, chat docked | The chat left of the map, about 45% of the width, both full height; the map at least 250 px |
| TL.4b | Same | The map toolbar's buttons are 40 px round icons, all inside the toolbar (it follows the map's own width, a container query, not the screen's) |
| TL.5 | 599x900 portrait | Top bar and bottom tabs, no sidebar |
| TL.6 | 667x375 landscape | The slim 56 px rail, no top bar or tabs |
| TL.6a | 751x351 landscape (Samsung A36) | The slim rail at full height, every button reachable |
| TL.6c | 568x320 landscape | Below 600 px: top bar and bottom tabs, no sidebar |
| TL.6b | 852x393 landscape | The sidebar (a rail, as from 600 px) |
| TL.7 | 768x1024 portrait | The sidebar with the 72 px rail |

## 34-name-change: a new name reaches the people you talk to (`browser/34-name-change.mjs`)

Browsers A and B share a stored private channel, which is nobody's primary. B changes its names in Settings → User each time.

| Check | What | Expected |
|---|---|---|
| NC.1 | Both online with the same primary channel | A sees B's new name |
| NC.2 | A is closed while B renames itself and writes; A opens again and reads the message from history | A sees the new name (the announce on the unstored primary is gone for A) |
| NC.3 | B's primary is a channel A does not have | A sees the new name with B's next message |

## 35-map-crowded: crowded nodes on the map (`browser/35-map-crowded.mjs`)

Fourteen radios about 100 m apart and three more on one spot 5 km away. Writes `run/map-crowded.png`, `map-opened.png`, `map-stack.png`.

| Check | What | Expected |
|---|---|---|
| CL.1-CL.2 | The first view, fitted to every node | The fourteen are one blue bubble with the number 14, without pins of their own |
| CL.3 | Tap the bubble (again if it is still one) | The map zooms in and the fourteen are pins |
| CL.4 | The three on one spot | One pin with a 3 on it |
| CL.5-CL.6 | Tap it, then a node in the list | "Nodes at this location (3)" with their names; that node's details |

## 36-position-when: when our position is broadcast (`browser/36-position-when.mjs`)

A shares its location (interval 5 min, smart position 100 m / 5 s) on When36; B is on the same channels and receives it.

| Check | What | Expected |
|---|---|---|
| PW.1 | First open, never broadcast there | The position goes out |
| PW.2-PW.3 | Reload; return to the app, not moved | Nothing is sent |
| PW.4 | Move 222 m | Sent (smart position) |
| PW.5 | Save "Precise location" in the channel's editor | B has the precise position within seconds |
| PW.6 | Broadcast on the other channel instead, Save | Sent there at once, at its precision |
| PW.7 | A precision saved but not sent before closing; open again | Sent, although the interval is not over |

## 37-notifications: web notifications (`browser/37-notifications.mjs`)

Real notifications in headless Chromium: the permission is the browser's (`Browser.grantPermissions` / `setPermission`), `showNotification` and `getNotifications()` are real. The init script stubs only what the page is told: `Notification.requestPermission` waits for the script's answer (the "asking" state), `Notification.permission` follows it, `np.none` removes `Notification`, `np.noWorker` hides the service worker registration, and `visibilityState` is stubbed (hidden) with a dispatched `visibilitychange`. A tap is a `NotificationEvent('notificationclick')` dispatched in the service worker's DevTools target (a script-dispatched event is untrusted, so `waitUntil`, `focus()` and `openWindow()` throw inside it; the check is the page's reaction and the notification being gone). Admin identity, two channels (one with Notify off).

| ID | Check | Expected |
|---|---|---|
| NT.1a | Never tried | Switch off and grey, the "browser will ask" note, grey crossed-out bell with the "Open notification settings." label, summary "Off", the browser not asked on load |
| NT.1b | Asking (the question pending) | Switch on and yellow, "Waiting for your browser's permission…", yellow hollow bell |
| NT.1c, 1c2 | Allowed | Switch on, green, "On: you'll be notified…", green filled bell, footer; saved as `notify_prefs` `{Enabled: true, ShowText: true}` |
| NT.1d | Question closed | Switch off and red, "The question was closed…", red crossed-out bell |
| NT.1e | Refused (denied after a request) | Off and red, the blocked note, `notify-steps` (the Computer steps), summary "Blocked by the browser" |
| NT.1f | Was on, now blocked (`setPermission` denied, page shown again) | On and red, "Your browser now blocks…", steps, red filled bell |
| NT.1g | Was on, now back to `default` | On and red, "Your browser no longer allows…", no steps, summary "Needs permission again" |
| NT.1h | Showing fails (no service worker) | Off and red, "Couldn't show a notification: <reason>", red crossed-out bell, `Enabled` not saved |
| NT.2 | Retry from blocked (question pending again) | The steps stay, the footer does not move, the note keeps its height |
| NT.3 | The test notification | One, tag `relay-test`, "Relay Messenger" / "Notifications are on. You'll get them while the app is running.", shown with the page in front |
| NT.4 | A browser without `Notification` | Switch disabled, `notify-unavailable` says so, grey crossed-out bell, "Not available here" |
| NT.5, 5b, 5c | Reload with it on; the bell; the sidebar bell | Still on and green and the browser was not asked; the bell opens Settings with the Notifications group open; `side-notify` has the label and colour |
| NT.6 | A live channel text while hidden | One notification: tag = conversation id, channel name as title, `Sender: text` as body, `icon-192.png`, `renotify`, `data.conversation`, no badge |
| NT.7 | The next text | Replaces it: still one, new body |
| NT.8 | A text while the page is in front | No notification |
| NT.9 | History streamed (slowly, the relay stores the channel) while the page is hidden | Arrives, notifies nothing |
| NT.10 | A message of our own sent while hidden | No notification (also not for its copy from the relay) |
| NT.11 | "Show message text" off (saved at once) | Body "New message from <sender>" only |
| NT.12 | A channel with Notify off, then one with it on | Only the second notifies |
| NT.13 | A direct message while hidden | Its own tag (`d:`), the sender as title, the text as body |
| NT.14 | Hidden with the thread open, then shown | The notification stays while hidden and closes when the page is back on that thread |
| NT.15 | Shown on another tab; then the thread opened | It stays; opening the thread clears it |
| NT.16 | A tap (dispatched `notificationclick`) from another tab | Conversations opens that thread; the notification is gone |
| NT.17 | Switch off | Every notification closed, `Enabled` false saved, grey bell |
| NT.18, 18b, 18c | Channel editor | Notify switch off for the channel left off, on for an old record; with the device switch off the amber hint (text and link) shows and the link opens the Notifications group |
| NT.19 | Settings order | Node: User, Security, Channels; Device: Position, Notifications, Node database; no History accordion |
| NT.20 | Connection | `history-section` ("History") sits between "Set up a radio" and Admin |

Not covered here: the 5-minute age guard (unit tests), real taps from the OS tray, `openWindow` with no window (`#open=`; the unit tests cover `OpenLink`), phones (Android installed app, iPhone Home Screen app: the user's to check).
