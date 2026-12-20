using osu.Framework.Allocation;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Platform;
using osu.Game.Localisation;
using osu.Game.Overlays.Dialog;

namespace OsuWasm.Core.Screens;

public partial class ProjectDisclaimerDialog : PopupDialog
{
    private const string official_site_url = "https://osu.ppy.sh";

    [Resolved]
    private GameHost host { get; set; } = null!;

    public ProjectDisclaimerDialog(Action confirmed)
    {
        HeaderText = "A small message from a guy that ported that";
        BodyText = @"This is an unofficial osu!-related client based on the open-source osu!lazer client

Creator and this client are not affiliated with ppy Pty Ltd, peppy, or team osu!. This project is neither supported nor endorsed by them.

This game is not a replacement of the original game.

Please support the original project by playing with original clients and consider becoming a supporter to help fund upstream development!
";
        // BodyText = "This client is unofficial and is not affiliated with or endorsed by ppy Pty Ltd\n\nIt may contain bugs (a LOT of bugs...), so please DO NOT report them in the official osu! repository or forums.\n\nIt was created to let you try the game before installing it, or to play when installation isn't possible (e.g., at school).\n\nJust play and have fun!";

        Icon = FontAwesome.Solid.HandPeace;

        Buttons = new PopupDialogButton[]
        {
            new PopupDialogOkButton
            {
                Text = "Go to Official Game",
                Action = () => host.OpenUrlExternally(official_site_url),
            },
            new PopupDialogCancelButton
            {
                Text = ButtonSystemStrings.MobileDisclaimerOkButton,
                Action = confirmed,
            },
        };
    }
}