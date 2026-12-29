using System.Reflection;
using System.Text.Json;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Options;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// <c>appsettings.schema.json</c> documents the web app's settings for editors. These tests keep it from drifting: every option
/// property is in the schema (and the other way round), schema defaults and limits equal the C# ones, and the committed
/// appsettings files only use keys the schema knows.
/// </summary>
public class AppSettingsSchemaTests
{
    private static readonly string ClientDir = FindClientDir();
    private static readonly JsonElement Schema = Load("appsettings.schema.json");

    [Fact]
    public void EveryOptionsSection_MatchesTheSchema_NamesAndDefaults()
    {
        CheckSection("MqttSettings", typeof(MqttOptions));
        CheckSection("Map", typeof(MapOptions));
        CheckSection("DefaultChannel", typeof(DefaultChannelOptions));
        CheckSection("LocationSharing", typeof(LocationSharingOptions));
        CheckSection("RelayServices", typeof(RelayServicesOptions));
    }

    [Fact]
    public void SchemaLimits_FollowTheCode()
    {
        var loc = Prop(Schema, "LocationSharing");
        AssertRange(loc, "IntervalMinutes", PositionBroadcastSettings.MinIntervalMinutes, PositionBroadcastSettings.MaxIntervalMinutes);
        AssertRange(loc, "SmartMinDistanceMeters", PositionBroadcastSettings.MinSmartDistanceMeters, PositionBroadcastSettings.MaxSmartDistanceMeters);
        AssertRange(loc, "SmartMinIntervalSeconds", PositionBroadcastSettings.MinSmartIntervalSeconds, PositionBroadcastSettings.MaxSmartIntervalSeconds);

        var channel = Prop(Schema, "DefaultChannel");
        Assert.Equal(ChannelService.MaxNameBytes, Prop(channel, "Name").GetProperty("maxLength").GetInt32());
        var precision = Prop(channel, "PositionPrecision");
        Assert.Equal(PositionPrecision.DefaultBits, precision.GetProperty("default").GetInt32());
        var range = precision.GetProperty("anyOf")[0];
        Assert.Equal(PositionPrecision.MinBits, range.GetProperty("minimum").GetInt32());
        Assert.Equal(PositionPrecision.MaxBits, range.GetProperty("maximum").GetInt32());
        Assert.Equal(PositionPrecision.Precise, precision.GetProperty("anyOf")[1].GetProperty("const").GetInt32());

        var zoom = Prop(Prop(Schema, "Map"), "DefaultZoom");
        Assert.Equal(MapDefaultView.DefaultZoom, zoom.GetProperty("default").GetDouble());
        Assert.Equal(MapDefaultView.MaxZoom, zoom.GetProperty("maximum").GetDouble());
    }

    [Theory]
    [InlineData("wwwroot/appsettings.json")]
    [InlineData("wwwroot/appsettings.Development.json")]
    public void CommittedAppSettings_PointAtTheSchema_AndUseOnlyKnownKeys(string file)
    {
        var json = Load(file);
        var schemaRef = json.GetProperty("$schema").GetString()!;
        Assert.True(File.Exists(Path.GetFullPath(Path.Combine(ClientDir, Path.GetDirectoryName(file)!, schemaRef))), $"{file}: $schema '{schemaRef}' does not exist");
        CheckKnownKeys(file, json, Schema);
    }

    private static void AssertRange(JsonElement section, string name, int min, int max)
    {
        var p = Prop(section, name);
        Assert.Equal(min, p.GetProperty("minimum").GetInt32());
        Assert.Equal(max, p.GetProperty("maximum").GetInt32());
    }

    private static void CheckKnownKeys(string path, JsonElement values, JsonElement schema)
    {
        if (values.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out var known)) return;
        foreach (var v in values.EnumerateObject())
        {
            if (!known.TryGetProperty(v.Name, out var child))
            {
                // Open objects (Logging categories) take any key.
                if (schema.TryGetProperty("additionalProperties", out var open) && open.ValueKind != JsonValueKind.False) continue;
                Assert.Fail($"{path}:{v.Name} is not in the schema");
            }
            CheckKnownKeys($"{path}:{v.Name}", v.Value, child);
        }
    }

    private static void CheckSection(string name, Type type)
    {
        var props = Prop(Schema, name).GetProperty("properties");
        var defaults = Activator.CreateInstance(type)!;
        var settable = type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite).ToList();
        foreach (var p in settable)
        {
            Assert.True(props.TryGetProperty(p.Name, out var node), $"{name}:{p.Name} is missing from the schema");
            var value = p.GetValue(defaults);
            // No C# default (null): the schema's default is documented behaviour, checked in SchemaLimits_FollowTheCode.
            if (value is null || !node.TryGetProperty("default", out var def)) continue;
            switch (def.ValueKind)
            {
                case JsonValueKind.True or JsonValueKind.False: Assert.Equal((bool)value, def.GetBoolean()); break;
                case JsonValueKind.Number: Assert.Equal(Convert.ToDouble(value), def.GetDouble()); break;
                case JsonValueKind.String: Assert.Equal((string)value, def.GetString()); break;
            }
        }
        foreach (var schemaProp in props.EnumerateObject())
            Assert.True(settable.Any(p => p.Name == schemaProp.Name), $"{name}:{schemaProp.Name} is in the schema but not in {type.Name}");
    }

    private static JsonElement Prop(JsonElement parent, string name) => parent.GetProperty("properties").GetProperty(name);

    private static JsonElement Load(string file)
        => JsonDocument.Parse(File.ReadAllText(Path.Combine(ClientDir, file)), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip }).RootElement.Clone();

    private static string FindClientDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "RelayMessenger.Client", "appsettings.schema.json");
            if (File.Exists(candidate)) return Path.GetDirectoryName(candidate)!;
        }
        throw new DirectoryNotFoundException("src/RelayMessenger.Client/appsettings.schema.json not found above " + AppContext.BaseDirectory);
    }
}
