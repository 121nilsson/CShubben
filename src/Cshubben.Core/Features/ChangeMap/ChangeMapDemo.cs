namespace Cshubben.Core.Features.ChangeMap;

/// <summary>
/// A fixed change map for demo mode and screenshots: a redirected call, a changed interface, a new and a dropped dependency, and a new
/// options type nothing in the map calls.
/// </summary>
public static class ChangeMapDemo
{
    private const string Api = "src/Binders.Api/Binders.Api.csproj";
    private const string App = "src/Binders.Application/Binders.Application.csproj";
    private const string Infra = "src/Binders.Infrastructure/Binders.Infrastructure.csproj";

    private static Declaration D(string id, DeclarationKind kind, string name, string container, string project, string signature, string file, int line, EntryPoint? entry = null) =>
        new(project + "|M:" + id, kind, name, container, project, signature, "public", file, new LineSpan(line, line + 12), entry);

    private static readonly Dictionary<(Side, string), (int First, string[] Lines)> Sources = new()
    {
        [(Side.Head, "src/Binders.Api/BindersController.cs")] = (40, new[]
        {
            "    [HttpPut(\"{id}\")]",
            "    public async Task<IActionResult> Update(Guid id, UpdateBinderRequest request)",
            "    {",
            "        if (!ModelState.IsValid) return ValidationProblem();",
            "        var changes = request.ToChanges();",
            "",
            "",
            "        await _binders.UpdateAsync(id, changes);",
            "        return NoContent();",
            "    }",
        }),
        [(Side.Head, "src/Binders.Api/Consumers/BinderRenamedConsumer.cs")] = (17, new[]
        {
            "    public async Task Consume(ConsumeContext<BinderRenamed> context)",
            "    {",
            "        var message = context.Message;",
            "",
            "",
            "        await _binders.UpdateAsync(message.BinderId, BinderChanges.Rename(message.Name));",
            "    }",
        }),
        [(Side.Head, "src/Binders.Application/IBinderService.cs")] = (10, new[]
        {
            "public interface IBinderService",
            "{",
            "    Task UpdateAsync(Guid id, BinderChanges changes);",
            "}",
        }),
        [(Side.Base, "src/Binders.Application/BinderService.cs")] = (56, new[]
        {
            "",
            "    public async Task UpdateAsync(Guid id, string name)",
            "    {",
            "        var binder = await _repository.GetAsync(id);",
            "        binder.Rename(name);",
            "",
            "",
            "        await _repository.SaveAsync(binder);",
            "        _legacyAudit.Write($\"Binder {id} renamed\");",
            "    }",
        }),
        [(Side.Head, "src/Binders.Application/BinderService.cs")] = (56, new[]
        {
            "",
            "    public async Task UpdateAsync(Guid id, BinderChanges changes)",
            "    {",
            "        var binder = await _repository.GetAsync(id);",
            "        changes.ApplyTo(binder);",
            "",
            "",
            "",
            "        await _repository.SaveAsync(binder);",
            "        await _audit.PublishChangedAsync(binder);",
            "    }",
        }),
        [(Side.Head, "src/Binders.Infrastructure/AuditPublisher.cs")] = (20, new[]
        {
            "",
            "    public Task PublishChangedAsync(Binder binder) =>",
            "        _bus.Publish(new BinderChanged(binder.Id, binder.Version));",
        }),
    };

    /// <summary>The demo's source text of a file on one side, or null when the demo has none.</summary>
    public static string? SourceText(Side side, string file)
    {
        if (!Sources.TryGetValue((side, file), out var source) && !Sources.TryGetValue((side == Side.Base ? Side.Head : Side.Base, file), out source)) return null;
        return string.Join("\n", Enumerable.Repeat("", source.First - 1).Concat(source.Lines));
    }

    public static ChangeMap Map()
    {
        var endpoint = D("Binders.Api.BindersController.Update(System.Guid,Binders.Api.UpdateBinderRequest)", DeclarationKind.Method, "Update", "Binders.Api.BindersController", Api,
            "void BindersController.Update(Guid id, UpdateBinderRequest request)", "src/Binders.Api/BindersController.cs", 41, new EntryPoint(EntryKind.HttpEndpoint, "PUT", "/api/binders/{id}"));
        var consumer = D("Binders.Api.BinderRenamedConsumer.Consume(BinderRenamed)", DeclarationKind.Method, "Consume", "Binders.Api.BinderRenamedConsumer", Api,
            "Task BinderRenamedConsumer.Consume(ConsumeContext<BinderRenamed> context)", "src/Binders.Api/Consumers/BinderRenamedConsumer.cs", 17, new EntryPoint(EntryKind.MessageConsumer, "", "BinderRenamed"));
        var contractBase = D("Binders.Application.IBinderService.UpdateAsync(System.Guid,System.String)", DeclarationKind.Method, "UpdateAsync", "Binders.Application.IBinderService", App,
            "Task IBinderService.UpdateAsync(Guid id, string name)", "src/Binders.Application/IBinderService.cs", 12);
        var contractHead = contractBase with
        {
            Id = App + "|M:Binders.Application.IBinderService.UpdateAsync(System.Guid,Binders.Application.BinderChanges)",
            Signature = "Task IBinderService.UpdateAsync(Guid id, BinderChanges changes)",
        };
        var serviceBase = D("Binders.Application.BinderService.UpdateAsync(System.Guid,System.String)", DeclarationKind.Method, "UpdateAsync", "Binders.Application.BinderService", App,
            "Task BinderService.UpdateAsync(Guid id, string name)", "src/Binders.Application/BinderService.cs", 57);
        var serviceHead = serviceBase with
        {
            Id = App + "|M:Binders.Application.BinderService.UpdateAsync(System.Guid,Binders.Application.BinderChanges)",
            Signature = "Task BinderService.UpdateAsync(Guid id, BinderChanges changes)",
        };
        var repository = D("Binders.Infrastructure.BinderRepository.SaveAsync(Binders.Domain.Binder)", DeclarationKind.Method, "SaveAsync", "Binders.Infrastructure.BinderRepository", Infra,
            "Task BinderRepository.SaveAsync(Binder binder)", "src/Binders.Infrastructure/BinderRepository.cs", 33);
        var legacy = D("Binders.Infrastructure.LegacyAudit.Write(System.String)", DeclarationKind.Method, "Write", "Binders.Infrastructure.LegacyAudit", Infra,
            "void LegacyAudit.Write(string message)", "src/Binders.Infrastructure/LegacyAudit.cs", 9);
        var publisher = D("Binders.Infrastructure.AuditPublisher.PublishChangedAsync(Binders.Domain.Binder)", DeclarationKind.Method, "PublishChangedAsync", "Binders.Infrastructure.AuditPublisher", Infra,
            "Task AuditPublisher.PublishChangedAsync(Binder binder)", "src/Binders.Infrastructure/AuditPublisher.cs", 21);

        // A new type and its properties: part of the change, but no call in the map touches them.
        const string optionsFile = "src/Binders.Infrastructure/AuditOptions.cs";
        var options = new Declaration(Infra + "|T:Binders.Infrastructure.AuditOptions", DeclarationKind.Class, "AuditOptions", "Binders.Infrastructure", Infra,
            "class AuditOptions", "public", optionsFile, new LineSpan(5, 12), null);
        var topic = D("Binders.Infrastructure.AuditOptions.Topic", DeclarationKind.Property, "Topic", "Binders.Infrastructure.AuditOptions", Infra,
            "string AuditOptions.Topic", optionsFile, 7);
        var retries = D("Binders.Infrastructure.AuditOptions.MaxPublishRetries", DeclarationKind.Property, "MaxPublishRetries", "Binders.Infrastructure.AuditOptions", Infra,
            "int AuditOptions.MaxPublishRetries", optionsFile, 9);

        var nodes = new[]
        {
            new FlowNode(endpoint.Id, endpoint, endpoint, ChangeKind.Modified, false, 2, 1),
            new FlowNode(consumer.Id, consumer, consumer, ChangeKind.Unchanged, false),
            new FlowNode(contractHead.Id, contractBase, contractHead, ChangeKind.Modified, true, 1, 1),
            new FlowNode(serviceHead.Id, serviceBase, serviceHead, ChangeKind.Modified, true, 4, 3),
            new FlowNode(repository.Id, repository, repository, ChangeKind.Unchanged, false),
            new FlowNode(legacy.Id, legacy, legacy, ChangeKind.Unchanged, false),
            new FlowNode(publisher.Id, null, publisher, ChangeKind.Added, false, 3),
            new FlowNode(options.Id, null, options, ChangeKind.Added, false, 8),
            new FlowNode(topic.Id, null, topic, ChangeKind.Added, false, 1),
            new FlowNode(retries.Id, null, retries, ChangeKind.Added, false, 1),
        };

        static CodeLocation B(string file, int line) => new(Side.Base, file, line);
        static CodeLocation H(string file, int line) => new(Side.Head, file, line);
        var controllerFile = endpoint.File;
        var serviceFile = serviceHead.File;
        var edges = new[]
        {
            new FlowEdge(endpoint.Id, contractHead.Id, ReferenceKind.Calls, Dispatch.Interface, ChangeKind.Unchanged, B(controllerFile, 47), H(controllerFile, 47)),
            new FlowEdge(consumer.Id, contractHead.Id, ReferenceKind.Calls, Dispatch.Interface, ChangeKind.Unchanged, B(consumer.File, 22), H(consumer.File, 22)),
            new FlowEdge(contractHead.Id, serviceHead.Id, ReferenceKind.ImplementedBy, Dispatch.Interface, ChangeKind.Unchanged, B(serviceFile, 57), H(serviceFile, 57)),
            new FlowEdge(serviceHead.Id, repository.Id, ReferenceKind.Calls, Dispatch.Direct, ChangeKind.Unchanged, B(serviceFile, 63), H(serviceFile, 64)),
            new FlowEdge(serviceHead.Id, legacy.Id, ReferenceKind.Calls, Dispatch.Direct, ChangeKind.Removed, B(serviceFile, 64), null),
            new FlowEdge(serviceHead.Id, publisher.Id, ReferenceKind.Calls, Dispatch.Direct, ChangeKind.Added, null, H(serviceFile, 65)),
        };

        var coverage = new AnalysisCoverage(new[] { "Binders.Api", "Binders.Application", "Binders.Infrastructure" }, 412, new[] { "web/src/api/binders.ts" }, 3, Array.Empty<string>());
        return new ChangeMap(
            new ChangeRange("4e1c2a9b7d3f5a6c8e0b1d2f3a4b5c6d7e8f9a0b", "9f8e7d6c5b4a39281706f5e4d3c2b1a098f7e6d5", ChangeRangeKind.MergeBase),
            nodes, edges, new Dictionary<string, int> { [contractHead.Id] = 2 }, coverage);
    }
}
