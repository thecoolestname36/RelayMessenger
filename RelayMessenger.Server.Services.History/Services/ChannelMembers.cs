using System.Text.Json;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Common.Storage;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>
/// From when each member of a channel is served its history, and the links that let somebody begin earlier (docs/history-link-plan.md), for the
/// channels whose history is approved. Kept in <c>history-members.json</c>, so neither a restart of Relay Services nor one of the store
/// makes a member a newcomer. It holds public keys and relay times, nothing that was written and no key that opens anything.
/// A channel is named by its Direct side, which every approval has; both sides are one channel and one start.
/// </summary>
public sealed class ChannelMembers
{
    public const string FileName = "history-members.json";

    /// <summary>Most members remembered for a channel. One past it is not, and joins anew at every call.</summary>
    public const int MaxMembers = 10_000;

    /// <summary>Most links remembered for a channel; the oldest gives way.</summary>
    public const int MaxLinks = 500;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>One channel: a member's public key (base64) → the relay time after which they are served; a link's public key (hex) → when it was made.</summary>
    private sealed record Channel(Dictionary<string, long> Members, Dictionary<string, long> Links);

    private sealed record Saved(Dictionary<string, Channel> Channels);

    private readonly Lock _gate = new();
    private readonly string _path;
    private readonly ILogger<ChannelMembers> _logger;
    private readonly Dictionary<string, Channel> _channels;

    public ChannelMembers(string path, ILogger<ChannelMembers> logger)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        (_path, _logger) = (path, logger);
        _channels = Load();
    }

    /// <summary>The relay time after which this member is served the channel; null for one that was never seen in it.</summary>
    public long? AfterOf(KeyedConversationId channel, string member)
    {
        lock (_gate) return _channels.TryGetValue(channel.ToString(), out var known) && known.Members.TryGetValue(member, out var after) ? after : null;
    }

    /// <summary>This member is served the channel after <paramref name="afterMs"/>, or after the earlier time they have already. Returns which.</summary>
    public long Join(KeyedConversationId channel, string member, long afterMs)
    {
        lock (_gate)
        {
            var members = OfLocked(channel).Members;
            if (members.TryGetValue(member, out var held))
            {
                if (held <= afterMs) return held;
            }
            else if (members.Count >= MaxMembers) return afterMs;
            members[member] = afterMs;
            SaveLocked();
            return afterMs;
        }
    }

    /// <summary>A member made this link at <paramref name="atMs"/>. The first time counts: nobody moves a link by naming it again.</summary>
    public void LinkMade(KeyedConversationId channel, string link, long atMs)
    {
        lock (_gate)
        {
            var links = OfLocked(channel).Links;
            if (!links.TryAdd(link, atMs)) return;
            if (links.Count > MaxLinks) links.Remove(links.MinBy(l => l.Value).Key);
            SaveLocked();
        }
    }

    /// <summary>When this link was made; null for one that is not known in this channel.</summary>
    public long? LinkTimeOf(KeyedConversationId channel, string link)
    {
        lock (_gate) return _channels.TryGetValue(channel.ToString(), out var known) && known.Links.TryGetValue(link, out var at) ? at : null;
    }

    /// <summary>These channels' history is approved no longer: who was in them, and their links, go with what was stored.</summary>
    public void Forget(IEnumerable<KeyedConversationId> sides) => Remove([.. sides.Select(s => s.ToString())]);

    /// <summary>Forgets every channel that <paramref name="approved"/> does not have.</summary>
    public void Keep(HistoryIndex approved)
    {
        string[] gone;
        lock (_gate) gone = [.. _channels.Keys.Except(approved.Ids.Select(id => id.ToString()))];
        Remove(gone);
    }

    private void Remove(string[] channels)
    {
        lock (_gate)
            if (channels.Count(_channels.Remove) > 0) SaveLocked();
    }

    private Channel OfLocked(KeyedConversationId channel)
    {
        if (channel.ChannelId is null) throw new ArgumentException("A channel is named by its Direct side.", nameof(channel));
        var id = channel.ToString();
        return _channels.TryGetValue(id, out var known) ? known : _channels[id] = new Channel([], []);
    }

    private Dictionary<string, Channel> Load()
    {
        string text;
        try { text = File.ReadAllText(_path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return []; } // the first start
        try
        {
            var saved = JsonSerializer.Deserialize<Saved>(text, Json)?.Channels ?? throw new JsonException("There are no channels in it.");
            return saved.Where(c => c.Value is { Members: not null, Links: not null }).ToDictionary(c => c.Key, c => c.Value);
        }
        catch (JsonException ex)
        {
            // Nobody is served more for it: who was a member is a newcomer.
            var bad = _path + ".bad";
            _logger.LogWarning(ex, "{File} is corrupt; moving it to {Bad} and starting empty: every member joins anew.", _path, bad);
            try { File.Move(_path, bad, overwrite: true); }
            catch (IOException moveError) { _logger.LogWarning(moveError, "Could not move the corrupt file."); }
            return [];
        }
    }

    // What cannot be written still holds until the next start: history is best effort, and a full disk must not take it away.
    private void SaveLocked()
    {
        try { AtomicFile.Write(_path, JsonSerializer.Serialize(new Saved(_channels), Json)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.LogError(ex, "Could not write {File}.", _path); }
    }
}
