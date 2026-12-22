using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.History;

/// <summary>
/// What Relay Services last said about each conversation (keyed by its id in text form): the answer to
/// <c>/history/sync</c>, then each status fetched after a hub nudge. Answers can cross: the one asked for last counts
/// (<see cref="Ask"/>), so a slow answer never puts back what has changed since. Thread safe; a reader gets a snapshot.
/// </summary>
internal sealed class ConversationStatuses(IRelayServicesClient services, Func<IEnumerable<string>, ConversationProof[]> proofsOf, ILogger? logger = null)
{
    private readonly ILogger _logger = logger ?? NullLogger.Instance;
    private readonly object _lock = new();
    private volatile IReadOnlyDictionary<string, ConversationStatus> _all = new Dictionary<string, ConversationStatus>();
    private readonly Dictionary<string, long> _asked = new(StringComparer.Ordinal); // per conversation, the question its status answers
    private long _questions;

    public event Action? Changed;

    public IReadOnlyDictionary<string, ConversationStatus> All => _all;

    /// <summary>The number of a question that is about to be asked; its answer brings it back.</summary>
    public long Ask() { lock (_lock) return ++_questions; }

    /// <summary>One conversation's status, the answer to a change made here (a keep, a lease): it counts from now on.</summary>
    public void Apply(HistoryStatus status) => Take([status], Ask(), all: false);

    /// <summary>A sync was answered: these are all there are, but for what was learned since it was asked.</summary>
    public void Replace(IEnumerable<HistoryStatus> statuses, long asked) => Take(statuses, asked, all: true);

    private void Take(IEnumerable<HistoryStatus> statuses, long asked, bool all)
    {
        lock (_lock)
        {
            bool IsNewer(string conversation) => _asked.GetValueOrDefault(conversation) > asked;
            var next = new Dictionary<string, ConversationStatus>(all ? _all.Where(s => IsNewer(s.Key)) : _all, StringComparer.Ordinal);
            foreach (var status in statuses)
            {
                if (IsNewer(status.Conversation)) continue;
                next[status.Conversation] = From(status);
                _asked[status.Conversation] = asked;
            }
            _all = next;
        }
        Changed?.Invoke();
    }

    /// <summary>Asks for these again. False when Services gave no answer. Never throws.</summary>
    public async Task<bool> FetchAsync(IEnumerable<string> conversations)
    {
        try
        {
            var proofs = proofsOf(conversations.Distinct(StringComparer.Ordinal));
            if (proofs.Length == 0) return true;
            var asked = Ask();
            var r = await services.SendAsync<HistoryStatusResponse>(HttpMethod.Post, ServicesRoutes.HistoryStatus, new HistoryStatusRequest(proofs)).ConfigureAwait(false);
            if (r.Value is not { } answer) return false;
            Take(answer.Statuses, asked, all: false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Fetching statuses failed"); return false; }
    }

    private static ConversationStatus From(HistoryStatus s) => new(s.Conversation, s.Stored, s.Kept, s.Mine, s.Request);
}
