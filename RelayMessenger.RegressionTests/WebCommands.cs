using MQTTnet;
using RelayMessenger.Shared;

namespace RelayMessenger.RegressionTests;

/// <summary>The tool's commands that talk to a local test relay as a web session (see <see cref="WebSession"/>).</summary>
internal static class WebCommands
{
    /// <summary>
    /// <c>webstream</c>: a web session that asks for the whole stored history of one channel again and again, acknowledging
    /// everything, as a client that keeps re-streaming would. Prints one summary line:
    /// <c>quota: disconnected 0x97 at start N after P packets; resumed: Q packets, done</c> when the relay's per-connection
    /// guard cut it off (the tool then reconnects, streams once and prints what arrived), or
    /// <c>no disconnect: N starts, P packets</c> (exit 3) when it never did. Anything else ends with exit code 4.
    /// </summary>
    public static async Task<int> StreamAbuseAsync(string conversation, byte[] key, int starts)
    {
        using var session = await WebSession.ConnectAsync(key);
        await session.SetAsync(conversation);
        for (var start = 1; start <= starts; start++)
        {
            var ended = await session.StreamAllAsync(conversation, "w" + start);
            if (ended is null) continue;
            var packets = session.Packets;
            if (ended != MqttClientDisconnectReason.QuotaExceeded)
            {
                Console.WriteLine($"disconnected with {(int)ended.Value:x2} ({ended}) at start {start} after {packets} packets");
                return 4;
            }
            // Reconnect and resume: a fresh connection, a fresh count; one stream of the set completes.
            using var again = await WebSession.ConnectAsync(key);
            await again.SetAsync(conversation);
            var resumed = await again.StreamAllAsync(conversation, "r1");
            Console.WriteLine($"quota: disconnected 0x{(int)ended.Value:x2} at start {start} after {packets} packets; resumed: {again.Packets} packets, {(resumed is null ? "done" : "ended " + resumed)}");
            return resumed is null ? 0 : 4;
        }
        Console.WriteLine($"no disconnect: {starts} starts, {session.Packets} packets");
        return 3;
    }

    /// <summary>
    /// <c>weblease</c>: leases conversations (<c>lease.add</c>) as the identity of <paramref name="key"/>, which must be
    /// approved or admin. A direct-message conversation is only stored once somebody leases it, so this is how a test makes the
    /// relay keep a DM with a node the browser has no thread for. Several sessions of the same identity share the work (each is
    /// paced by the relay's rate limit). Prints <c>leased N</c>; exit 3 when any lease was refused.
    /// </summary>
    public static async Task<int> LeaseAsync(byte[] key, string[] conversations)
    {
        var workers = Math.Min(8, Math.Max(1, conversations.Length));
        var failed = 0;
        string? access = null;
        await Task.WhenAll(Enumerable.Range(0, workers).Select(async w =>
        {
            using var session = await WebSession.ConnectAsync(key);
            access = session.Access;
            if (session.Access is not (RelayAccess.Admin or RelayAccess.Approved)) { Interlocked.Increment(ref failed); return; }
            for (var i = w; i < conversations.Length; i += workers)
            {
                var answer = await session.AskAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Id = "l" + i, Conversation = conversations[i] });
                if (answer is not { Error: null, Status.Mine: true }) Interlocked.Increment(ref failed);
            }
        }));
        Console.WriteLine(failed == 0 ? $"leased {conversations.Length}" : $"{failed} lease(s) refused or not allowed (access {access})");
        return failed == 0 ? 0 : 3;
    }
}
