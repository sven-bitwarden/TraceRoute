using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TraceRoute.Analysis;

namespace TraceRoute.Endpoints;

/// <param name="Host">The project that declares the controller, e.g. "Api" or "Identity".</param>
public sealed record Route(string Verb, string Template, string Host)
{
    public override string ToString() => $"{Verb} {Template}";
}

/// <summary>
/// ASP.NET Core MVC controller conventions, matched by name rather than by symbol identity so it keeps working
/// when the MVC assemblies don't resolve (unrestored projects, test fixtures with stub attributes).
/// </summary>
public static class Controllers
{
    static readonly HashSet<string> HttpVerbs = ["HttpGet", "HttpPost", "HttpPut", "HttpDelete", "HttpPatch", "HttpHead", "HttpOptions"];

    public static bool IsAction(ISymbol symbol) =>
        symbol is IMethodSymbol { MethodKind: MethodKind.Ordinary, DeclaredAccessibility: Accessibility.Public, IsStatic: false, IsAbstract: false } method
        && !Symbols.Contracts(method).Prepend(method).Any(m => Has(m, "NonAction")) // MVC reads it off overridden methods too (Controller.OnActionExecuting)
        && IsControllerLike(method.ContainingType);

    /// <summary>A controller or an abstract base whose public methods become actions on derived controllers.</summary>
    public static bool IsControllerLike(INamedTypeSymbol type) =>
        type is { TypeKind: TypeKind.Class, IsStatic: false }
        && !Has(type, "NonController")
        && Symbols.SelfAndBases(type).Any(t => t.Name.EndsWith("Controller", StringComparison.Ordinal) || t.Name == "ControllerBase" || Has(t, "ApiController") || Has(t, "Controller"));

    /// <summary>Concrete controllers that expose <paramref name="action"/>: its own type and any non-abstract subclasses.</summary>
    public static async Task<IReadOnlyList<INamedTypeSymbol>> ExposingControllersAsync(IMethodSymbol action, Solution solution, CancellationToken ct)
    {
        return [.. (await Symbols.SelfAndDerivedAsync(action.ContainingType, solution, ct)).Where(t => !t.IsAbstract && t.DeclaredAccessibility == Accessibility.Public)];
    }

    /// <summary>The actions a controller-like type and all its subclasses declare: what a change to its declaration affects.</summary>
    public static async Task<IReadOnlyList<IMethodSymbol>> DeclaredActionsAsync(INamedTypeSymbol type, Solution solution, CancellationToken ct)
    {
        return [.. (await Symbols.SelfAndDerivedAsync(type, solution, ct)).SelectMany(t => t.GetMembers()).Where(IsAction).Cast<IMethodSymbol>()];
    }

    /// <summary>
    /// The actions an instance of a controller-like type can run: those it inherits from the solution's bases, and those
    /// it and its subclasses declare. ASP.NET's own bases have none (MVC skips <c>Controller.Dispose</c>).
    /// </summary>
    public static async Task<IReadOnlyList<IMethodSymbol>> ActionsOnAsync(INamedTypeSymbol type, Solution solution, CancellationToken ct) =>
    [
        .. Symbols.SelfAndBases(type).Skip(1).Where(t => t.Locations.Any(l => l.IsInSource)).SelectMany(t => t.GetMembers()).Where(IsAction).Cast<IMethodSymbol>(),
        .. await DeclaredActionsAsync(type, solution, ct),
    ];

    /// <summary>Every route the solution's controllers serve (those of <paramref name="hosts"/>, when given): the whole suite a selection is part of.</summary>
    public static async Task<IReadOnlyList<Route>> AllAsync(Solution solution, IReadOnlySet<string>? hosts, CancellationToken ct)
    {
        var routes = new List<Route>();
        foreach (var project in solution.Projects.Where(p => hosts is null || hosts.Contains(p.Name)))
        {
            var compilation = (await project.GetCompilationAsync(ct))!;
            foreach (var controller in compilation.GetSymbolsWithName(_ => true, SymbolFilter.Type, ct).OfType<INamedTypeSymbol>()
                         .Where(t => !t.IsAbstract && t.DeclaredAccessibility == Accessibility.Public && IsControllerLike(t)))
            {
                routes.AddRange(Symbols.SelfAndBases(controller).Where(t => t.Locations.Any(l => l.IsInSource))
                    .SelectMany(t => t.GetMembers()).Where(IsAction)
                    .SelectMany(action => RoutesFor(controller, (IMethodSymbol)action, project.Name)));
            }
        }
        return [.. routes.Distinct().OrderBy(r => r.Host, StringComparer.Ordinal).ThenBy(r => r.Template, StringComparer.Ordinal).ThenBy(r => r.Verb, StringComparer.Ordinal)];
    }

    public static IEnumerable<Route> RoutesFor(INamedTypeSymbol controller, IMethodSymbol action, string host)
    {
        var controllerTemplates = Symbols.SelfAndBases(controller)
            .Select(t => Attributes(t, "Route").Select(Template).ToList())
            .FirstOrDefault(templates => templates.Count > 0);

        var verbs = new List<(string Verb, string? Template)>();
        var actionTemplates = new List<string?>();
        foreach (var attribute in action.GetAttributes())
        {
            var name = Name(attribute);
            if (HttpVerbs.Contains(name))
            {
                verbs.Add((name[4..].ToUpperInvariant(), Template(attribute)));
            }
            else if (name == "Route")
            {
                actionTemplates.Add(Template(attribute));
            }
        }

        // [HttpX] without a template only constrains the verb of the [Route] templates (or the controller's).
        var bareVerbs = verbs.Where(v => v.Template is null).Select(v => v.Verb).DefaultIfEmpty("ANY").ToList();
        var actionRoutes = verbs.Where(v => v.Template is not null)
            .Concat(actionTemplates.SelectMany(template => bareVerbs.Select(verb => (verb, template))))
            .ToList();

        if (actionRoutes.Count == 0)
        {
            if (controllerTemplates is null)
            {
                // No route template anywhere: conventional "{controller}/{action}", constrained by any bare verbs.
                foreach (var verb in bareVerbs)
                {
                    yield return new Route(verb, Expand("[controller]/[action]", controller, action), host);
                }
                yield break;
            }
            actionRoutes = [.. bareVerbs.Select(verb => (verb, (string?)null))];
        }

        foreach (var controllerTemplate in controllerTemplates ?? [null])
        {
            foreach (var (verb, template) in actionRoutes)
            {
                yield return new Route(verb, Expand(Combine(controllerTemplate, template), controller, action), host);
            }
        }
    }

    static string Combine(string? controllerTemplate, string? actionTemplate)
    {
        if (actionTemplate is not null && (actionTemplate.StartsWith('/') || actionTemplate.StartsWith("~/", StringComparison.Ordinal)))
        {
            return actionTemplate.TrimStart('~', '/');
        }
        return string.Join('/', new[] { controllerTemplate, actionTemplate }.Where(t => !string.IsNullOrEmpty(t)).Select(t => t!.Trim('/')));
    }

    static string Expand(string template, INamedTypeSymbol controller, IMethodSymbol action)
    {
        var controllerName = Symbols.WithoutSuffix(controller.Name, "Controller");
        var actionName = Attributes(action, "ActionName").Select(Template).FirstOrDefault()
            ?? Symbols.WithoutSuffix(action.Name, "Async");
        var area = Symbols.SelfAndBases(controller).SelectMany(t => Attributes(t, "Area")).Select(Template).FirstOrDefault() ?? "";

        return "/" + template
            .Replace("[controller]", controllerName, StringComparison.OrdinalIgnoreCase)
            .Replace("[action]", actionName, StringComparison.OrdinalIgnoreCase)
            .Replace("[area]", area, StringComparison.OrdinalIgnoreCase);
    }

    static bool Has(ISymbol symbol, string name) => Attributes(symbol, name).Any();

    static IEnumerable<AttributeData> Attributes(ISymbol symbol, string name) => symbol.GetAttributes().Where(a => Name(a) == name);

    /// <summary>"HttpPost" for HttpPost, HttpPostAttribute, and unresolved Mvc.HttpPost alike.</summary>
    static string Name(AttributeData attribute) => Symbols.WithoutSuffix(attribute.AttributeClass?.Name ?? "", "Attribute");

    /// <summary>The attribute's first positional string argument, read from syntax when the attribute type didn't bind.</summary>
    static string? Template(AttributeData attribute)
    {
        if (attribute.ConstructorArguments is [{ Value: string value }, ..])
        {
            return value;
        }
        return attribute.ApplicationSyntaxReference?.GetSyntax() is AttributeSyntax { ArgumentList: { } args }
               && args.Arguments.FirstOrDefault(a => a.NameEquals is null && a.NameColon is null)?.Expression is LiteralExpressionSyntax literal
               && literal.IsKind(SyntaxKind.StringLiteralExpression)
            ? literal.Token.ValueText
            : null;
    }
}
