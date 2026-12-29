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
/// <see cref="OpenedUtc"/>: when share mode opened, for <see cref="IsArmed"/>.
/// </summary>
public sealed record ShareComposer(ShareStage Stage = ShareStage.Typing, bool Precise = true, string? Reason = null, int Attempt = 0, DateTime? OpenedUtc = null)
{
    /// <summary>
    /// How long Send location takes no press after share mode opens. Send turns into Send location under the same finger, so
    /// the second press of a double tap (or a double click) on Send would share a precise location that nobody confirmed.
    /// Longer than a double tap and than the morph (0.3 s), shorter than reading the sheet.
    /// </summary>
    public static readonly TimeSpan ArmDelay = TimeSpan.FromMilliseconds(600);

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

    /// <summary>Precise is the default each time share mode opens, in both modes. <paramref name="nowUtc"/> starts <see cref="ArmDelay"/>.</summary>
    public ShareComposer OpenShare(DateTime nowUtc) => IsOpen ? this : new ShareComposer(ShareStage.Share, true, null, Attempt, nowUtc);

    /// <summary>Whether a press of Send location counts at <paramref name="nowUtc"/>: not within <see cref="ArmDelay"/> of opening (a clock set back never locks it).</summary>
    public bool IsArmed(DateTime nowUtc) => OpenedUtc is not { } opened || nowUtc < opened || nowUtc - opened >= ArmDelay;

    public ShareComposer SetPrecise(bool precise) => IsOpen && !IsGetting ? this with { Precise = precise } : this;

    /// <summary>Always leads back to the composer, also while getting; a fix still on its way is no longer accepted.</summary>
    public ShareComposer Cancel() => IsOpen ? new ShareComposer(ShareStage.Typing, true, null, Attempt + 1) : this;

    /// <summary>
    /// Typing in the field while share mode is open: back to the text, as <see cref="Cancel"/> (a fix still coming is ignored).
    /// The field never stops being the text field, so the keyboard stays as it was.
    /// </summary>
    public ShareComposer Typed() => Cancel();

    /// <summary>
    /// A press of Send location at <paramref name="nowUtc"/>; not twice while getting, and not before it <see cref="IsArmed"/>
    /// (the state stays as it is, so the caller sees <see cref="IsGetting"/> false and asks for no fix). The reason of an
    /// earlier failure goes.
    /// </summary>
    public ShareComposer StartGetting(DateTime nowUtc)
        => Stage is ShareStage.Share or ShareStage.Failed && IsArmed(nowUtc) ? this with { Stage = ShareStage.Getting, Reason = null, Attempt = Attempt + 1 } : this;

    /// <summary>Whether the answer of press <paramref name="attempt"/> is still wanted (not cancelled, not superseded).</summary>
    public bool Accepts(int attempt) => Stage == ShareStage.Getting && Attempt == attempt;

    public ShareComposer Sent(int attempt) => Accepts(attempt) ? new ShareComposer(ShareStage.Typing, true, null, Attempt) : this;

    public ShareComposer Failed(int attempt, string reason) => Accepts(attempt) ? this with { Stage = ShareStage.Failed, Reason = reason } : this;

    // ---- Texts ----

    public const string SendLocationLabel = "Send location";
    public const string CancelLabel = "Cancel";
    public const string GettingText = "Getting your location…";

    /// <summary>The name of share mode's details for a screen reader (they show no title of their own).</summary>
    public const string GroupLabel = "Share your location";

    /// <summary>
    /// The one line of share mode, beside its switch, the same in both modes: what Send location will do. How a share travels
    /// (sealed on <c>web/</c>, or over the mesh) is the conversation's mode, which the thread's header shows.
    /// </summary>
    public string SwitchLabel => Precise ? "Share your precise location in this conversation" : "Share your approximate location in this conversation";

    public string SendLabel => IsGetting ? GettingText : SendLocationLabel;
}
