using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class UpdateCheckServiceTests
{
    private sealed class Handler : HttpMessageHandler
    {
        public string Body = "";
        public HttpStatusCode Status = HttpStatusCode.OK;
        public bool Offline;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Offline ? Task.FromException<HttpResponseMessage>(new HttpRequestException("offline")) : Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) });
    }

    private static string Page(string v) => $"<html><link rel=\"stylesheet\" href=\"css/app.css?v={v}\" /></html>";

    private static (UpdateCheckService, Handler) Create()
    {
        var h = new Handler();
        return (new UpdateCheckService(new HttpClient(h) { BaseAddress = new Uri("http://x/") }, NullLogger<UpdateCheckService>.Instance, TimeProvider.System, "1"), h);
    }

    [Fact]
    public async Task ChangedVersion_ReportsAnUpdate_Once()
    {
        var (svc, h) = Create();
        var raised = 0;
        svc.OnChanged += () => raised++;

        h.Body = Page("1");
        await svc.CheckAsync();
        await svc.CheckAsync();
        Assert.False(svc.UpdateAvailable);

        h.Body = Page("2");
        await svc.CheckAsync();
        await svc.CheckAsync();
        Assert.True(svc.UpdateAvailable);
        Assert.Equal(1, raised);
    }

    [Theory]
    [InlineData("<!DOCTYPE html><html></html>")]
    [InlineData("")]
    [InlineData("<link href=\"app.css?v={build-version}\" />")]
    public async Task MissingOrFallbackFile_IsIgnored(string body)
    {
        var (svc, h) = Create();
        h.Body = Page("1");
        await svc.CheckAsync();
        h.Body = body;
        await svc.CheckAsync();
        Assert.False(svc.UpdateAvailable);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task CheckAgain_FindsANewRelease_AtMostOncePerGap()
    {
        var h = new Handler { Body = Page("1") };
        var clock = new Clock();
        var svc = new UpdateCheckService(new HttpClient(h) { BaseAddress = new Uri("http://x/") }, NullLogger<UpdateCheckService>.Instance, clock, "1");
        await svc.CheckAsync(); // start-up: the baseline

        h.Body = Page("2");
        clock.Now += TimeSpan.FromSeconds(5);
        await svc.CheckAgainAsync();
        Assert.False(svc.UpdateAvailable); // too soon after the last check: skipped

        clock.Now += UpdateCheckService.MinGap;
        await svc.CheckAgainAsync();
        Assert.True(svc.UpdateAvailable);
    }

    [Fact]
    public async Task CheckAgain_WithNoNewRelease_ReportsNothing()
    {
        var h = new Handler { Body = Page("1") };
        var clock = new Clock();
        var svc = new UpdateCheckService(new HttpClient(h) { BaseAddress = new Uri("http://x/") }, NullLogger<UpdateCheckService>.Instance, clock, "1");
        await svc.CheckAsync();
        clock.Now += TimeSpan.FromMinutes(5);
        await svc.CheckAgainAsync();
        Assert.False(svc.UpdateAvailable);
    }

    [Fact]
    public async Task ACheckWithoutANetwork_DoesNotHoldBackTheNextOne()
    {
        var h = new Handler { Body = Page("2"), Offline = true };
        var clock = new Clock();
        var svc = new UpdateCheckService(new HttpClient(h) { BaseAddress = new Uri("http://x/") }, NullLogger<UpdateCheckService>.Instance, clock, "1");
        await svc.CheckAgainAsync(); // brought to the front while offline
        Assert.False(svc.UpdateAvailable);

        h.Offline = false;
        clock.Now += TimeSpan.FromSeconds(5);
        await svc.CheckAgainAsync(); // reconnected
        Assert.True(svc.UpdateAvailable);
    }

    [Fact]
    public async Task NotFound_IsIgnored()
    {
        var (svc, h) = Create();
        h.Status = HttpStatusCode.NotFound;
        await svc.CheckAsync();
        Assert.False(svc.UpdateAvailable);
    }

    [Fact]
    public async Task OldBuild_FirstSeeingTheNewVersion_StillReportsAnUpdate()
    {
        // The first fetch happens after the deploy: the running build must not adopt the served version as its own.
        var (svc, h) = Create();
        h.Body = Page("2");
        await svc.CheckAsync();
        Assert.True(svc.UpdateAvailable);
    }

    [Fact]
    public async Task DevBuild_NeverReportsAnUpdate()
    {
        var h = new Handler { Body = Page("2") };
        var svc = new UpdateCheckService(new HttpClient(h) { BaseAddress = new Uri("http://x/") }, NullLogger<UpdateCheckService>.Instance, TimeProvider.System, "dev");
        await svc.CheckAsync();
        Assert.False(svc.UpdateAvailable);
    }
}
