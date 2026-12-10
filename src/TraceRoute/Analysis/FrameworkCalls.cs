using Microsoft.CodeAnalysis;

namespace TraceRoute.Analysis;

/// <summary>What the framework calls without a call in code. Matched by name, like <see cref="Controllers"/>.</summary>
public static class FrameworkCalls
{
    /// <summary>
    /// Whether code outside the solution can call the member: it implements or overrides a member declared outside the
    /// solution (<c>IValidatableObject.Validate</c>, <c>ToString</c>, <c>OnModelCreating</c>), it carries an attribute
    /// someone reads (<c>[OnDeserialized]</c>, <c>[JSInvokable]</c>; not <c>[NonAction]</c>, which tells MVC to leave a
    /// public controller method alone), or its name is a convention: Newtonsoft's
    /// <c>ShouldSerializeX</c>, and minimal-API binding's static <c>TryParse</c> and <c>BindAsync</c> on the type they bind.
    /// </summary>
    public static bool Reach(ISymbol member) =>
        member is IMethodSymbol or IPropertySymbol or IEventSymbol
        && (Symbols.Contracts(member, withObject: true).Any(c => !c.Locations.Any(l => l.IsInSource))
            || member.GetAttributes().Any(a => !IsAnnotation(a) && a.AttributeClass?.Name != "NonActionAttribute")
            || member.Name.StartsWith("ShouldSerialize", StringComparison.Ordinal)
            || member is IMethodSymbol { IsStatic: true, Name: "TryParse" or "BindAsync" } binder && Binds(binder));

    /// <summary>Whether a binding method makes its own type: an <c>out</c> parameter or a return value of it.</summary>
    static bool Binds(IMethodSymbol method) =>
        method.Parameters.Where(p => p.RefKind == RefKind.Out).Select(p => p.Type).Append(method.ReturnType)
            .Any(type => Symbols.Mentions(type, method.ContainingType));

    /// <summary>EF migrations and model snapshots: found by reflection, and they only rebuild a schema that src/Sql defines.</summary>
    public static bool IsEfMigration(INamedTypeSymbol type) =>
        Symbols.SelfAndBases(type).Any(t => t.Name is "Migration" or "ModelSnapshot"
                                            && t.ContainingNamespace.ToDisplayString().StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal));

    /// <summary>
    /// A type outside the solution with members the framework calls on what implements it, so it may find and create
    /// those by scanning. Not <c>System</c>'s own (<c>object</c>, <c>IEquatable&lt;T&gt;</c>, <c>Attribute</c>), nor a
    /// marker with nothing to call (<c>IAuthorizationRequirement</c>).
    /// </summary>
    public static bool IsCalledType(INamedTypeSymbol type) =>
        !type.Locations.Any(l => l.IsInSource) && type.ContainingNamespace?.ToDisplayString() != "System"
        && type.GetMembers().Any(m => !m.IsImplicitlyDeclared && m is not IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor });

    /// <summary>Attributes for the compiler and analyzers, which nothing reads at run time.</summary>
    public static bool IsAnnotation(AttributeData attribute) =>
        attribute.AttributeClass is not { } type
        || type.Name is "ObsoleteAttribute" or "EditorBrowsableAttribute"
        || type.ContainingNamespace.ToDisplayString() is "System.Diagnostics" or "System.Diagnostics.CodeAnalysis" or "System.Runtime.CompilerServices";
}
