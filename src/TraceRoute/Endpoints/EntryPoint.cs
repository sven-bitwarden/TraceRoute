using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TraceRoute.Analysis;

namespace TraceRoute.Endpoints;

/// <summary>
/// Entry points that aren't controller actions: the walk reports them, rather than running out of callers silently.
/// Matched by name, like <see cref="Controllers"/>, so unresolved framework types still work. Only the members the
/// framework calls count (a job's <c>Execute</c>, not its helpers), so helpers are traced on to their callers.
/// </summary>
public static class EntryPoint
{
    /// <summary>The kind of an entry point that affects every request to its host.</summary>
    public const string Startup = "startup";

    static readonly HashSet<string> MapVerbs = ["MapGet", "MapPost", "MapPut", "MapDelete", "MapPatch", "MapMethods", "MapGroup"];

    /// <returns>
    /// "minimal API", "middleware", "Quartz job", "hosted service", "IdentityServer", "SignalR hub", "startup" or
    /// "Swagger document"; null for anything else.
    /// </returns>
    public static string? Kind(ISymbol symbol)
    {
        if (SwaggerDocument.IsConfiguration(symbol))
        {
            return SwaggerDocument.Kind;
        }
        if (symbol.OriginalDefinition is not IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation } method
            || method.ContainingType is not { } type)
        {
            return null;
        }
        if (type.Name is "Startup" or "Program")
        {
            return Startup;
        }
        if (MapsEndpoints(method))
        {
            return MinimalApi.Kind; // its callers are only startup wiring
        }
        if (method is { Name: "Invoke" or "InvokeAsync", Parameters: [{ Type.Name: "HttpContext" }, ..] })
        {
            return "middleware"; // by convention (UseMiddleware<T>) or IMiddleware
        }
        if (method.IsStatic || (method.DeclaredAccessibility != Accessibility.Public && !Symbols.Contracts(method).Any()))
        {
            return null; // a helper: traced on to whatever calls it
        }
        var interfaces = type.AllInterfaces;
        return IsQuartzJob(type) ? "Quartz job"
            // the host only calls what a hosted service implements: a public helper is traced on (#8640: ProcessQueueMessageAsync hid StartAsync)
            : interfaces.Any(i => i.Name == "IHostedService") ? (Symbols.Contracts(method).Any() ? "hosted service" : null)
            : interfaces.Any(i => i.ContainingNamespace.ToDisplayString().StartsWith("Duende.IdentityServer", StringComparison.Ordinal)) ? "IdentityServer"
            : Symbols.SelfAndBases(type).Any(t => t.Name == "Hub") ? "SignalR hub"
            : null;
    }

    /// <summary>A Quartz job: it implements <c>IJob</c>, matched by name like the other entry kinds.</summary>
    public static bool IsQuartzJob(INamedTypeSymbol type) => type.AllInterfaces.Any(i => i.Name == "IJob");

    static bool MapsEndpoints(ISymbol member) =>
        member.DeclaringSyntaxReferences
            .SelectMany(r => r.GetSyntax().DescendantNodes().OfType<InvocationExpressionSyntax>())
            .Any(call => call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name } && MapVerbs.Contains(name));
}
