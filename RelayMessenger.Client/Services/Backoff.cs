namespace RelayMessenger.Client.Services;

/// <summary>Spreads retries out, so that not every app comes back in the same moment after a server restart.</summary>
internal static class Backoff
{
    /// <summary>Somewhere between half of <paramref name="delay"/> and all of it.</summary>
    public static TimeSpan Spread(TimeSpan delay) => delay * (0.5 + Random.Shared.NextDouble() / 2);
}
