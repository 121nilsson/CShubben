namespace Cshubben.Core.Features.ChangeMap;

/// <summary>Which side of a comparison something belongs to: the base (old) or the head (new) commit.</summary>
public enum Side { Base, Head }

/// <summary>How the base of a comparison was chosen.</summary>
public enum ChangeRangeKind
{
    /// <summary>The whole pull request: base is the merge base of the base branch and the head, so changes that landed on the base branch later are left out.</summary>
    MergeBase,

    /// <summary>A re-review: base is the last reviewed commit.</summary>
    SinceCommit,
}

/// <summary>The pinned pair of commits a change map is built from. The same pair drives symbols, hunks and navigation.</summary>
public sealed record ChangeRange(string BaseSha, string HeadSha, ChangeRangeKind Kind);

/// <summary>Lines of a file, 1-based and inclusive.</summary>
public readonly record struct LineSpan(int Start, int End)
{
    public bool Overlaps(int line) => line >= Start && line <= End;

    public bool Overlaps(LineSpan other) => other.Start <= End && other.End >= Start;
}

/// <summary>A place in the source on one side of the comparison.</summary>
public sealed record CodeLocation(Side Side, string File, int Line);

public enum DeclarationKind { Class, Interface, Struct, Record, Enum, Method, Constructor, Property }

/// <summary>What makes a declaration a way into the code from outside.</summary>
public enum EntryKind { None, HttpEndpoint, MessageConsumer }

/// <summary>An HTTP route or a consumed message type.</summary>
public sealed record EntryPoint(EntryKind Kind, string Verb, string Route)
{
    public string Label => Kind == EntryKind.HttpEndpoint ? Verb + " " + Route : "Consumes " + Route;
}

/// <summary>
/// One declaration in one snapshot. <see cref="Id"/> is exact and snapshot-local: the project plus the compiler's documentation id, which
/// includes the parameter types, so overloads never share an id.
/// </summary>
public sealed record Declaration(
    string Id,
    DeclarationKind Kind,
    string Name,
    string Container,
    string Project,
    string Signature,
    string Visibility,
    string File,
    LineSpan Span,
    EntryPoint? Entry)
{
    /// <summary>"Type.Member" for members, the type name for types.</summary>
    public string DisplayName => Container.Length == 0 ? Name : ShortContainer + "." + Name;

    public string ShortContainer
    {
        get
        {
            var dot = Container.LastIndexOf('.');
            return dot < 0 ? Container : Container[(dot + 1)..];
        }
    }
}

public enum ReferenceKind
{
    /// <summary>A method or constructor calls another.</summary>
    Calls,

    /// <summary>From an interface member to a member that implements it.</summary>
    ImplementedBy,
}

/// <summary>How a call reaches its target.</summary>
public enum Dispatch { Direct, Interface, Virtual }

/// <summary>An edge in one snapshot, with the line of the call site (or of the implementing member).</summary>
public sealed record Reference(string FromId, string ToId, ReferenceKind Kind, Dispatch Dispatch, string File, int Line);

public enum ChangeKind { Unchanged, Added, Removed, Modified }

/// <summary>
/// A node of the change map: a declaration on one or both sides. <paramref name="AddedLines"/> and <paramref name="RemovedLines"/> are the
/// diff's lines inside the declaration. <paramref name="Via"/> is the interface member this card also stands for, when the two were folded
/// into one (see <see cref="ChangeMapView.CollapseInterfaces"/>).
/// </summary>
public sealed record FlowNode(
    string Key,
    Declaration? Base,
    Declaration? Head,
    ChangeKind Change,
    bool SignatureChanged,
    int AddedLines = 0,
    int RemovedLines = 0,
    Declaration? Via = null)
{
    public Declaration Current => Head ?? Base!;

    public bool IsEntry => Current.Entry is not null;
}

/// <summary>An edge of the change map, with where it is written on each side it exists on.</summary>
public sealed record FlowEdge(
    string FromKey,
    string ToKey,
    ReferenceKind Kind,
    Dispatch Dispatch,
    ChangeKind Change,
    CodeLocation? BaseSite,
    CodeLocation? HeadSite)
{
    /// <summary>Where a click goes: the side the edge exists on, head first.</summary>
    public CodeLocation? Site => HeadSite ?? BaseSite;
}

/// <summary>What the analysis could and could not see. Shown with the map so a missing edge is not read as "no effect".</summary>
public sealed record AnalysisCoverage(
    IReadOnlyList<string> Projects,
    int FilesAnalyzed,
    IReadOnlyList<string> FilesWithoutAnalyzer,
    int UnresolvedCallSites,
    IReadOnlyList<string> Notes)
{
    public static AnalysisCoverage Empty { get; } = new(Array.Empty<string>(), 0, Array.Empty<string>(), 0, Array.Empty<string>());
}

/// <summary>The flow of a change: the changed declarations, their callers up to the entry points, their callees, and every edge's state.</summary>
public sealed record ChangeMap(
    ChangeRange Range,
    IReadOnlyList<FlowNode> Nodes,
    IReadOnlyList<FlowEdge> Edges,
    IReadOnlyDictionary<string, int> HiddenCallers,
    AnalysisCoverage Coverage)
{
    public IEnumerable<FlowNode> AffectedEntries => Nodes.Where(n => n.IsEntry);

    public IEnumerable<FlowNode> ChangedNodes => Nodes.Where(n => n.Change != ChangeKind.Unchanged);

    public IEnumerable<FlowEdge> ChangedEdges => Edges.Where(e => e.Change != ChangeKind.Unchanged);
}
