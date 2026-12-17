namespace RelayMessenger.Client.Services.Direct;

/// <summary>
/// The links the address the app was opened with (or one that reached the open app) can hold: a channel invite and a contact
/// link. Both are taken out together, so the address that is put back holds neither: a reload never asks again, and the
/// secret is not left in the history entry. Either may come alone or both at once.
/// </summary>
public sealed record AddressLinks(string? Channel, string? Contact, string Clean)
{
    public bool Any => Channel is not null || Contact is not null;

    public static AddressLinks Take(string uri)
    {
        var channel = ChannelLink.TryTakeFromUri(uri, out var channelLink, out var afterChannel) ? channelLink : null;
        var contact = ContactLink.TryTakeFromUri(afterChannel, out var contactLink, out var clean) ? contactLink : null;
        return new AddressLinks(channel, contact, clean);
    }
}
