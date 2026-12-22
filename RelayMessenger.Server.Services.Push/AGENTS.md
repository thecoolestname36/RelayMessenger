# AGENTS.md (RelayMessenger.Server.Services.Push)

Web Push module of Relay Services (`docs/no-server-keys-plan.md` §2.9; the notification design is `docs/relay-services-plan.md` section 2, "Push" and "Alerts"). A class library: references
`Server.Services.Common` and `Shared` only (an assembly-reference test enforces it). It never publishes to MQTT, and it holds no key that opens a message: it reads plain headers and verifies a signature, nothing more.

## Entry point
`PushModule.AddPushModule(services, configuration)`: with `Push:Enabled` false it registers **nothing** (no options, no controller, no relay connection). Otherwise it registers options, storage,
services, the sender, `PushIngestHandler` (`AddRelayConnection<PushIngestHandler>("push", "Push:Relay")`) and the controllers (`AddApplicationPart`). Push is not an `IAccessSubscriber`: it keeps nothing a revoke must drop. Tests use the internal `AddPushServices` (no relay
connection) and `AddPushControllers`.

## Layout (one type per file)
- `Controllers/`: `PushController` (vapid, subscribe, unsubscribe, check), `PushAdminController` (the device count). They bind, authorise
  (`ServicesAuth` policies), call a service and map a `PushResult` to RFC 9457 `ProblemDetails` with the `code` extension.
- `Services/`: `SubscriptionService` (the rules of registering and checking), `Alerts` (which packets alert whom), `PushIngestHandler` (subscribes the envelope topics and `web/1/text/#`), `EndpointPolicy`, `WebPush` (RFC 8291; the one place that encrypts, a notification for a browser), `Vapid` (RFC 8292), `WebPushClient` (typed `HttpClient`, no redirects), `PushQueue`, `SeenPackets`.
- `Storage/`: `ISubscriptionRepository` (`subscriptions.json`, the only file Push writes), with a memory and a JSON implementation, async with `CancellationToken`. Contract tests run against the interface.
- `Options/`: `PushOptions` (`Push`), `PushOptionsValidator` (`ValidateOnStart`), `VapidKeyStartup` (a post-configure step: generates a missing
  VAPID key into `appsettings.Local.json` before validation; writes nothing while the subject is refused).
- `Hosted/`: `PushDispatcher` (sends the queue), `PushStartup` (logs the VAPID public key and contact). Push raises no hub event.

## Rules
- **Only a proven web session alerts.** One test first, for every packet: `relay-src` is `web-proven` (and `relay-key` a key), or nothing alerts. A radio's packet never alerts, in a channel or a DM (a known gap; the app says so in Connection → Notifications). With `IKeptConversations.IsEnabled` false nothing is offered or alerted.
- **What a web app says on the packet** is the app headers (`AppHeaders`, which the relay keeps for a proven session and strips for everyone but a service account). Push never opens the packet to learn what it is.
- **A channel text** (any topic channel but `PKI`) alerts when, in this order: `app-kind` is `text`; `app-chan` is a valid public key and `app-sig` is 64 bytes; the envelope's header reads, `to` is everyone and `id` is not 0; the conversation `ch:{hash}:{app-chan}:{topic's channel name}` is kept by History; `ChannelSignature.VerifyText` holds for `app-chan`, the sender (`relay-key`), the packet id and the channel name; on a channel with a public key (`PublicChannelKeys`) the sender is `Approved`; `(from, id)` was not seen in the last ten minutes. Any failure drops the packet silently. The alert goes to every subscription of the conversation but the sender's own; at send time a trusted-only channel needs an approved subscriber.
- **A DM text** (PKI topic) alerts when: `app-kind` is `text`; `app-to` is a valid public key whose node is the packet's `to`; `id` is not 0; the DM `dm:{relay-key}:{app-to}` is kept; not seen in ten minutes. The `dm` alert goes to the subscriptions **whose key is `app-to`**, with `allDirects`, that have not muted the sender's key. A reaction, acknowledgment or shared position carries `app-to` but no `app-kind` `text`, so it never alerts. A `web/1/text/#` message (`web-proven`, `relay-key` = the topic's `from`) is the same four steps with the topic's two keys; `mode`, `ack` and `react` are not subscribed.
- **Node binding** at send time: a subscription whose key node is bound to another trusted key gets nothing. There is no check on a DM's sender: the conversation names the sender's key.
- **Registering** (`subscribe`) and **checking** (`check`): each channel is a `ConversationProof` (id and member certificate). One bad entry refuses the whole request: `bad-request` (400) for one that does not parse, `keyless` (409) for a keyless channel, `wrong-key` (400) for a certificate that does not verify for the caller (`IMembership`). An unkept channel is no error: it is stored and filtered at send time. There is no challenge. Mutes are the other person's public key (64 hex). The answer lists each channel's state (`Enabled` = History keeps it, the subscriber may be alerted; `TrustedOnly` = a public default key) and the kept DMs that name the caller's key.
- Nothing is stored but the subscriptions: no channel key, no lease and no file of them. Keys and signatures are never logged.

## Config (`Push`)
`Enabled` (false), `VapidSubject` (mailto: or https:, required), `Vapid:PrivateKey` (generated and saved when empty), `Relay:Username` / `Relay:Password`
(the read-only relay service account). The relay address and region are `Services:RelayUrl`, `Services:Region`; the file goes in `Services:StateDirectory`.

## Tests
`RelayMessenger.Server.Services.Push.UnitTests`: `PushHost` is a test server with the real module and Moq for `IKeptConversations`,
`ITrustedUsers`, `IHubNotifier`; packets are fed straight to the ingest handler.
