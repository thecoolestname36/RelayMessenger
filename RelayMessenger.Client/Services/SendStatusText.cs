namespace RelayMessenger.Client.Services;

/// <summary>Where one of our own messages is on its way to the relay (the status icon on its bubble).</summary>
public enum SendStatus
{
    /// <summary>Waiting in the outbound queue (send pacing, or the relay is unreachable).</summary>
    Queued,
    /// <summary>Handed to the relay.</summary>
    Sent,
    /// <summary>Given up: the relay never took it. Can be resent.</summary>
    Failed,
}

/// <summary>
/// The message status dialog, as in the Meshtastic Android app: tapping the status icon of your own message shows what
/// happened to it, with Close, and Resend when it was not sent.
/// </summary>
public static class SendStatusText
{
    public static SendStatus Of(bool queued, bool failed) => queued ? SendStatus.Queued : failed ? SendStatus.Failed : SendStatus.Sent;

    public static string Title(SendStatus status) => status switch
    {
        SendStatus.Queued => "Queued",
        SendStatus.Failed => "Not sent",
        _ => "Sent",
    };

    public static string Text(SendStatus status) => status switch
    {
        SendStatus.Queued => "Waiting to go to the relay. It goes out as soon as the send rate and the connection allow.",
        SendStatus.Failed => "The relay did not take this message, so it never reached the mesh.",
        _ => "The relay took this message and passed it on to the mesh.",
    };

    /// <summary>Only a message that was not sent can be resent (Android: only an error status is retryable).</summary>
    public static bool CanResend(SendStatus status) => status == SendStatus.Failed;
}
