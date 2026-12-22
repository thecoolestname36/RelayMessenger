namespace RelayMessenger.Client.Services;

/// <summary>A mesh packet that just crossed the relay link (<see cref="IMqttService.OnActivity"/>); the light in the Connection icon shows it.</summary>
public enum LinkActivity
{
    /// <summary>A packet of ours, once the relay confirmed it.</summary>
    Sent,
    /// <summary>A live packet, on any channel, ours to read or not. Never history.</summary>
    Received,
}

/// <summary>
/// Lets one per direction through every <see cref="MinGap"/>, so a busy mesh does not cost a browser call per packet. The gap is
/// shorter than the light rests in the icon (ui.js, connLight, which paces the light itself), so steady traffic keeps it lit.
/// </summary>
public sealed class LinkActivityGate
{
    public static readonly TimeSpan MinGap = TimeSpan.FromMilliseconds(250);

    private readonly long?[] _last = new long?[Enum.GetValues<LinkActivity>().Length];
    private readonly object _gate = new();

    /// <summary>Whether to show this one. <paramref name="nowMs"/>: a clock that never goes back.</summary>
    public bool Allow(LinkActivity kind, long nowMs)
    {
        lock (_gate)
        {
            if (_last[(int)kind] is { } last && nowMs - last < MinGap.TotalMilliseconds) return false;
            _last[(int)kind] = nowMs;
            return true;
        }
    }
}
