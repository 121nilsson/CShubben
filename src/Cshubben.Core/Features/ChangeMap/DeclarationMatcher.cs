namespace Cshubben.Core.Features.ChangeMap;

/// <summary>What the flow needs from one snapshot's code, whatever the language.</summary>
public interface ISnapshotGraph
{
    IReadOnlyCollection<Declaration> Declarations { get; }

    int UnresolvedCallSites { get; }

    Declaration? Find(string id);

    IEnumerable<Declaration> MembersTouching(string file, IReadOnlyList<LineSpan> lines);

    IReadOnlyList<Reference> CalleesOf(string id);

    IReadOnlyList<Reference> CallersOf(string id);

    IReadOnlyList<string> InterfaceMembersOf(string id);

    Reference? FindEdge(string fromId, string toId, ReferenceKind kind);
}

/// <summary>
/// Pairs a declaration with its counterpart on the other side. Exact id first (same project, same documentation id, so overloads stay apart).
/// Otherwise a member whose signature changed: the same name and kind in the same type, when it is the only unmatched one on both sides.
/// Anything ambiguous has no counterpart and shows as removed plus added. Pure.
/// </summary>
public sealed class DeclarationMatcher
{
    private readonly Dictionary<Side, Dictionary<string, Declaration>> _byId = new();
    private readonly Dictionary<Side, ILookup<(string, string, DeclarationKind), Declaration>> _byName = new();

    public DeclarationMatcher(IEnumerable<Declaration> baseDeclarations, IEnumerable<Declaration> headDeclarations)
    {
        Fill(Side.Base, baseDeclarations);
        Fill(Side.Head, headDeclarations);
    }

    private void Fill(Side side, IEnumerable<Declaration> declarations)
    {
        var list = declarations.ToArray();
        _byId[side] = list.GroupBy(d => d.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        _byName[side] = list.ToLookup(d => (d.Container, d.Name, d.Kind));
    }

    public Declaration? Find(Side side, string id) => _byId[side].GetValueOrDefault(id);

    /// <summary>The declaration on the other side that <paramref name="declaration"/> (on <paramref name="from"/>) became or came from.</summary>
    public Declaration? Counterpart(Declaration declaration, Side from)
    {
        var to = from == Side.Base ? Side.Head : Side.Base;
        if (_byId[to].TryGetValue(declaration.Id, out var exact)) return exact;

        var key = (declaration.Container, declaration.Name, declaration.Kind);
        var unmatchedHere = _byName[from][key].Where(d => !_byId[to].ContainsKey(d.Id)).ToArray();
        var unmatchedThere = _byName[to][key].Where(d => !_byId[from].ContainsKey(d.Id)).ToArray();
        return unmatchedHere.Length == 1 && unmatchedThere.Length == 1 ? unmatchedThere[0] : null;
    }
}
