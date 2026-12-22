using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using RelayMessenger.Server.Services.Common.Storage;

namespace RelayMessenger.Server.Services.Push.Options;

/// <summary><c>appsettings.Local.json</c>, read to add the generated VAPID key to it while keeping every other setting.</summary>
public sealed class LocalSettingsFile
{
    public const string FileName = "appsettings.Local.json";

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

    public void SetVapidPrivateKey(string privateKey)
    {
        var vapid = Child(Child(_root, "Push"), "Vapid");
        if (Text(vapid["PrivateKey"]) is not (null or ""))
            throw new PushConfigException($"Push:Vapid:PrivateKey is empty although {FileName} has one: another source overrides it. It is not replaced.");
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

    private static string? Text(JsonNode? node) => node?.ToString();
}
