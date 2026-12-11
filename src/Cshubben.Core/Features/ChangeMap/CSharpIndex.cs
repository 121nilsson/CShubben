using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cshubben.Core.Features.ChangeMap;

/// <summary>
/// The declarations and references of one commit's C# code, for one <see cref="AnalysisScope"/>. Depends only on the snapshot, never on a
/// diff, so a cached index answers every comparison against the same commit. Declarations are read up front; calls are bound lazily
/// (callers by name, then by symbol) and each call site is bound at most once.
/// </summary>
public sealed class CSharpIndex : ISnapshotGraph
{
    private static readonly Lazy<IReadOnlyList<MetadataReference>> Framework = new(LoadFramework);
    private static readonly SymbolDisplayFormat SignatureFormat = SymbolDisplayFormat.MinimallyQualifiedFormat
        .WithMemberOptions(SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeContainingType)
        .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeParamsRefOut);

    private const string ImplicitNew = "*new";

    private readonly CSharpCompilation _compilation;
    private readonly IReadOnlyDictionary<string, string> _fileProjects;
    private readonly Dictionary<string, Declaration> _declarations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SyntaxNode> _declarationNodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<SyntaxNode>> _sitesByName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Reference>> _implementations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _implemented = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<SyntaxNode, Reference?> _bound = new();
    private readonly ConcurrentDictionary<SyntaxTree, SemanticModel> _models = new();
    private readonly Dictionary<string, IReadOnlyList<Reference>> _callers = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private int _unresolved;

    private CSharpIndex(string sha, CSharpCompilation compilation, IReadOnlyDictionary<string, string> fileProjects)
    {
        Sha = sha;
        _compilation = compilation;
        _fileProjects = fileProjects;
    }

    public string Sha { get; }

    public int FileCount => _compilation.SyntaxTrees.Count();

    /// <summary>Call sites the compiler could not bind so far (a missing package, generated code). Shown as coverage.</summary>
    public int UnresolvedCallSites => Volatile.Read(ref _unresolved);

    public IReadOnlyCollection<Declaration> Declarations => _declarations.Values;

    public Declaration? Find(string id) => _declarations.GetValueOrDefault(id);

    /// <summary>Builds the index from the sources of a scope (path → text) at commit <paramref name="sha"/>.</summary>
    public static CSharpIndex Build(string sha, AnalysisScope scope, IReadOnlyDictionary<string, string> sources, CancellationToken cancellationToken = default)
    {
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        var trees = sources
            .Where(s => scope.FileProjects.ContainsKey(s.Key))
            .OrderBy(s => s.Key, StringComparer.Ordinal)
            .AsParallel().AsOrdered().WithCancellation(cancellationToken)
            .Select(s => CSharpSyntaxTree.ParseText(s.Value, options, s.Key, cancellationToken: cancellationToken))
            .ToArray();
        var compilation = CSharpCompilation.Create(
            "snapshot", trees, Framework.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var index = new CSharpIndex(sha, compilation, scope.FileProjects);
        foreach (var tree in trees)
        {
            cancellationToken.ThrowIfCancellationRequested();
            index.ReadTree(tree);
        }

        return index;
    }

    /// <summary>The declarations whose source overlaps one of <paramref name="lines"/> in <paramref name="file"/>; members only.</summary>
    public IEnumerable<Declaration> MembersTouching(string file, IReadOnlyList<LineSpan> lines) =>
        _declarations.Values.Where(d => d.File == file && IsMember(d.Kind) && lines.Any(l => d.Span.Overlaps(l)));

    public static bool IsMember(DeclarationKind kind) => kind is DeclarationKind.Method or DeclarationKind.Constructor or DeclarationKind.Property;

    /// <summary>The calls written inside a member, in source order.</summary>
    public IReadOnlyList<Reference> CalleesOf(string id)
    {
        if (!_declarationNodes.TryGetValue(id, out var node)) return Array.Empty<Reference>();
        return Sites(node).Select(Bind).OfType<Reference>().Where(r => r.FromId == id).ToArray();
    }

    /// <summary>Every call to <paramref name="id"/> in the scope. Candidates are found by name first, so only those are bound.</summary>
    public IReadOnlyList<Reference> CallersOf(string id)
    {
        lock (_gate)
        {
            if (_callers.TryGetValue(id, out var cached)) return cached;
        }

        var declaration = Find(id);
        if (declaration is null) return Array.Empty<Reference>();
        var name = declaration.Kind == DeclarationKind.Constructor ? declaration.ShortContainer : declaration.Name;
        var candidates = _sitesByName.GetValueOrDefault(name, new List<SyntaxNode>()).AsEnumerable();
        if (declaration.Kind == DeclarationKind.Constructor) candidates = candidates.Concat(_sitesByName.GetValueOrDefault(ImplicitNew, new List<SyntaxNode>()));
        var result = candidates.Select(Bind).OfType<Reference>().Where(r => r.ToId == id).ToArray();
        lock (_gate) _callers[id] = result;
        return result;
    }

    /// <summary>Members that implement the interface member <paramref name="id"/> (edges From = the interface member).</summary>
    public IReadOnlyList<Reference> ImplementationsOf(string id) => _implementations.GetValueOrDefault(id) ?? (IReadOnlyList<Reference>)Array.Empty<Reference>();

    /// <summary>The interface members that <paramref name="id"/> implements.</summary>
    public IReadOnlyList<string> InterfaceMembersOf(string id) => _implemented.GetValueOrDefault(id) ?? (IReadOnlyList<string>)Array.Empty<string>();

    /// <summary>Whether this snapshot has the edge, and where it is written.</summary>
    public Reference? FindEdge(string fromId, string toId, ReferenceKind kind) =>
        kind == ReferenceKind.Calls
            ? CalleesOf(fromId).FirstOrDefault(r => r.ToId == toId)
            : ImplementationsOf(fromId).FirstOrDefault(r => r.ToId == toId);

    private void ReadTree(SyntaxTree tree)
    {
        var model = Model(tree);
        var root = tree.GetRoot();
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case BaseTypeDeclarationSyntax or MethodDeclarationSyntax or ConstructorDeclarationSyntax or PropertyDeclarationSyntax:
                    AddDeclaration(node, model);
                    break;
                case InvocationExpressionSyntax invocation:
                    AddSite(InvokedName(invocation.Expression), node);
                    break;
                case ObjectCreationExpressionSyntax creation:
                    AddSite(RightmostName(creation.Type), node);
                    break;
                case ImplicitObjectCreationExpressionSyntax:
                    AddSite(ImplicitNew, node);
                    break;
                case ConstructorInitializerSyntax:
                    AddSite(ImplicitNew, node);
                    break;
            }
        }
    }

    private void AddSite(string? name, SyntaxNode node)
    {
        if (string.IsNullOrEmpty(name)) return;
        (_sitesByName.TryGetValue(name, out var list) ? list : _sitesByName[name] = new List<SyntaxNode>()).Add(node);
    }

    private void AddDeclaration(SyntaxNode node, SemanticModel model)
    {
        if (model.GetDeclaredSymbol(node) is not { } symbol) return;
        var id = IdOf(symbol);
        if (id is null || _declarations.ContainsKey(id)) return;

        var file = node.SyntaxTree.FilePath;
        var span = node.GetLocation().GetLineSpan();
        var kind = KindOf(node, symbol);
        var container = symbol.ContainingType?.ToDisplayString() ?? symbol.ContainingNamespace?.ToDisplayString() ?? "";
        if (container == "<global namespace>") container = "";
        var declaration = new Declaration(
            id, kind,
            kind == DeclarationKind.Constructor ? symbol.ContainingType!.Name : symbol.Name,
            container,
            _fileProjects.GetValueOrDefault(file, ProjectScope.RootProject),
            symbol.ToDisplayString(SignatureFormat),
            symbol.DeclaredAccessibility.ToString().ToLowerInvariant(),
            file,
            new LineSpan(span.StartLinePosition.Line + 1, span.EndLinePosition.Line + 1),
            EntryPoints.Detect(node));
        _declarations[id] = declaration;
        _declarationNodes[id] = node;

        if (symbol is IMethodSymbol or IPropertySymbol && symbol.ContainingType is { TypeKind: not TypeKind.Interface } type)
        {
            foreach (var iface in type.AllInterfaces)
            {
                foreach (var member in iface.GetMembers())
                {
                    if (!SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(member), symbol)) continue;
                    if (IdOf(member) is not { } memberId) continue;
                    (_implemented.TryGetValue(id, out var list) ? list : _implemented[id] = new List<string>()).Add(memberId);
                    (_implementations.TryGetValue(memberId, out var impls) ? impls : _implementations[memberId] = new List<Reference>())
                        .Add(new Reference(memberId, id, ReferenceKind.ImplementedBy, Dispatch.Interface, file, declaration.Span.Start));
                }
            }
        }
    }

    private static DeclarationKind KindOf(SyntaxNode node, ISymbol symbol) => node switch
    {
        InterfaceDeclarationSyntax => DeclarationKind.Interface,
        RecordDeclarationSyntax => DeclarationKind.Record,
        StructDeclarationSyntax => DeclarationKind.Struct,
        EnumDeclarationSyntax => DeclarationKind.Enum,
        BaseTypeDeclarationSyntax => DeclarationKind.Class,
        ConstructorDeclarationSyntax => DeclarationKind.Constructor,
        PropertyDeclarationSyntax => DeclarationKind.Property,
        _ => symbol is IMethodSymbol ? DeclarationKind.Method : DeclarationKind.Property,
    };

    /// <summary>"project|documentation id" for a symbol declared in this scope's source; null for metadata symbols.</summary>
    private string? IdOf(ISymbol symbol)
    {
        symbol = symbol switch
        {
            IMethodSymbol { ReducedFrom: { } reduced } => reduced,
            IMethodSymbol method => method.OriginalDefinition,
            IPropertySymbol property => property.OriginalDefinition,
            _ => symbol.OriginalDefinition,
        };
        if (symbol is IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet, AssociatedSymbol: { } owner }) symbol = owner;
        var location = symbol.Locations.FirstOrDefault(l => l.IsInSource);
        if (location?.SourceTree is null) return null;
        var doc = symbol.GetDocumentationCommentId();
        if (doc is null) return null;
        return _fileProjects.GetValueOrDefault(location.SourceTree.FilePath, ProjectScope.RootProject) + "|" + doc;
    }

    private IEnumerable<SyntaxNode> Sites(SyntaxNode member) =>
        member.DescendantNodes().Where(n => n is InvocationExpressionSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax or ConstructorInitializerSyntax);

    private Reference? Bind(SyntaxNode site) => _bound.GetOrAdd(site, BindOnce);

    private Reference? BindOnce(SyntaxNode site)
    {
        var owner = site.Ancestors().FirstOrDefault(a => a is BaseMethodDeclarationSyntax or PropertyDeclarationSyntax);
        if (owner is null) return null;
        var model = Model(site.SyntaxTree);
        if (model.GetDeclaredSymbol(owner) is not { } ownerSymbol || IdOf(ownerSymbol) is not { } fromId) return null;

        var info = model.GetSymbolInfo(site);
        var target = info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null);
        if (target is null)
        {
            Interlocked.Increment(ref _unresolved);
            return null;
        }

        if (IdOf(target) is not { } toId) return null;
        var dispatch = target.ContainingType?.TypeKind == TypeKind.Interface ? Dispatch.Interface
            : target.IsVirtual || target.IsAbstract || target.IsOverride ? Dispatch.Virtual
            : Dispatch.Direct;
        var line = site.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        return new Reference(fromId, toId, ReferenceKind.Calls, dispatch, site.SyntaxTree.FilePath, line);
    }

    private SemanticModel Model(SyntaxTree tree) => _models.GetOrAdd(tree, t => _compilation.GetSemanticModel(t, ignoreAccessibility: true));

    private static string? InvokedName(ExpressionSyntax expression) => expression switch
    {
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
        SimpleNameSyntax name => name.Identifier.ValueText,
        _ => null,
    };

    private static string? RightmostName(TypeSyntax type) => type switch
    {
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
        SimpleNameSyntax name => name.Identifier.ValueText,
        _ => null,
    };

    private static IReadOnlyList<MetadataReference> LoadFramework()
    {
        var list = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "";
        return list.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(p => Path.GetFileName(p) is var n && (n.StartsWith("System.", StringComparison.Ordinal) || n is "System.dll" or "mscorlib.dll" or "netstandard.dll"))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToArray();
    }
}
