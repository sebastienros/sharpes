using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static SharpES.Constants;

namespace SharpES;

/// <summary>Location of a flat string's code units in Latin-1 or UTF-16 arena storage.</summary>
public readonly struct Chars
{
    public readonly uint Off;
    public readonly uint Len;
    public readonly bool Wide;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Chars(uint off, uint len, bool wide)
    {
        Off = off;
        Len = len;
        Wide = wide;
    }
}

/// <summary>Mutable string builder that stays Latin-1 until a code unit >= 256 is pushed.</summary>
public struct StrBuf
{
    public ArenaVec<byte> Latin;
    public ArenaVec<ushort> Wide;
    public bool IsWide;

    public static StrBuf New() => new()
    {
        Latin = ArenaVec<byte>.Empty,
        Wide = ArenaVec<ushort>.Empty,
        IsWide = false
    };

    public readonly int Len => IsWide ? Wide.Count : Latin.Count;

    private void Widen()
    {
        if (IsWide) return;
        IsWide = true;
        Wide.Reserve(Latin.Count + 16);
        for (int i = 0; i < Latin.Count; i++)
            Wide.Push(Latin.Items[i]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushUnit(uint u)
    {
        if (u >= 256) Widen();
        if (IsWide) Wide.Push((ushort)u);
        else Latin.Push((byte)u);
    }

    public void PushCodePoint(uint cp)
    {
        if (cp >= 0x10000)
        {
            PushUnit(0xD800u + ((cp - 0x10000u) >> 10));
            PushUnit(0xDC00u + ((cp - 0x10000u) & 0x3FFu));
        }
        else
        {
            PushUnit(cp);
        }
    }

    public void PushAscii(string s)
    {
        if (IsWide)
        {
            Wide.Reserve(s.Length);
            for (int i = 0; i < s.Length; i++) Wide.Push(s[i]);
        }
        else
        {
            Latin.Reserve(s.Length);
            for (int i = 0; i < s.Length; i++) Latin.Push((byte)s[i]);
        }
    }

    public void PushChars(JsRuntime rt, Chars c, uint from, uint to)
    {
        if (to <= from) return;
        int len = (int)(to - from);
        if (c.Wide)
        {
            Widen();
            Wide.PushRange(new ReadOnlySpan<ushort>(rt.Wide.Items, (int)(c.Off + from), len));
        }
        else if (IsWide)
        {
            Wide.Reserve(len);
            byte[] src = rt.Latin.Items;
            int start = (int)(c.Off + from);
            for (int i = 0; i < len; i++) Wide.Push(src[start + i]);
        }
        else
        {
            Latin.PushRange(new ReadOnlySpan<byte>(rt.Latin.Items, (int)(c.Off + from), len));
        }
    }

    public void PushValue(JsRuntime rt, JsValue v)
    {
        Chars c = rt.CharsOf(v);
        PushChars(rt, c, 0, c.Len);
    }
}

public sealed partial class JsRuntime
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint UnitAt(Chars c, uint i) =>
        c.Wide ? Wide.Items[(int)(c.Off + i)] : Latin.Items[(int)(c.Off + i)];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> Narrow(Chars c) =>
        c.Len == 0 ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>(Latin.Items, (int)c.Off, (int)c.Len);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<ushort> UnitsOf(Chars c) =>
        c.Len == 0 ? ReadOnlySpan<ushort>.Empty : new ReadOnlySpan<ushort>(Wide.Items, (int)c.Off, (int)c.Len);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint StrLen(JsValue v) => (uint)Heap.Items[(int)v.Ix];

    /// <summary>Return flat <see cref="Chars"/> of string <paramref name="v"/>, flattening if it was a rope.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Chars CharsOf(JsValue v)
    {
        uint ix = v.Ix;
        ulong h = Heap.Items[(int)ix];
        if ((h & HF_ROPE) != 0) Flatten(ix);
        return new Chars((uint)Heap.Items[(int)(ix + 1)], (uint)h, (h & HF_WIDE) != 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal JsValue StringCell(uint off, uint len, bool wide)
    {
        uint at = Alloc(2);
        ulong[] heap = Heap.Items;
        heap[(int)at] = Head(KIND_STRING, len, 2) | (wide ? HF_WIDE : 0UL);
        heap[(int)(at + 1)] = off;
        return JsValue.String(at);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue StrUnit(uint u)
    {
        if (u < 256) return JsValue.String(CHAR_CELLS + u * 2);
        uint off = (uint)Wide.Count;
        Wide.Push((ushort)u);
        return StringCell(off, 1, true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void LatinRoom(ulong n)
    {
        int need = Latin.Count + (int)n;
        if (need > Latin.Capacity)
            Latin.EnsureCapacity(Math.Max(need, 4096));
        Charge(n);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WideRoom(ulong n)
    {
        int need = Wide.Count + (int)n;
        if (need > Wide.Capacity)
            Wide.EnsureCapacity(Math.Max(need, 2048));
        Charge(n * 2);
    }

    public JsValue StrLatin1(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return JsValue.EmptyString;
        if (bytes.Length == 1) return StrUnit(bytes[0]);
        uint off = (uint)Latin.Count;
        LatinRoom((ulong)bytes.Length);
        Latin.PushRange(bytes);
        return StringCell(off, (uint)bytes.Length, false);
    }

    public JsValue StrUtf16(ReadOnlySpan<ushort> units)
    {
        if (units.Length == 0) return JsValue.EmptyString;
        if (units.Length == 1) return StrUnit(units[0]);
        ushort all = 0;
        for (int i = 0; i < units.Length; i++) all |= units[i];
        if (all < 256)
        {
            uint off = (uint)Latin.Count;
            LatinRoom((ulong)units.Length);
            Latin.Reserve(units.Length);
            byte[] dst = Latin.Items;
            int at = (int)off;
            for (int i = 0; i < units.Length; i++) dst[at + i] = (byte)units[i];
            Latin.Count = at + units.Length;
            return StringCell(off, (uint)units.Length, false);
        }
        uint woff = (uint)Wide.Count;
        WideRoom((ulong)units.Length);
        Wide.PushRange(units);
        return StringCell(woff, (uint)units.Length, true);
    }

    public JsValue Str(string text) => Str(text.AsSpan());

    public JsValue Str(ReadOnlySpan<char> text) => StrUtf16(MemoryMarshal.Cast<char, ushort>(text));

    /// <summary>Decode UTF-8/WTF-8 bytes (preserving lone surrogates encoded in 3 bytes) to a JS string.</summary>
    public JsValue StrWtf8(ReadOnlySpan<byte> b)
    {
        if (IsAscii(b)) return StrLatin1(b);
        var units = new ArenaVec<ushort>(b.Length);
        int i = 0;
        int len = b.Length;
        while (i < len)
        {
            uint c = b[i];
            if (c < 0x80)
            {
                units.Push((ushort)c);
                i++;
            }
            else if (c >= 0xC2 && c < 0xE0 && Cont(b, i + 1))
            {
                units.Push((ushort)(((c & 0x1Fu) << 6) | Tail(b, i + 1)));
                i += 2;
            }
            else if (c >= 0xE0 && c < 0xF0 && Cont(b, i + 1) && Cont(b, i + 2))
            {
                units.Push((ushort)(((c & 0x0Fu) << 12) | (Tail(b, i + 1) << 6) | Tail(b, i + 2)));
                i += 3;
            }
            else if (c >= 0xF0 && c < 0xF5 && Cont(b, i + 1) && Cont(b, i + 2) && Cont(b, i + 3))
            {
                uint cp = ((c & 7u) << 18) | (Tail(b, i + 1) << 12) | (Tail(b, i + 2) << 6) | Tail(b, i + 3);
                if (cp >= 0x10000 && cp < 0x110000)
                {
                    units.Push((ushort)(0xD800u + ((cp - 0x10000u) >> 10)));
                    units.Push((ushort)(0xDC00u + ((cp - 0x10000u) & 0x3FFu)));
                }
                else
                {
                    units.Push(0xFFFD);
                }
                i += 4;
            }
            else
            {
                units.Push(0xFFFD);
                i++;
            }
        }
        return StrUtf16(units.AsReadOnlySpan());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Cont(ReadOnlySpan<byte> b, int i) => i < b.Length && (b[i] & 0xC0) == 0x80;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Tail(ReadOnlySpan<byte> b, int i) => (uint)(b[i] & 0x3F);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsAscii(ReadOnlySpan<byte> b)
    {
        byte all = 0;
        for (int i = 0; i < b.Length; i++) all |= b[i];
        return all < 128;
    }

    /// <summary>Exact UTF-16 CLR string (preserving lone surrogates).</summary>
    public string ToClrString(JsValue v)
    {
        Chars c = CharsOf(v);
        if (c.Len == 0) return string.Empty;
        if (!c.Wide)
        {
            ReadOnlySpan<byte> b = Narrow(c);
            return string.Create(b.Length, ((int)c.Off, Latin.Items), static (dst, state) =>
            {
                byte[] src = state.Items;
                int off = state.Item1;
                for (int i = 0; i < dst.Length; i++) dst[i] = (char)src[off + i];
            });
        }
        return new string(MemoryMarshal.Cast<ushort, char>(UnitsOf(c)));
    }

    /// <summary>CLR string with lone surrogates replaced by U+FFFD (matches Blood's <c>to_utf8</c>).</summary>
    public string ToUtf8(JsValue v)
    {
        Chars c = CharsOf(v);
        if (c.Len == 0) return string.Empty;
        if (!c.Wide) return ToClrString(v);
        ReadOnlySpan<ushort> u = UnitsOf(c);
        bool hasLone = false;
        for (int i = 0; i < u.Length; i++)
        {
            ushort x = u[i];
            if (x >= 0xD800 && x <= 0xDFFF)
            {
                if (x < 0xDC00 && i + 1 < u.Length && u[i + 1] >= 0xDC00 && u[i + 1] < 0xE000)
                {
                    i++;
                }
                else
                {
                    hasLone = true;
                    break;
                }
            }
        }
        if (!hasLone) return new string(MemoryMarshal.Cast<ushort, char>(u));

        return string.Create(u.Length, ((int)c.Off, Wide.Items), static (dst, state) =>
        {
            ushort[] src = state.Items;
            int off = state.Item1;
            int n = dst.Length;
            for (int i = 0; i < n; i++)
            {
                ushort x = src[off + i];
                if (x >= 0xD800 && x < 0xDC00 && i + 1 < n && src[off + i + 1] >= 0xDC00 && src[off + i + 1] < 0xE000)
                {
                    dst[i] = (char)x;
                    dst[i + 1] = (char)src[off + i + 1];
                    i++;
                }
                else if (x >= 0xD800 && x <= 0xDFFF)
                {
                    dst[i] = '\uFFFD';
                }
                else
                {
                    dst[i] = (char)x;
                }
            }
        });
    }

    /// <summary>WTF-8 bytes: UTF-8 with lone surrogates kept as 3-byte sequences.</summary>
    public byte[] ToWtf8(JsValue v)
    {
        var outBuf = new ArenaVec<byte>(32);
        Chars c = CharsOf(v);
        PushUtf8(c, ref outBuf, lone: true);
        return outBuf.AsReadOnlySpan().ToArray();
    }

    internal void PushUtf8(Chars c, ref ArenaVec<byte> outBuf, bool lone)
    {
        if (!c.Wide)
        {
            ReadOnlySpan<byte> b = Narrow(c);
            if (IsAscii(b))
            {
                outBuf.PushRange(b);
                return;
            }
            for (int i = 0; i < b.Length; i++)
            {
                byte x = b[i];
                if (x < 128)
                {
                    outBuf.Push(x);
                }
                else
                {
                    outBuf.Push((byte)(0xC0 | (x >> 6)));
                    outBuf.Push((byte)(0x80 | (x & 0x3F)));
                }
            }
            return;
        }

        ReadOnlySpan<ushort> u = UnitsOf(c);
        int idx = 0;
        while (idx < u.Length)
        {
            uint x = u[idx++];
            if (x < 0x80)
            {
                outBuf.Push((byte)x);
            }
            else if (x < 0x800)
            {
                outBuf.Push((byte)(0xC0 | (x >> 6)));
                outBuf.Push((byte)(0x80 | (x & 0x3F)));
            }
            else if (x >= 0xD800 && x < 0xDC00 && idx < u.Length && u[idx] >= 0xDC00 && u[idx] < 0xE000)
            {
                uint cp = 0x10000u + ((x - 0xD800u) << 10) + ((uint)u[idx] - 0xDC00u);
                idx++;
                outBuf.Push((byte)(0xF0 | (cp >> 18)));
                outBuf.Push((byte)(0x80 | ((cp >> 12) & 0x3F)));
                outBuf.Push((byte)(0x80 | ((cp >> 6) & 0x3F)));
                outBuf.Push((byte)(0x80 | (cp & 0x3F)));
            }
            else
            {
                uint y = (x >= 0xD800 && x < 0xE000 && !lone) ? 0xFFFDu : x;
                outBuf.Push((byte)(0xE0 | (y >> 12)));
                outBuf.Push((byte)(0x80 | ((y >> 6) & 0x3F)));
                outBuf.Push((byte)(0x80 | (y & 0x3F)));
            }
        }
    }

    // -- Concatenation & Ropes --------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue Concat(JsValue a, JsValue b)
    {
        ulong[] heap = Heap.Items;
        ulong ha = heap[(int)a.Ix];
        ulong hb = heap[(int)b.Ix];
        uint la = (uint)ha;
        uint lb = (uint)hb;
        if (la == 0) return b;
        if (lb == 0) return a;
        if (((ha | hb) & (HF_WIDE | HF_ROPE)) == 0)
        {
            uint oa = (uint)heap[(int)(a.Ix + 1)];
            uint end = (uint)Latin.Count;
            // In-place append fast path for `s += x`
            if (oa + la == end && unchecked(la + lb) < MAX_STRING && la <= MAX_STRING - lb)
            {
                AppendLatin((uint)heap[(int)(b.Ix + 1)], lb);
                return StringCell(oa, la + lb, false);
            }
            if ((ulong)la + lb <= 256)
            {
                AppendLatin(oa, la);
                AppendLatin((uint)heap[(int)(b.Ix + 1)], lb);
                return StringCell(end, la + lb, false);
            }
        }
        return ConcatSlow(a, b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AppendLatin(uint off, uint len)
    {
        int at = Latin.Count;
        int end = at + (int)len;
        if (end > Latin.Capacity)
            Latin.EnsureCapacity(Math.Max(end, 4096));
        Charge(len);
        byte[] buf = Latin.Items;
        if (len <= 16)
        {
            int src = (int)off;
            for (int i = 0; i < (int)len; i++) buf[at + i] = buf[src + i];
        }
        else
        {
            Buffer.BlockCopy(buf, (int)off, buf, at, (int)len);
        }
        Latin.Count = end;
    }

    private void AppendWide(uint off, uint len)
    {
        WideRoom(len);
        int at = Wide.Count;
        Wide.CopyWithin(at, (int)off, (int)len);
    }

    private void AppendAsWide(uint cell)
    {
        ulong h = Heap.Items[(int)cell];
        uint off = (uint)Heap.Items[(int)(cell + 1)];
        uint len = (uint)h;
        if ((h & HF_WIDE) != 0)
        {
            AppendWide(off, len);
        }
        else
        {
            WideRoom(len);
            Wide.Reserve((int)len);
            byte[] src = Latin.Items;
            ushort[] dst = Wide.Items;
            int at = Wide.Count;
            for (int i = 0; i < (int)len; i++) dst[at + i] = src[(int)off + i];
            Wide.Count = at + (int)len;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsValue ConcatSlow(JsValue a, JsValue b)
    {
        ulong ha = Heap.Items[(int)a.Ix];
        ulong hb = Heap.Items[(int)b.Ix];
        ulong len = (ulong)(uint)ha + (uint)hb;
        if (len > MAX_STRING) return RangeErrorVal("Invalid string length");
        ulong bytes = ((ha | hb) & HF_WIDE) != 0 ? len * 2 : len;
        if (bytes > HeapLimit)
        {
            Terminated = true;
            return RangeErrorVal("JavaScript string exceeds heap limit");
        }
        if (((ha | hb) & HF_ROPE) == 0 && ((ha | hb) & HF_WIDE) != 0)
        {
            uint oa = (uint)Heap.Items[(int)(a.Ix + 1)];
            if ((ha & HF_WIDE) != 0 && (ulong)oa + (uint)ha == (ulong)Wide.Count)
            {
                AppendAsWide(b.Ix);
                return StringCell(oa, (uint)len, true);
            }
            if (len <= 128)
            {
                uint off = (uint)Wide.Count;
                AppendAsWide(a.Ix);
                AppendAsWide(b.Ix);
                return StringCell(off, (uint)len, true);
            }
        }
        uint at = Alloc(2);
        Heap.Items[(int)at] = Head(KIND_STRING, (uint)len, 2) | HF_ROPE | ((ha | hb) & HF_WIDE);
        Heap.Items[(int)(at + 1)] = a.Ix | ((ulong)b.Ix << 32);
        return JsValue.String(at);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Flatten(uint cell)
    {
        ulong h = Heap.Items[(int)cell];
        if ((h & HF_ROPE) == 0) return;
        bool wide = (h & HF_WIDE) != 0;
        uint off = (uint)(wide ? Wide.Count : Latin.Count);
        if (wide) WideRoom((uint)h);
        else LatinRoom((uint)h);

        ArenaVec<uint> todo = Scratch;
        Scratch = ArenaVec<uint>.Empty;
        todo.Clear();
        todo.Push(cell);
        while (todo.Count > 0)
        {
            uint c = todo.Pop();
            ulong hc = Heap.Items[(int)c];
            if ((hc & HF_ROPE) != 0)
            {
                ulong w = Heap.Items[(int)(c + 1)];
                todo.Push((uint)(w >> 32));
                todo.Push((uint)w);
            }
            else if (wide)
            {
                AppendAsWide(c);
            }
            else
            {
                AppendLatin((uint)Heap.Items[(int)(c + 1)], (uint)hc);
            }
        }
        Scratch = todo;
        Heap.Items[(int)cell] = h & ~HF_ROPE;
        Heap.Items[(int)(cell + 1)] = off;
    }

    public JsValue Substring(JsValue v, uint from, uint to)
    {
        if (to <= from) return JsValue.EmptyString;
        Chars c = CharsOf(v);
        if (from == 0 && to == c.Len) return v;
        if (to - from == 1) return StrUnit(UnitAt(c, from));
        return StringCell(c.Off + from, to - from, c.Wide);
    }

    public bool StrEq(JsValue a, JsValue b)
    {
        if (a.Bits == b.Bits) return true;
        ulong ha = Heap.Items[(int)a.Ix];
        ulong hb = Heap.Items[(int)b.Ix];
        if ((uint)ha != (uint)hb || (ha & hb & HF_ATOM) != 0) return false;
        Chars x = CharsOf(a);
        Chars y = CharsOf(b);
        if (!x.Wide && !y.Wide) return Narrow(x).SequenceEqual(Narrow(y));
        if (x.Wide && y.Wide) return UnitsOf(x).SequenceEqual(UnitsOf(y));
        for (uint i = 0; i < x.Len; i++)
        {
            if (UnitAt(x, i) != UnitAt(y, i)) return false;
        }
        return true;
    }

    public int StrCmp(JsValue a, JsValue b)
    {
        if (a.Bits == b.Bits) return 0;
        Chars x = CharsOf(a);
        Chars y = CharsOf(b);
        if (!x.Wide && !y.Wide) return Narrow(x).SequenceCompareTo(Narrow(y));
        if (x.Wide && y.Wide) return UnitsOf(x).SequenceCompareTo(UnitsOf(y));
        uint n = Math.Min(x.Len, y.Len);
        for (uint i = 0; i < n; i++)
        {
            uint p = UnitAt(x, i);
            uint q = UnitAt(y, i);
            if (p != q) return p < q ? -1 : 1;
        }
        return x.Len.CompareTo(y.Len);
    }

    public uint StrHash(JsValue v)
    {
        Chars c = CharsOf(v);
        uint known = (uint)(Heap.Items[(int)(v.Ix + 1)] >> 32);
        if (known != 0) return known;
        uint h = 0x811C_9DC5u;
        if (c.Wide)
        {
            ReadOnlySpan<ushort> u = UnitsOf(c);
            for (int i = 0; i < u.Length; i++)
                h = unchecked((h ^ u[i]) * 0x0100_0193u);
        }
        else
        {
            h = HashLatin(Narrow(c));
        }
        h ^= h >> 15;
        if (h == 0) h = 1;
        Heap.Items[(int)(v.Ix + 1)] = c.Off | ((ulong)h << 32);
        return h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint HashLatin(ReadOnlySpan<byte> b)
    {
        uint h = 0x811C_9DC5u;
        for (int i = 0; i < b.Length; i++)
            h = unchecked((h ^ b[i]) * 0x0100_0193u);
        return h;
    }

    // -- Keys & Atom Interning --------------------------------------------------------------------

    private uint IndexOfChars(Chars c)
    {
        if (c.Len == 0 || c.Len > 10) return NIL;
        uint d = UnitAt(c, 0);
        if (d < '0' || d > '9' || (d == '0' && c.Len > 1)) return NIL;
        ulong n = 0;
        for (uint i = 0; i < c.Len; i++)
        {
            uint u = UnitAt(c, i);
            if (u < '0' || u > '9') return NIL;
            n = n * 10 + (u - '0');
        }
        return n < 0xFFFF_FFFFUL ? (uint)n : NIL;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsKey KeyOf(JsValue v)
    {
        if ((Heap.Items[(int)v.Ix] & HF_ATOM) != 0) return new JsKey(v.Bits);
        return KeyOfSlow(v);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsKey KeyOfSlow(JsValue v)
    {
        Chars c = CharsOf(v);
        uint i = IndexOfChars(c);
        if (i != NIL) return JsKey.Index(i);
        return new JsKey(JsValue.String(Intern(v.Ix)).Bits);
    }

    public JsKey Key(string name)
    {
        if (name.Length <= 128)
        {
            Span<byte> buf = stackalloc byte[name.Length];
            bool ascii = true;
            for (int i = 0; i < name.Length; i++)
            {
                char ch = name[i];
                if (ch >= 128)
                {
                    ascii = false;
                    break;
                }
                buf[i] = (byte)ch;
            }
            if (ascii && FindKey(buf, out JsKey found)) return found;
        }
        JsValue v = Str(name);
        return KeyOf(v);
    }

    public JsKey Key(ReadOnlySpan<byte> utf8Name)
    {
        if (IsAscii(utf8Name) && FindKey(utf8Name, out JsKey found)) return found;
        JsValue v = StrWtf8(utf8Name);
        return KeyOf(v);
    }

    public bool FindKey(ReadOnlySpan<byte> b, out JsKey result)
    {
        uint h = HashLatin(b);
        h ^= h >> 15;
        if (h == 0) h = 1;
        uint[] atoms = Atoms;
        uint mask = (uint)atoms.Length - 1;
        uint i = h & mask;
        ulong[] heap = Heap.Items;
        while (atoms[(int)i] != 0)
        {
            uint c = atoms[(int)i];
            if (c != DEAD_ATOM
                && (uint)(heap[(int)(c + 1)] >> 32) == h
                && (uint)heap[(int)c] == (uint)b.Length
                && (heap[(int)c] & HF_WIDE) == 0)
            {
                int off = (int)(uint)heap[(int)(c + 1)];
                if (new ReadOnlySpan<byte>(Latin.Items, off, b.Length).SequenceEqual(b))
                {
                    result = new JsKey(JsValue.String(c).Bits);
                    return true;
                }
            }
            i = (i + 1) & mask;
        }
        result = default;
        return false;
    }

    private uint Intern(uint s)
    {
        JsValue v = JsValue.String(s);
        uint h = StrHash(v);
        if ((AtomCount + 1) * 2 > (ulong)Atoms.Length) GrowAtoms();
        uint[] atoms = Atoms;
        uint mask = (uint)atoms.Length - 1;
        uint i = h & mask;
        int hole = -1;
        while (atoms[(int)i] != 0)
        {
            uint c = atoms[(int)i];
            if (c == DEAD_ATOM)
            {
                if (hole < 0) hole = (int)i;
            }
            else if ((uint)(Heap.Items[(int)(c + 1)] >> 32) == h && StrEq(JsValue.String(c), v))
            {
                return c;
            }
            i = (i + 1) & mask;
        }
        if (hole < 0)
        {
            hole = (int)i;
            AtomCount++;
        }
        atoms[hole] = s;
        Heap.Items[(int)s] |= HF_ATOM;
        return s;
    }

    private void GrowAtoms()
    {
        uint[] old = Atoms;
        ulong live = 0;
        for (int i = 0; i < old.Length; i++)
            if (old[i] > DEAD_ATOM) live++;

        int size = old.Length;
        while (live * 3 > (ulong)size) size *= 2;
        uint[] next = new uint[size];
        uint mask = (uint)size - 1;
        ulong[] heap = Heap.Items;
        for (int i = 0; i < old.Length; i++)
        {
            uint c = old[i];
            if (c <= DEAD_ATOM) continue;
            uint j = (uint)(heap[(int)(c + 1)] >> 32) & mask;
            while (next[(int)j] != 0) j = (j + 1) & mask;
            next[(int)j] = c;
        }
        Atoms = next;
        AtomCount = live;
    }

    public JsValue KeyValue(JsKey k) =>
        k.IsIndex ? StrUInt(k.Ix) : new JsValue(k.Bits);

    public JsValue StrUInt(ulong n)
    {
        if (n < 10) return JsValue.String(CHAR_CELLS + (48u + (uint)n) * 2u);
        Span<byte> buf = stackalloc byte[20];
        int i = 20;
        ulong x = n;
        while (x > 0)
        {
            buf[--i] = (byte)('0' + (x % 10));
            x /= 10;
        }
        return StrLatin1(buf[i..]);
    }

    public JsValue Build(StrBuf b) =>
        b.IsWide ? StrUtf16(b.Wide.AsReadOnlySpan()) : StrLatin1(b.Latin.AsReadOnlySpan());
}
