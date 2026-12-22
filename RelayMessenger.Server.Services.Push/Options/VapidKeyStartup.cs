using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Push.Services;

namespace RelayMessenger.Server.Services.Push.Options;

/// <summary>
/// The startup step that makes a missing VAPID key: it runs as a post-configure of <see cref="PushOptions"/>, so before
/// <see cref="PushOptionsValidator"/>. The key is saved into <c>appsettings.Local.json</c> (content root) before anything
/// uses it, so the service never runs with a key that could not be saved. Nothing is written while the subject is refused.
/// Every options instance runs a post-configure (<c>IOptions</c>, <c>IOptionsMonitor</c>, …): the key generated first is
/// kept and given to the others, so one start writes one key.
/// </summary>
public sealed class VapidKeyStartup(IHostEnvironment environment, ILogger<VapidKeyStartup> log) : IPostConfigureOptions<PushOptions>
{
    private readonly Lock _gate = new();
    private string? _generated;

    public void PostConfigure(string? name, PushOptions options)
    {
        options.Vapid ??= new VapidOptions();
        if ((options.Vapid.PrivateKey ?? "").Length > 0 || !PushOptionsValidator.IsValidSubject(options.VapidSubject)) return;
        lock (_gate)
        {
            options.Vapid.PrivateKey = _generated ??= Generate();
        }
    }

    private string Generate()
    {
        var privateKey = Vapid.GeneratePrivateKey();
        var file = new LocalSettingsFile(Path.Combine(environment.ContentRootPath, LocalSettingsFile.FileName));
        file.SetVapidPrivateKey(privateKey);
        file.Save();
        log.LogInformation("Generated a VAPID private key (written to {File}). Back it up: losing it voids every subscription.", LocalSettingsFile.FileName);
        return privateKey;
    }
}
