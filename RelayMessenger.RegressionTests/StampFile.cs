using System.Text.Json;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.RegressionTests;

/// <summary>
/// The history stamps of the identity in a key file (<see cref="HistoryStamp"/>), kept beside it (<c>admin.key.stamps</c>) as an app keeps its own: from its
/// first <c>webstream</c> of a channel on, the identity is served what comes after that. By the channel's Direct side. One call at a time.
/// </summary>
internal sealed class StampFile
{
    private readonly string _path;
    private readonly Dictionary<string, string> _stamps;

    public StampFile(string keyFile)
    {
        _path = keyFile + ".stamps";
        _stamps = File.Exists(_path) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_path)) ?? [] : [];
    }

    public string? Of(string channel) => _stamps.GetValueOrDefault(channel);

    public void Keep(ShownStamp stamp)
    {
        _stamps[stamp.Channel] = stamp.Stamp;
        File.WriteAllText(_path, JsonSerializer.Serialize(_stamps));
    }
}
