namespace RelayMessenger.Client.Services;

/// <summary>What became of a pin in one place, in the words a text's status has (<see cref="SendStatusText"/>).</summary>
public static class MapPinText
{
    public static SendStatus Status(PinPlace place) => place.Receipt == Receipt.Delivered ? SendStatus.Confirmed : place.State switch
    {
        PinSend.Sending => SendStatus.Sending,
        PinSend.FellBack => SendStatus.FellBack,
        PinSend.Unconfirmed => SendStatus.Unconfirmed,
        PinSend.Failed => SendStatus.Failed,
        PinSend.NotSent => SendStatus.NotSent,
        _ => place.NotReceived ? SendStatus.NotReceived : SendStatus.Delivered,
    };

    /// <summary>The place's send as <see cref="SendStatusText"/> reads one.</summary>
    public static ChatMessage AsMessage(PinPlace place)
        => new(place.SendId, place.From, 0, "", "", place.Channel, place.Peer is not null, true, DateTime.UnixEpoch, Mode: place.Mode, Receipt: place.Receipt, Refused: place.Refused);

    public static string Title(PinPlace place) => SendStatusText.Title(Status(place), AsMessage(place));

    /// <summary>What the map says, unasked, about a send that did not reach everybody: it was made by hand.</summary>
    public static string Notice(string pin, string where, PinPlace place)
    {
        if (Status(place) == SendStatus.NotReceived) return $"\"{pin}\" was not received. {SendStatusText.NotReceivedReason(place.Receipt, where)}";
        var why = place.Refused == BroadcastRefusal.None ? "" : " " + SendStatusText.Reason(place.Refused, place.Peer is not null);
        return place.State == PinSend.FellBack
            ? $"\"{pin}\" did not reach the radios in {where}, the web apps have it.{why}"
            : place.State == PinSend.Unconfirmed ? $"The relay did not confirm \"{pin}\" to {where}: it may have arrived or not."
            : $"\"{pin}\" was not sent to {where}.{why}";
    }
}
