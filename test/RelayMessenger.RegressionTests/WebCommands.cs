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
    /// <c>webstream</c>: pages a conversation's whole stored history from <c>POST /history/page</c> newest first, <paramref name="starts"/>
    /// times over (as a client that keeps re-syncing would). Prints <c>paged: N starts, P packets per start</c> (exit 0, the
    /// counts equal), <c>paged: ... counts differ ...</c> or the first refusal (exit 4).
    /// <para>
    /// As an app it syncs first: <paramref name="channel"/>, the Direct side of the channel that <paramref name="conversation"/> is a side of
    /// (null for a message), gets this identity a stamp from the server, from now on or from the one it shows, and the pages are asked with it.
    /// With <paramref name="stamps"/> it keeps them for the next call, as an app does; <paramref name="shown"/> is shown in place of the kept one.
    /// </para>
    /// </summary>
    public static async Task<int> PageAllAsync(byte[] key, ConversationProof conversation, ConversationProof? channel, int starts, StampFile? stamps, string? shown)
    {
        using var services = await ServicesClient.ConnectAsync(key);
        ShownStamp[] mine = [];
        if (channel is not null)
        {
            var has = shown ?? stamps?.Of(channel.Id);
            var (_, synced) = await services.PostAsync<HistorySyncResponse>(ServicesRoutes.HistorySync,
                new HistorySyncRequest([channel], has is null ? null : [new ShownStamp(channel.Id, has)]));
            if (synced is null) { Console.WriteLine($"refused before the first page: {services.Refusal}"); return 4; }
            mine = synced.Stamps;
            foreach (var stamp in mine) stamps?.Keep(stamp);
        }
        var counts = new List<int>();
        for (var start = 1; start <= starts; start++)
        {
            var count = 0;
            long? before = null;
            while (true)
            {
                var (_, page) = await services.PostAsync<HistoryPageResponse>(ServicesRoutes.HistoryPage,
                    new HistoryPageRequest([conversation], 0, before, ServicesLimits.MaxPageLimit, mine));
                if (page is null) { Console.WriteLine($"refused at start {start} after {count} packets: {services.Refusal}"); return 4; }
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
    /// <c>weblink</c>: says in a Direct channel that a link was made, as a member's app does, and gets the stamp for it from the server
    /// (<c>POST /history/links</c>). Prints <c>stamp TEXT</c>, which goes behind <c>history=</c> in the channel's link, or <c>refused: ...</c> (exit 3).
    /// </summary>
    public static async Task<int> LinkAsync(byte[] key, (string Name, byte[] Key) channel)
    {
        using var session = await WebSession.ConnectAsync(key);
        if (await session.HoldAsync(channel.Name, channel.Key) is { } refusal) { Console.WriteLine($"refused: {refusal}"); return 3; }
        var (id, refused) = await session.ShareAsync();
        if (refused is not null) { Console.WriteLine($"refused: {refused}"); return 3; }
        using var services = await ServicesClient.ConnectAsync(key);
        var request = new HistoryLinkRequest(DirectSide(channel, services.PublicKeyBytes), id);
        for (var attempt = 0; attempt < 40; attempt++) // History files what the relay passes on a moment later
        {
            var (status, answer) = await services.PostAsync<HistoryLinkResponse>(ServicesRoutes.HistoryLinks, request);
            if (answer is not null) { Console.WriteLine($"stamp {answer.Stamp}"); return 0; }
            if (status != HttpStatusCode.NotFound) break;
            await Task.Delay(250);
        }
        return Refused(services);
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

    /// <summary>A channel's Direct side (<c>dc:</c>) with the member certificate of <paramref name="memberKey"/>, none without <paramref name="withProof"/>.</summary>
    public static ConversationProof DirectSide((string Name, byte[] Key) channel, byte[] memberKey, bool withProof = true)
    {
        var keys = DirectChannelKeys.Derive(channel.Name, channel.Key);
        return new ConversationProof(KeyedConversationId.DirectChannel(keys.ChannelId).ToString(),
            withProof ? Convert.ToBase64String(DirectChannelKeys.SignMember(keys, memberKey)) : null);
    }

    /// <summary>A channel's Broadcast side (<c>ch:</c>) with that side's certificate; a channel with no key has none to show.</summary>
    public static ConversationProof BroadcastSide((string Name, byte[] Key) channel, byte[] memberKey, bool withProof = true)
    {
        var signing = ChannelSigner.Derive(channel.Key);
        return new ConversationProof(ChannelSigner.ConversationId(channel.Name, channel.Key).ToString(),
            withProof && signing is not null ? Convert.ToBase64String(ChannelSigner.SignMember(signing, memberKey, channel.Name)) : null);
    }

    /// <summary><c>convid &lt;name&gt;:&lt;pskBase64&gt;</c>: prints the channel's two conversation ids, <c>dc:... ch:...</c> (the name, which may hold spaces, ends the line).</summary>
    public static int PrintConversationId(string channel)
    {
        var parsed = ParseChannel(channel, allowKeyless: true);
        var anyone = new byte[WebMessage.KeyLength]; // the ids are the same for every member
        Console.WriteLine($"{DirectSide(parsed, anyone, withProof: false).Id} {BroadcastSide(parsed, anyone, withProof: false).Id}");
        return 0;
    }

    /// <summary>
    /// What an approval command names, as the identity <paramref name="memberKey"/> would: <c>channel:name:pskBase64</c> is every side of the
    /// channel with its certificate, Direct first; <c>dm:keyA:keyB</c> (public keys, base64) is that message conversation; a conversation id
    /// is taken as written.
    /// </summary>
    private static ConversationProof[] Target(string target, byte[] memberKey)
    {
        if (target.StartsWith("channel:", StringComparison.Ordinal))
        {
            var channel = ParseChannel(target["channel:".Length..], allowKeyless: true);
            return [DirectSide(channel, memberKey), BroadcastSide(channel, memberKey)];
        }
        if (KeyedConversationId.TryParse(target, out var id)) return [new ConversationProof(id.ToString())];
        var parts = target.Split(':');
        if (parts is not ["dm", var a, var b]) throw new ArgumentException("A conversation is channel:<name>:<pskBase64>, dm:<publicKeyBase64>:<publicKeyBase64> or a conversation id.");
        return [new ConversationProof(KeyedConversationId.Direct(Convert.FromBase64String(a), Convert.FromBase64String(b)).ToString())];
    }

    private static string Kind(string what)
        => ApprovalKinds.IsKnown(what) ? what : throw new ArgumentException($"What is approved is one of: {string.Join(", ", ApprovalKinds.All)}.");

    private static string Describe(string state, int? number) => number is { } n ? $"{state} number {n}" : state;

    private static int Refused(ServicesClient services)
    {
        Console.WriteLine($"refused: {services.Refusal}");
        return 3;
    }

    /// <summary>
    /// <c>webask</c>: asks for one service for one conversation (<c>POST /approvals/requests</c>) as the identity of <paramref name="key"/>; an
    /// admin's own request is approved at once, which is how a channel is approved in advance. Prints the state (<c>pending</c>,
    /// <c>approved number 2</c>, ...), or the refusal (exit 3).
    /// </summary>
    public static async Task<int> AskAsync(byte[] key, string what, string target, int? number)
    {
        using var services = await ServicesClient.ConnectAsync(key);
        var body = new ApprovalRequestBody(Kind(what), Target(target, services.PublicKeyBytes), "Regression tool", number);
        var (_, status) = await services.PostAsync<ApprovalStatus>(ServicesRoutes.ApprovalRequests, body);
        if (status is null) return Refused(services);
        Console.WriteLine(Describe(status.State, status.Number));
        return 0;
    }

    /// <summary>
    /// <c>webstatus</c>: how far one service is approved for one conversation (<c>POST /approvals/status</c>). Prints the state, the channel's
    /// number with an approved Broadcast and <c>mine</c> when the open request is this identity's; <c>not a member</c> (exit 3) when the server
    /// tells it nothing.
    /// </summary>
    public static async Task<int> StatusAsync(byte[] key, string what, string target)
    {
        using var services = await ServicesClient.ConnectAsync(key);
        var body = new ApprovalStatusRequest(Kind(what), Target(target, services.PublicKeyBytes));
        var (_, answer) = await services.PostAsync<ApprovalStatusResponse>(ServicesRoutes.ApprovalStatus, body);
        if (answer is null) return Refused(services);
        if (answer.Statuses is not [var status, ..]) { Console.WriteLine("not a member"); return 3; }
        Console.WriteLine(Describe(status.State, status.Number) + (status.ByMe ? " mine" : ""));
        return 0;
    }

    /// <summary>
    /// <c>webanswer</c>: the admin of <paramref name="adminKey"/> answers: <c>approve</c> (an open request, or an earlier no), <c>deny</c> (an open
    /// request), <c>withdraw</c> (takes an approval back) or <c>forget</c> (an earlier no, as if nobody had asked). Prints what is saved now, <c>approved [number N]</c> or <c>denied</c>, or the refusal
    /// (exit 3).
    /// </summary>
    public static async Task<int> AnswerAsync(byte[] adminKey, string action, string what, string target)
    {
        var route = action switch
        {
            "approve" => ServicesRoutes.ApprovalsAdminApprove,
            "deny" => ServicesRoutes.ApprovalsAdminDeny,
            "withdraw" => ServicesRoutes.ApprovalsAdminWithdraw,
            "forget" => ServicesRoutes.ApprovalsAdminForget,
            _ => throw new ArgumentException("An answer is approve, deny, withdraw or forget."),
        };
        using var services = await ServicesClient.ConnectAsync(adminKey);
        var id = Target(target, services.PublicKeyBytes)[0].Id; // any id a channel has stands for all of its sides
        // As the admin's page: an answer names what it was shown, the open request or else the earlier no.
        var (_, shown) = await services.GetAsync<ApprovalsOverview>(ServicesRoutes.ApprovalsAdmin);
        var seen = shown?.Requests.FirstOrDefault(r => r.What == what && r.Conversations.Contains(id))?.AtMs
            ?? shown?.Decisions.FirstOrDefault(d => d.What == what && !d.Approved && d.Conversations.Contains(id))?.AtMs;
        var (_, overview) = await services.PostAsync<ApprovalsOverview>(route, new ApprovalBody(Kind(what), id, action == "withdraw" ? null : seen));
        if (overview is null) return Refused(services);
        var saved = overview.Decisions.FirstOrDefault(d => d.What == what && d.Conversations.Contains(id));
        Console.WriteLine(saved is null ? "none" : Describe(saved.Approved ? ApprovalStates.Approved : ApprovalStates.Denied, saved.Number));
        return 0;
    }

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
    /// <c>pushsub</c>: registers a stubbed Web Push subscription (headless Chromium cannot subscribe) for the identity of
    /// <paramref name="key"/> over <c>POST /push/subscribe</c>: an endpoint on the fake push origin, a valid P-256 <c>p256dh</c>
    /// and a 16-byte <c>auth</c>. Optional channels (name and expanded PSK) go by their Direct side with the identity's member certificate;
    /// a muted peer is a public key in hex. Prints <c>subscribed &lt;endpoint&gt;</c> and one <c>channel CONVERSATION enabled B</c> line each.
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
        var entries = channels.Select(c => DirectSide(c, services.PublicKeyBytes)).ToArray();
        var registration = new PushRegistration(endpoint, B64Url(point), B64Url(RandomNumberGenerator.GetBytes(16)), entries, allDirects, mutedPeer is null ? null : [mutedPeer]);
        var (status, states) = await services.PostAsync<PushStatesResponse>(ServicesRoutes.PushSubscribe, registration);
        if (states is null) { Console.WriteLine($"refused: HTTP {(int)status}"); return 4; }
        Console.WriteLine($"subscribed {endpoint}");
        foreach (var c in states.Channels) Console.WriteLine($"channel {c.Conversation} enabled {c.Enabled}");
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

    /// <summary>
    /// <c>weblisten</c>: a web session on the relay's WebSocket for <paramref name="seconds"/>; prints how many live mesh packets it saw
    /// (<c>N packets</c>). With a channel it also holds that Direct channel, with the identity's member certificate: it prints <c>listening</c>
    /// once the subscription is in, one <c>got ...</c> line for each message and at the end <c>N messages, N packets</c>. A refused
    /// subscription prints <c>refused: ...</c> (exit 3).
    /// </summary>
    public static async Task<int> ListenAsync(byte[] key, (string Name, byte[] Key)? channel, int seconds)
    {
        using var session = await WebSession.ConnectAsync(key);
        if (channel is { } held)
        {
            if (await session.HoldAsync(held.Name, held.Key) is { } refusal) { Console.WriteLine($"refused: {refusal}"); return 3; }
            Console.WriteLine("listening");
            Console.Out.Flush();
        }
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        if (channel is null) { Console.WriteLine($"{session.Packets} packets"); return 0; }
        var messages = session.Messages;
        foreach (var line in messages) Console.WriteLine(line);
        Console.WriteLine($"{messages.Length} messages, {session.Packets} packets");
        return 0;
    }

    /// <summary>
    /// <c>websay</c>: a web session that holds a Direct channel and publishes one text in it, sealed as a member's app seals it, on
    /// <c>web/1/ch/text/…</c>. Prints <c>sent id N</c>, or <c>refused: ...</c> (exit 3).
    /// </summary>
    public static async Task<int> SayAsync(byte[] key, (string Name, byte[] Key) channel, string text)
    {
        using var session = await WebSession.ConnectAsync(key);
        if (await session.HoldAsync(channel.Name, channel.Key) is { } refusal) { Console.WriteLine($"refused: {refusal}"); return 3; }
        var (id, refused) = await session.SayAsync(text);
        Console.WriteLine(refused is null ? $"sent id {id}" : $"refused: {refused}");
        return refused is null ? 0 : 3;
    }
}
