using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SharpES.Ast;

namespace SharpES.Parser;

/// <summary>
/// Interned text table with 8-byte ulong Word fast interning
/// (direct port of blood-browser pkg/engine/js/lexer_names.blood).
/// </summary>
internal static class LexerNames
{
    public static ReadOnlySpan<ulong> LOW_BYTES =>
    [
        0UL, 0xFFUL, 0xFFFFUL, 0xFF_FFFFUL, 0xFFFF_FFFFUL,
        0xFF_FFFF_FFFFUL, 0xFFFF_FFFF_FFFFUL, 0xFF_FFFF_FFFF_FFFFUL, 0xFFFF_FFFF_FFFF_FFFFUL
    ];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Mix(ulong h, ulong w)
    {
        ulong x = unchecked((h ^ w) * 0x9E37_79B9_7F4A_7C15UL);
        return x ^ (x >> 32);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong LoadU64Le(byte[] t, int at)
    {
        ulong w = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(t), at));
        return BitConverter.IsLittleEndian ? w : BinaryPrimitives.ReverseEndianness(w);
    }

    public static ParseNames New(int hint)
    {
        // A script of two kilobytes has few names beside the 69 every parser starts with.
        int cap = hint <= 64 ? 256 : 1024;
        while (cap < hint) cap *= 2;
        return new ParseNames
        {
            Slots = ArenaVec<ulong>.Filled(cap, 0UL),
            Mask = (ulong)(cap - 1),
            Info = new ArenaVec<NameInfo>(cap / 2),
            Strs = new ArenaVec<StrRange>(cap / 2),
        };
    }

    public static ulong HashLong(byte[] t, int at, int len)
    {
        ulong h = (ulong)len;
        int i = 0;
        while (i + 8 < len)
        {
            h = Mix(h, LoadU64Le(t, at + i));
            i += 8;
        }
        return Mix(h, LoadU64Le(t, at + len - 8));
    }

    /// <summary>
    /// Interns the text at <paramref name="at"/>..<paramref name="at"/>+<paramref name="len"/>
    /// of <paramref name="src"/>, or of <paramref name="extra"/> when <paramref name="tag"/> is IN_EXTRA.
    /// The source buffer must have at least 8 bytes available at <paramref name="at"/>.
    /// </summary>
    public static uint Put(ref ParseNames n, byte[] src, byte[] extra, uint tag, int at, int len)
    {
        byte[] t = tag == 0 ? src : extra;
        ulong word = LoadU64Le(t, at);
        ulong h;
        if (len <= 8)
        {
            word &= LOW_BYTES[len];
            h = Mix((ulong)len, word);
        }
        else
        {
            h = HashLong(t, at, len);
        }
        ulong want = h >> 32;
        ulong mask = n.Mask;
        ulong i = h & mask;
        ulong[] slots = n.Slots.Items;
        NameInfo[] info = n.Info.Items;
        StrRange[] strs = n.Strs.Items;
        while (true)
        {
            ulong slot = slots[(int)i];
            if (slot == 0) break;
            if ((slot >> 32) == want)
            {
                int id = (int)((slot & 0xFFFF_FFFFUL) - 1);
                if (info[id].Word == word)
                {
                    StrRange r = strs[id];
                    if ((int)r.Len == len)
                    {
                        if (len <= 8) return (uint)id;
                        int from = (int)(r.From & 0x7FFF_FFFFu);
                        ReadOnlySpan<byte> existing = r.From >= LexerTables.IN_EXTRA
                            ? new ReadOnlySpan<byte>(extra, from, len)
                            : new ReadOnlySpan<byte>(src, from, len);
                        if (existing.SequenceEqual(new ReadOnlySpan<byte>(t, at, len)))
                            return (uint)id;
                    }
                }
            }
            i = (i + 1) & mask;
        }
        uint newId = (uint)n.Strs.Count;
        slots[(int)i] = (want << 32) | ((ulong)newId + 1UL);
        n.Strs.Push(new StrRange { From = (uint)at | tag, Len = (uint)len });
        n.Info.Push(new NameInfo { Word = word, Pending = AstConst.NIL, Bind = AstConst.NIL });
        if ((ulong)newId * 2UL >= mask) Grow(ref n, src, extra);
        return newId;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Grow(ref ParseNames n, byte[] src, byte[] extra)
    {
        int cap = (int)((n.Mask + 1UL) * 4UL);
        var slots = ArenaVec<ulong>.Filled(cap, 0UL);
        ulong mask = (ulong)(cap - 1);
        int count = n.Strs.Count;
        StrRange[] strs = n.Strs.Items;
        NameInfo[] info = n.Info.Items;
        ulong[] slotArr = slots.Items;
        for (int id = 0; id < count; id++)
        {
            StrRange r = strs[id];
            int len = (int)r.Len;
            int at = (int)(r.From & 0x7FFF_FFFFu);
            ulong h = len <= 8
                ? Mix((ulong)len, info[id].Word)
                : (r.From >= LexerTables.IN_EXTRA ? HashLong(extra, at, len) : HashLong(src, at, len));
            ulong i = h & mask;
            while (slotArr[(int)i] != 0) i = (i + 1) & mask;
            slotArr[(int)i] = ((h >> 32) << 32) | ((ulong)id + 1UL);
        }
        n.Slots = slots;
        n.Mask = mask;
    }

    public static ulong Bytes(in ParseNames n) =>
        (ulong)n.Slots.Capacity * 8UL + (ulong)n.Info.Capacity * (ulong)Unsafe.SizeOf<NameInfo>();
}
