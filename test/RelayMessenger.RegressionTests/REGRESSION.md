# Regression checklist

The history was squashed on 2026-12-21 into v0.1 and v0.2, so this page names no older versions.

The end-to-end regression run: the real relay, Relay Services, the store, the real web client in headless Chromium, and fake Meshtastic
radios on the relay's radio port. It covers what unit tests cannot: two browsers with their own identities, the relay's identity
check, what an admin approves, history sync after a reload, and radio traffic arriving in any order.

## The stack

Each group of scripts runs on its own stack (`scripts/start-stack.sh`): the MQTT relay (`RelayMessenger.Server.RelayBroker`, Development:
radio login, web identity proof, a port and the run's key for Relay Services, no state), the store (`RelayMessenger.Server.Store`, which
holds the stored packets), Relay Services (`RelayMessenger.Server.Services`, Development: the run's admin key as `Access:AdminKeys`,
state in `run/state/`: `approvals.json`, `subscriptions.json`; no key of any message is on a server, so no file holds one), a fake
push service (`fakepush`, records Web Push POSTs in `run/fakepush.jsonl`; push endpoints are allowed through
`Push:ExtraEndpointOrigins`), the client host and Chromium.

There are two kinds of stack:

| Kind | Started by | On `msh/`, what a web app sends | Scripts |
|---|---|---|---|
| relay alone (the default) | `start-stack.sh` | passes; nobody approves anything | every script without `-registered` in its name |
| registered: the relay asks Relay Services (`RelayServices:AsksForApproval`) | `start-stack.sh --registered` | passes only for a channel or conversation an admin approved for Broadcast | `NN-registered-*.mjs` |

On both, what radios send passes, and history and notifications need an admin's approval, one by one, for a channel or a
conversation. `run-all.sh` runs the registered scripts as one group on one registered stack, and approves Broadcast in LongFast there
with the tool before the setup scripts 01 to 03.

History is REST on Services; the tool's web session carries live traffic and Direct channels. Push is checked with a stubbed
subscription (`pushsub`): headless Chromium cannot subscribe. The tool also makes the ids and certificates the web app makes
(`ChannelSigner.cs` and `DirectChannelKeys.cs` are linked in). A channel has two sides: `dc:{channel id}` (Direct) and
`ch:{hash}:{public signing key}:{name}` (on the air); `convid <name>:<psk>` prints both. A message conversation is `dm:{keyLo}:{keyHi}`,
the two identity public keys. `webask`, `webanswer` and `webstatus` ask for, answer and read an approval; `webstream` pages one side of
a channel or a conversation as a member (`--noproof` sends no certificate); `weblisten` and `websay` hold a Direct channel.
From when somebody is served a channel is in a stamp that the server signs (`docs/history-link-plan.md`). So `webstream` syncs first, as an app
does, and with a key file it keeps its stamps beside it (`admin.key.stamps`): from its first call on an identity is served what
comes. `--stamp` shows another one instead. `weblink <name>:<psk>` makes a history link as a member's app does and prints its stamp.
`webusage <keyA> <keyB> --keyfile run/admin.key [--seconds S [--buckets N]]` reads the admin's storage numbers (`GET /history/admin`)
for the DM of two keys: the packets in its key-pair bucket and in its node-pair bucket, once or as a watch
(`peak keys K nodes N, last keys K nodes N`).
Ports per group n (from the seventh on as if one more: browsers refuse port 5060): relay 5000+10(n-1) and 5002+10(n-1), radio 1883+10(n-1), Services 5100+10(n-1), store 5200+10(n-1), fake push 5199+10(n-1),
DevTools 9333+10(n-1).

Run it before a commit that touches identity, the relay, approvals, history, the node database or saved preferences, and after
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
| ID.4b | Settings → Security → Copy private key, without Show | The clipboard holds the key; the page still hides it |
| ID.5 | Paste key warning | Says the node number comes from the key |
| ID.5b | Paste key field | Not `type=password` (no browser "save password" prompt), `autocomplete=off`, masked by CSS |
| ID.6–ID.7 | Paste the run's admin private key | Public key = admin key, node = `crc32(admin key)` |
| ID.8 | Saved form after the paste | Still the three fields; names kept |
| ID.9 | Server access | Reconnects as **Admin** of Relay Services |

## 02-approvals: asking, answering, the server's file, Regenerate (`browser/02-approvals.mjs`)

Browser A (admin) and browser B (`http://127.0.0.1:5001/`, another origin, so its own identity, with a stubbed push). History
and notifications are asked for and answered for a conversation, here LongFast. It leaves what later scripts build on: A the
admin, LongFast's history approved, its notifications not (taken back), and B with an identity of its own that was in LongFast
while its history was approved, so it has joined it.

| ID | Check | Expected |
|---|---|---|
| AP.1 | B's node | `crc32(B's key)` |
| AP.2 | Connection → Approvals | A is an admin, B is not |
| AP.3 | B's LongFast header | The settings pill carries a slashed grey cloud, "History: not stored" |
| AP.4 | The settings page | "Needs the admin's approval": History "Not stored on the server." with "Ask the admin" and the public default key warning; Notifications "Not asked for yet." with "Ask the admin" |
| AP.4b | The Broadcast row | Nothing to ask: a relay alone needs no approval, and on the registered stack `run-all.sh` has LongFast approved in advance (54 tests the request) |
| AP.5 | B asks for history (the row, then its confirm step) | Waiting for the admin |
| AP.6 | B asks for notifications too | Both rows say they wait; history's request can be cancelled |
| AP.7 | Connection → Approvals, "You asked for" | Both, waiting |
| AP.8–AP.8b | A's list of requests | Both, with B's name, node and key fingerprint and the warning that the default key lets anyone join; the header says "Admin · 2 requests waiting" |
| AP.9 | A approves history, denies notifications | History under Approved ("By you"), notifications under "Not approved", none waiting |
| AP.10 | `run/state/approvals.json` | Both answers, the no too, each naming both sides of LongFast (`dc:` and `ch:` ids) and the admin's node |
| AP.11 | The same file | Only `what`, `conversations`, `approved`, `by`, `at`, `number`, `peerNodes`: no channel key, nothing of who asked |
| AP.12 | B's LongFast header | The cloud is filled and green: "History: stored" |
| AP.13 | B's settings page | History "Kept on the server for its members.", no switch and no End; notifications "Not approved by the admin." with "Ask again" |
| AP.14–AP.15 | B asks again; A approves | Waiting; then B has its own switch, on, and the file says approved |
| AP.16 | A takes notifications back | Asked first ("Take back notifications for LongFast?"); gone from Approved, written down as a no |
| AP.17 | B | The switch is gone, the row says no; history is untouched |
| AP.18 | Regenerate warning | Says B becomes a new node and loses approval or admin access tied to the old key |
| AP.19 | After Regenerate | New key and node; node = `crc32(new key)` |
| AP.20 | B | Not an admin |
| AP.21 | The new identity's LongFast | Stored and loaded at once: an approval is the channel's. It has joined it |

## 03-radio: fake radios and firmware 2.8 renumbering (`browser/03-radio.mjs`)

Fake radios publish on `127.0.0.1:1883` with the device login. `canon` = the key's `crc32` number; `5eed00xx` = an
old, pre-2.8 number of the same radio. LongFast's history is approved first and A has joined it, so `04-reload.mjs` can have the
history stream bring this traffic back (newest first: a DM can arrive before its sender's NodeInfo). The checks here read live
traffic.

| ID | Check | Expected |
|---|---|---|
| RA.1 | The admin's request for LongFast's history (approved at once; 02 left it approved) | Its settings page says "Kept on the server for its members." and A's header cloud is green: A has joined, so what follows is stored for it |
| RA.2 | Radio channel text | Shows in LongFast |
| RA.3 | NodeInfo from an old number | Shown as a node |
| RA.4 | Then NodeInfo from `crc32(key)` with the same key | Only the crc32 number is shown |
| RA.5 | crc32 number first, then the old number | The old number is ignored |
| RA.6 | Old number holding another key; a third key's NodeInfo arrives under it | It keeps its own key and name |
| RA.7–RA.8 | A opens a DM with an old number and asks for its history (the DM's settings page) | Approved at once, as the admin's own |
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
| RL.2b | LongFast's card in the list | Marked as having its history stored (the cloud) |
| RL.3 | Nodes after the old NodeInfos are handled again | Old numbers stay hidden |
| RL.4 | The number holding another key | Still shown |
| RL.5 | The DM thread again | Still decrypts |
| RL.6 | 300 radios announce themselves while the browser is closed; the next load's `fetch` is wrapped so every history page after the first (200 packets) gets no answer, as on a dying link | The row says loading, some but not all of the 300 nodes are shown; the tab is then closed |
| RL.7 | The next load, unwrapped | The stream resumes and the row ends on "Up to date" |
| RL.8 | The Nodes list | All 300 nodes, none lost (the node database is saved with the hole tops, §6 Persistence) |
| RL.9 | Saved state after the sync | `history_sync` has no hole left and `node_db` holds all 300 |

## 05-preferences: saved preferences (`browser/05-preferences.mjs`)

| ID | Check | Expected |
|---|---|---|
| PR.1 | A saved `location_sharing` preference | Loads as saved (20 min, 250 m, 60 s) |
| PR.1b | A saved channel list that does not say how its channels send (no `Mode`) | Dropped, not migrated: the app starts with "Default" on Direct |
| PR.2 | Map with a removed old key (`map_layers_hidden`) in storage | Map and layers panel work |
| PR.3 | That old key | Ignored, not migrated |
| PR.4 | Nodes tab | The search bar has no database menu |
| PR.5 | Settings | A Node database group with Clean and Reset |
| PR.6 | Settings, bottom | The version, the GitHub link and the credits |
| PR.7 | Connection tab | None of them there any more |
| PR.8 | First visit to Settings | Every accordion collapsed |
| PR.9 | Header profile button | Settings with only User expanded |
| PR.10 | Tap the active Settings tab | Every accordion collapsed again |
| PR.10b | First visit to Connection | Two sections, Relay Broker and Relay Services, each opening with its Connection details group; Connection details, Set up a radio, Connection details, Approvals, History and Notifications are collapsed groups (the state is inside, out of sight); the packet stream is a card that is its switch; no Debug section |
| PR.10e | The two Connection details rows, collapsed | Broker: Wi-Fi icon, Services: diagram-3 icon, each on a green circle (`conn-ic-ok`); summary "Connected", no address |
| PR.10f | Open both Connection details | Each starts with its state: network icon, "Connected", Reconnect |
| PR.10c | Open Connection details and Set up a radio, switch to Map and back | Both still open |
| PR.10d | Tap the active Connection tab | Every group collapsed again, on screen (Settings' groups untouched) |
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
| TB.13–TB.13b | A tab opened with a channel invite (`#channel=`) while another tab is the node | Runs the app and joins, asking nothing: the thread of "Tab06" is open; the old tab waits |
| TB.10–TB.11 | Plain http on the machine's network address (`INSECURE_URL` to override) | The app runs with a persistent warning: "Not secure (HTTP): use one tab only", and to use HTTPS |

## 07-location: location sharing is opt-in (`browser/07-location.mjs`)

Browser A, with its location preference and prompt dismissal cleared. Permissions and the position are set through
DevTools (`Browser.grantPermissions` / `setPermission`, `Emulation.setGeolocationOverride`); a real permission
prompt cannot be answered in headless Chromium, so the "prompt" state is covered by unit tests. The one channel is on
Broadcast, where a channel can both share the position and answer requests for it.

| ID | Check | Expected |
|---|---|---|
| LO.1 | New user, no channel shares a position | Grey crossed-out pin; a thin green bar "You can share your location on the map. Settings" |
| LO.1b | Its X; open the app again; then a channel that answers requests | Gone, and stays away; the red bar shows |
| LO.2a-LO.2c | New user, a channel answers requests / shares the position / shares it precisely | Red pin: hollow / filled / with a crosshair; red bar "You're not sharing your location."; nothing is switched on |
| LO.2d | The bar | At most 40 px high, right under the header, an arrow under the pin |
| LO.3-LO.3b | Its X; open the app again | Bar and arrow gone, nothing opens; then it is back |
| LO.4 | Tap the bar elsewhere | Settings → Position: the switch is off and red, its note says to turn it on |
| LO.4d | Settings → Position | Share my location is listed before the "Where your position goes" row |
| LO.5 | Tap the pin (the browser allows location) | Opens the same settings, starts nothing |
| LO.6 | Switch on | Switch on and green, saved; pin green with the crosshair; no bar |
| LO.7a-LO.7c | Location works; an approximate position shared / requests only / no channel shares it | Green pin: filled / hollow / hollow (not an error) |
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
| MC.5 | Open a channel in it | The thread opens inside the chat; the map stays |
| MC.6 | Switch to Conversations | The same thread is open there |
| MC.16 | Type in the thread on the Conversations tab, switch to the Map (docked), type more, switch back | The draft is in the docked chat's field, and the longer one back on the tab |
| MC.7 | Back in the chat | Returns to the list |
| MC.8 | Tap the active Map tab | The open thread closes |
| MC.9 | 1280 px wide | The chat is left of the map (340–440 px), still one pane at a time |
| MC.11 | Reload | Still docked |
| MC.12 | Chat button again | Chat gone, saved off |
| MC.13 | iOS user agent, saved "docked" | No button, nothing docked, no mark |
| MC.14 | (removed) | The "Loading history" banner is gone (history streams in the background; progress is the Connection icon's sync arrows and the Connection tab's sync row), so there is nothing to overlay; the number is not reused |
| MC.15 | 1700 px wide, Conversations | The page fills the content width (no empty side bands) |

## 09-invite: channel links (`browser/09-invite.mjs`)

Browser A shares its channels from their thread headers: "Invite09" (its own AES-256 key, number 1, on Broadcast), and channels
without a number for the other cases. Browser B (its own origin) has another channel with number 1 and opens the links. The QR
code is checked for being drawn for the link, not decoded.

| ID | Check | Expected |
|---|---|---|
| IN.1 | Share dialog | The link is `<origin>/#channel=...` (fragment, no query); a channel with its own key gets the red danger note ("contain the channel's key") |
| IN.2 | Share dialog | The link is not a text box: the whole link is one Copy button |
| IN.2b | Link and QR code | Carry `&number=` when the channel has a number, else none |
| IN.2c | Below them | A Meshtastic link for a radio (`https://meshtastic.org/e/?add=true#…`) with the name and key, and a Copy button |
| IN.2d | A channel that shares no position | "This link does not share a position" |
| IN.4 | B opens the link | Joins and opens the thread, asking nothing first |
| IN.4b | The popup after it, for a user with the made-up name | Asks for a name, and nothing else: this link proposes nothing |
| IN.6 | B's channels | Name, key and number as the link says, Direct, after the others; the channel that already had number 1 keeps it |
| IN.5 | B's address bar | The invite is gone from it |
| IN.6b | Back | The conversation list, not the invite and not out of the app |
| IN.7–IN.7b | A sends on Broadcast, then switches to Direct and sends | B reads both, marked Broadcast and Direct |
| IN.8 | B opens the same link again | The thread opens, nothing changes |
| IN.17 | A link with the same name and another key | "Replace "Invite09"?", "Invite09 is on this device with another key.", and that Replace removes the channel with its messages here |
| IN.17b | Cancel | Nothing changes |
| IN.17c | Replace | The link's channel takes its place, without the old messages |
| IN.9 | A damaged link | "Can't read this invite" |
| IN.18 | "Join link" with a link of a channel without a number | Joined without one, no question |
| IN.10–IN.10b | A Meshtastic link that adds (`add=true`); one for LongFast, already there | Joined without a number; LongFast just opens |
| IN.14 | A Meshtastic set of two channels | Both joined without a question, numbers 0 and 1 |
| IN.14b–IN.14c | A set where one name is here with another key; Cancel | A dialog listing both; neither is joined |
| IN.16 | A link reaches the app while it is open (only the fragment changes) | Joined without a reload, the link and its key out of the address |
| IN.19–IN.19b | A link with `notify=1`; Done | Joined, then the popup "You joined Note09" with a switch for notifications, off, that says an admin has to approve them; Done leaves them off |
| IN.11 | Share dialog of a channel that shares a position (16 bits) | "Includes position sharing: ±… m/km" |
| IN.12–IN.12b | B opens that link; Done | Joined, then the popup with a switch for the location, off: "Members see your position to ±… on the map."; nothing shared or answered, the link's precision kept |
| IN.12c | The browser refuses the location; the switch turned on twice | Asked each time; off again each time, with the reason and how to allow it; the channel shares nothing |
| IN.12f | The name field, for a user with the made-up name | Saved, with a short name made from it |
| IN.12d–IN.12e | Allowed, turned on; turned off | On, the channel shares the position; off, nothing is shared and the location is off again |
| IN.12g | A name of 24 Cyrillic letters (47 bytes), and Done straight away; then a shorter one | The popup stays with the reason and the name is as it was; the shorter one is saved and the popup closes |
| IN.15–IN.15b | The channel's settings, switch on and Save with location off; Skip | "Turn on location?" over the thread; the pin stays as it was (grey, crossed out) and the bar green, with the question open and after Skip |
| IN.15c–IN.15d | Enable, refused; Enable, allowed | One attempt, then the thread: pin red and the bar says the browser blocks it; pin green, no bar |
| IN.15e–IN.15f | Turn sharing on in another channel while location works; then with location switched off | Nothing asked; asked, over the channel's thread |

## 10-radio-setup: Connection → "Set up a radio" (`browser/10-radio-setup.mjs`)

Browser A. The stack runs Development, which sets `MqttSettings:DeviceServer`, so the two-way choice shows.

| ID | Check | Expected |
|---|---|---|
| RS.1 | The "Set up a radio" group, opened | One card that starts "Settings → Module → MQTT"; no separate "Both" card |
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
| MP.19–MP.23 | Waypoints | Right-click opens the new-waypoint editor at that place, with LongFast (the channel that shares our position) ticked under "Send to"; Send shows the waypoint; its popup says who made it and "In: LongFast" and has Edit; Edit opens the editor; a touch long press opens it too |
| MP.24–MP.26 | KML | An imported KML (file chooser) and the packaged layer add `rm-…` GeoJSON/image sources and layers; the packaged layer starts off and not downloaded (no `Map:DefaultLayers` in Development) until it is turned on |
| MP.27–MP.32 | Overlays | The precision circles are on at first (MP.27, MP.28: were off before), neighbour links and the heatmap off; links and heatmap add their layers; the draw order holds; switching the circles off removes theirs |
| MP.33–MP.36 | Light/dark (`prefers-color-scheme`) | The style is swapped and every custom layer and chip is back; controls stay dark; back to light likewise |
| MP.37–MP.38 | Leave and return | The map and its chips are kept; MapLibre was requested once |
| MP.39 | Network | Only the stubbed style URLs were asked of the tile host; no other outside request |
| MP.40–MP.41 | Light/dark button | The toolbar button forces the other style, redraws our layers and is remembered (`map_theme`); tapping again returns to the system look and clears it |

## 13-position-channel: share and request switches per channel (`browser/13-position-channel.mjs`)

The pill's label is the position wording, then how the user sends ("Direct" / "Broadcast"), then the history cloud's and the
bell's; the checks accept any of the latter.

Browser A with two saved channels on Broadcast (LongFast on the default key, number 0; "Hike13" with its own key, number 1,
remembered 17 bits) and browser B (another origin) on the same channels, which reads what A sent from its saved node database.
A's location is set through DevTools. Rounding is computed in the script as firmware does (`lat_i & (UINT32_MAX << (32 -
bits))` plus half a step). Each channel has "Share my position" (`position-enabled`; one channel at most) and, where the user
sends on Broadcast, "Enable Position Requests" (`position-requests`; locked on while sharing). Pins: filled
`channel-position-pin` = shares it, outline `channel-requests-pin` = answers requests only, none = both off (the thread header:
`channel-off-pin`, crossed out).

| ID | Check | Expected |
|---|---|---|
| PC.1 | Thread header, the sharing channel | One settings pill (cloud, mode, location pin, bell, gear), pin filled in the accent green, "Channel and location settings · shares your position here · Broadcast · …"; no other location button |
| PC.2 | A channel with both switches off | The grey crossed-out pin, "… · does not share your position here · …" |
| PC.3 | Pill size | About 139 px wide (134–144), as tall as Share, inside the header at 412 and 320 px without wrapping; the title keeps room |
| PC.9 | The channel on the default key | Precision capped at 15: Precise disabled with "Not available on a channel that is not securely encrypted"; slider max 15 |
| PC.3b | Tap the pill | The channel's settings at the top; name, number, key, then Position |
| PC.9b–PC.9c | Name and key | Cannot be changed; the key is no password field, hidden and masked until Show |
| PC.9d | Copy key, without Show | The clipboard holds the key; the page still hides it |
| PC.4a | Both switches off | The precise switch and slider are hidden |
| PC.4b | Both switches off | "Enable Position Requests" is off and can be changed |
| PC.4d | Requests on alone (a draft) | The precision controls show, no note about moving, nothing saved |
| PC.4e | Requests off again | The precision controls are hidden |
| PC.4c | "Share my position" on | Requests turn on and are locked on ("On while this channel shares your position") |
| PC.4–PC.5 | Own-key channel | Precise available, slider 10 to 19, showing the remembered precision and its radius |
| PC.6 | Sharing on | A draft: nothing saved, Save turns on; note `Saving moves it here from "LongFast". "LongFast" keeps answering requests.` |
| PC.7 | Title bar | Share, Save, Remove in that order; Save disabled until something changes |
| PC.8 | Slider | Radius label follows; still unsaved |
| PC.10b | Back with unsaved changes | "Discard changes?"; Keep editing stays |
| PC.10c | Save | Sharing moves to Hike13 (requests on there); LongFast stops sharing but keeps answering requests; each keeps its precision; the page closes |
| PC.10h | Right after, location off | "Turn on location?" for Hike13 |
| PC.10c2 | LongFast's thread header after that | The green outline pin, "… · answers position requests here · …" |
| PC.10c3 | Hike13's thread header | The filled pin |
| PC.10c4 | Hike13 at full precision | The filled pin with a crosshair, as large as the gear; "shares your precise position here" |
| PC.10d | Another tab with unsaved changes | Asks too; Discard goes to the tab and nothing is saved |
| PC.10g, PC.10 | The new channel's page, with "LongFast" typed as name | A live count reads "8/11", the field takes at most 11 characters; Add refuses the taken name |
| PC.11 | Settings → Channels | A filled pin on the sharing channel only |
| PC.12 | Settings → Position | The row "Where your position goes": "LongFast · shared · approximate ±2.9 km" |
| PC.13 | Picker | Titled "Where your position goes", channels + None |
| PC.14 | Picking another channel | Saves it, keeps each precision, LongFast keeps requests on; the notice says `Your position now goes to "Hike13" instead of "LongFast". "LongFast" keeps answering requests.` and how it goes out |
| PC.14b | Picker | No map note: the map shows every channel |
| PC.16 | None | Nothing goes out by itself, both channels keep their requests on, the notice says so |
| PC.16b | "Change precision…" | Offered only on the sharing channel (none now) |
| PC.16c | Both switches off on every channel | The row says "No channel shares your position" |
| PC.17 | "Change precision…" | Opens that channel's settings with the Position section focused |
| PC.18–PC.19 | Send now | B sees A's position on the sharing channel only, 13 bits, rounded and centred like firmware |
| PC.20 | Switch channel, send | Goes out on the new channel at its remembered 17 bits |
| PC.21 | No sharing channel, send | Nothing is sent (B still has the old position) |
| PC.21b | A sends Direct in Hike13, shares there, Send now (a radio listens) | B gets the position; the radio hears nothing from A |
| PC.21c | Hike13's settings then | No "Enable Position Requests"; sharing says "With this channel's members, by itself" |
| PC.22 | A requests-only channel on Broadcast | Its thread header shows the outline pin and says it answers requests here |
| PC.23 | Settings → Channels | The outline pin on that channel, no filled pin anywhere |
| PC.24 | Location on, requests on, no sharing channel | Settings → Position says "Answering requests only" (`position-answering-only`) and lists "LongFast · answering requests · approximate ±2.9 km" |
| PC.25 | Send now there | Nothing is sent; "Your position goes out on no channel by itself" |

## Saved messages: `12-saved-messages.mjs` (SM)

Chat is kept in the browser (IndexedDB, newest 5,000 per conversation) and can be deleted as in the Meshtastic Android app.
History is synced, not fetched (`docs/history-sync-plan.md`): a busy conversation keeps up to 50,000 texts in memory while
the device saves them, and scrolling to the top of a reloaded thread streams the older ones back. B has a channel whose history
nobody approved, so what it shows after a reload comes from its own storage; A (admin) approves LongFast's history and checks
the merge with the server's. A device gets what is stored since it was first in the channel, so A shows up
there before the radios talk. Both channels are on Broadcast. Long press is a touch gesture handled in `gestures.js`; the script
uses right-click (`contextmenu`), which selects the same way.

| ID | Check | Expected |
|---|---|---|
| SM.0 | Setup | Channel text and my message show in the thread |
| SM.1–SM.4 | Reload | The channel card shows its last message at once; the DM thread is back and still unread; a thread I had read is still read; the thread holds both messages once |
| SM.5–SM.7 | Unconfirmed | A message still queued when the page closed comes back as "Unconfirmed" and does not go out by itself; its status dialog says that the relay may have it or not, and offers Resend; Resend sends that one and no other |
| SM.8–SM.11 | Delete messages | Right-click selects ("1 selected", Delete); "Delete message?"; the message is gone and stays gone after a reload |
| SM.12–SM.16 | Delete conversations | Right-click selects a card, a tap adds one, Cancel leaves; "Delete conversation?"; the DM thread leaves the list, a channel is emptied but stays; both after a reload |
| SM.17–SM.21 | Delete all | New traffic after a deletion shows; Settings → Device has "Delete all saved messages" with a confirm; every thread is empty, DM threads gone, the storage empty, also after a reload |
| SM.22–SM.23 | Cap | A thread of 5,020 saved messages opens with its newest 40 drawn; the storage is cut to the newest 5,000 (`MessageArchive.MaxPerConversation`) |
| SM.24–SM.28 | The server's history | A has LongFast's history approved, then is away while a radio says two texts: they come from the server. A reload shows the saved LongFast thread at once; the server's history adds no duplicates; after deleting the conversation, opening the thread (which fetches nothing) brings nothing back; only newer traffic remains after a reload |
| SM.29–SM.32 | Busy conversation (new in the history sync) | A (admin) has a new private channel's history approved; 600 texts arrive while A is closed (then a minute passes so the next connect's 60 s overlap does not stream them again). Back, the card shows the newest and an unread count of 600; the thread opens with its newest 40 drawn and, scrolled to the top again and again, holds all 600, each once; the device saves all 600 |
| SM.33–SM.35 | Scrolling back past what the device kept | The script trims the saved copy to the newest 500 texts the way the archive does at its limit (oldest by relay time, noted in `mesh_messages_meta`; reaching the real 5,000 would take thousands of texts), and saves a 👍 from someone on each of the newest 40 (SM.33b: 40 chips), so the thread holds 540 but has 500 bubbles: the top must still ask for more (an earlier build counted the reactions, "grew" by nothing and stalled). After a reload the thread holds exactly the newest 500 texts and nothing streams the rest back by itself; at the top of the thread the older texts stream back (all 600, the earlier 500 still there, the older ones above them); the text near the top of the screen (the 12th oldest) does not move, although the cut falls inside a burst, so dropped and kept texts share a second |
| SM.36–SM.38 | Priority | While A is closed 300 more texts arrive. The page starts hidden (no stream; `visibilityState` overridden), the thread is open and scrolled until its 500 are drawn, and nothing was asked for; made visible and scrolled to the top in one step, the older texts are in (all of them) before the newer connect hole finishes (a recorder in the page keeps the pages of history it asks for: the last one of the older texts has come before the last one of the newer); in the end the thread has all 300 late and all 600 earlier texts, each once |
| SM.39 | Reinstall the app | A message that exists only on this device is gone, and no `mesh_messages_meta` is left (was SM.29). Changed: it no longer asks for an empty store, because the reinstalled app may hold new traffic by the time it is read |
| SM.40 | Reinstall the app, the app still saving | Before the reinstall, the app's save on `pagehide` writes `history_sync`; after `relayMessenger.storage.close()` (which the reinstall does before it clears the storage) it writes nothing, so the old install cannot leave state for the new one |

The device trims to the newest 500 by relay time and asks below the lowest relay time it kept, so SM.34 and SM.38 expect every text back even when the radios' clocks or arrival order differ. The 600 and 300 texts are sent by eight fake-radio processes at a time (about 0.13 s per text; one at a time it is 0.64 s, over six minutes), so texts of one wave may swap places or share a second. The old SM.29 (Reinstall) is now SM.39.

## 22-history-approval: the approval of history (`browser/22-history-approval.mjs`)

The History row of a conversation's settings page (a channel's editor, a message's page): an admin approves that it is stored
(`docs/conversation-modes-plan.md` §6, §7). It is one setting for the conversation and everybody in it; nobody has a switch of their own.
A is the admin, B a second user; fake radios talk on private channels on Broadcast (new names every run). B stays away (tab closed) while
a radio talks, so what it shows then comes from the server and not from its own saved copy. The admin's storage list (Connection → History)
shows what is stored.

History is synced, not fetched (`docs/history-sync-plan.md`): every connect streams the holes of every conversation, so a thread is filled
before it is opened. A member of a channel is served what was stored from when the server first saw it in the approved channel. Several checks
wait for the Connection row's "Up to date" (`waitSynced`) so a stream that has not finished cannot make a "not there" check pass by accident.

| ID | Check | Expected |
|---|---|---|
| HS.0 | Setup | A is Admin, B Anonymous; both have the private channel |
| HS.1 | Nothing stored (A's settings page) | "Not stored on the server.", the button reads "Approve", slashed cloud; its confirm step says who can read what is stored (own key) |
| HS.1b–HS.2b | A approves it | Approved at once: "Kept on the server for its members.", no button asks, no switch; the thread's cloud filled and green |
| HS.3a | B, seen in the approved channel, was away when a radio sent a text; B reopens | The stored text streamed in by itself (the card shows it) and counts as unread (badge 1) |
| HS.3–HS.3b | B opens the channel | Its history is already there (no "Loading earlier messages…" row); cloud filled green; B has asked nobody and is offered no switch, nothing to ask and nothing to turn off |
| HS.4a–HS.4b | B asks for another channel | A confirm that says who can read it, with "Ask the admin"; then "Waiting for the admin's approval.", "Cancel request" |
| HS.4 | The admin's list | The request names B's node and the channel, for History |
| HS.5–HS.5a | The admin denies | B's **open** page shows "Not approved by the admin." with "Ask again", no reload |
| HS.6–HS.6a | B asks again, the admin approves | B's open page turns to kept, no reload |
| HS.7 | A taps "Turn off" | The question says that everything stored is deleted at once, for all members; Cancel keeps it on |
| HS.8–HS.8b | A confirms | "Not approved by the admin.", "Approve" offered; the admin's storage list, which held the channel, holds it no more |
| HS.9 | B's open page | Follows with no reload |
| HS.9c–HS.9e | A approves again (with the same confirmation as the first time), then turns it off again | B's page says so live; B's open **thread** pill cloud follows both ways without a reload |
| HS.10 | Off: a radio sends a text and a position while B is away; approved again; B reopens | Up to date, no loading row, no unread badge, and nothing of it: it was never stored |
| HS.11–HS.11b | On: another text while B is away | **Only time away is unread:** badge 1, the text is in the thread; still nothing from while it was off |
| HS.11c–HS.11d | The map | The position sent while it was on is there, the other one is not; the Layers panel shows the filled green cloud, "History: stored" |
| HS.15a–HS.15 | A approves a third channel and a radio talks; B joins it by the channel's link | No question, the number with it; nothing asked of the admin; **nothing from before B joined** |
| HS.15b | B is away while a radio talks | It reaches B (badge 1); still nothing from before B joined |
| HS.15c–HS.15d | B removes the channel, a radio talks, B adds it again by the link | Everything since B **first** joined streams in, already read (no badge), still nothing older; a live text then makes the badge 1 |
| HS.20 | A message thread header (after a radio's first DM, a request, is approved) | One settings pill with cloud, the mode's icon and gear (no location pin), no encryption lock |
| HS.21 | The pill | The settings page: the other person's name as title, Back, no Save or other actions, the same History row, "Only the two of you can read the stored messages." |
| HS.22–HS.22c | Back; approving | Back returns to the thread; "Kept on the server until both of you have it.", no switch, "End" offered |
| HS.23–HS.23c | The same from the chat docked on the Map tab | The page opens; Back and the browser's Back return to the Map tab with the thread open in the docked chat |
| HS.24 | A message with a radio whose NodeInfo the app never saw | The page says calmly "Waiting for this node's NODEINFO (public key)."; no error; nothing can be asked for |
| HS.25a–HS.25b | A, one of two web users, asks for their history (admin: approved at once) | B, no admin, sees it kept and is offered "End" |
| HS.25c | B ends it | The question says what is deleted; B's page and A's **open** page say "Not stored on the server.", no reload; either can ask again |
| HS.25d | B asks again, approved; A away, B writes; B ends it again | The text waited on the server, is deleted at once, and never reaches A |

## 25-history-sync: what the stream brings (`browser/25-history-sync.mjs`)

History is synced, not fetched (`docs/history-sync-plan.md`). A is the admin (the run's admin key) and has the history of two
private channels on Broadcast approved (new names every run): a small one for NodeInfos and a large one for thousands of texts.
A is closed while the fake radios talk, so everything it shows afterwards came from the sync. The tool's `webask` makes History
store a message conversation (one of its two people asks; the admin's request is approved at once); `webstream` pages a channel's
stored history from `POST /history/page` again and again as a proven identity (REST; nothing cuts a client off). IDs are `HS.S*`
because 22 already uses `HS.0`-`HS.25`.

| ID | Check | Expected |
|---|---|---|
| HS.S0 | Setup | A is Admin and has the history of both channels approved (pill cloud filled); the tool, as the admin on another device, has a stamp for both |
| HS.S1 | A NodeInfo sent while the tab was closed | On the Nodes tab after reopening, with no thread or map opened first |
| HS.S2 | A first DM from a stranger (its NodeInfo, older, never seen live; the conversation's history approved by the admin) | Arrives through the stream and shows in Conversations (name from the NodeInfo, the text as preview) |
| HS.S3 | 66 DMs from 66 new senders, each newer than its sender's NodeInfo (so the stream brings every DM first and holds it for the key) | Each is a first DM, so a request, and at most 50 requests wait: exactly the newest 50 (`hs25c dm 17`–`66`) are listed |
| HS.S4 | 8,000 texts stored (`HS_FILL`) while the tab is closed; the tab reloads at 6x CPU throttle (`HS_THROTTLE`), and while the stream runs (the Connection icon's sync arrows show) a live text is sent | The live text shows on the large channel's card within 8 s (including about 1 s for the radio tool to start) and the stream was still running when it did |
| HS.S4b | Afterwards | The sync says "Up to date" again (the hole completes) |
| HS.S5 | Eight channel joins in a row (each a new sync set) and thread opens | The app stays connected and synced (Admin), the sync row says "Up to date" |
| HS.S6 | `webstream` of the small channel's Broadcast side as the admin's identity, 14 starts | Never refused; every pass returns the same packets |
| HS.S7 | The same of the large channel: the whole set (8,000+ packets) 10 times over | Never refused or cut off: each pass returns the whole set |
| HS.S7b | The app, meanwhile | Still connected as Admin |
| HS.S8a, HS.S8 | `webstream` of the small channel as a fresh identity with the member certificate; then as one that only knows the channel's id (`--noproof`) | The first is let in and gets nothing from before it joined; the other is refused at the first page |
| HS.S9 | A fresh identity pages the messages between the admin and the radio of HS.S2 (`--conv`) | Refused, no packet: only the two keys in the id are members |
| HS.S10 | The admin, one of the two keys, pages them | Let in: the page call answers (exit 0, any count). The admin's app has the hello and its cursor has cleared the server's copy, so the count is not asserted |

## 26-responsiveness: using the app while history streams in (`browser/26-responsiveness.mjs`)

A has the history of four channels on Broadcast and of three message threads approved, its tab goes away, and the script's own radio publishes 5,000 packets from 150
nodes. The tab comes back with the CPU slowed 4x and is used (tabs, a thread, scrolling) while they stream in. Targets for a
Release build: no freeze over about 100 ms, every tap answered within about 200 ms. The limits below are for the slower Debug build.

| ID | Step | Expected |
|---|---|---|
| UR.0–2 | Setup | A is the admin, the history of four channels and three message threads is approved (the three DMs are first DMs from radios, so requests: the script approves each before it asks), a live text from the script's radio arrives |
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
| MS.14 | A radio's text with two web addresses and an invite link | Three links, the text as sent; the web ones open in a new tab (`noopener`) |
| MS.15 | Right-click a message, tap a link | The message with the link is selected too; nothing opens |
| MS.16 | Tap the invite link | Its channel is added without a question and its thread opens in the same tab; a link without a number gives a channel on Direct, without one |

## 29-relay-restart: the relay and Services are replaced while the app is open (`browser/29-relay-restart.mjs`)

What every deployment does. `scripts/start-relay.sh --stop --with-services` / `--start --with-services` end and start the stack's own relay and
Relay Services (Services stopped first, started after the relay): new processes with the same state folder (`run/state/`), so the approvals
survive. The stored packets are in the store, which goes on running. The admin approves LongFast's history first. A (the admin's key) and B
(an identity of its own) join it; B is then closed until the end.

| Check | Action | Expected |
|---|---|---|
| RR.0 | Setup: a text before B joins, both join, a text after | Connected, the texts arrive |
| RR.1–RR.2 | Both stop; a message is written | Not connected, the thread stays; the message waits ("Sending...") |
| RR.3–RR.5 | Both start again; the app is left alone | It reconnects by itself, the sync (against the restarted Services) ends "Up to date", access is Admin again |
| RR.6–RR.8 | The thread | The waiting message went out, live texts arrive, every text is there exactly once |
| RR.9 | A text sent while the app was closed | Arrives on the next load (the channel is still approved), next to the saved ones |
| RR.10 | B, which joined before the restart and was closed all through it, opens | Loads what was stored while it was away, before and after the restart, and nothing from before it joined |

## 30-history-recovery: history sync out of order (`browser/30-history-recovery.mjs`)

History sync out of order, with a real relay. The admin approves the history of three channels (`webask`), and the tool makes a
history link of two of them (`weblink`) before the radios talk, so what was stored is the app's to load once it opens the link. A channel
is added with "Join link" (a link with its number, so that its Broadcast side is loaded, and with its history). The page's
WebSocket and `fetch` are wrapped to go offline (the relay's socket and Relay Services both refuse), to slow `/history/page`
answers down (one per second) and to count the packets the pages carry.

| Check | Action | Expected |
|---|---|---|
| HR.0 | Setup | The three channels are approved for history, two have a link that gives it; the app is up to date |
| HR.1 | Add a channel by such a link while offline, then connect | Its older history arrives, already read |
| HR.2–HR.2b | The admin turns the history off while only that channel pages in (5,000 texts, 200 a page, a page a second) | No more of it comes: the rest is gone from the server; the sync is up to date |
| HR.3 | A DM from a node whose key is unknown, reload, then its NodeInfo | The DM shows (nobody asked for its history, so it cannot come from Services) |
| HR.4 | Reconnect while hidden, live texts a minute later, then show the page | Only the text missed while away is paged in; every text is there once. The minute counts from the last history sync, not from the relay's reconnect: until 60 s after it the app pages live texts again on purpose and drops the copies |

## 31-release: the Release build (`browser/31-release.mjs`)

Publishes the client in Release from a copy of the tracked files (so never with an operator's git-ignored settings), serves it as
static files on `http://localhost:5080` and goes through the basics. Before that, the starts that go wrong (RB.17, RB.21 to RB.27) run side by
side, each on a site and in a browser context of its own; an unknown path answers as Cloudflare Pages does, 404 with an HTML page and `no-store`.
A channel is Direct until it is put on Broadcast. The page refuses any WebSocket that is not to this machine.

| Check | Action | Expected |
|---|---|---|
| RB.1 | Publish | One release (the meta and the `r/<release>/` links agree), no `?v=` link left, no placeholder, a filled import map |
| RB.14 | The published `_headers`, `404.html` and `index.html` | `/_framework/*` and `/r/*` rules (immutable caching), a `404.html`; Bootstrap and its icons linked from `lib/` folders named by version |
| RB.16 | The published `_headers`, served as Cloudflare Pages does | A Content-Security-Policy with the hash of every inline script of `index.html`, no `unsafe-inline` for scripts, `frame-ancestors 'none'` |
| RB.17 | First visit while the runtime's files cannot be fetched | After its tries (about a minute) "RelayMessenger could not start" with the reason and Reload; Reload starts the app |
| RB.21 | First visit just after a deployment: a runtime file, a module of the runtime, one of our scripts, the stylesheet, or every new file answers 404 with an HTML page for 5 s, then it is there (one line each) | The loading screen stays, never the error page or the error bar; the app starts without a tap, with every file it lacked, after one or two reloads; the count of tries is forgotten |
| RB.22–RB.22b | One of our scripts missing for good | The loading screen, 7 more requests for the script on the same page, then the error page and no more requests; Reload starts the app once the script is there |
| RB.23 | A script that is there each time the page asks for it and gone each time the page loads | The reloads end: 7, then the error page |
| RB.24 | A script missing, session storage blocked | The error page at once, no reload |
| RB.25 | A script missing, then the network goes while the page waits | The error page, no reload; back online, Reload starts the app |
| RB.26 | A normal first visit | One page load, no file asked for twice, no try |
| RB.26b | A script that the running app cannot load | No reload, not asked for again |
| RB.27 | A start that failed (as RB.24), then more than the minute after which a start counts as hanging (the page's clock runs fast for it) | The error page still gives its own reason, not "It takes unusually long" |
| RB.2–RB.3 | First visit | Starts, connects, "Up to date" |
| RB.4–RB.5 | A radio's text on LongFast, which the Release build has on Direct; a message of its own | Shown; arrives in another browser |
| RB.20 | The other browser, put on Direct, answers; a fake radio listens as a gateway does | A Direct text in a channel works both ways in the trimmed build: each reads the other's, marked Direct, and the radio hears nothing from the Release build |
| RB.6–RB.7 | Name chip and Back; the Map tab | The sender's details; the map starts |
| RB.19 | Share a channel, then Escape | The QR code is drawn; the dialog closes and the focus is back on the button |
| RB.18 | The whole script | The browser reports no violation of the policy |
| RB.8 | Reload | The same identity and messages |
| RB.15 | The Release build adds a private channel, puts it on Broadcast (number 1) and sends a text; the tool approves the channel's notifications and subscribes the admin to it (`pushsub`) | One push reaches the subscriber: the text is signed, so Ed25519 and HKDF work in the trimmed build |
| RB.11–RB.12 | A radio's DM; a DM to that radio | Read and acknowledged; read by the radio and "Delivered to recipient" (a Release build is trimmed, BouncyCastle too) |
| RB.13 | A Direct message to another web app, which approves it | Read there, "Delivered to recipient" |
| RB.9–RB.10 | What was loaded | Every script of ours comes from `r/<release>/js/`, the ones .NET imports too; nothing missing (also no `appsettings.Local.json`, which is for development), no error |

## 46-skeleton: while the app loads (`browser/46-skeleton.mjs`)

The skeleton in `index.html` (`#boot`) is drawn by hand from the shell's layout classes; these checks fail when the shell or the conversation
list changes and the skeleton is left behind.

| Check | Action | Expected |
|---|---|---|
| SK.1 | Reload, looking at every frame | The skeleton until the app's first screen, no blank frame between, then a quick fade and it is gone |
| SK.2 | The same reload | The progress bar only grows and stops short of full |
| SK.3–SK.8 | Phone, small tablet, tablet, desktop; sidebar as by default, opened, closed | Bars, list and first card within 4 px of where the app draws them |

## 59-fast-start: the first screen before everything else (`browser/59-fast-start.mjs`)

docs/start-up-plan.md. Reading the saved messages is held up in the page, so what is on the screen before them can be looked at.

| Check | Action | Expected |
|---|---|---|
| FS.1 | Reload, the messages not read yet | The conversation list is there: the same titles, last lines, unread counts and tiles as before |
| FS.2 | A right-click on a card, then a tap, and typing | Nothing can be selected to delete; the conversation opens with an outline in place of its messages; the field takes the text, Send is off |
| FS.3 | The messages are read | They take the outline's place, the conversation counts as read, the typed text is still there and Send works |
| FS.4 | A reload, the later libraries held up for 2.5 s | They are fetched after the list is drawn; the app connects to the relay without them, and the hub of Relay Services comes up once they are there (a build whose client did not wait for them never had a hub, and nobody was told anything live) |
| FS.5–FS.8 | The first tap on Nodes, Map, Settings and Connection | The page's outline, its first card or bar within 6 px of where the page then has it |
| FS.9 | All of them again | No outline |
| FS.10 | Delete a conversation, reload | Its text is out of the saved list at once and never shows at the next start |
| FS.11 | A request is opened while the messages are being read; then Deny | An outline in place of Deny and Approve, within 6 px of where they then are; they come with the messages, and the denied one stays away at the next start |
| FS.12 | A link with another key for a channel that is here starts the app; Replace is tapped before the messages are read | "Replacing…" until they are; then the link's channel, without the old messages, also at the next start |

## Not covered yet (manual)

- A real radio: the fake radio speaks the same protocol, but nothing replaces one real device over TLS.
- The real OpenFreeMap tiles and attribution, and a real GPU: the map test stubs the style (a plain background), so roads, labels and tile loading are looked at by hand (`showcase/` draws the real tiles).
- Position sharing with a real fix (headless Chromium has no location; 11-map, 13, 18 and 19 use a DevTools override).
- The operator's default map view (`Map:DefaultLatitude/DefaultLongitude/DefaultZoom`, `map_moved`): the stack's appsettings leave them unset; unit tests (`MapStartViewTests`) cover it.
- "Not connected" under Request position (nothing queued while the relay is down): unit tests only; the run does not take the relay down.
- Two tabs over plain http (no Web Locks): a known limitation, not guarded; the app only warns (TB.10).
- The system share sheet (Share… on a phone) and the clipboard (Copy link): headless Chromium has neither for real.
- An invite link opened while the app runs in another tab: the waiting tab keeps the link until "Use here".
- A real Web Push subscription and a real notification (the service worker showing it, a tap opening the thread): headless Chromium cannot hold a subscription. 38-40 stub the browser's push (`lib.mjs` `pushInit`: a made-up subscription whose endpoint is the fake push service) and check the app's rows, popup and bell plus what reached the fake push service; the tap is simulated with the service worker's `rm-open` message (33).
- The popup's second trigger (opening a push-enabled DM while the browser has not been asked yet) and the "Notifications on this device" switch: unit tests only.
- Which of the two gateways' copies of one message the app reads (an encrypted copy and a plaintext copy): unit tests only (`KeylessChannel_*`); 39 sends one form at a time.

## Adding a check

Add it to the script whose state it needs, with the next ID in that group, and add a row here. A new area gets a new
`NN-name.mjs` (run-all.sh runs `browser/[0-9][0-9]-*.mjs` in name order) and a new section. Keep checks independent of timing
where possible: `page.waitFor(expr)` instead of long sleeps.

## 14-channel-numbers: a channel's number, 0 to 7 (`browser/14-channel-numbers.mjs`)

Browser A on a relay alone, with channels "Zulu14" (number 0), "Hike14" (1, shares the position), and "Ridge14" and "Camp14"
(no number, Direct).

| ID | Check | Expect |
|---|---|---|
| CN.1–CN.2 | Settings → Channels, "Add" | No "Add channel" row; the new channel's page has a name and a filled-in key, Add in the title bar, no number |
| CN.3–CN.4 | Add | The thread opens with the share dialog; the channel has no number, is Direct, and its card shows the group icon |
| CN.5 | The list | "With a number" by number, then "Without a number: Direct only" by name; the lowest number is primary, whatever its name |
| CN.6–CN.6b | Cards | Outlined, rounded, with a gap; the chevron where the Settings rows have theirs |
| CN.7–CN.9 | A channel without a number: choose Broadcast, Cancel | It says "None"; the dialog offers eight numbers with the first free one (2) chosen; Cancel changes nothing |
| CN.10–CN.11 | Confirm | It has number 2 at once and sends on Broadcast; the card shows "No. 2" and Broadcast |
| CN.12–CN.13 | Another channel chooses 1, which Hike14 has | Both keep it; the list is by number, then name |
| CN.14–CN.14b | Back to Direct, then Broadcast again | At once, the number stays, and none is asked for |
| CN.15 | Every channel | Keeps its key, precision and both position switches |
| CN.16 | Cards' pins | Filled on Hike14, outline on Ridge14 (on Broadcast), none on Camp14 |
| CN.17 | Reload | Numbers and ways of sending are kept |

## 15-sidebar: the sidebar's collapse button (`browser/15-sidebar.mjs`)

| ID | Check | Expect |
|---|---|---|
| SB.1–SB.1b | 1400 px wide | The button is inside the logo header, right of the name, with the sidebar icon (no chevron on the edge); the whole name still fits |
| SB.2 | Tap it | The icon rail: the name is hidden and the button sits under the logo, inside the header and the rail |
| SB.3 | Reload | The rail is kept (`nav_sidebar`) |
| SB.4 | Tap it again | The full sidebar is back, name and button in the header |

## 16-update: the "new version available" banner (`browser/16-update.mjs`)

The stack's client is built as release `20000101000000` (`start-stack.sh`; a `dev` build never offers an update). The script
answers the release checks, `./?t=…` (the app's, and the page's own before the app starts), itself, so the "served" release (`<meta name="relay-release">`) can change. Takes about two
minutes: the app checks at most once per 30 s, and each event is tried after that gap. At the end it restarts the relay.

| ID | Check | Expect |
|---|---|---|
| UP.0 | Settings, bottom | `Version 20000101000000` (the stack is stamped) |
| UP.1 | Same release served | No banner |
| UP.2 | `visibilitychange` (tab shown again) | One `index.html` check, still no banner |
| UP.3–UP.3b | `pageshow` | A normal one does nothing; one restored from the back/forward cache (`persisted`) checks |
| UP.4 | `resume` (frozen page thawed) | One check |
| UP.5–UP.5c | Newer release served, window focused | The banner "A new version is available. Tap to reload." appears; `focus` and `visibilitychange` together made one request |
| UP.6–UP.6c | Reloaded, newer release served, the relay stopped and started, no foreground event | No check while it is away; once the app has reconnected by itself, one check and the banner |
| UP.7 | A page restored from the browser's cache (its navigation's `transferSize` set to 0), a newer release served (the script stamps the page as publish does: the stack's client host serves it from source, unstamped) | `index.html`'s own check reloads the page once before the app runs; the reloaded page finds the same release, starts (no loop: `rm_boot_reload` in session storage holds it), and the app shows the banner from what the page learned, without asking: two requests, both the page's |
| UP.7b | A restored page, the running release served | No reload, no banner, `rm_boot_reload` cleared; one request (the page's), the app does not ask again |
| UP.7c | A page fresh from the network (`transferSize` above 0) | No request at start, neither the page's nor the app's |

## 17-announce: our name and key, when and which way (`browser/17-announce.mjs`)
B starts from an empty storage (the app's own first-run channel, no saved identity or flags); A is the admin listening, on
LongFast (Broadcast) and "Default" (Direct), both on the default key. A fake radio listens on the radio port throughout and reads
what kind of packet each of B's is. Every other script's tabs are given LongFast (Broadcast, sharing the position) before the
app starts (`lib.mjs` `open`, `{ seed: false }` turns it off).

| ID | Check | Expect |
|---|---|---|
| AN.1–AN.2 | First run | One channel, "Default", on Direct, without a number, not carrying our position |
| AN.3–AN.4 | Nothing sent yet | `mesh_participating` is not saved; the header node pill carries the exclamation mark |
| AN.5 | A and the radio | Have not heard of B |
| AN.6–AN.8b | Tap the pill | Settings → User says radios do not know us until we broadcast or announce; Announce yellow; Save off, and it says it sends nothing |
| AN.9 | Save new names | Nothing is sent: not announced, the radio hears nothing, A does not list B |
| AN.10–AN.11 | B and A write in "Default" | Both read each other; the radio hears nothing; still not announced |
| AN.12 | B gets LongFast on Broadcast | Nothing is sent by itself |
| AN.13 | B's first text there | The radio hears NodeInfo, then the text, on LongFast only |
| AN.14–AN.15 | After it | Flag saved, warning gone; A lists B |
| AN.16 | The next text | Goes alone |
| AN.17 | Change the name, Save, send | Save sends nothing; the new NodeInfo goes before the text |
| AN.18 | Reload | Still announced, and nothing is sent |
| AN.19–AN.21 | "Announce node", Broadcast in LongFast, Direct in Default | "LongFast: sent on Broadcast", "Default: sent Direct, to web apps"; the radio hears one NodeInfo asking for theirs; A gets the node info on `web/1/ch/nodeinfo/` |
| AN.22 | Both on Direct, announce again | Both "sent Direct, to web apps"; A gets both; the radio hears nothing |

## 18-position-requests: asking for a position (`browser/18-position-requests.mjs`)

Browser A asks browser B (another origin, so another identity) for its position; both browsers have one private channel
("Req18", precise, 32 bits), on Broadcast (requests are on the mesh). B announces its node first: nothing else would tell A
about it. B's position is a DevTools fix set when its tab opens (every B boot is a new page load, so its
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
| RQ.7b | A node last heard on a channel A sends Direct in | "Last heard on Req18, where you send Direct. Asking needs Broadcast there" at once |
| RQ.7c | B sends Direct there (requests switched on); a radio asks | No reply |
| RQ.8 | A radio's position request to B (requests on) | B replies on the same channel, addressed to the radio, with `request_id` equal to the request's packet id |
| RQ.8b | That reply | B's fix at the channel's precision (32 bits) |
| RQ.9 | A radio's NodeInfo request to B | B replies with its NodeInfo, addressed to the radio (not broadcast), on the channel it came in on, `request_id` set, B's long name |

## 19-map-channels: map channels, pins, node mini map (`browser/19-map-channels.mjs`)

Browser A with LongFast and a private channel "Hike19", both on Broadcast (numbers 0 and 1), a DevTools fix, the map style stubbed (no
internet); the admin approves LongFast's history first. Fake radios: CH1 on LongFast and CH2 on Hike19 (both with positions), CH3 with a
NodeInfo only. For the last rows a second web app, B, has a message conversation with A (from B's contact link).

| ID | Check | Expected |
|---|---|---|
| MX.0 | Map tab opened for the first time, after CH4 reported a position on LongFast **while the browser was closed** (it had joined LongFast's approved history before) | CH4's pin is already there: the node came through the connect stream (the history sync is up to date, no map had been drawn before), the map fetches nothing |
| MX.1 | The map | CH1 and CH2 are on it (every channel is shown by default); CH3 has no position and no pin |
| MX.1b | Pins | Each other node is a `.map-node-pin` with its chip and an age line (clock + now / 5m / 3h / 2d) |
| MX.1c | Connection tab (replaces MX.5d, the map's history error bar, which is gone) | The sync row is not "failed" and has no Retry while history loads fine |
| MX.2–MX.3 | Our own pin | None while location is off; with location on it is the browser's fix at full precision (40.00507, -105.25013), "(you)", although Hike19 (staged to answer requests only) sends 13 bits |
| MX.3a | Same, nothing broadcast yet this visit | Our age line (broadcast icon) is hidden; the popup says "Last broadcast: not yet" |
| MX.3b | Make Hike19 the channel that shares our position (Position picker): it goes out at once | Our line shows "now" with `bi-broadcast` (title "Last position broadcast", no clock); the popup says "Last broadcast: just now" |
| MX.4 | Location switched off | Our pin is gone |
| MX.5 | Layers → Channels | A checkbox per channel, all checked |
| MX.5b–MX.5c | Channels section | The position mark of the sharing channel on Hike19 only, a status per channel, "Show all" disabled while all are checked |
| MX.5e | Channels section | One line per channel: the name, then the pin and cloud icons, no other words |
| MX.5f | Channels section | LongFast, whose history the admin approved, has the filled cloud (`bi-cloud-check-fill`) in the accent green; Hike19 the slashed cloud (`bi-cloud-slash`) in grey |
| MX.6 | Uncheck Hike19 | CH2 leaves the map, CH1 stays; the count follows |
| MX.6b–MX.6c | Saved choice | `mesh_channels` has `ShowOnMap: false` on the unchecked channel only; "Show all" is available |
| MX.7 | Reload | Hike19 is still unchecked and CH2 is still off the map |
| MX.8 | Show all | Both checked, CH2 back, the button disabled again |
| MX.9 | CH2's popup | Names the channel, the position's age and last heard |
| MX.10 | Waypoint editor (new) | Every channel listed to tick under "Send to", the one that shares our position (Hike19) ticked |
| MX.11 | Waypoint editor (edit) | Only the place it was sent to (Hike19), ticked and fixed |
| MX.12 | Node details of CH1 with LongFast unchecked on the main map | A mini map with CH1 on it, zoom in / out and a distance badge; no error note |
| MX.12b | The same details at 1280 x 700 | The mini map is still 180 px high and the details scroll |
| MX.13 | "Show on map" in CH1's details | The Map tab, centred on CH1 (zoom 14) with its popup open; LongFast is checked again |
| MX.13b | Back | CH1's details again |
| MX.14 | Node details of CH3 (no position) | No mini map, no "Show on map", "No position known" |
| MX.15 | New waypoint: untick Hike19, tick LongFast and the message with B | Both can be ticked; "Locked" is on and cannot be changed (more than one place) |
| MX.16 | Send it | A radio listening as a gateway hears it on LongFast (decrypted); B has it from the message; A's map and B's map show one pin each |
| MX.16b | Its details | LongFast "Delivered to relay"; the message with B "Delivered to recipient": B's app confirmed it |
| MX.17 | Edit it, change the name, Send | The editor shows both places, ticked and fixed; B's pin has the new name, and the radio hears it |
| MX.18 | Delete, "Delete for all?" | The pin is gone from A's map and B's; the radio hears it sent again with `expire = 1` |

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
| KB.8 | Keyboard closed (Android's Back), composer still focused | Bottom tabs back; the composer gives up the focus |
| KB.9 | Shorter screen, a button focused | Bottom tabs stay |
| KB.11 | Chat docked on the map, LongFast's thread, keyboard open | Chat keeps its place and height; the keyboard covers the map |
| KB.12 | Same, less room than the chat's height | Chat shrinks; composer right above the keyboard |
| KB.13 | Keyboard closed | Tabs and split restored |
| KB.14 | Split screen (shorter before typing), keyboard open then closed | Tabs hidden while it is open, back when closed |
| KB.15 | Rotate (a phone below 600 px wide when sideways) with the keyboard up, then close it | Tabs stay hidden, then come back |
| KB.16 | The window gets shorter while typing, then focus leaves | Tabs back within a second or so |
| KB.10 | Mouse only (no touch), shorter window, composer focused | Bottom tabs stay |

## 21-reconnect: coming back to the app (`browser/21-reconnect.mjs`)

A real screen lock cannot be had headless (check that on a phone), so the page's WebSocket to the relay is wrapped: a link
can go silent, be refused or never finish opening, and the answers to history pages can be held back (`holdPages`), so that a
sync stays running. "Coming back" is the
`visibilitychange` / `online` events the app listens for, or a DevTools freeze.

The channel is LongFast on Broadcast; the admin approves its history first and the browser has joined it before anything is sent
while it is away, so the server holds those packets. The one place the sync shows is the Connection icon's sync arrows and the
Connection tab's row; the Map tab shows nothing extra.

| ID | Check | Expected |
|---|---|---|
| RC.0 | Start | Connected |
| RC.1 | A link goes silent without closing (the app has heard nothing for over 30 s, its trust window), then the app comes back | Replaced within seconds (not after the keepalive gives up) |
| RC.2a | The link drops and the relay cannot be reached | Disconnected |
| RC.2 | Retries have backed off to 30 s; reachable again and the app comes back | Connected at once |
| RC.3 | A connect attempt never finishes | Given up; a later one connects |
| RC.4 | Same, and the app comes back while it hangs | The old attempt is abandoned; connected at once |
| RC.4b | Same, but the app comes back just after the attempt began | Given up after 5 s, not 20; connected within 10 s |
| RC.5 | Page frozen for 40 s, then thawed | Connected within seconds |
| RC.5b | Page frozen for 30 s with a socket that died silently, then thawed | Replaced within 4 s: the link is not asked first (that takes 5 s) |
| RC.6 | A fresh load that cannot reach the relay; the network comes back (`online`) | Connected at once |
| RC.7 | The app is away while radios send, then wakes with its stream held mid-way | The Connection icon turns into the sync arrows and says "Loading history"; the sync row says loading |
| RC.7b | Same, on the Map tab | No loading bar and no banner there, and the map stage does not move |
| RC.7c | The stream ends | The row says "Up to date", the sync arrows go, the map never moved |
| RC.8 | The first connect of a load hangs | Connects after the 20 s limit, and a radio's message then arrives (start-up finished and subscribed) |
| RC.9.0 / RC.9.1 | A radio sends two texts and a heartbeat text (70 s later); the app is cut off (the Connection tab's packet stream open), three texts and a NodeInfo are sent while it is away; it comes back | Away, then connected again |
| RC.9a | The packet stream (Connection → Relay Broker; shows every packet the relay streamed, tagged "history") | Holds the three missed texts and the NodeInfo |
| RC.9b | Their order of arrival | Newest first: gap 3, then 2, then 1 |
| RC.9c | The two texts from more than 60 s before the last packet the device heard | Not streamed again; at most eight packets in all (the gap plus the 60 s overlap) |
| RC.9d | The LongFast thread | Every text exactly once (old, heartbeat, missed) |
| RC.9e | The Nodes list | The node announced while away is there |

## 32-send-confirm: sent means the relay has it, and once (`browser/32-send-confirm.mjs`)

Browsers A and B broadcast in a channel whose history nobody approved (a new one every run), and for SC.9 in LongFast, whose history is stored. A's
WebSocket to the relay is wrapped: "dead" = nothing goes in or out and nothing says so (the signal died); "deaf" = what the app sends arrives,
the answers do not. A message goes out once: without an answer it is "Unconfirmed", and only the user sends it again
(docs/conversation-modes-plan.md §11.1, 2026-12-28).

| ID | Check | Expected |
|---|---|---|
| SC.1 | A sends on a good link | "Delivered to relay" at once; B has it |
| SC.2 | The link dies unnoticed, A sends | The message says "Sending...", not delivered |
| SC.3 | The app is left alone | Within seconds "Unconfirmed", and the link is replaced; the message does not go out by itself on the new one |
| SC.4–SC.4b | A selects it (right-click, as a long press); then one that was delivered | A Resend button in the bar, which sends it: B has it once. None for the delivered one |
| SC.5 | The relay's answers are lost, A sends | B has the message; A's says "Unconfirmed" |
| SC.6 | Tap the status, Resend | The dialog says that the relay may have it or not; then delivered, and A and B have every message exactly once |
| SC.7 | The link dies and the relay cannot be reached; A sends, and writes one more once the app says it is offline; the relay comes back | What was written while offline waited ("Sending...") and goes out by itself, once |
| SC.8 | The one that went into the dead link | Still "Unconfirmed"; B does not have it |
| SC.9 | As SC.5, in a channel whose history is stored | "Delivered to relay" by itself: our own copy came back with the history. Once on both sides |

## 33-dm-ack: direct messages are acknowledged (`browser/33-dm-ack.mjs`)

The fake radio sends direct messages that ask for an acknowledgment (`dm ... --await <seconds>`), as radios do, and lists every one
it gets. The relay is a relay alone, so the app needs no approval to answer; LongFast is on Broadcast. The admin approves the DM's history (`webask`; A is one of the two) so the later one can come from history. Not covered: a real radio stopping its retries (check by hand).

| ID | Check | Expected |
|---|---|---|
| DA.1 | A radio sends A a direct message | Exactly one acknowledgment: no error, the message's id, hop limit 2 |
| DA.2 | A's thread | Shows the message |
| DA.3 | The admin approves the conversation's history; A is closed, the radio sends another, A opens | A shows it; no acknowledgment (it came from history) |
| DA.4 | A radio the app heard on LongFast (a position) but never a NodeInfo from, so with no key, sends a DM; the thread is opened as a notification tap opens it (the service worker's `rm-open` message, `d:<node number>`) | The thread shows the one line "Waiting for their node info" (`waiting-for-node-info`), not the text. (The old client had nothing to show: the DM was dropped or held without a word) |
| DA.5 | A second DM from it; a radio that listens on the channel counts NodeInfo requests addressed to the sender | Exactly one request, however many DMs |
| DA.6 | The radio's NodeInfo arrives | The line goes and both texts show |

A radio's first DM is a request until the user approves it: the rows do not depend on it, because the acknowledgment, the request thread's texts and the held line do not.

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
slim rail (tighter, and scrolling if needed, on a short screen); phones below 600 px wide keep the top bar and bottom tabs. On the
narrowest sidebar screen the conversation list and a channel's settings page fit the width.

| ID | Check | Expected |
|---|---|---|
| TL.1 | 640x960 portrait | The sidebar; no top bar, no bottom tabs |
| TL.2 | Same | The rail is 56 px wide; every button in it (tabs, location, profile) is at least 48x48 px |
| TL.2b | Same | No sidebar button |
| TL.3 | A saved `nav_sidebar` "expanded", reloaded | Still the 56 px rail |
| TL.9 | 640x960, the conversation list | The count, "Join link", "Add" and the cards with their mode are inside the width |
| TL.9b | 640x960, LongFast's settings page | The title bar, "How you send", what the admin approves and "Position and map" are inside the width |
| TL.4 | Map, chat docked | The chat left of the map, about 45% of the width, both full height; the map at least 250 px |
| TL.4b | Same | The map toolbar's buttons are 40 px round icons, all inside the toolbar (it follows the map's own width, a container query, not the screen's) |
| TL.5 | 599x900 portrait | Top bar and bottom tabs, no sidebar |
| TL.6 | 667x375 landscape | The slim 56 px rail, no top bar or tabs |
| TL.6a | 751x351 landscape (Samsung A36) | The slim rail at full height, every button reachable |
| TL.6c | 568x320 landscape | Below 600 px: top bar and bottom tabs, no sidebar |
| TL.6b | 852x393 landscape | The sidebar (a rail, as from 600 px) |
| TL.7 | 768x1024 portrait | The sidebar with the 72 px rail |
| TL.8 | A tablet browsing with "desktop site" (a Linux user agent), with and without a touch screen | Android with touch, so notifications work; desktop without |

## 34-name-change: a new name reaches the people you talk to (`browser/34-name-change.mjs`)

Browsers A and B share the private channel "Priv34", where both send Direct; B also broadcasts in "Air34", which A does not have. B changes
its names in Settings → User. A fake radio listens as a gateway does. The admin approves Priv34's history first.

| Check | What | Expected |
|---|---|---|
| NC.1 | Both online; B renames itself and writes in Priv34 | A sees B's new name with the message |
| NC.2 | A is closed while B renames itself and writes; A opens again and loads the message from history | A sees the new name |
| NC.3 | B saves another name and writes nothing | Nothing of B's goes on the mesh; A still shows the old name |
| NC.4 | B taps "Announce node" | It says "Air34: sent on Broadcast" and "Priv34: sent Direct, to web apps"; the radio hears B on Air34 and nothing of Priv34; A shows the new name |

## 35-map-crowded: crowded nodes on the map (`browser/35-map-crowded.mjs`)

Fourteen radios about 100 m apart and three more on one spot 5 km away. Writes `run/map-crowded.png`, `map-opened.png`, `map-stack.png`.

| Check | What | Expected |
|---|---|---|
| CL.1-CL.2 | The first view, fitted to every node | The fourteen are one blue bubble with the number 14, without pins of their own |
| CL.3 | Tap the bubble (again if it is still one) | The map zooms in and the fourteen are pins |
| CL.4 | The three on one spot | One pin with a 3 on it |
| CL.5-CL.6 | Tap it, then a node in the list | "Nodes at this location (3)" with their names; that node's details |

## 36-position-when: when our position goes out (`browser/36-position-when.mjs`)

A shares its location (interval 5 min, smart position 100 m / 5 s) on When36, on Broadcast; B is on the same channels and receives it.
Other36 is on Broadcast too, Direct36 on Direct. A fake radio listens as a gateway does for PW.8 and PW.9.

| Check | What | Expected |
|---|---|---|
| PW.1 | First open, never sent there | The position goes out |
| PW.2-PW.3 | Reload; return to the app, not moved | Nothing is sent |
| PW.4 | Move 222 m | Sent (smart position) |
| PW.5 | Save "Precise location" in the channel's editor | B has the precise position within seconds |
| PW.6 | Share on the other channel instead, Save | Sent there at once, at its precision |
| PW.7 | A precision saved but not sent before closing; open again | Sent, although the interval is not over |
| PW.8 | Share on Direct36, where A sends Direct, Save | B has it at once; no radio hears anything from A; the page says radios do not get it and offers no "Enable Position Requests" |
| PW.9 | Move on 222 m | B has the new position; still nothing on the mesh |

## 37-services-down: Relay Services stop mid-session (`browser/37-services-down.mjs`)

`scripts/start-services.sh --stop` / `--wait` stop and start Services alone; the relay stays up. The stack's relay is a relay alone,
so Broadcast needs no approval and Services down does not touch it. Chat, the map and messages must keep working, the app shows one
"Relay Services offline" state wherever Services would act, no history or notification control acts, and the app recovers by itself.
A is the admin and has LongFast's history approved; a fake radio sends traffic during the outage.

| ID | Check | Expected |
|---|---|---|
| SD.0 | Setup | Services up: Admin, the sync row says "Up to date", no offline row |
| SD.1 | LongFast's settings page, its history approved | "Approved", and a notification row (not offline) |
| SD.2 | Services stop | The Connection tab shows "Relay Services offline" in place of the sync row (and the relay connection is still "Connected", SD.2b) |
| SD.2a | The Relay Services state (inside its Connection details) | `data-state` offline, red, with Reconnect |
| SD.2c | Relay Services' Connection details row, collapsed | Red diagram-3 icon on a red circle, summary "Offline" |
| SD.3 | The channel page | History says "Relay Services offline" and nothing asks or turns it off; the notification row says the same (state `offline`) with no switch or button to act |
| SD.3b | The thread header's bell | The `offline` bell |
| SD.4 | A radio's text | Still arrives live |
| SD.5 | The app's own text | Still goes out on Broadcast ("Delivered to relay"), and a radio that listens gets it (SD.5b) |
| SD.6 | A DM from a radio | Decrypted and shown |
| SD.7 | A radio reports its position | The map shows it |
| SD.8–SD.9 | Services start again; the app is left alone | The offline row goes by itself, the sync row returns and says "Up to date" |
| SD.10, SD.10b | The channel page and the bell | "Kept on the server", the notification row is back; the bell is no longer `offline` |
| SD.11 | A live text | Arrives; still Admin |
| SD.12 | Tap the Relay Services card's Reconnect while connected | The card goes Connecting, then Connected; the history sync is up to date again; still Admin |

## 38-notifications: an approval of their own, one alert a text (`browser/38-notifications.mjs`)

Stubbed Web Push (`lib.mjs` `pushInit`): permission and a subscription whose endpoint is the fake push service (`/push/a<tag>` for A, `/push/b<tag>` for B); the tool's `pushlog --path` counts what Services pushed to each. A is the admin on localhost (permission already granted), B a new anonymous identity on 127.0.0.1 (permission not asked yet). The wording of a push is read by raising the push event in the page's service worker itself (DevTools), with `showNotification` recorded in place of being shown.

| ID | Check | Expected |
|---|---|---|
| NT.0 | Setup | A Admin, B Anonymous, no pushes recorded for either endpoint; A holds the private channel on Broadcast (number 1) |
| NT.1 | A on the private channel's thread | The header bell is the `ask` one |
| NT.2 | Its settings page | "Approve" (an admin's own request is approved at once), "Not asked for yet." |
| NT.3–NT.4 | A approves | The row is `on`, A's switch on; the channel's history is still "Not stored on the server." |
| NT.4b | Connection, Relay Services, Notifications | The row `radio-notify-note` ("Messages from radios": a radio's message does not notify) |
| NT.5–NT.6 | The thread and the list | The header bell is on; the card has the bell mark and no history mark; A's device registered with the fake push service with no popup |
| NT.7 | A's share dialog | The link ends `&number=1&notify=1` |
| NT.8–NT.9 | B opens the link | It joins without a question and **only offers a switch**: no browser request, no subscription, B still Anonymous; the popup names no admin (the channel is approved) |
| NT.9b–NT.9c | The switch turned on while the browser refuses, twice; then while it allows | Asked each time, off again with the reason, `Notify` stays false; then on |
| NT.10 | That one tap | The browser permission is requested and the device registered |
| NT.11 | The admin's side | **No request from B.** |
| NT.12 | B's channel page | Notifications `on`, own switch on |
| NT.13 | A radio's text on the channel | It shows live and **no push** for either endpoint |
| NT.14 | A sends a text on Broadcast | B is pushed **once**, A (the sender) is not |
| NT.14b | B sends a text Direct | A is pushed **once**, B is not |
| NT.14c | B reacts 👍 to A's text | Nobody is pushed |
| NT.14d–NT.14e | B's worker gets a push for the channel before and after the admin approves the channel's history | Titled with the channel's name: "New activity", then "New message" |
| NT.15–NT.16 | A opens a DM with B and approves its notifications | "Approve", then `on`; neither before nor after is the DM's history stored |
| NT.17 | A sends a DM | B is pushed once, A is not; nothing B's app sends back alerts A |
| NT.18 | B opens A's request, approves it, and looks at the DM page and bell | Notifications `on` with the switch on, the bell on: B asked nothing |
| NT.18b–NT.18c | B's worker gets the DM's push before and after the admin approves the DM's history | "Message": "New activity", then "New message" |
| NT.19 | A shows a notification for its DM with B and one for another chat, goes to the Map tab and back to the DM | The DM's notification is closed (the thread is read on screen), the other stays: a read message is not left on the phone, where it could remind again |
| NT.17b | (after NT.19) A has a DM with a radio of its own (seen on the mesh only, so the DM is Broadcast); its notifications are approved through Services; the radio sends A a DM | The DM's page says "A message sent from a radio does not notify."; shown, **no push** to A |

## 39-keyless: a channel with no encryption (`browser/39-keyless.mjs`)

A (the admin) holds a channel whose PSK is `AA==`, on Broadcast. `browser/keyless-radio.mjs` is the radio (MQTT 3.1.1 and the little protobuf it needs, by hand: the tool's radio refuses a keyless channel). B, a new anonymous identity whose origin is emptied first, only knows the name. Both have a stubbed Web Push.

| ID | Check | Expected |
|---|---|---|
| KL.0 | Setup | A Admin, holds the channel |
| KL.4 | Gateway with encryption on: a radio sends the `encrypted` form (plain Data bytes, channel hash = xor(name)) | Shown in the thread |
| KL.5 | Gateway with encryption off: `decoded`, channel = slot index 1, `channel_id` = the name | Shown in the same thread |
| KL.6 | The same `decoded` form named after an encrypted channel (LongFast) | Shown in no thread |
| KL.7 | The app sends | A radio subscribed to `msh/US/2/e/#` hears one packet in the `encrypted` form holding the plain text Data, channel hash = xor(name), on `msh/US/2/e/<name>/<node>` |
| KL.1 | A's settings page | The key row says anyone can read the channel; History warns "Anyone who knows the name can read this channel's history: it has no encryption.", is not stored and offers "Approve" |
| KL.2 | A approves notifications there | The row is `on` |
| KL.3 | A approves history | The header's cloud is the stored one, the bell is on |
| KL.8 | B adds a channel with the name and "No key" | The form warns that anybody who knows the name can join and read it; the thread opens |
| KL.9 | B's settings page | History "Kept on the server for its members." and notifications off for B, though B asked nothing |
| KL.10 | B turns notifications on; A sends a text, then a radio does | B is pushed once for A's, never for the radio's |
| KL.11 | B's thread | Nothing from before B joined |
| KL.12 | B reloads (it has heard the channel on the air by now) and is closed; A sends on Broadcast and then Direct, a radio sends an `encrypted` and a `decoded` text; B opens again | B loads the Broadcast, the radio's and the Direct text; the `decoded` one is not stored; still nothing from before B joined |

## 40-notification-trust: who may enable, skipped chats, one approval per service (`browser/40-notification-trust.mjs`)

Same stubbed Web Push as 38. A admin, B a new anonymous identity, never more than that. Where an earlier script on the stack approved LongFast's notifications, the admin takes that back first.

| ID | Check | Expected |
|---|---|---|
| NR.0 | Setup | A Admin, B Anonymous, permission not asked yet |
| NR.1 | B joins a link that says `notify=1` for a channel without the approval | It only offers a switch and says that an admin has to approve them; the browser has not been asked |
| NR.2 | B taps Done | The popup closes; the saved channel has `Notify: false`; no browser request (NR.2b: the admin has no request from B) |
| NR.3 | Reload, reopen the thread | No popup again |
| NR.4–NR.5 | A approves the chat meanwhile | On B the row is `muted` ("Off for me", own switch off), still no popup: what was left off stays off |
| NR.6 | B, whose browser was never asked, turns it on in the chat's settings | The switch is on and saved on; "Not allowed in this browser yet" (`allow`) with "Allow notifications in this browser."; no popup |
| NR.7–NR.8 | Another key has history approved for a channel of the same name and 1-byte hash; A, holding the other key, approves history | Refused: "A channel with this name and another key already has history on this server. For history here, make a new channel with another name and share its link."; still not stored |
| NR.9 | A approves notifications for the same channel | `on`: each service has an approval of its own |
| NR.10–NR.11b | B on LongFast (public default key), whose approval was taken back, asks | "Ask again"; the browser permission is requested at once; the row is `pending` with no button |
| NR.12 | The admin's request | "Notifications for LongFast" with B's node, and the warning that the default key lets anyone join and alert |
| NR.13 | The admin approves | B's row turns `on` without another tap; B is still Anonymous |
| NR.14 | A turns its own switch on; a radio's text, then A's | The radio's alerts nobody; A's reaches B once |
| NR.14b | B sends a text | A is pushed once: no sender has to be trusted |
| NR.15 | `webask` as the admin for a channel it shows no certificate for, and for a channel with no key named with an empty key | The first is refused, the second approved |

## 41-services-edges: taking back, a load cut off, no Services address (`browser/41-services-edges.mjs`)

A is the admin, B a new identity; both channels are on Broadcast, Web Push is stubbed.

| ID | Step | Expect |
|---|---|---|
| SE.1 | The channel's history and notifications are approved (B asks for notifications, the admin approves); A holds the channel with its switch already on and does not reload; A writes, then B | B is pushed for A's text and A for B's, never the sender |
| SE.2 | A takes both approvals back on the channel's page | B's open page follows with no reload: both rows say not approved and offer "Ask again" |
| SE.3 | The server's word and its files | Both `denied`; no file in `run/state/` holds the channel's PSK |
| SE.4–SE.5 | A radio and B write again | Nobody is pushed; the texts still arrive live |
| SE.6 | The admin's storage list (Connection → History) | It held the channel before and holds it no more: deleted at once, nothing new stored |
| SE.7 | 2,000 stored texts load again (the app's note of what it has is cleared, its stamp stays), 1.5 s a page; Services are killed after two pages | "Relay Services offline" |
| SE.8 | Chat meanwhile | A radio's text arrives, the app's goes out |
| SE.9 | **Radio safety:** a radio connected since before the load | One packet from the fake radio on that channel (the live text) and the app's own; none of the stored ones |
| SE.10 | Services start again | Recovers by itself, "Up to date" |
| SE.15 | The app is started by a tapped notification (`#open=c:<channel>`) | That chat is open; the link is gone from the address |
| SE.11–SE.13 | The app starts with an empty `RelayServices:Url` | Relay Services' Connection details says "Not set up" (`data-state` notsetup, grey row icon, no Reconnect); no Approvals, History or Notifications group, no sync, admin or offline row; no cloud or bell; no history, notification or approval section; chat works |

## 42-direct-delivery: a DM between two web apps is Direct (`browser/42-direct-delivery.mjs`)

Bob (A, the relay admin, localhost), Alice (B, 127.0.0.1), a third web client Sam (a browser context of its own on localhost, `RX_INIT` records every PUBLISH its relay connection receives) and a fake radio that listens as a gateway does (`keyless-radio.mjs` `listen`). A count is read over a window and a radio's DM sent as a control after it must be seen to arrive at both (`watch`, `isPki`, `isWeb` in `direct.mjs`).

| ID | Step | Expect |
|---|---|---|
| DD.1 | Bob and Alice have each sent a channel text (so each is heard live from a proven web app); Bob opens a DM with Alice from her node card | The header pill shows two arrows and says Direct (`direct-settings-button`, `data-mode=direct`), the placeholder is only "Type a message or send location", the settings page has Direct chosen and says "To Alice …'s web app". The admin then approves the DM's history |
| DD.2 | Bob writes; Alice opens the card | A request (Deny and Approve at the bottom, where the composer will be) holding the text |
| DD.3 | Alice approves | A DM, Direct on her side too, nobody switched anything |
| DD.4–DD.4b | Both write | Every own message is a Direct one (`data-mode=direct` on its status line; the line itself says what happened to it, not how it went); Bob's DM card keeps Alice's name as its title |
| DD.5 | **Window**: all of the above | The fake radio and the third web client received no packet on a `PKI` topic and nothing on `web/` |
| DD.6 | **Control**: a radio sends Bob a DM | The same two counters each read 1, so DD.5 could have moved |
| DD.7–DD.7b | Alice's app goes away (`goOffline` in `direct.mjs`: its relay and Services connections refused); Bob writes; a fresh browser with Bob's key (the other device) syncs (the DM's history is approved) | The text Alice has not saved is held for her and comes to the fresh browser (what both had saved is gone from the server): it shows as a Direct one (`data-mode=direct`); the card is titled with Alice's node id, never with Bob's name: a new device is served the channels from then on, so it has not heard of her |
| DD.7c–DD.7d | Alice's app comes back (`goOnline`); she writes | She gets the text from History; the fresh browser has her name |
| DD.8 | A radio that holds Alice's key (`--keyfile`) sends Bob a DM while the DM is Direct on his side | Shown, marked Broadcast |
| DD.9 | Bob opens the settings page and chooses Broadcast | Before it he was still Direct (a radio writing changes nothing); then `data-mode=broadcast`, "To Alice … over the mesh" |
| DD.10 | Bob writes | The radio and the third web client each get the packet; Alice's app shows it, marked Broadcast; Bob's line says "Delivered to recipient" |
| DD.11 | Alice answers | She was still Direct and answers so (marked Direct at Bob), and Bob is still on Broadcast: each side has its own mode |
| DD.12 | Bob chooses Direct again and writes | Alice shows it once, marked Direct; the radio and the third web client get nothing |

## 43-direct-link-requests: a link starts a Direct DM, a stranger's text is a request (`browser/43-direct-link-requests.mjs`)

Bob (A), Sam (C, own context, the observer), Alice (B, opened only after Bob and Sam have heard each other, so she has heard nothing), a fake radio listening.

| ID | Step | Expect |
|---|---|---|
| DL.1 | Bob: Settings, User, "Share my contact" | A link `…/#dm=…&t=…` |
| DL.2 | Alice opens it | The DM is open, the icon in its settings pill says Direct, and nothing is sent |
| DL.3 | She writes | Bob gets it with no request (a composer and the text), Alice's bubble is Direct |
| DL.4 | Bob answers | Alice shows it, Bob's bubble and settings are Direct: no one approved or heard anything first |
| DL.5 | **Window**: link to answer | The fake radio and Sam received **nothing at all** (no packet of any topic) |
| DL.6 | **Control**: a radio's channel text | Each reads 1 |
| DL.7 | Sam (no link) writes to Bob | A request: Deny and Approve, no composer, the text shown |
| DL.8 | Bob approves | A DM: Bob writes, Sam gets it |
| DL.9 | A radio's first DM; Bob denies | It is a request too; Deny deletes it and its card |

## 44-direct-off: how a message is sent belongs to the user (`browser/44-direct-off.mjs`)

Bob (A) and Dana (a browser context of its own) who have heard each other on LongFast, and a fake radio listening as a gateway does (`watch`).

| ID | Step | Expect |
|---|---|---|
| DO.1–DO.2 | Bob opens a DM with Dana and chooses Broadcast before writing anything | It started Direct; then the page says "To Dana Fox over the mesh" and the icon in the settings pill says Broadcast (`data-mode=broadcast`) |
| DO.3 | Dana writes (Direct, she has heard Bob) | Her status line and the icon in her settings pill are Direct |
| DO.4 | Bob opens it (approving the request if there is one) and Dana writes again | Both texts shown, marked Direct; he stays on Broadcast |
| DO.4b | Bob writes | The fake radio hears one packet on `PKI`; Dana's app shows it marked Broadcast; she stays on Direct |
| DO.5 | Reload | Bob is still on Broadcast |
| DO.5b | Bob chooses Direct and writes | Dana shows it marked Direct; the fake radio hears nothing |
| DO.6 | A node only ever seen as a radio sends a DM, Bob approves | Broadcast, Direct **locked**, and the page says "Only seen on a radio. Direct needs the web app." |

## 45-dm-confirm: a DM says whether the other device has it (`browser/45-dm-confirm.mjs`)

Bob (the relay admin) and Alice are two web apps whose DM is Direct, each in the shared profile of its origin so that a tab opened again is the same person; Sam is a third (a browser context of its own). A fake radio listening as a gateway does (`watch`) is counted over the web-app half, and a channel text sent after it must be seen to arrive. The radio half uses the tool's `dmwait` radio (`radioListen` in `lib.mjs`): it holds a key, answers the DMs sent to it as firmware does (`ack`, `nokey`, `silent`, one answer for each DM in turn) and prints what it got: whether the DM asked for an acknowledgment, its hop limit, the app's acknowledgment of the radio's own answer, and every NodeInfo sent to it.

| ID | Step | Expect |
|---|---|---|
| DC.1 | Bob writes to Alice, who has never heard of him | A request on her side (no text field); Bob's line stays "Relayed, not confirmed by recipient" (cloud with a check mark) |
| DC.2 | Alice approves | "Delivered to recipient", the person icon with a check mark |
| DC.3 | Sam writes to Bob; Bob denies | Not confirmed while the request waits and still not after Deny (a stranger never learns that the app got a text) |
| DC.4 | The admin approves the DM's history; a Direct text between the two open apps; Bob reloads | "Delivered to recipient" with the person icon, and the same after the reload (the status is saved with the message) |
| DC.5 | Alice's app is closed; Bob writes | "Relayed, not confirmed by recipient" |
| DC.6 | Alice opens her app (the history is approved) | She gets the text from history; Bob's line turns "Delivered to recipient" |
| DC.7 | Alice's app is closed again, Bob writes and closes his app; Alice opens hers (her confirmation is stored); Bob opens his | The confirmation comes with Bob's history sync: "Delivered to recipient" |
| DC.8 | The DM's header and text field | The settings pill shows the mode's icon (two arrows, `data-mode=direct`) and its label says Direct; the text field has no icon and the placeholder is "Type a message or send location" |
| DC.9 | A text is half written; a tap on the pill opens the DM's settings; Bob chooses Broadcast; back | The settings page opened; the icon (radio waves) says Broadcast at once and the half-written text is still in the field |
| DC.10 | Direct chosen again | The icon is Direct again, the text still there |
| DC.11 | A channel's thread (on Broadcast); a request's thread | The channel's pill shows the channel's own mode (radio waves), not a DM's; a request has no pill and no text field |
| DC.12 | **Window**: DC.1 to DC.11, then **control**: a channel text | The fake radio received nothing at all in the window (no confirmation, no history ack, no NodeInfo); the control reads 1 |
| DC.13 | A radio holding a key (`dmwait ... ack`); Bob writes to it | The DM asks for an acknowledgment (`want_ack true`); "Delivered to recipient"; the radio's own acknowledgment is answered once, at hop limit 0 |
| DC.14 | The radio stays silent (`silent`) | The radio got the DM with `want_ack`; Bob's line stays "Relayed, not confirmed by recipient" |
| DC.15 | The radio says it has no key for Bob (`nokey`) | "Not received" with the exclamation mark; the dialog says "{name} does not have your key yet." |
| DC.16 | Resend (the radio now acknowledges) | The same bubble says "Delivered to recipient" (one bubble with that text) |
| DC.17 | What the radio got | Two DMs, both with `want_ack`, two different ids (the resend has a new one), exactly one NodeInfo to the radio, and one acknowledgment at hop limit 0: of the radio's acknowledgment, which asks for one, not of its error |

How each row fails without this feature (from the code before it, not run on it): that code drops an `ack` and sends none, so DC.2, DC.4, DC.6 and DC.7 stay at "Relayed, not confirmed by recipient"; it sets no `want_ack` on a DM, so the `dmwait` radio of DC.13 to DC.17 never answers (DC.13 reads `want_ack false` and no acknowledgment, DC.15 never says "Not received", DC.16 never delivers, DC.17 sees one DM without `want_ack` and no NodeInfo); the settings pill has no mode icon and the placeholder names the mode, so DC.8 to DC.10 fail. DC.1, DC.3, DC.5, DC.12 and DC.14 are the negative rows: nothing confirmed what nobody could confirm, and nothing reached a radio; they also hold on that code and would fail only if a confirmation were wrong or leaked (DC.12's control guards the count).

## 47-reactions: reactions as Meshtastic sends them (`browser/47-reactions.mjs`)

Ann and Ben are two web apps on LongFast (on Broadcast), each in a browser context of its own (docs/reactions-plan.md). A fake radio reacts and replies as Meshtastic-Android does: the tool's `text --reply <id> [--emoji]` sends a text with `reply_id` (and `emoji = 1`), the id read from the bubble's `data-g`. Then a Direct DM between the two apps, with a fake radio listening as a gateway does (`watch`).

| ID | Step | Expect |
|---|---|---|
| RX.1 | Ben right-clicks Ann's channel message | The selection bar as before, and above the message the six quick reactions 👍 ❤️ 😂 😮 😢 🙏 and + |
| RX.2 | Ben taps 👍 | His chip is under the message at once, outlined as his; the selection ends |
| RX.3 | Ann's thread | The 👍 chip under her message, not hers, and no "👍" bubble |
| RX.4 | Ann taps Ben's chip | The same emoji from her: 👍 2 in both apps, now hers too |
| RX.5 | Ann taps her own chip | "Reactions" lists You and Ben, and says Meshtastic has no way to take a reaction back |
| RX.6 | The radio reacts ❤️ to the message | A ❤️ chip in both apps, no bubble |
| RX.7 | The radio replies to the message | The reply's bubble quotes the message and its sender |
| RX.8 | Ben taps the smiley at the end of the chips, types "ok", then 😂 | The message is selected and its + is a pulsing slot holding the keyboard's focus (no dialog, no visible field); "ok" leaves the hidden input empty and the hint says "Only an emoji can be a reaction"; 😂 is sent, the slot and quick row close, Ann gets it |
| RX.9 | Ann's conversation list | The LongFast card reads "… reacted 😂" (a reaction to her own message is the card's line) |
| RX.10 | Ben reloads | The chips are back (saved with the messages) |
| RX.11 | **Window**: Ben reacts 🙏 in their Direct DM | Ann gets it on `web/1/dm/react/…` and shows the chip; no `web/1/dm/text` was sent; the radio received no PKI packet |
| RX.12 | Ben selects the DM's message and taps +; taps empty space in the thread; selects it again and taps the message field | Each time the selection bar, the quick row and the waiting slot all go (tapping another message still adds it to the selection) |

How each row fails without this feature (from the code before it, not run on it): that code has no quick row or chips, so RX.1 to RX.5 and RX.8 to RX.11 fail; it shows the radio's ❤️ and reply as plain bubbles (RX.6, RX.7); an older relay refuses the `react` publish (RX.11).

## 48-replies: swipe to reply (`browser/48-replies.mjs`)

Ann and Ben are two web apps on LongFast, on Broadcast (docs/reactions-plan.md, Screens). Ben's page has touch emulation on and drags with DevTools touch events, as a finger moves. Then a Direct DM between the two apps, with a fake radio listening as a gateway does (`watch`).

| ID | Step | Expect |
|---|---|---|
| RP.1 | Ben drags Ann's message 30 px to the right, then 120 px to the left | No reply starts (too short; the wrong way) |
| RP.2 | Ben drags it 110 px to the right | "Replying to Ann …" with the message's text above the field, and the field has the focus (screenshot `rp-replying.png`) |
| RP.3 | Ben sends a reply | The bar goes; his reply quotes Ann's message at once, and Ann's app shows it quoted ("You") |
| RP.4 | Ann right-clicks Ben's reply and taps Reply in the selection bar; ✕; again, then Escape in the field | "Replying to Ben …" and the selection ends; ✕ and Escape each cancel it |
| RP.5 | The fake radio replies to Ben's reply, by its id | Ann's app quotes Ben's reply above it: the id is one a radio can answer |
| RP.6 | **Window**: Ben replies to Ann's Direct DM (selection bar Reply) | Ann shows it quoted; it went on `web/1/dm/text/…`, and the radio received no PKI packet |

How each row fails without this feature (from the code before it, not run on it): that code has no swipe to reply, no Reply button and no bar, so RP.2 to RP.6 fail (RP.1 holds: nothing starts).

## 49-location-share: sharing your location in a DM (`browser/49-location-share.mjs`)

Ann and Ben are two web apps whose DM is Direct (docs/location-share-plan.md). A fake radio listening as a gateway does (`watch`) counts what reaches a radio over the Direct share, and a fake radio that holds a key (`dmwait`, which prints the port, `want_ack`, and for a position its latitude, longitude and precision bits, of each PKI packet it reads) is the Broadcast peer. Location is allowed, denied or made unavailable in Ann's tab with DevTools (`Browser.setPermission`, `Emulation.setGeolocationOverride`; the app reads them at load, so the tab is loaded again after each change). The date rows move `Date.now` in the page (`window.__shift`), because our own messages are stamped with the page's clock. Screenshots at 412 and 1280 px go to the run folder as `ls-<name>-phone.png` and `ls-<name>-desktop.png`: `empty-composer`, `share-precise`, `share-approx`, `share-red`, `share-message-ann`, `share-message-ben`, `node-page`, `map`, `share-from-radio`.

| ID | Step | Expect |
|---|---|---|
| LS.0 | Ann writes to Ben, Ben approves | A Direct DM, both ends can write (setup) |
| LS.1 | The composer in the DM and in LongFast | DM: "Type a message or send location", Send enabled while empty, share mode offered. Channel: "Type a message", Send disabled, no share mode |
| LS.2 | Send on an empty field; the switch | Share mode opens with one row: the switch, on, beside "Share your precise location in this conversation" (the same line in a Broadcast DM, LS.10); Cancel and Send location, whose icon is the precise-position pin in place of the send arrow; the other person is not named. Off it says "Share your approximate location in this conversation" and the icon is the plain pin (LS.2b) |
| LS.3 | Cancel, then open again | The composer is back; the switch is on again |
| LS.4 | Type text, right-click Send; Escape; right-click and Cancel | Share mode opens with the text kept; both ways back leave the text in the field, unsent |
| LS.5 | Location blocked in the browser, Send location | The button turns red with the blocked reason, "Send location" again; no share message (LS.5b: Cancel leads back; LS.5c: allowed but the device has no position: red with the unavailable or the timeout reason, pressable again) |
| LS.6 | Location allowed with a fix, Send location | One share is sent, the composer turns back, Ann's thread says "You shared your location" (one line, no hint under it) |
| LS.7 | **Window** around LS.6 | Ben received exactly one `web/1/dm/text/…`, the radio nothing (a channel text sent after it is seen to arrive); Ben's thread shows "Ann … shared their location" |
| LS.8 | Ben taps the message | Ann's node page: Source "Shared in your messages with Ann …", Show on map (screenshot `node-page`) |
| LS.9 | Show on map, every channel unchecked in the Layers panel | Ann's marker is on the map; its popup says "Shared in your messages with Ann …" (screenshot `map`); LS.9b the node card in the list says the same |
| LS.10 | Ann shares to a fake radio, precise then approximate (Broadcast) | For each share the radio read a POSITION_APP then a TEXT_MESSAGE_APP, in that order, `want_ack` only on the text |
| LS.11 | Same | Precise: the fix at 32 bits. Approximate: 13 bits (no channel of Ann's broadcasts, so Meshtastic's default) at a coarser point |
| LS.12 | Same | The text is exactly `@!<Ann's node> shared their location` |
| LS.13 | **Window** over LS.10 | The app published four packets, all on `…/e/PKI/…`, none on `…/e/LongFast/…` |
| LS.14 | Ann's header pin and Position settings afterwards | The location switch is still off, the pin is not green, `location_sharing` not enabled |
| LS.15 | The radio Ann approved (LS.19) sends `dm --position` then the share text again | Ann's thread says "<Radio> shared their location" for both; with no channel checked its marker is on the map (screenshot `share-from-radio`) |
| LS.16 | A radio's channel text with `@!<Ben's node>` and an unknown `@!0badc0de` | "@Ben …" (accessible label "Node details: @Ben …") and the raw `@!0badc0de`; a tap on the first opens Ben's node |
| LS.17 | Ann sends a text with the page clock 26 hours back, then one now | Her first shows date and time (`12/17/2026 3:04 PM`), the second the time alone |
| LS.18 | Ben's sender line for Ann's message, then with Ben's page clock a day ahead | The time alone, then date and time |
| LS.19 | A radio Ann never wrote to sends `dm --position` then the share text; Ann unchecks every channel on the map, then approves | A request that shows the share message; no marker of the radio on the map while it waits, and none after approval |
| LS.20 | Ann deletes her DM with that radio (after LS.15 put its marker on the map); then a reload | With no channel checked the radio's marker is gone, also after the reload |
| LS.21 | Two presses on Send 150 ms apart with an empty field (Send turns into Send location under the same finger) | Share mode is open, "Send location" not busy and not red, no share message on either side. LS.21b: a press of Send location after that sends the share |
| LS.22 | A touch tap on Send, the button's width read frame by frame | No inline transition on the button; its first frame in share mode is still narrow and it widens into Send location, never near the full row |
| LS.30 | Keyboard closed (nothing focused): touch taps on Send (empty field), the precise switch, Cancel | Share mode opens, the switch turns, it closes; nothing takes the focus at any step (the keyboard stays closed) |
| LS.31 | Keyboard open (the text field focused): the same taps | The text field keeps the focus throughout (the keyboard stays open) |
| LS.32 | Share mode open with the keyboard open; a letter typed | Share mode closes, the letter is in the field, the field keeps the focus |
| LS.33 | Composer focused, keyboard up, then closed by Android's Back (simulated by the screen height); touch taps on Send and Cancel | After Back nothing has the focus; share mode opens and closes and nothing takes the focus (the keyboard stays closed) |
| LS.23 | A radio's channel text with `@!<node>` of a node nobody has heard of; then that node's NodeInfo, Ann staying in the thread | The bubble shows the `@!id`, then "@" and the name, without the thread being opened again |
| LS.24 | A radio's channel text with `@!<Ann's own node>` | Ann's bubble shows "@Ann …" |
| LS.26 | The composer measured closed, then in share mode | The field is where and as large as it was; Cancel and Send location are inside it, Cancel on the left; the send arrow is where it was; "Send location" is not cut off. LS.26b: the composer is a sheet across the full width (a 1px border from edge to edge, rounded top corners, square bottom ones) with the switch row above the field |
| LS.27 | Ben taps Ann's share message | Ann's node page opens scrolled to Position: the heading sits just under the page's bar |
| LS.28 | Ann taps her own share message (her location switch is off) | Her own node page at Position: the shared coordinates and Source "You shared this in a message", not "No position known" |
| LS.29 | Ann presses Show on map on her own node (location still off) | The map, with her own pin at the shared place; its popup says "(you)", the coordinates, "You shared this in a message" and the position's age, not "Last broadcast" (screenshot `own-map`) |
| LS.25 | A radio's channel text with `https://example.org/@!<Ben's node>/profile` and a mention of Ben beside it | One link whose text and `href` are the whole address; one mention, "@Ben …" |

How each row fails without this feature (from the code before it, not run on it): that code has no share mode, so LS.1 fails on the placeholder and the enabled Send (a DM says "Type a message", Send is disabled while empty) and LS.2 to LS.14 have nothing to open, press or read (no `conv-share-*` elements, no `conv-share` message, no position packet before the text); LS.15 fails because the text is shown as the raw `@!id shared their location` and the PKI position is recorded without a channel, so it is not on the map with no channel checked; LS.16 fails because `@!id` stays raw text with no button; LS.17 and LS.18 fail because that code shows `ToString("t")` for every message, whatever its day. LS.0 holds.

LS.26 to LS.28 came from the first day of use (docs/location-share-plan.md, "What the first day of use changed"): before the fixes the field moves up and changes size in share mode and "Send location" is cut off at 360 px (LS.26), the node page opens at its top (LS.27), our own node says "No position known" (LS.28) and has no Show on map, and the map has no pin of ours while location is off (LS.29).

LS.19 to LS.25 are the findings of the review of location sharing (docs/location-share-plan.md, "What the review of location sharing changed"), each seen by hand before it was fixed: before the fixes the stranger's marker is on the map (LS.19), the marker stays after the DM is deleted and after a reload (LS.20), the second press shares a precise location (LS.21), the button carries the inline `transform 0.15s` and its first frame in share mode is 352 px wide (LS.22), the bubble keeps the `@!id` until the thread is opened again (LS.23), Ann's own mention stays `@!id` (LS.24), and the address is a link to `https://example.org/` followed by a mention and plain `/profile` (LS.25). Two more findings have unit tests only: a Direct share sent again keeps its position (`MessageRouterLocationTests`; staging the failure needs a connection whose key the relay did not prove) and two reports of the same second show as one everywhere (`NodeDmPositionTests`; it needs two packets in one second).

## 50-view-restore: a page loaded again returns to the view the user left (`browser/50-view-restore.mjs`)

A phone drops a background tab and loads it again when the browser comes back. The view (tab, open thread, node, settings screen) is kept in the tab's session storage (`rm_view`, `Services/SavedView`) and restored once what the device keeps is loaded (`BackNavigation.RestoreView`). A channel's settings page holds a draft (position and map) and is not kept; a message's settings page is.

| # | Action | Expected |
|---|---|---|
| VR.1 | A channel thread is open with a message in it; the page is reloaded | The same thread is open, with the message |
| VR.2 | The browser's Back | The conversation list: the first screen is the step under the restored view |
| VR.3 | A node's details are open; the page is reloaded | The same node's details |
| VR.4 | The new channel page is open (a draft), opened from the conversation list; the page is reloaded | The conversation list, without the page: a screen that holds a draft is not kept |
| VR.5 | A new tab of the same site | The first screen; its session storage holds no view |
| VR.6 | A channel's settings page, opened from its thread; the page is reloaded | The thread, without the page |
| VR.7 | A message's settings page; the page is reloaded | The same page |
| VR.8 | A link starts the app in a tab that had kept a view; the user goes on to another conversation; the page is reloaded | That conversation is open |

Without view restore VR.1, VR.3 fail (every load starts on the conversation list) and VR.2 has nothing to go back from.

## 51-dm-cursors: a DM leaves the server once both apps have it (`browser/51-dm-cursors.mjs`)

docs/dm-history-cursors-plan.md. Bob (the relay admin) has his messages with Alice approved for history; Alice wears the network
gate of `direct.mjs` (`goOffline`, `goOnline`: her relay and Relay Services connections are refused and closed, so her app saves
nothing and posts no cursor). The server is observed through the tool's `webusage`, which reads the admin's storage numbers for the
conversation's two buckets (the key-pair bucket and the node-pair bucket, where a radio's packets are filed). A sender never hears
its own packet (no-local subscriptions), so the server never waits for a sender on its own packets: each leaves once the other
reader has saved it. The ids are `DK` (`DC` is 45's).

| ID | Step | Expect |
|---|---|---|
| DK.1 | Both apps online: Bob writes, Alice reads it and approves; the watch runs from before the text | Alice has the text; the key-pair bucket held 1 or more packets and then reads 0; how long that took sets the wait of DK.2 |
| DK.2 | Alice goes offline; Bob writes two texts; wait three times the clearing of DK.1 (at least 10 s) | Both texts are still on the server (the key-pair bucket holds 2 or more): they wait for Alice's cursor |
| DK.3 | Alice comes back | She gets both texts from the server |
| DK.4 | Alice has them | Both buckets read 0 within the timeout |
| DK.5 | A fake radio (a node with a NodeInfo) and Bob: he approves their history, writes to it, the radio sends him a DM | The key-pair bucket (Bob's text) and the node-pair bucket (the radio's DM) each held packets, and both read 0: Bob's cursor alone cleared them |
| DK.6 | `webstream --dm` with Bob's key and with Alice's key | Both are let in as members (exit 0) and page 0 packets |
| DK.7 | A fresh browser with Bob's key (a browser context of its own) syncs | None of the three texts, and no DM card for Alice |
| DK.8 | Bob's settings page of the messages, History row; "End" tapped, then Cancel | The confirm step before the approval said "The server holds a message only until every app in this conversation has saved it. Only the two of you can download it; it stays encrypted, but the server sees who sent it and when."; then "Kept on the server until both of you have it.", and "End" asks "The server deletes what it still holds of this conversation, for both of you. Messages on your devices stay. Either of you can ask again." |
| DK.9 | Alice's settings page of them | The same "Kept on the server until both of you have it.", nothing to ask or take back, "End" offered |
| DK.10 | LongFast's settings page (approved by Bob, or already from an earlier script) | A channel's words: "Kept on the server for its members.", "Anyone can read this channel's history: it uses the public default key.", no "End"; none of a message's |


## 52-hardening: what strangers can send and browsers can do (`browser/52-hardening.mjs`)

Found by the review of v0.2 and seen by hand before each was fixed. A logged-in radio may write any `from`, so the fake radio plays the
stranger. That a dialog holds the focus and Escape closes it is RB.19, on the Release build.

| ID | Check | Expected |
|---|---|---|
| HD.1 | A text on LongFast whose `from` is our own node number, from a radio | Not shown at all (before: as our own message); a text sent after it is there |
| HD.2 | A stranger's DM waits as a request; a radio sends the stranger a text "from us" | The request still waits (before: the forged text counted as our answer and let the stranger in) |
| HD.3 | A waypoint at latitude 95.5, then one at a real place | The map draws the real one, now and after a reload, with no map error (before: the saved waypoint broke the map for good) |
| HD.4 | The browser deletes the message database while the app runs; a text is sent | It is saved again (before: nothing was, until a reload) |
| HD.5 | A changed channel page ("Show markers on map"), Back, Discard | The page is left at once (before: it took a second Back) |
| HD.6 | A channel removed from its page, then Back | No editor (before: the page of the channel that took its slot) |

## 53-channel-modes: how a channel is sent in (`browser/53-channel-modes.mjs`)

docs/conversation-modes-plan.md §4.2, on a relay alone. A and B are new users with no saved channels; a fake radio listens on `msh/`
as a gateway does.

| ID | Check | Expected |
|---|---|---|
| MO.1 | A new user's conversation list | The channel "Default", "Direct", no number |
| MO.2 | A and B each write in it | Each reads the other's text; "Relayed" on the sender's side, "Direct" on the reader's |
| MO.3 | The listening radio | Nothing of either on `msh/` |
| MO.4 | A radio writes in the Direct channel | A shows it, marked "Broadcast" |
| MO.5 | A's thread, before and after | No line before; then "Radios do not get what you write." with "Send on Broadcast" |
| MO.5b | Where it stands; ✕; a reload | Under the header, over the messages. Dismissed, it is gone and stays away on this device, until A has sent on Broadcast there |
| MO.6 | B chooses Broadcast and number 2 | B's card says "Broadcast" and has the number 2 |
| MO.7 | B writes | The radio gets the text once |
| MO.8 | A, still Direct | Gets it once, marked "Broadcast"; B reads "Delivered to relay" |
| MO.9 | What A receives on `web/` meanwhile | No text of the channel |
| MO.10 | A writes, Direct | B, on Broadcast, reads it, marked "Direct" |
| MO.11 | The listening radio, the whole time | Nothing of A on `msh/` |
| MO.12 | Two names on one key | Two channel ids |
| MO.13 | A writes in the one | B has it there and not in the other |
| MO.14 | A tool member of each channel (`weblisten --channel`) | One message in the one, none in the other |

## 54-registered-broadcast: Broadcast needs an admin (`browser/54-registered-broadcast.mjs`)

docs/conversation-modes-plan.md §4.4, §4.5, §6, on a registered stack. A is the admin, B a member; a fake radio listens on `msh/`.
The admin's app also has another channel, approved with number 5.

| ID | Check | Expected |
|---|---|---|
| RB.0 | The stack | Its relay has Relay Services registered |
| RB.1 | B chooses Broadcast and number 5 | The request waits, the channel has no number, the page says B sends Direct until it is approved |
| RB.2 | B writes | The other member gets it Direct ("Relayed"), the radio nothing |
| RB.3 | The admin's list | "Broadcast for <channel>, number 5" |
| RB.4 | Denied | B reads "Not approved by the admin. You send Direct here." and "Ask again" |
| RB.5 | B writes | Still Direct, the radio nothing |
| RB.6 | B asks again (number 5), the admin approves | The channel has number 5 in B's app |
| RB.7 | The admin's app | The same number, although its other channel has it too, and keeps it |
| RB.8 | B writes | The radio gets it once, the member once, marked "Broadcast"; "Delivered to relay" |
| RB.9 | The approval is taken back | The number is gone in both apps |
| RB.10 | B writes | Direct, the radio nothing |
| RB.10b | The admin removes that no on the Connection page ("Remove") | It leaves the list, the server says nobody asked, and what B writes still goes Direct, the radio nothing |
| RB.11 | The admin pre-approves a channel on the Connection page, with number 3 | It is in the approved list with "Number 3" |
| RB.12 | B | Has number 3 at once, chooses Broadcast without asking, and the radio gets the text |
| RB.13 | Relay Services stopped, B writes there | "Broadcast failed, sent Direct"; the member has it Direct, the radio nothing |
| RB.14 | The status dialog | Sent as Broadcast, web apps sent, radios not sent, "The server could not check the approval.", Resend |
| RB.15 | Relay Services back, Resend | The radio gets the text; "Delivered to relay" |
| RB.16 | Both threads | The text once |

## 55-registered-radio: a radio writes to a web user (`browser/55-registered-radio.mjs`)

docs/conversation-modes-plan.md §4.3, on a registered stack. A is the admin, B the web user. The checks run twice: `RR` with a radio
whose node number comes from its key, `RR.old` with one that has a number of its own (firmware up to 2.7).

| ID | Check | Expected |
|---|---|---|
| RR.0 | The stack | Its relay has Relay Services registered |
| RR.1, RR.old.1 | The radio's message | Shown, as a request, with nothing to type in |
| RR.2, RR.old.2 | B approves the request | The text field is closed: "Messages to <radio> go over the mesh. An admin has to approve that.", "Ask the admin", and that the radio shows its message as not delivered |
| RR.3, RR.old.3 | The radio's two messages so far (`dm --await`) | No acknowledgment for either |
| RR.4, RR.old.4 | B taps "Ask the admin" | Waiting; the field stays closed |
| RR.5 | The admin's list | "Broadcast for …", no node number beside the keys |
| RR.old.5 | The admin's list | It also names the radio's node number |
| RR.6, RR.old.6 | The admin approves | B's field opens |
| RR.7, RR.old.7 | The radio writes again | It is acknowledged |
| RR.8, RR.old.8 | B answers (`dmwait`) | The radio reads the text; B reads that the radio has it |

## 56-registered-history: served from joining on; announce and position (`browser/56-registered-history.mjs`)

docs/conversation-modes-plan.md §4.4, §4.7, §7, on a registered stack. A is the admin, B joins a channel later. The channel is
approved for Broadcast and history. A further channel is approved but A sends Direct in it, and one is on Broadcast but not approved
and carries A's position.

| ID | Check | Expected |
|---|---|---|
| RG.0 | The stack and the approvals | Registered; approved in advance with the tool |
| RG.1 | Before B's app joins, a member who pages either side (`webstream`) | Nothing of what was written before |
| RG.2 | B joins, goes offline; a Direct text, a radio's text and a Broadcast text are sent; B comes back | B gets the three from the history, each once |
| RG.3 | Their marks | "Direct", "Broadcast", "Broadcast" |
| RG.4 | B's thread | Nothing from before B joined |
| RG.5 | A taps "Announce node" | "sent on Broadcast" for LongFast and the channel; "sent Direct, to web apps" for the other two |
| RG.6 | The listening radio | A's node info on those two channels only |
| RG.7 | The web members of the other two (`weblisten`) | They get it |
| RG.8 | A shares their location | A position in the channel nobody approved reaches its web apps; the radio hears none |
| RG.9 | That channel is approved | The position goes on the air by itself |

## 57-history-radios: history of what radios write (`browser/57-history-radios.mjs`)

| ID | Check | Expected |
|---|---|---|
| HR2.1 | Public key, all Direct, no radio heard yet: the admin approves the history | Kept, and nothing is said to be left out |
| HR2.2 | A radio writes while B is away, in a channel with the key and the hash of LongFast | B gets it from the history, in that channel and not in LongFast |
| HR2.3 | The same approval for a channel with a key of its own | Kept; `approvals.json` holds its Direct side only, not its name |
| HR2.4 | The admin's app is closed; a radio writes there and B's app hears it | B's app names the other side by itself: the one approval in `approvals.json` covers both; the settings page says nothing and offers nothing |
| HR2.5 | A radio writes while B is away | B gets it from the history |
| HR2.6 | The admin turns the history off | Nobody had asked the admin; one answer for the channel, a no for both sides; the server holds nothing any more of what web apps and radios wrote |
| HR2.7 | Approved again | Both sides at once; B gets a radio's next text from the history |

## 58-history-link: a channel link that gives history (`browser/58-history-link.mjs`)

docs/history-link-plan.md. A shares a position in a channel whose history is stored, writes a text, makes a link, writes another and closes the app.
HL.9 tries by hand what the server takes, with the tool.

| ID | Check | Expected |
|---|---|---|
| HL.1 | The share dialog opens | It says what a link will do; no link and no QR code yet, and nothing in the thread |
| HL.2 | "Create link" | The link has the server's stamp (`history=`, 32 characters); A's thread says "You shared a link" and that its history starts here |
| HL.3 | A's location | Sent again right after it |
| HL.4 | B opens the link while A is away | What was sent since is there and nothing older; the first thing in the thread is who shared the link |
| HL.5 | B's saved sync state, and the unread marks | A stamp of B's own for the same time; nothing is unread |
| HL.6 | B's map | A has its pin |
| HL.7 | A link without history, and one whose time was moved back | The channel is joined; nothing from before |
| HL.8 | Who joined with that one makes a link of their own, and somebody opens it | It begins when it was made: they cannot pass on what they do not have |
| HL.9 | Somebody new with the channel's key pages with: the link's stamp; none; the link's with an earlier time; B's own; random bytes; the link's for another channel | Only the first gives anything |
| HL.10 | The server does not answer while a link is made | "The server did not confirm the link", and the channel was told nothing; "Share without history" gives the plain link |
| HL.11 | Who is in the channel already, by a plain link, opens the history link; reload | What was sent since it was made, beside what they had |
| HL.12 | Two history links opened while Relay Services are away | Both wait; once they are back the earlier one counts |
| HL.13 | Share, before the server has said whether it stores the channel | No link while the dialog asks; without an answer a plain link that says it gives no history; once the server has answered, "Create link" |
| HL.14 | Somebody whose browser stopped allowing their location over a minute ago makes a link | The channel hears of the link; the old location is not sent |
