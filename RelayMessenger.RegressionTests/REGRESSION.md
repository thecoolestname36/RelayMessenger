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
| LO.4 | Header location icon while off | Its label says a tap shares the location |
| LO.5 | Tap it (permission granted) | Sharing turns on and is saved; the view does not change |
| LO.6 | Tap it while on | Opens Settings → Position |
| LO.7 | Sharing off, site blocked, tap it | The browser refuses; the icon shows Blocked |
| LO.8 | Tap it while Blocked | Asks again, then Settings → Position shows how to allow it |

## 08-map-chat: the conversations docked on the Map tab (`browser/08-map-chat.mjs`)

Browser A, phone-sized, then 1280 px wide. The stack has no Google Maps key, so only the layout and the chat are
checked; the map's node popup (Message button) is manual.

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

## Not covered yet (manual)

- A real radio: the fake radio speaks the same protocol, but nothing replaces one real device over TLS.
- The node popup's "Message" button on the Google map (needs a Maps key): with the chat docked it opens the DM in the pane, otherwise in Conversations; disabled until the node's public key is known.
- Waypoints, map overlays, position sharing with a real fix (headless Chromium has no location), and the 3D map.
- Two tabs over plain http (no Web Locks): a known limitation, not guarded; the app only warns (TB.10).
- The system share sheet (Share… on a phone) and the clipboard (Copy link): headless Chromium has neither for real.
- An invite link opened while the app runs in another tab: the waiting tab keeps the link until "Use here".

## Adding a check

Add it to the script whose state it needs, with the next ID in that group, and add a row here. A new area gets a new
`NN-name.mjs` (run-all.sh runs `browser/[0-9][0-9]-*.mjs` in name order) and a new section. Keep checks independent of timing
where possible: `page.waitFor(expr)` instead of long sleeps.
