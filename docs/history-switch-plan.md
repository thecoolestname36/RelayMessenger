# History: a load switch and a keeper button

> **Replaced in part by [conversation-modes-plan.md](conversation-modes-plan.md) §6** (built 2026-12-23): the Keeper button and leases are gone; history is asked of an admin. **The load switch is gone too** (user, 2026-12-24): history is on or off for a whole conversation and everybody in it (§7 there).

Status: **built.**

Parts replaced by `docs/history-sync-plan.md` are marked below (what loading off does, the watch limit, Implementation §2). The two controls, the starting point and releasing on change stand.

## Goal
Two separate controls per conversation (channel or DM):
- a **load switch**: whether this device loads the stored history;
- a **keeper button** (bookmark): whether you ask the relay to store it.

Matching cloud icons. The controls move into a settings page: the channel's, and a new one for DMs. They replace today's
"Keep history" switch and the history popup.

Client only. No server, protocol or relay-state change: it uses the existing `lease.add`, `lease.remove` and
`access.request`. Radio safety is unaffected: history still leaves the relay only in answer to a web session's history request (`history.stream` since `docs/history-sync-plan.md`).

## Behaviour

"Stored": the admin keeps the channel, or at least one keeper keeps the conversation. Every member of the conversation can load it (at first anyone could; membership came with `docs/no-server-keys-plan.md`).
Keeping needs approval: the admin approves a person, who can then keep any conversation. DMs can only be kept by the two
people in them. When the last keeper goes (and the admin does not keep it), the history is deleted.

### Load switch (this device only)
Label: **Load history**. **On unless you have turned it off.** No approval, no confirm, no relay call.

| Look | When | Tapping it |
|---|---|---|
| On, bright green | Stored, this device loads it | Stops loading |
| Off, muted green | Stored, you have turned it off | Starts loading |
| Off, grey, disabled | Not stored, or unknown (offline) | Nothing |

A disabled switch keeps your saved choice; showing it as off never writes "off".

### Keeper button
Label: **Keeper**. **Changes only when you tap it**: the app never makes you a keeper on its own.

| Look | When | Tapping it |
|---|---|---|
| Yellow bookmark, outline (`bi-bookmark`) | You are not a keeper | Approved or admin: makes you a keeper, starting storage if needed. Not approved: asks the admin |
| Dimmed, "Waiting for approval" | Your request is pending | Nothing |
| Dimmed, "Offline" | Unknown (not connected, or no status yet) | Nothing |
| Green bookmark, filled (`bi-bookmark-fill`) | You are a keeper | Stops keeping |

**Tapping yellow**
- Confirm step first, with today's text and privacy warning (`HistoryNotice.KeepPrompt`).
- Also turns the load switch on. If loading was off, that sets a new starting point as any off-to-on does (see "What
  loads"), so history stored before the tap is not loaded. Accepted: the rule stays the same for every way of turning on.
- Not approved: approval creates the keep and the button turns green. If denied, it is yellow again with "Not approved by the
  relay admin. Tap to ask again".
- Available on an admin-kept channel too: your keep holds the history if the admin later stops.
- If the call fails, nothing changes and the error is shown.

**Tapping green**
- If the admin does not keep the channel: confirm first, "If no one else keeps it, the history is deleted." The app cannot
  tell whether you are the last keeper, so it asks every time.
- The load switch is not changed: you can go on loading what others keep.
- If the call fails, nothing changes and the error is shown.

The two are otherwise independent: a keeper can turn loading off and stays a keeper. Both act at once; neither is part of a
Save. Messages saved on this device are never touched by either.

### Status line
Today's wording (`HistoryNotice.Toggle`): kept by the relay admin, stored, stored by another user, not stored, waiting for
approval, not approved.

### Cloud icon (channels and DMs, the same everywhere)
It follows the load switch, not the keeper button.

| State | Icon |
|---|---|
| Stored, loading it | `bi-cloud-check-fill`, green |
| Stored, loading turned off | `bi-cloud-check`, green |
| Not stored, or unknown (offline) | `bi-cloud-slash`, grey |

### Channel thread header
The separate cloud button goes. The settings pill becomes **cloud, location pin, gear** (no pin when position is off, as
today). The whole pill opens channel settings, and its label includes the history state.

### Channel settings: new History section
The load switch, the keeper button next to it, the status line, confirm steps and privacy warning. For a new channel, or
while the name or key has unsaved changes, the section is disabled with "Save the channel to change history settings": the
relay identifies a channel by name and key.

### Direct message settings: new page
The same flow as a channel:
- The DM thread header loses its cloud button and popup and gets a settings pill with **cloud and gear** (no location pin).
  The whole pill opens the page, and its label includes the history state. The encryption lock stays as it is.
- The page has a title bar with Back and the other person's name, and the same History section as a channel: load switch,
  keeper button, status line, confirm steps and privacy warning.
- No Save button: everything on it acts at once.
- It opens only from the DM thread: there is no list of DM settings under Settings.
- Back returns to the thread, as from the channel editor. If the thread is deleted meanwhile, the page closes.

### What loading off does
> **Replaced by `docs/history-sync-plan.md`** for the first two bullets and the paragraph below them: nothing is fetched by opening, reconnecting, "Load earlier" or the map any more (there are none). Loading off takes the conversation out of the sync set (`history.set` with `load` false), so the relay streams nothing for it and its holes are dropped. There is no activity dot.

- ~~Opening the thread, reconnecting, "Load earlier" and the map do not fetch that conversation (the map: channels only).~~
- ~~No "new on the relay" dot for it.~~
- Live messages arrive and are saved as usual, and messages already on the device stay.
- Node names, positions and public keys that only history would bring are missing until heard live.

~~The map keeps pulling history for checked channels that have loading on.~~ (Replaced: the map fetches nothing.)

### What loads
- **Never turned off:** everything the relay has stored.
- **Turned off and on again:** that moment is a new starting point. History from before it is never loaded, not on opening,
  "Load earlier", the map or after a reconnect.
- Removing and re-adding a channel clears your choice and starting point. Deleting a DM thread does not.
- A rename or key change (editor or invite) makes a new conversation on the relay: the starting point is cleared and the
  load switch keeps its position. The same for DMs when your own key changes (your node number changes with it).

### Removing, renaming or re-keying a channel
Your keep is released first: you could no longer reach its button. This covers the editor's Remove and Save (rename or new
key) and replacing a key from an invite link.
- Said before it happens, like tapping green: the editor's "what a save will do" line, the Remove confirm and the invite's
  "Replace the key of "X"?" dialog add "Your keep on the relay is released; if no one else keeps it, its history is
  deleted." Shown whenever you are approved or admin (the app may not know whether you keep it).
- Sent whenever you are approved or admin and connected, without relying on a cached status: releasing a conversation you
  do not keep is harmless (the relay answers with its status).
- Best effort with a short wait (5 s, like the reinstall withdrawal): if the relay cannot be reached or does not answer,
  the change goes ahead and the keep stays until you remove it in Connection → History or an admin clears it.

### Known limits (accepted)
- History is deleted when the last keeper stops, even if others are loading it.
- Keeps never expire: a keeper who stops using the app holds theirs until an admin clears it.
- The load switch is per device. The keeper button follows your identity key, so it matches on every device with that key.
- The keeper button follows the identity key, so releasing on a rename, key change or removal also ends the keep for your
  other devices with that key that still have the old channel.
- One request can be pending per person: asking about another conversation replaces it, and the first button turns yellow
  again (~~the client clears its own "pending" on the others: the relay only tells sessions watching that conversation~~; replaced by `docs/history-sync-plan.md`: the relay pushes `history.status` for every conversation in a session's set, so the replaced request's status arrives by itself).

## Implementation

### 1. Saved choice: `Services/ChannelService.cs`
- `ChannelConfig` gains `LoadHistory = true` and `HistoryFromMs` (the starting point in relay time, null = none). Existing
  saved channels load as on with no starting point.
- A setter that saves at once (like `SetShowOnMapAsync`). Turning on after off sets `HistoryFromMs` from the relay's clock
  (`IMqttService.RelayClockOffset`), never the device's alone.
- Reorders and the editor's Save keep both values: each saves the channel's current record, not a copy taken when the page
  opened. A rename or key change (editor or invite) keeps `LoadHistory` and clears `HistoryFromMs` (a new conversation
  id). Invite links never carry them.
- DMs have no saved record, so their choice and starting point go in a new small localStorage entry,
  `history_dm_choice`, by the other node's number (validated on load; only non-default entries are saved). A change of
  our own key clears every DM starting point.
- Nothing about keeping is saved: the relay's status says whether you are a keeper.

### 2. Loading and keeping: `Services/RelayHistoryService.cs`
> **Replaced by `docs/history-sync-plan.md`**, except the starting point rule, keeping (add, remove, request) and releasing on change, which stay in `RelayHistoryService`. Fetching, `OpenAsync`, `WatchAsync`, `LoadMapAsync`, `HasActivity` and the summary refresh are gone: `HistorySync` sends the set (`fromMs` is the starting point), streams the holes and gets statuses by push. What follows is the original text.

- One test, "does this device load this conversation, and from when?", answered from the channel's settings or the DM
  entry.
- Open: still send `history.watch` (the cloud and button need the status) and skip the fetch when loading is off.
- With a starting point, every fetch (first page, gap, "Load earlier", map) asks for nothing older (`SinceMs`), "Load
  earlier" stops there, and the summary counts the activity dot from no earlier than it.
- Loading off: no `CanLoadEarlier` / `LoadEarlierAsync`, `LoadMapAsync` skips the channel and does not record it as loaded,
  `HasActivity` is false. Turning it off forgets what this page load had loaded for that conversation (`_loaded`,
  `_hasMore`, `_mapLoaded`), so turning it on again starts from the starting point, not from an old range (no "Load
  earlier" that finds nothing, no gap fetch from before the starting point). Turning it on loads right away.
- Keeping uses the existing add, remove and request calls. A successful request clears "pending" on every other
  conversation's cached status (the relay replaces the earlier request but only tells sessions watching it).
- Releasing on remove, rename and key change: a new `ReleaseForChangeAsync(conversation id)` sends `lease.remove` when
  `CanLease` and connected (not gated on a cached `Mine`) with a short timeout (`ReinstallTimeout`, 5 s), and never
  fails the change. Called with the **old** id before the change is saved, by the channel editor (Remove, Save with a
  rename or new key) and by the invite flow (`ChannelJoinDialog` before `JoinAsync` replaces a key).
- Settings pages watch their conversation while open: a new `WatchAsync(key, owner)` sends `history.watch` without
  fetching (same queue, owner rule and reconnect handling as `OpenAsync`), and `CloseAsync(owner)` on leaving. Opening a
  settings page unmounts the thread (its watch closes), and the relay pushes status only to watchers, so without this a
  denial, an admin keep or another keeper leaving would not show while the page is open. Back to the thread opens it
  again as today.
- Live messages need no change: the router subscribes to the whole region, so every channel and DM arrives while the app
  is open.
- The watch's answer gives both settings pages a fresh status when they open (no history is fetched); pushes keep it
  current while they are open, and every action answers with the fresh status too.
- Refresh the summary when the channel list changes. A channel that is not fetched would otherwise have no status after a
  key change until the next reconnect.

### 3. Rules and wording: `Services/HistoryNotice.cs`
Replace the single toggle rule with:
- the load switch: position, color, enabled (from status and the saved choice);
- the keeper button: look, enabled, what a tap does, whether it confirms (from status and access); "Waiting for approval"
  and "Offline" are separate states with their own wording and `aria-label`;
- the release warning for remove, rename and key change (editor and invite dialog);
- `CloudIcon(status, loading)`, replacing the who-keeps-it rule: used by both header pills and the map.

### 4. UI
- New shared component for the switch, keeper button, status line, confirm steps, busy and error states and the warning,
  used by the channel editor and the DM settings page. It replaces the code now in `ConversationsView`.
- `Views/Settings/ChannelEditor.razor`: the History section; the release warning in the save line and the Remove confirm;
  release before Remove and before a Save that renames or re-keys.
- `Shared/ChannelJoinDialog.razor`: the release warning on "Replace the key of "X"?", and the release before the join.
- New `Views/Settings/DirectSettings.razor`: the DM settings page.
- `Services/AppNavigationState.cs`: open and close it as the channel editor is, remembering the tab it came from (also when
  opened from the chat docked on the map), and add it to `NavStep` so the browser's Back button works.
- `Views/ConversationsView.razor` (+ `.css`): cloud inside the pill (`channel-history-cloud`); a pill for DMs too; remove the
  cloud button and the history popup; size `.conv-pill` for two or three icons.
- `Views/MapView.razor` (+ `.css`): the shared icon and colors in the Layers panel (grey even when stored today).
- Switch styling for muted green "off". The keeper button is a real button with an `aria-label` saying its state, so it does
  not rely on color.
- `Views/HistorySection.razor` (Connection tab; formerly `Views/Settings/HistorySettings.razor`): update the help for the two controls and where to find them.

## Tests

### Unit
- `HistoryUiTests`: the load switch, keeper button (waiting and offline apart) and icon tables; the release warning.
- `RelayHistoryService` loading off: watch sent and no fetch (open and reconnect); no "Load earlier"; map skips the
  channel; no activity dot. Turned on again: nothing older than the starting point is fetched or offered, also after the
  conversation had been loaded earlier in the same page load (gap fetch and "Load earlier" start at the starting point).
  The same for DMs.
- Keeping: nothing adds a keep without a tap; tapping yellow turns loading on; releasing leaves loading as it was; a failed
  call changes nothing; a new request clears "pending" on the others.
- Releasing on change: `lease.remove` with the old id on channel removal, rename, editor key change and invite key
  replacement; sent with no cached status; not sent when anonymous or offline; a relay that does not answer within the
  short timeout does not block the change.
- Settings watch: opening a settings page sends `history.watch` and no fetch; a status push updates it; leaving closes it
  only if the page still owns the watch; reconnect re-watches.
- `ChannelService`: default on, saved and reloaded, kept through reorder and editor Save; rename and key change (editor and
  invite) keep the switch and clear the starting point.
- DM entries: saved and reloaded; unreadable stored data means the default; our key change clears the starting points.
- Navigation: the DM settings page opens, goes back to the thread and is restored by Back, like the channel editor.

### Regression
- `lib.mjs`: `keepHistory` uses the keeper button on the settings page, for channels and DMs.
- `02-access`: update AC.2b, AC.2c, AC.3, AC.10 and AC.10b for the pill, the settings section and the two controls.
- `03-radio` RA.7–RA.8 keeps a DM: update to the DM settings page.
- `lib.mjs`, `02-access.mjs` and `03-radio.mjs` are the only scripts that use the popup (`history-button`,
  `history-dialog`); check again with `rg` before editing.
- `19-map-channels`: cloud icons and colors in the Layers panel (MX.5e).
- New checks: the switch and button looks; a not approved user loads stored history without asking, and tapping the
  bookmark reaches the admin; joining a stored channel adds no keep; loading off means the thread and map load nothing
  while live messages arrive; on again does not bring back older messages, and later ones load; the confirm when releasing
  a keep; the last keeper releasing turns the switch grey for another user who has that thread or its settings page open
  (watching), without a reload; a denial shows on the open settings page; renaming a kept channel warns, releases the
  keep and the new name starts with no starting point; replacing a key from an invite warns and releases; the DM
  settings page and its Back, also from the chat docked on the map.
- Screenshots of both headers and both settings pages at phone and desktop widths.

### Run
Build with no warnings, all unit tests, then the full regression run (required for changes to history and saved
preferences).

## Docs to update
`RelayMessenger.Client/AGENTS.md` (threads, channel editor, DM settings, navigation, map layers, history service),
`docs/history-plan.md` §6,
`RelayMessenger.RegressionTests/REGRESSION.md`,
`RelayMessenger.RegressionTests/AGENTS.md` (mentions `history-button` and `history-dialog`).

## Not included
- A relay change.
- Automatic keeping.
- Anything on the DM settings page besides history.
- Expiring unused keeps.
- A cloud or bookmark on the channel cards in Settings → Channels.
