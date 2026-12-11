namespace RelayMessenger.Client.Services;

/// <summary>Where one of our own messages is on its way to the mesh (the status line on its bubble).</summary>
public enum SendStatus
{
    /// <summary>Waiting in the outbound queue, or sent and not confirmed yet.</summary>
    Sending,
    /// <summary>The relay confirmed it. The relay is to us what the mesh is to a radio: its confirmation is our acknowledgment.</summary>
    Delivered,
    /// <summary>Given up: the relay refused it or never confirmed it. Can be resent.</summary>
    Failed,
}

/// <summary>
/// The status line under your own message and the dialog it opens, in the Meshtastic Android app's words: what happened to the
/// message, with Close, and Resend when it failed.
/// </summary>
public static class SendStatusText
{
    public static SendStatus Of(bool queued, bool failed) => queued ? SendStatus.Sending : failed ? SendStatus.Failed : SendStatus.Delivered;

    /// <param name="direct">A direct message: only its recipient could say that it arrived, so it is never "delivered".</param>
    public static string Title(SendStatus status, bool direct) => status switch
    {
        SendStatus.Sending => "Sending...",
        SendStatus.Failed => "Failed to deliver to mesh",
        _ => direct ? "Relayed, not confirmed by recipient" : "Delivered to mesh",
    };

    public static string Text(SendStatus status, bool direct) => status switch
    {
        SendStatus.Sending => "Not confirmed by the relay yet. Without a connection it waits for one; once it went out, it is given up after about 30 seconds and you can send it again.",
        SendStatus.Failed => "The relay did not confirm this message. You can send it again.",
        _ => direct ? "The relay has this message. Whether the recipient got it is not known." : "The relay has this message and passed it on.",
    };

    public static string Icon(SendStatus status) => status switch
    {
        SendStatus.Sending => "bi-cloud-arrow-up conv-status-queued",
        SendStatus.Failed => "bi-exclamation-circle-fill conv-status-failed",
        _ => "bi-cloud-check-fill",
    };

    /// <summary>Only a message that failed can be resent (Android: only an error status is retryable).</summary>
    public static bool CanResend(SendStatus status) => status == SendStatus.Failed;
}
