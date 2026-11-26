using System.Globalization;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Modules.Cvars;

namespace EZPug.Core;

/// <summary>
/// <b>An engine cvar, by name, as text</b> — the one place the core plugin looks a cvar up
/// (<see cref="CounterStrikeWorld.GetCvar"/>, the hostname in <c>hello</c>). The SDK asks for
/// a cvar by its name and learns its type only from the engine, so this is a lookup whose
/// type is a run-time fact, read through the typed API CounterStrikeSharp 1.0.379 introduced
/// (<c>ConVar&lt;T&gt;</c>, upstream #935) rather than the untyped <c>ConVar</c> 1.0.381 marks
/// obsolete.
/// </summary>
public static class EngineCvars
{
    /// <summary>
    /// The cvar called <paramref name="name"/>, or <c>null</c> when the engine has none.
    /// <c>ConVar&lt;T&gt;.Find</c> resolves the handle by name alone and checks <c>T</c> only
    /// when <c>Value</c> is read (upstream's own <c>RealConVarTests.ReadingWithWrongTypeThrowsWithoutChangingValue</c>
    /// pins that a wrong-typed <c>Find</c> still finds), so any <c>T</c> finds any cvar. It is
    /// returned as the untyped base on purpose: <see cref="ConVarBase.Type"/> says what it is,
    /// <see cref="ConVarBase.As{T}"/> reads it, and nothing can read the arbitrary <c>T</c>.
    /// </summary>
    public static ConVarBase? Find(string name) => ConVar<string>.Find(name);

    /// <summary>
    /// What a cvar of <paramref name="type"/> says, as the SDK's <c>IGameWorld.GetCvar</c>
    /// promises it: a bool as <c>1</c>/<c>0</c>, a number in the invariant culture (a German
    /// server's locale must not turn <c>0.5</c> into <c>0,5</c>), a string as it is, and
    /// <c>null</c> for a vector, an angle, a colour or anything newer — without reading those.
    /// Each arm asks for the one CLR type <c>ConVar&lt;T&gt;.Value</c> accepts for that engine
    /// type; a mismatch throws there, and the caller's catch turns it into <c>null</c>.
    /// </summary>
    public static string? Format<TValue>(ConVarType type, TValue value) where TValue : ICvarValue => type switch
    {
        ConVarType.Bool => value.Read<bool>() ? "1" : "0",
        ConVarType.Int16 => value.Read<short>().ToString(CultureInfo.InvariantCulture),
        ConVarType.UInt16 => value.Read<ushort>().ToString(CultureInfo.InvariantCulture),
        ConVarType.Int32 => value.Read<int>().ToString(CultureInfo.InvariantCulture),
        ConVarType.UInt32 => value.Read<uint>().ToString(CultureInfo.InvariantCulture),
        ConVarType.Int64 => value.Read<long>().ToString(CultureInfo.InvariantCulture),
        ConVarType.UInt64 => value.Read<ulong>().ToString(CultureInfo.InvariantCulture),
        ConVarType.Float32 => value.Read<float>().ToString(CultureInfo.InvariantCulture),
        ConVarType.Float64 => value.Read<double>().ToString(CultureInfo.InvariantCulture),
        ConVarType.String => value.Text,
        _ => null,
    };

    /// <summary>
    /// <see cref="Format{TValue}"/> over a cvar the engine holds: its type and its value off
    /// the engine. Throws whatever CounterStrikeSharp throws; <see cref="CounterStrikeWorld.GetCvar"/>
    /// is the catch.
    /// </summary>
    public static string? Format(ConVarBase cvar) => Format(cvar.Type, new Engine(cvar));

    /// <summary>A cvar's value, read as one type: the seam <see cref="Format{TValue}"/> reads through.</summary>
    public interface ICvarValue
    {
        /// <summary>The value as <typeparamref name="T"/>; throws when the cvar is not one.</summary>
        T Read<T>();

        /// <summary>The value as the engine prints it (<c>ConVarBase.ValueAsString</c>).</summary>
        string Text { get; }
    }

    /// <summary>The engine's answer: <c>ConVar&lt;T&gt;.Value</c>, and the native string for a string cvar.</summary>
    private readonly struct Engine(ConVarBase cvar) : ICvarValue
    {
        public T Read<T>() => cvar.As<T>().Value;

        public string Text => cvar.ValueAsString;
    }
}
