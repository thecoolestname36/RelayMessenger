# AGENTS.md (RelayMessenger.Server.Services.Push)

Web Push module of Relay Services (`docs/conversation-modes-plan.md` §5.5, §8; `docs/no-server-keys-plan.md` §2.9). A class library: references
`Server.Services.Common` and `Shared` only (an assembly-reference test enforces it). It never publishes to MQTT, and it holds no key that opens a message: it reads plain headers and verifies a signature, nothing more.

## Entry point
`PushModule.AddPushModule(services, configuration)`: with `Push:Enabled` false it registers **nothing** (no options, no controller, no relay connection). Otherwise it registers options, storage,
services, the sender, `PushIngestHandler` (`AddRelayConnection<PushIngestHandler>("push", "Push:Relay")`) and the controllers (`AddApplicationPart`). It needs neither History nor a store. Tests use the internal `AddPushServices` (no relay
connection) and `AddModuleControllers`.

## Layout (one type per file)
- `Controllers/`: `PushController` (vapid, subscribe, unsubscribe), `PushAdminController` (the device count). They bind, authorise
  (`ServicesAuth` policies), call a service and map a `PushResult` to RFC 9457 `ProblemDetails` with the `code` extension.
- `Services/`: `SubscriptionService` (the rules of registering), `Alerts` (which packets alert whom), `PushIngestHandler` (subscribes `msh/{region}/2/e/#` and the `text` filter of each `web/` scope), `EndpointPolicy`, `WebPush` (RFC 8291; the one place that encrypts, a notification for a browser), `Vapid` (RFC 8292), `WebPushClient` (typed `HttpClient`, no redirects), `PushQueue`, `SeenPackets`.
- `Storage/`: `ISubscriptionRepository` (`subscriptions.json`, the only file Push writes), with a memory and a JSON implementation, async with `CancellationToken`. Contract tests run against the interface.
- `Options/`: `PushOptions` (`Push`), `PushOptionsValidator` (`ValidateOnStart`), `VapidKeyStartup` (a post-configure step: generates a missing
  VAPID key into `appsettings.Local.json` before validation; writes nothing while the subject is refused).
- `Hosted/`: `PushDispatcher` (sends the queue), `PushStartup` (logs the VAPID public key and contact). Push raises no hub event.

## Rules
- **Only a proven web session alerts, only for a text, only in a conversation approved for notifications** (`IApprovals.IsApprovedAsync(ApprovalKinds.Notifications, id)`, asked for each packet). One test first, for every packet: `relay-src` is `web-proven` with a key. A radio's packet never alerts (a known gap; the app says so). Push never opens a payload.
- **On `web/`** (`web/1/{dm|ch}/text/...`): judged from the topic; `from` must be `relay-key`, and the payload must have an id. A channel's text alerts for `dc:{channel id}` (the relay lets only a member publish there), a message's for `dm:{keyLo}:{keyHi}`.
- **A channel text on `msh/`** (any topic channel but `PKI`): `app-kind` is `text`; `app-chan` (the channel id) is a key and `app-sig` 64 bytes; `to` is everyone and `id` is not 0; `dc:{app-chan}` is approved; `ChannelSignature.VerifyText` holds for `app-chan`, the sender's key, the packet id and the channel name.
- **A message on `msh/`** (`PKI`): `app-kind` is `text`; `app-to` is a key whose node is the packet's `to`; `id` is not 0; the DM of `relay-key` and `app-to` is approved.
- One alert for one message: `(from, id)` is remembered for ten minutes (`SeenPackets`), the same id whichever way it came. A Broadcast text sent again after it went Direct carries no `app-kind`.
- A channel alert goes to every subscription of the channel but the sender's own and names the channel id only. A message alert goes to the subscriptions whose key is the recipient's, with `allDirects`, that have not muted the sender's key.
- **Node binding** at send time: a subscription whose node belongs to an admin's other key gets nothing.
- **Registering** (`subscribe`): each channel is its Direct side (`dc:`) with its member certificate. One bad entry refuses the whole request: `bad-request` (400) for one that does not parse or is no `dc:`, `wrong-key` (400) for a certificate that does not verify (`IMembership`). A channel that is not approved is no error: it is stored and filtered at send time. Mutes are the other person's public key (64 hex). The answer lists each channel's `Enabled` (approved, and the node not bound to another key) and the approved messages that name the caller's key.
- Nothing is stored but the subscriptions. Keys and signatures are never logged.
- The words on the device ("New message" / "New activity") are the service worker's: the alert knows nothing of history.

## Config (`Push`)
`Enabled` (false), `VapidSubject` (mailto: or https:, required), `Vapid:PrivateKey` (generated and saved when empty), `Relay:Username` / `Relay:Password`
(the read-only relay service account). The relay address and region are `Services:RelayUrl`, `Services:Region`; the file goes in `Services:StateDirectory`.

## Tests
`RelayMessenger.Server.Services.Push.UnitTests`: `PushHost` is a test server with the real module and Moq for `IApprovals`,
`ITrustedUsers`, `IHubNotifier`; packets are fed straight to the ingest handler.
