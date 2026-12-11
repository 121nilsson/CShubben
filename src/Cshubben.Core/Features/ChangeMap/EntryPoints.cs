using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cshubben.Core.Features.ChangeMap;

/// <summary>
/// Recognises ways into the code by their syntax, so it works without the ASP.NET Core or MassTransit assemblies: controller actions with
/// [Http*] attributes (routes combined with the controller's [Route], "[controller]" and "[action]" filled in) and IConsumer&lt;T&gt;.Consume.
/// </summary>
public static class EntryPoints
{
    private static readonly string[] Verbs = { "Get", "Post", "Put", "Delete", "Patch", "Head", "Options" };

    public static EntryPoint? Detect(SyntaxNode node)
    {
        if (node is not MethodDeclarationSyntax method || method.Parent is not TypeDeclarationSyntax type) return null;
        return Http(method, type) ?? Consumer(method, type);
    }

    private static EntryPoint? Http(MethodDeclarationSyntax method, TypeDeclarationSyntax type)
    {
        if (!method.Modifiers.Any(SyntaxKind.PublicKeyword) || !IsController(type)) return null;
        foreach (var attribute in method.AttributeLists.SelectMany(l => l.Attributes))
        {
            var name = AttributeName(attribute);
            if (!name.StartsWith("Http", StringComparison.Ordinal)) continue;
            var verb = Verbs.FirstOrDefault(v => name == "Http" + v);
            if (verb is null) continue;
            var template = FirstString(attribute) ?? RouteOf(method.AttributeLists) ?? "";
            var route = Combine(RouteOf(type.AttributeLists), template, type.Identifier.ValueText, method.Identifier.ValueText);
            return new EntryPoint(EntryKind.HttpEndpoint, verb.ToUpperInvariant(), route);
        }

        return null;
    }

    private static EntryPoint? Consumer(MethodDeclarationSyntax method, TypeDeclarationSyntax type)
    {
        if (method.Identifier.ValueText != "Consume" || type.BaseList is null) return null;
        foreach (var baseType in type.BaseList.Types)
        {
            if (baseType.Type is GenericNameSyntax { Identifier.ValueText: "IConsumer" } generic && generic.TypeArgumentList.Arguments.Count == 1)
                return new EntryPoint(EntryKind.MessageConsumer, "", generic.TypeArgumentList.Arguments[0].ToString());
            if (baseType.Type is QualifiedNameSyntax { Right: GenericNameSyntax { Identifier.ValueText: "IConsumer" } qualified } && qualified.TypeArgumentList.Arguments.Count == 1)
                return new EntryPoint(EntryKind.MessageConsumer, "", qualified.TypeArgumentList.Arguments[0].ToString());
        }

        return null;
    }

    private static bool IsController(TypeDeclarationSyntax type) =>
        type.Identifier.ValueText.EndsWith("Controller", StringComparison.Ordinal)
        || type.AttributeLists.SelectMany(l => l.Attributes).Any(a => AttributeName(a) == "ApiController")
        || type.BaseList?.Types.Any(t => t.Type.ToString() is "Controller" or "ControllerBase") == true;

    private static string AttributeName(AttributeSyntax attribute)
    {
        var name = attribute.Name switch
        {
            QualifiedNameSyntax q => q.Right.Identifier.ValueText,
            SimpleNameSyntax s => s.Identifier.ValueText,
            _ => attribute.Name.ToString(),
        };
        return name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^"Attribute".Length] : name;
    }

    private static string? RouteOf(SyntaxList<AttributeListSyntax> lists) =>
        lists.SelectMany(l => l.Attributes).Where(a => AttributeName(a) == "Route").Select(FirstString).FirstOrDefault(s => s is not null);

    private static string? FirstString(AttributeSyntax attribute) =>
        attribute.ArgumentList?.Arguments
            .Where(a => a.NameEquals is null)
            .Select(a => a.Expression)
            .OfType<LiteralExpressionSyntax>()
            .Where(l => l.IsKind(SyntaxKind.StringLiteralExpression))
            .Select(l => l.Token.ValueText)
            .FirstOrDefault();

    /// <summary>Joins a controller route and an action template the way ASP.NET Core attribute routing does.</summary>
    public static string Combine(string? controllerRoute, string template, string controllerName, string actionName)
    {
        string route;
        if (template.StartsWith('/') || template.StartsWith("~/", StringComparison.Ordinal)) route = template.TrimStart('~');
        else if (string.IsNullOrEmpty(controllerRoute)) route = "/" + template;
        else route = "/" + controllerRoute.Trim('/') + (template.Length > 0 ? "/" + template : "");

        var controller = controllerName.EndsWith("Controller", StringComparison.Ordinal) ? controllerName[..^"Controller".Length] : controllerName;
        route = route.Replace("[controller]", controller, StringComparison.OrdinalIgnoreCase).Replace("[action]", actionName, StringComparison.OrdinalIgnoreCase);
        while (route.Contains("//", StringComparison.Ordinal)) route = route.Replace("//", "/", StringComparison.Ordinal);
        return route.Length > 1 ? route.TrimEnd('/') : route;
    }
}
