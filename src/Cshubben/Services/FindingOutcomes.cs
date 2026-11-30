using Cshubben.Core.Features.Notes;
using Cshubben.Core.Features.Review;

namespace Cshubben.Services;

/// <summary>What happened to Claude's review findings (used as a comment or dismissed). In memory only in the demo, so a screenshot never writes to disk.</summary>
static class FindingOutcomes
{
    private static readonly Lazy<FindingOutcomeStore> Lazy = new(() =>
        new FindingOutcomeStore(AppOptions.Demo ? null : FindingOutcomeStore.DefaultPath(AppPaths.DataDirectory)));

    public static FindingOutcomeStore Store => Lazy.Value;
}
