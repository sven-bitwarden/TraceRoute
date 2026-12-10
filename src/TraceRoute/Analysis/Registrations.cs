using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace TraceRoute.Analysis;

/// <summary>
/// DI service registrations (<c>services.AddScoped&lt;IFoo, Foo&gt;()</c>). One decides what code gets when it resolves
/// <c>IFoo</c>, so it matters to whatever calls <c>IFoo</c>'s members, not to every request its host serves. A service
/// the framework resolves (an <c>IHostedService</c>, an Identity store) is called where no code shows it, so its
/// registration stays where the walk goes: the host's startup.
/// </summary>
public static partial class Registrations
{
    /// <summary>
    /// The service type a statement registers, for each call in its chain (<c>services.AddScoped&lt;IA, A&gt;().AddScoped&lt;IB, B&gt;();</c>);
    /// null when anything in it isn't a registration. A type may be an error type: one that doesn't bind.
    /// </summary>
    public static List<ITypeSymbol>? ServicesIn(StatementSyntax statement, SemanticModel model)
    {
        var services = new List<ITypeSymbol>();
        var expression = (statement as ExpressionStatementSyntax)?.Expression;
        while (expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } call)
        {
            if (ServiceOf(call, model) is not { } service)
            {
                return null;
            }
            services.Add(service);
            expression = access.Expression;
        }
        return services.Count > 0 && expression is not InvocationExpressionSyntax ? services : null;
    }

    /// <summary>
    /// The service of the solution's that the registration call around a type's name registers, when the name is in
    /// it directly: a type argument, <c>typeof</c>, or what a factory lambda creates. Null otherwise, and when the named
    /// type extends a framework type: the framework calls its overrides through its own registrations
    /// (<c>UserService : UserManager&lt;User&gt;</c> as <c>UserManager</c>), not through <c>IUserService</c> (#8915).
    /// </summary>
    public static INamedTypeSymbol? Registering(SyntaxNode name, SemanticModel model) =>
        name.Ancestors().OfType<InvocationExpressionSyntax>().FirstOrDefault() is { } call && ServiceOf(call, model) is INamedTypeSymbol service && IsSolutions(service)
        && (model.GetSymbolInfo(name).Symbol is not INamedTypeSymbol named || IsSolutions(named))
            ? service
            : null;

    /// <summary>
    /// A service the solution declares, which code resolves and calls: not one that is, or extends, a framework type
    /// the framework calls (<see cref="FrameworkCalls.IsCalledType"/>).
    /// </summary>
    public static bool IsSolutions(ITypeSymbol service) =>
        service is INamedTypeSymbol { TypeKind: not TypeKind.Error } named && named.Locations.Any(l => l.IsInSource)
        && !Symbols.SelfAndBases(named).Skip(1).Concat(named.AllInterfaces).Any(FrameworkCalls.IsCalledType);

    /// <summary>The service a DI registration call registers: its first type argument, or its first <c>typeof</c>.</summary>
    static ITypeSymbol? ServiceOf(InvocationExpressionSyntax call, SemanticModel model)
    {
        if (call.Expression is not MemberAccessExpressionSyntax { Name: var name } || !Registration().IsMatch(name.Identifier.ValueText))
        {
            return null;
        }
        if (name is GenericNameSyntax { TypeArgumentList.Arguments: [var argument, ..] })
        {
            return model.GetTypeInfo(argument).Type;
        }
        return call.ArgumentList.Arguments is [{ Expression: TypeOfExpressionSyntax type }, ..] ? model.GetTypeInfo(type.Type).Type
            : model.GetSymbolInfo(call).Symbol is IMethodSymbol { TypeArguments: [var inferred, ..] } ? inferred // AddSingleton(instance)
            : null;
    }

    [GeneratedRegex(@"^(?:Try)?Add(?:Keyed)?(?:Scoped|Singleton|Transient)$")]
    private static partial Regex Registration();
}
