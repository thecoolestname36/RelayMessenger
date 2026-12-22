using RelayMessenger.Client.Services;

namespace RelayMessenger.Client.UnitTests;

internal static class TestNavigation
{
    /// <summary>A tap on another tab; nothing when it is the one that shows (a second tap would reset it).</summary>
    public static void Navigate(this AppNavigationState nav, AppView view)
    {
        if (nav.CurrentView != view) nav.SelectTab(view);
    }
}
