using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Common.Storage;
using RelayMessenger.Shared.Services;
using RelayMessenger.Server.Services.Access.Services;

namespace RelayMessenger.Server.Services.Access.Storage;

/// <summary>
/// The answers in <c>approvals.json</c> (<c>{"decisions":[{what,conversations,approved,by,at,number,peerNodes,thumbprint}]}</c>, no secrets). Loaded once at
/// start-up, rewritten whole on every change (<see cref="AtomicFile"/>), so a crash never leaves half a file. A corrupt file is moved to
/// <c>approvals.json.bad</c> and the repository starts empty, which approves nothing; one bad entry is skipped. A file that is there and
/// cannot be read just now throws: taken for an empty one, it would make History delete all it has.
/// </summary>
internal sealed class JsonApprovalRepository(string path, ILogger log) : MemoryApprovalRepository(Load(path, log))
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static List<Decision> Load(string path, ILogger log)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var decisions = new List<Decision>();
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return decisions; } // the first start
        try
        {
            var root = JsonNode.Parse(text) as JsonObject ?? throw new JsonException("The approvals file is not a JSON object.");
            foreach (var entry in root["decisions"] as JsonArray ?? [])
            {
                // One answer for each service and conversation: a second one is no better than a bad one.
                if (TryRead(entry, out var decision) && !decisions.Exists(d => d.What == decision.What && d.Sides.Intersect(decision.Sides).Any())) decisions.Add(decision);
                else log.LogWarning("Skipping an invalid entry in {File}.", path);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or InvalidCastException)
        {
            decisions.Clear();
            var bad = path + ".bad";
            log.LogWarning(ex, "Approvals file {File} is corrupt; moving it to {Bad} and starting empty: nothing is approved.", path, bad);
            try { File.Move(path, bad, overwrite: true); }
            catch (IOException moveError) { log.LogWarning(moveError, "Could not move the corrupt approvals file."); }
        }
        return decisions;
    }

    private static bool TryRead(JsonNode? node, out Decision decision)
    {
        decision = null!;
        try
        {
            if (node is not JsonObject o || o["what"]?.GetValue<string>() is not { } what || !ApprovalKinds.IsKnown(what)) return false;
            if (o["approved"]?.GetValue<bool>() is not { } approved || o["at"]?.GetValue<long>() is not { } at) return false;
            var named = new List<KeyedConversationId>();
            foreach (var entry in o["conversations"] as JsonArray ?? [])
            {
                if (!KeyedConversationId.TryParse(entry?.GetValue<string>(), out var id)) return false;
                named.Add(id);
            }
            if (!Sides.TryOrder(named, out var sides)) return false;
            var number = o["number"]?.GetValue<int>();
            if (approved && !Sides.CanApprove(what, sides, number)) return false;
            if (!TryReadPeerNodes(o["peerNodes"], what, sides[0], out var peerNodes)) return false;
            var thumbprint = o["thumbprint"]?.GetValue<string>();
            if (thumbprint is not null && !Sides.IsThumbprintFor(sides, thumbprint)) return false;
            decision = new Decision(what, sides, approved, o["by"]?.GetValue<string>() ?? "", at, number, peerNodes, thumbprint);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException) { return false; }
    }

    /// <summary>The numbers of a message's Broadcast, one for a key at most. Null when the entry has none; false when one could not have been approved.</summary>
    private static bool TryReadPeerNodes(JsonNode? node, string what, KeyedConversationId conversation, out IReadOnlyList<PeerNode>? peerNodes)
    {
        peerNodes = null;
        if (node is null) return true;
        var read = new List<PeerNode>();
        foreach (var entry in node.AsArray())
        {
            if (!PeerNode.TryReadNode(entry?["node"]?.GetValue<string>(), out var number)) return false;
            var peer = new PeerNode(entry!["key"]?.GetValue<string>() ?? "", number);
            if (what != ApprovalKinds.Broadcast || !peer.FitsIn(conversation) || read.Exists(p => p.Key == peer.Key)) return false;
            read.Add(peer);
        }
        peerNodes = read;
        return true;
    }

    protected override void Persist(IReadOnlyList<Decision> decisions)
    {
        var array = new JsonArray();
        foreach (var d in decisions)
        {
            var entry = new JsonObject
            {
                ["what"] = d.What,
                ["conversations"] = new JsonArray([.. d.Sides.Select(id => JsonValue.Create(id.ToString()))]),
                ["approved"] = d.Approved,
                ["by"] = d.By,
                ["at"] = d.AtMs,
            };
            if (d.Number is { } number) entry["number"] = number;
            if (d.PeerNodes is { } peers) entry["peerNodes"] = new JsonArray([.. peers.Select(p => new JsonObject { ["key"] = p.Key, ["node"] = p.ToString() })]);
            if (d.Thumbprint is { } thumbprint) entry["thumbprint"] = thumbprint;
            array.Add(entry);
        }
        AtomicFile.Write(path, new JsonObject { ["decisions"] = array }.ToJsonString(Indented));
    }
}
