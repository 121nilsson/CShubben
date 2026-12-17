using Cshubben.Core.Features.Notes;
using Cshubben.Core.Features.Review;

namespace Cshubben.Services;

/// <summary>The user's review guides (<see cref="ReviewGuideStore"/>): on disk, or in memory with two examples in the demo.</summary>
static class ReviewGuides
{
    private static readonly Lazy<ReviewGuideStore> Lazy = new(() =>
    {
        if (!AppOptions.Demo) return new ReviewGuideStore(ReviewGuideStore.DefaultPath(AppPaths.DataDirectory));
        var store = new ReviewGuideStore(null);
        var at = DateTimeOffset.UtcNow.AddDays(-2);
        store.Put("acme", "## Check in every change\n- Every query filters on the tenant id.\n- A message consumer is idempotent: the same message twice changes nothing.", at);
        store.Put("acme/api", "## Other repositories to check\n- acme/web calls every controller under Api/Public: a changed route or field breaks it.\n"
            + "- acme/jobs consumes RoleChanged and AuditWritten.\n## Do not flag\n- Missing XML comments on internal classes.", at.AddHours(5));
        return store;
    });

    public static ReviewGuideStore Store => Lazy.Value;

    /// <summary>The folder of local clones when it exists: a review with code may read the other repositories in it.</summary>
    public static string? ClonesToRead(string? clonesFolder)
    {
        if (string.IsNullOrWhiteSpace(clonesFolder)) return null;
        try
        {
            return Directory.Exists(clonesFolder) ? Path.GetFullPath(clonesFolder) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }
}
