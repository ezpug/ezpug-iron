using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace EZPug.CssCompat;

/// <summary>What an <c>[Obsolete]</c> on the API says: its message, and whether it is already an error at compile time.</summary>
internal sealed record ObsoleteNote(string Message, bool IsError, string? DiagnosticId)
{
    public override string ToString() =>
        (Message.Length == 0 ? "obsolete" : Message) + (IsError ? " (error: true)" : "") + (DiagnosticId is null ? "" : $" [{DiagnosticId}]");
}

/// <summary>
/// **The API assembly, indexed**: every type it defines (by the full name a reference
/// spells), every type it forwards, and for each member the <c>[Obsolete]</c> that applies
/// to it: its own, its property's or event's when it is an accessor, or its declaring
/// type's (and theirs) — which is what the compiler warns on, so the count here is the
/// count a rebuild would print.
/// </summary>
internal sealed class ApiSurface : IDisposable
{
    private readonly PEReader _pe;
    private readonly Dictionary<string, TypeDefinitionHandle> _types = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _forwarded = new(StringComparer.Ordinal);
    private readonly Dictionary<MethodDefinitionHandle, ObsoleteNote> _accessorNotes = [];

    public ApiSurface(string path)
    {
        Path = path;
        _pe = new PEReader(File.OpenRead(path));
        if (!_pe.HasMetadata) throw new BadImageFormatException($"{path} is not a managed assembly");
        Reader = _pe.GetMetadataReader();
        var definition = Reader.GetAssemblyDefinition();
        Name = Reader.GetString(definition.Name);
        Version = definition.Version.ToString();
        InformationalVersion = definition.GetCustomAttributes()
            .Select(Reader.GetCustomAttribute)
            .Where(a => Names.AttributeType(Reader, a) == "System.Reflection.AssemblyInformationalVersionAttribute")
            .Select(a => a.DecodeValue(SigProvider.Instance).FixedArguments.FirstOrDefault().Value as string)
            .FirstOrDefault();

        foreach (var handle in Reader.TypeDefinitions) _types[Names.Of(Reader, handle)] = handle;
        foreach (var handle in Reader.ExportedTypes)
        {
            var exported = Reader.GetExportedType(handle);
            if (!exported.IsForwarder && exported.Implementation.Kind != HandleKind.ExportedType) continue;
            var root = exported;
            while (root.Implementation.Kind == HandleKind.ExportedType) root = Reader.GetExportedType((ExportedTypeHandle)root.Implementation);
            var target = root.Implementation.Kind == HandleKind.AssemblyReference
                ? Reader.GetString(Reader.GetAssemblyReference((AssemblyReferenceHandle)root.Implementation).Name)
                : "another module";
            _forwarded[Names.Of(Reader, exported)] = target;
        }

        // Accessors carry their property's or event's [Obsolete]: that is where C# puts it.
        foreach (var typeHandle in Reader.TypeDefinitions)
        {
            var type = Reader.GetTypeDefinition(typeHandle);
            foreach (var propertyHandle in type.GetProperties())
            {
                var property = Reader.GetPropertyDefinition(propertyHandle);
                if (Obsolete(property.GetCustomAttributes()) is not { } note) continue;
                var accessors = property.GetAccessors();
                foreach (var accessor in new[] { accessors.Getter, accessors.Setter }.Concat(accessors.Others))
                    if (!accessor.IsNil) _accessorNotes[accessor] = note;
            }

            foreach (var eventHandle in type.GetEvents())
            {
                var @event = Reader.GetEventDefinition(eventHandle);
                if (Obsolete(@event.GetCustomAttributes()) is not { } note) continue;
                var accessors = @event.GetAccessors();
                foreach (var accessor in new[] { accessors.Adder, accessors.Remover, accessors.Raiser }.Concat(accessors.Others))
                    if (!accessor.IsNil) _accessorNotes[accessor] = note;
            }
        }
    }

    public string Path { get; }

    public string Name { get; }

    public string Version { get; }

    public string? InformationalVersion { get; }

    public MetadataReader Reader { get; }

    public bool TryType(string name, out TypeDefinitionHandle handle) => _types.TryGetValue(name, out handle);

    public string? ForwardedTo(string name) => _forwarded.GetValueOrDefault(name);

    /// <summary>Whether code outside the assembly may name the type (every enclosing type public too).</summary>
    public bool IsVisible(TypeDefinitionHandle handle)
    {
        var type = Reader.GetTypeDefinition(handle);
        var visibility = type.Attributes & TypeAttributes.VisibilityMask;
        var declaring = type.GetDeclaringType();
        if (declaring.IsNil) return visibility == TypeAttributes.Public;
        return visibility is TypeAttributes.NestedPublic or TypeAttributes.NestedFamily or TypeAttributes.NestedFamORAssem
            && IsVisible(declaring);
    }

    /// <summary>The type's own [Obsolete], else the nearest enclosing type's.</summary>
    public ObsoleteNote? TypeObsolete(TypeDefinitionHandle handle)
    {
        var type = Reader.GetTypeDefinition(handle);
        if (Obsolete(type.GetCustomAttributes()) is { } note) return note;
        var declaring = type.GetDeclaringType();
        return declaring.IsNil ? null : TypeObsolete(declaring);
    }

    public ObsoleteNote? MethodObsolete(MethodDefinitionHandle handle)
    {
        var method = Reader.GetMethodDefinition(handle);
        return Obsolete(method.GetCustomAttributes())
            ?? _accessorNotes.GetValueOrDefault(handle)
            ?? TypeObsolete(method.GetDeclaringType());
    }

    public ObsoleteNote? FieldObsolete(FieldDefinitionHandle handle)
    {
        var field = Reader.GetFieldDefinition(handle);
        return Obsolete(field.GetCustomAttributes()) ?? TypeObsolete(field.GetDeclaringType());
    }

    /// <summary>
    /// The type's base as an API type (definition and arguments), null when there is none
    /// or it lies outside the API (<c>System.Object</c>, a BCL collection).
    /// </summary>
    public (TypeDefinitionHandle Definition, IReadOnlyList<Sig> Arguments)? BaseOf(TypeDefinitionHandle handle, IReadOnlyList<Sig> arguments)
    {
        var baseType = Reader.GetTypeDefinition(handle).BaseType;
        return InApi(baseType, arguments);
    }

    /// <summary>The interfaces a type declares, as API definitions with arguments substituted.</summary>
    public IEnumerable<(TypeDefinitionHandle Definition, IReadOnlyList<Sig> Arguments)> InterfacesOf(TypeDefinitionHandle handle, IReadOnlyList<Sig> arguments)
    {
        foreach (var implementation in Reader.GetTypeDefinition(handle).GetInterfaceImplementations())
            if (InApi(Reader.GetInterfaceImplementation(implementation).Interface, arguments) is { } found) yield return found;
    }

    private (TypeDefinitionHandle, IReadOnlyList<Sig>)? InApi(EntityHandle handle, IReadOnlyList<Sig> arguments)
    {
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition:
                return ((TypeDefinitionHandle)handle, ImmutableArray<Sig>.Empty);
            case HandleKind.TypeSpecification:
                var spec = Reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(SigProvider.Instance, null);
                if (spec is GenericSig generic && TryType(generic.Definition.Name, out var definition))
                    return (definition, [.. generic.Arguments.Select(a => a.Substitute(arguments))]);
                return null;
            default:
                return null;
        }
    }

    public ObsoleteNote? Obsolete(CustomAttributeHandleCollection attributes)
    {
        foreach (var handle in attributes)
        {
            var attribute = Reader.GetCustomAttribute(handle);
            if (Names.AttributeType(Reader, attribute) != "System.ObsoleteAttribute") continue;
            var value = attribute.DecodeValue(SigProvider.Instance);
            var message = value.FixedArguments.Length > 0 ? value.FixedArguments[0].Value as string ?? "" : "";
            var isError = value.FixedArguments.Length > 1 && value.FixedArguments[1].Value is true;
            var diagnosticId = value.NamedArguments.FirstOrDefault(n => n.Name == "DiagnosticId").Value as string;
            return new ObsoleteNote(message, isError, diagnosticId);
        }

        return null;
    }

    public void Dispose() => _pe.Dispose();
}
