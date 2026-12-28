using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using Regine.Unicode;
using SharpES.Ast;
using static SharpES.Parser.LexerTables;

namespace SharpES.Parser;

internal struct Token
{
    public byte Kind;
    /// <summary>A line end came before this token.</summary>
    public bool Nl;
    /// <summary>Written with an escape.</summary>
    public bool Esc;
    public uint From;
    public uint To;
    /// <summary>String index of a name, string, BigInt or private name.</summary>
    public uint Val;
    /// <summary>End of the previous token.</summary>
    public uint PrevTo;
    public double Num;
}

internal struct Decoded
{
    public uint Ch;
    public int Len;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Decoded(uint ch, int len) { Ch = ch; Len = len; }
}

internal struct TemplatePart
{
    /// <summary>String index, or AstConst.NIL when an escape in it is invalid.</summary>
    public uint Cooked;
    public uint Raw;
    /// <summary>Ended with a backtick, not with `${`.</summary>
    public bool Last;
    public uint BadAt;
}

internal struct RegexToken
{
    public uint Pattern;
    public uint Flags;
    public uint From;
}

internal sealed partial class Parser
{
    private const uint NOTHING = 0xFFFF_FFFFu;
    private const string OCTAL_ESCAPE = "Octal escape sequences are not allowed in strict mode";
    private const string OCTAL_NUMBER = "Octal literals are not allowed in strict mode";

    private static readonly Vector128<byte> IDENT_LO = Vector128.Create(
        (byte)0x1A, 0x1E, 0x1E, 0x1E, 0x1F, 0x1E, 0x1E, 0x1E,
        0x1E, 0x1E, 0x1C, 0x04, 0x04, 0x04, 0x04, 0x0C);

    private static readonly Vector128<byte> IDENT_HI = Vector128.Create(
        (byte)0x00, 0x00, 0x01, 0x02, 0x04, 0x08, 0x04, 0x10,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00);

    private static readonly double[] POWERS =
    [
        1.0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11,
        1e12, 1e13, 1e14, 1e15, 1e16, 1e17, 1e18, 1e19, 1e20, 1e21, 1e22
    ];

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool Fault(uint pos, string msg)
    {
        ErrMsg = msg;
        ErrPos = pos;
        Failed = true;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool Unexpected()
    {
        Token t = Tok;
        int at = (int)t.From;
        int to = (int)t.To;
        if (t.Kind == T_EOF) return Fault(t.From, "Unexpected end of input");
        if (t.Kind == T_NUM || t.Kind == T_BIGINT) return Fault(t.From, "Unexpected number");
        if (t.Kind == T_STR) return Fault(t.From, "Unexpected string");
        if (t.Kind == T_BACKTICK) return Fault(t.From, "Unexpected template string");
        string text = Encoding.UTF8.GetString(Src, at, to - at);
        if (t.Kind == T_NAME) return Fault(t.From, $"Unexpected identifier '{text}'");
        if (t.Kind == T_ESCKW) return Fault(t.From, "Keyword must not contain escaped characters");
        return Fault(t.From, $"Unexpected token '{text}'");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool StartsIdent(uint c)
    {
        if (c < 128u) return CLASS[(int)c] == 1;
        return UnicodeData.IsIdentifierStart((int)c);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ContinuesIdent(uint c)
    {
        if (c < 128u)
        {
            byte k = CLASS[(int)c];
            return k == 1 || k == 2;
        }
        return c == 0x200Cu || c == 0x200Du || UnicodeData.IsIdentifierPart((int)c);
    }

    /// <summary>White space beyond ASCII, without the line ends.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWideSpace(uint c) =>
        c == 0xA0u || c == 0xFEFFu || c == 0x1680u || (c >= 0x2000u && c <= 0x200Au) ||
        c == 0x202Fu || c == 0x205Fu || c == 0x3000u;

    /// <summary>
    /// Decodes the UTF-8 / WTF-8 character at <paramref name="at"/>.
    /// Broken UTF-8 yields U+FFFD one byte at a time; a 3-byte WTF-8 surrogate is let through.
    /// </summary>
    internal static Decoded Decode(byte[] s, int at)
    {
        uint a = s[at];
        if (a < 0x80u) return new Decoded(a, 1);
        if (at + 4 > s.Length) return new Decoded(0xFFFDu, 1);
        uint b = s[at + 1] ^ 0x80u;
        if (a < 0xC2u || b >= 64u) return new Decoded(0xFFFDu, 1);
        if (a < 0xE0u) return new Decoded(((a & 31u) << 6) | b, 2);
        uint c = s[at + 2] ^ 0x80u;
        if (c >= 64u) return new Decoded(0xFFFDu, 1);
        if (a < 0xF0u) return new Decoded(((a & 15u) << 12) | (b << 6) | c, 3);
        uint d = s[at + 3] ^ 0x80u;
        uint ch = ((a & 7u) << 18) | (b << 12) | (c << 6) | d;
        if (d >= 64u || a > 0xF4u || ch < 0x1_0000u || ch > 0x10_FFFFu) return new Decoded(0xFFFDu, 1);
        return new Decoded(ch, 4);
    }

    /// <summary>Appends <paramref name="c"/> in WTF-8. A trail surrogate after a lead joins it.</summary>
    private static void PushChar(ref ArenaVec<byte> @out, uint c)
    {
        if (c < 0x80u)
        {
            @out.Push((byte)c);
            return;
        }
        if (c < 0x800u)
        {
            @out.Push((byte)(0xC0u | (c >> 6)));
            @out.Push((byte)(0x80u | (c & 63u)));
            return;
        }
        if (c >= 0xDC00u && c <= 0xDFFFu)
        {
            int n = @out.Count;
            if (n >= 3 && @out[n - 3] == 0xED && @out[n - 2] >= 0xA0 && @out[n - 2] < 0xB0)
            {
                uint lead = (((uint)@out[n - 2] & 15u) << 6) | ((uint)@out[n - 1] & 63u);
                @out.Truncate(n - 3);
                PushChar(ref @out, 0x1_0000u + (lead << 10) + (c - 0xDC00u));
                return;
            }
        }
        if (c < 0x1_0000u)
        {
            @out.Push((byte)(0xE0u | (c >> 12)));
        }
        else
        {
            @out.Push((byte)(0xF0u | (c >> 18)));
            @out.Push((byte)(0x80u | ((c >> 12) & 63u)));
        }
        @out.Push((byte)(0x80u | ((c >> 6) & 63u)));
        @out.Push((byte)(0x80u | (c & 63u)));
    }

    /// <summary>Interns text that isn't in the source as-is.</summary>
    private uint InternText(ReadOnlySpan<byte> text)
    {
        int at = Extra.Count;
        Extra.EnsureCapacity(at + text.Length + 8);
        Extra.PushRange(text);
        for (int k = 0; k < 8; k++) Extra.Push(0);
        int before = Names.Strs.Count;
        uint id = LexerNames.Put(ref Names, Src, Extra.Items, IN_EXTRA, at, text.Length);
        Extra.Truncate((int)id == before ? at + text.Length : at);
        return id;
    }

    /// <summary>Interns <see cref="Buf"/> and empties it.</summary>
    private uint InternBuf()
    {
        uint id = InternText(Buf.AsReadOnlySpan());
        Buf.Clear();
        return id;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint InternSource(int at, int len) =>
        LexerNames.Put(ref Names, Src, Extra.Items, 0, at, len);

    /// <summary>
    /// Vector128 nibble-shuffle SIMD scan for the end of an ASCII identifier run from <paramref name="at"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int IdentEnd(byte[] s, int at)
    {
        ref byte baseRef = ref MemoryMarshal.GetArrayDataReference(s);
        Vector128<byte> lo = IDENT_LO;
        Vector128<byte> hi = IDENT_HI;
        Vector128<byte> mask15 = Vector128.Create((byte)0x0F);
        int i = at;
        while (true)
        {
            Vector128<byte> v = Vector128.LoadUnsafe(ref Unsafe.Add(ref baseRef, i));
            Vector128<byte> loIdx = v & mask15;
            Vector128<byte> hiIdx = (v.AsUInt16() >>> 4).AsByte() & mask15;
            Vector128<byte> ok = Vector128.Shuffle(lo, loIdx) & Vector128.Shuffle(hi, hiIdx);
            uint stop = Vector128.Equals(ok, Vector128<byte>.Zero).ExtractMostSignificantBits();
            if (stop != 0) return i + BitOperations.TrailingZeroCount(stop);
            i += 16;
        }
    }

    /// <summary>Short, unescaped names normally hit on the first probe.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint AsciiName(int at, int len)
    {
        if (len <= 8)
        {
            ulong w = LexerNames.LoadU64Le(Src, at) & LexerNames.LOW_BYTES[len];
            ulong h = LexerNames.Mix((ulong)len, w);
            ulong slot = Names.Slots[(int)(h & Names.Mask)];
            if (slot != 0 && (slot >> 32) == (h >> 32))
            {
                int id = (int)((slot & 0xFFFF_FFFFUL) - 1);
                if (Names.Info[id].Word == w && (int)Names.Strs[id].Len == len)
                    return (uint)id;
            }
        }
        return InternSource(at, len);
    }

    /// <summary>Reads the token after the current one into <see cref="Tok"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool NextToken()
    {
        Tok.PrevTo = Tok.To;
        Tok.Nl = false;
        Tok.Esc = false;
        return Scan();
    }

    private bool Scan()
    {
        byte[] src = Src;
        ref byte srcRef = ref MemoryMarshal.GetArrayDataReference(src);
        ReadOnlySpan<byte> cls = CLASS;
        int at = At;
        while (true)
        {
            byte c = src[at];
            byte k = cls[c];
            if (k >= 16)
            {
                Tok.From = (uint)at;
                Tok.To = (uint)(at + 1);
                Tok.Kind = (byte)(k - 16);
                At = at + 1;
                return true;
            }
            if (k == 1)
            {
                Tok.From = (uint)at;
                int to = at + 1;
                byte after = src[to];
                byte ak = cls[after];
                if (ak == 1 || ak == 2)
                {
                    to = IdentEnd(src, to);
                    after = src[to];
                }
                if (after >= 0x80 || after == (byte)'\\') return WideIdent(at);
                uint id;
                if (to - at == 1)
                {
                    id = One[c];
                    if (id == 0)
                    {
                        id = InternSource(at, 1);
                        One[c] = id;
                    }
                }
                else
                {
                    id = AsciiName(at, to - at);
                }
                Tok.To = (uint)to;
                Tok.Val = id;
                Tok.Kind = id < N_RESERVED ? (byte)(T_KEYWORD + id) : T_NAME;
                At = to;
                return true;
            }
            if (k == 3)
            {
                at += 1;
                continue;
            }
            if (k == 4)
            {
                Tok.Nl = true;
                at += 1;
                // Indentation comes in runs.
                Vector128<byte> sp = Vector128.Create((byte)' ');
                while (src[at] == (byte)' ')
                {
                    Vector128<byte> v = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcRef, at));
                    uint stop = (~Vector128.Equals(v, sp)).ExtractMostSignificantBits();
                    if (stop != 0)
                    {
                        at += BitOperations.TrailingZeroCount(stop);
                        break;
                    }
                    at += 16;
                }
                continue;
            }
            if (k == 2) return Number(at);
            if (k == 5) return StringLit(at);
            if (k == 6)
            {
                Decoded d = Decode(src, at);
                if (d.Ch == 0x2028u || d.Ch == 0x2029u)
                {
                    Tok.Nl = true;
                    at += 3;
                    continue;
                }
                if (IsWideSpace(d.Ch))
                {
                    at += d.Len;
                    continue;
                }
                return WideIdent(at);
            }
            if (c == (byte)'/')
            {
                byte d = src[at + 1];
                if (d == (byte)'/')
                {
                    at = LineEnd(src, at + 2, End);
                    continue;
                }
                if (d == (byte)'*')
                {
                    at = SkipBlockComment(at);
                    if (Failed) return false;
                    continue;
                }
            }
            else if (c == (byte)'<')
            {
                if (!IsModule && src[at + 1] == (byte)'!' && src[at + 2] == (byte)'-' && src[at + 3] == (byte)'-')
                {
                    at = LineEnd(src, at + 4, End);
                    continue;
                }
            }
            else if (c == (byte)'-')
            {
                if (!IsModule && src[at + 1] == (byte)'-' && src[at + 2] == (byte)'>' && Tok.Nl)
                {
                    at = LineEnd(src, at + 3, End);
                    continue;
                }
            }
            return Punctuator(at, c);
        }
    }

    /// <summary>The first line end at or after <paramref name="at"/>, or <paramref name="end"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LineEnd(byte[] s, int at, int end)
    {
        ref byte baseRef = ref MemoryMarshal.GetArrayDataReference(s);
        Vector256<byte> vLf = Vector256.Create((byte)'\n');
        Vector256<byte> vCr = Vector256.Create((byte)'\r');
        Vector256<byte> vE2 = Vector256.Create((byte)0xE2);
        int i = at;
        while (i < end)
        {
            Vector256<byte> v = Vector256.LoadUnsafe(ref Unsafe.Add(ref baseRef, i));
            uint m = (Vector256.Equals(v, vLf) | Vector256.Equals(v, vCr) | Vector256.Equals(v, vE2)).ExtractMostSignificantBits();
            if (m == 0)
            {
                i += 32;
                continue;
            }
            i += BitOperations.TrailingZeroCount(m);
            if (i >= end) return end;
            if (s[i] != 0xE2) return i;
            if (s[i + 1] == 0x80 && (s[i + 2] == 0xA8 || s[i + 2] == 0xA9)) return i;
            i += 1;
        }
        return end;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int SkipBlockComment(int at)
    {
        byte[] s = Src;
        ref byte baseRef = ref MemoryMarshal.GetArrayDataReference(s);
        Vector256<byte> vStar = Vector256.Create((byte)'*');
        Vector256<byte> vLf = Vector256.Create((byte)'\n');
        Vector256<byte> vCr = Vector256.Create((byte)'\r');
        Vector256<byte> vE2 = Vector256.Create((byte)0xE2);
        int i = at + 2;
        while (i < End)
        {
            Vector256<byte> v = Vector256.LoadUnsafe(ref Unsafe.Add(ref baseRef, i));
            uint m = (Vector256.Equals(v, vStar) | Vector256.Equals(v, vLf) | Vector256.Equals(v, vCr) | Vector256.Equals(v, vE2)).ExtractMostSignificantBits();
            if (m == 0)
            {
                i += 32;
                continue;
            }
            i += BitOperations.TrailingZeroCount(m);
            if (i >= End) break;
            byte c = s[i];
            if (c == (byte)'*')
            {
                if (s[i + 1] == (byte)'/') return i + 2;
            }
            else if (c != 0xE2)
            {
                Tok.Nl = true;
            }
            else if (s[i + 1] == 0x80 && (s[i + 2] == 0xA8 || s[i + 2] == 0xA9))
            {
                Tok.Nl = true;
            }
            i += 1;
        }
        Fault((uint)at, "Unterminated comment");
        return at;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Done(int at, int len, byte kind)
    {
        Tok.From = (uint)at;
        Tok.To = (uint)(at + len);
        Tok.Kind = kind;
        At = at + len;
        return true;
    }

    private bool Punctuator(int at, byte c)
    {
        byte[] s = Src;
        byte d = s[at + 1];
        byte e = s[at + 2];
        switch (c)
        {
            case (byte)'.':
                if (d >= (byte)'0' && d <= (byte)'9') return Number(at);
                if (d == (byte)'.' && e == (byte)'.') return Done(at, 3, T_ELLIPSIS);
                return Done(at, 1, T_DOT);
            case (byte)'=':
                if (d == (byte)'=')
                {
                    if (e == (byte)'=') return Done(at, 3, T_SEQ);
                    return Done(at, 2, T_EQ);
                }
                if (d == (byte)'>') return Done(at, 2, T_ARROW);
                return Done(at, 1, T_ASSIGN);
            case (byte)'!':
                if (d == (byte)'=')
                {
                    if (e == (byte)'=') return Done(at, 3, T_SNE);
                    return Done(at, 2, T_NE);
                }
                return Done(at, 1, T_NOT);
            case (byte)'&':
                if (d == (byte)'&')
                {
                    if (e == (byte)'=') return Done(at, 3, T_LAND_A);
                    return Done(at, 2, T_LAND);
                }
                if (d == (byte)'=') return Done(at, 2, T_AND_A);
                return Done(at, 1, T_BAND);
            case (byte)'|':
                if (d == (byte)'|')
                {
                    if (e == (byte)'=') return Done(at, 3, T_LOR_A);
                    return Done(at, 2, T_LOR);
                }
                if (d == (byte)'=') return Done(at, 2, T_OR_A);
                return Done(at, 1, T_BOR);
            case (byte)'?':
                if (d == (byte)'?')
                {
                    if (e == (byte)'=') return Done(at, 3, T_NULLISH_A);
                    return Done(at, 2, T_NULLISH);
                }
                if (d == (byte)'.' && !(e >= (byte)'0' && e <= (byte)'9')) return Done(at, 2, T_OPTDOT);
                return Done(at, 1, T_QUESTION);
            case (byte)'+':
                if (d == (byte)'+') return Done(at, 2, T_INC);
                if (d == (byte)'=') return Done(at, 2, T_ADD_A);
                return Done(at, 1, T_ADD);
            case (byte)'-':
                if (d == (byte)'-') return Done(at, 2, T_DEC);
                if (d == (byte)'=') return Done(at, 2, T_SUB_A);
                return Done(at, 1, T_SUB);
            case (byte)'*':
                if (d == (byte)'*')
                {
                    if (e == (byte)'=') return Done(at, 3, T_EXP_A);
                    return Done(at, 2, T_EXP);
                }
                if (d == (byte)'=') return Done(at, 2, T_MUL_A);
                return Done(at, 1, T_MUL);
            case (byte)'/':
                if (d == (byte)'=') return Done(at, 2, T_DIV_A);
                return Done(at, 1, T_DIV);
            case (byte)'%':
                if (d == (byte)'=') return Done(at, 2, T_MOD_A);
                return Done(at, 1, T_MOD);
            case (byte)'^':
                if (d == (byte)'=') return Done(at, 2, T_XOR_A);
                return Done(at, 1, T_BXOR);
            case (byte)'<':
                if (d == (byte)'<')
                {
                    if (e == (byte)'=') return Done(at, 3, T_SHL_A);
                    return Done(at, 2, T_SHL);
                }
                if (d == (byte)'=') return Done(at, 2, T_LE);
                return Done(at, 1, T_LT);
            case (byte)'>':
                if (d == (byte)'>')
                {
                    if (e == (byte)'>')
                    {
                        if (s[at + 3] == (byte)'=') return Done(at, 4, T_USHR_A);
                        return Done(at, 3, T_USHR);
                    }
                    if (e == (byte)'=') return Done(at, 3, T_SHR_A);
                    return Done(at, 2, T_SHR);
                }
                if (d == (byte)'=') return Done(at, 2, T_GE);
                return Done(at, 1, T_GT);
            case (byte)'#':
                return PrivateName(at);
            case (byte)'\\':
                return WideIdent(at);
            default:
                if (at >= End)
                {
                    Tok.From = (uint)End;
                    Tok.To = (uint)End;
                    Tok.Kind = T_EOF;
                    At = End;
                    return true;
                }
                return Fault((uint)at, "Invalid or unexpected token");
        }
    }

    /// <summary>An identifier with an escape or a character beyond ASCII.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool WideIdent(int at)
    {
        Buf.Clear();
        int to = IdentText(at);
        if (Failed) return false;
        uint id = InternBuf();
        Tok.From = (uint)at;
        Tok.To = (uint)to;
        Tok.Val = id;
        Tok.Kind = id < N_RESERVED ? (Tok.Esc ? T_ESCKW : (byte)(T_KEYWORD + id)) : T_NAME;
        At = to;
        return true;
    }

    /// <summary>Appends the identifier at <paramref name="at"/> to <see cref="Buf"/>, sets <see cref="Token.Esc"/>, and returns end offset.</summary>
    private int IdentText(int at)
    {
        byte[] s = Src;
        int i = at;
        while (true)
        {
            byte c = s[i];
            uint ch = c;
            int len = 1;
            if (c == (byte)'\\')
            {
                if (s[i + 1] != (byte)'u') { Fault((uint)i, "Invalid Unicode escape sequence"); return i; }
                Decoded e = UnicodeEscape(s, i + 2);
                if (e.Len == 0) { Fault((uint)i, "Invalid Unicode escape sequence"); return i; }
                Tok.Esc = true;
                ch = e.Ch;
                len = e.Len + 2;
                if (!(i == at ? StartsIdent(ch) : ContinuesIdent(ch)))
                {
                    Fault((uint)i, "Invalid Unicode escape sequence");
                    return i;
                }
            }
            else
            {
                if (c >= 0x80)
                {
                    Decoded d = Decode(s, i);
                    ch = d.Ch;
                    len = d.Len;
                }
                if (!(i == at ? StartsIdent(ch) : ContinuesIdent(ch)))
                {
                    if (i == at) Fault((uint)i, "Invalid or unexpected token");
                    return i;
                }
            }
            PushChar(ref Buf, ch);
            i += len;
        }
    }

    private bool PrivateName(int at)
    {
        byte[] s = Src;
        int to = IdentEnd(s, at + 1);
        byte c = s[at + 1];
        bool simple = to > at + 1 && !(c >= (byte)'0' && c <= (byte)'9') && s[to] < 0x80 && s[to] != (byte)'\\';
        uint id;
        if (simple)
        {
            id = InternSource(at, to - at);
        }
        else
        {
            Buf.Clear();
            Buf.Push((byte)'#');
            to = IdentText(at + 1);
            if (Failed) return false;
            id = InternBuf();
        }
        Tok.Val = id;
        return Done(at, to - at, T_PRIVATE);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint HexValue(byte c)
    {
        if (c >= (byte)'0' && c <= (byte)'9') return (uint)(c - (byte)'0');
        byte l = (byte)(c | 32);
        if (l >= (byte)'a' && l <= (byte)'f') return (uint)(l - (byte)'a') + 10u;
        return 16u;
    }

    /// <summary>The rest of `\u` from <paramref name="at"/>: `XXXX` or `{X...}`. `Len == 0` means malformed.</summary>
    private static Decoded UnicodeEscape(byte[] s, int at)
    {
        uint ch = 0;
        if (s[at] == (byte)'{')
        {
            int i = at + 1;
            while (true)
            {
                uint h = HexValue(s[i]);
                if (h == 16u) break;
                ch = ch * 16u + h;
                if (ch > 0x10_FFFFu) return new Decoded(0, 0);
                i += 1;
            }
            if (i == at + 1 || s[i] != (byte)'}') return new Decoded(0, 0);
            return new Decoded(ch, i + 1 - at);
        }
        for (int i = 0; i < 4; i++)
        {
            uint h = HexValue(s[at + i]);
            if (h == 16u) return new Decoded(0, 0);
            ch = ch * 16u + h;
        }
        return new Decoded(ch, 4);
    }

    /// <summary>
    /// What a backslash in a string or template stands for.
    /// `Len` counts from the backslash and is 0 for a bad escape. `Ch` is NOTHING for a line continuation.
    /// </summary>
    private static Decoded Escape(byte[] s, int at)
    {
        byte c = s[at + 1];
        switch (c)
        {
            case (byte)'n': return new Decoded(10, 2);
            case (byte)'t': return new Decoded(9, 2);
            case (byte)'r': return new Decoded(13, 2);
            case (byte)'b': return new Decoded(8, 2);
            case (byte)'f': return new Decoded(12, 2);
            case (byte)'v': return new Decoded(11, 2);
            case (byte)'\r': return new Decoded(NOTHING, s[at + 2] == (byte)'\n' ? 3 : 2);
            case (byte)'\n': return new Decoded(NOTHING, 2);
            case (byte)'x':
            {
                uint a = HexValue(s[at + 2]);
                uint b = HexValue(s[at + 3]);
                if (a == 16u || b == 16u) return new Decoded(0, 0);
                return new Decoded(a * 16u + b, 4);
            }
            case (byte)'u':
            {
                Decoded e = UnicodeEscape(s, at + 2);
                if (e.Len == 0) return e;
                return new Decoded(e.Ch, e.Len + 2);
            }
            default:
            {
                if (c < 0x80) return new Decoded(c, 2);
                Decoded d = Decode(s, at + 1);
                if (d.Ch == 0x2028u || d.Ch == 0x2029u) return new Decoded(NOTHING, 4);
                if (d.Ch == 0xFFFDu && d.Len == 1) return new Decoded(0xFFFDu, 2);
                return new Decoded(d.Ch, d.Len + 1);
            }
        }
    }

    private bool StringLit(int at)
    {
        byte[] s = Src;
        ref byte baseRef = ref MemoryMarshal.GetArrayDataReference(s);
        byte quote = s[at];
        Vector256<byte> vQuote = Vector256.Create(quote);
        Vector256<byte> vBs = Vector256.Create((byte)'\\');
        Vector256<byte> vLf = Vector256.Create((byte)'\n');
        Vector256<byte> vCr = Vector256.Create((byte)'\r');
        int i = at + 1;
        bool plain = true;
        int from = i;
        while (true)
        {
            if (i >= End) return Fault((uint)at, "Unterminated string literal");
            Vector256<byte> v = Vector256.LoadUnsafe(ref Unsafe.Add(ref baseRef, i));
            uint m = (Vector256.Equals(v, vQuote) | Vector256.Equals(v, vBs) | Vector256.Equals(v, vLf) | Vector256.Equals(v, vCr)).ExtractMostSignificantBits();
            if (m == 0)
            {
                i += 32;
                continue;
            }
            i += BitOperations.TrailingZeroCount(m);
            if (i >= End) return Fault((uint)at, "Unterminated string literal");
            byte c = s[i];
            if (c == quote) break;
            if (c != (byte)'\\') return Fault((uint)at, "Unterminated string literal");
            if (plain)
            {
                plain = false;
                Buf.Clear();
            }
            Buf.PushRange(new ReadOnlySpan<byte>(s, from, i - from));
            i = StringEscape(i);
            if (Failed) return false;
            from = i;
        }
        uint id;
        if (plain)
        {
            id = InternSource(at + 1, i - at - 1);
        }
        else
        {
            Buf.PushRange(new ReadOnlySpan<byte>(s, from, i - from));
            id = InternBuf();
            Tok.Esc = true;
        }
        Tok.Val = id;
        return Done(at, i + 1 - at, T_STR);
    }

    /// <summary>Appends what the escape at <paramref name="at"/> stands for to <see cref="Buf"/> and returns end offset.</summary>
    private int StringEscape(int at)
    {
        byte[] s = Src;
        byte c = s[at + 1];
        if (c >= (byte)'0' && c <= (byte)'9')
        {
            byte d = s[at + 2];
            if (c == (byte)'0' && !(d >= (byte)'0' && d <= (byte)'9'))
            {
                Buf.Push(0);
                return at + 2;
            }
            // Octal, or `\8` and `\9`: only in sloppy code.
            if (OctalAt == AstConst.NIL) OctalAt = (uint)at;
            if (Cx.Strict) { Fault((uint)at, OCTAL_ESCAPE); return at; }
            if (c >= (byte)'8')
            {
                Buf.Push(c);
                return at + 2;
            }
            uint n = (uint)(c - (byte)'0');
            int i = at + 2;
            int most = c <= (byte)'3' ? at + 4 : at + 3;
            while (i < most && s[i] >= (byte)'0' && s[i] <= (byte)'7')
            {
                n = n * 8u + (uint)(s[i] - (byte)'0');
                i += 1;
            }
            PushChar(ref Buf, n);
            return i;
        }
        Decoded e = Escape(s, at);
        if (e.Len == 0)
        {
            if (c == (byte)'x') Fault((uint)at, "Invalid hexadecimal escape sequence");
            else Fault((uint)at, "Invalid Unicode escape sequence");
            return at;
        }
        if (at + e.Len > End) { Fault((uint)at, "Unterminated string literal"); return at; }
        if (e.Ch != NOTHING) PushChar(ref Buf, e.Ch);
        return at + e.Len;
    }

    /// <summary>
    /// Reads literal text of a template from <paramref name="at"/>, just after the backtick or `}`.
    /// Leaves the lexer after the closing backtick or `${`.
    /// </summary>
    private TemplatePart ReadTemplatePart(int at)
    {
        byte[] s = Src;
        ref byte baseRef = ref MemoryMarshal.GetArrayDataReference(s);
        Vector256<byte> vTick = Vector256.Create((byte)'`');
        Vector256<byte> vBs = Vector256.Create((byte)'\\');
        Vector256<byte> vDollar = Vector256.Create((byte)'$');
        Vector256<byte> vCr = Vector256.Create((byte)'\r');
        int i = at;
        uint badAt = AstConst.NIL;
        bool plain = true;
        int from = i;
        Buf.Clear();
        Raw.Clear();
        while (true)
        {
            if (i >= End) { Fault((uint)at, "Unterminated template literal"); return default; }
            Vector256<byte> v = Vector256.LoadUnsafe(ref Unsafe.Add(ref baseRef, i));
            uint m = (Vector256.Equals(v, vTick) | Vector256.Equals(v, vBs) | Vector256.Equals(v, vDollar) | Vector256.Equals(v, vCr)).ExtractMostSignificantBits();
            if (m == 0)
            {
                i += 32;
                continue;
            }
            i += BitOperations.TrailingZeroCount(m);
            if (i >= End) { Fault((uint)at, "Unterminated template literal"); return default; }
            byte c = s[i];
            if (c == (byte)'`') break;
            if (c == (byte)'$')
            {
                if (s[i + 1] == (byte)'{') break;
                i += 1;
                continue;
            }
            plain = false;
            Buf.PushRange(new ReadOnlySpan<byte>(s, from, i - from));
            Raw.PushRange(new ReadOnlySpan<byte>(s, from, i - from));
            if (c == (byte)'\r')
            {
                Buf.Push((byte)'\n');
                Raw.Push((byte)'\n');
                i += s[i + 1] == (byte)'\n' ? 2 : 1;
                from = i;
                continue;
            }
            byte d = s[i + 1];
            Decoded e = Escape(s, i);
            if (d >= (byte)'0' && d <= (byte)'9')
            {
                byte f = s[i + 2];
                e = d == (byte)'0' && !(f >= (byte)'0' && f <= (byte)'9') ? new Decoded(0, 2) : new Decoded(0, 0);
            }
            if (e.Len == 0)
            {
                if (badAt == AstConst.NIL) badAt = (uint)i;
                e = new Decoded(NOTHING, 2);
            }
            if (i + e.Len > End) { Fault((uint)at, "Unterminated template literal"); return default; }
            if (e.Ch != NOTHING) PushChar(ref Buf, e.Ch);
            if (d == (byte)'\r')
            {
                Raw.Push((byte)'\\');
                Raw.Push((byte)'\n');
            }
            else
            {
                Raw.PushRange(new ReadOnlySpan<byte>(s, i, e.Len));
            }
            i += e.Len;
            from = i;
        }
        bool last = s[i] == (byte)'`';
        uint raw;
        uint cooked;
        if (plain)
        {
            raw = InternSource(at, i - at);
            cooked = raw;
        }
        else
        {
            Buf.PushRange(new ReadOnlySpan<byte>(s, from, i - from));
            Raw.PushRange(new ReadOnlySpan<byte>(s, from, i - from));
            cooked = InternBuf();
            raw = InternText(Raw.AsReadOnlySpan());
            Raw.Clear();
        }
        At = i + (last ? 1 : 2);
        Tok.To = (uint)At;
        return new TemplatePart
        {
            Cooked = badAt == AstConst.NIL ? cooked : AstConst.NIL,
            Raw = raw,
            Last = last,
            BadAt = badAt,
        };
    }

    /// <summary>Reads the regular expression whose `/` is the current token, and moves past it.</summary>
    private RegexToken ReadRegexToken()
    {
        byte[] s = Src;
        int start = (int)Tok.From;
        int i = start + 1;
        bool inClass = false;
        while (true)
        {
            if (i >= End) { Fault((uint)start, "Invalid regular expression: missing /"); return default; }
            byte c = s[i];
            if (c == (byte)'\\')
            {
                i += 1;
                c = s[i];
            }
            else if (c == (byte)'[')
            {
                inClass = true;
            }
            else if (c == (byte)']')
            {
                inClass = false;
            }
            else if (c == (byte)'/' && !inClass)
            {
                break;
            }
            if (c == (byte)'\n' || c == (byte)'\r' || (c == 0xE2 && s[i + 1] == 0x80 && (s[i + 2] | 1) == 0xA9))
            {
                Fault((uint)start, "Invalid regular expression: missing /");
                return default;
            }
            i += 1;
        }
        uint pattern = InternSource(start + 1, i - start - 1);
        int to = IdentEnd(s, i + 1);
        byte after = s[to];
        if (after == (byte)'\\' || (after >= 0x80 && ContinuesIdent(Decode(s, to).Ch)))
        {
            Fault((uint)to, "Invalid regular expression flags");
            return default;
        }
        uint flags = InternSource(i + 1, to - i - 1);
        At = to;
        Tok.To = (uint)to;
        return new RegexToken { Pattern = pattern, Flags = flags, From = (uint)start };
    }

    private bool Number(int at)
    {
        byte[] s = Src;
        ReadOnlySpan<byte> cls = CLASS;
        int i = at;
        ulong n = 0;
        byte c = s[i];
        // Up to 15 digits and a short fraction are exact as an integer over a power of ten.
        while (c >= (byte)'0' && c <= (byte)'9' && i < at + 16)
        {
            n = n * 10UL + (ulong)(c - (byte)'0');
            i += 1;
            c = s[i];
        }
        int digits = i - at;
        if (digits <= 15 && (s[at] != (byte)'0' || digits == 1))
        {
            if (c == (byte)'.')
            {
                int dot = i;
                i += 1;
                c = s[i];
                while (c >= (byte)'0' && c <= (byte)'9' && i < at + 17)
                {
                    n = n * 10UL + (ulong)(c - (byte)'0');
                    i += 1;
                    c = s[i];
                }
                if (i - at <= 16 && i - at > 1 && cls[c] != 1 && c < 0x80 && c != (byte)'\\' && !(c >= (byte)'0' && c <= (byte)'9'))
                {
                    Tok.Num = (double)n / POWERS[i - dot - 1];
                    return Done(at, i - at, T_NUM);
                }
            }
            else if (cls[c] != 1 && c < 0x80 && c != (byte)'\\')
            {
                Tok.Num = (double)n;
                return Done(at, i - at, T_NUM);
            }
        }
        return SlowNumber(at);
    }

    /// <summary>Digits of <paramref name="numBase"/> with separators from <paramref name="at"/>, appended to <see cref="Buf"/>.</summary>
    private int Digits(int at, uint numBase)
    {
        byte[] s = Src;
        int i = at;
        bool lastSep = true;
        while (true)
        {
            byte c = s[i];
            if (c == (byte)'_')
            {
                if (lastSep) { Fault((uint)i, "Numeric separators are not allowed here"); return i; }
                lastSep = true;
                i += 1;
                continue;
            }
            if (HexValue(c) >= numBase) break;
            Buf.Push(c);
            lastSep = false;
            i += 1;
        }
        if (lastSep && i > at)
        {
            Fault((uint)(i - 1), "Numeric separators are not allowed at the end of numeric literals");
            return i;
        }
        return i;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool SlowNumber(int at)
    {
        byte[] s = Src;
        Buf.Clear();
        byte a = s[at];
        byte b = (byte)(s[at + 1] | 32);
        uint numBase = a != (byte)'0' ? 10u : b == (byte)'x' ? 16u : b == (byte)'o' ? 8u : b == (byte)'b' ? 2u : 10u;
        int i = at;
        bool big = false;
        double value = 0.0;
        if (numBase != 10u)
        {
            Buf.Push((byte)'0');
            Buf.Push(b);
            i = Digits(at + 2, numBase);
            if (Failed) return false;
            if (i == at + 2) return Fault((uint)at, "Invalid or unexpected token");
            big = s[i] == (byte)'n';
            if (!big) value = BinaryValue(Buf.AsReadOnlySpan()[2..], numBase);
        }
        else if (a == (byte)'0' && ((s[at + 1] >= (byte)'0' && s[at + 1] <= (byte)'9') || s[at + 1] == (byte)'_'))
        {
            // `017` is octal and `089` decimal, only in sloppy code and without separators.
            if (OctalAt == AstConst.NIL) OctalAt = (uint)at;
            if (s[at + 1] == (byte)'_') return Fault((uint)(at + 1), "Numeric separator can not be used after leading 0");
            if (Cx.Strict) return Fault((uint)at, OCTAL_NUMBER);
            bool octal = true;
            while (s[i] >= (byte)'0' && s[i] <= (byte)'9')
            {
                if (s[i] >= (byte)'8') octal = false;
                Buf.Push(s[i]);
                i += 1;
            }
            if (octal)
            {
                value = BinaryValue(Buf.AsReadOnlySpan(), 8u);
            }
            else
            {
                i = Fraction(i);
                if (Failed) return false;
                value = DecimalValue(Buf.AsReadOnlySpan());
            }
        }
        else
        {
            if (a != (byte)'.')
            {
                i = Digits(at, 10u);
                if (Failed) return false;
            }
            if (s[i] == (byte)'n' && a != (byte)'.')
            {
                big = true;
            }
            else
            {
                i = Fraction(i);
                if (Failed) return false;
                value = DecimalValue(Buf.AsReadOnlySpan());
            }
        }
        if (big) i += 1;
        byte c = s[i];
        if (c == (byte)'\\' || ContinuesIdent(Decode(s, i).Ch))
            return Fault((uint)i, "Identifier starts immediately after numeric literal");
        if (big) Tok.Val = InternBuf();
        Tok.Num = value;
        return Done(at, i - at, big ? T_BIGINT : T_NUM);
    }

    /// <summary>`.digits` and `e+digits` from <paramref name="at"/>, appended to <see cref="Buf"/>.</summary>
    private int Fraction(int at)
    {
        byte[] s = Src;
        int i = at;
        if (s[i] == (byte)'.')
        {
            if (s[i + 1] == (byte)'_') { Fault((uint)(i + 1), "Numeric separators are not allowed here"); return i; }
            Buf.Push((byte)'.');
            i = Digits(i + 1, 10u);
            if (Failed) return i;
            // The standard's grammar allows `1.` but the converter wants a digit.
            Buf.Push((byte)'0');
        }
        if ((s[i] | 32) == (byte)'e')
        {
            Buf.Push((byte)'e');
            i += 1;
            if (s[i] == (byte)'+' || s[i] == (byte)'-')
            {
                Buf.Push(s[i]);
                i += 1;
            }
            int from = i;
            i = Digits(i, 10u);
            if (Failed) return i;
            if (i == from) { Fault((uint)at, "Invalid or unexpected token"); return i; }
        }
        return i;
    }

    private static double DecimalValue(ReadOnlySpan<byte> text)
    {
        if (text.Length > 0 && text[0] == (byte)'.')
        {
            int len = text.Length + 1;
            byte[]? rented = null;
            Span<byte> buf = len <= 128 ? stackalloc byte[len] : (rented = new byte[len]);
            buf[0] = (byte)'0';
            text.CopyTo(buf[1..]);
            return double.TryParse(buf, NumberStyles.Float, CultureInfo.InvariantCulture, out double v0) ? v0 : 0.0;
        }
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0.0;
    }

    /// <summary>Digits in a base that is a power of two, rounded to nearest even.</summary>
    private static double BinaryValue(ReadOnlySpan<byte> text, uint numBase)
    {
        int bits = numBase == 16u ? 4 : numBase == 8u ? 3 : 1;
        ulong n = 0;
        ulong exp = 0;
        bool sticky = false;
        foreach (byte c in text)
        {
            uint d = HexValue(c);
            for (int k = 0; k < bits; k++)
            {
                uint bit = (d >> (bits - 1 - k)) & 1u;
                if ((n >> 62) == 0)
                {
                    n = n * 2UL + bit;
                }
                else
                {
                    exp += 1;
                    if (bit == 1u) sticky = true;
                }
            }
        }
        if (sticky) n |= 1UL;
        if (exp > 1100UL) return double.PositiveInfinity;
        double v = (double)n;
        while (exp > 0)
        {
            v *= 2.0;
            exp -= 1;
        }
        return v;
    }
}
