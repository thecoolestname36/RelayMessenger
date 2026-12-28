# Unicast, multicast, broadcast: nothing is broadcast unless the user asks

Status: **built**, 2026-12-23. What the user decided, and what is still open, is in section 11. The calls between
the relay, Relay Services and the web app for approvals are on their own page, [approvals-contract.md](approvals-contract.md).

## 1. What this change is

| Part | In short | Section |
|---|---|---|
| Three ways to send | unicast and multicast on `web/`, broadcast on `msh/`. Direct is the default, and nothing is broadcast unless the user asks | 2 to 4 |
| Multicast | a channel for web apps only: one publish, handed to its members' apps | 5 |
| Choosing | every channel starts Direct. Each member chooses how they send in it, Direct or Broadcast, and back, on the fly | 4.2 |
| Approvals | where there is Relay Services, an admin approves Broadcast, notifications and history, each on its own, for a channel or a message conversation. No web app broadcasts without it. Approved users go | 4.4, 6 |
| The relay asks | a relay that has Relay Services asks it before it passes on what a web app sends on `msh/`. Radios always pass. A refused channel text goes to the web apps instead | 4.3 to 4.6 |
| History | stored in the store only. Relay Services keeps none | 7 |
| Notifications | no longer tied to history | 8 |
| Location | live position and pins work in Direct channels too. A pin goes to one or more channels or messages | 4.8, 5.3 |
| Screens | one list of conversations, newest first | 9 |

## 2. The strategy

**No broadcast unless the user asks for it** (user, 2026-12-22). There are three ways to send, and only one touches `msh/`:

| Mode | Used by | Topic | Reaches | In the app |
|---|---|---|---|---|
| **Unicast** | a message between two people on the web app, by default | `web/` | the two people's web apps | Direct |
| **Multicast** | a channel, by default | `web/` | the web apps of its members | Direct |
| **Broadcast** | a channel where the user chose Broadcast, and a message with a radio | `msh/` | every web app and radio on the server | Broadcast |

Unicast and Broadcast exist today. Multicast is new (section 5).

1. **Broadcast is `msh/` and `msh/` is Broadcast.** It is Meshtastic: protobuf, a PSK for a channel, PKI for a message.
   Everything else is on `web/`, sealed, and no radio can reach it.
2. **Direct is the default** for every channel, also one that comes from radios (section 4.2), and for a message between two
   people on the web app. A message with a radio is on Broadcast: a radio has no other way (section 4.3).
3. **Going to Broadcast is an explicit act**, per conversation, and the app says what it means. No link or failure does it for the
   user. Only a radio on the other side of a message does (section 4.3).
4. **Where there is Relay Services, any web app that tries to broadcast needs an admin's approval** (user, 2026-12-22). It can receive
   a broadcast, but not answer it without that approval (section 4.4).
5. **NodeInfo and location go out only for a reason the user gave**: their first text on Broadcast in a channel or to a radio,
   "Announce node", sharing their position, and there also asking an unknown sender who they are (sections 4.1 and 4.7). A NodeInfo
   does not repeat. A position does, while the user shares it live.
6. **The mode is for sending** (user, 2026-12-22). It sets how this app's messages go out, never what it shows. What arrives is
   shown whichever way it came, marked Direct or Broadcast. The app reads both `msh/` and `web/` for every channel it has, and
   sends nothing on `msh/` until the user has chosen Broadcast for that channel.
7. **Direct is delivered by proof**: the user's own key (unicast) or a member certificate (multicast).
8. **"Direct" means the mode and nothing else.** "Direct messages" in the app become "Messages" (user, 2026-12-23). The mode shows
   the same way for both kinds.
9. **A failure only ever falls back towards Direct.** A Broadcast send that the relay refuses goes to the web apps instead, and its
   card says so (section 4.5). Nothing ever falls back onto the air.
10. **Each server adds to the one before it.** A relay alone: radios and web apps talk freely. With Relay Services registered: an
    admin administers the relay, also while Relay Services is down. With the store: history
    ([approvals-contract.md](approvals-contract.md), section 1).
11. **We keep to Meshtastic, and leave it only by a named exception** (user, 2026-12-23): sizes, names, ids, replies, reactions
    and positions are Meshtastic's on `web/` too. The exceptions today: `web/` has topics and a sealed format of its own, because
    no radio may get it; and a device can hold more than Meshtastic's eight channels, those without a number, for Direct only
    (section 4.2). A new one is the user's to decide.

## 3. What each conversation can do

| | Broadcast channel | Direct channel | Broadcast message | Direct message |
|---|---|---|---|---|
| Radios take part | yes | no | yes | no |
| Other clients see that something was sent | yes | no | yes | no |
| Text | 200 bytes | 200 bytes | 200 bytes | 200 bytes |
| Replies, reactions, mentions | yes | yes | yes | yes |
| "Delivered to recipient" | no | no | yes | yes |
| Our NodeInfo goes on the mesh first | yes | never | yes | never |
| How someone gets in | its link or QR code, or its name and key typed in | the same | a request | a request, or a contact link |
| Needs an admin to send, where there is Relay Services | yes | no | yes, also to answer a radio (section 4.3) | no |
| Live position, on the map | yes | yes | share once | share once |
| Pins on the map (Meshtastic's waypoints) | yes | yes | yes | yes |
| History | when an admin approved it, and only with a store | the same | the same | the same |
| Notifications | when an admin approved them | the same | the same | the same |

The columns are ways to send. One channel can have both at once, since each member chooses (section 4.2). **The size is Meshtastic's
everywhere** (user, 2026-12-23): what a web app sends on `web/` keeps to what a radio could receive, unless a kind is made for more,
as data packets might be one day.

In every column the server's operator sees who sent something, when and how large, but not the text. Where a channel's PSK is a
public default key, or there is none, anybody can read it: its Broadcast side as today, and its Direct side with a web app
(section 4.2).

## 4. Broadcast only on request

### 4.1 What the app broadcasts today without being asked

Read in the code, 2026-12-22. Each is to change:

| Today | With this rule |
|---|---|
| The first text in any Broadcast channel announces NodeInfo on the **primary** channel too, which may be a public one | NodeInfo only on the channel the user wrote in |
| From then on NodeInfo repeats on the primary channel at each start and every 3 hours, and answers requests | no repeats. It goes before the user's first Broadcast in a channel, before the next one when their name or key has changed, and as the answer to a request there (section 4.7) |
| A Broadcast message, a waypoint or a position request announces NodeInfo on the primary channel | on the channel used, and only where the user sends on Broadcast. A message to a radio announces nothing outside such a channel (section 4.3) |
| Saving a name, or making or pasting a key, announces at once | saves only; "Announce node" is a button of its own |
| A channel link that carries a position precision turns "Enable Position Requests" on | off until the user turns it on; the popup after joining offers a switch for it |
| A radio's message is acknowledged as soon as the app has announced itself anywhere | on a relay alone as today. Where there is Relay Services, only once an admin approved the conversation: an acknowledgment is a broadcast too (section 4.3) |

**Stays as it is** (user, 2026-12-22): a message to somebody who was only seen on a radio is on Broadcast by itself, because a
radio has no other way. Where there is Relay Services it needs an admin's approval first (section 4.3).

### 4.2 Direct and Broadcast in a channel

**Every channel starts as Direct, and each member chooses how they send in it: Direct or Broadcast, and back on the fly** (user,
2026-12-23). **A message goes one way, the one its sender has set there, never both** (user, 2026-12-23). The choice is for this
member's sending only. Everything that arrives is shown (section 2), and nobody switches a channel for somebody else.

| A member sends | On | Reaches |
|---|---|---|
| Direct | `web/` | every member's web app |
| Broadcast | `msh/` | every radio and every web app that has the channel |

So every member reads every other, whichever way each of them sends. Only radios miss something: what is sent Direct.

**Every channel is set up the same way, whichever mode is used in it: a name and a key, and a number once it may broadcast. A link
or QR code carries them** (user, 2026-12-23):

| | What it is |
|---|---|
| Number | 0 to 7, Meshtastic's eight places. **Only a channel with a number can broadcast** (user, 2026-12-23). A new one has none. It is the channel's, the same for every member, and two channels may have the same one |
| Name | Meshtastic's rules: at most 11 bytes; no `/`, `#` or `+`. Unique on the device |
| Key (PSK) | any key Meshtastic takes: a new random one, one the radios have already, a public default key, or none |

- **Making a channel** asks for a name. The app fills in a new random key, which can be changed there. **A new channel has no
  number and is Direct** (user, 2026-12-23), the server's default channel too.
- **It gets its number once Broadcast is approved for it, and the user selects which** (user, 2026-12-23). Whoever asks for Broadcast
  picks a number from 0 to 7 in that step, and the app offers the first one that is free on their device. The request carries it and
  the approval keeps it. An admin who approves a channel in advance picks it there.
- **The number is the channel's, the same for every member** (user, 2026-12-23: two channels may have the same number, so the number
  updates to match). Each app sets the channel to it as soon as it learns of the approval, whatever other channel has that number on
  the device. That disturbs nothing, because the number is in no packet: a packet carries a hash of name and key, and the app tries
  the key of every channel with that hash, as the firmware does (read in code, `MeshPacketCodec.TryDecode`, and in firmware,
  `Router.cpp`).
- **When the approval is taken back**, the channel has no number again.
- **On a relay alone** there is no approval and nobody to keep a number. A channel takes the number its link carries, else the one its
  member selects when they choose Broadcast.
- **Joining takes the number from the link and overwrites nothing** (user, 2026-12-23). Where there is Relay Services, what the
  approval says replaces it as soon as the app has asked: that number, or none.
- **A channel that is there already**, by name and key, is just opened.
- **Only a name that is there with another key asks**, because names are unique on a device: "Ridge is on this device with another
  key." "Replace" removes that channel, with its messages on this device, and adds the one from the link. "Cancel" changes nothing.
- **What a link proposes is in one popup after joining** (user, 2026-12-24): a switch for sharing the location and one for notifications,
  both off, and a field for the name of a user who still has the one the app made up (who gets the popup whatever the link proposes). Each switch asks the browser every time it is
  turned on; when that fails it is off again, says why, and can be tried again.
- **More than eight channels are allowed** (user, 2026-12-23): those without a number are for web apps only, and more than eight
  approved ones share numbers. Messages between people have no number and no such limit.
- **Two kinds of link**, because Meshtastic's format has no field for a number (read in `apponly.proto`):
  - *For web apps:* `https://<host>/#channel=…&number=1`, as a link and a QR code. A channel without a number has none in its link
    either. Meshtastic's own apps do not open it.
  - *For a radio:* Meshtastic's own link, `https://meshtastic.org/e/?add=true#…`. The Meshtastic app gives it the next free number
    on that radio.
  - A Meshtastic link opened in a web app: a whole set of channels takes the numbers of its order, from 0. One that says
    `add=true` gives none.
- **Name and key stay** (user, 2026-12-23): another name or another key is another channel.
- **The keys for `web/` are made from name and key** (section 5.2), on each device. So whoever has the two can join with a web app,
  the owner of a radio too. With a public default key, or none, that is anybody who knows the name, and the app says so. The radio
  itself never gets anything from `web/`.
- **Reactions, positions and pins go the way the user sends there**, as a text does.
- **One size for both:** a text is at most 200 bytes, whichever way it goes. So every text fits a radio, and the limit does not change
  with the mode.

There is no exception for a public default key or no key (user, 2026-12-22). So a new server's default channel is a Direct channel: web
users talk in it at once, and it costs no airtime until somebody chooses Broadcast there.

**To send on Broadcast:**

1. **Ask.** A member picks Broadcast, and a number for the channel if it has none. The app says what it means: radios and everyone
   on the server can see the traffic, and with a public default key, or none, anyone can read it. Where there is Relay Services
   the app then asks the admin, unless the channel is approved already. **Until an admin has approved it the member goes on
   sending Direct**, also after a denial (user, 2026-12-22), and the page says which of the two it is. An admin's own choice is
   approved at once (section 6). On a relay alone there is nobody to ask.
2. **Send.** With the approval the channel has its number, and the app sends on Broadcast, at once or when it is next open. The
   approval is the channel's: every other member can then choose Broadcast and asks nobody.

**Back to Direct** needs no admin, and changes this member's own sending only.

**When an admin takes the approval back**, the channel has no number and every member sends Direct again: an app sends on
Broadcast only while the channel is approved. Approved again, it gets a number again and the members' own choices hold again.

### 4.3 A message between two people

**With a radio it is on Broadcast, by nature** (user, 2026-12-22). A radio has no `web/`. A message to somebody who was only seen
on a radio is on Broadcast by default, and so is the conversation when a radio writes first, on the web user's side too. This is
no exception to "Direct by default": the protocols leave no other way.

**A relay alone** passes every message on. **Where there is Relay Services** (user, 2026-12-22):

| Who writes | On the relay |
|---|---|
| a radio to a radio | passes, always |
| a radio to a web user | passes, always. The web user can read it |
| a web user to a radio, first or as an answer | refused until an admin has approved that conversation |

- **Receiving needs no approval, answering does.** A radio's message arrives as a request on the device, as today. To answer it the
  user asks the admin. Until then the text field is closed and offers "Ask the admin". If the relay refuses a message all the
  same: section 4.5.
- **An acknowledgment is a broadcast too.** The app acknowledges a radio's message only while the conversation is approved and on
  Broadcast on this side. The radio sends it three times and shows it as not delivered, although the web user has it. The relay
  cannot let acknowledgments through alone: they are sealed, so it cannot tell one from a message.
- **An admin's no is written down and blocks** (user, 2026-12-22): denied or taken back, the conversation stays closed for the web
  user's messages. The radio's messages still arrive.
- **The radio must know the web user, and learns of them only in an approved channel** (user, 2026-12-23). It cannot open a
  message without the sender's key, and a gateway radio takes a sealed message from MQTT only when it is for itself or it knows
  both nodes (read in firmware). The key is in the user's NodeInfo, and that goes on a channel's topic. So it needs that channel:
  approved, with its number, and the user sending on Broadcast there. The approval of the conversation covers the sealed messages,
  not a packet on a channel. Before a first message the app sends the NodeInfo in such a channel that the radio was heard on, if
  it has not gone out there yet. Where there is no such channel the composer says what is missing, and sends nothing.
- **Radios before firmware 2.8 too** (user, 2026-12-23, question 62). An approval names the two public keys, and the relay knows the
  recipient of a packet only by its node number. From 2.8 on that number follows from the key; an older radio takes it from its
  hardware address. So a request for Broadcast in a message names the other person's node number as well, as the asker's app knows it.
  The admin sees it, and the approval holds for that number and for the one of the key. So it goes on holding when the radio is
  updated to 2.8. A radio that comes to have yet another number is asked for again.
- **While Relay Services does not answer**, radios' messages pass. A web user's message to a radio does not.
- **Between two people on the web app it is Direct**, and needs no approval. Broadcast there is for reaching the other person's
  radio, and an admin approves the conversation for it (user, 2026-12-22). The relay holds to it, as for any web user's broadcast.
- **Each side has its own mode, and it is for sending only** (user, 2026-12-22). Mara may write on Broadcast while Ann answers Direct.
  Both are shown in the one thread, marked with the way they came. Today a web app drops a Broadcast text when the conversation is
  Direct on its side, and the sender sees "Not received" (`DeliveryRules`, v3.1). That goes, and with it the `mode` notice of a
  message, which only reported dropped texts and asked for Direct.
- **When a person on a radio later shows up on the web app, nothing changes by itself** (user, 2026-12-22): nobody knows whether they
  are still on the radio. The conversation stays on Broadcast until the user switches it to Direct by hand. Today the app switches it,
  because it works the mode out from whether the person was seen on the web app; the mode has to be kept with the conversation.
  Where Broadcast was never approved, the closed text field offers "Switch to Direct" beside "Ask the admin".

### 4.4 The rule: no web user broadcasts without approval

Only where there is Relay Services, which means that it is registered with the relay, whether it is up or not (user, 2026-12-23).
**A relay with no Relay Services guards nothing new** (user, 2026-12-22): nobody approves anything, each member's own choice puts
their texts on the air, and what the relay guards today stays (the web apps' publish limit, the topic rules, radio safety).

Where there is Relay Services, **any web app that tries to broadcast needs an admin's approval. It can receive a broadcast, but not
answer it without that approval** (user, 2026-12-22). It asks for the approval, unless the channel has it in advance (section 6).

- **It is for the whole channel, so for all its members, or for the whole conversation between two people, in both directions**
  (user, 2026-12-23). There is no approval for one member, one person or one direction. Approving people is today's way, and it
  goes (section 10.2).
- **It covers every kind of packet:** texts, reactions, acknowledgments, NodeInfo, positions, waypoints. Each goes out on a channel or
  sealed to one person, so one of the two approvals covers it (read in code: one queue for `msh/`, two ways to build a packet).
- **Approved is not enough: the user must also have chosen Broadcast there** (user, 2026-12-23). That holds for what they write, and
  for what the app would answer by itself: a NodeInfo, a position, an acknowledgment. Where one of the two is missing the app receives
  and stays silent on the air. The relay checks the approval, the app keeps to the choice.
- **Nothing else opens anything**, a radio's message neither: not in a channel, and not to the web user it is written to.
- **Radios need no approval**, whatever they send (user, 2026-12-22; section 4.6).

A channel's approval:

- **It belongs to the channel**, not to a person. Whoever joins an approved channel, by its share link or with its PSK,
  has it at once and asks nobody.
- **It names the channel by its name, hash and public key id**, all of which follow from the name and the PSK. Another PSK is
  another channel, and a new channel is asked for anew, each service on its own (user, 2026-12-23).
- **The operator's default channel is asked for as any other.** It works before that, as a Direct channel.
- **The relay enforces it, and asks every time.** Before it passes on what a web app sends on `msh/`, it asks Relay
  Services, and it keeps nothing: no list, no file. No answer is a no. For web apps the rule is hard and fast
  ([approvals-contract.md](approvals-contract.md), sections 2 and 3). A web user's message to a person is asked about the same way
  (section 4.3).

What follows from it:

- **On a channel nobody approved radios talk as today.** Web users who have the channel read them. What the web users
  write stays Direct and reaches web apps only, and the app says that radios do not get it (section 9).
- **With Relay Services down nothing a web app sends passes on `msh/`.** Channel texts go to the web apps (section 4.5), a message to a
  radio is not sent. `web/` and the radios are not touched.
- **An approval given or taken back holds from the next packet.**

### 4.5 When the relay refuses a Broadcast

User, 2026-12-22: a send on Broadcast that fails the check falls back to multicast by itself, and the message's card says so.

An app sends on Broadcast only while the channel or the conversation is approved. So a refusal comes when Relay Services does not
answer, or in the moment after an approval was taken back. For a text in a channel:

1. The relay refuses the packet on `msh/` and names the reason in its answer: not approved, or Relay Services gave no answer.
2. The app then sends the same text on `web/`, under the same message id, so the web members get it. There is nothing for the user
   to do.
3. **The message shows what was intended and what happened** (user, 2026-12-23). Its status line says "Broadcast failed, sent Direct",
   as a partial success, neither green nor red. A tap opens the details:

   | The dialog shows | |
   |---|---|
   | Sent as | Broadcast |
   | Web apps | sent |
   | Radios | not sent, and why: "The server could not check the approval." or "Broadcast is no longer approved for this channel." |
   | Offers | "Resend" while the user is allowed to broadcast there, else "Ask the admin" |

- **Resend sends it on Broadcast after all** (user, 2026-12-23), under the same message id, so web members do not see it twice. It
  is for the user's own message and only by their tap. A radio shows it as if it was just written. Nothing earlier is sent again
  by itself; the next text goes on the air as soon as the relay lets the channel pass again.
- **Reactions, positions, pins and an announce by hand** fall back in the same way. **A NodeInfo that the app sends by itself**
  goes on `msh/` only. What the app sends by itself and the relay refuses is never mentioned. What the user sent by hand,
  "Announce node" or a pin, says that it was not sent, and why.
- **A message to a person** falls back to unicast when that person was also seen on the web app, and its status line says
  "Broadcast failed, sent Direct" too, with the same details and Resend (user, 2026-12-23). Otherwise there is no `web/` side, and
  it is "Not sent", with the reason and "Try again" or "Ask the admin". For channels and people alike, only a refusal the relay
  states falls back. A packet the relay never confirmed does not, or the message would arrive twice. It is not sent again by itself
  either (user, 2026-12-28): the message says "Unconfirmed", and the user can send it again.
- **On a relay alone** nothing is refused.

### 4.6 Radios on the relay

**What a radio sends always passes, as today, whichever servers are set up** (user, 2026-12-22). Only web users need approval.

| From, to | Channel approved | Channel not approved |
|---|---|---|
| Radio to other radios, through the relay | passed on live, as today | the same |
| Radio to web apps | every web app gets it and shows it when it has the name and PSK | the same. The web user's answer goes to web apps only, and the app says so |
| Web app to radios | passed on when the member sends on Broadcast | refused; the text goes to the web apps only (section 4.5) |
| Anything on `web/` to a radio | never | never |

- **Messages between people:** section 4.3. A radio's message to a web user arrives as a request, as today.
- **A radio is never asked about, never told and never disconnected.**
- **A web user is invisible to radios** until they write or announce on an approved channel: no NodeInfo reaches a radio before.
- **A radio never learns that web members are on Direct.** It goes on sending, and does not hear them.
- **An admin cannot stop the relay from linking radio meshes on a channel.** A radio's owner decides that, with uplink and downlink on
  the radio, as today.
- **Whoever has the radio login** publishes without a limit and without approval, as today. The login is what makes a radio a radio.

### 4.7 Who is writing: names and keys

User, 2026-12-23: a user's NodeInfo goes out by itself before their first message in a channel, and an app that does not know a sender
asks that sender for theirs.

| Way | How an app learns who the sender is |
|---|---|
| `web/` | every Direct text carries the sender's names, and its topic their key. Nobody is unknown there, and no NodeInfo is needed |
| `msh/` | from a NodeInfo, as among radios |

So only who sends on Broadcast can be unknown, to somebody who was not there when their NodeInfo went out:

- **Before the first message:** just before a user's first Broadcast in a channel the app sends their NodeInfo there. It goes again
  only when their name or key has changed. There is no repeat every 3 hours, as the app has today.
- **"Announce node" announces in every channel the user can send in, whichever way they send there** (user, 2026-12-23): where
  they send Direct, their node info goes to the channel's web members on `web/` (kind `nodeinfo`); where they send on Broadcast,
  their NodeInfo goes on `msh/`. It says where it went.
- **Asking goes the way that reaches the sender** (user, 2026-12-23), by itself, as soon as an unknown sender's text arrives. The relay
  marks every packet on `msh/` as from a radio or from a web user, and with a web user's comes their public key (`relay-src`,
  `relay-key`), so the app knows which it is:

  | The unknown sender is | The app asks | Approval |
  |---|---|---|
  | a web user | them alone, sealed, on `web/` (kind `nodeinfo`). They answer the same way | none: it is no broadcast |
  | a radio | on `msh/`, with a NodeInfo that asks for one, as "Request user info" does by hand today | needed, as for any broadcast (section 4.4) |

  Radios ask in the same way: one that hears an unknown node sends its own NodeInfo and asks for theirs (read in firmware,
  `MeshService.cpp`).
- **On Direct the app does not ask radios** (user, 2026-12-23). The request carries the asker's own name and key, and a user on
  Direct has not chosen Broadcast for that channel. They see an unknown radio by its number until its next NodeInfo, which radios
  send every 3 hours unless set otherwise.
- **Answering:** a request that comes on `msh/` is answered there only when the channel is approved and the user has chosen
  Broadcast in it (user, 2026-12-23). Otherwise the app does not reply. A request on `web/` is answered on `web/`, when the user
  has broadcast their NodeInfo before, so it tells nobody more than the mesh already knows.
- **Not all at once:** an app waits a few random seconds before it asks a radio, and does not ask if the NodeInfo has come by
  then. The answer reaches everybody who reads the channel.
- **A radio with a full list does not ask.** It asks an unknown node only while its list has room (2.7.26), or is less than half
  full (2.8.3), and it drops the node it has not heard for the longest when the list is full, at about 120 nodes on most radios.
  So on a large mesh a radio that has dropped a web user shows their texts without a name, cannot write to them and does not ask.
  The NodeInfo does not go out again for that: the user taps "Announce node".
- **A radio answers when it sees fit:** not within about 30 minutes of its last NodeInfo, and the same asker once in 12 hours (read in
  firmware).

### 4.8 Pins on the map

User, 2026-12-23: a pin follows the rules of the channel it is sent in, and whoever makes one selects one or more channels or messages
to send it to. A pin is Meshtastic's waypoint: a marker that somebody places by hand, with a name, an icon, a message, an expiry and a
lock. A person's position is the other kind of marker (section 5.3).

- **Where to:** a list of the user's channels and conversations, to tick one or more, in place of today's one channel. Each is
  sent by its own rule: Direct or Broadcast as the user has chosen there, approved where that is needed. A conversation with a
  radio that is not approved cannot be ticked, and the list says why.
- **One pin, one id** everywhere, so somebody who gets it in two channels sees it once.
- **Changing and deleting** goes to every place it was sent to. A pin that was sent to more than one is locked to its maker
  (Meshtastic's `locked_to`): whoever is in only one of the places could not change it in the others.
- **What happened** shows as it does for a text (section 4.5): the pin's details say where it was sent and where not, with Resend.
  In a message the other person's device confirms it as it does a text ("Delivered to recipient"): a web app on `web/`, a radio with
  its acknowledgment (Q63).
- **In a message** it also stands as a line in the thread, or the other person would not notice it. A tap opens it on the map.
- **Fields and sizes are Meshtastic's**: a name of 29 bytes and a message of 99, as today.

## 5. Multicast: a Direct channel

### 5.1 One publish, handed to its members

Topic: `web/1/ch/{kind}/{channel}/{from}`, the one shape of every `web/` topic with the scope `ch` (section 5.3). `channel` is
the channel's public key, `from` the sender's.

1. Each member's app makes the channel's keys for `web/` from its name and key (section 5.2). Nothing of them is sent.
2. It subscribes to the channel's topic and shows its **member certificate**: a signature, made with one of those keys, over the app's
   own public key. The relay checks it against the channel's public key, which stands in the topic.
3. A text is one publish. The relay hands it to every member's app, and to Relay Services.

[direct-delivery-plan.md](direct-delivery-plan.md) turned a shared topic down for groups, for three reasons. The relay could not
check who subscribes: that ended with v0.2, since every member can now make a certificate that a server checks without holding a
secret. Removing someone needs a new key, and any member can pass the key on: both still hold (section 10.1). This plan takes the
place of that page's "Groups" section.

| | **One topic per channel (taken)** | One sealed copy per member (the Groups sketch) |
|---|---|---|
| Publishes per text | 1, whatever the size | one per other member; about 6 s for nine people at today's budget |
| Size | no practical limit | about ten |
| Joining | open the link, as a channel today | a member must add you |
| List of members | none needed | every app keeps one, and changes made at once are merged |
| Removing someone | a new channel for those who stay | the others stop sending to them |
| History, notifications | one copy, approved and muted per channel | one copy per member, approved and muted per pair |
| Who wrote it | the relay's word: a key publishes only as itself | proven by the seal |

### 5.2 Keys

| Item | Definition |
|---|---|
| Secret | `HKDF-SHA256(expanded PSK, "relaymessenger/channel-secret/v1" ‖ name)`, 32 bytes, so two names on one key are two channels. A default key counts as its 16 known bytes, no key as none. It never leaves the device |
| Signing key | Ed25519 from `HKDF-SHA256(secret, "relaymessenger/direct-channel-sign/v1")`. Its public half (64 hex) is the **channel id** |
| Sealing key | AES-256 from `HKDF-SHA256(secret, "relaymessenger/direct-channel-seal/v1")` |
| Member certificate | Ed25519 over `"relaymessenger/direct-channel-member/v1"` ‖ the member's identity public key (32) |
| Text signature | on a Broadcast text, for Push (section 5.5): Ed25519 with the signing key over what `ChannelSignature` signs today |

The labels are this plan's own, so a certificate made with today's channel key (`ChannelSigner`, the key in a `ch:` id) is worth
nothing here, and the other way round. The certificate names one identity, and the session or token proves which identity is
asking, so a copied one is worth nothing.

### 5.3 Topic and message

**Everything on `web/` has one shape** (user, 2026-12-22): `web/1/{scope}/{kind}/{address}/{from}`.

| Scope | For | `address` | Who may subscribe to an address |
|---|---|---|---|
| `dm` | a message between two people (unicast) | the recipient's public key | the session whose proven key it is |
| `ch` | a Direct channel (multicast) | the channel's public key | a session that shows a member certificate (section 5.1) |

- So `web/1/dm/text/{recipient's key}/{sender's key}` and `web/1/ch/text/{channel's key}/{sender's key}`.
- **`from` is always the last level** and always the sender's proven key: one rule for publishing, whatever the scope.
- **The scope is a word in every topic and every filter**, so a filter of one scope never matches a topic of the other.
- **Today's form goes.** A message is `web/1/{kind}/{to}/{from}` today, five levels; it moves to the `dm` scope. The version
  stays `1` and nothing tells the two forms apart, because this plan keeps nothing backwards compatible (user, 2026-12-22).
  This takes the place of "Topics" in [direct-delivery-plan.md](direct-delivery-plan.md).
- **Kinds.** A channel has `text`, `react`, `pos` (a member's position), `pin` (section 4.8) and `nodeinfo` (a member's node info,
  by "Announce node", section 4.7), since 2026-12-25 `share` ([history-link-plan.md](history-link-plan.md)), and no `ack`: there is no single recipient. A message has `text`, `ack`, `react`, `pin`, and
  `nodeinfo`, which asks for a name and answers it (section 4.7); its `mode` goes (section 4.3).
- **What comes later fits the shape.** A new kind or a new scope is one more entry in the relay's rules, and a release of the
  relay first: it lets nothing through that it does not know (user, 2026-12-22).
- Payload as `WebMessage` has it: version, id, nonce, AES-256-CCM with topic, version and id as associated data. Only the key
  comes from elsewhere. Content: the JSON of a Direct message's `text` and `react`.
- **`nodeinfo` carries Meshtastic's own NodeInfo, unchanged** (user, 2026-12-23): the `User` message that a NodeInfo packet has as
  its payload, byte for byte, inside the seal. Only the wrapping is `web/`'s: on `msh/` the packet is locked with the channel's
  key without any check against changes and tied to no channel or sender, and everything on `web/` is sealed, checked and bound to
  its topic. An app drops one whose key is not the topic's `from`.
- `text` carries the sender's long name, as today, and now the short name: nothing announces them on the mesh.
- **A position** (user, 2026-12-23) is Meshtastic's: latitude and longitude as whole numbers, already rounded to the channel's
  precision, the precision and the time, as in a shared location today (`WebPosition`), with the sender's names. It goes out by the
  rules a channel has today: off until the user turns it on, in one channel at a time, every 5 minutes, or sooner after 100 m.
- **Sizes are Meshtastic's** (user, 2026-12-23): a text is at most 200 bytes, names and a shared position are as in a NodeInfo and a
  position packet. The relay then takes at most 4,096 bytes on `web/`, as on `msh/`, where it takes 16,384 today. A kind that needs
  more, such as data one day, gets a limit of its own, since the relay lists the kinds.

### 5.4 The relay

| Session | Publish | Subscribe |
|---|---|---|
| web, key proven: a message | `web/1/dm/{kind}/{to}/{own key}` | `web/1/dm/+/{own key}/+`, and `web/1/dm/+/+/{own key}` for its other devices. As today, with the scope added |
| web, key proven: a channel | `web/1/ch/{kind}/{channel}/{own key}`, only while it holds the channel | `web/1/ch/+/{channel}/+` with a certificate for its own key |
| service account | nothing | `web/1/{scope}/{kind}/#`, one for each kind its module reads |
| web not proven, radio | nothing under `web/` | nothing under `web/` |

- The certificate is an MQTT 5 user property on SUBSCRIBE, `member-proof` = `{channel}:{certificate}`, one per channel, so all
  channels fit one packet. The hook clears it, or MQTTnet sends it back in the SUBACK.
- **Holds** = this session's subscription was accepted. It ends with an unsubscribe or the connection. The relay keeps nothing else.
- **The relay lists the kinds of each scope**, as today (user, 2026-12-22): its parser refuses a kind it does not know, and a
  service account's filters are listed one by one. So no app ever gets a kind it does not know, and a kind can have a size or
  a budget of its own later.
- A subscription that is refused closes the connection, as today. So the CONNACK says `web-channels`, how many channels a session may
  hold (50), and the app never asks for one more. The limit of 16 filters for a session becomes 64.
- At most 256 certificate checks per connection, then it is closed.
- Stamps, the `web/` budget (one a second, burst 3), QoS, "never retained" and the hidden "no matching subscribers" apply as they
  are. (So did a check for repeated packets, until 2026-12-28.)
- What a web session may publish on `msh/` does not change here: section 4.4.

### 5.5 Relay Services and the store

- **Id:** `dc:{channel id}`, a third form of `KeyedConversationId`. It carries no name. `MembershipRule` gains the form, so
  History, Access, the hub and Push follow without rules of their own.
- **History** stores every kind of a channel that is approved for history (section 6), when the relay's `relay-key` is the topic's
  `from`. It files them under the exact channel, so there is no `name-taken` here. Only members read them. Positions are stored
  too, as today on `msh/`, where the server cannot tell them from texts. What is sent on Broadcast, by web members and by radios,
  is stored on the channel's other side (section 6), once each.
- **Push** alerts on a text and never on a reaction, a position, a pin or an announce, for a channel that is approved for
  notifications (section 8): every subscription of the channel but the sender's. The payload names the channel id, and the service
  worker finds the name on the device (IndexedDB).
- **A Direct text** needs no signature for that: only a member can publish there. **A Broadcast text of a web app** carries the
  headers it has today. `app-chan` is now the channel id and `app-sig` is made with the channel's signing key of section 5.2, so
  Push knows a channel by one id, and a channel with no key works too. A radio's text does not notify.
- **One alert for one message:** a Resend carries no `app-kind`, because the text has alerted already when it went Direct.
- **The admin** sees "Direct channel 8c81ab4e…" and who asked, not the name (user, 2026-12-23). An admin who is in the channel
  sees its name on their own device. Once the channel has a Broadcast side its requests show the name, which is part of that
  side's id.
- **The store** parses the bucket's text, so it changes too.
- **Messages follow the shape.** History, Push and the store read `web/1/dm/…` where they read `web/1/{kind}/…` today.
  `WebTopic` stays the one place that knows the form, now with the scope.

### 5.6 The web app

- **One list of channels, as today**, with two things more: a channel's number, for which its place in the list stands today, and
  how this member sends in it. The 65 places in 20 files that use `ChannelService` go on as they are, but for the few that take
  the place in the list for the number.
- **One gate for `msh/`.** Everything the app publishes there passes one place, and that place refuses what the user has not
  chosen: a channel that is on Direct, or has no number, sends nothing on the air, whichever code asks for it. There is no
  exception for a packet to one node: a NodeInfo to one radio is a packet on a channel, and needs that channel (user, 2026-12-23).
  A sealed message to a person is none: its conversation's approval and mode decide.
- **A thread stays keyed by the channel's name**, which is unique on the device and never changes. Choosing the other mode starts no
  new thread.
- `IsDirect` (66 uses in app and server code, 63 in tests) means "a message", and "not direct" is read as "a mesh channel". Rename
  it first, so the compiler shows every place that must learn that a channel has a mode.
- **Receiving:** open, drop repeats, drop a sender whose key differs from the one on record, record a new sender's key and
  names. That person counts as seen on the web app, so a message to them is Direct at once. It is still a request on their side.
- **Names:** a newer sealed name replaces an older sealed one, and NodeInfo wins over both. Today a sealed name only fills a
  blank, so somebody who is only on Direct can never be seen under a changed name.
- **Sending:** the `web/` lane, the same bytes on a retry. No NodeInfo, and it does not count as taking part in the mesh. A
  channel can be written to once its SUBACK is in.
- **Links:** section 4.2. `&number=` joins `&notify=1` in the app's own link, and the share dialog offers the link for a radio
  beside it. How the sharer sends is not in it: everyone starts on Direct.

## 6. Approvals: per conversation, by an admin

User, 2026-12-22: approvals are at the level of a channel or a message conversation. A member asks, an admin grants it. Broadcast,
notifications and history take the same shape, and approved users go. Only where there is Relay Services.

**The rule of thumb** (user, 2026-12-23): a web client asks for every service it wants, for a channel or a message, unless the channel
was approved for it in advance. Only a channel can be approved in advance.

| What is asked for | For | What the approval lets happen | Needs |
|---|---|---|---|
| Broadcast | a channel, or a message conversation | what web apps send in it passes on `msh/` | Relay Services |
| Notifications | a channel, or a message conversation | each member may turn notifications on for their own device | Relay Services |
| History | a channel, or a message conversation | its packets are stored | Relay Services and a store |

- **One way of asking, one inbox.** The same routes and the same saved list for all three
  ([approvals-contract.md](approvals-contract.md), section 4). Whoever asks shows that they are a member. Any member can ask.
- **An admin can approve a channel without being asked, by proving that they are in it** (user, 2026-12-22): the app shows the member
  certificate that only the PSK can make, never the PSK. A channel they are not in they can only approve when a member asks, because
  nothing else shows that its id is real. An admin keeps a channel the same way today (`KeepAsync`).
- **A message is never approved in advance** (user, 2026-12-23). One of the two people asks, an admin answers, and the approval
  holds in both directions. An admin who is one of the two needs nobody else's answer.
- **A channel with no key is treated as any other** (user, 2026-12-23): the same three approvals, asked for or given in advance,
  and the same way of sending and receiving. Its Direct side is sealed with keys made from its name and is proven as any Direct
  side. Its Broadcast side has nothing to prove: any signed-in web user can ask for it by name, and an admin approves it in
  advance by naming it with an empty key (user, 2026-12-22). The app warns that anyone who knows the name can read the channel,
  and that its texts are not encrypted on the air.
- **In the app each of the three has the same states:** "Ask the admin", "Waiting for approval", and then the thing itself: the
  channel on the air, the notification switch, the history kept. After a no: "Not approved by the admin", with "Ask again".
- **Taken back:** the next packet is refused on `msh/`; nothing alerts any more; the stored history is deleted at once.
- **History is on or off for a conversation, for all or for no one** (user, 2026-12-24). On, it is stored on the server, and every member's app
  loads it. Off, all of it is removed from the server. The approval turns it on and off, and nobody has a setting of their own.
- **Either of the two people can end the history of their conversation**, at any time (user, 2026-12-23), because one of them can ask
  for it for both. What is stored is deleted at once, the other person sees that it ended, and starting again needs a new request and
  approval. A channel's history only an admin ends: one member must not delete it for everybody.
- **An admin's no is written down like a yes, and blocks** until an admin changes it (user, 2026-12-22). Whoever was told no can ask
  again. Today a denial is only in memory and gone after a restart.
- **The module that owns a thing has its say before an approval is given.** History refuses a second key on one channel bucket
  (`name-taken`), and everything while there is no store.
- **A channel's approval for Broadcast carries its number**, which whoever asked has selected (section 4.2). Access keeps it and
  tells it to every member's app.
- **Each service is approved independently** (user, 2026-12-23): Broadcast, notifications and history each have an approval of
  their own, asked for, given, denied and taken back without touching the other two. Each covers the whole channel or
  conversation, so the one for history holds for what web apps write and for what radios write.
- **At Relay Services a channel has two ids, one for each side.** A request names every side the channel has, each with its
  certificate, so the server knows that they are one channel. A channel with no key names its Broadcast side without a
  certificate: there is none. A channel with a public key or none names both from the start: anybody can have it, so its name is no
  secret, and what radios write there is kept (user, 2026-12-23: it was not). While a channel with a key of its own was only used
  Direct, a request names its Direct side alone. Once anything of it was
  on `msh/`, the server has seen the name there, and every request names both. An approval that was given before that covers the second
  side as soon as the server knows it: any member's app names it, with both certificates, and nobody is asked again. That follows from
  the user's decision of 2026-12-24 that history is for all or for no one; before, a line in the settings offered to ask. For a channel on
  a public key, or with none, only an admin's app does, because anybody can prove such a side. The request for Broadcast names it as well.
  The admin's yes then approves Broadcast and nothing else: a channel whose history
  nobody approved still has none, and where it was approved before, that approval holds for what goes on the air, too, because it
  is the channel's. A Direct side has one Broadcast side: a request that pairs it with a second one is refused (`side-taken`). A
  channel that is only used Direct has one side, and the server does not learn its name.
- **A request with the Direct side alone says which the other one is, as a hash** (user, 2026-12-28; `ChannelThumbprint`). The hash tells
  the server nothing of the name, because the side's id holds a public key that nobody can guess without the channel's key. A side that a member
  names later has to fit it. Another one is refused: "This channel already exists on the server". Before, a member could tie a side they
  made up, or another channel's, to an approved channel, and its approval then covered that one too.

**Today** (read in code) approval is per *person*. An admin approves a user once, and that user may then keep any of their
conversations by a lease (`LeasesController`, the one route that asks for an approved user). An admin can also keep a channel. A
chat notifies only while it is kept. History holds leases and keeps in `history.json`.

**Gone with this:** leases and admin keeps, their routes and their file, "Mine" in a status, and the "approved user" level. Access
is then two things: the admins' keys, and the approvals. What the level did besides keeping, and what becomes of it:

| Use today | Where | After |
|---|---|---|
| a channel on a public key notifies only from approved users, and only them | Push, three places | the admin's approval of the channel is the gate. Any web user's text there alerts every subscriber; each can switch the chat off |
| when the store is full, packets of unapproved web senders go first | History's ingest marks them | packets of web sessions whose key is not proven go first. Then, as today, the busiest sender's |
| an approved user's node number cannot be taken by another key | the token route, the approval, Push | only an admin's node number is protected so |

Also gone: the request to become approved and its list, approving and revoking a user, the `Approved` policy and trust level,
the approved list in `access.json`, "may keep" in the app (`CanLease`) and the admin's list of approved users. The table of
public channel keys stays: it tells the admin, and the app's warning, that a channel's key is a public one.

## 7. History is the store's

User, 2026-12-22, part of this change: Relay Services stores no history at all. Every stored packet is in the store, and Relay
Services reaches stored history only by asking the store. Without a store there is no History.

**Today** (read in `HistoryModule`): with `Store:Url` empty, Relay Services makes a `MemoryHistoryRepository` of its own and keeps
the packets in its memory. With it set, it uses `RemoteHistoryRepository`. The memory class is in the library both processes
share (`History.Storage`).

**After:**

- **`MemoryHistoryRepository` moves into the store's project.** The shared library keeps only the contract: `IHistoryRepository`,
  its records, the wire and the caller of the store. No assembly of Relay Services can then hold a stored packet.
- **History is on only with a store.** Without `Store:Url` it registers what a switched-off History registers today: no connection
  to the relay, its routes answer 404, nothing is stored. That is no error at start, only a line in the log.
- **Packets still pass through Relay Services**, and stay nowhere in it: from the relay to the store as they arrive, and from
  the store to a member's app in the answer to `/history/page`.
- **`History:MaxPackets` leaves Relay Services' settings** and their schema. The store has its own.
- **History has no file left.** Which conversations are stored is the approvals of section 6.
- **A store that does not answer** is handled as today: 503 `not-ready`, and a packet that arrives meanwhile is not stored.
- **A new member of a channel is served what is sent from when they joined on, or from when the link they came with was made**
  (user, 2026-12-25; [history-link-plan.md](history-link-plan.md)). The time is in a stamp that the server signed and the app keeps and
  shows (user, 2026-12-28). Relay Services keeps nothing about a channel's members. The app gets its stamp when it is first in the
  channel, also where nothing is stored yet, so whoever was there when an admin approved the history has all of it, whether their app was
  on or not. A member who was away gets everything since they were last there, as far as the server has it.
- **An unencrypted channel's history is stored as any channel's** (user, 2026-12-23). What web members write is sealed. What goes
  on the air there is not encrypted, so the store holds it as readable text, and any signed-in web user who names the channel can
  load it: it is public, on the air and here. An open (`decoded`) upload is still never stored, because nothing tells which
  channel it belongs to.
- **Unchanged:** only members read it, a message conversation's packets leave once both sides have them.
- **No "Load history" per device any more** (user, 2026-12-24): what the server stores, every member's app loads.
- **The web app needs nothing new for a missing store.** It already says "The server does not offer history." when the routes are
  not there.

**What follows:**

- **History's tests run against the store**, in process, where they make a memory repository of their own today
  (`HistoryFixture`, `StoreOutageTests`).
- **New guard**, by assembly metadata as the others: `NoServicesAssembly_HoldsStoredHistory`.
  `RadioSafety_TheStoreCannotConnectToTheRelay` and `WithAStore_ServicesRestarts_*` stay as they are.

## 8. Notifications stand alone

User, 2026-12-22, part of this change: notifications are untangled from history, and so from the store. A notification is a nudge
to open the app.

**Today** (read in code): Push asks History whether a chat is kept, in six places (`IKeptConversations`), and alerts nothing when it
is not. In the app, turning notifications on also keeps the chat's history (`AddLeaseAsync`). Anybody with a proven key may
register a device, so keeping is the only approval in front of an alert.

**After:**

- **Approved per conversation** (section 6). From then on each member turns notifications on or off for their own device. Either
  of the two people asks for a message conversation.
- **Push asks Access, not History**: "are notifications approved for this conversation?" (`IApprovals` in `Common`, beside
  `ITrustedUsers`, which Push asks already). `IKeptConversations` goes; nothing else used it.
- **The rest of Push stays**: only a web app's text alerts, its sender is not alerted, mutes, node binding. A message from a radio
  does not notify. A channel's Direct text alerts from `web/`, a web app's Broadcast text from `msh/` by its signature, as today
  (section 5.5).
- **In the app** the Notifications row no longer keeps history.
- **The words follow the device:** "New message" when this device loads that chat's stored history, "New activity" when it does
  not, or does not know. The service worker reads it from what the app saved on the device. Push sends the same either way and
  knows nothing of history.

**What follows:**

- Relay Services gives notifications with or without a store.
- A stranger's message notifies only after an admin approved the conversation between the two, and the admin sees who asked.
- Every chat is asked for once after this change. Nothing is carried over.
- **Guard:** no assembly of Push refers to anything of History. `ModuleRuleTests` holds that for projects already.

## 9. Screens

Mock: the claude.ai canvas "One conversation list with transport modes" (private to the user), with pictures of its screens in
`~/relaymessenger-mock/`, outside the repo. It shows the chosen list (option C) and all settings, as a user and as an admin;
threads are on its second page.

- **One list** (user, 2026-12-22): channels and messages together, newest first, no sections. The place in the list says nothing
  about a channel's number.
- **A card** is two lines. First the name, then the mode in words ("Direct", "Broadcast"), then the time. Below it the last
  message, then the marks and the unread count. The tile on the left says what it is: a person's name chip, a channel's number, or
  a group icon for a channel without one.
- **Marks on the card:** a cloud when history is stored, a bell when notifications are on. No mark means off (user, 2026-12-23).
- **Header:** "Join link" and "Add" sit in a frame above the list, as a thread's and the map's actions do.
- **Add** makes a channel or takes one in: a name, and a key that is filled in with a new one. "Join link" reads a link or a QR
  code instead, and asks only when the name is there with another key (section 4.2). The thread then opens with the share dialog.
  It is Direct at first.
- **Thread:** a channel's settings button has five icons: history, how you send, position, notifications, settings. The mock shows that
  they fit on a phone. A text of others is marked "Direct" or "Broadcast". The status line of the user's own Direct text says
  "Relayed", not "Delivered to relay".
- **A Broadcast text that radios did not get** says "Broadcast failed, sent Direct" on its status line. A tap shows what was intended,
  what happened on each way and why, and offers Resend (section 4.5).
- **A radio's text in a Direct channel** is marked "Broadcast". Once a radio has written there, a line under the header says
  "Radios do not get what you write" and offers "Ask the admin for Broadcast", or on a relay alone the switch itself (user,
  2026-12-22). It can be dismissed for the channel, and comes back once the user has been on Broadcast there (user, 2026-12-23).
- **Settings of a channel:** its name and key, which cannot be changed, its number once it has one, "How you send", where choosing
  Broadcast asks for the number, share (for web apps, for a radio), then Broadcast, Notifications and History, each in one of its
  states (section 6), position and map, and Remove. On a Direct channel Broadcast's row shows while a request waits or was denied,
  and to an admin always, who can approve first. Position and map show in both modes, answering position requests only while you
  send on Broadcast.
- **A message with a radio:** until an admin has approved it the text field is closed and offers "Ask the admin". What the radio
  writes is shown all the same, with the note that the radio shows it as not delivered (section 4.3).
- **Making a pin:** the editor as today, with "Send to" as a list to tick in place of the one channel (section 4.8). The app goes
  on calling it a waypoint, as Meshtastic does.
- **Settings, Channels:** one list by number, then by name. The lowest is primary. Each shows how you send in it. Those without a
  number stand below, under "Direct only".
- **The admin's inbox:** one list of requests, each saying what is asked for and for which conversation. Beside it "Pre-approve a
  channel": its name, its key, which of the three services it is for, and for Broadcast its number. The key stays on the device
  and only makes the proof; empty means a channel with no key.

## 10. Limits, and what was not taken

### 10.1 Limits that come with this

- **Whoever has the link is in, and can pass it on.** There is no member list: an app knows only who has written.
- **Nobody can be removed.** Make a new channel and send its link to the others.
- **Radios hear only the members who chose Broadcast.** The others reach web apps only, and each app says so (section 9).
- **A number can stand on two channels**, so it does not name one, and more than eight channels can send on Broadcast from one device.
  Each radio still has eight of its own.
- **A first message to a radio can need two approvals:** the conversation, and a channel the radio is on, where the user then sends on
  Broadcast so that the radio learns their key.
- **The number of a radio before firmware 2.8 is only what the asker's app reports** (section 4.3). It says where the asker may write to,
  and the admin sees it. Who writes is still held to a proven key.
- **A message conversation with a radio before 2.8 is not stored**, in either direction, also with approved history, as today: History
  files such messages by the numbers of the two keys.
- **A radio does not take the number**: a Meshtastic link cannot carry one.
- **On a relay alone numbers match only where they came with a link.** Nobody is there to keep them.
- **200 bytes is short for some:** it is 200 plain letters, but 100 Cyrillic letters, 66 Chinese characters or 50 emoji. A longer
  text takes several messages, at one a second.
- **One key for everything.** Whoever has a radio with the channel's key can also read its Direct texts, by entering name and key
  in a web app. The key stays with the channel, so leaving somebody or a lost radio out takes a new channel with a new key. So
  does correcting a key that was wrong. The old channel keeps its approvals until an admin takes them back.
- **Whoever gets a channel's link can read everything from then on**, and with one that gives history everything since it was made, the
  places its members shared among them. Whoever loses their key is a newcomer again, because a member is a key.
- **A member whose app was off when history was approved** gets nothing from before it is back.
- **The stored history of an unencrypted channel is readable** by whoever runs the store, and any signed-in web user who knows the
  channel's name can load it. On the air anyone can read it already.
- **A radio can be without a name for up to 3 hours** for a user on Direct, whose app may not ask on the air.
- **No forward secrecy**: the key opens every message of the channel, as it does today.
- **A member cannot write as another**, but a member and the server's operator together could.
- **The operator sees** the channel id, the keys of the apps in it, who writes, when and how much. The kind stands in the topic,
  so they also see who shares a position or a pin, not where.
- **An app that is offline** gets the message only when the channel's history is stored.
- **An app whose key the relay could not prove** has no Direct channels, as it has no Direct messages.
- **Any proven key can write to any key it knows**, as today. A first text is a request on the device, and nothing at the relay
  refuses one. A new key costs nothing, so there can be many; the app keeps 50 requests.
- **A web user's Broadcast depends on Relay Services being up**, where there is one. While it restarts, their channel texts reach web
  apps only and their messages to radios are not sent. Radios go on.
- **Until an admin has approved a conversation with a radio, the radio does not learn that its message arrived.** It goes over the air
  three times and shows as not delivered.

### 10.2 Considered, not taken

| Idea | Why not |
|---|---|
| A list of approved channels that Relay Services sends to the relay, kept there in memory and a file | approved channels would go on through an outage, but two servers hold the same list and must be kept in step. The relay asks instead |
| A relay alone that passes nothing until its operator lists channels | a relay with no Relay Services is to work freely |
| A signed permit the app shows the relay | it needs a signing key, and an end date or a new key to take an approval back |
| A member certificate shown to the relay for Broadcast | it proves the PSK a second time and stops nobody who has it |
| Approving people, who then keep what they like (today) | approvals are for a channel or a message conversation |
| Notifications only while history is kept (today) | it ties Push to History and to the store |
| Two keys for a channel made in the app: a random secret in its link for `web/`, and a PSK entered when Broadcast is chosen | in the plan until 2026-12-23. It kept the Direct side from whoever has a radio with the PSK, but members without the PSK missed what goes on the air. One setup for every channel took its place (question 59) |
| A Broadcast text also goes on `web/`, with a thumbprint of the PSK | my addition, never the user's. A message goes one way (question 58) |
| One mode for the whole channel, which any member switches for everyone | taken first (question 2), replaced on 2026-12-23: the mode is what each client selects for its own sending. It also needed notices, a rule for members who missed one, and one for who may switch back. The reason against a mode per member, that some would send where others do not look, is gone: every web member gets every text |
| A NodeInfo before a message every 5 minutes, and the last 5 minutes of history for a newcomer | the user's first idea on 2026-12-23, replaced the same day by asking an unknown sender. A NodeInfo takes about as long on the air as a text, so a slow chat would have cost more than twice the airtime (computed for LongFast), and on `web/` every text names its sender anyway |
| NodeInfo every 3 hours by itself (today, and as radios do) | a broadcast nobody asked for |
| Longer texts on `web/`, 2,000 bytes | never decided by the user: it came from the v3.1 design as a nice-to-have. A text that fits only one of the two ways is a case to handle everywhere |
| Two lists of channels in the app, Direct apart from mesh | it fits a channel whose mode never changes |
| The relay keeps the member lists | it keeps no state today, and it would learn every group |
| A topic name only members can compute | the name would be the only lock, and it stands in every subscription |
| Our own traffic inside `msh/`, or a root for each mode | `msh/` is Meshtastic's and carries only its protobufs. The root is the one line no radio crosses, and each further root is one more line in every guard |
| The recipient's consent, shown to the relay before a message from a new key is passed on (a contact link would carry it) | a web user already broadcasts as little as possible, so a key is seldom found. Requests stay a matter of the device |
| The same rule for radios: a radio's text passes only on an approved channel | the first decision, "hard and fast for web apps and radios", replaced the same day: only web users need approval. It would also have silenced radios on a new server and during every restart of Relay Services |
| A message conversation turns Direct by itself once the person is seen on the web app (today) | nobody knows whether that person still has the radio with them. The user switches by hand |
| A text that arrives on the other way than the conversation is set to is dropped, and its sender sees "Not received" (today, in messages) | the mode is for what the user sends, not for what they receive |
| Renaming a channel for all its members | radios need the exact name, so they would drop out, and Broadcast would have to be approved again. Any member could do it to all |
| No approval at all for messages between people, also where there is Relay Services | taken for a while on 2026-12-22. A web user who writes to a radio broadcasts, so an admin decides on it |
| A radio's message to a web user approves that conversation by itself, so that the user may answer | taken for a while on 2026-12-22. One rule without an exception replaced it: any web app that tries to broadcast needs an admin. It also spares the relay from reporting radios' messages and Relay Services from remembering them |
| A relay that checks only the form of a kind under `web/`, so that a new kind needs no relay release | nothing unknown is to pass the relay, and a kind can then have limits of its own |
| A new version, `web/2/`, for the new topic shape, and a flag at connect that keeps an app from before away from it | nothing old is kept working: the app is not in production and the user controls every client |
| The two sides of a channel approved apart, one for what web apps write and one for what radios write | the first answer to question 44, replaced on 2026-12-23: one approval for each service covers the whole channel. The server then knows that the two sides are one channel |
| One approval for Broadcast, notifications and history together | the user wants one for each service (question 55). So an admin can allow notifications for a channel without putting it on the air |
| Another PSK for a channel that has one, entered by any member for everybody | another key is a new channel, with approvals of its own (question 56). One member could otherwise take all the others off the air |
| An admin approves a message between two others in advance, by naming the two | only a channel can be approved in advance, everything else is asked for (user, 2026-12-23). The server would also have kept the messages of two people although neither of them asked |
| A `mesh` notice on `web/` when a member enters the first PSK, a question for members who missed it, and the earliest notice counting | in the plan until 2026-12-23. With one setup for every channel there is no key to announce |
| An opaque name for a message conversation, made from the Diffie-Hellman secret of its two keys | only the two could compute it, so the relay could not match a packet to an approval and an admin could not see whom they approve. The exchange is used where it proves something: at every login (section 12) |
| No history and no notifications for a channel with no key (user, 2026-12-15) | replaced on 2026-12-23: an approved unencrypted channel gets what any channel gets (question 57). The reason then was that a server must not store plain text. It now does, for what goes on the air in such a channel |
| A taken channel number is overwritten after a prompt | the user's first answer to question 59, replaced the same day (question 60): the number is in no packet, so two channels with one number do not disturb each other, and a clash would have been common |
| Only radios on firmware 2.8 or later can be written to where there is Relay Services, because only their number follows from their key | the first answer to question 62, replaced the same day: 2.8 is still alpha, so that would have left out every radio on stable firmware |
| The user's NodeInfo to one radio on a channel nobody approved, covered by the approval of the conversation | the first answer to question 46, replaced by 61: a web user needs approval for whatever they broadcast, and only a channel with a number can broadcast |

### 10.3 Later, not in this plan

- A member list, and a new key for those who stay when somebody has to go.
- "Start a channel" in a message's settings, which sends the link there: the old wish to invite someone into a DM.
- History of a channel that leaves the server once every member has it (user, 2026-12-21, parked for channels). It becomes possible
  here, because the server sees each member's certificate.

## 11. Decisions and questions

### 11.1 Decided by the user, 2026-12-22 and 2026-12-23

**Modes**

- Channels and messages both have two modes, Direct and Broadcast. A Direct channel is multicast: for web apps only, and delivered
  to those apps directly. A Broadcast channel reaches every client and is Meshtastic compatible. Messages have the same two
  modes, as built.
- Three ways to send: unicast, multicast and broadcast. Broadcast is only ever on `msh/`, the other two only on `web/`. A Direct
  channel lives on `web/`, as Direct messages do.
- No broadcast unless specifically requested: a user's first chat on a Broadcast channel, or an explicit announce of node info
  or location. Direct is the default. Changing a channel or a message to Broadcast is an explicit action, and brings the PSK
  behaviour and Meshtastic compatibility.

**Channels**

- All channels are Meshtastic compatible, so they switch between multicast and broadcast on the fly, in both directions.
  Meshtastic's limits on names, their uniqueness and channel numbers apply. A Direct channel needs no number until it goes to
  Broadcast.
- A share link or a QR code carries the PSK, and that is the first way to get it; copy and paste is the other. (First: entering it is a
  manual step when a channel goes to Broadcast. Replaced by 59: it comes with the channel.)
- Channels with a public key or none, like LongFast, start as multicast as any channel does, and need the admin's approval to go
  to Broadcast.

**Approval**

- Any web client that attempts to broadcast requires an admin's approval. A web client can receive a message from a broadcast, but not
  reply to it without that approval. So a channel or a message goes from unicast or multicast to Broadcast when a user asks and the
  admin approves.
- It is enforced on the server side, at the relay, to protect the airtime of the mesh. Sharing the link of an approved channel
  carries the approval.
- Having a channel's name, slot and PSK is what lets a user broadcast on it: the relay asks for no further proof. There are no
  permits, and nothing has an end date.
- Nothing about approvals is saved on the relay. A relay that is started with Relay Services asks it every time; with Relay
  Services down the request is blocked.
- The rule is hard and fast for web apps. Radios always pass (Q51; the first decision was hard and fast for both).
- A send on Broadcast that fails the check falls back to multicast by itself, and the message's card tells the user.
- Approvals for notifications are per channel or message conversation: a user asks, an admin grants it. History requests take the
  same shape. Approved users go.

**Servers**

- The servers decorate each other. A relay with no Relay Services guards nothing more than it does today (the web apps' publish
  limit): radios and web apps talk freely. A relay that has Relay Services expects its permission. Relay Services with a store
  can store. Web apps and radios work by these rules, whichever way the servers are set up.
- The contract between the relay and Relay Services is kept apart, with no tangled code and no dependencies in a circle.
- Relay Services stores no history at all. It is stored and read in the store only, and Relay Services reaches it only by
  requests to the store. Part of this change.
- Notifications are untangled from history and the store. A notification says "New message" when history is enabled and "New
  activity" when it is not.

**Topics and compatibility**

- Everything on `web/` has one shape, `web/1/{scope}/{kind}/{address}/{from}`: a message is
  `web/1/dm/text/{recipient's key}/{sender's key}`, a channel `web/1/ch/text/{channel's key}/{sender's key}`. The version stays 1.
- This plan manages no backwards compatibility: the app has not gone into production, and the user controls all clients.
- A message to a person stays open to any proven key, as built: the relay asks for no consent of the recipient, and a stranger's
  first text is a request on the device. It is left as it is, because a web user already broadcasts as little as possible.

**Screens and this page**

- One list of conversations: channels and messages together, by most recent, not grouped. The transport mode shows on the card.
  A Broadcast channel's card shows its slot, and its place in the list says nothing about it. The Channels settings page changes
  with it. The screens are mocked on a canvas.
- The mock's option C (compact, the mode in words) is the base. "Join link" and "Add" sit in a header frame. The mode stands
  after the name, on the same row. The card also marks notifications and stored history.
- Open questions are kept in this plan and answered together, later.

**Answers to the open questions**

- The relay keeps a list of the kinds it lets through under `web/`, as today. Nothing unknown passes it, and a kind can have limits
  of its own (Q45).
- Messages between people on `msh/`, refined several times the same day (Q23). A relay without Relay Services simply forwards them.
  With Relay Services, what a radio sends passes, to a radio or to a web user. What a web user sends to a radio needs an admin's
  approval, an answer too. With a radio the conversation is on Broadcast by default, on the web user's side too. That is no
  contradiction of "Direct by default": it is a fact of the protocols, a radio has no other way.
- An admin's denial is written down and blocks (Q50).
- A web broadcast on a channel needs an admin's approval first; until then the channel stays Direct (Q48). An admin can approve a
  channel without being asked, by proving participation with the PSK, and users of the channel can submit a request.
- Between two web users a message is Direct. A broadcast is for reaching a radio, and an admin approves it for that client (Q49).
- What a radio sends always passes, also on a channel nobody approved. Only web users need approval (Q51).
- What a radio writes on a channel that is Direct for its web members is shown in the thread, marked as Broadcast. The app says that
  radios do not get the user's answer (Q17).
- A channel with no key is not on Broadcast until an admin allows it. A user can ask for permission to change it to Broadcast, and an
  admin can name it with an empty key to approve the open channel in advance (Q47).
- Before a web user's first message to a radio the app sends its NodeInfo to that radio alone, on the channel it was heard on. The
  approval for the conversation covers it (Q46). (Replaced by Q61.)
- A Broadcast message to a person that the relay refuses goes as a Direct message when that person was also seen on the web app,
  and the card says so. Otherwise it is "Not sent", with the reason (Q29).
- A conversation on Broadcast stays on Broadcast, also when the other person is seen on the web app, because nobody knows whether they
  are still on the radio. The current state is kept, and the user switches by hand (Q10).
- The mode, Direct or Broadcast, is what a client selects for sending. It is not about what they receive. The admin's permission is for
  that client to broadcast: the guard is not that they cannot receive broadcast messages, but that they cannot send them (Q16).
- In a channel each client selects how it sends, as in a message (Q52). This replaces the first answer to question 2.
- The app conforms to Meshtastic's limits: 200 bytes for a text on `web/` too, and the same for positions and node info. It is only by
  exception that we are not compatible with Meshtastic's protocols, where that is specified, for example for data packets.
- A message says how it was intended to go and what actually happened. When it was meant for Broadcast and only went Direct, it is
  shown as a partial success, and the user can tap to resend it on Broadcast if they are allowed to (Q28).
- A user who joined a channel broadcasts their node info before their first message there, automatically. When somebody writes who is
  unknown to the client, it automatically requests the node info from that sender (Q3).
- If a channel has history enabled, a new user is served it from the point they joined, or from when the link they came with was made (2026-12-25).
- A web user asks another web user for their node info directly. Asking somebody else has to conform to the rules for broadcasts,
  approved where that is needed.
- What arrives on Broadcast gets a reply from the client only if the channel is approved for Broadcast and the user has enabled it
  there. On Direct, or without the approval, it does not reply (Q53).
- Either person of a message conversation can end the keeping of its history, and so can the admin (Q43).
- Whether the server learns the name of a private channel: whatever is more secure and simple. So it does not (Q4).
- The rest as recommended: a channel's name is fixed (Q18), no airtime budget for a channel for now (Q34), a channel without a message
  stands at the end of the list by name (Q13), a card marks only what is on (Q14), "Direct messages" are called "Messages" (Q5).
- The first version of Direct channels allows location (Q6).
- An admin can approve a channel outright, or a direct message in both directions. An approved channel is approved for all
  participants, and there is no other option for approval. The same for a message.
- Each service is approved independently: history, notifications and Broadcast, with one approval for each (Q55). Each covers the
  whole channel, which replaces the first answer to question 44, that a channel's two sides are approved apart.
- Pins conform to the channel's rules. Whoever makes a pin selects one or many of the channels or messages to send it on (Q54).
- Another key is a new channel. The key has to be shared among the people who want to take part in the new channel, and it is up
  to each user to get it. The approvals have to be given to the new channel, because it is new (Q56).
- Rule of thumb: a web client that wants to broadcast in a channel or a message has to ask an admin for approval, or the channel
  has been approved in advance. It is the same for every service: a client has to ask for it, unless it was approved in advance on
  the channel.
- When Relay Services has been registered with a relay, these rules apply, also when the Relay Services server is down: the relay has
  registered it and therefore depends on it. When the relay is started without Relay Services, all traffic is unadministered.
- For naming a message "by its two public keys", a cryptographically secure method is to be used, such as Diffie-Hellman or the
  thumbprint of a key exchange.
- An unencrypted channel does not differ from the overall goal, that web clients broadcast only in approved contexts. An unencrypted
  channel that is approved in advance is afforded the same permission set, and the same way of sending and receiving, as encrypted
  channels and messages (Q57).
- If a channel is plain text and an admin has approved it to be stored, then it is stored, also what radios write there.
- **2026-12-24:** a conversation has history enabled for all, or for no one. Enabled, it is stored on the server; disabled, it is all removed from
  the server. Approvals enable and disable it, and all users conform to the conversation's setting.
- The user selects the mode for each channel and each message conversation, and a message is sent on Broadcast or Direct by that
  mode, not on both (Q58). The receiver gets Broadcast when they have the channel's number, name and PSK filled in, and Direct as
  well.
- Channels import their number, their order, from links. Web clients may create channels beyond the eighth, limited to Direct on
  the web; those need no number. Messages between people do not have this limitation (Q59). (First: every channel is required to
  have a number, and a taken one is overwritten after a prompt. Replaced the same day by the next two.)
- Two channels on a device may have the same number. The app tries the key of each channel that matches, and joining overwrites
  nothing for a number (Q60).
- A new channel starts without a number and has one once it is approved for Broadcast. Only channels with a number can broadcast.
  (First: it is assigned the first free one. Replaced below: the user selects.)
- We allow duplicates now, so the channel number updates to match: an approved channel has the same number on every member's
  device, not each device's own first free one.
- "Announce node" announces on all channels the user can send in, in either mode: multicast Direct or Broadcast.
- A web user needs approval, through a channel or a private message, to be able to broadcast. So their name and key do not go to a
  radio on a channel that is not approved, also not before a first message to it (Q61). Only a channel with a channel number can
  broadcast. Web clients can have duplicate channel numbers, but a channel's name is unique.
- Which number a channel gets: the user selects.
- Announcing in a Direct channel sends the node info.
- Node info goes on `web/` directly: asked on 2026-12-23 why it could not. It can, as Meshtastic's own NodeInfo inside the seal.
- Web users can write to radios on firmware before 2.8 and on 2.8 alike: "we must support both" (Q62, asked during the build. First: only
  to 2.8 or later. Replaced the same day, because 2.8 came out on 2026-08-30 and is still alpha; the newest stable firmware is 2.7.26).

**After the review of v0.4.4 to v0.4.7, 2026-12-28**

- The server does not remember who is in a channel or how far they have read it. The app keeps its cursor and shows a stamp that the
  server signed ([history-link-plan.md](history-link-plan.md)).
- A name on the server is taken by the channel that has it: a request that ties another channel to an approved one is denied, with
  "channel already exists". A thumbprint may be used for that.
- A message the relay did not confirm is "Unconfirmed" in the app, and the user can send it again with a long press. The app never
  sends it a second time by itself.
- The relay keeps no memory of packets for this. A message that had arrived and is sent again by the user may go on the air twice,
  because the user asked for it.

### 11.2 Questions that are answered

"Follows" marks an answer the user did not give in words: it follows from another decision.

| # | Question | Answer |
|---|---|---|
| 1 | One topic per channel, or a sealed copy per member? | one topic, named by the channel's public key; the Groups sketch is dropped. Follows from the topic shape |
| 2 | When a channel goes to Broadcast, does it for everyone? | no: each member chooses for their own sending. First answered with yes, replaced by 52 |
| 3 | When does a web user's NodeInfo go out again, so that radios and new members know them? | it does not repeat. It goes by itself before the user's first Broadcast in a channel, and an app asks a sender it does not know for theirs |
| 4 | Do the servers learn the name of a channel that is only used Direct? | no. A request for a Direct channel shows the admin its id and who asks, nothing more. An admin who is in the channel sees the name, because their own app knows it. For Broadcast the name is part of the channel on `msh/`, so there the server sees it |
| 5 | "Direct messages" become "Messages"? | yes, in every text that says it (section 12) |
| 6 | First version of Direct channels: text, replies, reactions, history, notifications? Or also live position? | all of it from the start, live position too |
| 7 | May any member switch a channel, either way? | the question is gone: nobody switches a channel for others. Any member can ask for Broadcast. Follows from 52 |
| 8 | Can a channel go back from Broadcast to Direct? | yes, both ways, on the fly |
| 9 | A radio writes to the user: is it acknowledged? | only once an admin approved the conversation: an acknowledgment is a broadcast too. Until then the radio shows its message as not delivered. Follows from 23 |
| 10 | A Broadcast conversation whose person later shows up on the web app? | nothing changes by itself: it stays on Broadcast, because nobody knows whether that person is still on the radio. The user switches it to Direct by hand |
| 11 | What does a new user start with? | the default channel, as Direct like every channel |
| 12 | How does a card show the mode? | mock C: in words, after the name |
| 13 | Where do channels without a message stand in the list? | at the end, by name |
| 14 | Does a card also mark history or notifications that are off? | no: a mark means on, nothing means off |
| 15 | A channel goes to Broadcast and a member has that name already? | names are unique across all channels on a device, checked when adding or joining |
| 16 | A text arrives on the other way than the conversation is set to on this device. Is it shown? | yes, always, in the same thread, marked with the way it came. The mode is for what the user sends, not for what they receive |
| 17 | A radio writes in a channel whose web members are on Direct? | shown in the same thread, marked as Broadcast. The app says that radios do not get what the user writes there, and offers to ask the admin |
| 18 | May a channel be renamed? The name is part of what a radio must have set and of the channel's Broadcast approval | no: the name is fixed when the channel is made, and another name is another channel |
| 19 | A member has no free slot when they choose Broadcast? | the question is gone: a number may stand on two channels (60). A channel gets its number with the approval for Broadcast |
| 20 | Who enters the PSK? | nobody separately: it comes with the channel, by a link or QR code first, else by copy and paste (59) |
| 21 | Is the approval enforced by the relay? | yes, to protect the airtime of the mesh |
| 22 | Does a channel that is on Broadcast already need an approval? | the approval is the channel's: joining an approved one has it, one nobody approved is asked for |
| 23 | Messages between people on `msh/` (the `PKI` topic), where there is an admin? | per conversation. What a radio sends always passes. What a web user sends to a radio needs an admin's approval for that conversation, an answer too |
| 24 | A server without Relay Services? | nobody approves anything; radios and web apps talk freely |
| 25 | How long does a permit last? | there are no permits |
| 26 | Relay Services does not answer the relay? | that is a no; a web app's text falls back |
| 27 | Do NodeInfo, positions and automatic answers need the approval? | yes, a web app's do: the rule is per channel, for every kind of packet. A radio's do not (51). Follows |
| 28 | A web user's own Broadcast text reached the web members but not the radios. Can they still send that message to the radios afterwards? | yes, with "Resend" on that message, while they are allowed to broadcast there. The message shows what was intended and what happened, as a partial success |
| 29 | A Broadcast message to a person that the relay refuses, because Relay Services does not answer or the approval was just taken back: what then? | it goes as a Direct message when the person was also seen on the web app, and the card says so; else "Not sent", with the reason |
| 30 | History and notifications for a Direct side anybody can join? | asked for and approved as any conversation; the app keeps its "anyone can read it" warning. Follows |
| 31 | Does the relay's rule hold for radios too? | no: radios always pass. First answered with "yes, hard and fast", replaced by 51 |
| 32 | Does the relay keep a list of approvals? | no: it saves nothing and asks every time |
| 33 | With Relay Services added, is approval on by itself? | yes: once it is registered with the relay (its address in the relay's settings) the rules apply, also while it is down |
| 34 | A budget of airtime for each approved channel, counted over all web apps? | not now: the publish limit per connection stays the only brake |
| 35 | May the relay remember an answer for a short time, in memory? | no: it asks every time, as decided for the relay in 11.1. The cost that kept this open is gone: radios always pass, and a web user's text that the relay could not check can be sent again. Follows |
| 36 | Without a store, does Relay Services keep history? | no: history is in the store only |
| 37 | Do notifications stay tied to kept history? | no. "New message" when the device loads the chat's history, "New activity" when not |
| 38, 39 | Who approves notifications? | an admin, for a channel or a message conversation, when a member asks |
| 40 | The extra rule for notifications on a public-key channel? | it goes with the approved users. Follows from 42, with its cost stated |
| 41 | Is history approved per conversation too? | yes, in the same shape |
| 42 | Does the "approved user" level go? | yes |
| 43 | Who can end the keeping of a conversation's history? | either of the two people of a message conversation, at any time, and the admin. What is stored is deleted at once, and starting again needs a new request and approval. A channel's history only the admin ends |
| 44 | A channel has two ids at Relay Services, one for each side. Does one approval cover both? | yes, one for each service. First answered with no, replaced by 55 |
| 45 | Does the relay know the kinds under `web/`, or only the scopes? | the relay lists the kinds, as today: nothing unknown passes it, and a new kind is a release of the relay first |
| 46 | A message on Broadcast to a radio: how does our NodeInfo reach it? | in an approved channel the radio is on, where the user sends on Broadcast. First answered: to that radio alone on the channel it was heard on, covered by the conversation's approval. Replaced by 61 |
| 47 | A channel with no key: how is it asked for and approved? | like any channel: it stays Direct until an admin allows Broadcast. A user can ask for it, and an admin can approve it in advance by naming it with an empty key. No proof exists for its Broadcast side, so none is asked for. History and notifications as for any channel (57) |
| 48 | Where there is Relay Services: is a channel on Broadcast at the member's switch, or only once the admin approved it? | only once an admin approved it. Until then, and after a denial, it stays Direct |
| 49 | A message between two people who are both on the web app: may it still be switched to Broadcast, and who allows it? | web to web is Direct, with no approval. A broadcast there is for reaching the person's radio: by the switch as built, once an admin approved the conversation |
| 50 | What does an admin's no do, denied or taken back? | it is written down and blocks, until an admin changes it. A radio's messages still arrive |
| 51 | A radio sends to everyone on a channel that no admin approved, where there is Relay Services. Does it pass? | yes, always, as today. Only web users need approval |
| 52 | In a channel: is the mode each member's own choice for sending, as in a message, or one for the whole channel? | each member's own |
| 53 | On a large mesh a radio's node list is full, so it has dropped a web user and does not ask for them again. May the app send that user's NodeInfo again? | only as the answer to a request, when the channel is approved for Broadcast and the user has chosen it there. For a radio that does not ask, the user taps "Announce node" |
| 54 | Waypoints (pins on the map) in a Direct channel? | yes, by the rules of each channel. Whoever makes a pin selects one or more channels or messages to send it to |
| 55 | Does one approval cover everything for a channel or a conversation, or are Broadcast, notifications and history approved one by one? | one by one: each service is approved independently of the other two. Each approval covers the whole channel or conversation |
| 56 | A channel made in the app has a PSK, and one of its radios is lost. Can the channel get another PSK? | no: another PSK is a new channel. It is shared among those who want to take part, each member gets it by themselves, and every approval is asked for again |
| 57 | A channel with no key: may an admin approve history and notifications for it? On 2026-12-15 the user decided that it gets neither | yes, and not only for its Direct side: an approved unencrypted channel gets the same three approvals and the same way of sending and receiving as any channel. This replaces the decision of 2026-12-15 |
| 58 | Robin sends on Broadcast in Hikers. Does the text also go on `web/`? | no: a message goes one way, by the mode its sender has set there. Lee reads it because he has the channel's key, as every member has (59) |
| 59 | Do all channels, Direct or Broadcast, need the same configuration, number, name and PSK, imported by a share link or QR code? | yes: name and PSK, and the number when the channel has one, all from the link or QR code. A new channel has no number. It gets one when Broadcast is approved, the same for every member. A number may stand on two channels (60). Channels beyond Meshtastic's eight are allowed |
| 60 | May two channels on a device have the same number, and the app tries the key of each? | yes. The app tries every channel whose hash of name and key matches, as it does today. Joining adds the channel and overwrites nothing; only a name that is there with another key asks |
| 61 | A first message to a radio needs the user's NodeInfo on a channel's topic. May it go on a channel that is not approved and has no number, under the conversation's approval? | no: nothing of a web user goes on a channel that is not approved. A web user needs approval, through a channel or a private message, for whatever they broadcast |
| 62 | A radio before firmware 2.8 has a node number that does not follow from its key, so an approval by keys can never match it at the relay. May a web user write to such a radio where there is Relay Services? | yes, both are supported: the request names the radio's number too, the admin sees it, and the approval covers it beside the number of the key. First answered with "only to radios on 2.8 or later" |
| 63 | A pin sent by message arrives, but its sender reads "Relayed, not confirmed by recipient" for ever, because only texts are confirmed. Confirm pins too, or leave the words about the recipient out? | confirm them like texts, both ways (user, 2026-12-23, after the test on production) |
| 64 | Approvals that were taken back or denied stay in the admin's list for ever, with nothing to delete them. A button for it? | yes: "Remove" beside "Approve". The members then read "Not asked for yet", and nothing is approved by it (user, 2026-12-23, after the test on production) |

### 11.3 Open questions

None. Numbers stay: a new question gets 63.

### 11.4 My choices, unless the user objects

- **Names:** `member-proof`, `web-channels`, `dc:`, `&number=`, the labels of section 5.2, `RelayServices:PublicKey`,
  `Kestrel:Endpoints:Services`, `/approval`, `/api/v1/approvals/…`, `approvals.json`, the PUBACK property `broadcast` with
  `not-approved` and `unchecked`, the CONNACK property `broadcast-approval`.
- **Numbers:** 50 channels per app; 64 filters per session; 256 certificate checks per connection;
  2 s for Relay Services to answer; 64 questions open at once; 100 open requests, 10 of one person.
- **A message with a radio** (section 4.3): a web app's message passes only from the session that proved the approved key. The relay
  names the sender by its public key, not by its node number, which can be made to match another key's.
- **Before a first message to a radio** (section 4.3) the app sends the user's NodeInfo in an approved channel the radio was heard
  on, where the user sends on Broadcast, if it has not gone out there. Without such a channel the composer says what is missing.
- **Asking for a NodeInfo** (section 4.7): a radio after a few random seconds; a web user with the kind `nodeinfo`, answered only
  by users who have broadcast their NodeInfo before.
- **Position requests stay on `msh/`**: in a Direct channel a member shares their position or does not, and nobody asks for it.
- **What counts as registered:** `RelayServices:PublicKey` or `Kestrel:Endpoints:Services` in the relay's settings. A wrong key does not switch the rules off.
  `RelayServices:AsksForApproval` false does: the relay warns at its start, and the admin's page says so.
- **Channel numbers** (section 4.2): whoever asks for Broadcast selects the number, and the app offers the first free one on their
  device; an admin selects it when approving in advance, and sees it in a request; it stays with the approval and is gone when
  that is taken back; on a relay alone it comes from the link, else the member selects it. The list is not dragged as today. A
  channel without a number still shows what others send on Broadcast there, because the limit is on sending. Radios have a link of
  their own.
- **"Pre-approve a channel"** on the admin's page, beside the buttons in the channel's own settings (section 9).
- **A history approval grows with its channel** (section 6): given while the channel was only used Direct, it also holds for what
  radios write once Broadcast is approved. Nobody is asked again.
- **History by channel** (section 7): a member joins a channel with both its sides at once (until 2026-12-25 each side for itself).
- **A member's word pairs the two sides of a channel that has its approval** (2026-12-24, sections 6 and 7), when the side fits the
  approval's thumbprint (2026-12-28). Never for a side on a public key or none, or anybody in one approved channel could have all of LongFast
  stored. An admin's own word needs no thumbprint, because they are in the channel, and can correct one while the other side is not
  known. An approval from before the thumbprints has none, so only an admin's app adds its side.
- **The stamp** (section 7): its form, the signature (HMAC with a key made from the key pair of Relay Services), and that it is also given
  for a channel that is not stored.
- **When a connection is checked before a send** (section 4.5): after 30 s without a sign of the relay the app asks it first, so that a
  message is not lost in a connection that ended unnoticed.
- **"Turn off"** is what an admin's "Take back" is called for history.
- **When a request names both sides** (section 6): once anything of the channel was on `msh/`, because the server has then seen
  its name.
- **Found in the review of 2026-12-23, refined the same day** (sections 4.2, 6 and 7, contract 2.2 to 4): a Direct side has
  one Broadcast side at Relay Services (`side-taken`); the relay's question names a web sender by its proven public key; where the
  relay asks, it refuses an open (`decoded`) packet of a web app; any proven key that names an unencrypted channel may load its
  stored history.
- **A Broadcast message to a person is confirmed on `web/`** by that person's web app, with the `ack` a Direct message has: no
  airtime, and no approval needed for it.
- **The kind `nodeinfo`** (sections 4.7 and 5.3): its name, that one kind serves both an announce in a channel and asking a web
  user who they are, and that the question is an empty one.
- **Pins** (section 4.8): locked to the maker when sent to more than one place, and a line in the thread of a message.
- **Alerts for a Broadcast text** (section 5.5): `app-chan` is the channel id and `app-sig` is made with its signing key. A Resend
  carries no `app-kind`.
- **A refused Broadcast** goes on `web/` under the same id (section 4.5).
- **The relay takes 4,096 bytes on `web/`**, as on `msh/`, in place of 16,384.
- **The rule of section 4.4:** where the relay asks, it refuses an envelope that names another channel than its topic. What a user sent
  by hand and the relay refused says so (section 4.5).
- **Words:** "Broadcast failed, sent Direct" and the dialog's sentences (section 4.5); "Ask the admin", "Waiting for approval".
- **In the mock:** blue for Broadcast (amber already means a public key); the title of an unread card is white, since green now
  means Direct; only a channel with a public key or none shows a lock. Connection's "Access" group is called "Approvals" and holds
  the inbox and what is approved. Where a user has "Ask the admin", "Waiting" and "Approved", an admin has "Approve", "Deny" and
  "Take back" on the same page; taking history back asks first. "How you send" is the label in place of "Mode", since the choice
  is for sending only.

## 12. Checked, and to prove first

**Tried**, 2026-12-22, on a throw-away copy of the relay at `b9be6ac` with its own test harness: the certificate on SUBSCRIBE that
multicast rests on.

| Case | Result |
|---|---|
| One publish in a channel of three people with four apps | the three other apps and the service account get one copy each; the sender's app, a stranger's app and a radio get none |
| Subscribing with no certificate, another person's, another channel's or a forged one; from an unproven session; from a radio; with a wildcard in place of the channel | the connection is closed, every time |
| Publishing without holding the channel, under someone else's key, or after leaving | `NotAuthorized` |
| Control: the check left out | the stranger does get the message, so these tests can fail |
| 50 channels in one SUBSCRIBE | accepted; 12.5 KB of the 32 KB a packet may have |
| Every relay test with the change in | 265 passed, 0 failed (259 of today's and 6 new) |

One certificate check takes 0.19 ms. A publish with 100 connected apps takes 0.2 to 0.4 ms, whether each is in 0 or in 100
other channels.

**Read, not tried:**

| Where | What |
|---|---|
| `Shared` | a session proves its identity key with a Diffie-Hellman exchange: X25519 between its key and a one-time key of the server, then an HMAC over a nonce and the name of the login (`RelayIdentityProof`). The relay and Relay Services both check it so. A node number is the CRC-32 of the key (`MeshNodeNumber`): 32 bits, and no protection against a made-up key |
| Relay | any web session may publish any envelope on `msh/` today (`TopicAcl`). A topic and its envelope may name different channels, and nothing refuses that; a radio acts on the envelope alone (firmware, `MQTT.cpp`). The publish limit is per connection (`PublishRateLimiter`), and nothing limits connections per person. The publish hook waits for nothing today, and the repeat check remembers a packet in the same step in which it looks it up (`ForwardedWebPackets.TryAdd`) |
| `Shared`, relay | `WebTopic` is the one place that spells `web/` and knows its form, five levels today. Its parser refuses an unknown kind, and `TopicAcl` lists a service account's filters one by one. Nothing else in the relay names a kind. `WebMessage` seals with the topic as associated data |
| MQTTnet 5.2.0 | a SUBSCRIBE's user properties reach the subscription hook. What the publish hook puts in `Response.UserProperties` goes into the PUBACK, and the client's publish result has it. The broker works on one packet of a client at a time |
| Firmware 2.7.9 to 2.8.3, `MQTT.cpp` | a gateway radio takes a channel packet from MQTT only when it can decrypt it (to 2.7.26 `perhapsDecode` must succeed, from 2.8.3 `passesRoutingAuthGate` must accept). An open (`decoded`) packet it takes only with its own MQTT encryption off, and then sends it on with the channel's key. It passes a `PKI` packet on when it is for itself or it knows both nodes |
| Firmware 2.7.25 to 2.8.3, `Router.cpp`, `MQTT.cpp`, `NodeInfoModule.cpp` | acknowledgments, NodeInfo, positions and traceroutes are not sealed: they go to the other node on a channel (from 2.8.1 an acknowledgment is sealed when no channel fits). A gateway with encryption on uploads every sealed message it hears, also between other nodes. A radio takes in a NodeInfo it overhears. Without the recipient's key it refuses to send a message. It asks a node it does not know for its NodeInfo by itself, unless the channel is busy or its node list is full, in 2.8.3 half full (`MeshService.cpp`) |
| Relay Services | Push asks History in six places and nowhere else. Adding a lease is the one route that asks for an approved user. Without `Store:Url`, History keeps packets in its own memory. The store refuses a bucket it cannot parse |
| Web app | the unasked broadcasts of section 4.1; `ChannelService` used 65 times in 20 files; `IsDirect` 66 times in 30 files of app and server code and 63 times in 32 test files; 18 lines show "direct message" to a user (all recounted 2026-12-23); a thread is keyed by its channel's name or a node number (`ConversationKey`); no envelope the app builds is open (`decoded`); a sealed name only fills a blank (`RecordContact`); a `web/` message of any kind but `mode`, `ack` and `react` is read as a text (`HandleWebAsync`); missing History routes show as "The server does not offer history." |

**To prove on a throw-away copy before building:**

1. A wait in the relay's publish hook holds up only that one client.
2. The reason of a refusal reaches the web app in the PUBACK, through the browser's WebSocket.
3. A SUBSCRIBE with user properties works from the web app in a Release build.
4. The derivations of section 5.2, with pinned vectors from a second implementation, as for v0.2. The trial above used today's
   certificate.
5. Sections 4.3 and 4.6 with real firmware (`meshtasticd`), on a channel nobody approved: two radios talk through the relay as
   today, a radio's message reaches the web user, and the answer is refused until that conversation is approved.
   Started with a config file whose LoRa module is `sim`, not with `-s`: that flag switches the sealing of messages off (read in
   firmware), so the tests by hand so far, made with `-s`, cannot have shown a radio's sealed message.

## 13. Order of work and release

Every question is answered. How the work is cut into lanes for background workers, with phases, gates, the brief of each worker
and the tests of each lane, is on its own page: [conversation-modes-runbook.md](conversation-modes-runbook.md).

Guards that are new or grow: `RadioSafety_ADirectChannel_NeverReachesARadio`, `ADirectChannel_PublishesNothingOnMsh`,
`NoServicesAssembly_HoldsStoredHistory`, and those of [approvals-contract.md](approvals-contract.md), section 5.
`NoServerAssembly_OpensAMessage` learns the new seal, `NoContract_CarriesAKey` the new records, and the secret and private keys of
section 5.2 join what `NothingSent_CarriesAPrivateKeyOrPsk` searches for.

**Release order**, a proposal for the go-ahead. Relay Services' new subscriptions need the new relay first, so the relay goes first,
with Relay Services registered (`RelayServices`):

1. **The relay.** The rules of sections 4.3 and 4.4 hold from its start (user, 2026-12-23): as long as Relay Services cannot answer,
   nothing a web app sends passes on `msh/`. Radios go on.
2. **The store.** Its restart empties the stored history.
3. **Relay Services.**
4. **The web app.** Then admins approve the channels that web users are to broadcast on.

All four are one sitting. The new relay refuses the `web/` subscriptions of an app or a Relay Services from before and closes that
connection, until each is released too. That is accepted (section 11.1).

By hand, as nothing old is kept working: in Relay Services' state folder `history.json`, `access.json` and `subscriptions.json` go
(keeps, leases, approved users, and the push registrations, which are all made anew); each web app is cleared and set up anew,
because channels and their threads are saved in a new form.
