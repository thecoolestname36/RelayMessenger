using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Access.Options;
using RelayMessenger.Server.Services.Access.Storage;
using RelayMessenger.Server.Services.Common.Approvals;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Server.Services.Common.Membership;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Services;

/// <summary>
/// Who asks for what, and what an admin answers (docs/approvals-contract.md §4, docs/conversation-modes-plan.md §6). A member asks for one
/// service for one conversation; an admin says yes or no. Requests are in memory only (a restart empties them, people ask again); answers
/// are saved, yes and no (<see cref="ApprovalBook"/>).
/// <list type="bullet">
/// <item>Nothing is approved that nobody in the conversation asked for. An admin's own request is approved at once, which is how a channel
/// is approved in advance: with the certificate that proves the admin is in it.</item>
/// <item>A conversation has one answer for a service, and everybody in it has what it says. Taking a yes back takes it from all of the
/// conversation: what History stored of it is deleted.</item>
/// <item>A no blocks until an admin changes it. It may be asked for again, and stays blocked while that request is open.</item>
/// <item>A channel's yes is given while the server may not know its Broadcast side yet, whose name it is told only once something of the channel
/// was on the air. What the request says of that side is its thumbprint (<see cref="ChannelThumbprint"/>). Later a member names the side with its
/// certificate, and the yes there is covers it when it is the one of the thumbprint (<see cref="NameSidesAsync"/>). Any other is another channel's.</item>
/// <item>A message's Broadcast can name the other person's node number, when it does not follow from their key. An admin approves it like the
/// rest: another number is another request, and until its answer what was approved goes on holding.</item>
/// <item>An admin answers the request they were shown, named by its time (<see cref="ApprovalBody.AtMs"/>). Who asked may have asked for something else
/// since, and nobody approves what they have not seen.</item>
/// <item>The modules have their say (<see cref="IApprovalRule"/>) when a request comes in, so nobody waits for a yes that cannot be given,
/// and again before the yes. They hear of every approval that goes.</item>
/// </list>
/// Changes run one at a time, and one that has been saved runs to its end (the modules and the hub are told) even when its caller is gone.
/// </summary>
internal sealed class ApprovalService(ApprovalBook book, IEnumerable<IApprovalRule> rules, ITrustedUsers trusted, IMembership membership, IHubNotifier notifier,
    IOptions<AccessOptions> options, TimeProvider time, ILogger<ApprovalService> log) : IApprovalService
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// The open requests, oldest first; replaced whole, by the holder of the gate. A reader takes them before the saved answers: a request
    /// goes only after its answer is saved, so it never looks as if there were neither.
    /// </summary>
    private volatile IReadOnlyList<OpenRequest> _open = [];

    /// <summary>The time of the newest request there was, open or not. Under the gate.</summary>
    private long _lastAtMs;

    /// <summary>
    /// The time of a request or an answer, under the gate. It is also its name in what an admin sends back (<see cref="ApprovalBody.AtMs"/>),
    /// so no two have the same, however fast they come.
    /// </summary>
    private long NextAtMs() => _lastAtMs = Math.Max(time.GetUtcNow().ToUnixTimeMilliseconds(), _lastAtMs + 1);

    // ---- Whoever is proven ----

    public async Task<Outcome<ApprovalStatus>> RequestAsync(string key, ApprovalRequestBody body, CancellationToken ct = default)
    {
        var (what, number, caller) = (body.What, body.Number, Convert.FromBase64String(key));
        if (!TryReadSides(what, body.Conversations, out var asked) || !Sides.CanApprove(what, asked, number)) return BadRequest<ApprovalStatus>();
        if (body.PeerNode is not null && (what != ApprovalKinds.Broadcast || !asked[0].IsMessage)) return BadRequest<ApprovalStatus>();
        if (!Sides.IsThumbprintFor(asked, body.Thumbprint)) return BadRequest<ApprovalStatus>();
        if (!AreMembers(caller, body.Conversations)) return Forbidden<ApprovalStatus>();
        if (!TryReadPeerNode(body.PeerNode, asked[0], caller, out var peerNode)) return BadRequest<ApprovalStatus>();

        var isAdmin = await trusted.GetTrustAsync(key, ct) == TrustLevel.Admin;
        await _gate.WaitAsync(ct);
        try
        {
            var answers = await book.GetAsync(ct);
            // Before anything is asked, saved or answered: who names another Broadcast side means another channel, also where this one has its yes.
            if (OtherSide<ApprovalStatus>(answers, asked, body.Thumbprint, isAdmin) is { } another) return another;
            var sides = answers.SidesOf(asked);
            if (!sides[0].IsMessage && answers.ApprovalOf(what, sides[0]) is { } given)
            {
                // The channel has its yes. All that asking again can bring is a side it did not name, and an admin's word which one that is.
                if (await CoverAsync<ApprovalStatus>(answers, given, sides, body.Thumbprint, isAdmin, ct) is { } refusal) return refusal;
            }
            // Asking again changes nothing: neither what is approved nor a request that is open for the conversation, whoever asked.
            else if (!answers.IsApproved(what, sides, peerNode) && (isAdmin || !_open.Any(r => r.What == what && answers.SidesOf(r.Sides)[0] == sides[0])))
            {
                if (await RefusalAsync<ApprovalStatus>(answers, what, sides, ct) is { } refusal) return refusal;
                if (isAdmin) await SaveYesAsync(answers, new Decision(what, sides, true, NodeOf(key), NextAtMs(), number, answers.PeerNodesWith(what, sides[0], peerNode), Left(sides, body.Thumbprint)), ct);
                else
                {
                    if (_open.Count >= options.Value.MaxApprovalRequests || _open.Count(r => r.Key == key) >= ServicesLimits.MaxApprovalRequestsPerKey)
                        return Outcome<ApprovalStatus>.Fail(StatusCodes.Status429TooManyRequests, ServicesErrors.Busy);
                    var request = new OpenRequest(what, asked, key, IdentityKeys.NodeOf(key), OpenRequest.CleanLabel(body.Label), NextAtMs(), number, peerNode, body.Thumbprint);
                    await ChangeAsync(answers, sides, () => { _open = [.. _open, request]; return Task.CompletedTask; });
                }
            }
            return Outcome<ApprovalStatus>.Ok(StatusOf(_open, await book.GetAsync(ct), what, asked[0], key));
        }
        finally { _gate.Release(); }
    }

    public async Task<Outcome<ApprovalStatus>> NameSidesAsync(string key, ApprovalSidesBody body, CancellationToken ct = default)
    {
        if (!TryReadSides(body.What, body.Conversations, out var sides) || sides.Count < 2) return BadRequest<ApprovalStatus>();
        if (!AreMembers(Convert.FromBase64String(key), body.Conversations)) return Forbidden<ApprovalStatus>();
        var isAdmin = await trusted.GetTrustAsync(key, ct) == TrustLevel.Admin;
        await _gate.WaitAsync(ct);
        try
        {
            var answers = await book.GetAsync(ct);
            // Without a yes there is nothing to cover, and this asks for none: an admin may have taken it back a moment ago.
            if (answers.ApprovalOf(body.What, sides[0]) is { } given && await CoverAsync<ApprovalStatus>(answers, given, sides, null, isAdmin, ct) is { } refusal) return refusal;
            return Outcome<ApprovalStatus>.Ok(StatusOf(_open, await book.GetAsync(ct), body.What, sides[1], key));
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// The yes a channel has covers the Broadcast side that a member has just proven with the Direct one, as if it had been named from the start.
    /// Nobody is asked again: the admin approved the channel, and a channel is not approved in part. The certificates prove that the member is in both,
    /// not that the two are one channel. That the approval's thumbprint says, which came with the request: a member's word about any other side is
    /// refused. An admin's own word holds without it, because they are in the channel, and sets it for a channel that has only its Direct side.
    /// <para>
    /// A side that anybody can prove only an admin adds, whatever the thumbprint says. An app names it in the request, so one that comes later was kept
    /// from the admin: they would have the whole of a public channel stored and not know.
    /// </para>
    /// </summary>
    private async Task<Outcome<T>?> CoverAsync<T>(SavedAnswers answers, Decision given, IReadOnlyList<KeyedConversationId> sides, string? thumbprint, bool isAdmin, CancellationToken ct)
    {
        if (sides.Count > 1)
        {
            if (sides.All(given.Sides.Contains) || (!isAdmin && Sides.IsOpen(sides[1]))) return null;
            if (!isAdmin && answers.ThumbprintOf(sides[0]) is null) return SideTaken<T>(null); // an answer that does not say which side it is
            if (OtherSide<T>(answers, sides, null, isAdmin) is { } another) return another;
            if (await RefusalAsync<T>(answers, given.What, sides, ct) is { } refusal) return refusal;
        }
        else if (!isAdmin || answers.ThumbprintOf(sides[0]) == thumbprint) return null;
        await SaveYesAsync(answers, given with { Sides = sides, Thumbprint = Left(sides, thumbprint) }, ct);
        return null;
    }

    /// <summary>What an answer keeps of a thumbprint: nothing once it has the side itself.</summary>
    private static string? Left(IReadOnlyList<KeyedConversationId> sides, string? thumbprint) => sides.Count > 1 ? null : thumbprint;

    /// <summary>
    /// Refuses sides that put a channel together with another Broadcast side than it has: than the one it is paired with, or the one its
    /// thumbprint names. While the server has only the thumbprint, an admin's own word is better than the one it came from.
    /// </summary>
    private static Outcome<T>? OtherSide<T>(SavedAnswers answers, IReadOnlyList<KeyedConversationId> sides, string? thumbprint, bool isAdmin)
    {
        if (answers.TakenSide(sides) is { } taken) return SideTaken<T>(taken);
        if (sides[0].IsMessage || answers.ThumbprintOf(sides[0]) is not { } known || known == Sides.ThumbprintOf(sides, thumbprint)) return null;
        var there = answers.SidesOf([sides[0]]) is [_, var broadcast] ? broadcast : null;
        return there is null && isAdmin ? null : SideTaken<T>(there);
    }

    private static Outcome<T> SideTaken<T>(KeyedConversationId? side) => Outcome<T>.Fail(StatusCodes.Status409Conflict, ServicesErrors.SideTaken, side?.ToString());

    public async Task<Outcome<ApprovalStatusResponse>> StatusAsync(string key, ApprovalStatusRequest body, CancellationToken ct = default)
    {
        if (!ApprovalKinds.IsKnown(body.What)) return BadRequest<ApprovalStatusResponse>();
        var caller = Convert.FromBase64String(key);
        var open = _open;
        var answers = await book.GetAsync(ct);
        var statuses = new List<ApprovalStatus>();
        foreach (var entry in body.Conversations)
            if (KeyedConversationId.TryParse(entry?.Id, out var id) && membership.IsMember(caller, id, entry!.Proof))
                statuses.Add(StatusOf(open, answers, body.What, id, key));
        return Outcome<ApprovalStatusResponse>.Ok(new ApprovalStatusResponse([.. statuses]));
    }

    public async Task<Outcome<ApprovalStatus>> WithdrawRequestAsync(string key, ApprovalBody body, CancellationToken ct = default)
    {
        if (!TryRead(body, out var id)) return BadRequest<ApprovalStatus>();
        await _gate.WaitAsync(ct);
        try
        {
            var answers = await book.GetAsync(ct);
            // The same answer when there is none and when it is somebody else's: the caller has proven nothing about the conversation.
            if (!TryFindOpen(answers, body.What, id, key, out var request) || request is null) return BadRequest<ApprovalStatus>();
            await ChangeAsync(answers, answers.SidesOf(request.Sides), () => { Close(request); return Task.CompletedTask; });
            return Outcome<ApprovalStatus>.Ok(StatusOf(_open, answers, body.What, id, key));
        }
        finally { _gate.Release(); }
    }

    public async Task<Outcome<ApprovalStatus>> EndAsync(string key, ApprovalBody body, CancellationToken ct = default)
    {
        if (!TryRead(body, out var id) || body.What != ApprovalKinds.History) return BadRequest<ApprovalStatus>();
        // One member must not delete a channel's history for everybody: only an admin ends that.
        if (!id.IsMessage || !membership.IsMember(Convert.FromBase64String(key), id, proof: null)) return Forbidden<ApprovalStatus>();
        await _gate.WaitAsync(ct);
        try
        {
            var answers = await book.GetAsync(ct);
            // Nothing to end is no error: both may do it at once. It never lifts an admin's no.
            if (answers.ApprovalOf(body.What, id) is { } yes) await SaveGoneAsync(answers, yes, answers.Without(yes), ct);
            return Outcome<ApprovalStatus>.Ok(StatusOf(_open, await book.GetAsync(ct), body.What, id, key));
        }
        finally { _gate.Release(); }
    }

    // ---- Admin ----

    public async Task<ApprovalsOverview> OverviewAsync(CancellationToken ct = default)
    {
        var open = _open;
        var answers = await book.GetAsync(ct);
        return new ApprovalsOverview(
            [.. open.Select(r => (Request: r, Sides: answers.SidesOf(r.Sides))).Select(r => new PendingApproval(r.Request.What, Texts(r.Sides), r.Request.Key,
                IdentityKeys.NodeText(r.Request.Node), r.Request.Label, r.Request.AtMs, HasPublicKey(r.Sides), r.Request.Number, r.Request.PeerNode?.ToString(), r.Request.Thumbprint))],
            [.. answers.Decisions.OrderBy(d => d.AtMs).Select(d => new ApprovalDecision(d.What, Texts(d.Sides), d.Approved, d.By, d.AtMs, HasPublicKey(d.Sides), d.Number,
                d.PeerNodes?.Select(p => p.ToString()).ToArray(), d.Thumbprint))]);

        static string[] Texts(IReadOnlyList<KeyedConversationId> sides) => [.. sides.Select(id => id.ToString())];
        static bool HasPublicKey(IReadOnlyList<KeyedConversationId> sides) => sides.Any(id => PublicChannelKeys.Contains(id.KeyId));
    }

    public Task<Outcome<ApprovalsOverview>> ApproveAsync(string adminKey, ApprovalBody body, CancellationToken ct = default)
        => AnswerAsync(body, async (answers, id) =>
        {
            // An open request, else an earlier no. Nothing else: nothing is approved that nobody has asked for.
            if (!TryFindOpen(answers, body.What, id, asker: null, out var request)) return BadRequest<ApprovalsOverview>();
            var no = answers.AnswerFor(body.What, id, approved: false);
            // What the admin was shown: the request, or the no it changes. Another one may be there since.
            if ((request?.AtMs ?? no?.AtMs) != body.AtMs) return Changed();
            if ((request?.Sides ?? no?.Sides) is not { } named) return BadRequest<ApprovalsOverview>();
            var sides = answers.SidesOf(named);
            var (number, peerNodes) = request is null ? (no!.Number, no.PeerNodes) : (request.Number, answers.PeerNodesWith(body.What, sides[0], request.PeerNode));
            if (!Sides.CanApprove(body.What, sides, number)) return BadRequest<ApprovalsOverview>();
            // Which other side the channel has is the asker's word, also when an admin says yes to it.
            var thumbprint = request is null ? no!.Thumbprint : request.Thumbprint;
            if ((named.Count > 1 || thumbprint is not null) && OtherSide<ApprovalsOverview>(answers, named, thumbprint, isAdmin: false) is { } another) return another;
            if (await RefusalAsync<ApprovalsOverview>(answers, body.What, sides, ct) is { } refusal) return refusal;
            await SaveYesAsync(answers, new Decision(body.What, sides, true, NodeOf(adminKey), NextAtMs(), number, peerNodes, Left(sides, thumbprint ?? answers.ThumbprintOf(sides[0]))), ct);
            return null;
        }, ct);

    public Task<Outcome<ApprovalsOverview>> DenyAsync(string adminKey, ApprovalBody body, CancellationToken ct = default)
        => AnswerAsync(body, async (answers, id) =>
        {
            if (!TryFindOpen(answers, body.What, id, asker: null, out var request)) return BadRequest<ApprovalsOverview>();
            if (request?.AtMs != body.AtMs) return Changed();
            if (request is null) return BadRequest<ApprovalsOverview>();
            var sides = answers.SidesOf(request.Sides);
            // A Broadcast side that is another channel's is no part of this one, and no no to this one is about it.
            if (answers.TakenSide(sides) is not null) sides = [sides[0]];
            var no = new Decision(body.What, sides, false, NodeOf(adminKey), NextAtMs(), request.Number, answers.PeerNodesWith(body.What, sides[0], request.PeerNode), Left(sides, request.Thumbprint));
            if (sides[0].IsMessage && answers.ApprovalOf(body.What, sides[0]) is { } yes)
            {
                // The request was for another node number. A no is a no to the conversation, so what was approved goes with it.
                await SaveGoneAsync(answers, yes, answers.With(no), ct, request);
                return null;
            }
            // (A channel has no request open while it has a yes: SaveYesAsync closed it, and none is opened then.)
            await ChangeAsync(answers, answers.SidesOf(request.Sides), async () =>
            {
                await book.SaveAsync(answers.With(no), ct);
                Close(request);
            });
            return null;
        }, ct);

    public Task<Outcome<ApprovalsOverview>> TakeBackAsync(string adminKey, ApprovalBody body, CancellationToken ct = default)
        => AnswerAsync(body, async (answers, id) =>
        {
            if (answers.AnswerFor(body.What, id, approved: true) is not { } yes) return BadRequest<ApprovalsOverview>();
            await SaveGoneAsync(answers, yes, answers.With(yes with { Approved = false, By = NodeOf(adminKey), AtMs = NextAtMs() }), ct);
            return null;
        }, ct);

    public Task<Outcome<ApprovalsOverview>> ForgetAsync(ApprovalBody body, CancellationToken ct = default)
        => AnswerAsync(body, async (answers, id) =>
        {
            // Another admin may have been first: nothing is left to forget, and the list says so.
            if (answers.AnswerFor(body.What, id, approved: false) is not { } no) return null;
            if (no.AtMs != body.AtMs) return Changed();
            await ChangeAsync(answers, no.Sides, () => book.SaveAsync(answers.Without(no), ct));
            return null;
        }, ct);

    /// <summary>One answer of an admin, under the gate: null from <paramref name="answer"/> means done, and the admin gets the new overview.</summary>
    private async Task<Outcome<ApprovalsOverview>> AnswerAsync(ApprovalBody body, Func<SavedAnswers, KeyedConversationId, Task<Outcome<ApprovalsOverview>?>> answer, CancellationToken ct)
    {
        if (!TryRead(body, out var id)) return BadRequest<ApprovalsOverview>();
        await _gate.WaitAsync(ct);
        try
        {
            if (await answer(await book.GetAsync(ct), id) is { } refusal) return refusal;
        }
        finally { _gate.Release(); }
        return Outcome<ApprovalsOverview>.Ok(await OverviewAsync(ct));
    }

    // ---- What speaks against a yes ----

    /// <summary>
    /// Why these sides cannot be approved, or null: a module says no, to this service or to another one whose approval would grow with the channel
    /// (that they are one channel is <see cref="OtherSide{T}"/>'s). "Not ready" counts only for the service that is asked for: a store that is down
    /// touches neither Broadcast nor notifications (docs/approvals-contract.md §8), so another service's approval grows all the same.
    /// </summary>
    private async Task<Outcome<T>?> RefusalAsync<T>(SavedAnswers answers, string what, IReadOnlyList<KeyedConversationId> sides, CancellationToken ct)
    {
        foreach (var service in answers.Growing(what, sides).Prepend(what))
        {
            IReadOnlyList<KeyedConversationId> others = [.. answers.Approved(service).Except(sides)];
            foreach (var rule in rules)
                if (await rule.CheckAsync(service, sides, others, ct) is { } code && (service == what || code != ServicesErrors.NotReady))
                    return Outcome<T>.Fail(code == ServicesErrors.NotReady ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status409Conflict, code);
        }
        return null;
    }

    // ---- Changing (under the gate) ----

    /// <summary>Saves a yes, and closes every request it answers, also another person's: for a channel each one for that service, whatever sides it named.</summary>
    private Task SaveYesAsync(SavedAnswers answers, Decision yes, CancellationToken ct)
        => ChangeAsync(answers, yes.Sides, async () =>
        {
            await book.SaveAsync(answers.With(yes), ct);
            var now = await book.GetAsync(CancellationToken.None);
            _open = [.. _open.Where(r => !IsAnswered(r))];

            bool IsAnswered(OpenRequest r) => r.Sides[0].IsMessage ? now.IsApproved(r.What, r.Sides, r.PeerNode) : now.ApprovalOf(r.What, r.Sides[0]) is not null;
        });

    /// <summary>
    /// Saves that an approval is gone, taken back or ended, and tells the modules, which delete what they have by it.
    /// <paramref name="answered"/>: the request that a no has answered.
    /// </summary>
    private Task SaveGoneAsync(SavedAnswers answers, Decision yes, IReadOnlyList<Decision> next, CancellationToken ct, OpenRequest? answered = null)
        => ChangeAsync(answers, yes.Sides, async () =>
        {
            await book.SaveAsync(next, ct);
            if (answered is not null) Close(answered);
            var approved = (await book.GetAsync(CancellationToken.None)).Approved(yes.What);
            foreach (var rule in rules)
            {
                // One module's failure must not stop the others or undo the change.
                try { await rule.OnGoneAsync(yes.What, yes.Sides, approved, CancellationToken.None); }
                catch (Exception ex) { log.LogWarning(ex, "A module failed to act on an approval for {What} that is gone.", yes.What); }
            }
        });

    private void Close(OpenRequest request) => _open = [.. _open.Where(r => r != request)];

    /// <summary>
    /// Makes one change to these sides of a conversation and tells what came of it: each side whose state or numbers are others now, for
    /// each service, to those who watch it and to whoever's request came or went by it; and the admins, when the number of open requests changed.
    /// </summary>
    private async Task ChangeAsync(SavedAnswers answers, IReadOnlyList<KeyedConversationId> sides, Func<Task> change)
    {
        sides = answers.SidesOf(sides); // an answer that names the Direct side alone is the whole channel's
        var (openBefore, before) = (_open, StatesOf(_open, answers, sides));
        await change();
        var after = StatesOf(_open, await book.GetAsync(CancellationToken.None), sides);
        var moved = openBefore.Except(_open).Concat(_open.Except(openBefore)).ToArray();
        for (var i = 0; i < after.Length; i++)
        {
            if (after[i] == before[i]) continue;
            var (what, id, status, _) = after[i];
            var news = new ApprovalNews(what, status.Conversation, status.State, status.Number); // no node number: whose it is depends on who reads it
            string?[] askers = [.. moved.Where(r => r.What == what && r.Sides.Contains(id)).Select(r => r.Key).Distinct()];
            foreach (var asker in askers.DefaultIfEmpty(null)) await notifier.ApprovalChangedAsync(news, asker, CancellationToken.None);
        }
        if (_open.Count != openBefore.Count) await notifier.AdminChangedAsync(_open.Count, CancellationToken.None);
    }

    // ---- Reading ----

    private static (string What, KeyedConversationId Id, ApprovalStatus Status, string PeerNodes)[] StatesOf(IReadOnlyList<OpenRequest> open, SavedAnswers answers,
        IReadOnlyList<KeyedConversationId> sides)
        => [.. ApprovalKinds.All.SelectMany(what => sides.Select(id => (what, id, StatusOf(open, answers, what, id, key: null),
            string.Join(' ', (answers.ApprovalOf(what, id)?.PeerNodes ?? []).Select(p => $"{p.Key}{p}")))))];

    /// <summary>
    /// What a member is told of one id: approved, else asked for, else denied, else none. A channel's side that is approved stays so while somebody
    /// asks for another channel with it. A message that is approved has a request open only for another node number: that one waits.
    /// </summary>
    private static ApprovalStatus StatusOf(IReadOnlyList<OpenRequest> open, SavedAnswers answers, string what, KeyedConversationId id, string? key)
    {
        var yes = answers.ApprovalOf(what, id);
        var peerNode = key is null || yes?.PeerNodes is not { } nodes || id.PeerOf(Convert.FromBase64String(key)) is not { } peer
            ? null : nodes.FirstOrDefault(p => p.Key == Convert.ToHexStringLower(peer))?.ToString();
        var asked = open.Where(r => Covers(answers, r, what, id)).ToArray();
        if (yes is not null && (asked.Length == 0 || !id.IsMessage)) return new ApprovalStatus(id.ToString(), ApprovalStates.Approved, yes.Number, PeerNode: peerNode);
        if (asked.Length > 0) return new ApprovalStatus(id.ToString(), ApprovalStates.Pending, ByMe: asked.Any(r => r.Key == key), PeerNode: peerNode);
        return new ApprovalStatus(id.ToString(), answers.AnswerFor(what, id, approved: false) is null ? ApprovalStates.None : ApprovalStates.Denied);
    }

    private static bool Covers(SavedAnswers answers, OpenRequest request, string what, KeyedConversationId id)
        => request.What == what && answers.SidesOf(request.Sides).Contains(id);

    /// <summary>
    /// The open request for a conversation that has this id, of <paramref name="asker"/> alone or of anybody; <paramref name="request"/> is null
    /// when there is none. Two requests can name one Broadcast side, each with another Direct side: then the Direct side tells which is
    /// meant, and this is false for the Broadcast side, which does not.
    /// </summary>
    private bool TryFindOpen(SavedAnswers answers, string what, KeyedConversationId id, string? asker, out OpenRequest? request)
    {
        var open = _open.Where(r => Covers(answers, r, what, id) && (asker is null || r.Key == asker)).ToArray();
        request = open.FirstOrDefault(r => answers.SidesOf(r.Sides)[0] == id) ?? (open.Length == 1 ? open[0] : null);
        return request is not null || open.Length == 0;
    }

    /// <summary>The sides of one conversation that a member names, in order (<see cref="Sides.TryOrder"/>), for a service there is.</summary>
    private static bool TryReadSides(string what, ConversationProof[] conversations, out IReadOnlyList<KeyedConversationId> sides)
    {
        var named = new List<KeyedConversationId>();
        sides = named;
        foreach (var entry in conversations)
        {
            if (!KeyedConversationId.TryParse(entry?.Id, out var id)) return false;
            named.Add(id);
        }
        return ApprovalKinds.IsKnown(what) && Sides.TryOrder(named, out sides);
    }

    /// <summary>The caller is a member of each, by its own proof.</summary>
    private bool AreMembers(byte[] caller, ConversationProof[] conversations)
        => conversations.All(c => KeyedConversationId.TryParse(c.Id, out var id) && membership.IsMember(caller, id, c.Proof));

    private static bool TryRead(ApprovalBody body, out KeyedConversationId id) => KeyedConversationId.TryParse(body.Conversation, out id) && ApprovalKinds.IsKnown(body.What);

    /// <summary>
    /// The other person's node number as the asker names it, for the key it belongs to. Null for none, and for the number of that key itself,
    /// which holds anyway. False for one that no node has, or in any other form than <c>!</c> and 8 lower-case hex digits.
    /// </summary>
    private static bool TryReadPeerNode(string? text, KeyedConversationId message, byte[] asker, out PeerNode? peerNode)
    {
        peerNode = null;
        if (text is null) return true;
        if (!PeerNode.TryReadNode(text, out var node)) return false;
        var peer = message.PeerOf(asker)!;
        var named = new PeerNode(Convert.ToHexStringLower(peer), node);
        if (named.ToString() != text || !named.FitsIn(message)) return false;
        if (node != MeshNodeNumber.FromPublicKey(peer)) peerNode = named;
        return true;
    }

    private static string NodeOf(string adminKey) => IdentityKeys.NodeText(IdentityKeys.NodeOf(adminKey));

    private static Outcome<T> BadRequest<T>() => Outcome<T>.Fail(StatusCodes.Status400BadRequest, ServicesErrors.BadRequest);

    /// <summary>The admin answers a request that is not the open one: another one is there, none is, or they did not know of any.</summary>
    private static Outcome<ApprovalsOverview> Changed() => Outcome<ApprovalsOverview>.Fail(StatusCodes.Status409Conflict, ServicesErrors.Changed);

    private static Outcome<T> Forbidden<T>() => Outcome<T>.Fail(StatusCodes.Status403Forbidden, ServicesErrors.Forbidden);
}
