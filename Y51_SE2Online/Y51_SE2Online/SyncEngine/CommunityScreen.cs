using Avalonia.Controls;
using Keen.VRage.UI.Screens;

namespace Y51_SE2Online.SyncEngine;

/// <summary>The Community screen, opened from the main menu's Community button. It reuses the Online screen's view
/// model for Esc and Back; the unread poll runs from <see cref="MpMenu.Tick"/> while the main menu is up.</summary>
public sealed class CommunityScreen : ScreenView
{
    public CommunityScreen()
    {
        var page = new CommunityPage();
        Content = OnlineUi.Shell(this, "COMMUNITY", page.Header, new Panel(), page, new Panel());
    }
}
