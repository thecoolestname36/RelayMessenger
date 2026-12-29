using System.Reflection;
using System.Text.Json;
using RelayMessenger.Server.Services.Access.Options;
using RelayMessenger.Server.Services.Common.Options;
using RelayMessenger.Server.Services.History;
using RelayMessenger.Server.Services.History.Options;
using RelayMessenger.Server.Services.Push;
using RelayMessenger.Server.Services.Push.Options;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.UnitTests;

/// <summary>
/// <c>appsettings.schema.json</c> documents the host's settings for editors. These tests keep it from drifting: every option
/// property is in the schema (and the other way round), a schema default equals the C# default, and the committed
/// appsettings files only use keys the schema knows.
/// <para>
/// <b>Adding a module's section</b> (History, Push): add one line to <see cref="OptionsSections"/> (section name, options type),
/// the section to <c>appsettings.schema.json</c> and, if it needs values, to <c>appsettings.json</c>.
/// </para>
/// </summary>
public class AppSettingsSchemaTests
{
    /// <summary>Every bound options section: its name in appsettings and the class it binds to.</summary>
    private static readonly (string Section, Type Options)[] OptionsSections =
    [
        (ServicesOptions.Section, typeof(ServicesOptions)),
        (AccessOptions.Section, typeof(AccessOptions)),
        (HistoryModule.Section, typeof(HistoryOptions)),
        (PushModule.Section, typeof(PushOptions)),
        (StoreOptions.Section, typeof(StoreOptions)),
    ];

    /// <summary>Sections that are standard ASP.NET Core configuration, not options classes of ours.</summary>
    private static readonly string[] FrameworkSections = ["Logging", "AllowedHosts", "Kestrel"];

    private static readonly string HostDir = FindHostDir();
    private static readonly JsonElement Schema = Load("appsettings.schema.json");

    public static TheoryData<string> OptionsSectionNames
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var (section, _) in OptionsSections) data.Add(section);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(OptionsSectionNames))]
    public void EveryOptionsSection_MatchesTheSchema_NamesAndDefaults(string section)
    {
        var type = OptionsSections.Single(s => s.Section == section).Options;
        CheckObject(section, type, Activator.CreateInstance(type)!, Prop(Schema, section));
    }

    [Fact]
    public void TheSchemaHasExactlyTheBoundSectionsAndTheFrameworkOnes()
    {
        var inSchema = Schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).Where(n => n != "$schema").Order().ToArray();
        var expected = OptionsSections.Select(s => s.Section).Concat(FrameworkSections).Order().ToArray();
        Assert.Equal(expected, inSchema);
    }

    [Fact]
    public void SchemaLimitsAndDefaults_FollowTheSharedLimits()
    {
        Assert.Equal(ServicesLimits.MaxApprovalRequests, Prop(Prop(Schema, "Access"), "MaxApprovalRequests").GetProperty("default").GetInt32());
    }

    [Theory]
    [InlineData("appsettings.json")]
    [InlineData("appsettings.Development.json")]
    public void CommittedAppSettings_PointAtTheSchema_AndUseOnlyKnownSections(string file)
    {
        var json = Load(file);
        var schemaRef = json.GetProperty("$schema").GetString()!;
        Assert.True(File.Exists(Path.GetFullPath(Path.Combine(HostDir, schemaRef))), $"{file}: $schema '{schemaRef}' does not exist");
        foreach (var section in json.EnumerateObject())
            Assert.True(Schema.GetProperty("properties").TryGetProperty(section.Name, out _), $"{file}: section '{section.Name}' is not in the schema");
        CheckKnownKeys(file, json, Schema);
    }

    [Fact]
    public void TheAspNetCoreLogCategory_StaysAtWarning_SoTheHubsAccessTokenUrlIsNeverLogged()
    {
        // The hosting log's "Request starting" line carries the URL, access_token query included (docs/relay-services-plan.md §2 Common).
        Assert.Equal("Warning", Load("appsettings.json").GetProperty("Logging").GetProperty("LogLevel").GetProperty("Microsoft.AspNetCore").GetString());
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
        => JsonDocument.Parse(File.ReadAllText(Path.Combine(HostDir, file)), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip }).RootElement.Clone();

    private static string FindHostDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "RelayMessenger.Server.Services", "appsettings.schema.json");
            if (File.Exists(candidate)) return Path.GetDirectoryName(candidate)!;
        }
        throw new DirectoryNotFoundException("src/RelayMessenger.Server.Services/appsettings.schema.json not found above " + AppContext.BaseDirectory);
    }
}
