using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace EZPug.CssCompat;

/// <summary>
/// **What one assembly asks of the API**, read off its metadata: every type it names in
/// the API assembly, every member it calls or reads there (with how many IL instructions
/// use it), and every type of its own that derives from or implements an API type (so an
/// abstract member the API adds, which no plugin compiled against the old one overrides,
/// is a <c>TypeLoadException</c> found here instead of on a server).
/// </summary>
/// <remarks>
/// This is also the shape <c>plugins/vendor/binary-refs.json</c> records per assembly: a
/// binary's references are a pure function of its bytes, and those are pinned by a sha, so
/// the record is what lets <c>pnpm verify</c> judge a vendored binary with no network.
/// </remarks>
internal sealed record AssemblyReferences
{
    /// <summary>Where the assembly sat, relative to the tree it was read from.</summary>
    public required string File { get; init; }

    public required string Assembly { get; init; }

    /// <summary>The version of the API assembly its reference names: what it was compiled against.</summary>
    public required string BuiltAgainst { get; init; }

    public required List<TypeReferenceUse> Types { get; init; }

    public required List<MemberReferenceUse> Members { get; init; }

    public required List<Implementor> Implementors { get; init; }
}

/// <param name="Type">The type's full name, nested types with <c>+</c>, generics with their arity.</param>
/// <param name="Uses">IL instructions whose operand is the type (directly or inside a generic instantiation).</param>
internal sealed record TypeReferenceUse(string Type, int Uses);

/// <param name="Type">The open type the member is declared on as the reference names it.</param>
/// <param name="Kind"><c>method</c> or <c>field</c>.</param>
/// <param name="Signature">The signature as text, in the open type's generic parameters (<c>!0</c>).</param>
/// <param name="Uses">IL instructions that call, read or take the member.</param>
internal sealed record MemberReferenceUse(string Type, string Kind, string Name, string Signature, int Uses)
{
    public string Display => $"{Type}::{Name} {Signature}";
}

/// <summary>A generic or plain type as recorded: its open name and its arguments as text.</summary>
internal sealed record TypeShape(string Type, List<string> Arguments)
{
    public override string ToString() => Arguments.Count == 0 ? Type : $"{Type}<{string.Join(",", Arguments)}>";
}

/// <summary>
/// One of the assembly's own (non-abstract) types with an API type above it.
/// <see cref="Methods"/> is every instance virtual method in its own chain as
/// <c>name|signature</c>; <see cref="Explicit"/> every explicit implementation of an API
/// interface member as <c>Interface|name|signature</c>, in the interface's open parameters.
/// </summary>
internal sealed record Implementor(string Type, TypeShape? Base, List<TypeShape> Interfaces, List<string> Methods, List<string> Explicit);

internal static class ReferenceReader
{
    public const string DefaultApi = "CounterStrikeSharp.API";

    /// <summary>
    /// The references <paramref name="path"/> makes into <paramref name="api"/>, or null when
    /// it is not a managed assembly or does not reference the API at all.
    /// </summary>
    public static AssemblyReferences? Read(string path, string relativeName, string api = DefaultApi)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        if (!pe.HasMetadata) return null;
        var reader = pe.GetMetadataReader();
        if (!reader.IsAssembly) return null;
        string? builtAgainst = null;
        foreach (var handle in reader.AssemblyReferences)
        {
            var reference = reader.GetAssemblyReference(handle);
            if (reader.GetString(reference.Name) == api) builtAgainst = reference.Version.ToString();
        }

        if (builtAgainst is null) return null;

        bool InApi(TypeReferenceHandle handle) => Names.ScopeAssembly(reader, handle) == api;

        // IL uses, counted per referenced row.
        var typeUses = new Dictionary<TypeReferenceHandle, int>();
        var memberUses = new Dictionary<MemberReferenceHandle, int>();
        foreach (var methodHandle in reader.MethodDefinitions)
        {
            var method = reader.GetMethodDefinition(methodHandle);
            if (method.RelativeVirtualAddress == 0) continue;
            var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes();
            if (il is null) continue;
            foreach (var token in Il.Tokens(il))
            {
                var entity = MetadataTokens.EntityHandle(token);
                Count(reader, entity, typeUses, memberUses);
            }
        }

        var types = new List<TypeReferenceUse>();
        foreach (var handle in reader.TypeReferences)
        {
            if (!InApi(handle)) continue;
            types.Add(new TypeReferenceUse(Names.Of(reader, handle), typeUses.GetValueOrDefault(handle)));
        }

        var members = new List<MemberReferenceUse>();
        foreach (var handle in reader.MemberReferences)
        {
            var member = reader.GetMemberReference(handle);
            var parent = OpenApiType(reader, member.Parent, InApi);
            if (parent is null) continue;
            var kind = member.GetKind();
            var signature = kind == MemberReferenceKind.Method
                ? Signatures.Text(member.DecodeMethodSignature(SigProvider.Instance, null))
                : member.DecodeFieldSignature(SigProvider.Instance, null).ToString();
            members.Add(new MemberReferenceUse(
                parent,
                kind == MemberReferenceKind.Method ? "method" : "field",
                reader.GetString(member.Name),
                signature,
                memberUses.GetValueOrDefault(handle)));
        }

        return new AssemblyReferences
        {
            File = relativeName,
            Assembly = reader.GetString(reader.GetAssemblyDefinition().Name),
            BuiltAgainst = builtAgainst,
            Types = [.. types.OrderBy(t => t.Type, StringComparer.Ordinal)],
            Members = [.. Merge(members).OrderBy(m => m.Display, StringComparer.Ordinal)],
            Implementors = [.. Implementors(reader, InApi).OrderBy(i => i.Type, StringComparer.Ordinal)],
        };
    }

    /// <summary>The same member referenced twice (two TypeSpecs of one generic) is one reference with both counts.</summary>
    private static IEnumerable<MemberReferenceUse> Merge(IEnumerable<MemberReferenceUse> members) =>
        members
            .GroupBy(m => (m.Type, m.Kind, m.Name, m.Signature))
            .Select(g => g.First() with { Uses = g.Sum(m => m.Uses) });

    private static void Count(
        MetadataReader reader,
        EntityHandle entity,
        Dictionary<TypeReferenceHandle, int> typeUses,
        Dictionary<MemberReferenceHandle, int> memberUses)
    {
        switch (entity.Kind)
        {
            case HandleKind.MemberReference:
                var handle = (MemberReferenceHandle)entity;
                memberUses[handle] = memberUses.GetValueOrDefault(handle) + 1;
                break;
            case HandleKind.MethodSpecification:
                Count(reader, reader.GetMethodSpecification((MethodSpecificationHandle)entity).Method, typeUses, memberUses);
                break;
            case HandleKind.TypeReference:
                var type = (TypeReferenceHandle)entity;
                typeUses[type] = typeUses.GetValueOrDefault(type) + 1;
                break;
            case HandleKind.TypeSpecification:
                foreach (var inner in TypeReferencesIn(reader, (TypeSpecificationHandle)entity))
                    typeUses[inner] = typeUses.GetValueOrDefault(inner) + 1;
                break;
        }
    }

    /// <summary>Every type reference a type specification's blob names (an instantiation's definition and arguments).</summary>
    private static IEnumerable<TypeReferenceHandle> TypeReferencesIn(MetadataReader reader, TypeSpecificationHandle handle)
    {
        var blob = reader.GetBlobReader(reader.GetTypeSpecification(handle).Signature);
        var found = new List<TypeReferenceHandle>();
        try
        {
            new SignatureDecoder<int, object?>(new Collector(found), reader, null).DecodeType(ref blob);
        }
        catch (BadImageFormatException)
        {
            // A blob we cannot walk is counted as nothing; the reference itself is still checked.
        }

        return found;
    }

    /// <summary>The open API type a member reference's parent names, or null when the parent is not the API's.</summary>
    internal static string? OpenApiType(MetadataReader reader, EntityHandle parent, Func<TypeReferenceHandle, bool> inApi)
    {
        switch (parent.Kind)
        {
            case HandleKind.TypeReference:
                var reference = (TypeReferenceHandle)parent;
                return inApi(reference) ? Names.Of(reader, reference) : null;
            case HandleKind.TypeSpecification:
                var spec = reader.GetTypeSpecification((TypeSpecificationHandle)parent).DecodeSignature(new HandleProvider(), null);
                return spec is { } definition && definition.Kind == HandleKind.TypeReference && inApi((TypeReferenceHandle)definition)
                    ? Names.Of(reader, (TypeReferenceHandle)definition)
                    : null;
            default:
                return null;
        }
    }

    private static IEnumerable<Implementor> Implementors(MetadataReader reader, Func<TypeReferenceHandle, bool> inApi)
    {
        bool RootedInApi(EntityHandle handle) => handle.Kind switch
        {
            HandleKind.TypeReference => inApi((TypeReferenceHandle)handle),
            HandleKind.TypeSpecification => OpenApiType(reader, handle, inApi) is not null,
            _ => false,
        };

        TypeShape Shape(EntityHandle handle)
        {
            var sig = handle.Kind switch
            {
                HandleKind.TypeReference => SigProvider.Instance.GetTypeFromReference(reader, (TypeReferenceHandle)handle, 0),
                HandleKind.TypeSpecification => reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(SigProvider.Instance, null),
                _ => SigProvider.Instance.GetTypeFromDefinition(reader, (TypeDefinitionHandle)handle, 0),
            };
            return sig is GenericSig generic
                ? new TypeShape(generic.Definition.Name, [.. generic.Arguments.Select(a => a.ToString())])
                : new TypeShape(sig.ToString(), []);
        }

        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            var attributes = type.Attributes;
            if ((attributes & TypeAttributes.Interface) != 0 || (attributes & TypeAttributes.Abstract) != 0) continue;
            if (type.GetGenericParameters().Count > 0) continue;
            if (reader.GetString(type.Name).StartsWith('<')) continue;

            TypeShape? apiBase = null;
            var interfaces = new List<TypeShape>();
            var methods = new SortedSet<string>(StringComparer.Ordinal);
            var explicitImpls = new SortedSet<string>(StringComparer.Ordinal);
            var generic = false;
            var current = handle;
            while (true)
            {
                var definition = reader.GetTypeDefinition(current);
                if (definition.GetGenericParameters().Count > 0) generic = true;
                foreach (var implementation in definition.GetInterfaceImplementations())
                {
                    var iface = reader.GetInterfaceImplementation(implementation).Interface;
                    if (RootedInApi(iface)) interfaces.Add(Shape(iface));
                }

                foreach (var methodHandle in definition.GetMethods())
                {
                    var method = reader.GetMethodDefinition(methodHandle);
                    if ((method.Attributes & MethodAttributes.Virtual) == 0 || (method.Attributes & MethodAttributes.Static) != 0) continue;
                    methods.Add($"{reader.GetString(method.Name)}|{Signatures.Text(method.DecodeSignature(SigProvider.Instance, null))}");
                }

                foreach (var implHandle in definition.GetMethodImplementations())
                {
                    var declaration = reader.GetMethodImplementation(implHandle).MethodDeclaration;
                    if (declaration.Kind != HandleKind.MemberReference) continue;
                    var member = reader.GetMemberReference((MemberReferenceHandle)declaration);
                    var owner = OpenApiType(reader, member.Parent, inApi);
                    if (owner is null) continue;
                    explicitImpls.Add($"{owner}|{reader.GetString(member.Name)}|{Signatures.Text(member.DecodeMethodSignature(SigProvider.Instance, null))}");
                }

                var baseType = definition.BaseType;
                if (baseType.IsNil) break;
                if (baseType.Kind == HandleKind.TypeDefinition)
                {
                    current = (TypeDefinitionHandle)baseType;
                    continue;
                }

                if (RootedInApi(baseType)) apiBase = Shape(baseType);
                break;
            }

            // A generic type of ours somewhere up the chain names its methods in its own
            // parameters; matching those to the API's would be guessing, so it is not judged.
            if (generic || (apiBase is null && interfaces.Count == 0)) continue;
            yield return new Implementor(Names.Of(reader, handle), apiBase, interfaces, [.. methods], [.. explicitImpls]);
        }
    }

    /// <summary>Collects type references out of a signature blob.</summary>
    private sealed class Collector(List<TypeReferenceHandle> found) : ISignatureTypeProvider<int, object?>
    {
        public int GetArrayType(int elementType, ArrayShape shape) => 0;
        public int GetByReferenceType(int elementType) => 0;
        public int GetFunctionPointerType(MethodSignature<int> signature) => 0;
        public int GetGenericInstantiation(int genericType, System.Collections.Immutable.ImmutableArray<int> typeArguments) => 0;
        public int GetGenericMethodParameter(object? genericContext, int index) => 0;
        public int GetGenericTypeParameter(object? genericContext, int index) => 0;
        public int GetModifiedType(int modifier, int unmodifiedType, bool isRequired) => 0;
        public int GetPinnedType(int elementType) => 0;
        public int GetPointerType(int elementType) => 0;
        public int GetPrimitiveType(PrimitiveTypeCode typeCode) => 0;
        public int GetSZArrayType(int elementType) => 0;
        public int GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => 0;

        public int GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            found.Add(handle);
            return 0;
        }

        public int GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) => 0;
    }

    /// <summary>Decodes a type specification down to the handle of its generic definition (null for anything else).</summary>
    private sealed class HandleProvider : ISignatureTypeProvider<EntityHandle?, object?>
    {
        public EntityHandle? GetArrayType(EntityHandle? elementType, ArrayShape shape) => null;
        public EntityHandle? GetByReferenceType(EntityHandle? elementType) => null;
        public EntityHandle? GetFunctionPointerType(MethodSignature<EntityHandle?> signature) => null;
        public EntityHandle? GetGenericInstantiation(EntityHandle? genericType, System.Collections.Immutable.ImmutableArray<EntityHandle?> typeArguments) => genericType;
        public EntityHandle? GetGenericMethodParameter(object? genericContext, int index) => null;
        public EntityHandle? GetGenericTypeParameter(object? genericContext, int index) => null;
        public EntityHandle? GetModifiedType(EntityHandle? modifier, EntityHandle? unmodifiedType, bool isRequired) => unmodifiedType;
        public EntityHandle? GetPinnedType(EntityHandle? elementType) => null;
        public EntityHandle? GetPointerType(EntityHandle? elementType) => null;
        public EntityHandle? GetPrimitiveType(PrimitiveTypeCode typeCode) => null;
        public EntityHandle? GetSZArrayType(EntityHandle? elementType) => null;
        public EntityHandle? GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => handle;
        public EntityHandle? GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => handle;
        public EntityHandle? GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) => null;
    }
}

/// <summary>The metadata tokens an IL stream names, one per instruction that carries one.</summary>
internal static class Il
{
    private static readonly OperandType?[] OneByte = new OperandType?[256];
    private static readonly OperandType?[] TwoByte = new OperandType?[256];

    static Il()
    {
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is not OpCode code) continue;
            var value = (ushort)code.Value;
            if (code.Size == 1) OneByte[value] = code.OperandType;
            else if ((value >> 8) == 0xFE) TwoByte[value & 0xFF] = code.OperandType;
        }
    }

    public static IEnumerable<int> Tokens(byte[] il)
    {
        var position = 0;
        while (position < il.Length)
        {
            OperandType? operand;
            if (il[position] == 0xFE)
            {
                if (position + 1 >= il.Length) yield break;
                operand = TwoByte[il[position + 1]];
                position += 2;
            }
            else
            {
                operand = OneByte[il[position]];
                position += 1;
            }

            // An opcode the table does not know means the stream is not one we can walk.
            if (operand is null) yield break;
            switch (operand.Value)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    position += 1;
                    break;
                case OperandType.InlineVar:
                    position += 2;
                    break;
                case OperandType.InlineField:
                case OperandType.InlineMethod:
                case OperandType.InlineTok:
                case OperandType.InlineType:
                    if (position + 4 > il.Length) yield break;
                    yield return BitConverter.ToInt32(il, position);
                    position += 4;
                    break;
                case OperandType.InlineSwitch:
                    if (position + 4 > il.Length) yield break;
                    var count = BitConverter.ToInt32(il, position);
                    position += 4 + (4 * count);
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    position += 8;
                    break;
                default:
                    // InlineBrTarget, InlineI, InlineSig, InlineString, ShortInlineR
                    position += 4;
                    break;
            }
        }
    }
}
