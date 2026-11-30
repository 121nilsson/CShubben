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
    public static Element Of(string login, double size = 28, string? imageUrl = null)
    {
        var picture = PersonPicture().DisplayName(login).Width(size).Height(size);
        var url = AppServices.Current.ForcedDemo ? null : imageUrl ?? AvatarUrl.ForGitHub(login, size);
        var face = (url is null ? picture : picture.ProfilePicture(url)).AutomationName(login);

        // A favourite person (Settings, People) gets a thick accent ring, so their pull requests stand out in a long list.
        if (!Favorites.IsFavorite(login)) return face;
        return Border(face)
            .Padding(2).CornerRadius(size / 2 + 4).BorderThickness(2).BorderBrush(Theme.Accent)
            .ToolTip(login + " (favourite)")
            .AutomationName(login + ", favourite");
    }
}
