using System.Reflection;
using System.Reflection.Metadata;

namespace EZPug.CssCompat;

/// <summary>A reference the API no longer answers: the runtime's <c>TypeLoadException</c>, <c>MissingMethodException</c> or <c>MissingFieldException</c>, found before a server does.</summary>
/// <param name="Kind"><c>type</c>, <c>method</c>, <c>field</c> or <c>implementation</c> (an abstract API member a type of the plugin does not override).</param>
internal sealed record Unresolved(string Kind, string Reference, string Why, int Uses);

/// <summary>A reference that resolves to something the API marks <c>[Obsolete]</c>: it still links today.</summary>
internal sealed record ObsoleteUse(string Kind, string Reference, string Message, bool IsError, int Uses);

internal sealed record AssemblyVerdict
{
    public required string File { get; init; }

    public required string Assembly { get; init; }

    public required string BuiltAgainst { get; init; }

    /// <summary>Distinct type and member references into the API.</summary>
    public required int References { get; init; }

    public required List<Unresolved> Unresolved { get; init; }

    public required List<ObsoleteUse> Obsolete { get; init; }

    /// <summary>References that leave the API through a forwarder or an outside base type and could not be followed further.</summary>
    public required List<string> Unverified { get; init; }
}

internal sealed record CompatReport
{
    public required string Api { get; init; }

    public required string ApiVersion { get; init; }

    public string? ApiInformationalVersion { get; init; }

    public required List<AssemblyVerdict> Assemblies { get; init; }

    /// <summary>Files under a tree that were not judged, and why (native, no API reference, a copy of the API itself).</summary>
    public required List<Skipped> Skipped { get; init; }

    public int UnresolvedCount => Assemblies.Sum(a => a.Unresolved.Count);

    public int ObsoleteReferences => Assemblies.Sum(a => a.Obsolete.Count);

    public int ObsoleteUses => Assemblies.Sum(a => a.Obsolete.Sum(o => o.Uses));

    public string State => UnresolvedCount > 0 ? "red" : "green";
}

internal sealed record Skipped(string File, string Why);

/// <summary>
/// **The judgement.** A type reference must name a public API type (or a forwarder); a
/// member reference must find a member of that name and exact signature on the type or an
/// API base of it, reachable from outside; a type of the plugin that derives from or
/// implements an API type must override every abstract member the API puts above it.
/// </summary>
internal static class Compat
{
    public static AssemblyVerdict Judge(AssemblyReferences references, ApiSurface api)
    {
        var unresolved = new List<Unresolved>();
        var obsolete = new List<ObsoleteUse>();
        var unverified = new List<string>();

        foreach (var type in references.Types)
        {
            if (api.TryType(type.Type, out var handle))
            {
                if (!api.IsVisible(handle))
                    unresolved.Add(new Unresolved("type", type.Type, "is no longer public", type.Uses));
                else if (api.TypeObsolete(handle) is { } note)
                    obsolete.Add(new ObsoleteUse("type", type.Type, note.ToString(), note.IsError, type.Uses));
            }
            else if (api.ForwardedTo(type.Type) is { } target)
                unverified.Add($"{type.Type} (forwarded to {target})");
            else
                unresolved.Add(new Unresolved("type", type.Type, $"{api.Name} {api.Version} has no such type", type.Uses));
        }

        foreach (var member in references.Members)
        {
            if (!api.TryType(member.Type, out var owner))
            {
                // The type's own line already says it is gone (or forwarded).
                if (api.ForwardedTo(member.Type) is not null) unverified.Add(member.Display);
                else unresolved.Add(new Unresolved(member.Kind, member.Display, $"its type {member.Type} is gone", member.Uses));
                continue;
            }

            var found = Find(api, owner, member);
            switch (found)
            {
                case Found.Missing missing:
                    unresolved.Add(new Unresolved(member.Kind, member.Display, missing.Why, member.Uses));
                    break;
                case Found.Outside outside:
                    unverified.Add($"{member.Display} (may be inherited from {outside.Base})");
                    break;
                case Found.Method method:
                    if (!Accessible(api.Reader.GetMethodDefinition(method.Handle).Attributes & MethodAttributes.MemberAccessMask))
                        unresolved.Add(new Unresolved(member.Kind, member.Display, "is no longer accessible from another assembly", member.Uses));
                    else if (api.MethodObsolete(method.Handle) is { } note)
                        obsolete.Add(new ObsoleteUse(member.Kind, member.Display, note.ToString(), note.IsError, member.Uses));
                    break;
                case Found.Field field:
                    if (!AccessibleField(api.Reader.GetFieldDefinition(field.Handle).Attributes & FieldAttributes.FieldAccessMask))
                        unresolved.Add(new Unresolved(member.Kind, member.Display, "is no longer accessible from another assembly", member.Uses));
                    else if (api.FieldObsolete(field.Handle) is { } note)
                        obsolete.Add(new ObsoleteUse(member.Kind, member.Display, note.ToString(), note.IsError, member.Uses));
                    break;
            }
        }

        foreach (var implementor in references.Implementors)
            unresolved.AddRange(Obligations(api, implementor));

        return new AssemblyVerdict
        {
            File = references.File,
            Assembly = references.Assembly,
            BuiltAgainst = references.BuiltAgainst,
            References = references.Types.Count + references.Members.Count,
            Unresolved = unresolved,
            Obsolete = [.. obsolete.OrderByDescending(o => o.Uses).ThenBy(o => o.Reference, StringComparer.Ordinal)],
            Unverified = unverified,
        };
    }

    private static bool Accessible(MethodAttributes access) =>
        access is MethodAttributes.Public or MethodAttributes.Family or MethodAttributes.FamORAssem;

    private static bool AccessibleField(FieldAttributes access) =>
        access is FieldAttributes.Public or FieldAttributes.Family or FieldAttributes.FamORAssem;

    private abstract record Found
    {
        public sealed record Method(MethodDefinitionHandle Handle) : Found;

        public sealed record Field(FieldDefinitionHandle Handle) : Found;

        public sealed record Missing(string Why) : Found;

        public sealed record Outside(string Base) : Found;
    }

    /// <summary>The member on the type, else on its API bases (generic arguments carried up), as the runtime looks.</summary>
    private static Found Find(ApiSurface api, TypeDefinitionHandle owner, MemberReferenceUse member)
    {
        var reader = api.Reader;
        var arguments = (IReadOnlyList<Sig>)OpenArguments(reader, owner);
        var current = owner;
        var sameName = new List<string>();
        for (var depth = 0; depth < 64; depth++)
        {
            var type = reader.GetTypeDefinition(current);
            if (member.Kind == "method")
            {
                foreach (var handle in type.GetMethods())
                {
                    var method = reader.GetMethodDefinition(handle);
                    if (reader.GetString(method.Name) != member.Name) continue;
                    var signature = Signatures.Text(Signatures.Substitute(method.DecodeSignature(SigProvider.Instance, null), arguments));
                    if (signature == member.Signature) return new Found.Method(handle);
                    sameName.Add(signature);
                }
            }
            else
            {
                foreach (var handle in type.GetFields())
                {
                    var field = reader.GetFieldDefinition(handle);
                    if (reader.GetString(field.Name) != member.Name) continue;
                    var signature = field.DecodeSignature(SigProvider.Instance, null).Substitute(arguments).ToString();
                    if (signature == member.Signature) return new Found.Field(handle);
                    sameName.Add(signature);
                }
            }

            var baseType = type.BaseType;
            if (baseType.IsNil) break;
            if (api.BaseOf(current, arguments) is not { } next)
            {
                var outside = OutsideName(reader, baseType);
                if (outside is "System.Object" or "System.ValueType" or "System.Enum" or "System.MulticastDelegate" or "System.Delegate" or "System.Attribute" or "System.Exception")
                {
                    // A reference names the declaring type; the BCL roots declare nothing the API owns.
                    break;
                }

                return sameName.Count == 0 ? new Found.Outside(outside) : Missing(api, member, sameName);
            }

            current = next.Definition;
            arguments = next.Arguments;
        }

        return Missing(api, member, sameName);
    }

    private static Found Missing(ApiSurface api, MemberReferenceUse member, List<string> sameName) =>
        new Found.Missing(sameName.Count == 0
            ? $"{api.Name} {api.Version} has no {member.Kind} {member.Name} on {member.Type}"
            : $"{api.Name} {api.Version} has {member.Name} only as {string.Join("; ", sameName.Distinct())}");

    private static string OutsideName(MetadataReader reader, EntityHandle handle) => handle.Kind switch
    {
        HandleKind.TypeReference => Names.Of(reader, (TypeReferenceHandle)handle),
        HandleKind.TypeSpecification => reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(SigProvider.Instance, null).ToString(),
        _ => handle.Kind.ToString(),
    };

    /// <summary>A generic definition's own parameters (<c>!0, !1</c>): the identity substitution.</summary>
    private static List<Sig> OpenArguments(MetadataReader reader, TypeDefinitionHandle handle) =>
        [.. Enumerable.Range(0, reader.GetTypeDefinition(handle).GetGenericParameters().Count).Select(i => (Sig)new ParameterSig(i, OfMethod: false))];

    /// <summary>Every abstract member above an implementor that nothing in its chain overrides.</summary>
    private static IEnumerable<Unresolved> Obligations(ApiSurface api, Implementor implementor)
    {
        var reader = api.Reader;
        var provided = new HashSet<string>(implementor.Methods, StringComparer.Ordinal);
        var explicitImpls = new HashSet<string>(implementor.Explicit, StringComparer.Ordinal);
        var missing = new List<Unresolved>();

        IReadOnlyList<Sig> Arguments(TypeShape shape) => [.. shape.Arguments.Select(a => (Sig)new NamedSig(a))];

        // The class chain: most-derived first, so what a lower API class overrides is provided.
        var abstracts = new List<(string Owner, string Key)>();
        if (implementor.Base is { } baseShape && api.TryType(baseShape.Type, out var baseHandle))
        {
            (TypeDefinitionHandle, IReadOnlyList<Sig>)? current = (baseHandle, Arguments(baseShape));
            for (var depth = 0; current is { } at && depth < 64; depth++)
            {
                var (handle, arguments) = at;
                foreach (var methodHandle in reader.GetTypeDefinition(handle).GetMethods())
                {
                    var method = reader.GetMethodDefinition(methodHandle);
                    if ((method.Attributes & MethodAttributes.Static) != 0 || (method.Attributes & MethodAttributes.Virtual) == 0) continue;
                    var key = $"{reader.GetString(method.Name)}|{Signatures.Text(Signatures.Substitute(method.DecodeSignature(SigProvider.Instance, null), arguments))}";
                    if ((method.Attributes & MethodAttributes.Abstract) != 0)
                    {
                        if (!provided.Contains(key)) abstracts.Add((Names.Of(reader, handle), key));
                    }
                    else
                        provided.Add(key);
                }

                current = api.BaseOf(handle, arguments);
            }
        }

        foreach (var (owner, key) in abstracts)
            if (!provided.Contains(key))
                missing.Add(new Unresolved("implementation", $"{implementor.Type} : {owner}::{key.Replace('|', ' ')}", $"{api.Name} {api.Version} declares it abstract and {implementor.Type} does not override it", 0));

        // The interfaces, with the interfaces they extend.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<(TypeDefinitionHandle Handle, IReadOnlyList<Sig> Arguments)>();
        foreach (var shape in implementor.Interfaces)
            if (api.TryType(shape.Type, out var handle)) queue.Enqueue((handle, Arguments(shape)));
        while (queue.Count > 0)
        {
            var (handle, arguments) = queue.Dequeue();
            var name = Names.Of(reader, handle);
            if (!seen.Add($"{name}<{string.Join(",", arguments)}>")) continue;
            foreach (var parent in api.InterfacesOf(handle, arguments)) queue.Enqueue(parent);
            foreach (var methodHandle in reader.GetTypeDefinition(handle).GetMethods())
            {
                var method = reader.GetMethodDefinition(methodHandle);
                if ((method.Attributes & MethodAttributes.Static) != 0 || (method.Attributes & MethodAttributes.Abstract) == 0) continue;
                var open = method.DecodeSignature(SigProvider.Instance, null);
                var methodName = reader.GetString(method.Name);
                var key = $"{methodName}|{Signatures.Text(Signatures.Substitute(open, arguments))}";
                if (provided.Contains(key) || explicitImpls.Contains($"{name}|{methodName}|{Signatures.Text(open)}")) continue;
                missing.Add(new Unresolved("implementation", $"{implementor.Type} : {name}::{key.Replace('|', ' ')}", $"{api.Name} {api.Version} requires it of every implementation and {implementor.Type} has none", 0));
            }
        }

        return missing;
    }
}
