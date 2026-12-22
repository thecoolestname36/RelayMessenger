using System.Globalization;

namespace RelayMessenger.Client.Services;

/// <summary>
/// The view a tab returns to when its page is loaded again (a phone that dropped the tab in the background, a reload, an
/// update): the tab, the open thread, the node and the settings screen, as one line of text kept in the tab's session
/// storage (<see cref="BackNavigation"/>). Pure: writing and reading only. A screen that holds a draft is not kept (the
/// channel editor, an invite): the draft is gone with the page, so the view falls back to where that screen was opened from.
/// </summary>
public static class SavedView
{
    private const string Version = "1";

    /// <summary>What a reload returns to from <paramref name="step"/>: the step itself, without a screen that held a draft.</summary>
    public static NavStep Kept(NavStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (step.SettingsPage != SettingsPage.Channel) return step with { EditingChannel = null, EditingInvite = null };
        // The channel editor or an invite page: back to the tab it was opened from (unless another tab shows), else to the channel list.
        return step.SettingsReturnTo is { } from
            ? step with { View = step.View == AppView.Settings ? from : step.View, SettingsPage = SettingsPage.Root, EditingChannel = null, EditingInvite = null, SettingsReturnTo = null }
            : step with { SettingsPage = SettingsPage.Channels, EditingChannel = null, EditingInvite = null };
    }

    /// <summary><see cref="Kept"/> of <paramref name="step"/> as text.</summary>
    public static string Write(NavStep step)
    {
        var s = Kept(step);
        var thread = s.Thread switch
        {
            { DirectNode: { } node } => "d" + node.ToString(CultureInfo.InvariantCulture),
            { Channel: { } name } => "c" + Uri.EscapeDataString(name),
            _ => string.Empty,
        };
        return string.Join(';', Version, (int)s.View, thread, Num(s.Node), (int)s.SettingsPage, Num(s.EditingDirect),
            s.SettingsReturnTo is { } back ? ((int)back).ToString(CultureInfo.InvariantCulture) : string.Empty,
            s.NodeReturnTo is { } nr ? ((int)nr.View).ToString(CultureInfo.InvariantCulture) : string.Empty, Num(s.NodeReturnTo?.Node));
    }

    /// <summary>
    /// The step <paramref name="text"/> holds; false for anything else (nothing kept, another version, a damaged value: the
    /// browser's storage is not trusted). Whether its thread still exists is the caller's to check.
    /// </summary>
    public static bool TryRead(string? text, out NavStep step)
    {
        step = null!;
        if (string.IsNullOrEmpty(text) || text.Length > 2048) return false;
        var f = text.Split(';');
        if (f.Length != 9 || f[0] != Version) return false;
        if (!TryEnum<AppView>(f[1], out var view) || !TryEnum<SettingsPage>(f[4], out var page) || page == SettingsPage.Channel) return false;
        if (!TryThread(f[2], out var thread) || !TryNum(f[3], out var node) || !TryNum(f[5], out var direct)) return false;
        AppView? settingsBack = null;
        if (f[6].Length > 0) { if (!TryEnum<AppView>(f[6], out var b)) return false; settingsBack = b; }
        NodeReturn? nodeBack = null;
        if (f[7].Length > 0)
        {
            if (!TryEnum<AppView>(f[7], out var v) || !TryNum(f[8], out var n)) return false;
            nodeBack = new NodeReturn(v, n);
        }
        else if (f[8].Length > 0) return false;
        if (page == SettingsPage.Direct && direct is null) return false;
        step = new NavStep(view, thread, node, page, null, settingsBack, page == SettingsPage.Direct ? direct : null, nodeBack);
        return true;
    }

    private static string Num(uint? n) => n is { } v ? v.ToString(CultureInfo.InvariantCulture) : string.Empty;

    private static bool TryNum(string s, out uint? n)
    {
        n = null;
        if (s.Length == 0) return true;
        if (!uint.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v)) return false;
        n = v;
        return true;
    }

    private static bool TryEnum<T>(string s, out T value) where T : struct, Enum
    {
        value = default;
        if (!int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var i) || !Enum.IsDefined(typeof(T), i)) return false;
        value = (T)Enum.ToObject(typeof(T), i);
        return true;
    }

    private static bool TryThread(string s, out ConversationKey? thread)
    {
        thread = null;
        if (s.Length == 0) return true;
        if (s[0] == 'd' && uint.TryParse(s.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var node)) { thread = ConversationKey.ForDirect(node); return true; }
        if (s[0] != 'c' || s.Length < 2) return false;
        try { thread = ConversationKey.ForChannel(Uri.UnescapeDataString(s[1..])); }
        catch (UriFormatException) { return false; }
        return true;
    }
}
