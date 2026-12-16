// RelayMessenger.Push: the Web Push sender (docs/push-notifications-poc-plan.md; its "POC scope" section wins).
//
// It reads the relay through the same /msh WebSocket the browsers use, as an anonymous web client, and only subscribes: it
// never publishes. It decrypts the packets of the channels it is configured for, and for a text message sends an encrypted
// Web Push (RFC 8291, VAPID RFC 8292) carrying only the kind and the channel name. No text, sender or node leaves this
// process. Browsers register through its HTTP API, per channel, with an identity proof, a proof of the channel's PSK and
// the channel's ApiKey. Config: appsettings.Local.json (git-ignored).

using RelayMessenger.Push;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile(PushConfig.LocalFileName, optional: true, reloadOnChange: false)
    .AddEnvironmentVariables().AddCommandLine(args);
try
{
    PushApp.Create(builder).Run();
    return 0;
}
catch (PushConfigException ex)
{
    Console.Error.WriteLine("RelayMessenger.Push cannot start: " + ex.Message);
    return 1;
}

namespace RelayMessenger.Push
{
    using System.Buffers.Binary;
    using System.Buffers.Text;
    using System.Collections.Concurrent;
    using System.Net;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Encodings.Web;
    using System.Text.Json;
    using System.Text.Json.Nodes;
    using System.Threading.Channels;
    using Meshtastic.Protobufs;
    using MQTTnet;
    using MQTTnet.Formatter;
    using MQTTnet.Protocol;
    using Org.BouncyCastle.Asn1.Nist;
    using Org.BouncyCastle.Crypto.Engines;
    using Org.BouncyCastle.Crypto.Modes;
    using Org.BouncyCastle.Crypto.Parameters;
    using RelayMessenger.Shared;

    // ===== The web application =====

    internal static class PushApp
    {
        public const int MaxBodyBytes = 16 * 1024;

        /// <summary>Loads and checks the config (generating missing secrets) and builds the service.</summary>
        /// <param name="pushHandler">Where pushes are sent; tests give a fake.</param>
        /// <exception cref="PushConfigException">The config is not usable: the service must not start.</exception>
        public static WebApplication Create(WebApplicationBuilder builder, HttpMessageHandler? pushHandler = null, TimeProvider? time = null)
        {
            var config = PushConfig.Load(builder.Configuration, builder.Environment.ContentRootPath);
            var clock = time ?? TimeProvider.System;
            var queue = System.Threading.Channels.Channel.CreateBounded<PushJob>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest });

            builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = MaxBodyBytes);
            builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = false);
            builder.Services.AddSingleton(sp =>
            {
                var store = new SubscriptionStore(config.SubscriptionFile, clock, sp.GetRequiredService<ILogger<SubscriptionStore>>());
                store.Prune(config.Channels);
                return store;
            });
            builder.Services.AddSingleton(sp => new Alerts(config.Region, config.Channels, sp.GetRequiredService<SubscriptionStore>(), queue.Writer, clock,
                sp.GetRequiredService<ILogger<Alerts>>()));
            builder.Services.AddHostedService(sp => new RelaySubscriber(config.RelayUrl, Alerts.Filters(config.Region, config.Channels),
                sp.GetRequiredService<Alerts>().OnPacket, sp.GetRequiredService<ILogger<RelaySubscriber>>()));
            builder.Services.AddHostedService(sp => new PushSender(config.Vapid, sp.GetRequiredService<SubscriptionStore>(), queue.Reader,
                pushHandler ?? new SocketsHttpHandler { AllowAutoRedirect = false }, sp.GetRequiredService<ILogger<PushSender>>()));

            var app = builder.Build();
            foreach (var notice in config.Notices) notice(app.Logger);
            app.Logger.LogInformation("VAPID public key: {PublicKey}", config.Vapid.PublicKey);
            MapApi(app, config, new Challenges(clock));
            return app;
        }

        private static void MapApi(WebApplication app, PushConfig config, Challenges challenges)
        {
            var store = app.Services.GetRequiredService<SubscriptionStore>();
            var channels = config.Channels.ToDictionary(c => c.Name, StringComparer.Ordinal);

            // CORS: only the listed web app origins; every other browser origin is refused (fail closed when the list is empty).
            app.Use(async (ctx, next) =>
            {
                var origin = ctx.Request.Headers.Origin.ToString();
                if (origin.Length > 0)
                {
                    if (!config.AllowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return;
                    }
                    ctx.Response.Headers["Access-Control-Allow-Origin"] = origin;
                    ctx.Response.Headers["Access-Control-Allow-Headers"] = "content-type";
                    ctx.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
                    ctx.Response.Headers.Vary = "Origin";
                }
                if (HttpMethods.IsOptions(ctx.Request.Method)) { ctx.Response.StatusCode = StatusCodes.Status204NoContent; return; }
                await next();
            });

            app.MapGet("/vapid", () => Results.Ok(new PushVapidResponse(config.Vapid.PublicKey)));

            app.MapGet("/challenge", () =>
            {
                var (id, challenge) = challenges.Create();
                return Results.Ok(new PushChallengeResponse(id, Convert.ToBase64String(challenge)));
            });

            app.MapPost("/check", (PushCheckRequest req) =>
            {
                if (Prove(challenges, req.Key, req.Id, req.Answer, out var proof) is { } refused) return refused;
                if (!IsChannelList(req.Channels)) return Results.BadRequest();
                var results = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var c in req.Channels)
                {
                    if (Allowed(channels, c, proof.Challenge) is not null) results[c.Name] = PushResults.Allowed;
                    else results.TryAdd(c.Name, PushResults.Unlisted);
                }
                return Results.Ok(new PushCheckResponse(results));
            });

            app.MapPost("/subscribe", (PushSubscribeRequest req) =>
            {
                if (Prove(challenges, req.Key, req.Id, req.Answer, out var proof) is { } refused) return refused;
                if (!EndpointPolicy.IsAllowed(req.Endpoint)) return Results.BadRequest("endpoint");
                if (!WebPush.IsSubscriberKey(req.P256dh)) return Results.BadRequest("p256dh");
                if (!WebPush.TryDecode(req.Auth, WebPush.AuthLength, out _)) return Results.BadRequest("auth");
                if (!IsChannelList(req.Channels)) return Results.BadRequest("channels");

                var accepted = new Dictionary<string, StoredChannel>(StringComparer.Ordinal);
                foreach (var c in req.Channels)
                    if (Allowed(channels, c, proof.Challenge) is { } channel) accepted[channel.Name] = new StoredChannel(channel.Name, channel.KeyId);
                var rejected = req.Channels.Select(c => c.Name).Where(n => !accepted.ContainsKey(n)).Distinct(StringComparer.Ordinal).ToArray();

                if (!store.Replace(proof.Key, req.Endpoint, req.P256dh, req.Auth, [.. accepted.Values]))
                    return Results.StatusCode(StatusCodes.Status429TooManyRequests);
                return Results.Ok(new PushSubscribeResponse([.. accepted.Keys], rejected));
            });

            app.MapPost("/unsubscribe", (PushUnsubscribeRequest req) =>
            {
                if (Prove(challenges, req.Key, req.Id, req.Answer, out var proof) is { } refused) return refused;
                if (string.IsNullOrEmpty(req.Endpoint)) return Results.BadRequest("endpoint");
                store.Remove(proof.Key, req.Endpoint);
                return Results.NoContent();
            });
        }

        /// <summary>The identity proof of a request: null when it holds, else the answer to give (400 malformed, 401 not proven).</summary>
        private static IResult? Prove(Challenges challenges, string? key, string? id, string? answer, out (string Key, byte[] Challenge) proof)
        {
            proof = default;
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(id) || string.IsNullOrEmpty(answer)) return Results.BadRequest();
            byte[] publicKey, mac;
            try { publicKey = Convert.FromBase64String(key); mac = Convert.FromBase64String(answer); }
            catch (FormatException) { return Results.BadRequest(); }
            if (challenges.Open(id) is not var (oneTimePrivateKey, challenge) ||
                !RelayIdentityProof.Verify(oneTimePrivateKey, publicKey, challenge, id, mac)) return Results.Unauthorized();
            proof = (Convert.ToBase64String(publicKey), challenge);
            return null;
        }

        private static bool IsChannelList(IReadOnlyList<PushChannelProof>? list) => list is not null && list.All(c => c?.Name is not null);

        /// <summary>
        /// The configured channel this entry proves (PSK and ApiKey), or null. An unknown channel, a wrong proof and a wrong key
        /// all answer the same, so nobody can probe which channels or keys exist.
        /// </summary>
        private static PushChannel? Allowed(Dictionary<string, PushChannel> channels, PushChannelProof entry, byte[] challenge)
        {
            if (!channels.TryGetValue(entry.Name, out var channel) || entry.Proof is null || entry.ApiKey is null) return null;
            Span<byte> proof = stackalloc byte[PushProof.Length];
            if (!Convert.TryFromBase64String(entry.Proof, proof, out var length) || length != PushProof.Length) return null;
            var pskOk = PushProof.Verify(channel.Mesh.Key, challenge, channel.Name, proof);
            var keyOk = channel.IsApiKey(entry.ApiKey);
            return pskOk & keyOk ? channel : null;
        }
    }

    // ===== Settings =====

    internal sealed class PushSettings
    {
        public RelaySettings Relay { get; set; } = new();
        public string[] AllowedOrigins { get; set; } = [];
        public string SubscriptionFile { get; set; } = "subscriptions.json";
        public string VapidSubject { get; set; } = "";
        public VapidSettings Vapid { get; set; } = new();
        public List<ChannelSetting> Channels { get; set; } = [];
    }

    internal sealed class RelaySettings
    {
        public string Url { get; set; } = "";
        public string Region { get; set; } = "";
    }

    internal sealed class VapidSettings { public string PrivateKey { get; set; } = ""; }

    internal sealed class ChannelSetting
    {
        public string Name { get; set; } = "";
        public string Psk { get; set; } = "";
        public string ApiKey { get; set; } = "";
    }

    internal sealed class PushConfigException(string message) : Exception(message);

    /// <summary>One channel the service pushes for.</summary>
    internal sealed class PushChannel(MeshChannelKey mesh, string apiKey)
    {
        private readonly byte[] _apiKeyHash = SHA256.HashData(Encoding.UTF8.GetBytes(apiKey));

        public MeshChannelKey Mesh { get; } = mesh;
        public string Name => Mesh.Name;

        /// <summary>A short hash of the ApiKey, stored with each subscription: which key it was registered with.</summary>
        public string KeyId => Base64Url.EncodeToString(_apiKeyHash.AsSpan(0, 8));

        /// <summary>Constant-time comparison of a presented ApiKey.</summary>
        public bool IsApiKey(string candidate) => CryptographicOperations.FixedTimeEquals(_apiKeyHash, SHA256.HashData(Encoding.UTF8.GetBytes(candidate)));
    }

    /// <summary>The checked config the service runs on. <see cref="Notices"/> are what to log about secrets generated now.</summary>
    internal sealed record PushConfig(Uri RelayUrl, string Region, string[] AllowedOrigins, string SubscriptionFile,
        IReadOnlyList<PushChannel> Channels, Vapid Vapid, IReadOnlyList<Action<ILogger>> Notices)
    {
        public const string LocalFileName = "appsettings.Local.json";

        /// <summary>
        /// Checks the whole <c>Push</c> section, then generates the missing ApiKeys and VAPID key and saves them into
        /// <see cref="LocalFileName"/> in <paramref name="contentRoot"/>. Nothing is written for a config that is refused.
        /// </summary>
        public static PushConfig Load(IConfiguration configuration, string contentRoot)
        {
            var settings = configuration.GetSection("Push").Get<PushSettings>() ?? new PushSettings();

            if (!Uri.TryCreate(settings.Relay?.Url, UriKind.Absolute, out var url) || url.Scheme is not ("ws" or "wss"))
                throw new PushConfigException("Push:Relay:Url must be the relay's WebSocket address, ws:// or wss:// (for example wss://relay.example.com/msh).");
            var region = settings.Relay.Region ?? "";
            if (region.Split('/').Any(level => !IsTopicLevel(level)))
                throw new PushConfigException("Push:Relay:Region is required: the root topic after msh/ (for example US or US/CA), without '+', '#', empty levels or control characters.");
            var subject = settings.VapidSubject ?? "";
            if (!(subject.StartsWith("mailto:", StringComparison.Ordinal) && subject.Length > "mailto:".Length) &&
                !(subject.StartsWith("https://", StringComparison.Ordinal) && subject.Length > "https://".Length))
                throw new PushConfigException("Push:VapidSubject must be a mailto: or https: address.");
            if (string.IsNullOrWhiteSpace(settings.SubscriptionFile)) throw new PushConfigException("Push:SubscriptionFile is empty.");

            var entries = settings.Channels ?? [];
            if (entries.Count == 0) throw new PushConfigException("No channel is configured (Push:Channels).");
            var keys = new List<MeshChannelKey>();
            for (var i = 0; i < entries.Count; i++)
            {
                var name = entries[i]?.Name ?? "";
                if (string.IsNullOrWhiteSpace(name)) throw new PushConfigException($"Push:Channels:{i}:Name is empty.");
                if (!IsTopicLevel(name) || name == "PKI")
                    throw new PushConfigException($"Push:Channels:{i}:Name cannot be a channel topic: no '/', '+', '#' or control characters, and not PKI (direct messages).");
                if (keys.Any(k => k.Name == name)) throw new PushConfigException($"Channel \"{name}\" is configured twice.");
                keys.Add(MeshChannelKey.From(name, entries[i].Psk) ?? throw new PushConfigException(
                    $"Channel \"{name}\": Psk must be base64 of 1, 16 or 32 bytes (unencrypted channels are not supported)."));
                var apiKey = entries[i].ApiKey;
                if (!string.IsNullOrEmpty(apiKey) && !PushProof.IsValidKey(apiKey))
                    throw new PushConfigException($"Channel \"{name}\": ApiKey must be {PushProof.MinKeyLength} to {PushProof.MaxKeyLength} characters of A-Z a-z 0-9 - _ (clear it to have one generated).");
            }

            var privateKey = settings.Vapid?.PrivateKey ?? "";
            if (privateKey.Length > 0 && Vapid.Load(privateKey, subject) is null)
                throw new PushConfigException("Push:Vapid:PrivateKey is not a P-256 private key (32 bytes, base64url). Restore the right one: a new key voids every subscription.");

            var notices = new List<Action<ILogger>>();
            var apiKeys = entries.Select(e => e.ApiKey ?? "").ToArray();
            if (privateKey.Length == 0 || apiKeys.Any(k => k.Length == 0))
            {
                var file = new LocalSettingsFile(Path.Combine(contentRoot, LocalFileName));
                for (var i = 0; i < apiKeys.Length; i++)
                {
                    if (apiKeys[i].Length > 0) continue;
                    var (name, apiKey) = (keys[i].Name, Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(24)));
                    file.SetApiKey(i, name, apiKey);
                    apiKeys[i] = apiKey;
                    notices.Add(log => log.LogInformation("Generated ApiKey for channel \"{Name}\": {Key} (written to appsettings.Local.json)", name, apiKey));
                }
                if (privateKey.Length == 0)
                {
                    privateKey = Vapid.GeneratePrivateKey();
                    file.SetVapidPrivateKey(privateKey);
                    notices.Add(log => log.LogInformation("Generated a VAPID private key (written to appsettings.Local.json). Back it up: losing it voids every subscription."));
                }
                file.Save(); // before anything uses or logs a new secret: never run with one that could not be saved
            }

            return new PushConfig(url, region, (settings.AllowedOrigins ?? []).Select(o => (o ?? "").TrimEnd('/')).Where(o => o.Length > 0).ToArray(),
                Path.Combine(contentRoot, settings.SubscriptionFile), keys.Select((k, i) => new PushChannel(k, apiKeys[i])).ToArray(),
                Vapid.Load(privateKey, subject)!, notices);
        }

        private static bool IsTopicLevel(string level) => level.Length > 0 && !level.Any(c => c is '/' or '+' or '#' || char.IsControl(c));
    }

    /// <summary><c>appsettings.Local.json</c>, read to add generated secrets to it while keeping every other setting.</summary>
    internal sealed class LocalSettingsFile
    {
        private readonly string _path;
        private readonly JsonObject _root;

        public LocalSettingsFile(string path)
        {
            _path = path;
            try
            {
                _root = !File.Exists(path) ? new JsonObject(new JsonNodeOptions { PropertyNameCaseInsensitive = true })
                    : JsonNode.Parse(File.ReadAllText(path), new JsonNodeOptions { PropertyNameCaseInsensitive = true },
                        new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                      ?? throw new PushConfigException($"{path} is not a JSON object.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                throw new PushConfigException($"Cannot read {path}: {ex.Message}");
            }
        }

        public void SetApiKey(int index, string name, string apiKey)
        {
            var channel = ((_root["Push"] as JsonObject)?["Channels"] as JsonArray) is { } list && index < list.Count ? list[index] as JsonObject : null;
            if (channel is null || Text(channel["Name"]) != name || Text(channel["ApiKey"]) is not (null or ""))
                throw new PushConfigException($"Channel \"{name}\" has no ApiKey, and one cannot be written back: the channel does not come from {PushConfig.LocalFileName} " +
                    "(environment variables or another source set it). Configure the channel in that file, or set its ApiKey yourself.");
            channel["ApiKey"] = apiKey;
        }

        public void SetVapidPrivateKey(string privateKey)
        {
            var vapid = Child(Child(_root, "Push"), "Vapid");
            if (Text(vapid["PrivateKey"]) is not (null or ""))
                throw new PushConfigException($"Push:Vapid:PrivateKey is empty although {PushConfig.LocalFileName} has one: another source overrides it. It is not replaced.");
            vapid["PrivateKey"] = privateKey;
        }

        public void Save()
        {
            var json = _root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            try { AtomicFile.Write(_path, json + Environment.NewLine); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new PushConfigException($"Cannot write {_path}, so a generated key could not be saved: {ex.Message}");
            }
        }

        private JsonObject Child(JsonObject parent, string name)
        {
            if (parent[name] is JsonObject child) return child;
            if (parent[name] is not null) throw new PushConfigException($"{_path}: \"{name}\" is not an object.");
            child = new JsonObject(new JsonNodeOptions { PropertyNameCaseInsensitive = true });
            parent[name] = child;
            return child;
        }

        private static string? Text(JsonNode? node) => node is null ? null : node.ToString();
    }

    internal static class AtomicFile
    {
        /// <summary>
        /// Replaces the file through a temporary file and a rename. A new file is readable by its owner only; an existing one
        /// keeps its mode, and one that is not writable is left alone.
        /// </summary>
        public static void Write(string path, string text)
        {
            var exists = File.Exists(path);
            if (exists) new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite).Dispose(); // a rename would replace a read-only file
            var temp = path + ".tmp";
            File.Delete(temp); // a leftover would keep its own mode
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            try
            {
                using (var stream = new FileStream(temp, options))
                {
                    stream.Write(Encoding.UTF8.GetBytes(text));
                    stream.Flush(flushToDisk: true);
                }
                if (exists && !OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }
    }

    // ===== Challenges =====

    /// <summary>
    /// Stateless identity challenges, valid one minute: the id is <c>expiry (8) | random (16) | HMAC (16)</c>, and the one-time
    /// key and nonce are derived from it with a secret made at each start, so nothing is stored per request.
    /// </summary>
    internal sealed class Challenges(TimeProvider time)
    {
        private const int SignedLength = 24;
        private const int IdLength = SignedLength + 16;
        public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);

        private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);

        public (string Id, byte[] Challenge) Create()
        {
            var raw = new byte[IdLength];
            BinaryPrimitives.WriteInt64BigEndian(raw, (time.GetUtcNow() + Lifetime).ToUnixTimeMilliseconds());
            RandomNumberGenerator.Fill(raw.AsSpan(8, 16));
            HMACSHA256.HashData(_secret, raw.AsSpan(0, SignedLength)).AsSpan(0, IdLength - SignedLength).CopyTo(raw.AsSpan(SignedLength));
            var id = Base64Url.EncodeToString(raw);
            return (id, Derive(id).Challenge);
        }

        /// <summary>The one-time private key and the 64-byte challenge of an id we made and that has not expired; else null.</summary>
        public (byte[] OneTimePrivateKey, byte[] Challenge)? Open(string? id)
        {
            var raw = new byte[IdLength];
            if (id is null || id.Length != Base64Url.GetEncodedLength(IdLength) || !Base64Url.IsValid(id, out var length) || length != IdLength) return null;
            Base64Url.DecodeFromChars(id, raw);
            var mac = HMACSHA256.HashData(_secret, raw.AsSpan(0, SignedLength)).AsSpan(0, IdLength - SignedLength);
            if (!CryptographicOperations.FixedTimeEquals(mac, raw.AsSpan(SignedLength))) return null;
            if (time.GetUtcNow().ToUnixTimeMilliseconds() >= BinaryPrimitives.ReadInt64BigEndian(raw)) return null;
            return Derive(id);
        }

        private (byte[] OneTimePrivateKey, byte[] Challenge) Derive(string id)
        {
            var priv = HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes("otk" + id));
            var challenge = new byte[RelayIdentityProof.ChallengeLength];
            Org.BouncyCastle.Math.EC.Rfc7748.X25519.ScalarMultBase(priv, 0, challenge, 0); // X25519 clamps the scalar itself
            HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes("nonce" + id)).CopyTo(challenge, RelayIdentityProof.KeyLength);
            return (priv, challenge);
        }
    }

    // ===== Subscriptions =====

    /// <summary>Where a push may be sent: the browser vendors' push services only. The endpoint is client-supplied, so this is the SSRF guard.</summary>
    internal static class EndpointPolicy
    {
        public static bool IsAllowed([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? endpoint)
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || endpoint!.Length > 1024) return false;
            var host = uri.IdnHost.ToLowerInvariant();
            return host == "fcm.googleapis.com" || host.EndsWith(".push.apple.com") || host == "web.push.apple.com" ||
                   host.EndsWith(".push.services.mozilla.com") || host.EndsWith(".notify.windows.com");
        }
    }

    internal sealed record StoredChannel(string Name, string KeyId);

    internal sealed record Subscription(string Key, string Endpoint, string P256dh, string Auth, StoredChannel[] Channels, DateTimeOffset Added)
    {
        /// <summary>The node number of the proven key.</summary>
        public uint Node() => MeshNodeNumber.FromPublicKey(Convert.FromBase64String(Key));
    }

    /// <summary>The registered browser endpoints, kept in <c>subscriptions.json</c>.</summary>
    internal sealed class SubscriptionStore
    {
        public const int MaxEndpointsPerKey = 10;

        private readonly string _path;
        private readonly TimeProvider _time;
        private readonly ILogger _log;
        private readonly Lock _gate = new();
        private readonly List<Subscription> _all = [];

        public SubscriptionStore(string path, TimeProvider time, ILogger log)
        {
            _path = path;
            _time = time;
            _log = log;
            try
            {
                if (!File.Exists(path)) return;
                var read = JsonSerializer.Deserialize<List<Subscription?>>(File.ReadAllText(path), JsonSerializerOptions.Web) ?? [];
                _all.AddRange(read.Where(IsWhole).Select(s => s!));
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // Not fatal: every device registers again at its next app load.
                log.LogWarning("Cannot read the subscriptions in {Path}, starting with none: {Message}", path, ex.Message);
            }
        }

        /// <summary>
        /// Forgets the channels that are no longer configured or were registered under another ApiKey, so changing a key cuts
        /// off everyone who held the old one. Called at startup, the only time the config is read.
        /// </summary>
        public void Prune(IReadOnlyList<PushChannel> configured)
        {
            var current = configured.ToDictionary(c => c.Name, c => c.KeyId, StringComparer.Ordinal);
            lock (_gate)
            {
                var dropped = 0;
                for (var i = _all.Count - 1; i >= 0; i--)
                {
                    var kept = _all[i].Channels.Where(c => current.TryGetValue(c.Name, out var keyId) && keyId == c.KeyId).ToArray();
                    if (kept.Length == _all[i].Channels.Length) continue;
                    dropped += _all[i].Channels.Length - kept.Length;
                    if (kept.Length == 0) _all.RemoveAt(i);
                    else _all[i] = _all[i] with { Channels = kept };
                }
                if (dropped == 0) return;
                _log.LogInformation("Dropped {Count} channel registration(s) made under a changed or removed key", dropped);
                Save();
            }
        }

        private static bool IsWhole(Subscription? s)
        {
            if (s is not { Key: not null, Endpoint: not null, P256dh: not null, Auth: not null, Channels: not null }) return false;
            Span<byte> key = stackalloc byte[RelayIdentityProof.KeyLength];
            return Convert.TryFromBase64String(s.Key, key, out var length) && length == key.Length && s.Channels.All(c => c?.Name is not null);
        }

        /// <summary>
        /// Replaces the channel set of (key, endpoint); an empty set removes the endpoint. An endpoint belongs to one key, so it
        /// is taken from every other. False, changing nothing, when the key already has the most endpoints.
        /// </summary>
        public bool Replace(string key, string endpoint, string p256dh, string auth, StoredChannel[] channels)
        {
            lock (_gate)
            {
                if (channels.Length > 0 && _all.Count(s => s.Key == key && s.Endpoint != endpoint) >= MaxEndpointsPerKey) return false;
                var removed = _all.RemoveAll(s => s.Endpoint == endpoint);
                if (channels.Length > 0) _all.Add(new Subscription(key, endpoint, p256dh, auth, channels, _time.GetUtcNow()));
                else if (removed == 0) return true;
                Save();
                return true;
            }
        }

        public void Remove(string key, string endpoint)
        {
            lock (_gate) if (_all.RemoveAll(s => s.Key == key && s.Endpoint == endpoint) > 0) Save();
        }

        /// <summary>The push service says this endpoint is gone.</summary>
        public void Drop(string endpoint)
        {
            lock (_gate) if (_all.RemoveAll(s => s.Endpoint == endpoint) > 0) Save();
        }

        public Subscription[] For(string channel)
        {
            lock (_gate) return _all.Where(s => s.Channels.Any(c => c.Name == channel)).ToArray();
        }

        public Subscription[] All() { lock (_gate) return [.. _all]; }

        private void Save() => AtomicFile.Write(_path, JsonSerializer.Serialize(_all, JsonSerializerOptions.Web));
    }

    // ===== Channel crypto =====

    /// <summary>A channel this service can read: its name and expanded AES key (Meshtastic rules), the hash on the wire, and the CTR transform.</summary>
    internal sealed class MeshChannelKey
    {
        private static readonly byte[] DefaultPsk = Convert.FromHexString("d4f1bb3a20290759f0bcffabcf4e6901");

        private MeshChannelKey(string name, byte[] key)
        {
            Name = name;
            Key = key;
            byte h = 0;
            foreach (var b in Encoding.UTF8.GetBytes(name)) h ^= b;
            foreach (var b in key) h ^= b;
            Hash = h;
        }

        public string Name { get; }
        public byte Hash { get; }

        /// <summary>The expanded AES key (16 or 32 bytes).</summary>
        public byte[] Key { get; }

        /// <summary>Null for a PSK that is not base64 of 1, 16 or 32 bytes, or that means "no encryption".</summary>
        public static MeshChannelKey? From(string name, string? psk)
        {
            byte[] bytes;
            try { bytes = Convert.FromBase64String((psk ?? "").Trim()); }
            catch (FormatException) { return null; }
            if (bytes.Length == 1 && bytes[0] != 0)
            {
                var key = (byte[])DefaultPsk.Clone();
                key[^1] = (byte)(key[^1] + bytes[0] - 1);
                return new MeshChannelKey(name, key);
            }
            return bytes.Length is 16 or 32 ? new MeshChannelKey(name, bytes) : null;
        }

        /// <summary>AES-CTR (encrypt == decrypt). Nonce = packet id (u64 LE) | from (u32 LE) | 0.</summary>
        public byte[] Transform(byte[] input, uint from, uint packetId)
        {
            var nonce = new byte[16];
            BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(0, 8), packetId);
            BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(8, 4), from);
            var cipher = new Org.BouncyCastle.Crypto.BufferedBlockCipher(new SicBlockCipher(new AesEngine()));
            cipher.Init(true, new ParametersWithIV(new KeyParameter(Key), nonce));
            var output = new byte[input.Length];
            var written = cipher.ProcessBytes(input, 0, input.Length, output, 0);
            cipher.DoFinal(output, written);
            return output;
        }
    }

    // ===== Which packets alert whom =====

    internal sealed record PushJob(Subscription To, string Channel);

    /// <summary>Packets already read, so the copies other gateways upload do not alert again.</summary>
    internal sealed class SeenPackets(TimeProvider time)
    {
        public const int Capacity = 10_000;
        public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

        private readonly Lock _gate = new();
        private readonly HashSet<(uint From, uint Id)> _ids = [];
        private readonly Queue<((uint, uint) Packet, DateTimeOffset At)> _order = new();

        public bool Contains(uint from, uint id)
        {
            lock (_gate)
            {
                var oldest = time.GetUtcNow() - Window;
                while (_order.Count > 0 && _order.Peek().At <= oldest) _ids.Remove(_order.Dequeue().Packet);
                return _ids.Contains((from, id));
            }
        }

        public void Add(uint from, uint id)
        {
            lock (_gate)
            {
                if (!_ids.Add((from, id))) return;
                _order.Enqueue(((from, id), time.GetUtcNow()));
                while (_order.Count > Capacity) _ids.Remove(_order.Dequeue().Packet);
            }
        }
    }

    /// <summary>Reads each packet of a configured channel and queues a push for those it should alert (text messages only).</summary>
    internal sealed class Alerts(string region, IReadOnlyList<PushChannel> channels, SubscriptionStore store, ChannelWriter<PushJob> jobs,
        TimeProvider time, ILogger log)
    {
        private readonly Dictionary<string, PushChannel> _channels = channels.ToDictionary(c => c.Name, StringComparer.Ordinal);
        private readonly SeenPackets _seen = new(time);
        private readonly string _prefix = $"msh/{region}/2/e/";

        /// <summary>One topic filter per configured channel, and nothing broader.</summary>
        public static string[] Filters(string region, IReadOnlyList<PushChannel> channels) => channels.Select(c => $"msh/{region}/2/e/{c.Name}/#").ToArray();

        public void OnPacket(string topic, byte[] payload)
        {
            // Anything outside the configured channels is dropped before it is parsed.
            if (!topic.StartsWith(_prefix, StringComparison.Ordinal)) return;
            var rest = topic[_prefix.Length..];
            var slash = rest.IndexOf('/');
            if (!_channels.TryGetValue(slash < 0 ? rest : rest[..slash], out var channel)) return;

            MeshPacket? packet;
            try { packet = ServiceEnvelope.Parser.ParseFrom(payload).Packet; }
            catch (Google.Protobuf.InvalidProtocolBufferException) { return; }
            if (packet is null) return;
            // A packet without an id cannot be told apart from another, so it is never taken for a repeat.
            if (packet.Id != 0 && _seen.Contains(packet.From, packet.Id)) return;
            var data = Read(channel.Mesh, packet);
            if (data is null) return; // not remembered: a later copy may be readable
            if (packet.Id != 0) _seen.Add(packet.From, packet.Id);
            if (data.Portnum != PortNum.TextMessageApp) return;

            var everyone = packet.To is MeshNodeNumber.Broadcast or 0;
            var count = 0;
            foreach (var subscription in store.For(channel.Name))
            {
                var node = subscription.Node();
                if (node == packet.From || (!everyone && node != packet.To)) continue;
                if (jobs.TryWrite(new PushJob(subscription, channel.Name))) count++;
            }
            if (count > 0) log.LogInformation("Alert for {Count} subscription(s) on channel {Channel}", count, channel.Name);
        }

        /// <summary>
        /// The packet's Data, decrypted here with the channel's key; null if it cannot be. Every configured channel has a key,
        /// so a plaintext packet is never read: anyone who can publish to the topic could have made it.
        /// </summary>
        private static Data? Read(MeshChannelKey key, MeshPacket packet)
        {
            if (packet.PayloadVariantCase != MeshPacket.PayloadVariantOneofCase.Encrypted || packet.Channel != key.Hash) return null;
            var data = Decrypt(key, packet);
            if (data is null || data.Portnum == PortNum.UnknownApp) return null;
            // AES-CTR has no check of its own, and two random bytes can parse as a text with nothing in it.
            return data.Portnum == PortNum.TextMessageApp && data.Payload.IsEmpty ? null : data;
        }

        private static Data? Decrypt(MeshChannelKey key, MeshPacket packet)
        {
            try { return Data.Parser.ParseFrom(key.Transform(packet.Encrypted.ToByteArray(), packet.From, packet.Id)); }
            catch (Google.Protobuf.InvalidProtocolBufferException) { return null; }
        }
    }

    // ===== The relay connection: subscribe only =====

    /// <summary>
    /// An anonymous web client of the relay: MQTT 5 with the relay's authentication method, no username and no identity hello.
    /// It subscribes and never publishes (it sets no will either). Reconnects with backoff; the subscription is renewed on every
    /// connect, and packets sent while it was away are lost.
    /// </summary>
    internal sealed class RelaySubscriber(Uri url, IReadOnlyList<string> filters, Action<string, byte[]> onPacket, ILogger log,
        Func<TimeSpan, CancellationToken, Task>? delay = null) : BackgroundService
    {
        public static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(30);
        public static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(1);
        public static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

        private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

        public string ClientId { get; } = "relay-push-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));

        public MqttClientOptions BuildOptions() => new MqttClientOptionsBuilder()
            .WithWebSocketServer(o => o.WithUri(url.AbsoluteUri))
            .WithClientId(ClientId)
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .WithCleanSession()
            .WithKeepAlivePeriod(KeepAlive)
            .WithTimeout(TimeSpan.FromSeconds(10))
            .WithEnhancedAuthentication(RelayProtocol.AuthMethod, []) // no hello: an anonymous session, never challenged
            .Build();

        protected override async Task ExecuteAsync(CancellationToken ct)
        {
            var backoff = FirstBackoff;
            long? lostAt = null;
            while (!ct.IsCancellationRequested)
            {
                using var client = new MqttClientFactory().CreateMqttClient();
                try
                {
                    var lost = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    client.ApplicationMessageReceivedAsync += e =>
                    {
                        try { onPacket(e.ApplicationMessage.Topic, System.Buffers.BuffersExtensions.ToArray(e.ApplicationMessage.Payload)); }
                        catch (Exception ex) { log.LogWarning("Packet skipped: {Error}", ex.GetType().Name); }
                        return Task.CompletedTask;
                    };
                    client.DisconnectedAsync += e => { lost.TrySetResult(e.Reason.ToString()); return Task.CompletedTask; };

                    var ack = await client.ConnectAsync(BuildOptions(), ct);
                    if (ack.ResultCode != MqttClientConnectResultCode.Success) throw new InvalidOperationException("the relay refused the connection: " + ack.ResultCode);
                    var subscribe = new MqttClientSubscribeOptionsBuilder();
                    foreach (var filter in filters) subscribe.WithTopicFilter(f => f.WithTopic(filter).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce));
                    var granted = await client.SubscribeAsync(subscribe.Build(), ct);
                    if (granted.Items.Any(i => i.ResultCode > MqttClientSubscribeResultCode.GrantedQoS2))
                        throw new InvalidOperationException("the relay refused a subscription");

                    if (lostAt is { } since)
                        log.LogWarning("Connected to the relay again after {Seconds:0.0} s; packets sent in that gap are lost.", Elapsed(since).TotalSeconds);
                    log.LogInformation("Subscribed on {Url}: {Filters}", url, string.Join(", ", filters));
                    lostAt = null;
                    backoff = FirstBackoff;

                    var connectedAt = TimeProvider.System.GetTimestamp();
                    var reason = await lost.Task.WaitAsync(ct);
                    lostAt = TimeProvider.System.GetTimestamp();
                    log.LogWarning("Disconnected from the relay after {Seconds:0} s ({Reason}).", Elapsed(connectedAt).TotalSeconds, reason);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    try { await client.DisconnectAsync(); }
                    catch (Exception ex) { log.LogDebug("Disconnecting failed: {Message}", ex.Message); }
                    break;
                }
                catch (Exception ex)
                {
                    lostAt ??= TimeProvider.System.GetTimestamp();
                    log.LogWarning("Relay connection failed: {Message}", ex.Message);
                }
                try { await _delay(backoff, ct); }
                catch (OperationCanceledException) { break; }
                backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
            }
        }

        private static TimeSpan Elapsed(long since) => TimeProvider.System.GetElapsedTime(since);
    }

    // ===== Web Push =====

    /// <summary>Payload encryption for Web Push (RFC 8291, the <c>aes128gcm</c> content coding of RFC 8188, one record).</summary>
    internal static class WebPush
    {
        public const int PublicKeyLength = 65;
        public const int AuthLength = 16;
        private const int RecordSize = 4096;

        public static bool TryDecode(string? base64Url, int length, out byte[] bytes)
        {
            bytes = [];
            if (string.IsNullOrEmpty(base64Url) || base64Url.Length > 2 * length || !Base64Url.IsValid(base64Url, out var decoded) || decoded != length) return false;
            bytes = Base64Url.DecodeFromChars(base64Url);
            return true;
        }

        /// <summary>A browser's <c>p256dh</c>: an uncompressed P-256 point, on the curve.</summary>
        public static bool IsSubscriberKey([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? p256dh)
        {
            if (!TryDecode(p256dh, PublicKeyLength, out var key) || key[0] != 0x04) return false;
            try { using var imported = Import(key); return true; }
            catch (CryptographicException) { return false; }
        }

        /// <summary>A message body for one subscription, with a fresh key pair and salt.</summary>
        public static byte[] Encrypt(byte[] plaintext, byte[] subscriberKey, byte[] auth)
        {
            using var sender = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            return Encrypt(plaintext, subscriberKey, auth, sender, RandomNumberGenerator.GetBytes(16));
        }

        internal static byte[] Encrypt(byte[] plaintext, byte[] subscriberKey, byte[] auth, ECDiffieHellman sender, byte[] salt)
        {
            using var subscriber = Import(subscriberKey);
            var q = sender.ExportParameters(false).Q;
            byte[] senderKey = [0x04, .. q.X!, .. q.Y!];

            // RFC 8291 section 3.4: the shared secret and the auth secret give the input keying material of RFC 8188.
            var prk = sender.DeriveKeyFromHmac(subscriber.PublicKey, HashAlgorithmName.SHA256, auth);
            var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, [.. "WebPush: info\0"u8, .. subscriberKey, .. senderKey]);
            var cek = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt, "Content-Encoding: aes128gcm\0"u8.ToArray());
            var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt, "Content-Encoding: nonce\0"u8.ToArray());

            byte[] record = [.. plaintext, 0x02]; // the delimiter of the last record
            var header = salt.Length + 4 + 1 + senderKey.Length;
            var body = new byte[header + record.Length + 16];
            salt.CopyTo(body, 0);
            BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(salt.Length), RecordSize);
            body[salt.Length + 4] = (byte)senderKey.Length;
            senderKey.CopyTo(body, salt.Length + 5);
            using var aes = new AesGcm(cek, 16);
            aes.Encrypt(nonce, record, body.AsSpan(header, record.Length), body.AsSpan(header + record.Length));
            return body;
        }

        private static ECDiffieHellman Import(byte[] publicKey) => ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = publicKey[1..33], Y = publicKey[33..] },
        });
    }

    /// <summary>The VAPID key pair (P-256): signs the short-lived JWT that identifies this server to a push service.</summary>
    internal sealed class Vapid
    {
        private readonly ECDsa _key;
        private readonly string _subject;
        private readonly ConcurrentDictionary<string, (string Header, DateTime Expires)> _cache = new();

        private Vapid(ECDsa key, byte[] publicKey, string subject)
        {
            _key = key;
            _subject = subject;
            PublicKey = Base64Url.EncodeToString(publicKey);
        }

        /// <summary>The key a browser passes to <c>pushManager.subscribe</c> (uncompressed point, base64url).</summary>
        public string PublicKey { get; }

        public static string GeneratePrivateKey()
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            return Base64Url.EncodeToString(key.ExportParameters(true).D);
        }

        /// <summary>From the 32-byte private key in base64url; null if it is not one.</summary>
        public static Vapid? Load(string privateKey, string subject)
        {
            if (!WebPush.TryDecode(privateKey, 32, out var d)) return null;
            var curve = NistNamedCurves.GetByName("P-256");
            var scalar = new Org.BouncyCastle.Math.BigInteger(1, d);
            if (scalar.SignValue == 0 || scalar.CompareTo(curve.N) >= 0) return null;
            var publicKey = curve.G.Multiply(scalar).Normalize().GetEncoded(false);
            var key = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                D = d,
                Q = new ECPoint { X = publicKey[1..33], Y = publicKey[33..] },
            });
            return new Vapid(key, publicKey, subject);
        }

        /// <summary>The <c>Authorization</c> header value for one push service (<paramref name="audience"/> = its origin); reused for ~6 h.</summary>
        public string Authorization(string audience)
        {
            var now = DateTime.UtcNow;
            if (_cache.TryGetValue(audience, out var hit) && hit.Expires > now) return hit.Header;
            var header = Base64Url.EncodeToString("""{"typ":"JWT","alg":"ES256"}"""u8);
            var claims = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(
                new { aud = audience, exp = new DateTimeOffset(now.AddHours(12)).ToUnixTimeSeconds(), sub = _subject }));
            byte[] signature;
            lock (_key) signature = _key.SignData(Encoding.ASCII.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            var value = $"vapid t={header}.{claims}.{Base64Url.EncodeToString(signature)}, k={PublicKey}";
            _cache[audience] = (value, now.AddHours(6));
            return value;
        }
    }

    /// <summary>Sends the queued alerts, and forgets the endpoints the push services say are gone.</summary>
    internal sealed class PushSender(Vapid vapid, SubscriptionStore store, ChannelReader<PushJob> jobs, HttpMessageHandler handler, ILogger log) : BackgroundService
    {
        private readonly HttpClient _http = new(handler) { Timeout = TimeSpan.FromSeconds(10) };

        protected override Task ExecuteAsync(CancellationToken ct)
            => Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => RunAsync(ct), ct)));

        private async Task RunAsync(CancellationToken ct)
        {
            await foreach (var job in jobs.ReadAllAsync(ct))
            {
                var host = "";
                try
                {
                    var endpoint = job.To.Endpoint;
                    if (!EndpointPolicy.IsAllowed(endpoint)) continue; // a hand-edited store is not trusted either
                    var uri = new Uri(endpoint);
                    host = uri.Host;
                    using var request = Request(uri, job);
                    using var response = await _http.SendAsync(request, ct);
                    if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) store.Drop(endpoint);
                    else if (!response.IsSuccessStatusCode) log.LogWarning("Push to {Host} answered {Status}", host, (int)response.StatusCode);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) { log.LogWarning("Push to {Host} failed: {Message}", host, ex.Message); }
            }
        }

        private HttpRequestMessage Request(Uri endpoint, PushJob job)
        {
            if (!WebPush.TryDecode(job.To.P256dh, WebPush.PublicKeyLength, out var key) || !WebPush.TryDecode(job.To.Auth, WebPush.AuthLength, out var auth))
                throw new InvalidOperationException("the stored subscription keys are unusable");
            var payload = JsonSerializer.SerializeToUtf8Bytes(new PushPayload(1, PushResults.TextKind, job.Channel), JsonSerializerOptions.Web);
            var content = new ByteArrayContent(WebPush.Encrypt(payload, key, auth));
            content.Headers.ContentType = new("application/octet-stream");
            content.Headers.ContentEncoding.Add("aes128gcm");
            var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = content };
            request.Headers.TryAddWithoutValidation("Authorization", vapid.Authorization($"{endpoint.Scheme}://{endpoint.Authority}"));
            request.Headers.TryAddWithoutValidation("TTL", "3600");
            request.Headers.TryAddWithoutValidation("Urgency", "high");
            request.Headers.TryAddWithoutValidation("Topic", Topic(PushResults.TextKind, job.Channel)); // a newer alert replaces an undelivered one
            return request;
        }

        /// <summary>The push <c>Topic</c> header: a short hash of kind and channel (at most 32 base64url characters, RFC 8030).</summary>
        public static string Topic(string kind, string channel)
            => Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(kind + "\n" + channel)).AsSpan(0, 24)); // 24 bytes: whole base64 groups

        public override void Dispose()
        {
            _http.Dispose();
            base.Dispose();
        }
    }
}
