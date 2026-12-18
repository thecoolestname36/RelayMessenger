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

- One per person and emoji. A second reaction with the same emoji to the same message is not sent, and a repeat that arrives is counted once. The same person can give several different emoji.
- A reaction cannot be taken back. Meshtastic has no way to remove one.
- A reaction whose message is not on the device is kept but not drawn, and it shows once the message arrives (history comes newest first, so a reaction often arrives before its message). Android stores reactions by target id in the same way.
- A reaction never starts a conversation or a message request. In a DM, one is kept only from a key on record, and not while a request waits; while a request waits the app does not send one either. A thread with only reactions is not listed as a conversation.
- A reaction that is not one emoji (at most `WebMessage.MaxReactionBytes` = 64 bytes, starting with a symbol) is dropped. A radio that asked for an acknowledgment still gets one.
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
- Under a message there is one chip per emoji with its count. Our chip has a green outline. Tapping someone else's chip adds the same emoji. Tapping our own chip, or right-clicking or long-pressing any chip, shows who reacted. The note there says that Meshtastic has no way to take a reaction back. A smiley button at the end of the chips selects the message and starts the same slot.

## Code

- `Shared`: `WebTopic.React`, `ServiceReactFilter`; `WebReaction`, `WebMessage.ReadReaction`, `MaxReactionBytes`.
- Relay: service accounts may also subscribe to `web/1/react/#`. A web session publishes it like any kind.
- History: stores and pages `react` like `text`.
- Push: skips channel reactions.
- Client:
  - `ChatMessage` and `StoredMessage` carry `ReplyId` and `IsReaction` (`replyId`, `reaction` in IndexedDB). A reaction is a message of its conversation, so saving, history, dedupe and trimming need nothing new.
  - `MeshPacketCodec.TextData(text, replyId, emoji)` and `IsReaction`.
  - `MessageRouterService.SendReactionAsync`; `SendTextAsync` and `SendDirectTextAsync` take a `replyId`; receiving in `HandleTextAsync`, `HandleOwnTextAsync` and `HandleWebAsync`.
  - `MessageReactions`: the quick six, `Normalize` and `IsEmoji`, the chips and targets of a thread (`ThreadReactions`), and `IsOnOurs`.
  - `ConversationService.Count` decides the unread count and the card's line.
  - The UI is in `ConversationsView`.

## Release order

Replies (v3.6) are the web app alone: no server reads `WebText`.

The relay first (an old relay refuses a service account's `web/1/react/#` subscription and closes that connection, and refuses a web app's `react` publish), then Relay Services, then the web app. An older web app ignores `web/1/react` (unknown kind) and shows a radio's reaction as a plain text, as before.
