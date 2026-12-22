using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Access.Services;

namespace RelayMessenger.Server.Services.Access.Storage;

/// <summary>
/// Approved users in <c>access.json</c> (<c>{"approved":[{key,label,by,at}]}</c>, no secrets). Loaded once at start-up, rewritten
/// atomically (temp file then move) on every change, so a crash never leaves half a file. A corrupt file is moved to
/// <c>access.json.bad</c> and the repository starts empty; one bad entry is skipped.
/// </summary>
internal sealed class JsonAccessRepository : MemoryAccessRepository
{
    private readonly string _path;
    private readonly ILogger _log;

    public JsonAccessRepository(string path, ILogger log)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _path = path;
        _log = log;
        Seed(Load());
    }

    private List<ApprovedUser> Load()
    {
        var users = new List<ApprovedUser>();
        if (!File.Exists(_path)) return users;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(_path)) as JsonObject ?? throw new JsonException("The access file is not a JSON object.");
            foreach (var entry in root["approved"] as JsonArray ?? [])
            {
                if (TryRead(entry, out var user)) users.Add(user);
                else _log.LogWarning("Skipping an invalid entry in the approved list of {File}.", _path);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or InvalidCastException)
        {
            users.Clear();
            var bad = _path + ".bad";
            _log.LogWarning(ex, "Access file {File} is corrupt; moving it to {Bad} and starting empty.", _path, bad);
            try { File.Move(_path, bad, overwrite: true); }
            catch (IOException moveError) { _log.LogWarning(moveError, "Could not move the corrupt access file."); }
        }
        return users;
    }

    private static bool TryRead(JsonNode? node, out ApprovedUser user)
    {
        user = null!;
        try
        {
            if (node is not JsonObject o || Keys.Normalize(o["key"]?.GetValue<string>()) is not { } key || o["at"]?.GetValue<long>() is not { } at) return false;
            user = new ApprovedUser(key, o["label"]?.GetValue<string>() ?? "", o["by"]?.GetValue<string>() ?? "", at);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException) { return false; }
    }

    protected override async Task PersistAsync(IReadOnlyList<ApprovedUser> approved)
    {
        var array = new JsonArray();
        foreach (var a in approved) array.Add(new JsonObject { ["key"] = a.Key, ["label"] = a.Label, ["by"] = a.By, ["at"] = a.AtMs });
        var json = new JsonObject { ["approved"] = array }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

        var dir = Path.GetDirectoryName(Path.GetFullPath(_path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = _path + ".tmp";
        await File.WriteAllTextAsync(tmp, json);
        File.Move(tmp, _path, overwrite: true);
    }
}
