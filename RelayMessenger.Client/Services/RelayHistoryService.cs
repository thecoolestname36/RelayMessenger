using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>
/// The per-device load switch of history (docs/history-switch-plan.md), and what a history call that failed is called. What is
/// approved comes from <see cref="Approvals.ApprovalsClient"/>; what is stored, and the packets themselves, from
/// <see cref="History.HistorySync"/>.
/// <para>Nothing here touches packet contents, and nothing is ever republished (old packets must never reach a radio).</para>
/// </summary>
public sealed class RelayHistoryService : IDisposable
{
    private readonly SemaphoreSlim _loadGate = new(1, 1);

    public RelayHistoryService(HistoryChoiceService choices)
    {
        Choices = choices ?? throw new ArgumentNullException(nameof(choices));
        Choices.OnChanged += RaiseChanged;
    }

    /// <summary>Raised when a load choice changes (views re-render).</summary>
    public event Action? OnChanged;

    private void RaiseChanged() => OnChanged?.Invoke();

    /// <summary>Which conversations this device loads, and from when (a switch on this device only).</summary>
    public HistoryChoiceService Choices { get; }

    /// <summary>Does this device load the conversation's stored history? (<see cref="HistoryChoiceService.Loads"/>)</summary>
    public bool LoadsHistory(ConversationKey key) => Choices.Loads(key);

    /// <summary>
    /// Turns loading this conversation's history on or off on this device (saved at once, never sent to Services). The
    /// sync set follows the choice (<see cref="History.HistorySync"/> re-sends it).
    /// </summary>
    public async Task SetLoadHistoryAsync(ConversationKey key, bool load)
    {
        ArgumentNullException.ThrowIfNull(key);
        await _loadGate.WaitAsync().ConfigureAwait(false);
        try { await Choices.SetLoadAsync(key, load).ConfigureAwait(false); }
        finally { _loadGate.Release(); }
        OnChanged?.Invoke();
    }

    /// <summary>The error of a call that got no answer at all.</summary>
    internal const string Unreachable = "not-connected";

    /// <summary>The error when the server has the module switched off: its routes are not there.</summary>
    internal const string NotOffered = "http-404";

    internal static string ErrorOf(int status, string? code) => code ?? (status == 0 ? Unreachable : $"http-{status}");

    /// <summary>
    /// A failure that may clear by itself (a lost or late answer, a busy or starting server): worth trying again.
    /// Anything else (a refused request, a bug) would only fail the same way again.
    /// </summary>
    internal static bool IsTransient(string error)
        => error is Unreachable or ServicesErrors.Busy or ServicesErrors.NotReady || error.StartsWith("http-5", StringComparison.Ordinal);

    public void Dispose() => Choices.OnChanged -= RaiseChanged;
}
