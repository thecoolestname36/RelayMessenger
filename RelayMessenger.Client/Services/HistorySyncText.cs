using RelayMessenger.Client.Services.History;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>What the Connection tab's history row shows.</summary>
public enum HistorySyncState { UpToDate, Loading, Failed }

/// <summary>The row's state, its words and the icon; <see cref="CanRetry"/> only when it failed.</summary>
public sealed record HistorySyncRow(HistorySyncState State, string Text, string? Detail, string Icon)
{
    public bool CanRetry => State == HistorySyncState.Failed;
}

/// <summary>
/// The wording and small decisions behind the sync UI (docs/history-sync-plan.md §6 "One place for sync state": the
/// Connection icon's sync arrows and one Connection tab row), kept out of the Razor files so they are unit-tested.
/// </summary>
public static class HistorySyncText
{
    public const string UpToDate = "Up to date";
    public const string Loading = "Loading history…";
    public const string Failed = "Couldn't load history.";

    /// <summary>How long a stream runs before the Connection icon turns into the sync arrows, so a short stream shows nothing.</summary>
    public static readonly TimeSpan LoadingDelay = TimeSpan.FromMilliseconds(400);

    /// <summary>
    /// The row for the current state, or null while not connected (there is nothing to sync with, and Reconnect is
    /// already on the card). A running stream wins over an old error: Retry clears the error as it starts.
    /// <paramref name="pending"/> (<c>HistorySync.IsPending</c>): history may still be missing, also before the relay has answered.
    /// </summary>
    public static HistorySyncRow? Row(bool connected, bool streaming, string? lastError, bool pending = false)
    {
        if (!connected) return null;
        if (streaming) return new(HistorySyncState.Loading, Loading, null, "bi-arrow-repeat");
        if (!string.IsNullOrEmpty(lastError)) return new(HistorySyncState.Failed, Failed, Reason(lastError), "bi-exclamation-triangle");
        if (pending) return new(HistorySyncState.Loading, Loading, null, "bi-arrow-repeat");
        return new(HistorySyncState.UpToDate, UpToDate, null, "bi-check2-circle");
    }

    /// <summary>A short reason for <c>HistorySync.LastError</c> (a <see cref="ServicesErrors"/> code or one of the client's own).</summary>
    public static string Reason(string? error) => error switch
    {
        HistoryErrors.Unreachable => "The server did not answer.",
        HistoryErrors.NotOffered => "The server does not offer history.",
        ServicesErrors.NotReady => "The server is starting. It is tried again.",
        ServicesErrors.Forbidden => "Not allowed.",
        ServicesErrors.Busy => "The server is busy.",
        ServicesErrors.StampNeeded => "The server starts over. It is tried again.",
        ServicesErrors.BadRequest => "The server refused the request.",
        null or "" => "Unknown error.",
        _ => $"Error: {error}.",
    };

    /// <summary>
    /// Whether the Connection icon turns into the sync arrows: a stream has been running for <see cref="LoadingDelay"/>. <paramref name="streamingSinceUtc"/>
    /// is when the shell first saw it running (null when it is not).
    /// </summary>
    public static bool LoadingShown(DateTime? streamingSinceUtc, DateTime nowUtc)
        => streamingSinceUtc is { } since && nowUtc - since >= LoadingDelay;
}
