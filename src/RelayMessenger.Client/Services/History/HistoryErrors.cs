using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.History;

/// <summary>What a history call that failed is called (<see cref="HistorySync.LastError"/>), in words in <see cref="HistorySyncText.Reason"/>.</summary>
internal static class HistoryErrors
{
    /// <summary>The error of a call that got no answer at all.</summary>
    public const string Unreachable = "not-connected";

    /// <summary>The error when the server has no history (no store, or the module switched off): its routes are not there.</summary>
    public const string NotOffered = "http-404";

    public static string Of(int status, string? code) => code ?? (status == 0 ? Unreachable : $"http-{status}");

    /// <summary>
    /// A failure that may clear by itself (a lost or late answer, a busy or starting server, a stamp the next sync gives): worth trying again.
    /// Anything else (a refused request, a bug) would only fail the same way again.
    /// </summary>
    public static bool IsTransient(string error)
        => error is Unreachable or ServicesErrors.Busy or ServicesErrors.NotReady or ServicesErrors.StampNeeded || error.StartsWith("http-5", StringComparison.Ordinal);
}
