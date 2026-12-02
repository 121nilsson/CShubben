using Cshubben.Core.Shared;
using Cshubben.Services;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using static Microsoft.UI.Reactor.Factories;

namespace Cshubben.Ui;

/// <summary>
/// A round picture of a GitHub user. WinUI's PersonPicture shows the picture when it loads and the initials until then
/// (and when it never does). Demo data never loads pictures: its names are invented and could match real accounts.
/// </summary>
static class Avatars
{
    /// <param name="imageUrl">A picture link that is already known and checked (for example from Linear); otherwise a GitHub one is derived from the login.</param>
    private const double RingThickness = 2;
    private const double RingGap = 1;

    public static Element Of(string login, double size = 28, string? imageUrl = null)
    {
        // A favourite person (Settings, People) gets an accent ring, so their pull requests stand out in a long list.
        // The ring is drawn inside the same square as a plain avatar: rows keep their layout, and the parent can never
        // squeeze a ring that is larger than the space it was given into an oval.
        var favorite = Favorites.IsFavorite(login);
        var faceSize = favorite ? size - 2 * (RingThickness + RingGap) : size;
        var picture = PersonPicture().DisplayName(login).Width(faceSize).Height(faceSize);
        var url = AppServices.Current.ForcedDemo ? null : imageUrl ?? AvatarUrl.ForGitHub(login, size);
        var face = (url is null ? picture : picture.ProfilePicture(url)).AutomationName(login);

        if (!favorite) return face;
        return Border(face)
            .Width(size).Height(size)
            .HAlign(Microsoft.UI.Xaml.HorizontalAlignment.Center).VAlign(Microsoft.UI.Xaml.VerticalAlignment.Center)
            .Padding(RingGap).CornerRadius(size / 2).BorderThickness(RingThickness).BorderBrush(Theme.Accent)
            .ToolTip(login + " (favourite)")
            .AutomationName(login + ", favourite");
    }
}
