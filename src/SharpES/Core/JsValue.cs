using System.Runtime.CompilerServices;

namespace SharpES;

/// <summary>
/// JavaScript values in 64 bits (direct port of blood-browser pkg/engine/js/value.blood).
/// A double, or a tag in the top 16 bits with a 32-bit payload. Doubles are stored as themselves:
/// every NaN is first made the one canonical NaN (0x7FF8_0000_0000_0000), which leaves
/// 0xFFF9..=0xFFFF free for tags. Heap cells are named by uint index, never by address.
/// </summary>
public readonly struct JsValue : IEquatable<JsValue>
{
    public readonly ulong Bits;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue(ulong bits) => Bits = bits;

    public const ulong TAG_INT = 0xFFF9;
    /// <summary>undefined, null, true, false and internal markers.</summary>
    public const ulong TAG_SPECIAL = 0xFFFA;
    public const ulong TAG_OBJECT = 0xFFFB;
    public const ulong TAG_STRING = 0xFFFC;
    public const ulong TAG_SYMBOL = 0xFFFD;
    public const ulong TAG_BIGINT = 0xFFFE;
    /// <summary>Names a heap cell that is not a value scripts can see: a scope, an accessor pair, a list.</summary>
    public const ulong TAG_CELL = 0xFFFF;

    public const ulong INT_BITS = 0xFFF9_0000_0000_0000UL;
    public const ulong SPECIAL_BITS = 0xFFFA_0000_0000_0000UL;
    public const ulong OBJECT_BITS = 0xFFFB_0000_0000_0000UL;
    public const ulong STRING_BITS = 0xFFFC_0000_0000_0000UL;
    public const ulong SYMBOL_BITS = 0xFFFD_0000_0000_0000UL;
    public const ulong BIGINT_BITS = 0xFFFE_0000_0000_0000UL;
    public const ulong CELL_BITS = 0xFFFF_0000_0000_0000UL;

    public static readonly JsValue Undefined = new(0xFFFA_0000_0000_0000UL);
    public static readonly JsValue Null = new(0xFFFA_0000_0000_0001UL);
    public static readonly JsValue False = new(0xFFFA_0000_0000_0002UL);
    public static readonly JsValue True = new(0xFFFA_0000_0000_0003UL);
    /// <summary>A hole in an array, or an uninitialized let. Never visible to scripts.</summary>
    public static readonly JsValue Empty = new(0xFFFA_0000_0000_0004UL);
    public static readonly JsValue NaN = new(0x7FF8_0000_0000_0000UL);
    public static readonly JsValue EmptyString = new(0xFFFC_0000_0000_0002UL);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue Int(int i) => new(INT_BITS | (uint)i);

    /// <summary>A number, stored as an int32 when it is one (so -0 stays a double) and with NaN made canonical.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue Num(double f)
    {
        int i = (int)f;
        if (BitConverter.DoubleToUInt64Bits((double)i) == BitConverter.DoubleToUInt64Bits(f))
            return Int(i);
        if (double.IsNaN(f))
            return NaN;
        return new JsValue(BitConverter.DoubleToUInt64Bits(f));
    }

    /// <summary>A double kept as a double. f may be any number.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue Double(double f) => double.IsNaN(f) ? NaN : new JsValue(BitConverter.DoubleToUInt64Bits(f));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue UInt(ulong n) =>
        n <= 0x7FFF_FFFFUL ? new JsValue(INT_BITS | n) : new JsValue(BitConverter.DoubleToUInt64Bits((double)n));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue Bool(bool b) => b ? True : False;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue Object(uint ix) => new(OBJECT_BITS | ix);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue String(uint ix) => new(STRING_BITS | ix);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue Symbol(uint ix) => new(SYMBOL_BITS | ix);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue BigInt(uint ix) => new(BIGINT_BITS | ix);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue Cell(uint ix) => new(CELL_BITS | ix);

    /// <summary>48 bits of anything, for the hidden slots of objects. The collector ignores it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsValue Raw(ulong x) => new(x & 0xFFFF_FFFF_FFFFUL);

    public ulong Tag
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Bits >> 48;
    }

    public bool IsInt
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (Bits >> 48) == TAG_INT;
    }

    public bool IsDouble
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Bits < INT_BITS;
    }

    public bool IsNumber
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Bits < SPECIAL_BITS;
    }

    public bool IsObject
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (Bits >> 48) == TAG_OBJECT;
    }

    public bool IsString
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (Bits >> 48) == TAG_STRING;
    }

    public bool IsSymbol
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (Bits >> 48) == TAG_SYMBOL;
    }

    public bool IsBigInt
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (Bits >> 48) == TAG_BIGINT;
    }

    public bool IsCell
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (Bits >> 48) == TAG_CELL;
    }

    public bool IsUndefined
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Bits == Undefined.Bits;
    }

    public bool IsNull
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Bits == Null.Bits;
    }

    /// <summary>undefined or null.</summary>
    public bool IsNullish
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (Bits | 1UL) == Null.Bits;
    }

    public bool IsBool
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (Bits | 1UL) == True.Bits;
    }

    public bool IsEmpty
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Bits == Empty.Bits;
    }

    /// <summary>The payload of an int32. Only when IsInt.</summary>
    public int AsInt
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => unchecked((int)Bits);
    }

    /// <summary>Only when IsNumber.</summary>
    public double AsNum
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => IsInt ? (double)unchecked((int)Bits) : BitConverter.UInt64BitsToDouble(Bits);
    }

    /// <summary>The heap index of an object, string, symbol, BigInt or cell.</summary>
    public uint Ix
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => unchecked((uint)Bits);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(JsValue other) => Bits == other.Bits;

    public override bool Equals(object? obj) => obj is JsValue v && Bits == v.Bits;
    public override int GetHashCode() => Bits.GetHashCode();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(JsValue left, JsValue right) => left.Bits == right.Bits;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(JsValue left, JsValue right) => left.Bits != right.Bits;
}

/// <summary>
/// A property key: an array index below 2^32 - 1, an interned string or a symbol.
/// Equal keys have equal bits.
/// </summary>
public readonly struct JsKey : IEquatable<JsKey>
{
    public readonly ulong Bits;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsKey(ulong bits) => Bits = bits;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JsKey Index(uint i) => new(JsValue.INT_BITS | i);

    public bool IsIndex
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (Bits >> 48) == JsValue.TAG_INT;
    }

    public bool IsSymbol
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (Bits >> 48) == JsValue.TAG_SYMBOL;
    }

    public bool IsString
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (Bits >> 48) == JsValue.TAG_STRING;
    }

    /// <summary>The index, or the cell of the string or symbol.</summary>
    public uint Ix
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => unchecked((uint)Bits);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(JsKey other) => Bits == other.Bits;

    public override bool Equals(object? obj) => obj is JsKey k && Bits == k.Bits;
    public override int GetHashCode() => Bits.GetHashCode();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(JsKey left, JsKey right) => left.Bits == right.Bits;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(JsKey left, JsKey right) => left.Bits != right.Bits;
}

/// <summary>Arguments of a native call: registers Base..Base+Argc of the runtime's stack.</summary>
public readonly struct JsArgs
{
    public readonly uint Base;
    public readonly uint Argc;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsArgs(uint baseReg, uint argc)
    {
        Base = baseReg;
        Argc = argc;
    }
}
