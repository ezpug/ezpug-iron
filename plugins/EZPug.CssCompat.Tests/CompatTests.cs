using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text.Json.Nodes;
using Xunit;

namespace EZPug.CssCompat.Tests;

/// <summary>
/// **The check bites** (decision 39 as amended 2026-11-26): a plugin assembly that names a
/// member, a type or a signature the API does not have is red, one that calls an
/// <c>[Obsolete]</c> member is green with the use counted, and a type that inherits an
/// abstract API member it does not override is red. The API and the plugins are written
/// by <see cref="FixtureAssembly"/>, never the pinned CounterStrikeSharp, so a follow that
/// moves the pin cannot turn these red (the pins drill's rule, docs/operations.md).
/// </summary>
public sealed class CompatTests : IDisposable
{
    private const string ApiName = "CounterStrikeSharp.API";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "css-compat-tests", Guid.NewGuid().ToString("N"));
    private readonly string _api;

    public CompatTests() => _api = WriteApi();

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    /// <summary>
    /// The API as "2.0": <c>Fake.Cvar</c> obsolete as a type, <c>Fake.Kept</c> with a public,
    /// a private and an obsolete-property member and a field, a generic <c>Box`1</c>, a
    /// <c>Derived</c> whose member lives on its <c>Base</c>, an abstract <c>BasePlugin</c>
    /// and a generic interface <c>IConfig`1</c>.
    /// </summary>
    private string WriteApi()
    {
        var asm = new FixtureAssembly(ApiName, new Version(2, 0, 0, 0));
        var cvar = asm.NextType();
        asm.Type("Fake", "Cvar", Attrs.PublicClass, asm.Object, obsolete: "Use Cvar<T> instead.", methods:
        [
            new MethodSpec("Find", Attrs.PublicStatic, false, r => r.Type().Type(cvar, false), p => p.String()),
        ]);

        var firstKept = asm.MethodCount + 1;
        var kept = asm.Type("Fake", "Kept", Attrs.PublicClass, asm.Object,
            methods:
            [
                new MethodSpec("Here", Attrs.PublicStatic, false, r => r.Void()),
                new MethodSpec("Takes", Attrs.PublicStatic, false, r => r.Void(), p => p.Int32()),
                new MethodSpec("Secret", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, false, r => r.Void()),
                new MethodSpec("get_Label", Attrs.PublicInstance | MethodAttributes.SpecialName, true, r => r.Type().String()),
                new MethodSpec("Old", Attrs.PublicStatic, false, r => r.Void()) { Obsolete = "Call Here." },
            ],
            fields: [new FieldSpec("Count", FieldAttributes.Public, t => t.Int32())]);
        asm.Property(kept, "Label", FixtureAssembly.MethodHandle(firstKept + 3), t => t.String(), obsolete: "Read Title.");

        asm.Type("Fake", "Box`1", Attrs.PublicClass, asm.Object, genericParameters: 1, methods:
        [
            new MethodSpec("get_Value", Attrs.PublicInstance, true, r => r.Type().GenericTypeParameter(0)),
        ]);

        var baseType = asm.Type("Fake", "Base", Attrs.PublicClass, asm.Object, methods:
        [
            new MethodSpec("Inherited", Attrs.PublicInstance, true, r => r.Void()),
        ]);
        asm.Type("Fake", "Derived", Attrs.PublicClass, baseType);

        asm.Type("Fake", "BasePlugin", Attrs.PublicAbstractClass, asm.Object, methods:
        [
            new MethodSpec("get_ModuleName", Attrs.PublicAbstract | MethodAttributes.SpecialName, true, r => r.Type().String()),
            new MethodSpec("Load", Attrs.PublicVirtual, true, r => r.Void(), p => p.Boolean()),
        ]);

        asm.Type("Fake", "IConfig`1", Attrs.PublicInterface, default, genericParameters: 1, methods:
        [
            new MethodSpec("OnConfigParsed", Attrs.PublicAbstract, true, r => r.Void(), p => p.GenericTypeParameter(0)),
        ]);

        return asm.Save(Path.Combine(_dir, "api"), $"{ApiName}.dll");
    }

    /// <summary>A plugin built against "1.0": what <paramref name="refs"/> adds, called from one method.</summary>
    private string Plugin(string name, Action<FixtureAssembly, AssemblyReferenceHandle, List<(ILOpCode, EntityHandle)>> refs)
    {
        var asm = new FixtureAssembly(name, new Version(1, 0, 0, 0));
        var api = asm.Reference(ApiName, new Version(1, 0, 0, 0));
        var calls = new List<(ILOpCode, EntityHandle)>();
        refs(asm, api, calls);
        asm.Type("Fixture", "Uses", Attrs.PublicClass, asm.Object, methods:
        [
            new MethodSpec("Run", Attrs.PublicStatic, false, r => r.Void()) { Calls = calls },
        ]);
        return asm.Save(Path.Combine(_dir, "plugins", name), $"{name}.dll");
    }

    private AssemblyVerdict Judge(string plugin)
    {
        using var api = new ApiSurface(_api);
        var references = ReferenceReader.Read(plugin, Path.GetFileName(plugin));
        Assert.NotNull(references);
        return Compat.Judge(references, api);
    }

    private static MemberReferenceHandle Void(FixtureAssembly asm, EntityHandle parent, string name, bool instance = false) =>
        asm.MethodRef(parent, name, instance, r => r.Void());

    [Fact]
    public void AMemberTheApiDoesNotHaveIsRed()
    {
        var plugin = Plugin("Removed", (asm, api, calls) =>
        {
            var kept = asm.TypeRef(api, "Fake", "Kept");
            calls.Add((ILOpCode.Call, Void(asm, kept, "Here")));
            calls.Add((ILOpCode.Call, Void(asm, kept, "NoSuchMember")));
        });

        var verdict = Judge(plugin);

        var miss = Assert.Single(verdict.Unresolved);
        Assert.Equal("method", miss.Kind);
        Assert.Equal("Fake.Kept::NoSuchMember void ()", miss.Reference);
        Assert.Equal("CounterStrikeSharp.API 2.0.0.0 has no method NoSuchMember on Fake.Kept", miss.Why);
        Assert.Equal(1, miss.Uses);
        Assert.Equal("1.0.0.0", verdict.BuiltAgainst);
    }

    [Fact]
    public void ATypeTheApiDoesNotHaveIsRedAndSoIsEveryMemberOfIt()
    {
        var plugin = Plugin("GoneType", (asm, api, calls) =>
        {
            var gone = asm.TypeRef(api, "Fake", "Gone");
            calls.Add((ILOpCode.Call, Void(asm, gone, "Anything")));
        });

        var verdict = Judge(plugin);

        Assert.Equal(["type Fake.Gone", "method Fake.Gone::Anything void ()"], verdict.Unresolved.Select(u => $"{u.Kind} {u.Reference}"));
        Assert.Contains("has no such type", verdict.Unresolved[0].Why);
    }

    [Fact]
    public void AChangedSignatureIsRedAndSaysWhatTheApiHasNow()
    {
        var plugin = Plugin("Changed", (asm, api, calls) =>
        {
            var kept = asm.TypeRef(api, "Fake", "Kept");
            // Takes(int) became nothing else, but this plugin was built against Takes(string).
            calls.Add((ILOpCode.Call, asm.MethodRef(kept, "Takes", false, r => r.Void(), p => p.String())));
            // A field whose type moved.
            calls.Add((ILOpCode.Ldsfld, asm.FieldRef(kept, "Count", t => t.String())));
        });

        var verdict = Judge(plugin);

        Assert.Equal(2, verdict.Unresolved.Count);
        Assert.Equal("CounterStrikeSharp.API 2.0.0.0 has Takes only as void (int)", Assert.Single(verdict.Unresolved, u => u.Kind == "method").Why);
        Assert.Equal("CounterStrikeSharp.API 2.0.0.0 has Count only as int", Assert.Single(verdict.Unresolved, u => u.Kind == "field").Why);
    }

    [Fact]
    public void AMemberThatIsNoLongerPublicIsRed()
    {
        var plugin = Plugin("Private", (asm, api, calls) =>
            calls.Add((ILOpCode.Call, Void(asm, asm.TypeRef(api, "Fake", "Kept"), "Secret"))));

        var miss = Assert.Single(Judge(plugin).Unresolved);
        Assert.Equal("is no longer accessible from another assembly", miss.Why);
    }

    [Fact]
    public void AnObsoleteMemberIsAWarningCountedPerUseNotAFailure()
    {
        var plugin = Plugin("Obsolete", (asm, api, calls) =>
        {
            var cvarType = asm.TypeRef(api, "Fake", "Cvar");
            var find = asm.MethodRef(cvarType, "Find", false, r => r.Type().Type(cvarType, false), p => p.String());
            calls.Add((ILOpCode.Call, find));
            calls.Add((ILOpCode.Call, find));
            calls.Add((ILOpCode.Call, find));
            var kept = asm.TypeRef(api, "Fake", "Kept");
            calls.Add((ILOpCode.Callvirt, asm.MethodRef(kept, "get_Label", true, r => r.Type().String())));
            calls.Add((ILOpCode.Call, Void(asm, kept, "Old")));
            calls.Add((ILOpCode.Call, Void(asm, kept, "Here")));
        });

        var verdict = Judge(plugin);

        Assert.Empty(verdict.Unresolved);
        Assert.Equal(
            [
                "method Fake.Cvar::Find Fake.Cvar (string) ×3: Use Cvar<T> instead.",
                "method Fake.Kept::Old void () ×1: Call Here.",
                "method Fake.Kept::get_Label instance string () ×1: Read Title.",
                "type Fake.Cvar ×0: Use Cvar<T> instead.",
            ],
            verdict.Obsolete.Select(o => $"{o.Kind} {o.Reference} ×{o.Uses}: {o.Message}"));
    }

    [Fact]
    public void GenericAndInheritedMembersResolveTheWayTheRuntimeBindsThem()
    {
        var plugin = Plugin("Generic", (asm, api, calls) =>
        {
            var box = asm.TypeRef(api, "Fake", "Box`1");
            var boxOfInt = asm.Instantiation(box, t => t.Int32());
            calls.Add((ILOpCode.Callvirt, asm.MethodRef(boxOfInt, "get_Value", true, r => r.Type().GenericTypeParameter(0))));
            calls.Add((ILOpCode.Callvirt, Void(asm, asm.TypeRef(api, "Fake", "Derived"), "Inherited", instance: true)));
            // The same member on Box`1<string> is one reference with both uses.
            var boxOfString = asm.Instantiation(box, t => t.String());
            calls.Add((ILOpCode.Callvirt, asm.MethodRef(boxOfString, "get_Value", true, r => r.Type().GenericTypeParameter(0))));
        });

        var verdict = Judge(plugin);

        Assert.Empty(verdict.Unresolved);
        Assert.Empty(verdict.Unverified);
        var references = ReferenceReader.Read(plugin, "Generic.dll")!;
        var value = Assert.Single(references.Members, m => m.Name == "get_Value");
        Assert.Equal(("Fake.Box`1", "instance !0 ()", 2), (value.Type, value.Signature, value.Uses));
    }

    [Fact]
    public void ATypeThatDoesNotOverrideAnAbstractApiMemberIsRed()
    {
        var plugin = Plugin("Implementors", (asm, api, _) =>
        {
            var basePlugin = asm.TypeRef(api, "Fake", "BasePlugin");
            var config = asm.TypeRef(api, "Fake", "IConfig`1");

            var good = asm.NextType();
            asm.Type("Fixture", "Good", Attrs.PublicClass, basePlugin,
                interfaces: [asm.Instantiation(config, t => t.Type(good, false))],
                methods:
                [
                    new MethodSpec("get_ModuleName", Attrs.Override | MethodAttributes.SpecialName, true, r => r.Type().String()),
                    new MethodSpec("OnConfigParsed", Attrs.PublicVirtual | MethodAttributes.Final, true, r => r.Void(), p => p.Type(good, false)),
                ]);

            var explicitImpl = asm.NextType();
            var configOfExplicit = asm.Instantiation(config, t => t.Type(explicitImpl, false));
            asm.Type("Fixture", "Explicit", Attrs.PublicClass, asm.Object,
                interfaces: [configOfExplicit],
                methods:
                [
                    new MethodSpec("Fake.IConfig<Fixture.Explicit>.OnConfigParsed", Attrs.PrivateExplicit, true, r => r.Void(), p => p.Type(explicitImpl, false))
                    {
                        Implements = asm.MethodRef(configOfExplicit, "OnConfigParsed", true, r => r.Void(), p => p.GenericTypeParameter(0)),
                    },
                ]);

            var bad = asm.NextType();
            asm.Type("Fixture", "Bad", Attrs.PublicClass, basePlugin, interfaces: [asm.Instantiation(config, t => t.Type(bad, false))]);
        });

        var verdict = Judge(plugin);

        Assert.Equal(
            [
                "Fixture.Bad : Fake.BasePlugin::get_ModuleName instance string ()",
                "Fixture.Bad : Fake.IConfig`1::OnConfigParsed instance void (Fixture.Bad)",
            ],
            verdict.Unresolved.Select(u => u.Reference).Order(StringComparer.Ordinal));
        Assert.All(verdict.Unresolved, u => Assert.Equal("implementation", u.Kind));
    }

    [Fact]
    public void TheCommandLineIsRedOnARemovalGreenOnObsoleteAndTwoOnUsage()
    {
        var red = Plugin("Red", (asm, api, calls) => calls.Add((ILOpCode.Call, Void(asm, asm.TypeRef(api, "Fake", "Kept"), "NoSuchMember"))));
        var green = Plugin("Green", (asm, api, calls) => calls.Add((ILOpCode.Call, Void(asm, asm.TypeRef(api, "Fake", "Kept"), "Old"))));

        var text = new StringWriter();
        Assert.Equal(1, Program.Run(["check", "--api", _api, red], text));
        Assert.Contains("unresolved method Fake.Kept::NoSuchMember void ()", text.ToString());

        var json = new StringWriter();
        Assert.Equal(0, Program.Run(["check", "--api", _api, green, "--json"], json));
        var report = JsonNode.Parse(json.ToString())!;
        Assert.Equal("green", (string?)report["state"]);
        Assert.Equal(1, (int?)report["obsoleteReferences"]);
        Assert.Equal(1, (int?)report["obsoleteUses"]);

        Assert.Equal(2, Program.Main(["check"]));
        Assert.Equal(2, Program.Main(["check", "--api", Path.Combine(_dir, "nowhere.dll"), green]));
    }

    [Fact]
    public void RecordedReferencesAreJudgedExactlyAsTheAssemblyIs()
    {
        // binary-refs.json is extract's output: judging the record must be judging the binary.
        var plugin = Plugin("Recorded", (asm, api, calls) =>
        {
            var kept = asm.TypeRef(api, "Fake", "Kept");
            calls.Add((ILOpCode.Call, Void(asm, kept, "NoSuchMember")));
            calls.Add((ILOpCode.Call, Void(asm, kept, "Old")));
        });
        var extracted = new StringWriter();
        Assert.Equal(0, Program.Run(["extract", "--root", _dir, plugin], extracted));
        var record = Path.Combine(_dir, "recorded.json");
        File.WriteAllText(record, extracted.ToString());

        var fromBinary = new StringWriter();
        var fromRecord = new StringWriter();
        Assert.Equal(1, Program.Run(["check", "--api", _api, "--root", _dir, plugin, "--json"], fromBinary));
        Assert.Equal(1, Program.Run(["check", "--api", _api, "--refs", record, "--json"], fromRecord));
        Assert.Equal(fromBinary.ToString(), fromRecord.ToString());
        Assert.Contains("\"file\": \"plugins/Recorded/Recorded.dll\"", fromRecord.ToString());
    }

    [Fact]
    public void ATreeSkipsNativeFilesAndACopyOfTheApiBesideAPlugin()
    {
        var plugin = Plugin("Tree", (asm, api, calls) => calls.Add((ILOpCode.Call, Void(asm, asm.TypeRef(api, "Fake", "Kept"), "Here"))));
        var folder = Path.GetDirectoryName(plugin)!;
        File.Copy(_api, Path.Combine(folder, $"{ApiName}.dll"));
        File.WriteAllBytes(Path.Combine(folder, "native.dll"), [0x7F, 0x45, 0x4C, 0x46, 0, 0, 0, 0]);

        var (read, skipped) = Program.ReadAll([Path.Combine(_dir, "plugins")], null, ApiName);

        Assert.Equal(["Tree/Tree.dll"], read.Select(r => r.File));
        Assert.Equal([$"Tree/{ApiName}.dll"], skipped.Select(s => s.File));
    }

    [Fact]
    public void TheIlScannerFindsEveryTokenAndStepsOverEveryOperand()
    {
        // ldc.i4 (4 bytes), switch (2 targets), ldc.r8 (8 bytes), then a call: one token, at the right place.
        var token = MetadataTokens.GetToken(MetadataTokens.MemberReferenceHandle(7));
        byte[] il =
        [
            0x20, 1, 2, 3, 4,
            0x45, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0x23, 0, 0, 0, 0, 0, 0, 0, 0,
            0xFE, 0x06, .. BitConverter.GetBytes(token), // ldftn
            0x28, .. BitConverter.GetBytes(token),       // call
            0x2A,
        ];
        Assert.Equal([token, token], Il.Tokens(il));
    }
}
