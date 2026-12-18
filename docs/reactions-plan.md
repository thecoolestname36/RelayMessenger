# Reactions

Status: built in v3.5; sending replies (swipe to reply) in v3.6. Decided 2026-12-18.

## Goal

A person can react to a message with an emoji, as in the Meshtastic apps. A radio's reaction shows under the message it reacts to, not as a separate "👍" message, and ours shows the same way on a radio or in Meshtastic-Android.

## On the wire: Meshtastic's own

A reaction is a `TEXT_MESSAGE_APP` packet with `Data.emoji = 1` and `Data.reply_id` set to the id of the message it reacts to. The payload is the emoji. This is what Meshtastic-Android sends (`MessagingControllerImpl.sendReaction`) and how it recognises one (`Data.isReaction()`: reply id and emoji both set).

- **Channel**: on the message's channel, to everyone, like a channel text (no `want_ack`, the same as our channel texts).
- **DM, Broadcast**: a PKI packet to the peer with `want_ack`, like our DM texts.
- **DM, Direct**: a sealed `web/1/react/{to}/{from}` message (`WebTopic.React`) whose content is `WebReaction(ReplyId, Emoji, SentMs)` (`Shared` `WebMessage.ReadReaction`). It is not a `text` with extra fields, so that Push can tell it apart without reading it (see Notifications). It is not confirmed with an `ack`.
- **Reply** (`reply_id` set, `emoji` 0): an ordinary text that answers a message, sent as Meshtastic-Android sends one (`SendMessageUseCase`: the text with `replyId`). Any reply, a radio's or ours, is shown with the message it answers quoted above it, as Android does. On a channel and in a Broadcast DM it is the usual text packet with `reply_id` set; in a Direct DM it is the usual sealed `web/1/text` whose `WebText` carries `ReplyId` (left out of the JSON when 0, so a plain text is unchanged, and an older web app ignores it and shows the reply without its quote). A reply alerts like any text. A resend keeps its `reply_id`.

A `reply_id` is the id of one sender's message: two senders can pick the same id. As on Android, a reaction or reply has a target only when exactly one message in the same conversation has that id.

## Rules

- One per person and emoji. A second reaction with the same emoji to the same message is not sent, and a repeat that arrives is counted once. The same person can give several different emoji. Two forms of an emoji that differ only by the emoji selector U+FE0F ("❤" and "❤️") are the same emoji and one chip, as the Meshtastic web client groups them (`MessageReactions.KeyOf`); the chip shows the form that came first.
- Our reaction is queued and saved like a text: it waits while the relay is out of reach, comes back "not sent" after a reload when it never went out, and is given up when the relay refuses it. Our chip is faded while it waits and has a red outline with "!" when it was given up; tapping it, or giving the same emoji again, sends it again (`SendReactionAsync` hands it to `ResendAsync`, which builds a reaction, never a text). Two taps at once send one: the reaction is reserved under the router's lock before anything waits.
- A reaction cannot be taken back. Meshtastic has no way to remove one.
- A reaction whose message is not on the device is kept but not drawn, and it shows once the message arrives (history comes newest first, so a reaction often arrives before its message). Android stores reactions by target id in the same way.
- A reaction never starts a conversation or a message request. In a DM, one is shown only from the key on record (another key is dropped), and not while a request waits; while a request waits the app does not send one either. A thread with only reactions is not listed as a conversation.
- History comes newest first, so their reaction can arrive before their key is on record or while the conversation still looks like a request (our own older text has not come yet). It is held, at most 256 (`MaxHeldReactions`, the oldest go first), and shown once their key is the one on record and no request waits: when a text records the key, the request is approved or ends by our own text, a link opens, or a history stream ends. A denied request takes its held reactions with it. Held reactions are not saved: a reload forgets them.
- In a Direct DM the peer's reactions come on `web/` only, as their texts (`DeliveryRules`): one on `msh/` since the switch is ignored and not acknowledged, exactly as such a text. Anyone with the channel key could have sent it. A Broadcast DM takes a reaction under the channel key as it takes a text (a radio may lack our key); it is not stricter than texts.
- A reaction that is not one emoji is dropped (`MessageReactions.IsEmoji`): at most `WebMessage.MaxReactionBytes` = 64 bytes, exactly one character as the eye sees it (a family, a flag, a skin tone or a keycap is one), and an emoji: a symbol (Unicode "other symbol"), a keycap, or a non-ASCII character with the emoji selector U+FE0F (‼️ ⁉️ ℹ️ 〰️, which Meshtastic-Apple sends as tapbacks). Signs (+ = $ ^ ~ | < `) and anything with more after the emoji are not. Android and the Meshtastic web client do not check what they receive, so this rule is ours. A radio that asked for an acknowledgment still gets one.
- Unread: a reaction counts as unread only when someone reacts to one of our messages. Then the conversation card reads "Sam reacted 👍". Any other reaction leaves the card and the count unchanged.

## Notifications

A reaction never sends a push notification (user, 2026-12-18; this replaces "reactions alert like text" of 2026-12-12).
- Channels: Push reads the packet and skips a reaction (`Alerts`: `emoji` and `reply_id` set).
- Direct DMs: Push subscribes only to `web/1/text/#`, so it never sees `web/1/react`.
- Broadcast DMs from a radio: Push cannot read a PKI packet, so a radio's reaction in a DM still alerts like any DM. This cannot be avoided.

## Screens

The mock is a claude.ai artifact (Design canvas "Reactions in a thread").
- A long press or right-click on a message selects it, as before (Copy and Delete). With one message selected, a row of six quick reactions (👍 ❤️ 😂 😮 😢 🙏) appears above it, plus a **+** button.
- **+** turns into a pulsing slot and the phone's keyboard opens; a line under the row says "Pick an emoji on your keyboard". The first emoji the keyboard types is sent. There is no dialog and no visible field: an input no one sees takes the keyboard (`js/ui.js` `emojiCatch`), is emptied at once, and anything that is not an emoji only shakes the slot and says "Only an emoji can be a reaction" (user, 2026-12-18: a field that takes text felt wrong for one emoji; option 4b of the mock). Tapping the slot cancels. A tap on empty space in the thread, or going to the message field, ends the selection (bar, quick row and slot); tapping another message still adds it to the selection. The app includes no emoji picker or emoji list.
- **Reply**: swipe a message to the right with a finger, as in Meshtastic-Android (`js/gestures.js`, `data-reply`): it follows the finger, a reply icon fills in behind it, and past 64 px the phone buzzes and letting go starts the reply. Mouse and keyboard: select the message (right-click or long press) and tap Reply in the selection bar. A bar above the field reads "Replying to <name>" with the message's text and ✕ (Android's `ReplySnippet`); the field takes the focus. Sending, ✕, Escape in the field or opening another conversation ends it. Not while selecting, and not in a request or a DM waiting for its key.
- Under a message there is one chip per emoji with its count. Our chip has a green outline; faded while ours waits to go out, a red outline and "!" when it was given up. Tapping someone else's chip adds the same emoji. Tapping our own chip, or right-clicking or long-pressing any chip, shows who reacted; tapping our own chip that was given up sends it again. The note there says that Meshtastic has no way to take a reaction back. A smiley button at the end of the chips selects the message and starts the same slot.

## Code

- `Shared`: `WebTopic.React`, `ServiceReactFilter`; `WebReaction`, `WebMessage.ReadReaction`, `MaxReactionBytes`.
- Relay: service accounts may also subscribe to `web/1/react/#`. A web session publishes it like any kind.
- History: stores and pages `react` like `text`.
- Push: skips channel reactions.
- Client:
  - `ChatMessage` and `StoredMessage` carry `ReplyId` and `IsReaction` (`replyId`, `reaction` in IndexedDB). A reaction is a message of its conversation, so saving, history, dedupe and trimming need nothing new.
  - `MeshPacketCodec.TextData(text, replyId, emoji)` and `IsReaction`.
  - `MessageRouterService.SendReactionAsync`; `SendTextAsync` and `SendDirectTextAsync` take a `replyId`; receiving in `HandleTextAsync`, `HandleOwnTextAsync` and `HandleWebAsync`.
  - `MessageReactions`: the quick six, `Normalize`, `IsEmoji` and `KeyOf`, the chips and targets of a thread (`ThreadReactions`; a chip's `Ours` is our own reaction, for its queued and failed state), and `IsOnOurs` / `OursIn`.
  - The held reactions are in `MessageRouterService.Web.cs` (`HoldReaction`, `ReleaseHeldReactions`).
  - `ConversationService.Count` decides the unread count and the card's line.
  - The UI is in `ConversationsView`.

## Release order

Replies (v3.6) are the web app alone: no server reads `WebText`. The review fixes (v3.6.1) are the web app alone too.

The relay first (an old relay refuses a service account's `web/1/react/#` subscription and closes that connection, and refuses a web app's `react` publish), then Relay Services, then the web app. An older web app ignores `web/1/react` (unknown kind) and shows a radio's reaction as a plain text, as before.
