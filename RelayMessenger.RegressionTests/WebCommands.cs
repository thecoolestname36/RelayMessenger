using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    public static async Task<int> PageAllAsync(string conversation, byte[] key, int starts)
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
                    new HistoryPageRequest([new PageConversation(conversation)], 0, before, ServicesLimits.MaxPageLimit));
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
    /// <c>weblease</c>: leases conversations (<c>POST /history/leases</c>) as the identity of <paramref name="key"/>, which must be
    /// approved or admin. A direct-message conversation is only stored once somebody leases it, so this is how a test makes
    /// History keep a DM with a node the browser has no thread for. Prints <c>leased N</c>; exit 3 when any lease was refused.
    /// </summary>
    public static async Task<int> LeaseAsync(byte[] key, string[] conversations)
    {
        using var services = await ServicesClient.ConnectAsync(key);
        var (_, me) = await services.GetAsync<AccessMeResponse>(ServicesRoutes.AccessMe);
        if (me?.Access is not (ServicesAccess.Admin or ServicesAccess.Approved))
        {
            Console.WriteLine($"not allowed to lease (access {me?.Access})");
            return 3;
        }
        var failed = 0;
        foreach (var conversation in conversations)
        {
            var (_, status) = await services.PostAsync<HistoryStatus>(ServicesRoutes.HistoryLeases, new LeaseBody(conversation));
            if (status is not { Mine: true }) failed++;
        }
        Console.WriteLine(failed == 0 ? $"leased {conversations.Length}" : $"{failed} lease(s) refused (identity {services.Token.Node}; a DM must include it)");
        return failed == 0 ? 0 : 3;
    }

    /// <summary>
    /// <c>pushsub</c>: registers a stubbed Web Push subscription (headless Chromium cannot subscribe) for the identity of
    /// <paramref name="key"/> over <c>POST /push/subscribe</c>: an endpoint on the fake push origin, a valid P-256 <c>p256dh</c>
    /// and a 16-byte <c>auth</c>. Optional channels (name and expanded PSK) are proven with <see cref="ChannelKeyProof"/>.
    /// Prints <c>subscribed &lt;endpoint&gt;</c> and one <c>channel NAME conversation C enabled B</c> line each.
    /// </summary>
    public static async Task<int> PushSubscribeAsync(byte[] key, string endpointName, bool allDirects, (string Name, byte[] Key)[] channels)
    {
        using var services = await ServicesClient.ConnectAsync(key);
        var challenge = await services.ChallengeAsync();
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var p = ecdh.ExportParameters(false);
        var point = new byte[65];
        point[0] = 4;
        p.Q.X!.CopyTo(point, 1);
        p.Q.Y!.CopyTo(point, 33);
        var endpoint = $"http://127.0.0.1:{FakePushPort()}/push/{endpointName}";
        var entries = channels.Select(c => new PushChannelEntry(c.Name, services.ChannelProof(c.Key, challenge, c.Name))).ToArray();
        var registration = new PushRegistration(endpoint, B64Url(point), B64Url(RandomNumberGenerator.GetBytes(16)), challenge.Id, entries, allDirects);
        var (status, states) = await services.PostAsync<PushStatesResponse>(ServicesRoutes.PushSubscribe, registration);
        if (states is null) { Console.WriteLine($"refused: HTTP {(int)status}"); return 4; }
        Console.WriteLine($"subscribed {endpoint}");
        foreach (var c in states.Channels) Console.WriteLine($"channel {c.Name} conversation {c.Conversation ?? "-"} enabled {c.Enabled}");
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
