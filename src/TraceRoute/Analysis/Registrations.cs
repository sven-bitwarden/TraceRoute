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
    /// The service type a statement registers, and its implementation when a type argument names it, for each call in
    /// its chain (<c>services.AddScoped&lt;IA, A&gt;().AddScoped&lt;IB, B&gt;();</c>), each <c>ServiceDescriptor</c> a
    /// <c>TryAddEnumerable</c>/<c>TryAdd</c>/<c>Add</c> gets (<c>[ServiceDescriptor.Scoped&lt;IAuthorizationHandler, H&gt;(), ...]</c>),
    /// and both branches of an <c>if</c> that registers in each; null when anything in it isn't a registration. A type
    /// may be an error type: one that doesn't bind.
    /// </summary>
    public static List<(ITypeSymbol Service, ITypeSymbol? Implementation)>? ServicesIn(StatementSyntax statement, SemanticModel model) => ServicesIn(statement, model, []);

    static List<(ITypeSymbol Service, ITypeSymbol? Implementation)>? ServicesIn(StatementSyntax statement, SemanticModel model, HashSet<ISymbol> helpers)
    {
        if (statement is BlockSyntax block)
        {
            return All(block.Statements);
        }
        if (statement is IfStatementSyntax @if)
        {
            return All(@if.Else is { } otherwise ? [@if.Statement, otherwise.Statement] : [@if.Statement]);
        }
        var services = new List<(ITypeSymbol, ITypeSymbol?)>();
        var expression = (statement as ExpressionStatementSyntax)?.Expression;
        var calls = 0;
        for (; expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } call; calls++)
        {
            if (ServiceOf(call, model) is { } service)
            {
                services.Add((service, ImplementationOf(call, model)));
            }
            else if ((DescriptorsAdded(call, model) ?? HelperServices(call, model, helpers)) is { } registered)
            {
                services.AddRange(registered);
            }
            else
            {
                return null;
            }
            expression = access.Expression;
        }
        return calls > 0 && expression is not InvocationExpressionSyntax ? services : null;

        List<(ITypeSymbol, ITypeSymbol?)>? All(IEnumerable<StatementSyntax> statements)
        {
            var all = new List<(ITypeSymbol, ITypeSymbol?)>();
            foreach (var inner in statements)
            {
                if (ServicesIn(inner, model, helpers) is not { } registered)
                {
                    return null;
                }
                all.AddRange(registered);
            }
            return all;
        }
    }

    /// <summary>
    /// The registrations of a <c>services.TryAddEnumerable(...)</c>, <c>TryAdd</c> or <c>Add</c> whose arguments only
    /// build <c>ServiceDescriptor</c>s (a collection of them included); null otherwise.
    /// </summary>
    static List<(ITypeSymbol Service, ITypeSymbol? Implementation)>? DescriptorsAdded(InvocationExpressionSyntax call, SemanticModel model)
    {
        if (call.Expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "TryAddEnumerable" or "TryAdd" or "Add" })
        {
            return null;
        }
        var built = call.ArgumentList.DescendantNodes().OfType<InvocationExpressionSyntax>().ToList();
        return built.Count > 0 && built.All(b => IsDescriptor(b) && ServiceOf(b, model) is not null)
            ? [.. built.Select(b => (ServiceOf(b, model)!, ImplementationOf(b, model)))]
            : null;
    }

    static bool IsDescriptor(InvocationExpressionSyntax call) =>
        call.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "ServiceDescriptor" } };

    /// <summary>
    /// The requirement type an authorization handler acts on (<c>H : AuthorizationHandler&lt;TRequirement&gt;</c>), when it's
    /// the solution's: ASP.NET runs the handler where such a requirement is checked.
    /// </summary>
    public static INamedTypeSymbol? RequirementOf(ITypeSymbol? handler) =>
        handler is INamedTypeSymbol named
        && Symbols.SelfAndBases(named).FirstOrDefault(b => b is { Name: "AuthorizationHandler", IsGenericType: true } && b.ContainingNamespace.ToDisplayString() == "Microsoft.AspNetCore.Authorization")
            ?.TypeArguments[0] is INamedTypeSymbol requirement && requirement.Locations.Any(l => l.IsInSource) ? requirement : null;

    /// <summary>
    /// The services a call to one of the solution's registration helpers registers (<c>services.AddOrganizationServices()</c>):
    /// every statement of the helper is a registration or a call to another such helper (a final <c>return services;</c>
    /// aside), in any project: another project's is read in its own compilation, which its assembly holds (binding it in
    /// the caller's crashed 14 benchmark PRs). Null otherwise, and when that compilation isn't at hand (a retargeted assembly). A helper the call no longer binds to (a removed statement's, bound in the new code) registers
    /// nothing here: its removal is a change of its own.
    /// </summary>
    static List<(ITypeSymbol Service, ITypeSymbol? Implementation)>? HelperServices(InvocationExpressionSyntax call, SemanticModel model, HashSet<ISymbol> helpers)
    {
        var symbol = model.GetSymbolInfo(call).Symbol;
        if (symbol is null && model.IsSpeculativeSemanticModel)
        {
            return [];
        }
        if (symbol is not IMethodSymbol method || !helpers.Add((method.ReducedFrom ?? method).OriginalDefinition)
            || method.DeclaringSyntaxReferences is not [var reference]
            || (model.Compilation.ContainsSyntaxTree(reference.SyntaxTree) ? model.Compilation : (method.ContainingAssembly as ISourceAssemblySymbol)?.Compilation)
                is not { } compilation || !compilation.ContainsSyntaxTree(reference.SyntaxTree)
            || reference.GetSyntax() is not MethodDeclarationSyntax { Body: { } body })
        {
            return null;
        }
        var helperModel = compilation.GetSemanticModel(reference.SyntaxTree);
        var services = new List<(ITypeSymbol, ITypeSymbol?)>();
        foreach (var statement in body.Statements.Where(s => s is not ReturnStatementSyntax { Expression: IdentifierNameSyntax }))
        {
            if (ServicesIn(statement, helperModel, helpers) is not { } registered)
            {
                return null;
            }
            services.AddRange(registered);
        }
        return services;
    }

    /// <summary>
    /// The service of the solution's that the registration around a type's name registers: a type argument,
    /// <c>typeof</c>, what a factory lambda creates, or a type argument of a type named there
    /// (<c>IRotationValidator&lt;IEnumerable&lt;CipherWithIdRequestModel&gt;, ...&gt;</c>,
    /// <c>GetRequiredService&lt;ILogger&lt;DataProtectorTokenFactory&lt;X&gt;&gt;&gt;()</c> in the factory). Null otherwise,
    /// and when the type it names directly extends a framework type: the framework calls its overrides through its own
    /// registrations (<c>UserService : UserManager&lt;User&gt;</c> as <c>UserManager</c>), not through <c>IUserService</c>
    /// (#8915). A type argument isn't what's registered, so that doesn't apply to it (#8328's request model is an
    /// <c>IValidatableObject</c>).
    /// </summary>
    public static INamedTypeSymbol? Registering(SyntaxNode name, SemanticModel model) =>
        Around(name, model) is { } service
        && (name.Parent is TypeArgumentListSyntax { Parent: GenericNameSyntax generic } && !Registration().IsMatch(generic.Identifier.ValueText)
            || model.GetSymbolInfo(name).Symbol is not INamedTypeSymbol named || IsSolutions(named))
            ? service
            : null;

    /// <summary>
    /// The service of the solution's whose registration's factory lambda holds some code: it runs when DI creates the
    /// service, so for what calls the service (<c>SalesAssistedRegistrationTokenable.ClearTextPrefix</c> read in
    /// <c>AddSingleton&lt;IDataProtectorTokenFactory&lt;...&gt;&gt;(sp =&gt; new ...)</c>, #7881). Null otherwise.
    /// </summary>
    public static INamedTypeSymbol? CreatingInFactory(SyntaxNode code, SemanticModel model) =>
        Around(code, model) is { } service && code.Ancestors()
            .TakeWhile(a => a is not InvocationExpressionSyntax call || ServiceOf(call, model) is null).Any(a => a is LambdaExpressionSyntax) ? service : null;

    /// <summary>Whether a node is in a DI registration call, of any service.</summary>
    public static bool IsIn(SyntaxNode node, SemanticModel model) => node.Ancestors().OfType<InvocationExpressionSyntax>().Any(call => ServiceOf(call, model) is not null);

    /// <summary>The solution's service registered by the nearest registration call around a node.</summary>
    static INamedTypeSymbol? Around(SyntaxNode node, SemanticModel model) =>
        node.Ancestors().OfType<InvocationExpressionSyntax>().Select(call => ServiceOf(call, model)).FirstOrDefault(s => s is not null) is INamedTypeSymbol service
        && IsSolutions(service) ? service : null;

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
        if (call.Expression is not MemberAccessExpressionSyntax { Name: var name }
            || !(Registration().IsMatch(name.Identifier.ValueText) || IsDescriptor(call) && Descriptor().IsMatch(name.Identifier.ValueText)))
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

    /// <summary>The implementation a registration names as its second type argument (<c>AddScoped&lt;IFoo, Foo&gt;</c>).</summary>
    static ITypeSymbol? ImplementationOf(InvocationExpressionSyntax call, SemanticModel model) =>
        call.Expression is MemberAccessExpressionSyntax { Name: GenericNameSyntax { TypeArgumentList.Arguments: [_, var implementation, ..] } }
            ? model.GetTypeInfo(implementation).Type
            : null;

    [GeneratedRegex(@"^(?:Try)?Add(?:Keyed)?(?:Scoped|Singleton|Transient)$")]
    private static partial Regex Registration();

    [GeneratedRegex(@"^(?:Keyed)?(?:Scoped|Singleton|Transient)$")]
    private static partial Regex Descriptor();
}
