using System.Globalization;
using CounterStrikeSharp.API;
using Xunit;

namespace EZPug.Core.Tests;

/// <summary>
/// A cvar read by name as the text <c>IGameWorld.GetCvar</c> promises (<see cref="EngineCvars"/>).
/// The engine is not here; what is, is the one thing that broke: which CLR type each engine
/// type is read as. The fake refuses a wrong one the way CounterStrikeSharp 1.0.381's
/// <c>ConVar&lt;T&gt;.Value</c> does, so an arm asking for the wrong type is red here and not
/// a <c>null</c> on a server.
/// </summary>
public class EngineCvarsTests
{
    /// <summary>The value <c>ConVar&lt;T&gt;.Value</c> would return, and the one <c>T</c> it would accept.</summary>
    private sealed class Value(object value) : EngineCvars.ICvarValue
    {
        public int Reads { get; private set; }

        public T Read<T>()
        {
            Reads++;
            return value is T typed
                ? typed
                : throw new InvalidOperationException($"ConVar is a {value.GetType()} but you are trying to get a {typeof(T)} value.");
        }

        public string Text
        {
            get
            {
                Reads++;
                return (string)value;
            }
        }
    }

    public static TheoryData<ConVarType, object, string> Typed => new()
    {
        { ConVarType.Bool, true, "1" },
        { ConVarType.Bool, false, "0" },
        { ConVarType.Int16, (short)-7, "-7" },
        { ConVarType.UInt16, (ushort)65535, "65535" },
        { ConVarType.Int32, 115, "115" },
        { ConVarType.UInt32, 4_000_000_000u, "4000000000" },
        { ConVarType.Int64, -9_000_000_000L, "-9000000000" },
        { ConVarType.UInt64, 18_000_000_000_000_000_000ul, "18000000000000000000" },
        { ConVarType.Float32, 0.5f, "0.5" },
        { ConVarType.Float32, 1_500.25f, "1500.25" },
        { ConVarType.Float64, 0.125d, "0.125" },
        { ConVarType.String, "EZPug · pug · Mirage", "EZPug · pug · Mirage" },
    };

    [Theory]
    [MemberData(nameof(Typed))]
    public void EachEngineTypeIsReadAsItsOwnClrTypeAndPrintedInvariantly(ConVarType type, object value, string expected)
    {
        // German is the default locale on a box that sets one; a decimal comma would make
        // `0.5` unparseable to every SDK reader that parses it invariantly (the HUD, the demo).
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            Assert.Equal(expected, EngineCvars.Format(type, new Value(value)));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Theory]
    [InlineData(ConVarType.Color)]
    [InlineData(ConVarType.Vector2)]
    [InlineData(ConVarType.Vector3)]
    [InlineData(ConVarType.Vector4)]
    [InlineData(ConVarType.Qangle)]
    [InlineData(ConVarType.Invalid)]
    public void ATypeWithNoTextFormIsNothingAndIsNeverRead(ConVarType type)
    {
        var value = new Value(new object());
        Assert.Null(EngineCvars.Format(type, value));
        Assert.Equal(0, value.Reads);
    }

    [Fact]
    public void AValueOfAnotherTypeThrowsForTheCallerToCatch()
    {
        // CounterStrikeWorld.GetCvar turns this into a warning and null, as it always has.
        Assert.Throws<InvalidOperationException>(() => EngineCvars.Format(ConVarType.Int32, new Value(1.5f)));
    }
}
