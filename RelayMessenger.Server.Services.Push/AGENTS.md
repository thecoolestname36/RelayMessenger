# AGENTS.md (RelayMessenger.Server.Services.Push)

Web Push module of Relay Services (`docs/relay-services-plan.md` section 2, "Push" and "Alerts"). A class library: references
`Server.Services.Common` and `Shared` only (an assembly-reference test enforces it). It never publishes to MQTT.

## Entry point
`PushModule.AddPushModule(services, configuration)`: does nothing unless `Push:Enabled` is true. Then it registers options, storage,
services, the sender, `PushIngestHandler` (`AddRelayConnection<PushIngestHandler>("push", "Push:Relay")`), `PushAccessSubscriber`
(an `IAccessSubscriber`) and the controllers (`AddApplicationPart`). Tests use the internal `AddPushServices` (no relay
connection) and `AddPushControllers`.

## Layout (one type per file)
- `Controllers/`: `PushController` (vapid, subscribe, unsubscribe, check), `PushLeasesController`, `PushAdminController`. They bind, authorise
  (`ServicesAuth` policies), call a service and map a `PushResult` to RFC 9457 `ProblemDetails` with the `code` extension.
- `Services/`: `PushLeaseService`, `SubscriptionService` (all rules), `Alerts` (which packets alert whom), `PushIngestHandler`, `MeshChannelKey`,
  `EndpointPolicy`, `WebPush` (RFC 8291), `Vapid` (RFC 8292), `WebPushClient` (typed `HttpClient`, no redirects), `PushQueue`, `SeenPackets`.
- `Storage/`: `IPushLeaseRepository` (`push.json`: leases and channel keys, owner-only file) and `ISubscriptionRepository` (`subscriptions.json`),
  each with a memory and a JSON implementation, async with `CancellationToken`. Contract tests run against the interface.
- `Options/`: `PushOptions` (`Push`), `PushOptionsValidator` (`ValidateOnStart`), `VapidKeyStartup` (a post-configure step: generates a missing
  VAPID key into `appsettings.Local.json` before validation; writes nothing while the subject is refused).
- `Hosted/`: `PushDispatcher` (sends the queue), `PushStartup` (drops leases of channels no longer kept; follows `IKeptConversations.Unkept`).

## Rules
- A channel is push-enabled while History keeps it (`IKeptConversations`, checked at send time) **and** a push lease holds its key.
  A DM has no lease: kept = enabled. With `IKeptConversations.IsEnabled` false nothing is offered or alerted and nothing is dropped.
- The channel key arrives sealed (`SealedPsk`, bound to the conversation text and the uploader's key) and is checked against the id's hash and
  key id. A key of `0x00`/empty is `keyless` (409). Keys are never logged or returned.
- The last lease removed forgets the key. `DELETE /push/leases/{conversation}` removes every lease on the channel. Revoke removes the key's
  leases (option A: a channel left with none stops alerting; any trusted member can upload the key again). Leaving a channel does nothing here.
- Channel alerts: `encrypted` packets only, decrypted with a leased key; plaintext is ignored. A text for one node (a direct message
  sent through the channel) alerts only that node, as kind `dm` naming the sender, so the tap opens the sender's thread; not when the
  recipient muted that sender. Direct (`web/`) texts: the ingest also subscribes `web/1/text/#` (not `mode`, `ack` or `react`: a reaction never alerts, and a channel one, `emoji` and `reply_id` set, is skipped; docs/reactions-plan.md); `Alerts.WebDirectAsync` alerts only the subscription whose key is the topic's `to` (not one that merely has its node number), when `relay-src` is `web-proven` and `relay-key` is the topic's `from`, the DM is kept, the subscription has `allDirects` and did not mute the sender, and a bound sender node comes only from its bound key; repeats by `(from node, id)` as for DMs, and the alert is the same `dm` alert naming the sender. Push knows neither the mode nor requests, so a request's text alerts like any DM text. DM alerts: PKI outer packet, `relay-src` is
  `radio` or `web-proven`, the DM is kept, the recipient registered `allDirects` and did not mute the sender. Node binding: a bound sender node
  alerts only from its bound key (or a radio); a subscriber whose node is bound to another key gets nothing.
- Trusted-only channels (default-derived keys) need `Approved` at send time.
- The proof of a subscribe is `ChannelKeyProof` over a fresh challenge and the token's key, matched against the stored keys of that channel name.

## Config (`Push`)
`Enabled` (false), `VapidSubject` (mailto: or https:, required), `Vapid:PrivateKey` (generated and saved when empty), `Relay:Username` / `Relay:Password`
(the read-only relay service account). The relay address and region are `Services:RelayUrl`, `Services:Region`; files go in `Services:StateDirectory`.

## Tests
`RelayMessenger.Server.Services.Push.UnitTests`: `PushHost` is a test server with the real module and Moq for `IKeptConversations`,
`ITrustedUsers`, `IHubNotifier`; packets are fed straight to the ingest handler.
