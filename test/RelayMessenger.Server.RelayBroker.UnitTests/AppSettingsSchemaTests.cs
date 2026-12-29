using System.Reflection;
using System.Text.Json;
using RelayMessenger.Server.RelayBroker.Settings;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.RelayBroker.UnitTests;

/// <summary>
/// <c>appsettings.schema.json</c> documents the relay's settings for editors. These tests keep it from drifting: every option
/// property is in the schema (and the other way round), a schema default equals the C# default, and the committed
/// appsettings files only use keys the schema knows.
/// </summary>
public class AppSettingsSchemaTests
{
    private static readonly string ServerDir = FindServerDir();
    private static readonly JsonElement Schema = Load("appsettings.schema.json");

    [Fact]
    public void EveryOptionsSection_MatchesTheSchema_NamesAndDefaults()
    {
        CheckSection("RateLimit", typeof(RateLimitOptions));
        CheckSection("RelayAuth", typeof(RelayAuthOptions));
        CheckSection("RelayServices", typeof(RelayServicesOptions));
    }

    [Fact]
    public void SchemaLimitsAndDefaults_FollowTheSharedProtocolAndOptions()
    {
        var web = Prop(Prop(Prop(Schema, "RateLimit"), "Web"), "PermitsPerSecond");
        Assert.Equal(RelayProtocol.WebClientPublishesPerSecond, web.GetProperty("default").GetDouble());
        Assert.Equal(RelayProtocol.WebClientBurst, Prop(Prop(Prop(Schema, "RateLimit"), "Web"), "Burst").GetProperty("default").GetInt32());
    }

    [Fact]
    public void ThereAreNoHistoryOrAdminSections()
    {
        // The relay is only the broker: history, access and admin settings belong to the Services host.
        var sections = Schema.GetProperty("properties");
        Assert.False(sections.TryGetProperty("History", out _));
        Assert.False(sections.TryGetProperty("RelayAdmin", out _));
    }

    [Theory]
    [InlineData("appsettings.json")]
    [InlineData("appsettings.Development.json")]
    public void CommittedAppSettings_PointAtTheSchema_AndUseOnlyKnownSections(string file)
    {
        var json = Load(file);
        var schemaRef = json.GetProperty("$schema").GetString()!;
        Assert.True(File.Exists(Path.GetFullPath(Path.Combine(ServerDir, schemaRef))), $"{file}: $schema '{schemaRef}' does not exist");
        foreach (var section in json.EnumerateObject())
            Assert.True(Schema.GetProperty("properties").TryGetProperty(section.Name, out _), $"{file}: section '{section.Name}' is not in the schema");
        CheckKnownKeys(file, json, Schema);
    }

    private static void CheckKnownKeys(string path, JsonElement values, JsonElement schema)
    {
        if (values.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out var known)) return;
        foreach (var v in values.EnumerateObject())
        {
            if (!known.TryGetProperty(v.Name, out var child))
            {
                // Open objects (Logging categories, Kestrel endpoints) take any key.
                if (schema.TryGetProperty("additionalProperties", out var open) && open.ValueKind != JsonValueKind.False) continue;
                Assert.Fail($"{path}:{v.Name} is not in the schema");
            }
            CheckKnownKeys($"{path}:{v.Name}", v.Value, child);
        }
    }

    private static void CheckSection(string name, Type type) => CheckObject(name, type, Activator.CreateInstance(type)!, Prop(Schema, name));

    // The defaults come from the parent's instance: a nested rule gets its values from the parent's initializer.
    private static void CheckObject(string path, Type type, object defaults, JsonElement schema)
    {
        var props = schema.GetProperty("properties");
        var settable = type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite).ToList();
        foreach (var p in settable)
        {
            Assert.True(props.TryGetProperty(p.Name, out var node), $"{path}:{p.Name} is missing from the schema");
            var t = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
            var value = p.GetValue(defaults);
            if (t.IsClass && t != typeof(string) && !t.IsArray) { CheckObject($"{path}:{p.Name}", t, value!, node); continue; }
            if (value is null || t.IsArray || !node.TryGetProperty("default", out var def)) continue;
            switch (def.ValueKind)
            {
                case JsonValueKind.True or JsonValueKind.False: Assert.Equal((bool)value, def.GetBoolean()); break;
                case JsonValueKind.Number: Assert.Equal(Convert.ToDouble(value), def.GetDouble()); break;
                case JsonValueKind.String: Assert.Equal((string)value, def.GetString()); break;
            }
        }
        foreach (var schemaProp in props.EnumerateObject())
            Assert.True(settable.Any(p => p.Name == schemaProp.Name), $"{path}:{schemaProp.Name} is in the schema but not in {type.Name}");
    }

    private static JsonElement Prop(JsonElement parent, string name) => parent.GetProperty("properties").GetProperty(name);

    private static JsonElement Load(string file)
        => JsonDocument.Parse(File.ReadAllText(Path.Combine(ServerDir, file)), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip }).RootElement.Clone();

    private static string FindServerDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "RelayMessenger.Server.RelayBroker", "appsettings.schema.json");
            if (File.Exists(candidate)) return Path.GetDirectoryName(candidate)!;
        }
        throw new DirectoryNotFoundException("src/RelayMessenger.Server.RelayBroker/appsettings.schema.json not found above " + AppContext.BaseDirectory);
    }
}
