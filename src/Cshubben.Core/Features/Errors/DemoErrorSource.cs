using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Cshubben.Core.Features.Errors;

/// <summary>
/// Made-up error data for --demo, screenshots and tests. Deterministic (the same clock gives the same data). The log lines have
/// the shape of real .NET logs (header, message, exception, stack trace) and go through the real fingerprinting and grouping,
/// but every name and id is invented.
/// </summary>
public sealed class DemoErrorSource : IErrorSource
{
    private static readonly string[] PodSuffixes = { "fp46m", "x2k9d", "q7w1z" };

    private static readonly Profile[] Profiles =
    {
        // A real spike: nine times the normal rate for the last 45 minutes, since a "deploy".
        new("binders-api", "bbc6c45f6", 2.0, 9.0, 9, new[]
        {
            new Template(Template.PermissionsNull, 10),
            new Template(Template.MissingRole, 2),
            new Template(Template.DocumentsEmpty, 3, SpikeOnly: true),
        }),

        // Rising, but still inside what is normal for it: shows the arrow without the spike label.
        new("notifications-messagefactory", "749c4bb975", 1.0, 2.2, 12, new[]
        {
            new Template(Template.EventHandlerNull, 1),
        }),

        // Noisy and steady.
        new("properties-api", "5d9f8c7b44", 3.0, 1.0, 0, new[]
        {
            new Template(Template.SqlTimeout, 1),
            new Template(Template.DeleteRefused, 1),
        }),

        // Quiet, now and then one error.
        new("activities-api", "6f7d9b8c5", 0.15, 1.0, 0, new[]
        {
            new Template(Template.CleanupFailed, 1),
        }),

        // Healthy: never an error.
        new("contracts-api", "7c8b6d5f9", 0.0, 1.0, 0, Array.Empty<Template>()),
    };

    private readonly Func<DateTimeOffset> _clock;

    public DemoErrorSource(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>A first look for the spiking demo application, so the page and the screenshots show what automatic triage gives.</summary>
    public static TriageRecord SampleTriage(DateTimeOffset now) => new(
        "demo|binders-api",
        new ErrorTriage(
            "binders-api",
            "demo",
            "Null reference in the permission lookup since the last deploy",
            "The spike began 45 minutes ago, 12 minutes after a deployment, and almost all errors are one NullReferenceException in PolicyServerRuntimeRepository.GetGroups. "
            + "The same error was not in the logs before the deployment.",
            TriageConfidence.Medium,
            "bbc6c45f6",
            "Open the deployed commit and check what changed in the permission lookup.",
            now.AddMinutes(-30),
            "haiku"));

    /// <summary>
    /// Made-up suspects for the error that arrived with binders-api's latest deployment: the change to the mapper that throws, a change next to it
    /// and a package bump that touches nothing of the stack. Ranked by the real rules. Null for any other error.
    /// </summary>
    public static SuspectReport? SuspectsFor(string app, ErrorGroup group, DateTimeOffset now)
    {
        if (app != "binders-api" || !(group.Method ?? "").Contains("DocumentListMapper", StringComparison.Ordinal)) return null;
        var deploys = DeploysFor(app, now);
        var commits = new[]
        {
            new RangeCommit(Sha("c1"), "Bump Serilog to 4.2 (#409)", "renovate", now.AddHours(-20),
                new[] { new CompareFile("Directory.Packages.props", "modified", 1, 1, "@@ -12,3 +12,3 @@\n-    <PackageVersion Include=\"Serilog\" Version=\"4.1.0\" />\n+    <PackageVersion Include=\"Serilog\" Version=\"4.2.0\" />") }, 409),
            new RangeCommit(Sha("c2"), "Document list: sort by name (#410)", "peter", now.AddHours(-6),
                new[] { new CompareFile("src/Acme.Binders.Application/Documents/DocumentSorter.cs", "modified", 6, 2, "@@ -20,4 +20,8 @@") }, 410),
            new RangeCommit(Sha("c3"), "Show empty binders in the document list (#412)", "anna", now.AddHours(-2),
                new[]
                {
                    new CompareFile("src/Acme.Binders.Application/Documents/DocumentListMapper.cs", "modified", 3, 3,
                        "@@ -39,7 +39,7 @@ public sealed class DocumentListMapper\n     public DocumentList Map(BinderDocuments documents)\n     {\n-        var first = documents.Items.FirstOrDefault();\n+        var first = documents.Items.First();\n         return new DocumentList(first?.Folder, documents.Items);\n     }"),
                    new CompareFile("src/Acme.Binders.Api/Controllers/DocumentsController.cs", "modified", 2, 0, "@@ -70,3 +70,5 @@"),
                }, 412),
        };
        var frames = ErrorFingerprints.Frames(group.Samples is { Count: > 0 } s ? s[0].Message : null);
        return new SuspectReport(deploys[0], deploys[^1], SuspectCommits.Rank(commits, frames), commits.Length, frames);
    }

    /// <summary>The marker of the demo error that already has a Linear issue (the null reference in the permission lookup).</summary>
    public static string KnownIssueMarker() =>
        ErrorIssueMarker.For("binders-api", ErrorFingerprints.Of(Render(Template.PermissionsNull, "Error", DateTimeOffset.UnixEpoch, "pod", new Random(1))).Key);

    /// <summary>A made-up request for any operation: the documents endpoint, its calls, a warning and the exception.</summary>
    public Task<OperationTrace?> LoadOperationAsync(string operationId, DateTimeOffset around, CancellationToken cancellationToken = default)
    {
        var start = around.AddMilliseconds(-1_740);
        var steps = new[]
        {
            new OperationStep(start, "request", "binders-api", "GET /api/binders/{id}/documents", 1_780, false, "500", "", "https://binders-api/api/binders/KQD8RTX2M/documents"),
            new OperationStep(start.AddMilliseconds(14), "dependency", "binders-api", "SQL: binders", 38, true, "0", "sql-prod | binders", "SELECT * FROM Permissions WHERE GroupId = ?"),
            new OperationStep(start.AddMilliseconds(60), "dependency", "binders-api", "GET /internal/properties", 1_620, true, "200", "properties-api", "GET https://properties-api/internal/properties?binder=?"),
            new OperationStep(start.AddMilliseconds(70), "request", "properties-api", "GET /internal/properties", 1_590, true, "200", "", "https://properties-api/internal/properties"),
            new OperationStep(start.AddMilliseconds(1_700), "trace", "binders-api", "Warning", null, null, "", "", "Binder KQD8RTX2M has no documents"),
            new OperationStep(start.AddMilliseconds(1_740), "exception", "binders-api", "System.InvalidOperationException", null, false, "", "", "Sequence contains no elements"),
        };
        return Task.FromResult<OperationTrace?>(new OperationTrace(operationId, steps));
    }

    /// <summary>The applications of the demo data.</summary>
    public static IReadOnlyList<string> AppNames { get; } = Profiles.Select(p => p.App).ToList();

    public bool IsDemo => true;

    public int LineLimit => GroupSampling.MaxLines;

    /// <summary>
    /// Made-up deployments of an application (newest last), so the chart markers and "started after deploy" can be seen in demos
    /// and screenshots. The spiking application got a deployment shortly before its spike began.
    /// </summary>
    public static IReadOnlyList<DeployedVersion> DeploysFor(string app, DateTimeOffset now)
    {
        var minutesAgo = app switch
        {
            "binders-api" => new[] { 1020, 52 },
            "notifications-messagefactory" => new[] { 400 },
            "properties-api" => new[] { 1300 },
            _ => Array.Empty<int>(),
        };

        var creators = new[] { "anna", "peter" };
        return minutesAgo
            .Select((m, i) => new DeployedVersion(
                "prod",
                Sha(app + "|" + i.ToString(CultureInfo.InvariantCulture)),
                "main",
                creators[i % creators.Length],
                now - TimeSpan.FromMinutes(m)))
            .ToList();
    }

    private static string Sha(string seed) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed)))[..40].ToLowerInvariant();

    public Task<ErrorsSnapshot> LoadAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock();
        var window = ErrorWindow.Default(now);
        var series = new List<ErrorSeries>();
        foreach (var profile in Profiles)
        {
            var entries = Generate(profile, window);
            if (entries.Count == 0) continue;
            var counts = new int[window.Buckets];
            foreach (var entry in entries)
            {
                var index = window.IndexOf(entry.At);
                if (index >= 0) counts[index]++;
            }

            series.Add(new ErrorSeries(profile.App, counts));
        }

        return Task.FromResult(ErrorsOverview.Build(window, series, AppNames, now));
    }

    /// <summary>A quiet week ago: the same baseline, without the spike, so the demo spike reads as "higher than a week ago".</summary>
    public Task<LastWeekLogs> LoadLastWeekAsync(ErrorWindow current, CancellationToken cancellationToken = default)
    {
        var window = WeeklyBaseline.WindowFor(current);
        var series = new List<ErrorSeries>();
        foreach (var profile in Profiles)
        {
            var counts = new int[window.Buckets];
            foreach (var entry in Generate(profile, window, spike: false))
            {
                var index = window.IndexOf(entry.At);
                if (index >= 0) counts[index]++;
            }

            series.Add(new ErrorSeries(profile.App, counts));
        }

        return Task.FromResult(new LastWeekLogs(series, true));
    }

    /// <summary>Made-up timings for two applications: a query that is run in a loop and a slow report query.</summary>
    public Task<PerformanceReport> LoadPerformanceAsync(string app, CancellationToken cancellationToken = default)
    {
        PerformanceReport report = app switch
        {
            "binders-api" => new PerformanceReport(
                true,
                new[]
                {
                    new SlowCall("SQL", "sql-prod | binders", "SELECT * FROM Permissions WHERE GroupId = ?", 48_210, 4, 38, 311_000, 3_120),
                    new SlowCall("SQL", "sql-prod | binders", "SELECT b.Id, b.Name FROM Binders b JOIN BinderGroups g ON g.BinderId = b.Id WHERE g.OrganizationId = ? ORDER BY b.Name", 2_940, 220, 1_850, 905_000, 2_910),
                },
                new[]
                {
                    new SlowRequest("GET /api/binders/{id}/documents", 1_780, 310, 2_400, 3_120_000),
                    new SlowRequest("POST /api/binders/search", 640, 520, 1_300, 540_000),
                },
                new[]
                {
                    new RepeatedCall("GET /api/binders/{id}/documents", "SQL", "sql-prod | binders", "SELECT * FROM Permissions WHERE GroupId = ?", 3_050, 15.8, 212, 63),
                },
                Array.Empty<string>(),
                new[]
                {
                    new SlowRegression("endpoint", "", "", "GET /api/binders/{id}/documents", 1_780, 1_690, 1_310, 640, 2_400, 1_100, 1_192_600),
                    new SlowRegression("call", "HTTP", "properties-api", "GET https://properties-api/internal/properties?binder=?", 1_760, 1_700, 1_150, 420, 1_900, 610, 1_284_800),
                }),
            "properties-api" => new PerformanceReport(
                true,
                new[] { new SlowCall("HTTP", "binders-api", "GET https://binders-api/internal/groups/?", 1_220, 140, 960, 280_000, 1_190) },
                Array.Empty<SlowRequest>(),
                Array.Empty<RepeatedCall>(),
                Array.Empty<string>()),
            _ => new PerformanceReport(true, Array.Empty<SlowCall>(), Array.Empty<SlowRequest>(), Array.Empty<RepeatedCall>(), Array.Empty<string>()),
        };
        return Task.FromResult(report);
    }

    public Task<IReadOnlyList<ErrorGroup>> LoadGroupsAsync(string app, CancellationToken cancellationToken = default)
    {
        var window = ErrorWindow.Default(_clock());
        var profile = Profiles.FirstOrDefault(p => string.Equals(p.App, app, StringComparison.OrdinalIgnoreCase));
        IReadOnlyList<ErrorGroup> groups = profile is null
            ? Array.Empty<ErrorGroup>()
            : ErrorGrouping.Group(Generate(profile, window), window).Select(g => g with { History = HistoryOf(profile, g, window) }).ToList();
        return Task.FromResult(groups);
    }

    /// <summary>
    /// A made-up 14 day history: the error that arrived with the spike's deployment is new, the riser's error is back after a quiet week,
    /// the rest have been there for days.
    /// </summary>
    private static GroupHistory HistoryOf(Profile profile, ErrorGroup group, ErrorWindow window)
    {
        if ((group.Method ?? "").Contains("DocumentListMapper", StringComparison.Ordinal)) return new GroupHistory(14, null, null);
        if (profile.App == "notifications-messagefactory") return new GroupHistory(14, window.Start.AddDays(-12), window.Start.AddDays(-6));
        return new GroupHistory(14, window.Start.AddDays(-13), window.Start.AddMinutes(-7));
    }

    private static List<LogEntry> Generate(Profile profile, ErrorWindow window, bool spike = true)
    {
        var entries = new List<LogEntry>();
        if (profile.Baseline <= 0 || profile.Templates.Length == 0) return entries;

        var random = new Random(profile.App.Aggregate(17, (h, c) => unchecked(h * 31 + c)));
        var totalWeight = profile.Templates.Sum(t => t.Weight);
        var steady = profile.Templates.Where(t => !t.SpikeOnly).ToArray();
        var steadyWeight = steady.Sum(t => t.Weight);
        var stepSeconds = (int)window.Step.TotalSeconds;

        for (var bucket = 0; bucket < window.Buckets; bucket++)
        {
            var inSpike = spike && bucket >= window.Buckets - profile.SpikeBuckets;
            var rate = profile.Baseline * (inSpike ? profile.SpikeFactor : 1.0);
            var count = Math.Max(0, (int)Math.Round(rate + (random.NextDouble() - 0.5) * 2 * Math.Sqrt(Math.Max(rate, 0.25))));
            var templates = inSpike ? profile.Templates : steady;
            var weight = inSpike ? totalWeight : steadyWeight;
            for (var i = 0; i < count; i++)
            {
                var at = window.Start + TimeSpan.FromTicks(window.Step.Ticks * bucket) + TimeSpan.FromSeconds(random.Next(0, stepSeconds));
                var template = Pick(templates, weight, random);
                var pod = profile.App + "-" + profile.PodHash + "-" + PodSuffixes[random.Next(PodSuffixes.Length)];
                var level = template.Kind == Template.MissingRole ? "Warning" : "Error";
                var operation = Sha(profile.App + "|" + bucket.ToString(CultureInfo.InvariantCulture) + "|" + i.ToString(CultureInfo.InvariantCulture))[..32];
                entries.Add(new LogEntry(at, profile.App, pod, level, Render(template.Kind, level, at, pod, random), operation));
            }
        }

        return entries.OrderBy(e => e.At).ToList();
    }

    private static Template Pick(Template[] templates, int totalWeight, Random random)
    {
        var roll = random.Next(totalWeight);
        foreach (var template in templates)
        {
            if (roll < template.Weight) return template;
            roll -= template.Weight;
        }

        return templates[^1];
    }

    private static string Render(string kind, string level, DateTimeOffset at, string pod, Random random)
    {
        var stamp = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
        var trace = random.NextInt64().ToString("x16", CultureInfo.InvariantCulture);

        string Header(string logger) => "[" + stamp + " " + level + "] " + pod + " - " + logger + " - " + trace;

        switch (kind)
        {
            case Template.PermissionsNull:
            {
                var resource = Code(random);
                var tenant = "tenant-" + random.Next(1, 40).ToString(CultureInfo.InvariantCulture);
                return string.Join("\n",
                    Header("Acme.BuildingBlocks.Core.Authorization.Runtime.TenantBasedRuntimeService"),
                    "Could not get the user's permissions on resource: 'Id: \"" + resource + "\", name: \"Binder_" + resource
                    + "\"'. Could not get permissions for policyPath: '\"Core, Binders\"' and tenantPath: '\"" + tenant + ", " + tenant
                    + "_Binders, " + tenant + "_Binders_Binder_" + resource + "\"'",
                    "System.NullReferenceException: Object reference not set to an instance of an object.",
                    "   at Acme.BuildingBlocks.Infrastructure.Authorization.PolicyServer.PolicyServerRuntimeRepository.GetGroups(IEnumerable`1 tenantPath) in /_/src/Acme.BuildingBlocks.Infrastructure.Authorization/PolicyServer/PolicyServerRuntimeRepository.cs:line 154",
                    "   at Acme.BuildingBlocks.Infrastructure.Authorization.PolicyServer.PolicyServerRuntimeRepository.GetPermissions(IEnumerable`1 policyPath, IEnumerable`1 tenantPath, Boolean includeChildPolicies) in /_/src/Acme.BuildingBlocks.Infrastructure.Authorization/PolicyServer/PolicyServerRuntimeRepository.cs:line 61",
                    "   at Acme.BuildingBlocks.Core.Authorization.Runtime.TenantBasedRuntimeService`4.GetPermissionsToResource(TResource resource, Boolean includePermissionsFromAnyDomain) in /_/src/Acme.BuildingBlocks.Core/Authorization/Runtime/TenantBasedRuntimeService.cs:line 109");
            }

            case Template.MissingRole:
                return string.Join("\n",
                    Header("Acme.BuildingBlocks.Api.Authorization.Handlers.MachineToMachineAuthorizationHandler"),
                    "User with clientId '\"" + Guid(random) + "\"' does not have backend_role '\"binders_get_participants\"' required to fulfill machine requirement.");

            case Template.EventHandlerNull:
                return string.Join("\n",
                    Header("Acme.Notifications.MessageFactory.Services.AzureListener"),
                    "Failed to handle the event.",
                    "System.ArgumentNullException: Value cannot be null. (Parameter 'source')",
                    "   at System.ThrowHelper.ThrowArgumentNullException(ExceptionArgument argument)",
                    "   at System.Linq.Enumerable.TryGetFirst[TSource](IEnumerable`1 source, Func`2 predicate, Boolean& found)",
                    "   at Acme.Notifications.MessageFactory.Services.Handlers.Inspections.InspectorChangedEventHandler.ExtractNotificationDataFromEvent(InspectorChangedEvent ev) in /src/Notifications.MessageFactory/Services/Handlers/Inspections/InspectorChangedEventHandler.cs:line 107",
                    "   at Acme.Notifications.MessageFactory.Services.Handlers.Inspections.InspectorChangedEventHandler.Process(EventEnvelope eventEnvelope, String handledEvent) in /src/Notifications.MessageFactory/Services/Handlers/Inspections/InspectorChangedEventHandler.cs:line 58");

            case Template.DocumentsEmpty:
                return string.Join("\n",
                    Header("Acme.Binders.Api.Controllers.DocumentsController"),
                    "Listing the documents of binder " + Code(random) + " failed.",
                    "System.InvalidOperationException: Sequence contains no elements",
                    "   at System.Linq.ThrowHelper.ThrowNoElementsException()",
                    "   at System.Linq.Enumerable.First[TSource](IEnumerable`1 source)",
                    "   at Acme.Binders.Application.Documents.DocumentListMapper.Map(BinderDocuments documents) in /_/src/Acme.Binders.Application/Documents/DocumentListMapper.cs:line 42",
                    "   at Acme.Binders.Api.Controllers.DocumentsController.List(String binderId) in /_/src/Acme.Binders.Api/Controllers/DocumentsController.cs:line 77");

            case Template.DeleteRefused:
            {
                var id = Guid(random);
                return string.Join("\n",
                    Header("Acme.Properties.Components.Consumers.DeletePropertyConsumer"),
                    "Can not delete property with id: [" + id + "], as it is connected to resources",
                    "Acme.BuildingBlocks.Core.Exceptions.DomainRuleException: Can not delete property with id: [" + id + "], as it is connected to resources",
                    "   at Acme.Properties.Core.Services.PropertyService.HasBlockingReferences(Guid id) in /_/src/Acme.Properties.Core/Services/PropertyService.cs:line 638",
                    "   at Acme.Properties.Core.Services.PropertyService.Delete(Guid id) in /_/src/Acme.Properties.Core/Services/PropertyService.cs:line 238");
            }

            case Template.SqlTimeout:
                return string.Join("\n",
                    Header("Acme.Properties.Api.Services.ImportService"),
                    "Import of property " + random.Next(1000, 9999).ToString(CultureInfo.InvariantCulture) + " timed out.",
                    "System.TimeoutException: The operation has timed out.",
                    "   at Acme.Properties.Infrastructure.Sql.PropertyRepository.LoadAsync(Guid id) in /_/src/Acme.Properties.Infrastructure/Sql/PropertyRepository.cs:line 88");

            default:
                return string.Join("\n",
                    Header("Acme.Activities.Api.Jobs.CleanupJob"),
                    "Cleanup of " + random.Next(2, 90).ToString(CultureInfo.InvariantCulture) + " expired items failed, retrying in 5 minutes.");
        }
    }

    private static string Code(Random random)
    {
        const string letters = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string digits = "0123456789";
        var chars = new char[9];
        for (var i = 0; i < chars.Length; i++) chars[i] = i % 3 == 2 ? digits[random.Next(digits.Length)] : letters[random.Next(letters.Length)];
        return new string(chars);
    }

    private static string Guid(Random random)
    {
        var bytes = new byte[16];
        random.NextBytes(bytes);
        return new System.Guid(bytes).ToString();
    }

    private sealed record Profile(string App, string PodHash, double Baseline, double SpikeFactor, int SpikeBuckets, Template[] Templates);

    private sealed record Template(string Kind, int Weight, bool SpikeOnly = false)
    {
        public const string DocumentsEmpty = "documents-empty";
        public const string DeleteRefused = "delete-refused";
        public const string PermissionsNull = "permissions-null";
        public const string MissingRole = "missing-role";
        public const string EventHandlerNull = "event-handler-null";
        public const string SqlTimeout = "sql-timeout";
        public const string CleanupFailed = "cleanup-failed";
    }
}
