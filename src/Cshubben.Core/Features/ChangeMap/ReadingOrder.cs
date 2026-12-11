namespace Cshubben.Core.Features.ChangeMap;

/// <summary>
/// The order to read a change in: the changed cards flow by flow, from the entry point inward (so a caller is read before what it calls),
/// then the changed members no call connects to. Unchanged cards are context, not stops. Pure.
/// </summary>
public static class ReadingOrder
{
    public static IReadOnlyList<string> Of(FlowLayout layout, IReadOnlyList<LooseGroup> loose) =>
        layout.Nodes
            .Where(n => IsStop(n.Node))
            .OrderBy(n => n.Flow).ThenBy(n => n.Layer).ThenBy(n => n.Y)
            .Select(n => n.Node.Key)
            .Concat(loose.SelectMany(g => g.Members.Count == 0 ? g.Nodes : g.Members).Where(IsStop).Select(n => n.Key))
            .ToArray();

    /// <summary>
    /// The stop <paramref name="delta"/> steps from <paramref name="current"/>, staying at the ends. From anywhere else (nothing selected, or
    /// an unchanged card) forward starts at the first stop and backward at the last. Null when there are no stops.
    /// </summary>
    public static string? Step(IReadOnlyList<string> order, string? current, int delta)
    {
        if (order.Count == 0) return null;
        var index = current is null ? -1 : order.ToList().IndexOf(current);
        if (index < 0) return delta >= 0 ? order[0] : order[^1];
        return order[Math.Clamp(index + delta, 0, order.Count - 1)];
    }

    private static bool IsStop(FlowNode node) => node.Change != ChangeKind.Unchanged && node.Key != ChangeMapFocus.TestsKey;
}
