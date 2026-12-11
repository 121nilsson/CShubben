using System.Text.RegularExpressions;

namespace Cshubben.Core.Features.ChangeMap;

/// <summary>A C# project of a snapshot: its .csproj path, the folder it owns and the projects it references.</summary>
public sealed record CsProject(string Path, string Folder, string Name, IReadOnlyList<string> References);

/// <summary>The projects one analysis reads and which project owns each source file.</summary>
public sealed record AnalysisScope(IReadOnlyList<CsProject> Projects, IReadOnlyDictionary<string, string> FileProjects)
{
    /// <summary>Same projects, same key: a cached index is reused only for exactly the scope it was built for.</summary>
    public string Key => string.Join(";", Projects.Select(p => p.Path).Order(StringComparer.Ordinal));
}

/// <summary>
/// Works out which projects to read: the ones owning a changed file, everything they reference (to resolve calls) and everything that
/// references them (to find callers up to the entry points). Files outside any project form one project named after the repository root. Pure.
/// </summary>
public static partial class ProjectScope
{
    public const string RootProject = "(root)";

    [GeneratedRegex(@"<ProjectReference\s+Include\s*=\s*""([^""]+)""", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ProjectReference();

    public static bool IsSource(string path) =>
        path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
        && !path.Contains("/bin/", StringComparison.Ordinal) && !path.Contains("/obj/", StringComparison.Ordinal)
        && !path.StartsWith("bin/", StringComparison.Ordinal) && !path.StartsWith("obj/", StringComparison.Ordinal);

    public static bool IsProject(string path) => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);

    /// <summary>A test project by the usual names: "*.Tests", "*.Test", "*.Specs", "*.IntegrationTests" and the like.</summary>
    public static bool IsTestProject(string projectPath)
    {
        var last = Path.GetFileNameWithoutExtension(projectPath).Split('.')[^1];
        return last.EndsWith("Tests", StringComparison.OrdinalIgnoreCase) || last.Equals("Test", StringComparison.OrdinalIgnoreCase)
            || last.Equals("Specs", StringComparison.OrdinalIgnoreCase) || last.Equals("Testing", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A source file under a "test" or "tests" folder (for files outside any project).</summary>
    public static bool IsTestPath(string file) =>
        file.Split('/').SkipLast(1).Any(part => part.Equals("test", StringComparison.OrdinalIgnoreCase) || part.Equals("tests", StringComparison.OrdinalIgnoreCase));

    /// <summary>Parses the projects of a snapshot from their .csproj texts (paths use '/').</summary>
    public static IReadOnlyList<CsProject> Projects(IReadOnlyDictionary<string, string> csprojTexts) =>
        csprojTexts.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p =>
        {
            var folder = FolderOf(p.Key);
            var refs = ProjectReference().Matches(p.Value)
                .Select(m => Normalize(Combine(folder, m.Groups[1].Value.Replace('\\', '/'))))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var file = p.Key[(p.Key.LastIndexOf('/') + 1)..];
            return new CsProject(p.Key, folder, file[..^".csproj".Length], refs);
        }).ToArray();

    /// <summary>The project that owns <paramref name="file"/>: the deepest project folder above it, or <see cref="RootProject"/>.</summary>
    public static string OwnerOf(string file, IReadOnlyList<CsProject> projects)
    {
        CsProject? best = null;
        foreach (var project in projects)
        {
            var inside = project.Folder.Length == 0 || file.StartsWith(project.Folder + "/", StringComparison.Ordinal);
            if (inside && (best is null || project.Folder.Length > best.Folder.Length)) best = project;
        }

        return best?.Path ?? RootProject;
    }

    public static AnalysisScope Compute(IReadOnlyList<string> allFiles, IReadOnlyList<CsProject> projects, IEnumerable<string> changedFiles)
    {
        var sources = allFiles.Where(IsSource).ToArray();
        var owners = sources.ToDictionary(f => f, f => OwnerOf(f, projects), StringComparer.Ordinal);
        var seeds = changedFiles.Where(IsSource).Select(f => OwnerOf(f, projects)).ToHashSet(StringComparer.Ordinal);

        var byPath = projects.ToDictionary(p => p.Path, StringComparer.Ordinal);
        var dependents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var project in projects)
            foreach (var reference in project.References)
                (dependents.TryGetValue(reference, out var list) ? list : dependents[reference] = new List<string>()).Add(project.Path);

        var scope = new HashSet<string>(seeds, StringComparer.Ordinal);
        Walk(seeds, p => byPath.TryGetValue(p, out var project) ? project.References : Array.Empty<string>(), scope);
        Walk(seeds, p => dependents.TryGetValue(p, out var list) ? list : Array.Empty<string>(), scope);

        var included = projects.Where(p => scope.Contains(p.Path)).ToList();
        if (scope.Contains(RootProject)) included.Add(new CsProject(RootProject, "", RootProject, Array.Empty<string>()));
        var files = owners.Where(o => scope.Contains(o.Value)).ToDictionary(o => o.Key, o => o.Value, StringComparer.Ordinal);
        return new AnalysisScope(included, files);
    }

    private static void Walk(IEnumerable<string> start, Func<string, IEnumerable<string>> next, HashSet<string> into)
    {
        var queue = new Queue<string>(start);
        var seen = new HashSet<string>(start, StringComparer.Ordinal);
        while (queue.Count > 0)
        {
            foreach (var n in next(queue.Dequeue()))
            {
                if (!seen.Add(n)) continue;
                into.Add(n);
                queue.Enqueue(n);
            }
        }
    }

    private static string FolderOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? "" : path[..slash];
    }

    private static string Combine(string folder, string relative) => folder.Length == 0 ? relative : folder + "/" + relative;

    private static string Normalize(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Split('/'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == ".." && parts.Count > 0) parts.RemoveAt(parts.Count - 1);
            else if (part != "..") parts.Add(part);
        }

        return string.Join("/", parts);
    }
}
