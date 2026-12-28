using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Access.Services;
using RelayMessenger.Server.Services.Common;
using RelayMessenger.Server.Services.Common.Approvals;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.UnitTests;

/// <summary>Records the nudges Access sends.</summary>
internal sealed class RecordingNotifier : IHubNotifier
{
    public ConcurrentQueue<(ApprovalNews News, string? Asker)> ApprovalChanged { get; } = new();
    public ConcurrentQueue<int> AdminChanged { get; } = new();

    public Task ApprovalChangedAsync(ApprovalNews news, string? asker = null, CancellationToken ct = default) { ApprovalChanged.Enqueue((news, asker)); return Task.CompletedTask; }
    public Task AdminChangedAsync(int pendingRequests, CancellationToken ct = default) { AdminChanged.Enqueue(pendingRequests); return Task.CompletedTask; }
    public Task StatusChangedAsync(KeyedConversationId conversation, CancellationToken ct = default) => Task.CompletedTask;

    public void Clear() { ApprovalChanged.Clear(); AdminChanged.Clear(); }
}

/// <summary>A module's say: refuses what <see cref="Refuse"/> names, and records what it was asked and told.</summary>
internal sealed class RecordingRule : IApprovalRule
{
    /// <summary>The refusal for a service and its sides (text), or null.</summary>
    public Func<string, string[], string?> Refuse { get; set; } = (_, _) => null;

    /// <summary>Holds up the next call, as a store that does not answer would.</summary>
    public Held Hang() => _held = new Held();

    private Held? _held;

    private Task WaitAsync() => Interlocked.Exchange(ref _held, null)?.WaitAsync() ?? Task.CompletedTask;

    /// <summary>One call that is held up.</summary>
    internal sealed class Held
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _goOn = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Done once the call is there.</summary>
        public Task Reached => _reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public void GoOn() => _goOn.SetResult();

        public Task WaitAsync() { _reached.SetResult(); return _goOn.Task; }
    }

    /// <summary>Runs inside <see cref="OnGoneAsync"/>, with the token it was given.</summary>
    public Action<CancellationToken>? OnGone { get; set; }

    public ConcurrentQueue<(string What, string[] Sides, string[] Approved)> Checked { get; } = new();
    public ConcurrentQueue<(string What, string[] Sides, string[] Approved)> Gone { get; } = new();

    public async Task<string?> CheckAsync(string what, IReadOnlyList<KeyedConversationId> sides, IReadOnlyList<KeyedConversationId> approved, CancellationToken ct = default)
    {
        Checked.Enqueue((what, Texts(sides), Texts(approved)));
        await WaitAsync();
        return Refuse(what, Texts(sides));
    }

    public async Task OnGoneAsync(string what, IReadOnlyList<KeyedConversationId> sides, IReadOnlyList<KeyedConversationId> approved, CancellationToken ct = default)
    {
        Gone.Enqueue((what, Texts(sides), Texts(approved)));
        await WaitAsync();
        OnGone?.Invoke(ct);
    }

    private static string[] Texts(IReadOnlyList<KeyedConversationId> ids) => [.. ids.Select(id => id.ToString())];
}

/// <summary>Common and Access on an in-memory test server, as the host composes them, with a module's rule before and after <see cref="Rule"/>.</summary>
internal sealed class TestHost : IAsyncDisposable
{
    public const string WebApp = "https://app.example.com";

    private readonly WebApplication _app;
    private readonly bool _ownsDir;

    private TestHost(WebApplication app, string dir, bool ownsDir, RecordingRule rule)
    {
        _app = app;
        Dir = dir;
        _ownsDir = ownsDir;
        Rule = rule;
        Client = app.GetTestClient();
    }

    public string Dir { get; }
    public HttpClient Client { get; }
    public RecordingRule Rule { get; }
    public IServiceProvider Services => _app.Services;
    public RecordingNotifier Notifier => (RecordingNotifier)Services.GetRequiredService<IHubNotifier>();
    public IApprovals Approvals => Services.GetRequiredService<IApprovals>();
    public string StateFile => Path.Combine(Dir, "approvals.json");

    public static async Task<TestHost> StartAsync(TestIdentity[]? admins = null, int? maxRequests = null, string? dir = null,
        Dictionary<string, string?>? settings = null, Action<WebApplicationBuilder>? configure = null)
    {
        var ownsDir = dir is null;
        dir ??= Directory.CreateTempSubdirectory("access-").FullName;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing", ContentRootPath = dir });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var all = new Dictionary<string, string?>(settings ?? [])
        {
            ["Services:RelayUrl"] = "ws://127.0.0.1:1/msh",
            ["Services:Region"] = "US",
            ["Services:StateDirectory"] = ".",
            ["Services:AllowedOrigins:0"] = WebApp,
        };
        for (var i = 0; i < (admins?.Length ?? 0); i++) all[$"Access:AdminKeys:{i}"] = admins![i].Key;
        if (maxRequests is { } max) all["Access:MaxApprovalRequests"] = max.ToString();
        builder.Configuration.AddInMemoryCollection(all);

        var rule = new RecordingRule();
        builder.Services.AddSingleton<IHubNotifier>(new RecordingNotifier());
        builder.Services.AddSingleton<IApprovalRule>(new RecordingRule { OnGone = _ => throw new TaskCanceledException("this module's store does not answer") });
        builder.Services.AddSingleton<IApprovalRule>(rule);
        builder.Services.AddServicesCommon(builder.Configuration).AddAccessModule(builder.Configuration);
        configure?.Invoke(builder);

        var app = builder.Build();
        app.UseServicesCommon();
        await app.StartAsync();
        return new TestHost(app, dir, ownsDir, rule);
    }

    public async Task<string> LoginAsync(TestIdentity who)
    {
        var challenge = (await Client.GetFromJsonAsync<ChallengeResponse>(ServicesRoutes.AuthChallenge, ServicesJson.Options))!;
        var response = await Client.PostAsJsonAsync(ServicesRoutes.AuthToken,
            new TokenRequest(who.Key, challenge.Id, who.Answer(challenge.Challenge, challenge.Id)), ServicesJson.Options);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<TokenResponse>(ServicesJson.Options))!.Token;
    }

    /// <summary>A client for one identity: logs in once; every call carries its token.</summary>
    public async Task<Who> AsAsync(TestIdentity? identity = null)
    {
        identity ??= new TestIdentity();
        return new(this, identity, await LoginAsync(identity));
    }

    // ---- The relay ----

    /// <summary>The answer to the relay's question, as the connection to the relay gets it (<see cref="IBroadcastAnswers"/>); null for none.</summary>
    public Task<bool?> QuestionAsync(BroadcastQuestion question) => Services.GetRequiredService<ApprovalBook>().MayBroadcastAsync(question);

    private async Task<bool> IsAllowedAsync(BroadcastQuestion question)
    {
        var allowed = await QuestionAsync(question);
        Assert.NotNull(allowed);
        return allowed.Value;
    }

    /// <summary>May a packet of this channel pass?</summary>
    public Task<bool> MayBroadcastAsync(TestChannel channel) => IsAllowedAsync(new BroadcastQuestion(channel.Name, channel.Hash));

    /// <summary>May a sealed message pass, from the session that proved <paramref name="from"/> to a node?</summary>
    public Task<bool> MayBroadcastAsync(TestIdentity from, uint to) => MayBroadcastAsync(from.Key, to);

    public Task<bool> MayBroadcastAsync(string fromKey, uint to)
        => IsAllowedAsync(new BroadcastQuestion(From: Convert.ToHexStringLower(Convert.FromBase64String(fromKey)), To: "!" + to.ToString("x8")));

    // ---- Answers ----

    public static async Task<(int Status, string? Code)> ErrorOf(HttpResponseMessage response)
    {
        var (status, code, _) = await RefusalOf(response);
        return (status, code);
    }

    /// <summary>The status, the code and the taken side of an error.</summary>
    public static async Task<(int Status, string? Code, string? Side)> RefusalOf(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        if (text.Length == 0 || response.Content.Headers.ContentType?.MediaType != "application/problem+json") return ((int)response.StatusCode, null, null);
        using var doc = JsonDocument.Parse(text);
        string? Member(string name) => doc.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
        return ((int)response.StatusCode, Member(ServicesErrors.CodeExtension), Member(ServicesErrors.SideExtension));
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        if (_ownsDir)
            try { Directory.Delete(Dir, true); }
            catch (IOException) { }
    }
}

/// <summary>One person's web app.</summary>
internal sealed class Who(TestHost host, TestIdentity identity, string token)
{
    public TestIdentity Identity { get; } = identity;
    public string Token { get; } = token;

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return request;
    }

    public Task<HttpResponseMessage> GetAsync(string path) => host.Client.SendAsync(Request(HttpMethod.Get, path));

    public Task<HttpResponseMessage> PostAsync(string path, object body)
    {
        var request = Request(HttpMethod.Post, path);
        request.Content = JsonContent.Create(body, body.GetType(), options: ServicesJson.Options);
        return host.Client.SendAsync(request);
    }

    private static async Task<T> ReadAsync<T>(Task<HttpResponseMessage> call)
    {
        var response = await call;
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>(ServicesJson.Options))!;
    }

    public async Task<AccessMeResponse> MeAsync() => await ReadAsync<AccessMeResponse>(GetAsync(ServicesRoutes.AccessMe));

    // ---- A member ----

    /// <summary>The message conversation with somebody.</summary>
    public ConversationProof With(TestIdentity peer) => new(KeyedConversationId.Direct(Identity.PublicKey, peer.PublicKey).ToString());

    /// <summary>Asks as an app does: a channel that is named by its Direct side alone comes with its thumbprint, or with the one that is given.</summary>
    public Task<HttpResponseMessage> TryAskAsync(string what, ConversationProof[] sides, int? number = null, string? label = null, string? peerNode = null, string? thumbprint = null)
        => PostAsync(ServicesRoutes.ApprovalRequests, new ApprovalRequestBody(what, sides, label, number, peerNode, thumbprint ?? TestChannel.ThumbprintFor(sides)));

    public Task<ApprovalStatus> AskAsync(string what, ConversationProof[] sides, int? number = null, string? label = null, string? peerNode = null, string? thumbprint = null)
        => ReadAsync<ApprovalStatus>(TryAskAsync(what, sides, number, label, peerNode, thumbprint));

    /// <summary>Asks for the channel's Broadcast, as an app does: with both its sides and a number.</summary>
    public Task<ApprovalStatus> AskBroadcastAsync(TestChannel channel, int number = 1) => AskAsync(ApprovalKinds.Broadcast, channel.BothSides(Identity), number);

    /// <summary>Names a channel's two sides for a service it has, as an app does once something of the channel was on the air.</summary>
    public Task<HttpResponseMessage> TryNameSidesAsync(string what, params ConversationProof[] sides) => PostAsync(ServicesRoutes.ApprovalSides, new ApprovalSidesBody(what, sides));
    public Task<ApprovalStatus> NameSidesAsync(string what, TestChannel channel) => ReadAsync<ApprovalStatus>(TryNameSidesAsync(what, channel.BothSides(Identity)));

    public Task<ApprovalStatus[]> StatusAsync(string what, params ConversationProof[] conversations)
        => ReadAsync<ApprovalStatusResponse>(PostAsync(ServicesRoutes.ApprovalStatus, new ApprovalStatusRequest(what, conversations))).ContinueWith(t => t.Result.Statuses);

    /// <summary>The state of one conversation.</summary>
    public async Task<string> StateAsync(string what, ConversationProof conversation) => Assert.Single(await StatusAsync(what, conversation)).State;

    public Task<HttpResponseMessage> WithdrawAsync(string what, string conversation) => PostAsync(ServicesRoutes.ApprovalRequestsWithdraw, new ApprovalBody(what, conversation));

    public Task<HttpResponseMessage> EndAsync(string conversation, string what = ApprovalKinds.History) => PostAsync(ServicesRoutes.ApprovalEnd, new ApprovalBody(what, conversation));

    // ---- An admin ----

    public Task<ApprovalsOverview> OverviewAsync() => ReadAsync<ApprovalsOverview>(GetAsync(ServicesRoutes.ApprovalsAdmin));

    /// <summary>Answers as the admin's app does: loads the list, and names what it shows for that conversation, the open request or else the earlier no.</summary>
    public async Task<HttpResponseMessage> TryApproveAsync(string what, string conversation) => await TryApproveAsync(what, conversation, await SeenAsync(what, conversation));
    public async Task<HttpResponseMessage> TryDenyAsync(string what, string conversation) => await TryDenyAsync(what, conversation, await SeenAsync(what, conversation));

    /// <summary>Answers the request with that time, or with null whatever there is.</summary>
    public Task<HttpResponseMessage> TryApproveAsync(string what, string conversation, long? atMs) => PostAsync(ServicesRoutes.ApprovalsAdminApprove, new ApprovalBody(what, conversation, atMs));
    public Task<HttpResponseMessage> TryDenyAsync(string what, string conversation, long? atMs) => PostAsync(ServicesRoutes.ApprovalsAdminDeny, new ApprovalBody(what, conversation, atMs));

    private async Task<long?> SeenAsync(string what, string conversation)
    {
        var response = await GetAsync(ServicesRoutes.ApprovalsAdmin);
        if (!response.IsSuccessStatusCode) return null; // no admin
        var list = (await response.Content.ReadFromJsonAsync<ApprovalsOverview>(ServicesJson.Options))!;
        return list.Requests.FirstOrDefault(r => r.What == what && r.Conversations.Contains(conversation))?.AtMs
            ?? list.Decisions.FirstOrDefault(d => d.What == what && !d.Approved && d.Conversations.Contains(conversation))?.AtMs;
    }

    public Task<HttpResponseMessage> TryTakeBackAsync(string what, string conversation) => PostAsync(ServicesRoutes.ApprovalsAdminWithdraw, new ApprovalBody(what, conversation));

    public async Task<HttpResponseMessage> TryForgetAsync(string what, string conversation) => await TryForgetAsync(what, conversation, await SeenAsync(what, conversation));
    public Task<HttpResponseMessage> TryForgetAsync(string what, string conversation, long? atMs) => PostAsync(ServicesRoutes.ApprovalsAdminForget, new ApprovalBody(what, conversation, atMs));
    public Task<ApprovalsOverview> ForgetAsync(string what, string conversation) => ReadAsync<ApprovalsOverview>(TryForgetAsync(what, conversation));

    public Task<ApprovalsOverview> ApproveAsync(string what, string conversation) => ReadAsync<ApprovalsOverview>(TryApproveAsync(what, conversation));
    public Task<ApprovalsOverview> DenyAsync(string what, string conversation) => ReadAsync<ApprovalsOverview>(TryDenyAsync(what, conversation));
    public Task<ApprovalsOverview> TakeBackAsync(string what, string conversation) => ReadAsync<ApprovalsOverview>(TryTakeBackAsync(what, conversation));
}
