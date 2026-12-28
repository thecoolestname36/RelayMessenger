# Delivery confirmation for direct messages

> **Replaced in part by [conversation-modes-plan.md](conversation-modes-plan.md) §4.3** (built 2026-12-23): no text is dropped for arriving the other way, so there is no `mode` notice and no "Not received" for that reason.
> Since 2026-12-23 a pin sent by message is confirmed by the same rules as a text (§4.8 there, Q63).

Status: **built**. Written 2026-12-17 after the first test of Direct messages with real radios; extended the same day to
Direct messages.

## Goal

A direct message (DM) says whether the other person's device got it, whichever way it went: over the mesh (Broadcast) or
between two web apps (Direct). At first every DM ended at "Relayed, not confirmed by recipient", whether it arrived or not.

Seen in the test: a radio did not hold the web app's key. Two DMs to it were lost, a third arrived after the key was
exchanged, and all three showed the same status. The other way round it works: the web app acknowledges a radio's DM, and the
radio shows "Delivered to recipient".

**Delivery, not reading.** A confirmation means that the other device has the message. Nothing says that somebody read it;
Meshtastic has no read receipts either. Channel messages are out of scope: a channel has no single recipient.

This takes the place of "Delivery receipts (shelved)" in [direct-delivery-plan.md](direct-delivery-plan.md).

## One status line for both ways

The words are the Meshtastic Android app's.

| What is known | Status line | Resend |
|---|---|---|
| the other device confirmed it | "Delivered to recipient" | no |
| nothing yet, or never | "Relayed, not confirmed by recipient", as today | no |
| the other device said it could not take it | "Not received", with the reason in the dialog | yes |
| the relay did not answer (since 2026-12-28) | "Unconfirmed" | yes, and only by the user |

- **A status only moves up.** A confirmation that comes late still counts, also after "Not received". Nothing takes
  "Delivered to recipient" back.
- **Only the addressed person's confirmation counts**: from the node (Broadcast) or the key (Direct) the DM went to.
- A confirmation beats the relay's state: a text that still waits for the relay's answer, or was given up, no longer does
  once the other device confirmed it.
- A confirmation can arrive before the text it is about is on this device (history comes newest first), or before the
  relay's own answer to the send was handled. It is kept and applied then; the key of a Direct confirmation is kept with it
  and checked when the text arrives. Only a confirmation is kept this way, not a refusal: an old refusal may be about a text
  that was sent again since.
- The status is saved with the message (`Receipt`: none, delivered, ignored, needs key, unreadable).
- **The icons are the Meshtastic app's too**: a person with a check mark for "Delivered to recipient", the cloud with a check
  mark for "Relayed, not confirmed by recipient", the exclamation mark for "Not received". The line no longer says how a
  message went; the dialog that a tap on it opens still does ("Sent Direct", "Sent as Broadcast"). This changes the status
  line of the first build.

## Direct or Broadcast shows in the settings button

In a DM the mode's icon (`ModeIcon`, green: two arrows for Direct, radio waves for Broadcast) stands in the settings button at the
top right, between the history cloud and the bell, where a channel has its location pin. The chat's settings page shows the same
two icons. The words "(Direct)" and "(Broadcast)" left the placeholder. (The cloud the first build drew around the icons meant that a message
had been relayed; nothing here says that any more, so it is gone.)

- It follows the mode at once.
- A tap on the button opens the DM's settings, where the Direct switch is.
- A text that is being written survives that: it is there again when the same chat comes back.
- The button's accessible name and `title` name the mode: "Direct message settings · Direct · …".
- A channel has no such icon, and neither has a request that waits (it has no settings button).

The first build had the icon at the left inside the text field (option 2 of [mock-mode-options.png](images/dm-confirmation/mock-mode-options.png),
which still shows the clouds); it moved to the settings button before this build was final.

## What Meshtastic does

Read in the local checkouts. Firmware and protobufs are development branches. The radio's three answers below are also in
the released firmware 2.5 to 2.8 (`ReliableRouter.cpp` at those tags); the proof is in no release yet.

- **Android** shows "Delivered to recipient" only for an acknowledgment from the node the DM went to; from any other node
  it is "Delivered to mesh". A later, weaker answer never lowers a status. A send with no answer after 5 minutes becomes a
  timeout that can be retried.
- **Firmware** (`ReliableRouter::sniffReceived`) answers a DM that asks (`want_ack`):

  | The radio | Answers on the packet's id |
  |---|---|
  | read the text | acknowledgment (`NONE`) |
  | has no key for the sender | `PKI_UNKNOWN_PUBKEY` |
  | has a key, but cannot read it | `NO_CHANNEL` |
  | never got it | nothing |

  A radio that gets `PKI_UNKNOWN_PUBKEY` sends its NodeInfo to that node by itself. It does not send the message again;
  Android says "Recipient needs your key" and leaves the retry to the user.
- **Acknowledgments travel on the shared channel**, not encrypted for the recipient, so anyone with the channel's key can
  forge one. Newer firmware adds a proof (`Routing.ack_proof`: 8 bytes of HMAC-SHA256 under the key the two share for DMs),
  and Android then shows "Delivered to recipient · proven". An error answer can never carry a proof. The radios in the test
  sent no proof.
- **Meshtastic web** keeps an acknowledgment that arrives before its send has settled, and applies it afterwards.

## Broadcast: DMs over the mesh

At first our DMs went out without `want_ack`, and `HandleRouting` read only `NO_RESPONSE`, for position requests. "Confirmed" in
the outbound queue means that the relay has the packet; that stays.

1. **Ask.** Set `want_ack` on DM texts that go over the mesh. Nothing else changes on the wire.
2. **Read the answer.** Take a routing packet addressed to us, from the node the DM went to, whose `request_id` is one of our
   DMs. Anything else is ignored. A radio answers on a channel; a web app answers encrypted for us (as a DM is), and both
   are read.
3. **Answer the answer.** A live acknowledgment that asks for one gets one, as between radios, so the radio stops repeating
   it. Never for history. Only an answer that came straight from its sender (hop limit equal to hop start, so zero hops used) gets
   one; it goes out with hop limit 0 and does not ask in turn. It is dropped when the app does not take part yet, when it is old
   (5 minutes) and when 10 acknowledgments already wait.
4. **Show it.**

   | Answer | Status line | Dialog |
   |---|---|---|
   | acknowledgment | "Delivered to recipient" | "{name}'s device has this message." |
   | none | as today | as today |
   | `PKI_UNKNOWN_PUBKEY` | "Not received" | "{name} does not have your key yet." |
   | `NO_CHANNEL` | "Not received" | "{name} could not read this message." |

5. **Repair a missing key.** On `PKI_UNKNOWN_PUBKEY`, send our NodeInfo to that node, as a radio does, at most once a minute
   per node. The user then taps Resend. It goes only for a live answer that is not old, about a Broadcast text of ours that is not
   confirmed, and on the channel the answer came in on: for an answer sealed to us there is none, and nothing goes.

**No automatic repeat.** No answer does not mean that it was lost: the acknowledgment may be. A new packet id would show the text
twice on a radio that had it. (Until 2026-12-28 the relay did not pass on an identical packet twice either.) After an error answer a new id
is safe, because the radio has shown nothing.

A web app that gets a Broadcast DM answers as a radio does (`AnswerWantAckAsync`, as today), so two web apps with Direct
off get the same line. A Broadcast text that a Direct conversation ignores is not acknowledged: it is reported in a `mode`
and shows "Not received", as at first.

## Direct: DMs between web apps

The kind `ack` existed before: the relay accepted it and the app dropped it.

**Format.** Kind `ack`, content `ids`: the ids of texts, at most 50. Sealed as every `web/` message, so only the other
person can have made it. Such a confirmation is proven by itself; an unproven one does not exist here.

**The receiving app sends one** for each Direct text of the other person that it shows:

- at once for a live text; for a text from history too, unless it is more than 7 days old (the rule of `mode`);
- **not while a request waits.** On Approve, the texts the request holds are confirmed. A denied request confirms nothing, so
  a stranger never learns that the app got a text;
- ids that come in while an `ack` waits in the queue join it, up to 50 each (as `mode` does);
- an id that one of the user's own devices confirmed already is not confirmed again;
- in the `web/` lane it goes last: a text first, then a `mode`, then an `ack`.

**The sending app marks** its Direct texts to that person whose ids are listed, when the `ack` opens and its sender's key is
the one on record; with none on record yet, it waits as an early confirmation (above) and the key is checked then. A different key
is offered as a key mismatch and marks nothing. Like a `mode`, an `ack` shows the other person on the web app, in a conversation the
user started or approved. An `ack` from one of the user's own devices marks nothing. Every device of the sender that is connected at
that moment gets it and marks its copy.

**History keeps the `ack` of a kept conversation**, as it keeps its `text` and `mode`, so a sender who was away gets it with
history sync. Without history nothing is kept, and nothing needs to be: a text then reaches only an app that is connected,
and its `ack` comes back within the second.

- Relay: the service accounts may also subscribe `web/1/ack/#` (`TopicAcl`). History subscribes it; Push does not.
- Relay Services: `HistoryIngest` stores an `ack` as it stores a `mode`, in the conversation of the two keys, once per id.
  Each one counts as a packet in `History:MaxPackets`. It leaves only in `/history/page`, to one of the two keys.
- Web app: an `ack` from history marks, as a live one does, and causes nothing to be sent.
- The store does not change: it keeps what it is given.

**What the other person learns**: roughly when the app was open, as from a `mode` today, and only in a conversation the user
started or approved.

**Cost**: about one publish for the texts received, fewer when they come in a run (history, a burst). They count against the
`web/` budget (one a second, burst 3).

## Radio safety

- A packet or message from history never causes an acknowledgment, a NodeInfo or a resend on `msh/`. It may cause an `ack` on
  `web/`, which no radio can subscribe to (the rule `mode` follows). `PagedRoutingPacket_WithOrWithoutWantAck_PublishesNothingAtAll`
  covers the two new sends on `msh/`.
- The only new sends on `msh/` answer live packets: the acknowledgment of an acknowledgment, and the NodeInfo after
  `PKI_UNKNOWN_PUBKEY`.
- Relay Services gets one more kind to read and still never publishes; the service accounts' new filter is on `web/`, which
  no radio can subscribe to. The store does not change.

## What is built, and how

One version, on its own branch, squashed into one version commit on `main` once every check passes.

- **Built together**: the Broadcast half, the Direct half and History keeping `ack`. Release the relay first, then Relay
  Services and the web app; the store is not released.
- **With a part from before this build**: an older app drops an `ack` and never sends one, and an older relay refuses the new filter, so nothing is
  kept working across versions.
- **Workers**: the build is long enough to split, as the first build of Direct messages was ([direct-delivery-build.md](direct-delivery-build.md)): one
  orchestrator, sonnet workers in their own worktrees, at most three at a time, each diff reviewed before it is merged.
  Packages, in the order they can start:
  1. Shared: the content of `ack` (`WebMessage`), with tests.
  2. Relay: the service accounts' filter. Relay Services: History keeps `ack`. (After 1, side by side.)
  3. Web app, Broadcast half: `want_ack`, reading the answer, answering it, the NodeInfo after a missing key.
     Web app, Direct half: sending and reading `ack`. (After 1, side by side; both save the new status with the message.)
  4. Status line, dialog and the mode's icon in the settings button, to the agreed mock. (After 3.)
  5. Regression rows and fake radios; docs and README. (After 4.)
- **Later, not in this version: proofs.** Check `ack_proof` on a radio's acknowledgment ("· proven") and put one on ours.
  Waits for released firmware that sends them.

## Tests

- Unit, Broadcast: `want_ack` on mesh DMs only, not on channels or `web/`; each row of the tables; an answer from another
  node or for an unknown id changes nothing; an answer from history sends nothing; one NodeInfo a minute; Resend after an
  error uses a new id; a status never moves down; an answer before the relay's own is applied afterwards.
- Unit, Direct: an `ack` for each shown text, joined up to 50; none while a request waits, all on Approve, none on Deny;
  none for a text over 7 days old; none again after an own device's; an `ack` that does not open, from another key or from an
  own device marks nothing; nothing of it reaches `msh/`.
- Relay: a service account may subscribe `web/1/ack/#`; a radio and an unproven web session still cannot; the radio safety
  tests pass unedited.
- Relay Services: an `ack` of a kept conversation is stored once and paged only to the two keys; one of a conversation that
  is not kept is not stored; Push ignores it; Services still never publishes.
- UI: each status has its icon and words; the icon in the settings button follows the mode, the button opens
  the settings, and is absent in a channel.
- Regression: two web apps (confirmed live; confirmed after the sender was away, from history; not confirmed while the
  other is away; a request confirms on Approve); a fake
  radio that acknowledges, one that stays silent and one that answers `PKI_UNKNOWN_PUBKEY`.
- By hand, with released firmware: delete the web app from a radio's node list, send a DM, see "Not received", Resend, see
  "Delivered to recipient".

## Decided

- Delivery only, no read receipts.
- Direct confirmations are always on, and only after a request is approved. No setting.
- History keeps `ack` from the start (2026-12-17).
- The status line follows the Meshtastic app, icons included; Direct or Broadcast moves off it, into the text
  field (2026-12-17).
- After `PKI_UNKNOWN_PUBKEY` the app does not resend by itself: the user taps Resend.
- An unproven acknowledgment from a radio counts as "Delivered to recipient", as on Android.
