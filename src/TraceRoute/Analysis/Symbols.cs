using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;

namespace TraceRoute.Analysis;

public static class Symbols
{
    /// <summary>"Class.Member" with nested types dotted and no namespace.</summary>
    public static string Display(ISymbol symbol) =>
        symbol is INamedTypeSymbol type ? TypeName(type)
        : symbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction } ? $"{Display(symbol.ContainingSymbol)} (lambda)"
        : $"{TypeName(symbol.ContainingType)}.{symbol.Name}";

    public static string TypeName(INamedTypeSymbol? type) =>
        type is null ? "" : type.ContainingType is { } outer ? $"{TypeName(outer)}.{type.Name}" : type.Name;

    public static bool IsAttribute(INamedTypeSymbol type) =>
        SelfAndBases(type).Skip(1).Any(t => t is { Name: "Attribute", ContainingNamespace.Name: "System", ContainingNamespace.ContainingNamespace.IsGlobalNamespace: true });

    /// <summary>
    /// The type member that owns <paramref name="symbol"/>: lambdas and local functions resolve to their enclosing
    /// method, accessors to their property or event. Null when the symbol isn't inside a member (e.g. a type's attributes).
    /// </summary>
    public static ISymbol? Member(ISymbol? symbol)
    {
        for (var s = symbol; s is not null and not INamespaceSymbol; s = s.ContainingSymbol)
        {
            // Accessors belong to their property or event, and a backing field to its property.
            if (((s as IMethodSymbol)?.AssociatedSymbol ?? (s as IFieldSymbol)?.AssociatedSymbol) is { } owner)
            {
                return owner.OriginalDefinition;
            }
            if (s is not INamedTypeSymbol && s.ContainingSymbol is INamedTypeSymbol)
            {
                return s.OriginalDefinition;
            }
        }
        return null;
    }

    /// <summary>The members a type declares in code (an accessor as its property), without nested types.</summary>
    public static List<ISymbol> DeclaredMembers(INamedTypeSymbol type) =>
        [.. type.GetMembers().Where(m => !m.IsImplicitlyDeclared && m is not INamedTypeSymbol).Select(Member).OfType<ISymbol>().Distinct(SymbolIdentity.Instance)];

    /// <summary>The members that use an instance's state: its non-static methods, properties and events, as declared.</summary>
    public static IEnumerable<ISymbol> InstanceMembers(INamedTypeSymbol type) =>
        type.GetMembers().Where(m => !m.IsStatic && !m.IsImplicitlyDeclared
                                     && m is IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation } or IPropertySymbol or IEventSymbol);

    /// <summary>
    /// What code calls on a value of the type: an interface's members, inherited ones included; a class's non-private
    /// instance members and those of its bases in the solution. Properties and events stand for their accessors, which
    /// code never names. The type itself when that's nothing (a marker).
    /// </summary>
    public static IReadOnlyList<ISymbol> CalledOn(INamedTypeSymbol type)
    {
        type = type.IsUnboundGenericType ? type.OriginalDefinition : type; // typeof(IRepository<>)
        List<ISymbol> members = type.TypeKind == TypeKind.Interface
            ? [.. type.AllInterfaces.Prepend(type).SelectMany(i => i.GetMembers()).Where(m => m is not IMethodSymbol { AssociatedSymbol: not null })]
            : [.. SelfAndBases(type).Where(t => t.Locations.Any(l => l.IsInSource)).SelectMany(InstanceMembers).Where(m => m.DeclaredAccessibility != Accessibility.Private)];
        return members.Count > 0 ? members : [type];
    }

    /// <summary>
    /// The interface members <paramref name="symbol"/> implements and the base members it overrides, constructed as its
    /// type sees them (<c>IRepository&lt;AccessRule, Guid&gt;</c>, not <c>IRepository&lt;T, TId&gt;</c>). <c>object</c>'s
    /// members are left out unless <paramref name="withObject"/>: every <c>ToString</c> call would count.
    /// </summary>
    public static IEnumerable<ISymbol> Contracts(ISymbol symbol, bool withObject = false)
    {
        if (symbol.ContainingType is not { } type)
        {
            yield break;
        }
        // An interface maps to the base member that implements it, so an override of that member implements it too.
        var selfAndOverridden = new HashSet<ISymbol>(SymbolIdentity.Instance);
        for (var s = symbol; s is not null; s = Overridden(s))
        {
            selfAndOverridden.Add(s.OriginalDefinition);
        }
        foreach (var contract in type.AllInterfaces.SelectMany(i => i.GetMembers()))
        {
            if (type.FindImplementationForInterfaceMember(contract) is { } implementation && selfAndOverridden.Contains(implementation.OriginalDefinition))
            {
                yield return contract;
            }
        }
        for (var overridden = Overridden(symbol); overridden is not null && (withObject || !IsUniversal(overridden.ContainingType)); overridden = Overridden(overridden))
        {
            yield return overridden;
        }
    }

    static bool IsUniversal(INamedTypeSymbol type) => type.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum;

    static ISymbol? Overridden(ISymbol symbol) => symbol switch
    {
        IMethodSymbol m => m.OverriddenMethod,
        IPropertySymbol p => p.OverriddenProperty,
        IEventSymbol e => e.OverriddenEvent,
        _ => null,
    };

    /// <summary>Whether <paramref name="type"/> is <paramref name="derived"/> or one of its base classes or interfaces.</summary>
    public static bool IsBase(ITypeSymbol type, INamedTypeSymbol derived) =>
        SelfAndBases(derived).Concat(derived.AllInterfaces).Any(t => SymbolIdentity.Instance.Equals(t.OriginalDefinition, type.OriginalDefinition));

    /// <summary>
    /// Whether one object can be both a <paramref name="type"/> and an <paramref name="other"/>: one derives from the
    /// other, or an interface that a subclass could still implement. Type parameters and unresolved types can be anything.
    /// </summary>
    public static bool CanBeBoth(ITypeSymbol type, INamedTypeSymbol other) => type switch
    {
        INamedTypeSymbol named when named.TypeKind != TypeKind.Error =>
            IsBase(named, other) || IsBase(other, named)
            || (named.TypeKind == TypeKind.Interface && !other.IsSealed) || (other.TypeKind == TypeKind.Interface && !named.IsSealed),
        _ => true,
    };

    /// <summary>Whether <paramref name="type"/> is <paramref name="argument"/> or holds one: <c>List&lt;T&gt;</c>, <c>T[]</c>.</summary>
    public static bool Mentions(ITypeSymbol type, ITypeSymbol argument) =>
        SymbolIdentity.Instance.Equals(type, argument)
        || type is INamedTypeSymbol { TypeArguments: var arguments } && arguments.Any(a => Mentions(a, argument))
        || type is IArrayTypeSymbol array && Mentions(array.ElementType, argument);

    /// <summary>Whether the type derives from <c>System.Exception</c>: only <c>new</c> creates one, never DI or a serializer.</summary>
    public static bool IsException(INamedTypeSymbol type) =>
        SelfAndBases(type).Skip(1).Any(t => t is { Name: "Exception", ContainingNamespace.Name: "System", ContainingNamespace.ContainingNamespace.IsGlobalNamespace: true });

    public static IEnumerable<INamedTypeSymbol> SelfAndBases(INamedTypeSymbol type)
    {
        for (var t = type; t is not null; t = t.BaseType)
        {
            yield return t;
        }
    }

    /// <summary><paramref name="type"/> and every class in the solution that derives from it, transitively.</summary>
    public static async Task<IEnumerable<INamedTypeSymbol>> SelfAndDerivedAsync(INamedTypeSymbol type, Solution solution, CancellationToken ct) =>
        (await SymbolFinder.FindDerivedClassesAsync(type, solution, transitive: true, cancellationToken: ct)).Prepend(type);

    /// <summary>"Users" for "UsersController" and suffix "Controller"; the name itself when it doesn't end with it.</summary>
    public static string WithoutSuffix(string name, string suffix) =>
        name.EndsWith(suffix, StringComparison.Ordinal) ? name[..^suffix.Length] : name;
}

/// <summary>
/// Symbol equality that survives recompilation: by assembly and documentation ID. Roslyn can drop and rebuild a
/// project's compilation, and then the same member seen from two projects is two objects that
/// <see cref="SymbolEqualityComparer"/> calls different. <c>SymbolFinder</c> hides this; our own search can't.
/// </summary>
public sealed class SymbolIdentity : IEqualityComparer<ISymbol>
{
    /// <summary>
    /// Which lambda or local function of its member: the member's key and the function's place among the member's,
    /// not a source position, which a change above it moves between the base and head solutions (an added <c>using</c>
    /// made every factory lambda of #9025's registration helpers look rebound).
    /// </summary>
    static string Where(ISymbol symbol) =>
        symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is { } node && node.FirstAncestorOrSelf<MemberDeclarationSyntax>() is { } member
            ? $"@{Key(symbol.ContainingSymbol)}#{member.DescendantNodes().Where(n => n is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax).ToList().IndexOf(node)}"
            : "";

    public static readonly SymbolIdentity Instance = new();

    public bool Equals(ISymbol? x, ISymbol? y) => ReferenceEquals(x, y) || (x is not null && y is not null && Key(x) == Key(y));

    public int GetHashCode(ISymbol symbol) => Key(symbol).GetHashCode(StringComparison.Ordinal);

    /// <remarks>
    /// A constructed member (<c>Repository&lt;Widget&gt;.UpsertAsync</c>) keeps its type arguments apart from its
    /// definition's. A nullable annotation doesn't: <c>Widget?</c> is <c>Widget</c>. A lambda or local function, whose
    /// documentation ID is only its type's (<c>M:E.</c>), is told apart by its place in its member: three handler
    /// lambdas of one minimal-API mapper were one walk node, and #8806 lost the route of one.
    /// </remarks>
    public static string Key(ISymbol symbol)
    {
        symbol = symbol is ITypeSymbol { NullableAnnotation: NullableAnnotation.Annotated } type ? type.WithNullableAnnotation(NullableAnnotation.None) : symbol;
        return $"{symbol.ContainingAssembly?.Name}|{(symbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction } ? symbol.OriginalDefinition.ToDisplayString() + Where(symbol.OriginalDefinition) : symbol.OriginalDefinition.GetDocumentationCommentId() ?? symbol.OriginalDefinition.ToDisplayString())}"
               + (symbol.IsDefinition ? "" : $"|{symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.None))}");
    }
}
