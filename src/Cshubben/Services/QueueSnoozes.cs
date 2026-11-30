using Cshubben.Core.Composition;
using Cshubben.Core.Features.Notes;

namespace Cshubben.Services;

/// <summary>What the user pushed off the "Do next" queue until later. In memory only in the demo, so a screenshot never writes to disk.</summary>
static class QueueSnoozes
{
    private static readonly Lazy<QueueSnoozeStore> Lazy = new(() =>
        new QueueSnoozeStore(AppOptions.Demo ? null : QueueSnoozeStore.DefaultPath(AppPaths.DataDirectory)));

    public static QueueSnoozeStore Store => Lazy.Value;
}
