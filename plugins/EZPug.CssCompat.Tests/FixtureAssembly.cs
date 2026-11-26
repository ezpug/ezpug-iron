using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace EZPug.CssCompat.Tests;

/// <summary>
/// **An assembly written row by row** with <see cref="MetadataBuilder"/>, so a test can name
/// a member that does not exist (no compiler would let it) and an API whose surface it
/// decides. Bodies are <c>ret</c>-shaped: nothing here is ever loaded, only read.
/// </summary>
internal sealed class FixtureAssembly
{
    private readonly MetadataBuilder _md = new();
    private readonly BlobBuilder _il = new();
    private readonly MethodBodyStreamEncoder _bodies;
    private readonly AssemblyReferenceHandle _runtime;

    public FixtureAssembly(string name, Version version)
    {
        _bodies = new MethodBodyStreamEncoder(_il);
        _md.AddModule(0, _md.GetOrAddString($"{name}.dll"), _md.GetOrAddGuid(Guid.NewGuid()), default, default);
        _md.AddAssembly(_md.GetOrAddString(name), version, default, default, 0, AssemblyHashAlgorithm.Sha1);
        _runtime = Reference("System.Runtime", new Version(8, 0, 0, 0));
        Object = TypeRef(_runtime, "System", "Object");
        ObsoleteAttribute = TypeRef(_runtime, "System", "ObsoleteAttribute");
        // <Module>, row 1 of TypeDef.
        _md.AddTypeDefinition(0, default, _md.GetOrAddString("<Module>"), default, NextField(), NextMethod());
    }

    public TypeReferenceHandle Object { get; }

    public TypeReferenceHandle ObsoleteAttribute { get; }

    public AssemblyReferenceHandle Reference(string name, Version version) =>
        _md.AddAssemblyReference(_md.GetOrAddString(name), version, default, default, 0, default);

    public TypeReferenceHandle TypeRef(EntityHandle scope, string ns, string name) =>
        _md.AddTypeReference(scope, ns.Length == 0 ? default : _md.GetOrAddString(ns), _md.GetOrAddString(name));

    /// <summary>A generic instantiation <c>Definition&lt;arguments&gt;</c> as a TypeSpec.</summary>
    public TypeSpecificationHandle Instantiation(EntityHandle definition, params Action<SignatureTypeEncoder>[] arguments)
    {
        var blob = new BlobBuilder();
        var generic = new BlobEncoder(blob).TypeSpecificationSignature().GenericInstantiation(definition, arguments.Length, isValueType: false);
        foreach (var argument in arguments) argument(generic.AddArgument());
        return _md.AddTypeSpecification(_md.GetOrAddBlob(blob));
    }

    public MemberReferenceHandle MethodRef(EntityHandle parent, string name, bool instance, Action<ReturnTypeEncoder> returns, params Action<SignatureTypeEncoder>[] parameters) =>
        _md.AddMemberReference(parent, _md.GetOrAddString(name), MethodSignature(instance, 0, returns, parameters));

    public MemberReferenceHandle FieldRef(EntityHandle parent, string name, Action<SignatureTypeEncoder> type)
    {
        var blob = new BlobBuilder();
        type(new BlobEncoder(blob).FieldSignature());
        return _md.AddMemberReference(parent, _md.GetOrAddString(name), _md.GetOrAddBlob(blob));
    }

    /// <summary>
    /// A type and its members, in one go (the metadata wants a type's methods contiguous).
    /// <paramref name="interfaces"/> and <paramref name="obsolete"/> are attached after.
    /// </summary>
    public TypeDefinitionHandle Type(
        string ns,
        string name,
        TypeAttributes attributes,
        EntityHandle baseType,
        IEnumerable<MethodSpec>? methods = null,
        IEnumerable<FieldSpec>? fields = null,
        IEnumerable<EntityHandle>? interfaces = null,
        string? obsolete = null,
        int genericParameters = 0)
    {
        var fieldList = NextField();
        foreach (var field in fields ?? [])
        {
            var blob = new BlobBuilder();
            field.Type(new BlobEncoder(blob).FieldSignature());
            _md.AddFieldDefinition(field.Attributes, _md.GetOrAddString(field.Name), _md.GetOrAddBlob(blob));
        }

        var methodList = NextMethod();
        var defined = new List<(MethodDefinitionHandle Handle, MethodSpec Spec)>();
        foreach (var method in methods ?? [])
        {
            var bodyOffset = -1;
            if ((method.Attributes & MethodAttributes.Abstract) == 0)
            {
                var code = new InstructionEncoder(new BlobBuilder());
                foreach (var call in method.Calls)
                {
                    code.OpCode(call.OpCode);
                    code.Token(call.Token);
                }

                code.OpCode(ILOpCode.Ret);
                bodyOffset = _bodies.AddMethodBody(code, maxStack: 8);
            }

            var handle = _md.AddMethodDefinition(
                method.Attributes,
                MethodImplAttributes.IL,
                _md.GetOrAddString(method.Name),
                MethodSignature(method.Instance, method.GenericParameters, method.Returns, method.Parameters),
                bodyOffset,
                default);
            defined.Add((handle, method));
        }

        var type = _md.AddTypeDefinition(attributes, ns.Length == 0 ? default : _md.GetOrAddString(ns), _md.GetOrAddString(name), baseType, fieldList, methodList);
        for (var i = 0; i < genericParameters; i++)
            _md.AddGenericParameter(type, GenericParameterAttributes.None, _md.GetOrAddString($"T{i}"), i);
        foreach (var (handle, spec) in defined)
        {
            for (var i = 0; i < spec.GenericParameters; i++)
                _md.AddGenericParameter(handle, GenericParameterAttributes.None, _md.GetOrAddString($"M{i}"), i);
            if (spec.Obsolete is { } message) Obsolete(handle, message);
            if (spec.Implements is { } declaration) _md.AddMethodImplementation(type, handle, declaration);
        }

        foreach (var iface in interfaces ?? []) _md.AddInterfaceImplementation(type, iface);
        if (obsolete is not null) Obsolete(type, obsolete);
        return type;
    }

    /// <summary>A property over an existing getter, so [Obsolete] can sit where C# puts it.</summary>
    public void Property(TypeDefinitionHandle owner, string name, MethodDefinitionHandle getter, Action<SignatureTypeEncoder> type, string? obsolete = null)
    {
        var blob = new BlobBuilder();
        new BlobEncoder(blob).PropertySignature(isInstanceProperty: true).Parameters(0, out var returnType, out _);
        type(returnType.Type());
        var property = _md.AddProperty(PropertyAttributes.None, _md.GetOrAddString(name), _md.GetOrAddBlob(blob));
        _md.AddPropertyMap(owner, property);
        _md.AddMethodSemantics(property, MethodSemanticsAttributes.Getter, getter);
        if (obsolete is not null) Obsolete(property, obsolete);
    }

    /// <summary>The handle the n-th method (0-based) of the most recently defined type got.</summary>
    public static MethodDefinitionHandle MethodHandle(int row) => MetadataTokens.MethodDefinitionHandle(row);

    public int MethodCount => _md.GetRowCount(TableIndex.MethodDef);

    /// <summary>The handle the next <see cref="Type"/> call will get, for a signature that names its own type.</summary>
    public TypeDefinitionHandle NextType() => MetadataTokens.TypeDefinitionHandle(_md.GetRowCount(TableIndex.TypeDef) + 1);

    private void Obsolete(EntityHandle target, string message)
    {
        var ctor = MethodRef(ObsoleteAttribute, ".ctor", instance: true, r => r.Void(), p => p.String());
        var blob = new BlobBuilder();
        new BlobEncoder(blob).CustomAttributeSignature(
            fixedArguments => fixedArguments.AddArgument().Scalar().Constant(message),
            namedArguments => namedArguments.Count(0));
        _md.AddCustomAttribute(target, ctor, _md.GetOrAddBlob(blob));
    }

    private BlobHandle MethodSignature(bool instance, int genericParameters, Action<ReturnTypeEncoder> returns, Action<SignatureTypeEncoder>[] parameters)
    {
        var blob = new BlobBuilder();
        new BlobEncoder(blob)
            .MethodSignature(SignatureCallingConvention.Default, genericParameters, instance)
            .Parameters(parameters.Length, out var returnType, out var parameterTypes);
        returns(returnType);
        foreach (var parameter in parameters) parameter(parameterTypes.AddParameter().Type());
        return _md.GetOrAddBlob(blob);
    }

    private FieldDefinitionHandle NextField() => MetadataTokens.FieldDefinitionHandle(_md.GetRowCount(TableIndex.Field) + 1);

    private MethodDefinitionHandle NextMethod() => MetadataTokens.MethodDefinitionHandle(_md.GetRowCount(TableIndex.MethodDef) + 1);

    /// <summary>Writes the assembly as a DLL under <paramref name="directory"/> and returns its path.</summary>
    public string Save(string directory, string fileName)
    {
        var pe = new ManagedPEBuilder(
            PEHeaderBuilder.CreateLibraryHeader(),
            new MetadataRootBuilder(_md),
            _il);
        var image = new BlobBuilder();
        pe.Serialize(image);
        Directory.CreateDirectory(directory);
        var path = System.IO.Path.Combine(directory, fileName);
        using var stream = File.Create(path);
        image.WriteContentTo(stream);
        return path;
    }
}

internal sealed record MethodSpec(string Name, MethodAttributes Attributes, bool Instance, Action<ReturnTypeEncoder> Returns, params Action<SignatureTypeEncoder>[] Parameters)
{
    /// <summary>Instructions emitted before the <c>ret</c>: an opcode and the token it takes.</summary>
    public IReadOnlyList<(ILOpCode OpCode, EntityHandle Token)> Calls { get; init; } = [];

    public string? Obsolete { get; init; }

    public int GenericParameters { get; init; }

    /// <summary>An explicit implementation: the interface member this method implements (a MethodImpl row).</summary>
    public EntityHandle? Implements { get; init; }
}

internal sealed record FieldSpec(string Name, FieldAttributes Attributes, Action<SignatureTypeEncoder> Type);

internal static class Attrs
{
    public const MethodAttributes PublicStatic = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig;
    public const MethodAttributes PublicInstance = MethodAttributes.Public | MethodAttributes.HideBySig;
    public const MethodAttributes PublicVirtual = MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.Virtual | MethodAttributes.NewSlot;
    public const MethodAttributes PublicAbstract = PublicVirtual | MethodAttributes.Abstract;
    public const MethodAttributes Override = MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.Virtual;
    public const MethodAttributes PrivateExplicit = MethodAttributes.Private | MethodAttributes.HideBySig | MethodAttributes.Virtual | MethodAttributes.NewSlot | MethodAttributes.Final;
    public const TypeAttributes PublicClass = TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.BeforeFieldInit;
    public const TypeAttributes PublicAbstractClass = PublicClass | TypeAttributes.Abstract;
    public const TypeAttributes PublicInterface = TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract;
}
