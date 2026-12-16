using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Push.Options;
using RelayMessenger.Server.Services.Push.Services;

namespace RelayMessenger.Server.Services.Push.UnitTests;

/// <summary>Startup: what is refused, and the generation of a missing VAPID key into appsettings.Local.json.</summary>
public sealed class ConfigTests : IDisposable
{
    private sealed class TestEnvironment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("push-config-").FullName;
    private readonly LogCapture _logs = new();

    private string LocalFile => Path.Combine(_dir, LocalSettingsFile.FileName);

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (File.Exists(LocalFile)) File.SetUnixFileMode(LocalFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        try { Directory.Delete(_dir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private IConfiguration Configuration(params (string, string?)[] overrides) => new ConfigurationBuilder()
        .AddJsonFile(LocalFile, optional: true, reloadOnChange: false)
        .AddInMemoryCollection(overrides.Select(o => new KeyValuePair<string, string?>(o.Item1, o.Item2)))
        .Build();

    /// <summary>What a host does at start: the options are built (post-configure first, then validation).</summary>
    private PushOptions Load(params (string, string?)[] overrides)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new TestEnvironment(_dir));
        services.AddLogging(b => b.ClearProviders().AddProvider(_logs));
        services.AddPushOptions(Configuration(overrides));
        return services.BuildServiceProvider().GetRequiredService<IOptions<PushOptions>>().Value;
    }

    private void WriteValid() => File.WriteAllText(LocalFile, $$"""{ "Push": { "VapidSubject": "mailto:test@example.com", "Vapid": { "PrivateKey": "{{Vapid.GeneratePrivateKey()}}" } } }""");

    /// <summary>A valid file with no VAPID key, plus settings the service does not know.</summary>
    private void WriteWithoutKey() => File.WriteAllText(LocalFile, """
        {
          // a comment, as the configuration reader allows
          "Kestrel": { "Endpoints": { "Web": { "Url": "http://0.0.0.0:5100" } } },
          "push": { "enabled": true, "vapidSubject": "https://example.com/contact" },
          "Services": { "Region": "US/CA", "RelayUrl": "wss://relay.example.com/msh" }
        }
        """);

    [Fact]
    public void AValidConfig_IsLoaded_AndNothingIsWritten()
    {
        WriteValid();
        var before = File.ReadAllText(LocalFile);
        var options = Load();
        Assert.Equal("mailto:test@example.com", options.VapidSubject);
        Assert.NotNull(Vapid.Load(options.Vapid.PrivateKey, options.VapidSubject));
        Assert.Equal(before, File.ReadAllText(LocalFile));
        Assert.DoesNotContain(_logs.Messages, m => m.Contains("Generated"));
    }

    [Theory]
    [InlineData("Push:VapidSubject", "", "VapidSubject")]
    [InlineData("Push:VapidSubject", "you@example.com", "VapidSubject")]
    [InlineData("Push:VapidSubject", "mailto:", "VapidSubject")]
    [InlineData("Push:VapidSubject", "http://example.com", "VapidSubject")]
    [InlineData("Push:Vapid:PrivateKey", "not-a-key", "PrivateKey")]
    [InlineData("Push:Vapid:PrivateKey", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "PrivateKey")]
    public void Startup_Refuses(string key, string value, string names)
    {
        WriteValid();
        var before = File.ReadAllText(LocalFile);
        var refused = Assert.Throws<OptionsValidationException>(() => Load((key, value)));
        Assert.Contains(names, refused.Message);
        Assert.Equal(before, File.ReadAllText(LocalFile));
    }

    [Fact]
    public void ARefusedSubject_WritesNoKey()
    {
        File.WriteAllText(LocalFile, """{ "Push": { "VapidSubject": "nobody" } }""");
        var before = File.ReadAllText(LocalFile);
        Assert.Throws<OptionsValidationException>(() => Load());
        Assert.Equal(before, File.ReadAllText(LocalFile));
    }

    [Fact]
    public void AMissingKey_IsGeneratedAndWritten_AndTheOtherSettingsSurvive()
    {
        WriteWithoutKey();
        var options = Load();

        var file = JsonNode.Parse(File.ReadAllText(LocalFile))!;
        Assert.Equal("http://0.0.0.0:5100", (string?)file["Kestrel"]!["Endpoints"]!["Web"]!["Url"]);
        Assert.Equal("US/CA", (string?)file["Services"]!["Region"]);
        Assert.Equal("https://example.com/contact", (string?)file["push"]!["vapidSubject"]);
        var privateKey = (string)file["push"]!["Vapid"]!["PrivateKey"]!;
        Assert.Equal(privateKey, options.Vapid.PrivateKey);
        Assert.NotNull(Vapid.Load(privateKey, options.VapidSubject));
        Assert.Single(_logs.Messages, m => m.Contains("Generated a VAPID private key"));
        Assert.DoesNotContain(_logs.Messages, m => m.Contains(privateKey));
        Assert.False(File.Exists(LocalFile + ".tmp"));
    }

    [Fact]
    public void ASecondStart_GeneratesNothing_AndKeepsTheSameKey()
    {
        WriteWithoutKey();
        var first = Load();
        var written = File.ReadAllText(LocalFile);
        var second = Load();
        Assert.Equal(written, File.ReadAllText(LocalFile));
        Assert.Equal(first.Vapid.PrivateKey, second.Vapid.PrivateKey);
        Assert.Single(_logs.Messages, m => m.Contains("Generated"));
    }

    [Fact]
    public void EveryOptionsInstanceOfOneStart_GetsTheOneGeneratedKey()
    {
        // IOptions and IOptionsMonitor each run the post-configure: the second must reuse the key, not refuse to start.
        WriteWithoutKey();
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new TestEnvironment(_dir));
        services.AddLogging(b => b.ClearProviders().AddProvider(_logs));
        services.AddPushOptions(Configuration());
        using var provider = services.BuildServiceProvider();
        var first = provider.GetRequiredService<IOptions<PushOptions>>().Value;
        var second = provider.GetRequiredService<IOptionsMonitor<PushOptions>>().CurrentValue;
        Assert.Equal(first.Vapid.PrivateKey, second.Vapid.PrivateKey);
        Assert.Single(_logs.Messages, m => m.Contains("Generated"));
    }

    [Fact]
    public void ANewFile_IsReadableByItsOwnerOnly()
    {
        if (OperatingSystem.IsWindows()) return;
        // Everything else comes from elsewhere, so the file does not exist yet.
        var options = Load(("Push:VapidSubject", "mailto:a@b.c"));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(LocalFile));
        var privateKey = (string)JsonNode.Parse(File.ReadAllText(LocalFile))!["Push"]!["Vapid"]!["PrivateKey"]!;
        Assert.Equal(options.Vapid.PrivateKey, privateKey);
    }

    [Fact]
    public void AnExistingFile_KeepsItsMode()
    {
        if (OperatingSystem.IsWindows()) return;
        WriteWithoutKey();
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        File.SetUnixFileMode(LocalFile, mode);
        Load();
        Assert.Equal(mode, File.GetUnixFileMode(LocalFile));
    }

    [Theory]
    [InlineData(true)]  // the file is read-only
    [InlineData(false)] // the folder is read-only, so no temporary file can be made
    public void AnUnwritableFile_RefusesToStart(bool fileIsReadOnly)
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess) return; // root writes anyway
        WriteWithoutKey();
        var before = File.ReadAllText(LocalFile);
        if (fileIsReadOnly) File.SetUnixFileMode(LocalFile, UnixFileMode.UserRead);
        else File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Assert.Contains("Cannot write", Assert.Throws<PushConfigException>(() => Load()).Message);
        Assert.Equal(before, File.ReadAllText(LocalFile));
    }

    [Fact]
    public void AKeyHiddenByAnotherSource_IsNeverReplaced()
    {
        WriteValid();
        var before = File.ReadAllText(LocalFile);
        Assert.Throws<PushConfigException>(() => Load(("Push:Vapid:PrivateKey", "")));
        Assert.Equal(before, File.ReadAllText(LocalFile));
    }

    [Fact]
    public void ADisabledModule_RegistersOnlyWhatARevokeNeeds()
    {
        var config = Configuration(("Push:Enabled", "false"));
        var services = new ServiceCollection();
        services.AddPushModule(config);
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) || d.ServiceType == typeof(PushIngestHandler)
            || d.ServiceType == typeof(IWebPushClient) || d.ServiceType == typeof(Vapid) || d.ServiceType == typeof(Microsoft.AspNetCore.Mvc.Infrastructure.IActionDescriptorCollectionProvider));
        Assert.Single(services, d => d.ServiceType == typeof(Common.Access.IAccessSubscriber));

        var enabled = new ServiceCollection();
        enabled.AddPushModule(Configuration(("Push:Enabled", "true")));
        Assert.Contains(enabled, d => d.ServiceType == typeof(Controllers.PushController) || d.ServiceType == typeof(PushIngestHandler));
    }
}
