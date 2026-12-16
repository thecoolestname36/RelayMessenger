using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using RelayMessenger.Shared;

namespace RelayMessenger.Push.UnitTests;

/// <summary>Startup: what is refused, and the generation of missing secrets into appsettings.Local.json.</summary>
public sealed class ConfigTests : IDisposable
{
    private readonly TestDirectory _dir = new();

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_dir.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (File.Exists(_dir.LocalFile)) File.SetUnixFileMode(_dir.LocalFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        _dir.Dispose();
    }

    private PushConfig Load(params (string, string?)[] overrides) => PushConfig.Load(_dir.Configuration(overrides), _dir.Path);

    private void WriteValid() => File.WriteAllText(_dir.LocalFile, TestDirectory.Json("wss://relay.example.com/msh"));

    /// <summary>A valid file whose channels have no ApiKey and that has no VAPID key, plus settings the service does not know.</summary>
    private void WriteWithoutSecrets() => File.WriteAllText(_dir.LocalFile, """
        {
          // a comment, as the configuration reader allows
          "Kestrel": { "Endpoints": { "Web": { "Url": "http://0.0.0.0:5100" } } },
          "push": {
            "relay": { "url": "wss://relay.example.com/msh", "region": "US/CA" },
            "vapidSubject": "https://example.com/contact",
            "channels": [
              { "name": "MediumFast", "psk": "AQ==" },
              { "name": "Hiking", "psk": "7Hq2m9pL0aVtXz3cYr8JbWnDfE5uKgSi1OeUhB4yTvQ=", "apiKey": "" },
              { "name": "Set", "psk": "AQ==", "apiKey": "already-set-api-key-0001" },
            ]
          }
        }
        """);

    private static List<string> Log(PushConfig config)
    {
        var logs = new LogCapture();
        foreach (var notice in config.Notices) notice(logs);
        return [.. logs.Messages];
    }

    [Fact]
    public void AValidConfig_IsLoaded_AndNothingIsWritten()
    {
        WriteValid();
        var before = File.ReadAllText(_dir.LocalFile);
        var config = Load();
        Assert.Equal(["MediumFast", "Hiking"], config.Channels.Select(c => c.Name));
        Assert.True(config.Channels[0].IsApiKey(TestDirectory.ApiKey));
        Assert.False(config.Channels[0].IsApiKey(TestDirectory.HikingApiKey));
        Assert.Equal(_dir.SubscriptionFile, config.SubscriptionFile);
        Assert.Empty(config.Notices);
        Assert.Equal(before, File.ReadAllText(_dir.LocalFile));
    }

    /// <summary>The service's own appsettings.json under the local file, as a real start reads them.</summary>
    [Fact]
    public void TheCommittedSettings_StartNothingAlone_AndMergeWithTheLocalFile()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "RelayMessenger.sln"))) root = root.Parent!;
        var committed = Path.Combine(root.FullName, "RelayMessenger.Push", "appsettings.json");
        IConfiguration Real() => new ConfigurationBuilder().AddJsonFile(committed).AddJsonFile(_dir.LocalFile, optional: true).Build();

        Assert.Throws<PushConfigException>(() => PushConfig.Load(Real(), _dir.Path));
        Assert.False(File.Exists(_dir.LocalFile));

        WriteWithoutSecrets();
        var config = PushConfig.Load(Real(), _dir.Path);
        Assert.Equal(["MediumFast", "Hiking", "Set"], config.Channels.Select(c => c.Name));
        Assert.Empty(config.AllowedOrigins);
        Assert.Empty(PushConfig.Load(Real(), _dir.Path).Notices); // the written keys win over the committed empty ones
    }

    [Theory]
    [InlineData("Push:Relay:Url", "", "Relay:Url")]
    [InlineData("Push:Relay:Url", "mqtt://host:1883", "Relay:Url")]
    [InlineData("Push:Relay:Url", "https://relay.example.com/msh", "Relay:Url")]
    [InlineData("Push:Relay:Region", "", "Region")]
    [InlineData("Push:Relay:Region", "US/", "Region")]
    [InlineData("Push:Relay:Region", "US/#", "Region")]
    [InlineData("Push:Relay:Region", "+", "Region")]
    [InlineData("Push:VapidSubject", "", "VapidSubject")]
    [InlineData("Push:VapidSubject", "you@example.com", "VapidSubject")]
    [InlineData("Push:Vapid:PrivateKey", "not-a-key", "PrivateKey")]
    [InlineData("Push:SubscriptionFile", " ", "SubscriptionFile")]
    [InlineData("Push:Channels:0:Name", "", "Name is empty")]
    [InlineData("Push:Channels:0:Name", "a/b", "Name cannot")]
    [InlineData("Push:Channels:0:Name", "a+", "Name cannot")]
    [InlineData("Push:Channels:0:Name", "#", "Name cannot")]
    [InlineData("Push:Channels:0:Name", "a\u0001", "Name cannot")]
    [InlineData("Push:Channels:0:Name", "PKI", "Name cannot")]
    [InlineData("Push:Channels:0:Name", "Hiking", "twice")]
    [InlineData("Push:Channels:0:Psk", "", "Psk")]
    [InlineData("Push:Channels:0:Psk", "AA==", "Psk")]
    [InlineData("Push:Channels:0:Psk", "AQID", "Psk")]
    [InlineData("Push:Channels:0:Psk", "???", "Psk")]
    [InlineData("Push:Channels:0:ApiKey", "fifteen-chars-1", "ApiKey")]
    [InlineData("Push:Channels:0:ApiKey", "a-space is not allowed", "ApiKey")]
    [InlineData("Push:Channels:0:ApiKey", "no+plus/or=base64-padding", "ApiKey")]
    [InlineData("Push:Channels:0:ApiKey", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "ApiKey")] // 65
    public void Startup_Refuses(string key, string value, string names)
    {
        WriteValid();
        var before = File.ReadAllText(_dir.LocalFile);
        var refused = Assert.Throws<PushConfigException>(() => Load((key, value)));
        Assert.Contains(names, refused.Message);
        Assert.Equal(before, File.ReadAllText(_dir.LocalFile));
    }

    [Fact]
    public void Startup_RefusesNoChannelAtAll()
    {
        File.WriteAllText(_dir.LocalFile, """{ "Push": { "Relay": { "Url": "ws://localhost:5000/msh", "Region": "US" }, "VapidSubject": "mailto:a@b.c", "Channels": [] } }""");
        Assert.Contains("No channel", Assert.Throws<PushConfigException>(() => Load()).Message);
        Assert.DoesNotContain("PrivateKey", File.ReadAllText(_dir.LocalFile));
    }

    [Fact]
    public void MissingSecrets_AreGeneratedAndWritten_AndTheOtherSettingsSurvive()
    {
        WriteWithoutSecrets();
        var config = Load();

        var file = JsonNode.Parse(File.ReadAllText(_dir.LocalFile))!;
        Assert.Equal("http://0.0.0.0:5100", (string?)file["Kestrel"]!["Endpoints"]!["Web"]!["Url"]);
        var push = file["push"]!;
        Assert.Equal("US/CA", (string?)push["relay"]!["region"]);
        var channels = push["channels"]!.AsArray();
        var first = (string)channels[0]!["ApiKey"]!;
        var second = (string)channels[1]!["apiKey"]!;
        Assert.Equal(32, first.Length);
        Assert.True(PushProof.IsValidKey(first));
        Assert.True(PushProof.IsValidKey(second));
        Assert.NotEqual(first, second);
        Assert.Equal("already-set-api-key-0001", (string?)channels[2]!["apiKey"]);
        Assert.Equal("7Hq2m9pL0aVtXz3cYr8JbWnDfE5uKgSi1OeUhB4yTvQ=", (string?)channels[1]!["psk"]);
        Assert.Contains("7Hq2m9pL0aVtXz3cYr8JbWnDfE5uKgSi1OeUhB4yTvQ=", File.ReadAllText(_dir.LocalFile)); // not escaped
        Assert.True(config.Channels[0].IsApiKey(first));
        Assert.True(config.Channels[1].IsApiKey(second));
        var privateKey = (string)push["Vapid"]!["PrivateKey"]!;
        Assert.Equal(config.Vapid.PublicKey, Vapid.Load(privateKey, "mailto:a@b.c")!.PublicKey);

        var log = Log(config);
        Assert.Single(log, m => m == $"Generated ApiKey for channel \"MediumFast\": {first} (written to appsettings.Local.json)");
        Assert.Single(log, m => m.Contains(second));
        Assert.DoesNotContain(log, m => m.Contains("already-set-api-key-0001"));
        Assert.DoesNotContain(log, m => m.Contains(privateKey));
        Assert.False(File.Exists(_dir.LocalFile + ".tmp"));
    }

    [Fact]
    public void ASecondStart_GeneratesNothing_AndKeepsTheSameKeys()
    {
        WriteWithoutSecrets();
        var first = Load();
        var written = File.ReadAllText(_dir.LocalFile);
        var second = Load();
        Assert.Empty(second.Notices);
        Assert.Equal(written, File.ReadAllText(_dir.LocalFile));
        Assert.Equal(first.Vapid.PublicKey, second.Vapid.PublicKey);
        Assert.Equal(first.Channels.Select(c => c.KeyId), second.Channels.Select(c => c.KeyId));
    }

    [Fact]
    public void ANewFile_IsReadableByItsOwnerOnly()
    {
        if (OperatingSystem.IsWindows()) return;
        // Everything but the VAPID key comes from elsewhere, so the file does not exist yet.
        var config = Load(("Push:Relay:Url", "ws://localhost:5000/msh"), ("Push:Relay:Region", "US"), ("Push:VapidSubject", "mailto:a@b.c"),
            ("Push:Channels:0:Name", "MediumFast"), ("Push:Channels:0:Psk", "AQ=="), ("Push:Channels:0:ApiKey", TestDirectory.ApiKey));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_dir.LocalFile));
        var privateKey = (string)JsonNode.Parse(File.ReadAllText(_dir.LocalFile))!["Push"]!["Vapid"]!["PrivateKey"]!;
        Assert.Equal(config.Vapid.PublicKey, Vapid.Load(privateKey, "mailto:a@b.c")!.PublicKey);
    }

    [Fact]
    public void AnExistingFile_KeepsItsMode()
    {
        if (OperatingSystem.IsWindows()) return;
        WriteWithoutSecrets();
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        File.SetUnixFileMode(_dir.LocalFile, mode);
        Load();
        Assert.Equal(mode, File.GetUnixFileMode(_dir.LocalFile));
    }

    [Theory]
    [InlineData(true)]  // the file is read-only
    [InlineData(false)] // the folder is read-only, so no temporary file can be made
    public void AnUnwritableFile_RefusesToStart(bool fileIsReadOnly)
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess) return; // root writes anyway
        WriteWithoutSecrets();
        var before = File.ReadAllText(_dir.LocalFile);
        if (fileIsReadOnly) File.SetUnixFileMode(_dir.LocalFile, UnixFileMode.UserRead);
        else File.SetUnixFileMode(_dir.Path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Assert.Contains("Cannot write", Assert.Throws<PushConfigException>(() => Load()).Message);
        Assert.Equal(before, File.ReadAllText(_dir.LocalFile));
    }

    [Fact]
    public void AChannelThatDoesNotComeFromTheLocalFile_RefusesToStart()
    {
        WriteValid();
        var before = File.ReadAllText(_dir.LocalFile);
        var refused = Assert.Throws<PushConfigException>(() => Load(("Push:Channels:2:Name", "FromEnvironment"), ("Push:Channels:2:Psk", "AQ==")));
        Assert.Contains("does not come from", refused.Message);
        Assert.Equal(before, File.ReadAllText(_dir.LocalFile));
    }

    [Fact]
    public void ASetKeyHiddenByAnotherSource_IsNeverReplaced()
    {
        WriteValid();
        var before = File.ReadAllText(_dir.LocalFile);
        Assert.Throws<PushConfigException>(() => Load(("Push:Channels:0:ApiKey", "")));
        Assert.Throws<PushConfigException>(() => Load(("Push:Vapid:PrivateKey", "")));
        Assert.Equal(before, File.ReadAllText(_dir.LocalFile));
    }
}
