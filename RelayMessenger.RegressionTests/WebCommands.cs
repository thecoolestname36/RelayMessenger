using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.RegressionTests;

/// <summary>The tool's commands that talk to a local test relay (<see cref="WebSession"/>) or Relay Services (<see cref="ServicesClient"/>) as a web client.</summary>
internal static class WebCommands
{
    /// <summary>
    /// <c>webstream</c>: pages a channel's whole stored history from <c>POST /history/page</c> newest first, <paramref name="starts"/>
    /// times over (as a client that keeps re-syncing would). Prints <c>paged: N starts, P packets per start</c> (exit 0, the
    /// counts equal), <c>paged: ... counts differ ...</c> or the first refusal (exit 4).
    /// </summary>
    public static async Task<int> PageAllAsync(string conversation, string? proof, byte[] key, int starts)
    {
        using var services = await ServicesClient.ConnectAsync(key);
        var counts = new List<int>();
        for (var start = 1; start <= starts; start++)
        {
            var count = 0;
            long? before = null;
            while (true)
            {
                var (status, page) = await services.PostAsync<HistoryPageResponse>(ServicesRoutes.HistoryPage,
                    new HistoryPageRequest([new PageConversation(conversation, Proof: proof)], 0, before, ServicesLimits.MaxPageLimit));
                if (page is null) { Console.WriteLine($"refused at start {start} after {count} packets: HTTP {(int)status}"); return 4; }
                count += page.Packets.Length;
                if (!page.More || page.Packets.Length == 0) break;
                before = page.Packets.Min(p => p.RelayTimeMs) - 1;
            }
            counts.Add(count);
        }
        var same = counts.Distinct().Count() == 1;
        Console.WriteLine($"paged: {starts} starts, {counts[^1]} packets per start{(same ? "" : " (counts differ: " + string.Join(',', counts) + ")")}");
        return same ? 0 : 4;
    }

    /// <summary>
    /// <c>name:pskBase64</c> as the app expands the PSK: one byte N is the default key with its last byte + N - 1; 16 or 32 bytes as they
    /// are; with <paramref name="allowKeyless"/> an empty text or <c>AA==</c> is no key at all (an empty array).
    /// </summary>
    public static (string Name, byte[] Key) ParseChannel(string text, bool allowKeyless)
    {
        var colon = text.LastIndexOf(':');
        if (colon <= 0 && !(allowKeyless && colon == 0)) throw new ArgumentException("--channel is <name>:<pskBase64>.");
        var psk = Convert.FromBase64String(text[(colon + 1)..]);
        var key = Convert.FromHexString("d4f1bb3a20290759f0bcffabcf4e6901"); // the default key
        if (allowKeyless && (psk.Length == 0 || psk is [0])) key = [];
        else if (psk.Length == 1) key[^1] = (byte)(key[^1] + psk[0] - 1);
        else if (psk.Length is 16 or 32) key = psk;
        else throw new ArgumentException(allowKeyless ? "This tool takes a one-byte, 16-byte or 32-byte PSK, or none (a keyless channel)." : "This tool takes a one-byte, 16-byte or 32-byte PSK (no unencrypted channels).");
        return (text[..colon], key);
    }

    /// <summary>A channel's conversation id and, with <paramref name="withProof"/> and a key, the member certificate of <paramref name="memberKey"/> (base64).</summary>
    public static (string Id, string? Proof) ChannelEntry((string Name, byte[] Key) channel, byte[] memberKey, bool withProof)
    {
        var signing = ChannelSigner.Derive(channel.Key);
        var id = ChannelSigner.ConversationId(channel.Name, channel.Key).ToString();
        return (id, withProof && signing is not null ? Convert.ToBase64String(ChannelSigner.SignMember(signing, memberKey, channel.Name)) : null);
    }

    /// <summary><c>convid &lt;name&gt;:&lt;pskBase64&gt;</c>: prints the channel's conversation id.</summary>
    public static int PrintConversationId(string channel)
    {
        var (name, key) = ParseChannel(channel, allowKeyless: true);
        Console.WriteLine(ChannelSigner.ConversationId(name, key));
        return 0;
    }

    /// <summary>
    /// <c>weblease</c>: leases conversations (<c>POST /history/leases</c>) as the identity of <paramref name="key"/>, which must be
    /// approved or admin. A direct-message conversation (<c>dm:keyLo:keyHi</c>) is only stored once somebody leases it, so this is how a
    /// test makes History keep a DM the browser has no thread for. A channel is written <c>channel:name:pskBase64</c> and goes with the
    /// identity's member certificate unless <paramref name="withProof"/> is false (an identity that only knows the id). Prints <c>leased N</c>; exit 3 when any lease was refused.
    /// </summary>
    public static async Task<int> LeaseAsync(byte[] key, string[] conversations, bool withProof)
    {
        using var services = await ServicesClient.ConnectAsync(key);
        var (_, me) = await services.GetAsync<AccessMeResponse>(ServicesRoutes.AccessMe);
        if (me?.Access is not (ServicesAccess.Admin or ServicesAccess.Approved))
        {
            Console.WriteLine($"not allowed to lease (access {me?.Access})");
            return 3;
        }
        var failed = 0;
        foreach (var spec in conversations)
        {
            var (conversation, proof) = ConversationOf(spec, services.PublicKeyBytes, withProof);
            var (_, status) = await services.PostAsync<HistoryStatus>(ServicesRoutes.HistoryLeases, new LeaseBody(conversation, proof));
            if (status is not { Mine: true }) failed++;
        }
        Console.WriteLine(failed == 0 ? $"leased {conversations.Length}" : $"{failed} lease(s) refused (identity {services.Token.Node}; a DM must include it)");
        return failed == 0 ? 0 : 3;
    }

    private static (string Id, string? Proof) ConversationOf(string spec, byte[] memberKey, bool withProof)
        => spec.StartsWith("channel:", StringComparison.Ordinal) ? ChannelEntry(ParseChannel(spec["channel:".Length..], allowKeyless: true), memberKey, withProof) : (spec, null);

    /// <summary>
    /// <c>webusage</c>: the History storage numbers of the DM of two web identities (<c>GET /history/admin</c> as the admin in
    /// <paramref name="adminKey"/>), by their public keys (base64): the packets held in the key-pair bucket and in the node-pair bucket
    /// (what a radio sent). A bucket that holds none is not listed by the server and counts 0. It reads once, or with <paramref name="seconds"/>
    /// reads every 250 ms for that long, stopping early once <paramref name="buckets"/> buckets have each held a packet and all read 0 again.
    /// Prints <c>peak keys K nodes N, last keys K nodes N</c> (the highest and the latest reading); exit 3 when refused.
    /// </summary>
    public static async Task<int> UsageOfDirectAsync(byte[] adminKey, string keyA, string keyB, int seconds, int buckets)
    {
        using var services = await ServicesClient.ConnectAsync(adminKey);
        var bucket = ConversationId.DirectKeys(Convert.FromBase64String(keyA), Convert.FromBase64String(keyB));
        var (keys, nodes) = (bucket.ToString(), bucket.NodeBucket!.ToString());
        var end = DateTime.UtcNow.AddSeconds(seconds);
        int peakKeys = 0, peakNodes = 0, lastKeys, lastNodes;
        while (true)
        {
            var (status, overview) = await services.GetAsync<HistoryAdminOverview>(ServicesRoutes.HistoryAdmin);
            if (overview is null) { Console.WriteLine($"refused: HTTP {(int)status}"); return 3; }
            lastKeys = overview.Usage.Where(u => u.Conversation == keys).Sum(u => u.Packets);
            lastNodes = overview.Usage.Where(u => u.Conversation == nodes).Sum(u => u.Packets);
            peakKeys = Math.Max(peakKeys, lastKeys);
            peakNodes = Math.Max(peakNodes, lastNodes);
            var held = (peakKeys > 0 ? 1 : 0) + (peakNodes > 0 ? 1 : 0);
            if (DateTime.UtcNow >= end || (held >= buckets && lastKeys + lastNodes == 0)) break;
            await Task.Delay(250);
        }
        Console.WriteLine($"peak keys {peakKeys} nodes {peakNodes}, last keys {lastKeys} nodes {lastNodes}");
        return 0;
    }

    /// <summary>
    /// <c>webkeep</c>: the admin keeps a channel (<c>POST /history/admin/keep</c>) with the member certificate of <paramref name="memberKeyBase64"/>
    /// (made here from the PSK, as the member's app would). Prints <c>kept</c> (exit 0) or <c>refused: HTTP N</c> (exit 3).
    /// </summary>
    public static async Task<int> AdminKeepAsync(byte[] key, string channelSpec, string memberKeyBase64, bool withProof)
    {
        using var services = await ServicesClient.ConnectAsync(key);
        var (id, proof) = ConversationOf(channelSpec, Convert.FromBase64String(memberKeyBase64), withProof);
        var (status, kept) = await services.PostAsync<HistoryStatus>(ServicesRoutes.HistoryAdminKeep, new AdminKeepBody(id, memberKeyBase64, proof ?? ""));
        Console.WriteLine(kept is { Kept: true } ? "kept" : $"refused: HTTP {(int)status}");
        return kept is { Kept: true } ? 0 : 3;
    }

    /// <summary>
    /// <c>pushsub</c>: registers a stubbed Web Push subscription (headless Chromium cannot subscribe) for the identity of
    /// <paramref name="key"/> over <c>POST /push/subscribe</c>: an endpoint on the fake push origin, a valid P-256 <c>p256dh</c>
    /// and a 16-byte <c>auth</c>. Optional channels (name and expanded PSK) go with the identity's member certificate; a muted peer is
    /// a public key in hex. Prints <c>subscribed &lt;endpoint&gt;</c> and one <c>channel CONVERSATION enabled B trusted-only B</c> line each.
    /// </summary>
    public static async Task<int> PushSubscribeAsync(byte[] key, string endpointName, bool allDirects, (string Name, byte[] Key)[] channels, string? mutedPeer = null)
    {
        using var services = await ServicesClient.ConnectAsync(key);
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var p = ecdh.ExportParameters(false);
        var point = new byte[65];
        point[0] = 4;
        p.Q.X!.CopyTo(point, 1);
        p.Q.Y!.CopyTo(point, 33);
        var endpoint = $"http://127.0.0.1:{FakePushPort()}/push/{endpointName}";
        var entries = channels.Select(c => ChannelEntry(c, services.PublicKeyBytes, withProof: true)).Select(e => new ConversationProof(e.Id, e.Proof)).ToArray();
        var registration = new PushRegistration(endpoint, B64Url(point), B64Url(RandomNumberGenerator.GetBytes(16)), entries, allDirects, mutedPeer is null ? null : [mutedPeer]);
        var (status, states) = await services.PostAsync<PushStatesResponse>(ServicesRoutes.PushSubscribe, registration);
        if (states is null) { Console.WriteLine($"refused: HTTP {(int)status}"); return 4; }
        Console.WriteLine($"subscribed {endpoint}");
        foreach (var c in states.Channels) Console.WriteLine($"channel {c.Conversation} enabled {c.Enabled} trusted-only {c.TrustedOnly}");
        return 0;
    }

    public static int FakePushPort() => int.Parse(Environment.GetEnvironmentVariable("FAKEPUSH_PORT") ?? "5199", CultureInfo.InvariantCulture);

    private static string B64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// <c>fakepush</c>: a fake push service on <c>127.0.0.1:$FAKEPUSH_PORT</c> (loopback only), until killed. Accepts Web Push POSTs
    /// (answers 201; any path under <c>/gone</c> answers 410, as an expired subscription) and appends one JSON line each to
    /// <c>--out</c> (default <c>$REG_RUN/fakepush.jsonl</c>): <c>{at, path, topic, ttl, urgency, encoding, bytes}</c>. The body is
    /// RFC 8291 encrypted, so only its size is recorded. <c>GET /received</c> returns the lines as a JSON array,
    /// <c>DELETE /received</c> clears them. <see cref="PushLog"/> reads the file.
    /// </summary>
    public static async Task<int> FakePushAsync(string outFile)
    {
        var port = FakePushPort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outFile))!);
        Console.WriteLine($"fake push service on http://127.0.0.1:{port}/ writing {outFile}");
        var gate = new object();
        while (true)
        {
            var context = await listener.GetContextAsync();
            var request = context.Request;
            var response = context.Response;
            if (request.Url!.AbsolutePath == "/received")
            {
                lock (gate)
                {
                    if (request.HttpMethod == "DELETE") { File.WriteAllText(outFile, ""); response.StatusCode = 204; }
                    else
                    {
                        var lines = File.Exists(outFile) ? File.ReadAllLines(outFile).Where(l => l.Length > 0) : [];
                        var body = Encoding.UTF8.GetBytes("[" + string.Join(',', lines) + "]");
                        response.ContentType = "application/json";
                        response.OutputStream.Write(body);
                    }
                }
                response.Close();
                continue;
            }
            using var ms = new MemoryStream();
            await request.InputStream.CopyToAsync(ms);
            var line = JsonSerializer.Serialize(new
            {
                at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), path = request.Url.AbsolutePath, topic = request.Headers["Topic"],
                ttl = request.Headers["TTL"], urgency = request.Headers["Urgency"], encoding = request.Headers["Content-Encoding"], bytes = ms.Length,
            });
            lock (gate) File.AppendAllText(outFile, line + "\n");
            response.StatusCode = request.Url.AbsolutePath.StartsWith("/gone", StringComparison.Ordinal) ? 410 : 201;
            response.Close();
        }
    }

    /// <summary>
    /// <c>pushlog [--topic T] [--path P]</c>: what the fake push service recorded (from <c>--out</c>, default
    /// <c>$REG_RUN/fakepush.jsonl</c>), filtered; prints one line per push then <c>N pushes</c>.
    /// </summary>
    public static int PushLog(string file, string? topic, string? path)
    {
        var rows = (File.Exists(file) ? File.ReadAllLines(file) : []).Where(l => l.Length > 0).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        var shown = rows.Where(r => (topic is null || r.GetProperty("topic").GetString() == topic) && (path is null || r.GetProperty("path").GetString() == path)).ToList();
        foreach (var r in shown) Console.WriteLine(r.GetRawText());
        Console.WriteLine($"{shown.Count} pushes");
        return 0;
    }

    /// <summary><c>weblisten --seconds N</c>: a web session on the relay's WebSocket; prints how many live mesh packets it saw in that time.</summary>
    public static async Task<int> ListenAsync(byte[] key, int seconds)
    {
        using var session = await WebSession.ConnectAsync(key);
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        Console.WriteLine($"{session.Packets} packets");
        return 0;
    }
}
