using RelayMessenger.Client.Services.Mesh;

namespace RelayMessenger.Client.Services.Direct;

/// <summary>The words of "Share my contact". The share sheet's title and text are provisional: one place so they can change.</summary>
public static class ContactShareText
{
    public const string Intro = "Whoever opens this link or scans this code can write to you without a request. The first message is Direct.";

    public static string ShareTitle(string name) => $"{name} on RelayMessenger";

    public static string ShareBody(string name) => $"Write to {name} on RelayMessenger";

    /// <summary>The name people know the user by: the long name, or the short one when that is empty.</summary>
    public static string NameOf(MeshIdentity me) => !string.IsNullOrWhiteSpace(me.LongName) ? me.LongName.Trim() : me.ShortName;
}
