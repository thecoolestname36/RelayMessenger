# Login flow

Nobody has an account or a password in the web app. The browser makes a key pair (X25519, as a Meshtastic radio does), and
signing in means proving that it holds the **private** key. That key never leaves the browser.

| Who signs in | To what | With |
|---|---|---|
| The web app | the relay, and Relay Services | a proof of its key, once for each |
| A radio | the relay | the radio login (`RelayAuth:Device`) |
| Relay Services (History, Push) | the relay | two read-only accounts (`RelayAuth:Services`) |
| Relay Services | the store | a shared secret (`Store:Key`) |

## The web app signs in

The app signs in to both servers side by side. Chat needs only the relay. If Relay Services is down or not set up, the first
half of the diagram still works.

```mermaid
sequenceDiagram
    autonumber
    participant App as Web app (browser)
    participant Relay as Relay (broker)
    participant Auth as Relay Services: sign-in
    participant Mod as Relay Services: Access, History, Push

    Note over App: First visit: makes a key pair and saves it in this browser.<br/>Node number = crc32(public key)

    rect rgba(80, 140, 255, 0.12)
    Note over App,Relay: Live chat: MQTT 5 over a WebSocket (/msh)
    App->>Relay: Open the WebSocket
    Relay->>Relay: Is this website allowed? (Origin)
    Note right of Relay: Another website: 403, no connection
    App->>Relay: CONNECT: client id web-(random), method relay-x25519, public key
    Relay->>App: AUTH: challenge = one-time public key + nonce
    App->>App: secret = X25519(my private key, one-time public key)<br/>answer = HMAC-SHA256(secret, nonce + client id)
    App->>Relay: AUTH: answer
    Relay->>Relay: Makes the same answer from its one-time private key<br/>and the app's public key, and compares
    Note right of Relay: Right: the session is proven.<br/>Wrong or none in 10 s: connected, but unproven
    Relay->>App: CONNACK: the relay's time, the send limit, web-dm = 1 (proven) or 0
    App->>Relay: SUBSCRIBE msh/(region)/2/e/#35;
    opt web-dm = 1: Direct messages
    App->>Relay: SUBSCRIBE web/1/+/(my key)/+ and web/1/+/+/(my key)
    end
    Relay->>App: SUBACK
    Note over App: "Connected": live messages arrive
    end

    rect rgba(40, 180, 90, 0.12)
    Note over App,Mod: History, access, notifications: HTTPS (/api/v1)
    App->>Auth: GET /auth/challenge
    Auth->>App: challenge id + challenge (valid 1 minute)
    App->>App: Same answer as above, bound to the challenge id
    App->>Auth: POST /auth/token: public key, challenge id, answer
    Auth->>Auth: Checks the answer
    Note right of Auth: Wrong or too old: 401.<br/>The node number belongs to another trusted key: 403
    Auth->>App: Token (valid 15 minutes)
    App->>Mod: GET /access/me, with the token
    Mod->>App: admin, approved or anonymous
    App->>Mod: Open the live-update connection (SignalR, /hub), with the token
    App->>Mod: Watch my conversations
    Note over App,Mod: It only says that something changed, it never carries messages
    end

    Note over App,Mod: Once the relay is connected too
    App->>Mod: POST /history/sync: my conversations
    Mod->>App: Which ones are kept, and how far back history goes
    loop Until nothing is missing, newest first
        App->>Mod: POST /history/page
        Mod->>App: Stored packets, still encrypted
    end
    App->>App: Decrypts them with the keys in this browser
```

- **One proof, used twice.** Both servers check the key the same way (`RelayIdentityProof` in `RelayMessenger.Shared`). The
  answer is bound to the client id or the challenge id, so it cannot be reused for another connection.
- **An unproven session can still chat.** The relay marks its packets `web` instead of `web-proven`, and history treats them as
  untrusted: they are the first to go when the store is full. It has no Direct messages: the relay says `web-dm` = `0` in
  the CONNACK, the app connects again up to three times to have its key proven, and the relay would close a session that
  subscribed to `web/` without a proof.
- **When the token runs out,** or Relay Services restarted, a call answers 401 and the app proves its key again, once, without
  asking the user.
- **The proof is also what Direct messages rest on.** A session may subscribe only to the two `web/` filters that hold its own
  proven key, so only the holder of the private key can read or send what is addressed to it. The topic names are public keys, not
  secrets; the lock is the proof, and the seal between the two keys.
- **Another private key** (Settings → Security) is another identity: the app drops the token and the live-update connection and
  signs in again to both.

## Who may do what

| Level | How you get it | What it adds |
|---|---|---|
| Anonymous | anyone who proves a key | chat, and reading the history of the channels you are a member of that someone keeps, and of your own kept direct messages |
| Approved | an admin approves your request (saved in `access.json`) | keeping history and turning on notifications for your own conversations |
| Admin | your public key is in `Access:AdminKeys` | approving people, and keeping channels for everyone |

Above the level, **a server serves only a member** of a conversation (docs/no-server-keys-plan.md). A DM's two members are its two public keys, which the token proves. A channel's members show a **member certificate**: a signature that the app makes with a key it derives from the channel's key, over its own public key and the channel's name. A server checks it against the channel's public key in the conversation id and never sees the channel's key. History, access requests, the hub and push registrations all ask this one rule.

The token says only which key was proven. The level is looked up on every call, so approving or revoking someone works at once.

### Becoming an approved user

```mermaid
sequenceDiagram
    autonumber
    actor User
    participant App as User's app
    participant S as Relay Services
    participant AdminApp as Admin's app
    actor Admin

    User->>App: Asks to keep a conversation
    App->>S: POST /access/requests, with the token
    S-->>AdminApp: Live update: 1 request waiting
    Admin->>AdminApp: Opens Connection, Admin
    AdminApp->>S: GET /access/admin
    S->>AdminApp: Requests and approved users
    Admin->>AdminApp: Approves
    AdminApp->>S: POST /access/admin/approve
    S->>S: Saves the key in access.json
    S-->>App: Live update: your access changed
    App->>S: GET /access/me
    S->>App: approved
    App->>S: POST /history/leases: keep this conversation
    S->>App: Kept from now on
```

### Becoming the admin

There is no request for this: the server's operator puts your **public** key in `Access:AdminKeys` and restarts Relay Services.
The steps are in the [README](../README.MD#relay-services-relaymessengerserverservices).

## Radios and Relay Services sign in to the relay

```mermaid
sequenceDiagram
    autonumber
    participant Radio
    participant Relay as Relay (broker)
    participant S as Relay Services (History, Push)

    Radio->>Relay: CONNECT: radio user name and password
    alt Right
        Relay->>Radio: CONNACK
        Note over Radio,Relay: May publish and subscribe under msh/
    else Wrong, or no radio login is set up
        Relay->>Radio: Refused
    end

    S->>Relay: CONNECT: its own user name and password
    Relay->>S: CONNACK: the relay's time
    S->>Relay: SUBSCRIBE msh/..., web/1/text/#35;, web/1/mode/#35;, web/1/ack/#35;, web/1/react/#35;
    Note over Relay,S: Read-only: the relay refuses anything it publishes,<br/>so stored messages can never reach a radio
```

A radio has no access to `web/`: neither a subscription nor a publish. A radio reaches the relay on port 1883, or through the Meshtastic phone app over the same WebSocket address as the web app. What
makes it a radio is the login, not the address. A web session can never use a radio's client id, nor a radio a web session's.

## Where this is in the code

| Part | File |
|---|---|
| The proof | `RelayMessenger.Shared/RelayIdentityProof.cs`, `RelayAuthHandler.cs` |
| The browser's key | `RelayMessenger.Client/Services/MeshIdentityService.cs` |
| Signing in, app side | `RelayMessenger.Client/Services/MqttService.cs`, `Services/RelayServices/RelayServicesClient.cs` |
| Signing in, relay side | `RelayMessenger.Server.Relay/Broker/RelayGuards.cs`, `Hosting/OriginCheck.cs` |
| Challenge and token | `RelayMessenger.Server.Services.Common/Controllers/AuthController.cs`, `Challenges/`, `Auth/` |
| Levels and approvals | `RelayMessenger.Server.Services.Access/Services/AccessService.cs` |
