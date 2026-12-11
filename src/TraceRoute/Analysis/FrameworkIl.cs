using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace TraceRoute.Analysis;

/// <summary>
/// The framework's own calls, read from the IL of its implementation assemblies (the reference assemblies a build
/// compiles against have no method bodies). A member keys as its declaring type's metadata name and its own name
/// (<c>Microsoft.AspNetCore.Identity.UserManager`1::CreateAsync</c>), so overloads share a key: more callers, never fewer.
/// Code the compiler generates (async state machines, lambdas, local functions) counts as the method it came from.
/// </summary>
public sealed partial class FrameworkIl(IEnumerable<string> referencePaths)
{
    /// <summary>A framework method's callers inside the framework, and what the walk up from it ends at.</summary>
    /// <param name="Members">Every framework method that calls it, directly or not.</param>
    /// <param name="Roots">Those no indexed code calls: the framework's API, or what something outside the index runs.</param>
    /// <param name="Complete">False when a path leaves what can be read: an assembly or a dispatch the index can't see.</param>
    public sealed record Closure(IReadOnlyCollection<MethodKey> Members, IReadOnlyCollection<MethodKey> Roots, bool Complete);

    /// <param name="Public">Public or protected, on a public type: code outside the framework can call it.</param>
    public sealed record MethodKey(string Type, string Name, string Assembly, bool Public = false)
    {
        public bool Equals(MethodKey? other) => other is not null && Type == other.Type && Name == other.Name;

        public override int GetHashCode() => HashCode.Combine(Type, Name);

        public override string ToString() => $"{Type}::{Name}";
    }

    /// <summary>The implementation assembly for each reference, by assembly name; reference-pack paths map to the shared framework.</summary>
    readonly Dictionary<string, string> _assemblies = referencePaths
        .Select(path => Implementation(path))
        .OfType<string>()
        .DistinctBy(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(p => Path.GetFileNameWithoutExtension(p), StringComparer.OrdinalIgnoreCase);

    readonly ConcurrentDictionary<string, Lazy<Assembly?>> _indexes = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, Lazy<HashSet<string>>> _referenced = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<(string Type, string Name), Lazy<Closure>> _closures = new();

    /// <summary>
    /// The framework methods that call a method (declared in <paramref name="assembly"/>), walking up through callers and
    /// through what each caller implements or overrides, at most <paramref name="limit"/> of them.
    /// </summary>
    /// <param name="declaredOutside">
    /// Whether a type outside the indexed assemblies (<c>System.IDisposable</c>) declares a member of a name: then calls to
    /// it can dispatch to an implementation, and who makes them can't be read. Null when the type is unknown.
    /// </param>
    /// Cached by member: the framework types <paramref name="declaredOutside"/> is asked about look the same from every project.
    public Closure CallersOf(string type, string name, string assembly, Func<string, string, bool?> declaredOutside, int limit = 2000) =>
        _closures.GetOrAdd((type, name), _ => new(() => Walk(type, name, assembly, declaredOutside, limit))).Value;

    Closure Walk(string type, string name, string assembly, Func<string, string, bool?> declaredOutside, int limit)
    {
        var start = new MethodKey(type, name, assembly);
        var seen = new HashSet<MethodKey> { start };
        var roots = new HashSet<MethodKey>();
        var queue = new Queue<MethodKey>([start]);
        var complete = true;
        while (queue.TryDequeue(out var method))
        {
            if (IndexOf(method.Assembly) is not { } declaring)
            {
                complete = false;
                continue;
            }
            // Calls to it name it, or a base or interface member it overrides or implements.
            var targets = declaring.Dispatched(method, this, declaredOutside, ref complete).ToList();
            var callers = _assemblies.Keys.Where(a => targets.Any(t => References(a, t.Assembly)))
                .Select(IndexOf).OfType<Assembly>()
                .SelectMany(a => targets.SelectMany(a.CallersOf))
                .Where(c => !c.Equals(method))
                .ToList();
            if (callers.Count == 0 && !method.Equals(start))
            {
                roots.Add(method);
            }
            foreach (var caller in callers.Where(seen.Add))
            {
                if (seen.Count > limit)
                {
                    return new([.. seen.Skip(1)], roots, Complete: false);
                }
                queue.Enqueue(caller);
            }
        }
        return new([.. seen.Skip(1)], roots, complete);
    }

    /// <summary>Whether an assembly can call into another: it is it, or references it. Reads only the reference table.</summary>
    bool References(string assembly, string target) =>
        string.Equals(assembly, target, StringComparison.OrdinalIgnoreCase) || _referenced.GetOrAdd(assembly, a => new(() =>
        {
            using var pe = new PEReader(File.OpenRead(_assemblies[a]));
            if (!pe.HasMetadata)
            {
                return [];
            }
            var md = pe.GetMetadataReader();
            return new(md.AssemblyReferences.Select(r => md.GetString(md.GetAssemblyReference(r).Name)), StringComparer.OrdinalIgnoreCase);
        })).Value.Contains(target);

    Assembly? IndexOf(string name) =>
        _indexes.GetOrAdd(name, n => new(() => _assemblies.TryGetValue(n, out var path) ? new Assembly(n, path) : null)).Value;

    /// <summary>
    /// The implementation of a reference: itself, unless it's in a reference pack
    /// (<c>packs/Microsoft.AspNetCore.App.Ref/10.0.9/ref/net10.0/X.dll</c>), whose shared framework holds it
    /// (<c>shared/Microsoft.AspNetCore.App/10.0.9/X.dll</c>, else the newest of the same major version). .NET's own
    /// libraries are left out: they don't reference the frameworks above them.
    /// </summary>
    static string? Implementation(string path)
    {
        var normalized = path.Replace('\\', '/');
        if (RefPack().Match(normalized) is not { Success: true } pack)
        {
            return File.Exists(path) ? path : null;
        }
        if (pack.Groups["framework"].Value == "Microsoft.NETCore.App")
        {
            return null;
        }
        var shared = Path.Combine(pack.Groups["root"].Value, "shared", pack.Groups["framework"].Value);
        var exact = Path.Combine(shared, pack.Groups["version"].Value, pack.Groups["file"].Value);
        if (File.Exists(exact))
        {
            return exact;
        }
        var major = pack.Groups["version"].Value.Split('.')[0] + ".";
        return Directory.Exists(shared)
            ? Directory.GetDirectories(shared).Where(d => Path.GetFileName(d).StartsWith(major, StringComparison.Ordinal))
                .OrderDescending(StringComparer.Ordinal).Select(d => Path.Combine(d, pack.Groups["file"].Value)).FirstOrDefault(File.Exists)
            : null;
    }

    [GeneratedRegex(@"^(?<root>.*)/packs/(?<framework>[^/]+)\.Ref/(?<version>[^/]+)/ref/[^/]+/(?<file>[^/]+)$")]
    private static partial Regex RefPack();

    /// <summary>One assembly's types (with their bases and interfaces) and its calls, read once.</summary>
    sealed class Assembly
    {
        readonly string _name;
        readonly Dictionary<string, (string? Base, List<string> Interfaces, HashSet<string> Methods)> _types = [];
        readonly Dictionary<MethodKey, List<MethodKey>> _callers = [];
        readonly Dictionary<string, string> _typeAssemblies = []; // where each type it names is declared
        readonly HashSet<MethodKey> _public = []; // members code outside the framework can call

        public Assembly(string name, string path)
        {
            _name = name;
            using var pe = new PEReader(File.OpenRead(path));
            if (!pe.HasMetadata)
            {
                return;
            }
            var md = pe.GetMetadataReader();
            foreach (var handle in md.TypeDefinitions)
            {
                var type = md.GetTypeDefinition(handle);
                _types[TypeName(md, handle)!] = (
                    type.BaseType.IsNil ? null : TypeName(md, type.BaseType),
                    [.. type.GetInterfaceImplementations().Select(i => TypeName(md, md.GetInterfaceImplementation(i).Interface)).OfType<string>()],
                    [.. type.GetMethods().Select(m => md.GetString(md.GetMethodDefinition(m).Name))]);
                foreach (var methodHandle in type.GetMethods())
                {
                    var method = md.GetMethodDefinition(methodHandle);
                    if (method.RelativeVirtualAddress == 0 || Owner(md, handle, md.GetString(method.Name)) is not { } owner)
                    {
                        continue;
                    }
                    if (IsPublic(md, handle, method))
                    {
                        _public.Add(new(owner.Type, owner.Name, _name));
                    }
                    var caller = new MethodKey(owner.Type, owner.Name, _name);
                    foreach (var callee in Calls(md, pe.GetMethodBody(method.RelativeVirtualAddress)))
                    {
                        (_callers.TryGetValue(callee, out var callers) ? callers : _callers[callee] = []).Add(caller);
                    }
                }
            }
            foreach (var handle in md.TypeReferences)
            {
                if (TypeName(md, handle) is { } referenced && Scope(md, handle) is { } scope)
                {
                    _typeAssemblies[referenced] = scope;
                }
            }
        }

        public IEnumerable<MethodKey> CallersOf(MethodKey method) =>
            _callers.TryGetValue(method, out var callers) ? callers.Select(c => c with { Public = _public.Contains(c) }) : [];

        /// <summary>
        /// The members a call to <paramref name="method"/> can be made through: itself, and what it overrides or implements
        /// (bases' and interfaces' members of its name), across the indexed assemblies. One declared outside them leaves
        /// the closure incomplete: who calls it there can't be read. <c>object</c>'s own members don't count.
        /// </summary>
        public IEnumerable<MethodKey> Dispatched(MethodKey method, FrameworkIl il, Func<string, string, bool?> declaredOutside, ref bool complete)
        {
            var found = new List<MethodKey> { method };
            if (!_types.TryGetValue(method.Type, out var type))
            {
                return found;
            }
            var pending = new Queue<string>(type.Interfaces.Prepend(type.Base).OfType<string>());
            var seen = new HashSet<string>();
            while (pending.TryDequeue(out var super))
            {
                if (!seen.Add(super) || super is "System.Object" or "System.ValueType" or "System.Enum" or "System.MulticastDelegate")
                {
                    continue;
                }
                var assembly = _types.ContainsKey(super) ? _name : _typeAssemblies.GetValueOrDefault(super);
                if (assembly is null || il.IndexOf(assembly) is not { } index || !index._types.TryGetValue(super, out var declared))
                {
                    if (declaredOutside(super, method.Name) is not false)
                    {
                        complete = false; // what calls it through a type outside the index can't be read
                    }
                    continue;
                }
                if (declared.Methods.Contains(method.Name))
                {
                    found.Add(new MethodKey(super, method.Name, assembly));
                }
                foreach (var next in declared.Interfaces.Prepend(declared.Base).OfType<string>())
                {
                    pending.Enqueue(next);
                }
            }
            return found;
        }

        /// <summary>
        /// The method a body belongs to: itself, or for code the compiler generated (<c>&lt;CreateAsync&gt;d__12.MoveNext</c>,
        /// <c>&lt;CreateAsync&gt;b__0</c>), the method of the outermost written type named between its angle brackets.
        /// Null for generated code that names none (a lambda cache's static constructor).
        /// </summary>
        static (string Type, string Name)? Owner(MetadataReader md, TypeDefinitionHandle handle, string method)
        {
            var name = method.StartsWith('<') ? Bracketed(method) : null;
            var type = md.GetTypeDefinition(handle);
            while (md.GetString(type.Name).StartsWith('<') && !type.GetDeclaringType().IsNil)
            {
                name ??= Bracketed(md.GetString(type.Name));
                handle = type.GetDeclaringType();
                type = md.GetTypeDefinition(handle);
            }
            if (md.GetString(type.Name).StartsWith('<'))
            {
                return null;
            }
            name ??= method.StartsWith('<') ? null : method;
            return string.IsNullOrEmpty(name) ? null : (TypeName(md, handle)!, name);

            // <<MapIdentityApi>b__0_1>d: an async lambda's state machine, named after the lambda, named after the method.
            static string? Bracketed(string text) => text.TrimStart('<') is var inner && inner.IndexOf('>') is > 0 and var end ? inner[..end] : null;
        }

        static bool IsPublic(MetadataReader md, TypeDefinitionHandle handle, MethodDefinition method)
        {
            var access = method.Attributes & MethodAttributes.MemberAccessMask;
            if (access is not (MethodAttributes.Public or MethodAttributes.Family or MethodAttributes.FamORAssem))
            {
                return false;
            }
            for (var type = md.GetTypeDefinition(handle); ; type = md.GetTypeDefinition(type.GetDeclaringType()))
            {
                var visibility = type.Attributes & TypeAttributes.VisibilityMask;
                if (visibility is not (TypeAttributes.Public or TypeAttributes.NestedPublic or TypeAttributes.NestedFamily or TypeAttributes.NestedFamORAssem))
                {
                    return false;
                }
                if (type.GetDeclaringType().IsNil)
                {
                    return true;
                }
            }
        }

        /// <summary>The methods a body calls, creates a delegate to, or constructs.</summary>
        static IEnumerable<MethodKey> Calls(MetadataReader md, MethodBodyBlock body)
        {
            var il = body.GetILReader();
            var calls = new List<MethodKey>();
            while (il.RemainingBytes > 0)
            {
                int code = il.ReadByte();
                if (code == 0xFE)
                {
                    code = 0xFE00 | il.ReadByte();
                }
                if (code is 0x28 or 0x6F or 0x73 or 0xFE06 or 0xFE07) // call, callvirt, newobj, ldftn, ldvirtftn
                {
                    if (Callee(md, MetadataTokens.EntityHandle(il.ReadInt32())) is { } callee)
                    {
                        calls.Add(callee);
                    }
                    continue;
                }
                var skip = code == 0x45 ? 4 * il.ReadInt32() : OperandSize(code); // switch: a count, then that many targets
                il.Offset += skip;
            }
            return calls;
        }

        static MethodKey? Callee(MetadataReader md, EntityHandle handle)
        {
            switch (handle.Kind)
            {
                case HandleKind.MethodDefinition:
                    var definition = md.GetMethodDefinition((MethodDefinitionHandle)handle);
                    return new(TypeName(md, definition.GetDeclaringType())!, md.GetString(definition.Name), "");
                case HandleKind.MemberReference:
                    var reference = md.GetMemberReference((MemberReferenceHandle)handle);
                    return reference.GetKind() == MemberReferenceKind.Method && TypeName(md, reference.Parent) is { } type
                        ? new(type, md.GetString(reference.Name), "")
                        : null;
                case HandleKind.MethodSpecification:
                    return Callee(md, md.GetMethodSpecification((MethodSpecificationHandle)handle).Method);
                default:
                    return null;
            }
        }

        /// <summary>A type's metadata name (<c>Namespace.Outer+Inner`1</c>); a generic instantiation names its definition.</summary>
        static string? TypeName(MetadataReader md, EntityHandle handle)
        {
            switch (handle.Kind)
            {
                case HandleKind.TypeDefinition:
                    var definition = md.GetTypeDefinition((TypeDefinitionHandle)handle);
                    return definition.GetDeclaringType() is { IsNil: false } outer
                        ? $"{TypeName(md, outer)}+{md.GetString(definition.Name)}"
                        : Qualified(md.GetString(definition.Namespace), md.GetString(definition.Name));
                case HandleKind.TypeReference:
                    var reference = md.GetTypeReference((TypeReferenceHandle)handle);
                    return reference.ResolutionScope.Kind == HandleKind.TypeReference
                        ? $"{TypeName(md, reference.ResolutionScope)}+{md.GetString(reference.Name)}"
                        : Qualified(md.GetString(reference.Namespace), md.GetString(reference.Name));
                case HandleKind.TypeSpecification:
                    var blob = md.GetBlobReader(md.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);
                    if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
                    {
                        return null;
                    }
                    blob.ReadSignatureTypeCode(); // class or value type
                    return TypeName(md, blob.ReadTypeHandle());
                case HandleKind.MethodDefinition:
                    return TypeName(md, md.GetMethodDefinition((MethodDefinitionHandle)handle).GetDeclaringType());
                default:
                    return null;
            }

            static string Qualified(string ns, string name) => ns.Length == 0 ? name : $"{ns}.{name}";
        }

        static string? TypeName(MetadataReader md, TypeDefinitionHandle handle) => TypeName(md, (EntityHandle)handle);

        /// <summary>The assembly a type reference resolves to (through its outer type, for a nested one).</summary>
        static string? Scope(MetadataReader md, TypeReferenceHandle handle)
        {
            var scope = md.GetTypeReference(handle).ResolutionScope;
            return scope.Kind switch
            {
                HandleKind.AssemblyReference => md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)scope).Name),
                HandleKind.TypeReference => Scope(md, (TypeReferenceHandle)scope),
                _ => null,
            };
        }

        /// <summary>Operand bytes after an opcode (ECMA-335 III); <c>switch</c> is handled by the caller.</summary>
        static int OperandSize(int code) => code switch
        {
            0x0E or 0x0F or 0x10 or 0x11 or 0x12 or 0x13 or 0x1F or (>= 0x2B and <= 0x37) or 0xDE or 0xFE12 or 0xFE19 => 1,
            0xFE09 or 0xFE0A or 0xFE0B or 0xFE0C or 0xFE0D or 0xFE0E => 2,
            0x20 or 0x22 or 0x27 or 0x28 or 0x29 or (>= 0x38 and <= 0x44) or 0x6F or (>= 0x70 and <= 0x75) or 0x79
                or (>= 0x7B and <= 0x81) or 0x8C or 0x8D or 0x8F or 0xA3 or 0xA4 or 0xA5 or 0xC2 or 0xC6 or 0xD0 or 0xDD
                or 0xFE06 or 0xFE07 or 0xFE15 or 0xFE16 or 0xFE1C => 4,
            0x21 or 0x23 => 8,
            _ => 0,
        };
    }
}
