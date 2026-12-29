using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// The notification badge is built into the service worker: one that must be fetched can fail on a phone that has just woken
/// up, and Android then shows a bell.
/// </summary>
public sealed class ServiceWorkerBadgeTests
{
    private static string Wwwroot([CallerFilePath] string here = "")
        => Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "RelayMessenger.Client", "wwwroot");

    private static string Worker => File.ReadAllText(Path.Combine(Wwwroot(), "service-worker.js"));

    [Fact]
    public void TheBuiltInBadge_IsTheDrawnOne()
    {
        var match = Regex.Match(Worker, "^const BADGE = 'data:image/png;base64,([A-Za-z0-9+/=]+)';\r?$", RegexOptions.Multiline);
        Assert.True(match.Success, "service-worker.js has no BADGE line; run Branding/make-icons.sh");
        Assert.Equal(File.ReadAllBytes(Path.Combine(Wwwroot(), "badge-96.png")), Convert.FromBase64String(match.Groups[1].Value));
    }

    [Fact]
    public void ANotification_ShowsTheBuiltInBadge()
        => Assert.Matches(@"\bbadge: BADGE,", Worker);
}
