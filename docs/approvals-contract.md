# Approvals: what the relay passes on, what notifies and what is stored

Status: **built**, 2026-12-23. Part of [conversation-modes-plan.md](conversation-modes-plan.md) ("the plan"),
whose question numbers (Q) are used here.

## 1. The layers

Each server adds to the one before it (user, 2026-12-22).

| Servers | A web app | A radio |
|---|---|---|
| Relay | Direct and Broadcast, both free. Broadcast takes the user's own choice. Nothing to approve; no notifications, no history | every packet is passed on, as today |
| Relay + Relay Services | Broadcast needs an admin's approval, for a channel or a message conversation. Until then, and while Relay Services does not answer, channel texts go to the web apps only. It receives what radios send either way. Notifications for conversations an admin approved. No history | every packet is passed on, as today. It is never told |
| Relay + Relay Services + store | the same, with history for conversations an admin approved. Relay Services stores none of it itself (the plan, section 7) | the same |

Web apps and radios work by these rules, whichever way the servers are set up (user, 2026-12-22).

**A relay that has Relay Services registered asks it before it passes on what a web app sends on `msh/`, every time, and keeps
nothing** (user, 2026-12-22). It depends on it from then on, also while Relay Services is down: no answer is a no, and a web app's
broadcast is blocked. A relay that is started without Relay Services administers nothing (user, 2026-12-23). `web/` goes on, and
so do the radios: what a radio sends always passes.

**The rule it serves** (user, 2026-12-22): any web app that tries to broadcast needs an admin's approval. It can receive a broadcast,
but not answer it without that approval (the plan, section 4.4).

Who knows whom:

| Part | Calls | For |
|---|---|---|
| Relay | Relay Services, only when it is registered | one question: may this web app's packet be on `msh/`? |
| Relay Services | the relay | reading `msh/` and `web/` as an MQTT client, as today. It never publishes |
| Relay Services | the store | all stored history: it keeps none itself |
| Store | nobody | |

The relay and Relay Services each know the other for one narrow thing. Neither waits on the other in a circle: the question is
answered from Relay Services' saved approvals alone, never from anything it reads on MQTT.

Two contracts, both owned by Relay Services, the one that is called:

- **A. The question** (section 3): the relay asks, Relay Services says yes or no.
- **B. The approvals** (section 4): people ask, admins decide. For Broadcast, for notifications and for history.

## 2. The relay

### 2.1 The rule

- **Started without Relay Services** (no `RelayServices:PublicKey` and no `Kestrel:Endpoints:Services`): it passes everything on `msh/` on, as today. That is a relay alone,
  and nothing is administered (user, 2026-12-23). It guards nothing new. What it guards today stays: the web apps' publish limit,
  the topic rules, radio safety.
- **With Relay Services registered** (one of the two is set), the rule holds from the relay's start, whether Relay Services is up or
  not (user, 2026-12-23):

| On `msh/`, from a web app | Asked | From a radio |
|---|---|---|
| on a channel's topic, to everyone or to one node: a text, a NodeInfo, a position | is the channel approved? | passes, never asked about |
| a sealed message to one person (the `PKI` topic): a text, an answer, an acknowledgment | is this conversation approved? | the same |

- **It never turns into a relay alone by itself.** When Relay Services was never started, or its key is another, every
  question goes unanswered and every broadcast of a web app is refused. The relay logs an error and goes on, for the radios. Only
  its operator ends the registration, by taking both out.
- **Not asking is a setting of its own** (`RelayServices:AsksForApproval` false): Relay Services then serves history and notifications only. The relay warns at its start that nothing is administered, and an admin's page says so, too
  (section 2.4).
- **It keeps nothing**: no list, no file, no earlier answer. An approval given or taken back holds from the next packet.
- `web/` is never asked about, and listening needs nothing.
- Why it is so: the plan, sections 4.3, 4.4 and 4.6.

### 2.2 The check

For a publish on `msh/`, each step only when the one before passed. Steps 2b and 3 exist only on a relay that has Relay Services
registered:

1. the publish limit (web sessions), as today;
2. topic and size, as today. 2b, for a web session: the envelope can be read, it names the same channel as the topic, and it is
   not an open (`decoded`) one. No web app sends an open packet, also on a channel with no key, and a gateway radio with its MQTT
   encryption off would send one on with the channel's key. A sealed message names no channel hash (0): a radio tries a packet that has
   one on its channels, whatever the envelope says (read in 2.7.26 and 2.8.3, `Router.cpp`);
3. **the question** (section 3), for a web session. A sealed message needs a proven key, and that key's node number as its sender;
4. stamp and pass on, as today.

The relay remembers no packet (user, 2026-12-28; before, one that came again was confirmed and went no further). The app sends a
packet once. When the user sends an unconfirmed message again, it is asked about again and goes on the air again.

### 2.3 What a publisher is told

| Outcome | The publisher gets | Then |
|---|---|---|
| relay alone, or the answer is yes | success | passed on |
| no, from a web app, for a channel | `NotAuthorized`, with `broadcast` = `not-approved` | the app sends the text on `web/` instead; the card says why (the plan, section 4.5) |
| no, from a web app, for a message to a person | the same | "Not sent", with the reason and "Ask the admin"; on `web/` instead when the person was also seen on the web app (user, 2026-12-22) |
| no answer, from a web app | `NotAuthorized`, with `broadcast` = `unchecked` | the same, with the other reason |
| a web app's sealed message under a key that is not proven, or under another node's number | `NotAuthorized`, without `broadcast` | given up. Today it passes, stamped `web` |
| any of today's refusals (a bad topic, too large) | `NotAuthorized`, without `broadcast` | given up, as today. No fallback |

- **The reason travels in the answer**, as a user property `broadcast` on the PUBACK. Read in MQTTnet 5.2.0: what the publish hook
  puts in `Response.UserProperties` goes into the PUBACK, and the client's publish result has it. Tried, in the browser too.
- **Only this answer changes the card**, and lets a text fall back to `web/`. A packet whose confirmation never came is
  "Unconfirmed", and only the user sends it again.
- The relay only names the reason. It never moves a packet from `msh/` to `web/`, and could not: they are sealed with different keys.

### 2.4 What a web app is told when it connects

The CONNACK of a web session carries `broadcast-approval` = `1` on a relay that has Relay Services registered, up or down, and
nothing of it on a relay alone. So the app knows which rules hold before the first send:

- without it, Broadcast is the user's own choice and nothing about approval shows;
- with it, the app shows that Broadcast needs an admin, for a channel and for a message to a radio, and asks one through Relay
  Services;
- with it, in an app that has no address of Relay Services: Broadcast cannot be asked for from this app, and the app says so.

An admin's page shows the approvals whenever Relay Services offers them. Without this property it says above them that this relay
does not ask, so Broadcast is not administered here.

A radio is told nothing, here or later.

## 3. Contract A: the question

Relay Services opens a WebSocket to the relay, `/approval` beside `/msh`, as History and Push open theirs (user, 2026-12-23: "three similar shaped
connections, history, push and admin"), on an endpoint of the relay for Relay Services alone, which a firewall keeps to their server (user, 2026-12-23). The relay sends a
challenge, and Relay Services proves its X25519 key as a web client does (`RelayIdentityProof`, with a label of its own); the relay has the public half in its settings.
No MQTT runs on it. The relay then sends a question as JSON text, numbered, and Relay Services answers with that number.

```
{ "channel": "Hikers", "hash": 113, "id": 7 }                  a packet on a channel's topic, to everyone or to one node
{ "from": "07a37cbc…6d1c7c", "to": "!00002601", "id": 8 }      a sealed message to one person
```

| Answer | Meaning |
|---|---|
| `{ "allowed": true, "id": 7 }` | pass this packet on |
| `{ "allowed": false, "id": 7 }` | refuse it |
| anything else, no connection, or nothing within **2 s** | no answer: refuse it |

- One packet, one question. `channel` and `hash` are what the relay reads in the clear, in the topic and the envelope. Never a
  payload, a PSK or a key. A web app's open (`decoded`) packet never gets this far (section 2.2).
- Only what a web app sends is asked about. `from` is the public key (64 hex) that the session proved at its login, by a
  Diffie-Hellman exchange (X25519, `RelayIdentityProof`). It is never anything the packet claims, and never a node number: that is
  a CRC-32 of the key and can be made to match another key's. `to` is the node number in the packet, because a Meshtastic packet
  names its recipient by nothing else.
- **A sealed message** is allowed when a conversation is approved for Broadcast that has exactly this key as one of its two, and
  whose other key has the node number `to`, or for whose other key an admin has approved the number `to`. From firmware 2.8 on a
  radio's number follows from its key; an older one takes it from its hardware address, and both are supported (user, 2026-12-23,
  question 62). It may be a text, an answer to a radio or an acknowledgment: the relay cannot tell
  them apart, and the rule is the same for all.
- **A packet on a channel's topic** is asked about by its channel alone, also when it goes to one node. So a web user's NodeInfo
  to one radio needs that channel approved: the approval of a conversation covers its sealed messages only (user, 2026-12-23).
- **Answered from the saved approvals alone**, also while the connections of History and Push are down.
- **2 s**, because the web app takes a relay that is silent for 5 s for dead and reconnects.
- The broker works on one packet of a client at a time, so a slow answer holds up that client and nobody else (read in MQTTnet,
  and tried). At most 64 questions are open at once; one more counts as no answer.
- The route is on that endpoint only, and a request that has an `Origin` is refused there. The newest connection is asked; the one before is closed.
- Relay Services cannot tell two channels with one name and one hash apart, so a packet made to look like an approved channel's
  gets a yes. It costs no airtime: a gateway radio takes a channel packet from MQTT only when it can decrypt it (read in firmware
  2.7.9 to 2.8.3, `MQTT.cpp`; the plan, section 12).

## 4. Contract B: the approvals

One way of asking and approving, for three things, **each independent of the other two** (user, 2026-12-23). Each is approved for
a **conversation**, never for a person: a channel for all its members, a message conversation in both directions. There is nothing
smaller (user, 2026-12-23). A web client asks for each, unless an admin approved it in advance, which only a channel can have
(user, 2026-12-23):

| `what` | For | Asked about by |
|---|---|---|
| `broadcast` | a channel, or a message conversation | the relay, through contract A |
| `notifications` | a channel, or a message conversation | Push, inside Relay Services (`IApprovals`) |
| `history` | a channel, or a message conversation. Only where there is a store | History, inside Relay Services (`IApprovals`) |

A conversation is named and proven as everywhere: its id and, for a channel, the member certificate (`ConversationProof`), which
shows that the caller has the key without sending it. In a message conversation the caller is one of its two keys.

**A channel with no key is approved as any other, for all three** (user, 2026-12-23). Its Direct side has a certificate, made from
its name. Its Broadcast side has none: it is named by its id with the empty key (`ch:{hash}:{64 zeros}:{name}`), without a proof.
Any proven user may ask, and an admin approves it in advance by naming it (user, 2026-12-22). `MembershipRule` lets any proven key
into such a side: an unencrypted channel is public, on the air and in what is stored of it.

**A message conversation is named by its two public keys for all three** (`dm:{key}:{key}`), as everywhere. A name proves
nothing. Whoever asks proves their own key, by the Diffie-Hellman exchange of every login, and the relay names the sender of a
packet by the key its session proved (section 3). The other person is named by the asker, and the admin sees whom they approve.

| Route | Who | Does |
|---|---|---|
| `POST /api/v1/approvals/requests` `{ what, conversations: ConversationProof[], label, number, peerNode, thumbprint }` | proven, a member of each | asks for one service. A channel names every side it has, each with its certificate: that is one request and one approval, and Relay Services then knows that the sides are one channel (user, 2026-12-23). One that names its Direct side alone adds the thumbprint of the other (below). Asking again changes nothing. An admin's own is approved at once: so an admin approves a channel without being asked, with the certificate that proves they are in it (user, 2026-12-22) |
| `POST /api/v1/approvals/sides` `{ what, conversations: ConversationProof[2] }` | proven, a member of both sides | names the Broadcast side of a channel that was approved by its Direct side alone: the approval covers it from then on. No request, and nobody is asked: the approval is the channel's. It has to be the side of the approval's thumbprint, else it is refused with `side-taken`. Without an approval nothing changes. A side on a public key, or on none, only an admin adds, because anybody can prove it; for others nothing changes |
| `POST /api/v1/approvals/status` `{ what, conversations: ConversationProof[] }` | proven, a member of each | `approved`, `pending`, `denied` or `none` for each, and with an approved Broadcast the channel's number |
| `POST /api/v1/approvals/requests/withdraw` `{ what, conversation }` | who asked | takes the request back |
| `POST /api/v1/approvals/end` `{ what: "history", conversation }` | proven, one of the two people of a message conversation | ends the approval and deletes what was stored (user, 2026-12-23). It is no denial: either may ask again. For a channel it is refused |
| `GET /api/v1/approvals/admin` | admin | requests and approvals: what, conversation, who, when, whether a channel's key is a public one |
| `POST /api/v1/approvals/admin/approve`, `/deny`, `/withdraw` `{ what, conversation, atMs }` | admin | answers an open request changes an earlier no (`atMs` names the one the admin was shown; another one there since is refused with `changed`), or takes an approval back. It approves nothing that nobody has asked for: a channel is approved in advance by the request of an admin who is in it, a message never (user, 2026-12-23) |
| `POST /api/v1/approvals/admin/forget` `{ what, conversation, atMs }` | admin | removes a saved no from the list, also one that came from taking an approval back: from then on it is as if nobody had asked (`none`, no longer `denied`). It approves nothing, touches no approval and no open request, and `atMs` names the no the admin was shown, else `changed`. One that is gone already is no error (user, 2026-12-23) |

- **`conversation` is any id that a channel has**, and stands for all of its sides.
- **One conversation has one answer for a service**, a yes or a no, for all of it and everybody in it (user, 2026-12-24, for history: "enabled
  for all, or no one"). A channel's Direct side is in every request and every answer, so there is none about what radios write alone. Taking
  a yes back takes it from both sides, and what was stored of either is deleted.
- **A channel's approval for Broadcast has a number**, 0 to 7 (the plan, section 4.2). Whoever asks selects it, the request
  carries it, and Access keeps it with the approval. `status`, the admin's list and the hub tell it, so every member's app sets
  the channel to it. Two channels may have the same one. A request for a channel's Broadcast without a number, or with one outside
  0 to 7, is refused. A message conversation has none.
- **A message's approval for Broadcast can hold a node number for each of its two keys**, beside the one that follows from the key. Whoever
  asks names the other person's (`peerNode`), the admin sees it, and `status` tells it. A request with a number that is not covered yet
  is a new request; what was approved goes on holding until it is answered. For anything else `peerNode` is refused.
- **A Direct side has one Broadcast side.** A request that pairs it with a second one is refused with `side-taken`, and the answer
  names the first (the plan, section 6).
- **`thumbprint`** (user, 2026-12-28): SHA-256 (hex) over `relaymessenger/broadcast-side/v1` and the id of the channel's Broadcast side. A
  request that names the Direct side alone has to carry it, and no other request may. It is kept with the request and the answer, and
  shown to the admin. Once the side itself is known it is no longer needed.
  - Any later request or `sides` call for that channel has to fit it, else `side-taken`: "This channel already exists on the server".
  - An admin's own request holds against it while the side is not known: they are in the channel. An admin's yes to somebody else's
    request does not.
  - An answer saved before this has none. Only an admin adds its side.
- **The server cannot tell that two sides are one channel**: they are made from one name and key, but the public keys show nothing of it.
  So the admin's app checks both, or the one and the thumbprint, where it has the channel or its key is a public one. Two that are not one
  get no "Approve" there. Where it cannot check, it says so.
- **It takes the place of today's access request**, which approves a *user*, for good, to keep history. There are no approved
  users any more (user, 2026-12-22): Access is the admins' keys and these approvals (the plan, section 6).
- **The module that owns a thing has its say before an approval is given** (`IApprovalRule` in `Common`): History refuses a second
  key on one channel bucket, and everything while there is no store. It hears when one is taken back, and deletes what it stored.
- The hub tells the asker and everyone who watches the conversation that its status changed, as for history today.
- Requests are kept in memory, as today's are. **An admin's answers are saved, yes and no** (`approvals.json`):
  what, the conversation, who gave it, when. A no blocks until an admin changes it (user, 2026-12-22); whoever was told no can ask
  again.
- Limits: 100 open requests, 10 of one person.
- `label` is the asker's own name, as today, never the channel's (user, 2026-12-23).
- Broadcast and notifications need no store. Without Access set up for approvals, the routes do not exist and the app shows none of it.

## 5. Where the code lives

| Piece | Where | May refer to |
|---|---|---|
| The order of the checks | relay, `Broker/RelayGuards` | `IBroadcastApproval` |
| `IBroadcastApproval`: yes, no, or no answer | relay, `Broker/` | nothing |
| The route `/approval` and the question on it. The relay calls no other server | relay, `Approval/`, only with Relay Services in the settings | `Shared` |
| The question's route and records | `Shared`, beside `RelayProtocol`, outside `Shared/Services/` | nothing |
| The connection to the relay for the question | `Services.Common`, `Relay/RelayQuestions` | `Shared` |
| The answer to the relay, and requests and approvals | `Services.Access` | `Common`, `Shared` |
| `IApprovals`: is this approved for that conversation? `IApprovalRule`: may it be? | `Services.Common`, beside `ITrustedUsers` | `Shared` |
| Whom a text alerts | `Services.Push` | `Common` (`IApprovals`), `Shared`. Nothing of History |
| What is stored | `Services.History` | `Common` (`IApprovals`, `IApprovalRule`), `Shared`. It keeps no list of its own |
| Asking, status, the card's reasons | web app, `Services/Approvals/` | `Shared` |

Guards:

- `TheRelay_CallsNoOtherServer`: by assembly metadata, nothing in the relay refers to a client of any kind.
- `TheStore_CallsNoOtherServer`: the store refers to none.
- `TheQuestion_IsAnsweredWithoutTheRelay`: Access answers while a module's relay connection is down.
- `ModuleRuleTests`, as today: a module refers to `Common` and `Shared` only.

## 6. Must never break

- **Radio safety.** The answer is a yes or a no about a packet the relay already holds. Relay Services still cannot publish, and no
  stored packet has a way through either contract.
- **No key on a server.** No PSK in any request, answer, log, setting or file here.
- **`web/` does not depend on any of it.**
- **A radio is never held to it**: not asked about, not dropped, not disconnected.
- The relay logs a refusal with the client and the channel's name, never a payload.

## 7. What a client can try

The web app is never trusted. The lock is in the relay, and it asks from server to server.

| A client | What stops it |
|---|---|
| never talks to Relay Services, or blocks it | nothing changes: the relay asks, not the client. Relay Services is only where a client *requests* |
| behaves as if the relay were alone | the same: the relay refuses what is not approved |
| tries to answer the question itself | the relay asks only on the connection that proved the key of Relay Services |
| sends under an approved channel's name and hash with a key of its own | it passes the relay and no radio transmits it (section 3) |
| sends with a key the relay did not prove, or as another node | to a channel as today: the relay stamps it `web`, not `web-proven`, and an approval is about the channel, not the sender. A sealed message is refused (section 2.2) |
| names an approved channel in the topic and another one in the envelope, or a person in one and a channel in the other | refused (section 2.2, step 2b). A radio acts on the envelope and never looks at the topic, so the two have to agree. Firmware always sends them equal |
| sends an open (`decoded`) packet under an approved channel's name | refused (section 2.2, step 2b) |
| approves its own channel | only an admin's key can, and admin keys come from Relay Services' settings |
| answers a radio, or acknowledges its message, without an approval | refused: a radio's message opens nothing |
| names a Broadcast side it made up, or another channel's, for a channel that is approved Direct | refused: it does not fit the approval's thumbprint (section 4) |
| sends the same packet again and again | each one counts for the publish limit and is asked about. What is approved is passed on each time |

What is left, and is so today:

- **Whoever has an approved channel's PSK can use its airtime up to the publish limit**: one packet a second for each connection,
  and nothing limits connections per person. For a channel on a public key that is anybody. An approval decides which channels web apps
  put on the air, not how much (user, 2026-12-23: no limit for a channel as a whole for now).
- **The recipient of a message is a node number**, because a Meshtastic packet has no more. It says where a packet goes, not who
  may send it: the sender is held to the key its session proved.
- **An approved channel whose hash is 0** (1 key in 256) lets a web app hand a sealed message to a gateway radio under that channel's name. The
  radio tries its own private key on what comes with the hash 0 and is for itself (read in 2.7.26 and 2.8.3, `Router.cpp`). It reaches that
  radio only and is not transmitted. The other way round, an approved conversation lets a packet for its radio pass that is made with the key
  of a channel whose hash is 0.
- **On a channel with a public key that is approved for notifications**, any web user's text alerts every subscriber.
- **The admin's inbox can be filled** by made-up identities, up to its cap of 100, as today's access requests can.
- **Whoever has the radio login** publishes without a limit and without approval, as today.

## 8. What each case does

| Case | Effect |
|---|---|
| The relay was started without Relay Services | a relay alone: radios and web apps talk freely, nothing is administered |
| Relay Services is registered, but down, restarting, not started yet, or its key is another | nothing a web app sends passes on `msh/`. Its channel text goes to the web members on `web/` instead, and its card says that the server could not check. Radios go on |
| The relay restarts | nothing to bring back. Relay Services connects again by itself within about 2 s; until then the relay cannot ask, and what a web app broadcasts is refused as in the row above |
| Relay Services is taken out for good | the operator takes the key and the endpoint out: a relay alone again |
| The store is down or absent | Broadcast and notifications are not touched. Nothing is stored |

**At a release** Relay Services is registered with the new relay from the start. Until it answers and an admin has approved a
channel, what web apps broadcast is refused (the plan, section 13).

## 9. Tests the contracts need

- **The relay alone:** everything passes, as every test of today expects, unchanged; no question is asked; its CONNACK says
  nothing of approval; told not to ask, it warns at its start.
- **The relay, with a fake Relay Services, for a web app:** yes, no, no answer, a slow answer (another client is served
  meanwhile), a wrong key; the refusal carries its reason, one of today's refusals carries none; a packet that got a no goes
  through when sent again after a yes; one that is sent again is asked about again, and goes out again only with a yes; a sealed message is asked about with the key its session proved, and refused when the
  packet names another sender; an envelope that names another channel than its topic is refused, and so is an open (`decoded`)
  one; with half of the settings, or a Relay Services that never connected, every broadcast is refused and the relay still runs; a `web/`
  message causes no question; the CONNACK says `broadcast-approval` = `1`.
- **For a radio:** everything it sends passes, and none of it causes a question.
- **Access:** the question is answered from the saved approvals alone; an approved conversation holds
  both ways and for nobody else; an approval for a channel holds for both its sides, also for one that was added later with an
  approved request; a packet to one node on a channel's topic is allowed by its channel alone, never by a conversation; a message
  conversation's approval answers the question for its own key and the other's node number, the one of the key and one that was
  approved with it, and a made-up key with an approved person's node number gets a no; a second Broadcast side for one Direct side is refused and told the first; a channel named by its Direct side alone carries the
  thumbprint of the other, and a side that does not fit it is refused; a channel's request
  for Broadcast carries its number, the approval keeps it and the status tells it; two channels may have the same number; a
  request without one is refused; only a member requests; an admin approves a channel without a request only with its certificate,
  or with an empty key by its name; a message conversation that neither of the two asked for cannot be approved; a no survives a
  restart; the status of a conversation the caller is not in is not told; approve, deny, withdraw; approvals survive a restart; an
  approval for one thing is none for another; a module's rule can refuse one.
- **Push:** a text alerts only in a conversation approved for notifications, with or without a store; a channel's Direct text
  alerts from `web/`, a web app's Broadcast text from `msh/` by its signature, a radio's text never; a text that is sent again
  does not alert again; nothing in Push refers to History.
- **History:** a conversation approved for history is stored, and one that is not is not; a channel approved by its Direct side alone is stored
  whole once a member names the other one, without a second answer; taken back, what was stored of both sides is deleted
  at once; a new member gets what is sent from when they joined, or from when the link they came with was made, and a returning one everything since they were there;
  a stamp that is changed, another member's or for another channel gives nothing; either person
  of a message conversation ends its history, and nobody but the admin a channel's; no approval is given without a store, or for a
  second key on one channel bucket; an unencrypted channel's packets are stored in the form radios send them, an open (`decoded`)
  upload never, and any proven key that names the channel loads them.
- **Web app:** a Broadcast text goes out on `msh/` only, and a Direct one on `web/` only; a refusal changes the card, names the
  reason and sends the text on `web/` once, under the same id, to a person only when they have the web app; a Resend shows once; a
  lost confirmation does neither, and the app sends nothing twice by itself; nothing an app has received ever goes on `msh/`; without Relay Services nothing about approval
  shows.
- **Together**, real relay and host: an approval lets the next packet through to a radio; a withdrawal stops the next one; a radio's
  message reaches the web user, and the answer passes only once that conversation is approved; with the host stopped, nothing a web
  app sends passes on `msh/`, a radio's text does, and a Direct text still arrives.
- **To prove first, on a throw-away copy:** that waiting in the publish hook holds up only the one client, and that the reason
  reaches the web app in the PUBACK (the plan, section 12).

## 10. Open here

Nothing. The questions that touched the contracts are answered in the plan, section 11.2.
