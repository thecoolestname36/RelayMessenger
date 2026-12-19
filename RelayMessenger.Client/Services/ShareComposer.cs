using RelayMessenger.Client.Services.Direct;

namespace RelayMessenger.Client.Services;

public enum ShareStage
{
    /// <summary>The ordinary composer: a field and Send.</summary>
    Typing,
    /// <summary>Share mode: Cancel and Send location, with the details above them.</summary>
    Share,
    /// <summary>Send location was pressed and the fix is on its way.</summary>
    Getting,
    /// <summary>No fix or no send: the button is red and <see cref="ShareComposer.Reason"/> shows. Pressing again tries again.</summary>
    Failed,
}

/// <summary>What Send does with the field as it is.</summary>
public enum SendAction { None, SendText, OpenShare }

/// <summary>
/// The composer of a DM that turns into share mode (docs/location-share-plan.md, "Share mode"): pure, no JS, no services. The
/// view renders the state and forwards input. Every transition returns a new state; <see cref="Attempt"/> numbers the
/// presses of Send location, so a fix that arrives after Cancel (or after a newer press) is recognised and sends nothing.
/// </summary>
public sealed record ShareComposer(ShareStage Stage = ShareStage.Typing, bool Precise = true, string? Reason = null, int Attempt = 0)
{
    public static ShareComposer Typing { get; } = new();

    public bool IsOpen => Stage != ShareStage.Typing;
    public bool IsGetting => Stage == ShareStage.Getting;
    public bool IsFailed => Stage == ShareStage.Failed;

    /// <summary>Only in a DM the user may write to: not a channel, not a request that waits, not without the peer's key.</summary>
    public static bool Offered(bool isDirect, bool isRequest, bool hasKey) => isDirect && !isRequest && hasKey;

    /// <summary>Send is enabled while the field is empty only where share mode is offered.</summary>
    public static bool SendEnabled(bool canSend, bool offered, bool sending, bool blank, bool tooLong)
        => canSend && !sending && !tooLong && (!blank || offered);

    /// <summary>A click on Send: with text it sends; with nothing typed (blanks count as nothing) it opens share mode where offered.</summary>
    public static SendAction OnSend(bool offered, bool blank) => !blank ? SendAction.SendText : offered ? SendAction.OpenShare : SendAction.None;

    public static string Placeholder(bool offered) => offered ? ThreadText.PlaceholderOrShare : ThreadText.Placeholder;

    /// <summary>Precise is the default each time share mode opens, in both modes.</summary>
    public ShareComposer OpenShare() => IsOpen ? this : new ShareComposer(ShareStage.Share, true, null, Attempt);

    public ShareComposer SetPrecise(bool precise) => IsOpen && !IsGetting ? this with { Precise = precise } : this;

    /// <summary>Always leads back to the composer, also while getting; a fix still on its way is no longer accepted.</summary>
    public ShareComposer Cancel() => IsOpen ? new ShareComposer(ShareStage.Typing, true, null, Attempt + 1) : this;

    /// <summary>A press of Send location; not twice while getting. The reason of an earlier failure goes.</summary>
    public ShareComposer StartGetting() => Stage is ShareStage.Share or ShareStage.Failed ? this with { Stage = ShareStage.Getting, Reason = null, Attempt = Attempt + 1 } : this;

    /// <summary>Whether the answer of press <paramref name="attempt"/> is still wanted (not cancelled, not superseded).</summary>
    public bool Accepts(int attempt) => Stage == ShareStage.Getting && Attempt == attempt;

    public ShareComposer Sent(int attempt) => Accepts(attempt) ? new ShareComposer(ShareStage.Typing, true, null, Attempt) : this;

    public ShareComposer Failed(int attempt, string reason) => Accepts(attempt) ? this with { Stage = ShareStage.Failed, Reason = reason } : this;

    // ---- Texts ----

    public const string SendLocationLabel = "Send location";
    public const string CancelLabel = "Cancel";
    public const string GettingText = "Getting your location…";

    public static string Title(string name) => $"Share your location with {name}";

    public static string Sub(DeliveryMode mode) => mode == DeliveryMode.Direct
        ? "One sealed message with your position; nothing reaches a radio"
        : "Your position, and a message that opens your node";

    public string SwitchLabel => Precise ? "Precise location" : "Approximate location";

    public string SendLabel => IsGetting ? GettingText : SendLocationLabel;
}
