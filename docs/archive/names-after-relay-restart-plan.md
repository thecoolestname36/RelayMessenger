# Plan: announce our names again after a relay restart

Status: built (2026-12-13). Client only (`RelayMessenger.Client`); no relay or protocol change.

Changed after building: `_namesSending` became channel id → (latest packet id, names), as the queue keeps one waiting
NodeInfo per channel. Per packet id, a replaced packet's claim lingered (names changed and back while offline sent the
middle names) and confirming an in-flight packet dropped the claim of a newer one queued behind it (the relay kept the
middle names until the next change or restart). Now a claim is skipped only when the channel's latest claim has the same
names, and only the latest packet's confirmation is saved. Tests: `NamesChangedAndChangedBack_*`.

## Problem

The relay stores history in memory only, so a restart loses every NodeInfo it held. Our NodeInfo reaches a non-primary
channel only before the first text there since our names changed (`AnnounceNamesOnAsync`), and that is remembered for
good in localStorage `mesh_channel_names`. After a relay restart, a new install (or anyone streaming the history) sees
our texts and positions on that channel with no names.

Seen on prod (2026-12-13): the relay restarted at 06:17 UTC; channel Whiskey held 19 packets, and senders who had not
sent a NodeInfo there since then showed as bare node ids on a new install.

## Rule

Before a text, resend, position broadcast or waypoint on a channel, queue a NodeInfo on that channel first when either:

- our names (or node) differ from the ones last confirmed there (as today), or
- the relay start (`IMqttService.RelayEpochMs`, from the CONNACK) differs from the one saved with that confirmation.

When `RelayEpochMs` is null (not connected yet, or an old relay), compare names only: today's behaviour.

Noise budget: at most one NodeInfo per channel per relay restart (or name change), and only on channels we send on.
Out of scope: replies to position requests, DMs, radios (firmware announces on its primary; that is the operator's
choice), and a channel becoming stored after we already confirmed this epoch (it heals at the next restart or name change).

## Changes

All in `RelayMessenger.Client/Services/MessageRouterService.cs` unless noted.

### 1. Saved format (`MeshIdentityService`)

- `mesh_channel_names` becomes `channel id → { Names, Epoch }`. Add a small record, e.g.
  `public sealed record ChannelNames(string Names, long? Epoch);`, with short JSON names if the existing code style uses them.
- `GetChannelNamesAsync` / `SetChannelNamesAsync` use `Dictionary<string, ChannelNames>`.
- No migration: the old `string` values fail to deserialize, and `GetChannelNamesAsync` already returns empty on
  unreadable data. Each channel then resends once. (Project rule: not in production, no compat code.)

### 2. In-flight tracking: drop `_namesQueued`

`_namesQueued` is never cleared, so once a page load has sent our names on a channel, it blocks every later check in
that page load, including after a relay restart. Remove it and use `_namesSending` (packet id → channel, names) as the
in-flight list.

`ClaimNamesAsync(channel, me, packetId, always)`:

```
epoch = _mqtt.RelayEpochMs
if !always:
  if _namesSending has any value == (id, names)                 → return false   // on its way
  if confirmed[id] is { Names == names } c
     && (epoch is null || c.Epoch == epoch)                      → return false   // the relay has it
_namesSending[packetId] = (id, names)
return true
```

### 3. Confirm (`ConfirmNames`, called from `OnOutboundSent` for `NodeInfo` and `ChannelNodeInfo`)

```
if !_namesSending.Remove(packetId, out sent) or names not read → return
remove every other _namesSending entry with Channel == sent.Channel
confirmed[sent.Channel] = new ChannelNames(sent.Names, _mqtt.RelayEpochMs)
drop channels no longer in the list (as today); save
```

- The epoch read at confirm time belongs to the relay that acknowledged (and stored) the packet. A NodeInfo that
  waited across a restart is confirmed with the new epoch; one acknowledged by the old relay just before it died
  keeps the old epoch, so the next send resends once.
- Clearing the whole channel matters: the `OutboundQueue` keeps one `ChannelNodeInfo` per slot (the channel) and a
  newer one replaces a waiting one with a new packet id (`OutboundQueue.Enqueue`), so the replaced id is never
  confirmed. Without this its entry would block the channel until a reload.
- Known leftover (accepted): the queue can give up on a state packet after `MaxConnectedFailures` without any event;
  that channel stays blocked until a reload, as today.

### 4. Primary channel

`SendNodeInfoAsync` keeps `always: true`. Its confirm now saves the epoch too, so the start or 3-hour announce after a
restart counts as sent on the primary and a text there adds nothing.

### 5. Triggers

- `SendTextAsync` and the resend path already call `AnnounceNamesOnAsync`: unchanged.
- `SendPositionAsync`: after `EnsureParticipatingAsync`, call `AnnounceNamesOnAsync(channel, me)` before enqueuing the
  position (only when it actually sends, i.e. after the existing `return false` checks).
- `SendWaypointAsync`: the same, on the waypoint's channel, before enqueuing it.
- Order on a first-ever send stays: participation NodeInfo (primary), then the channel NodeInfo, then the packet.
  On the primary the second one is suppressed, because the participation announce already claimed those names
  (`always: true` claim puts them in `_namesSending`).
- Update the `AnnounceNamesOnAsync` summary comment (texts only → texts, positions, waypoints; after a relay restart).

## Tests (`RelayMessenger.Client.UnitTests/PositionRequestTests.cs`, section "Our names on the channels we write on")

The `Rig` mocks `IMqttService`; add `Mqtt.SetupGet(m => m.RelayEpochMs).Returns(() => epoch)` with a mutable field.
Existing tests there must pass unchanged (they leave the epoch null = today's behaviour).

1. `AfterARelayRestart_TheNextTextOnAChannel_IsPrecededByOurNamesAgain`: epoch 1, text on Private (names + text);
   text again (text only); epoch 2; text (names + text).
2. `AfterARelayRestart_ASavedConfirmation_FromTheOldRelay_IsResent`: as `TheNamesAChannelHas_AreRememberedAcrossAReload`
   but the second page load sees a different epoch, so it sends names + text; with the same epoch, text only.
3. `WithTheSameRelayStart_NamesAreNotSentAgain`: several texts with one epoch send the names once.
4. `WithNoRelayStartKnown_OnlyANameChangeResends`: epoch null throughout behaves as today.
5. `TheFirstPositionAfterARelayRestart_IsPrecededByOurNames_TheNextIsNot`: broadcast channel Private; position,
   position, epoch change, position: `<names>`, pos, pos, `<names>`, pos.
6. `AWaypoint_IsPrecededByOurNames_OncePerRelayStart`.
7. `AReplacedNamesPacket_DoesNotBlockTheChannel`: offline, two texts (names queued once, replaced or not), reconnect,
   all confirm; then an epoch change still resends.
8. `OldSavedNamesFormat_IsReadAsEmpty`: a stored `{"id":"!x|A|B"}` value reads as empty, so the next text resends.

`NamesThatDidNotGetOut_AreNotSavedAsKnown` (3 queued: names once, then both texts) must still pass: the second text is
blocked by the in-flight check.

## Docs

- `RelayMessenger.Client/AGENTS.md`, the "Names per channel" bullet: names and the relay start are saved per channel;
  a NodeInfo precedes the first text, position or waypoint on a channel since our names changed or the relay restarted;
  no DMs or position replies.
- `docs/architecture.md`, the `MessageRouterService` `StartAsync` bullet: the same in one sentence.
- Delete this plan once built, or move it to `docs/archive/`.

## Verify

```bash
dotnet build RelayMessenger.sln --nologo -v normal
dotnet test RelayMessenger.Client.UnitTests/RelayMessenger.Client.UnitTests.csproj --nologo -v normal
```

This touches saved preferences and identity-adjacent state, so run the regression suite before committing
(`RelayMessenger.RegressionTests/scripts/run-all.sh`, see its AGENTS.md). Do not commit or push unless asked.
