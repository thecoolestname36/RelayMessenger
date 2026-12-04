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
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) });
    }

    private static (UpdateCheckService, Handler) Create()
    {
        var h = new Handler();
        return (new UpdateCheckService(new HttpClient(h) { BaseAddress = new Uri("http://x/") }, NullLogger<UpdateCheckService>.Instance), h);
    }

    [Fact]
    public async Task ChangedVersion_ReportsAnUpdate_Once()
    {
        var (svc, h) = Create();
        var raised = 0;
        svc.OnChanged += () => raised++;

        h.Body = """{ "version": "1" }""";
        await svc.CheckAsync();
        await svc.CheckAsync();
        Assert.False(svc.UpdateAvailable);

        h.Body = """{ "version": "2" }""";
        await svc.CheckAsync();
        await svc.CheckAsync();
        Assert.True(svc.UpdateAvailable);
        Assert.Equal(1, raised);
    }

    [Theory]
    [InlineData("<!DOCTYPE html><html></html>")]
    [InlineData("")]
    [InlineData("{}")]
    public async Task MissingOrFallbackFile_IsIgnored(string body)
    {
        var (svc, h) = Create();
        h.Body = """{ "version": "1" }""";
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
    public async Task Foreground_FindsANewRelease_AtMostOncePerGap()
    {
        var h = new Handler { Body = """{ "version": "1" }""" };
        var clock = new Clock();
        var svc = new UpdateCheckService(new HttpClient(h) { BaseAddress = new Uri("http://x/") }, NullLogger<UpdateCheckService>.Instance, clock);
        await svc.CheckAsync(); // start-up: the baseline

        h.Body = """{ "version": "2" }""";
        clock.Now += TimeSpan.FromSeconds(5);
        await svc.CheckOnVisibleAsync();
        Assert.False(svc.UpdateAvailable); // too soon after the last check: skipped

        clock.Now += UpdateCheckService.MinGap;
        await svc.CheckOnVisibleAsync();
        Assert.True(svc.UpdateAvailable);
    }

    [Fact]
    public async Task Foreground_WithNoNewRelease_ReportsNothing()
    {
        var h = new Handler { Body = """{ "version": "1" }""" };
        var clock = new Clock();
        var svc = new UpdateCheckService(new HttpClient(h) { BaseAddress = new Uri("http://x/") }, NullLogger<UpdateCheckService>.Instance, clock);
        await svc.CheckAsync();
        clock.Now += TimeSpan.FromMinutes(5);
        await svc.CheckOnVisibleAsync();
        Assert.False(svc.UpdateAvailable);
    }

    [Fact]
    public async Task NotFound_IsIgnored()
    {
        var (svc, h) = Create();
        h.Status = HttpStatusCode.NotFound;
        await svc.CheckAsync();
        Assert.False(svc.UpdateAvailable);
    }
}
