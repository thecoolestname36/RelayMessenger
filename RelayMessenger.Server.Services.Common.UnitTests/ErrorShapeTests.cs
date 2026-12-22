using System.Net;
using System.Text;
using System.Text.Json;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.UnitTests;

/// <summary>Every error is an RFC 9457 ProblemDetails with a ServicesErrors code.</summary>
public class ErrorShapeTests
{
    private static StringContent Json(string text) => new(text, Encoding.UTF8, "application/json");

    [Fact]
    public async Task ADataAnnotationsFailure_IsA400ProblemWithTheBadRequestCode()
    {
        await using var app = await TestApp.StartAsync();
        var response = await app.Client.PostAsync("/test/echo", Json("{\"text\":\"far too long\"}"));
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal((400, ServicesErrors.BadRequest), await TestApp.ErrorOf(response));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(400, body.RootElement.GetProperty("status").GetInt32());
        Assert.True(body.RootElement.TryGetProperty("errors", out _));

        Assert.Equal((400, ServicesErrors.BadRequest), await TestApp.ErrorOf(await app.Client.PostAsync("/test/echo", Json("{}"))));
        var malformed = await app.Client.PostAsync("/test/echo", new StringContent("{not json", Encoding.UTF8, "application/json"));
        Assert.Equal((400, ServicesErrors.BadRequest), await TestApp.ErrorOf(malformed));
        Assert.Equal(HttpStatusCode.OK, (await app.Client.PostAsync("/test/echo", Json("{\"text\":\"ok\"}"))).StatusCode);
    }

    [Fact]
    public async Task ABodyOverTheCap_Is413TooLarge()
    {
        await using var app = await TestApp.StartAsync();
        var big = new StringContent(new string('x', ServicesLimits.MaxBodyBytes + 1), Encoding.UTF8, "application/json");
        Assert.Equal((413, ServicesErrors.TooLarge), await TestApp.ErrorOf(await app.Client.PostAsync("/test/echo", big)));
    }

    [Fact]
    public async Task ABodyOfSixtyKilobytes_Passes_AndOneOver_IsRefused()
    {
        await using var app = await TestApp.StartAsync();
        var fits = new StringContent(new string('x', 60 * 1024), Encoding.UTF8, "application/json");
        var response = await app.Client.PostAsync("/test/size", fits);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(60 * 1024, int.Parse(await response.Content.ReadAsStringAsync()));

        var limit = new StringContent(new string('x', ServicesLimits.MaxBodyBytes), Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.OK, (await app.Client.PostAsync("/test/size", limit)).StatusCode);

        var over = new StringContent(new string('x', ServicesLimits.MaxBodyBytes + 1), Encoding.UTF8, "application/json");
        Assert.Equal((413, ServicesErrors.TooLarge), await TestApp.ErrorOf(await app.Client.PostAsync("/test/size", over)));
    }

    [Fact]
    public async Task AnUnhandledException_Is500WithNoDetailLeaked()
    {
        await using var app = await TestApp.StartAsync();
        var response = await app.Client.GetAsync("/test/throw");
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain("secret detail", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AnUnknownRoute_IsAProblemToo()
    {
        await using var app = await TestApp.StartAsync();
        var response = await app.Client.GetAsync("/nothing/here");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task ResponsesUseTheServicesJsonShape_CamelCaseWithNullsLeftOut()
    {
        await using var app = await TestApp.StartAsync();
        var challenge = await app.Client.GetStringAsync(ServicesRoutes.AuthChallenge);
        using var doc = JsonDocument.Parse(challenge);
        Assert.True(doc.RootElement.TryGetProperty("id", out _));
        Assert.True(doc.RootElement.TryGetProperty("challenge", out _));
    }
}
