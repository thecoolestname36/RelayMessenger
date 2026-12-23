using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Relay.Approval;
using RelayMessenger.Server.Relay.Settings;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Relay.UnitTests;

/// <summary>
/// Relay Services as the relay sees it: a real HTTP server on a free loopback port that answers the question of
/// docs/approvals-contract.md §3 from what the test approved. It keeps every question as the bytes that came in.
/// </summary>
internal sealed class FakeRelayServices : IAsyncDisposable
{
    public const string Key = "shared-key-of-these-tests";

    private readonly WebApplication _app;
    private readonly HashSet<string> _approved = new();
    private readonly List<string> _questions = new();

    private FakeRelayServices(WebApplication app) => _app = app;

    /// <summary>The origin, as <c>Approval:Url</c> has it.</summary>
    public string Url { get; private set; } = "";

    /// <summary>Answers in place of the approvals, when a test sets it. It gets the question's JSON.</summary>
    public volatile Func<HttpContext, string, Task>? Answer;

    /// <summary>How many requests came in, those without the key included.</summary>
    public int Requests => _requests;
    private int _requests;

    public string[] Questions { get { lock (_questions) return [.. _questions]; } }

    /// <summary>The question about a packet on a channel's topic, byte for byte.</summary>
    public static string AboutChannel(string name, byte hash) => $$"""{"channel":"{{name}}","hash":{{hash}}}""";

    /// <summary>The question about a sealed message, byte for byte.</summary>
    public static string AboutMessage(TestIdentity from, uint to) => $$"""{"from":"{{Convert.ToHexStringLower(from.PublicKey)}}","to":"!{{to:x8}}"}""";

    public void Approve(string question) { lock (_approved) _approved.Add(question); }
    public void Withdraw(string question) { lock (_approved) _approved.Remove(question); }

    public static async Task<FakeRelayServices> StartAsync()
    {
        // An empty builder reads no settings: the relay's own appsettings.json lies beside the tests, with its fixed ports.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Services.AddRoutingCore();
        var app = builder.Build();
        var fake = new FakeRelayServices(app);
        app.MapPost(BroadcastCheck.Route, fake.HandleAsync);
        await app.StartAsync();
        fake.Url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return fake;
    }

    private async Task HandleAsync(HttpContext context)
    {
        Interlocked.Increment(ref _requests);
        if (context.Request.Headers.Authorization != "Bearer " + Key) { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
        using var reader = new StreamReader(context.Request.Body);
        var question = await reader.ReadToEndAsync();
        lock (_questions) _questions.Add(question);
        if (Answer is { } answer) { await answer(context, question); return; }
        bool allowed;
        lock (_approved) allowed = _approved.Contains(question);
        await Say(context, allowed);
    }

    public static Task Say(HttpContext context, bool allowed) => context.Response.WriteAsJsonAsync(new BroadcastAnswer(allowed));

    public async Task WaitForQuestionsAsync(int count)
    {
        for (var i = 0; i < 250 && Questions.Length < count; i++) await Task.Delay(20);
        Assert.True(Questions.Length >= count, $"expected {count} questions, got {Questions.Length}");
    }

    /// <summary>The relay's own caller, pointed at <paramref name="url"/>.</summary>
    public static HttpBroadcastApproval Caller(string? url, string? key = Key, ILogger? log = null, TimeSpan? timeout = null, TimeProvider? time = null)
        => new(new ApprovalOptions { Url = url, Key = key }, time ?? TimeProvider.System, log ?? new CapturingLogger(), timeout ?? HttpBroadcastApproval.AnswerTimeout);

    /// <summary>A relay that has these Relay Services registered.</summary>
    public Task<TestRelay> RegisteredRelayAsync(RateLimitOptions? limits = null) => TestRelay.StartAsync(approval: Caller(Url), limits: limits);

    /// <summary>Relay Services goes down: its port is closed.</summary>
    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}

/// <summary>Envelopes built field by field, for what no app and no radio would send.</summary>
internal static class Proto
{
    public static byte[] Varint(int field, ulong value) => [.. Number((uint)field << 3), .. Number(value)];
    public static byte[] Fixed32(int field, uint value) => [.. Number(((uint)field << 3) | 5), .. BitConverter.GetBytes(value)];
    public static byte[] Bytes(int field, params byte[] value) => [.. Number(((uint)field << 3) | 2), .. Number((ulong)value.Length), .. value];
    public static byte[] Text(int field, string value) => Bytes(field, System.Text.Encoding.UTF8.GetBytes(value));

    public static byte[] Number(ulong value)
    {
        var bytes = new List<byte>();
        while (value >= 0x80) { bytes.Add((byte)(value | 0x80)); value >>= 7; }
        bytes.Add((byte)value);
        return [.. bytes];
    }

    /// <summary>A <c>MeshPacket</c> on channel hash 113 with this payload field, an <c>encrypted</c> one unless given.</summary>
    public static byte[] Packet(uint from = 7, uint to = uint.MaxValue, uint id = 1, ulong channel = 113, byte[]? payload = null)
        => [.. Fixed32(1, from), .. Fixed32(2, to), .. Varint(3, channel), .. payload ?? Bytes(5, 1, 2, 3, 4), .. Fixed32(6, id)];

    /// <summary>An open payload: <c>decoded</c>, a text.</summary>
    public static byte[] Open => Bytes(4, [.. Varint(1, 1), .. Text(2, "hello")]);

    public static byte[] Envelope(byte[] packet, string channel = "Hikers") => [.. Bytes(1, packet), .. Text(2, channel), .. Text(3, "!gate")];
}
