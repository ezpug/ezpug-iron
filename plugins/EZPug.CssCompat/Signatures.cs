using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Text;

namespace EZPug.CssCompat;

/// <summary>
/// A type as a signature names it, assembly-free: two assemblies agree on a member when
/// the text of its signature is the same on both sides, which is how the runtime binds a
/// <c>MemberRef</c> too (name, then the signature blob, compared structurally).
/// </summary>
internal abstract record Sig
{
    /// <summary>The same shape with the declaring type's generic parameters (<c>!n</c>) replaced.</summary>
    public abstract Sig Substitute(IReadOnlyList<Sig> typeArguments);
}

/// <summary>A named type, <c>Namespace.Outer+Inner`1</c>, or a primitive's keyword.</summary>
internal sealed record NamedSig(string Name) : Sig
{
    public override Sig Substitute(IReadOnlyList<Sig> typeArguments) => this;

    public override string ToString() => Name;
}

internal sealed record GenericSig(NamedSig Definition, ImmutableArray<Sig> Arguments) : Sig
{
    public override Sig Substitute(IReadOnlyList<Sig> typeArguments) =>
        new GenericSig(Definition, [.. Arguments.Select(a => a.Substitute(typeArguments))]);

    public override string ToString() => $"{Definition}<{string.Join(",", Arguments)}>";

    // Records compare an ImmutableArray by reference; a signature is compared by its text.
    public bool Equals(GenericSig? other) => other is not null && ToString() == other.ToString();

    public override int GetHashCode() => ToString().GetHashCode(StringComparison.Ordinal);
}

/// <summary><c>!n</c> (the type's) or <c>!!n</c> (the method's).</summary>
internal sealed record ParameterSig(int Index, bool OfMethod) : Sig
{
    public override Sig Substitute(IReadOnlyList<Sig> typeArguments) =>
        !OfMethod && Index < typeArguments.Count ? typeArguments[Index] : this;

    public override string ToString() => OfMethod ? $"!!{Index}" : $"!{Index}";
}

/// <summary>An array, a by-ref, a pointer, a pinned local: the inner type and a suffix.</summary>
internal sealed record WrappedSig(Sig Inner, string Suffix) : Sig
{
    public override Sig Substitute(IReadOnlyList<Sig> typeArguments) => new WrappedSig(Inner.Substitute(typeArguments), Suffix);

    public override string ToString() => $"{Inner}{Suffix}";
}

/// <summary><c>modreq</c>/<c>modopt</c>: part of the signature the runtime matches (an <c>in</c> parameter's, an init accessor's).</summary>
internal sealed record ModifiedSig(Sig Inner, Sig Modifier, bool Required) : Sig
{
    public override Sig Substitute(IReadOnlyList<Sig> typeArguments) =>
        new ModifiedSig(Inner.Substitute(typeArguments), Modifier.Substitute(typeArguments), Required);

    public override string ToString() => $"{Inner} {(Required ? "modreq" : "modopt")}({Modifier})";
}

internal sealed record FunctionPointerSig(MethodSignature<Sig> Signature) : Sig
{
    public override Sig Substitute(IReadOnlyList<Sig> typeArguments) =>
        new FunctionPointerSig(Signatures.Substitute(Signature, typeArguments));

    public override string ToString() => $"method {Signatures.Text(Signature)}";

    public bool Equals(FunctionPointerSig? other) => other is not null && ToString() == other.ToString();

    public override int GetHashCode() => ToString().GetHashCode(StringComparison.Ordinal);
}

/// <summary>The decoder System.Reflection.Metadata drives, for either side of the comparison.</summary>
internal sealed class SigProvider : ISignatureTypeProvider<Sig, object?>, ICustomAttributeTypeProvider<Sig>
{
    public static readonly SigProvider Instance = new();

    public Sig GetPrimitiveType(PrimitiveTypeCode typeCode) => new NamedSig(typeCode switch
    {
        PrimitiveTypeCode.Boolean => "bool",
        PrimitiveTypeCode.Byte => "byte",
        PrimitiveTypeCode.Char => "char",
        PrimitiveTypeCode.Double => "double",
        PrimitiveTypeCode.Int16 => "short",
        PrimitiveTypeCode.Int32 => "int",
        PrimitiveTypeCode.Int64 => "long",
        PrimitiveTypeCode.IntPtr => "nint",
        PrimitiveTypeCode.Object => "object",
        PrimitiveTypeCode.SByte => "sbyte",
        PrimitiveTypeCode.Single => "float",
        PrimitiveTypeCode.String => "string",
        PrimitiveTypeCode.TypedReference => "typedref",
        PrimitiveTypeCode.UInt16 => "ushort",
        PrimitiveTypeCode.UInt32 => "uint",
        PrimitiveTypeCode.UInt64 => "ulong",
        PrimitiveTypeCode.UIntPtr => "nuint",
        PrimitiveTypeCode.Void => "void",
        _ => $"primitive{(int)typeCode}",
    });

    public Sig GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
        new NamedSig(Names.Of(reader, handle));

    public Sig GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
        new NamedSig(Names.Of(reader, handle));

    public Sig GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
        reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

    public Sig GetSZArrayType(Sig elementType) => new WrappedSig(elementType, "[]");

    public Sig GetArrayType(Sig elementType, ArrayShape shape) => new WrappedSig(elementType, $"[{new string(',', Math.Max(0, shape.Rank - 1))}]");

    public Sig GetByReferenceType(Sig elementType) => new WrappedSig(elementType, "&");

    public Sig GetPointerType(Sig elementType) => new WrappedSig(elementType, "*");

    public Sig GetPinnedType(Sig elementType) => new WrappedSig(elementType, " pinned");

    public Sig GetGenericInstantiation(Sig genericType, ImmutableArray<Sig> typeArguments) =>
        new GenericSig(genericType as NamedSig ?? new NamedSig(genericType.ToString()), typeArguments);

    public Sig GetGenericTypeParameter(object? genericContext, int index) => new ParameterSig(index, OfMethod: false);

    public Sig GetGenericMethodParameter(object? genericContext, int index) => new ParameterSig(index, OfMethod: true);

    public Sig GetModifiedType(Sig modifier, Sig unmodifiedType, bool isRequired) => new ModifiedSig(unmodifiedType, modifier, isRequired);

    public Sig GetFunctionPointerType(MethodSignature<Sig> signature) => new FunctionPointerSig(signature);

    // Custom attributes: only ObsoleteAttribute's arguments are ever read (string, bool).
    public Sig GetSystemType() => new NamedSig("System.Type");

    public bool IsSystemType(Sig type) => type is NamedSig { Name: "System.Type" };

    public Sig GetTypeFromSerializedName(string name) => new NamedSig(name);

    public PrimitiveTypeCode GetUnderlyingEnumType(Sig type) => PrimitiveTypeCode.Int32;
}

internal static class Signatures
{
    /// <summary>A method signature as text: <c>instance &lt;1&gt; void (string, !!0)</c>.</summary>
    public static string Text(MethodSignature<Sig> signature)
    {
        var text = new StringBuilder();
        if (signature.Header.IsInstance) text.Append("instance ");
        if (signature.GenericParameterCount > 0) text.Append('<').Append(signature.GenericParameterCount).Append("> ");
        text.Append(signature.ReturnType).Append(" (").Append(string.Join(", ", signature.ParameterTypes)).Append(')');
        return text.ToString();
    }

    public static MethodSignature<Sig> Substitute(MethodSignature<Sig> signature, IReadOnlyList<Sig> typeArguments) =>
        typeArguments.Count == 0
            ? signature
            : new MethodSignature<Sig>(
                signature.Header,
                signature.ReturnType.Substitute(typeArguments),
                signature.RequiredParameterCount,
                signature.GenericParameterCount,
                [.. signature.ParameterTypes.Select(p => p.Substitute(typeArguments))]);
}

internal static class Names
{
    public static string Of(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var type = reader.GetTypeDefinition(handle);
        var name = reader.GetString(type.Name);
        var declaring = type.GetDeclaringType();
        if (!declaring.IsNil) return $"{Of(reader, declaring)}+{name}";
        var ns = reader.GetString(type.Namespace);
        return ns.Length == 0 ? name : $"{ns}.{name}";
    }

    public static string Of(MetadataReader reader, TypeReferenceHandle handle)
    {
        var type = reader.GetTypeReference(handle);
        var name = reader.GetString(type.Name);
        if (type.ResolutionScope.Kind == HandleKind.TypeReference)
            return $"{Of(reader, (TypeReferenceHandle)type.ResolutionScope)}+{name}";
        var ns = reader.GetString(type.Namespace);
        return ns.Length == 0 ? name : $"{ns}.{name}";
    }

    public static string Of(MetadataReader reader, ExportedType type)
    {
        var name = reader.GetString(type.Name);
        if (type.Implementation.Kind == HandleKind.ExportedType)
            return $"{Of(reader, reader.GetExportedType((ExportedTypeHandle)type.Implementation))}+{name}";
        var ns = reader.GetString(type.Namespace);
        return ns.Length == 0 ? name : $"{ns}.{name}";
    }

    /// <summary>The assembly a type reference finally points into, or null for one of this module's own.</summary>
    public static string? ScopeAssembly(MetadataReader reader, TypeReferenceHandle handle)
    {
        var scope = reader.GetTypeReference(handle).ResolutionScope;
        while (scope.Kind == HandleKind.TypeReference) scope = reader.GetTypeReference((TypeReferenceHandle)scope).ResolutionScope;
        return scope.Kind == HandleKind.AssemblyReference
            ? reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name)
            : null;
    }

    /// <summary>The name of a custom attribute's type, whichever table its constructor sits in.</summary>
    public static string? AttributeType(MetadataReader reader, CustomAttribute attribute)
    {
        EntityHandle parent;
        switch (attribute.Constructor.Kind)
        {
            case HandleKind.MemberReference:
                parent = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
                break;
            case HandleKind.MethodDefinition:
                parent = reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType();
                break;
            default:
                return null;
        }

        return parent.Kind switch
        {
            HandleKind.TypeReference => Of(reader, (TypeReferenceHandle)parent),
            HandleKind.TypeDefinition => Of(reader, (TypeDefinitionHandle)parent),
            _ => null,
        };
    }
}
