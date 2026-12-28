using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using static SharpES.Constants;

namespace SharpES.Builtins;

/// <summary>
/// ECMAScript String constructor, static methods, String.prototype (non-RegExp + @@iterator + Annex B HTML),
/// and Annex B global escape/unescape
/// (direct port of blood-browser string.blood, string_escape.blood, and String iterator from iterator.blood).
/// </summary>
public static class StringsBuiltins
{
    private static readonly string[] HtmlTags =
    [
        "a", "big", "blink", "b", "tt", "font", "font", "i", "a", "small", "strike", "sub", "sup"
    ];

    public static void Install(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(Dispatch));

        // String.prototype is itself a String object with [[StringData]] = "".
        // Preserve any properties already installed on the placeholder P_STRING (e.g. if RegExpBuiltins ran first).
        JsValue oldProto = rt.Proto(P_STRING);
        JsValue p;
        if (oldProto.IsObject && rt.ClassOf(oldProto) == CLASS_STRING)
        {
            p = oldProto;
        }
        else
        {
            p = rt.NewObjectWith(rt.Proto(P_OBJECT), CLASS_STRING, 1);
            rt.SetHidden(p, 0, JsValue.EmptyString);
            if (oldProto.IsObject && rt.OwnKeys(oldProto.Ix, out ArenaVec<JsKey> existingKeys))
            {
                for (int i = 0; i < existingKeys.Count; i++)
                {
                    JsKey k = existingKeys.Items[i];
                    if (rt.GetOwn(oldProto.Ix, k, out Desc? d) && d.HasValue)
                        rt.OrdinaryDefine(p.Ix, k, d.Value);
                }
            }
            rt.SetIntrinsic(P_STRING, p);
        }

        JsValue ctor = rt.NewCtor(m, 0, "String", 1, p);
        rt.DefineGlobal("String", ctor);

        rt.Install(ctor, m, [
            new Def("fromCharCode", 1, 1),
            new Def("fromCodePoint", 2, 1),
            new Def("raw", 3, 1)
        ]);

        rt.Install(p, m, [
            new Def("toString", 5, 0),
            new Def("valueOf", 6, 0),
            new Def("at", 7, 1),
            new Def("charAt", 8, 1),
            new Def("charCodeAt", 9, 1),
            new Def("codePointAt", 10, 1),
            new Def("concat", 11, 1),
            new Def("endsWith", 12, 1),
            new Def("includes", 13, 1),
            new Def("indexOf", 14, 1),
            new Def("lastIndexOf", 15, 1),
            new Def("startsWith", 16, 1),
            new Def("localeCompare", 17, 1),
            new Def("normalize", 18, 0),
            new Def("padEnd", 19, 1),
            new Def("padStart", 20, 1),
            new Def("repeat", 21, 1),
            new Def("slice", 22, 2),
            new Def("substr", 23, 2),
            new Def("substring", 24, 2),
            new Def("toLocaleLowerCase", 25, 0),
            new Def("toLocaleUpperCase", 26, 0),
            new Def("toLowerCase", 27, 0),
            new Def("toUpperCase", 28, 0),
            new Def("trim", 29, 0),
            new Def("trimEnd", 30, 0),
            new Def("trimStart", 31, 0),
            new Def("isWellFormed", 32, 0),
            new Def("toWellFormed", 33, 0),
            new Def("anchor", 35, 1),
            new Def("big", 36, 0),
            new Def("blink", 37, 0),
            new Def("bold", 38, 0),
            new Def("fixed", 39, 0),
            new Def("fontcolor", 40, 1),
            new Def("fontsize", 41, 1),
            new Def("italics", 42, 0),
            new Def("link", 43, 1),
            new Def("small", 44, 0),
            new Def("strike", 45, 0),
            new Def("sub", 46, 0),
            new Def("sup", 47, 0)
        ]);

        JsValue trimStart = rt.GetStr(p, "trimStart");
        JsValue trimEnd = rt.GetStr(p, "trimEnd");
        rt.DefineFlags(p, rt.Key("trimLeft"), trimStart, HIDDEN);
        rt.DefineFlags(p, rt.Key("trimRight"), trimEnd, HIDDEN);

        // String.prototype[@@iterator] and %StringIteratorPrototype%
        JsValue sp = rt.Proto(P_STRING_ITERATOR);
        rt.SetTag(sp, "String Iterator");
        JsValue step = rt.NewNative(m, 51, "next", 0);
        rt.DefineFlags(sp, Sym.NEXT, step, HIDDEN);
        rt.SetIntrinsic(F_STRING_ITERATOR_NEXT, step);

        JsValue walk = rt.NewNative(m, 50, "[Symbol.iterator]", 0);
        rt.DefineFlags(p, Sym.AT_ITERATOR, walk, HIDDEN);
        rt.SetIntrinsic(F_STRING_VALUES, walk);

        // Annex B global escape / unescape
        rt.Install(rt.Global(), m, [
            new Def("escape", 60, 1),
            new Def("unescape", 61, 1)
        ]);
    }

    private static bool Dispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue v = Call(rt, id, new JsArgs(baseReg, argc));
        if (v.IsEmpty) return false;
        rt.Ret = v;
        return true;
    }

    private static JsValue DescribeSymbol(JsRuntime rt, JsValue v)
    {
        JsValue d = rt.Val(v.Ix + 1);
        JsValue left = rt.Str("Symbol(");
        JsValue right = rt.Str(")");
        JsValue s = d.IsUndefined ? left : rt.Concat(left, d);
        if (s.IsEmpty) return JsValue.Empty;
        return rt.Concat(s, right);
    }

    private static bool AppendString(JsRuntime rt, ref StrBuf b, JsValue s)
    {
        if ((ulong)b.Len + rt.StrLen(s) > Math.Min(rt.HeapLimit, (ulong)MAX_STRING))
            return rt.RangeError("Invalid string length");
        b.PushValue(rt, s);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint CodePointAt(JsRuntime rt, Chars c, uint i)
    {
        uint u = rt.UnitAt(c, i);
        if (u >= 0xD800 && u <= 0xDBFF && i + 1 < c.Len)
        {
            uint v = rt.UnitAt(c, i + 1);
            if (v >= 0xDC00 && v <= 0xDFFF) return 0x10000u + ((u - 0xD800u) << 10) + (v - 0xDC00u);
        }
        return u;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ClampIndex(double x, uint len) =>
        !(x > 0.0) ? 0u : (x >= len ? len : (uint)x);

    private static JsValue StaticCall(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue first = rt.Arg(a, 0);
        if (id == 0) // String constructor / conversion
        {
            if (first.IsSymbol && rt.NewTarget.IsUndefined) return DescribeSymbol(rt, first);
            JsValue s = a.Argc == 0 ? JsValue.EmptyString : rt.ToString(first);
            if (s.IsEmpty) return JsValue.Empty;
            if (rt.NewTarget.IsUndefined) return s;
            JsValue p = rt.ProtoFromNewTarget(P_STRING);
            if (p.IsEmpty) return JsValue.Empty;
            JsValue obj = rt.NewObjectWith(p, CLASS_STRING, 1);
            rt.SetHidden(obj, 0, s);
            return obj;
        }

        StrBuf b = StrBuf.New();
        if (id == 3) // String.raw
        {
            JsValue template = rt.ToObject(first);
            if (template.IsEmpty) return JsValue.Empty;
            JsValue raw = rt.Get(template, Sym.RAW);
            if (raw.IsEmpty) return JsValue.Empty;
            JsValue o = rt.ToObject(raw);
            if (o.IsEmpty) return JsValue.Empty;
            if (!rt.LengthOf(o, out ulong len)) return JsValue.Empty;
            for (ulong i = 0; i < len; i++)
            {
                if ((i & 1023UL) == 0 && !rt.Poll()) return JsValue.Empty;
                if (i != 0 && i < a.Argc)
                {
                    JsValue sub = rt.ToString(rt.Arg(a, (uint)i));
                    if (sub.IsEmpty || !AppendString(rt, ref b, sub)) return JsValue.Empty;
                }
                JsValue elem = rt.Get(o, rt.KeyAt(i));
                if (elem.IsEmpty) return JsValue.Empty;
                JsValue s = rt.ToString(elem);
                if (s.IsEmpty || !AppendString(rt, ref b, s)) return JsValue.Empty;
            }
        }
        else // fromCharCode (1) / fromCodePoint (2)
        {
            for (uint i = 0; i < a.Argc; i++)
            {
                JsValue v = rt.Arg(a, i);
                if (id == 1)
                {
                    if (!rt.ToUInt32(v, out uint u)) return JsValue.Empty;
                    b.PushUnit(u & 0xFFFFu);
                }
                else
                {
                    if (!rt.ToNumber(v, out double x)) return JsValue.Empty;
                    if (!double.IsFinite(x) || x < 0.0 || x > 0x10FFFF || Math.Truncate(x) != x)
                        return rt.RangeErrorVal("Invalid code point");
                    b.PushCodePoint((uint)x);
                }
            }
        }
        return rt.Build(b);
    }

    private static JsValue Call(JsRuntime rt, uint id, JsArgs a)
    {
        if (id <= 3) return StaticCall(rt, id, a);
        if (id == 60 || id == 61) return LegacyEscape(rt, rt.Arg(a, 0), encode: id == 60);

        JsValue receiver = rt.This(a);
        if (id == 50) // String.prototype[@@iterator]
        {
            if (receiver.IsNullish) return rt.TypeErrorVal("String iterator needs a receiver");
            JsValue str = rt.ToString(receiver);
            if (str.IsEmpty) return JsValue.Empty;
            return rt.NewStateObject(rt.Proto(P_STRING_ITERATOR), STATE_STRING_ITERATOR, [str, JsValue.Int(0)]);
        }
        if (id == 51) // %StringIteratorPrototype%.next
        {
            if (!rt.IsState(receiver, STATE_STRING_ITERATOR))
                return rt.TypeErrorVal("Invalid String Iterator receiver");
            JsValue str = rt.Hidden(receiver, 1);
            if (str.IsUndefined) return rt.IterResult(JsValue.Undefined, done: true);
            uint idx = (uint)rt.Hidden(receiver, 2).AsNum;
            uint slen = rt.StrLen(str);
            if (idx >= slen)
            {
                rt.SetHidden(receiver, 1, JsValue.Undefined);
                return rt.IterResult(JsValue.Undefined, done: true);
            }
            Chars ch = rt.CharsOf(str);
            uint end = idx + 1;
            uint first = rt.UnitAt(ch, idx);
            if (first >= 0xD800 && first < 0xDC00 && end < ch.Len)
            {
                uint second = rt.UnitAt(ch, end);
                if (second >= 0xDC00 && second < 0xE000) end++;
            }
            rt.SetHidden(receiver, 2, JsValue.UInt(end));
            return rt.IterResult(rt.Substring(str, idx, end), done: false);
        }

        if (id <= 6) // toString / valueOf
        {
            if (receiver.IsString) return receiver;
            if (rt.ClassOf(receiver) == CLASS_STRING) return rt.Hidden(receiver, 0);
            return rt.TypeErrorVal("String method requires a string");
        }

        if (receiver.IsNullish) return rt.TypeErrorVal("Cannot convert null or undefined");
        JsValue s = rt.ToString(receiver);
        if (s.IsEmpty) return JsValue.Empty;

        JsValue arg = rt.Arg(a, 0);
        JsValue arg2 = rt.Arg(a, 1);
        uint len = rt.StrLen(s);

        if (id <= 10) // at, charAt, charCodeAt, codePointAt
        {
            if (!rt.ToInteger(arg, out double n)) return JsValue.Empty;
            if (id == 7 && n < 0.0) n += len;
            if (n < 0.0 || n >= len)
                return id == 8 ? JsValue.EmptyString : (id == 9 ? JsValue.NaN : JsValue.Undefined);
            Chars ch = rt.CharsOf(s);
            uint i = (uint)n;
            if (id == 10) return JsValue.Int((int)CodePointAt(rt, ch, i));
            uint u = rt.UnitAt(ch, i);
            return id == 9 ? JsValue.Int((int)u) : rt.StrUnit(u);
        }

        if (id == 11) // concat
        {
            JsValue result = s;
            for (uint i = 0; i < a.Argc; i++)
            {
                JsValue t = rt.ToString(rt.Arg(a, i));
                if (t.IsEmpty) return JsValue.Empty;
                result = rt.Concat(result, t);
                if (result.IsEmpty) return JsValue.Empty;
            }
            return result;
        }

        if (id <= 17) return Search(rt, id, s, arg, arg2);
        if (id == 18 || (id >= 25 && id <= 28)) return UnicodeMap(rt, id, s, arg);
        if (id <= 21) return PadOrRepeat(rt, id, s, arg, arg2);

        if (id <= 24) // slice (22), substr (23), substring (24)
        {
            if (!rt.ToInteger(arg, out double start)) return JsValue.Empty;
            double end;
            if (arg2.IsUndefined)
            {
                end = len;
            }
            else if (!rt.ToInteger(arg2, out end))
            {
                return JsValue.Empty;
            }

            if (id == 24) // substring
            {
                uint x = ClampIndex(start, len);
                uint y = ClampIndex(end, len);
                return rt.Substring(s, Math.Min(x, y), Math.Max(x, y));
            }
            uint from = (uint)JsNum.RelativeIndex(start, len);
            if (id == 22) // slice
            {
                uint to = (uint)JsNum.RelativeIndex(end, len);
                return rt.Substring(s, from, to);
            }
            // substr
            uint count = ClampIndex(end, len - from);
            return rt.Substring(s, from, from + count);
        }

        Chars c = rt.CharsOf(s);
        if (id <= 31) // trim (29), trimEnd (30), trimStart (31)
        {
            uint x = 0;
            uint y = len;
            if (id != 30)
            {
                while (x < y && JsNum.IsSpace(rt.UnitAt(c, x))) x++;
            }
            if (id != 31)
            {
                while (y > x && JsNum.IsSpace(rt.UnitAt(c, y - 1))) y--;
            }
            return rt.Substring(s, x, y);
        }

        if (id <= 33) // isWellFormed (32), toWellFormed (33)
        {
            uint i = 0;
            StrBuf b = StrBuf.New();
            uint begin = 0;
            while (i < len)
            {
                uint cp = CodePointAt(rt, c, i);
                if (cp >= 0xD800 && cp <= 0xDFFF)
                {
                    if (id == 32) return JsValue.False;
                    b.PushChars(rt, c, begin, i);
                    b.PushUnit(0xFFFD);
                    begin = i + 1;
                }
                i += cp >= 0x10000 ? 2u : 1u;
            }
            if (id == 32) return JsValue.True;
            if (begin == 0) return s;
            b.PushChars(rt, c, begin, len);
            return rt.Build(b);
        }

        return HtmlWrap(rt, id - 35, s, arg);
    }

    private static JsValue PadOrRepeat(JsRuntime rt, uint id, JsValue s, JsValue countArg, JsValue padArg)
    {
        ulong len = rt.StrLen(s);
        ulong n;
        JsValue fill = s;
        if (id == 21) // repeat
        {
            if (!rt.ToInteger(countArg, out double times)) return JsValue.Empty;
            if (times < 0.0 || double.IsPositiveInfinity(times))
                return rt.RangeErrorVal("Invalid repeat count");
            if (times == 0.0 || len == 0) return JsValue.EmptyString;
            if (times > MAX_STRING) return rt.RangeErrorVal("Invalid string length");
            n = len * (ulong)times;
        }
        else // padEnd (19) / padStart (20)
        {
            if (!rt.ToLength(countArg, out ulong target)) return JsValue.Empty;
            if (target <= len) return s;
            fill = padArg.IsUndefined ? rt.StrUnit(' ') : rt.ToString(padArg);
            if (fill.IsEmpty) return JsValue.Empty;
            if (rt.StrLen(fill) == 0) return s;
            n = target - len;
        }

        ulong total = n + (id == 21 ? 0UL : len);
        if (total > Math.Min(rt.HeapLimit, (ulong)MAX_STRING))
            return rt.RangeErrorVal("Invalid string length");

        uint fillLen = rt.StrLen(fill);
        JsValue result = JsValue.EmptyString;
        JsValue tail = rt.Substring(fill, 0, (uint)(n % fillLen));
        ulong copies = n / fillLen;
        while (copies > 0)
        {
            if ((copies & 1) != 0)
            {
                result = rt.Concat(result, fill);
                if (result.IsEmpty) return JsValue.Empty;
            }
            copies >>= 1;
            if (copies > 0)
            {
                fill = rt.Concat(fill, fill);
                if (fill.IsEmpty) return JsValue.Empty;
            }
        }
        result = rt.Concat(result, tail);
        if (result.IsEmpty) return JsValue.Empty;
        if (id == 21) return result;
        return id == 19 ? rt.Concat(s, result) : rt.Concat(result, s);
    }

    // -- Search Helpers (used by StringsBuiltins and RegExpBuiltins) ------------------------------

    private static bool MatchUnits(JsRuntime rt, Chars c, Chars pattern, uint at)
    {
        if (pattern.Len > c.Len - at) return false;
        if (!c.Wide && !pattern.Wide)
            return rt.Narrow(c).Slice((int)at, (int)pattern.Len).SequenceEqual(rt.Narrow(pattern));
        if (c.Wide && pattern.Wide)
            return rt.UnitsOf(c).Slice((int)at, (int)pattern.Len).SequenceEqual(rt.UnitsOf(pattern));
        for (uint i = 0; i < pattern.Len; i++)
        {
            if (rt.UnitAt(c, at + i) != rt.UnitAt(pattern, i)) return false;
        }
        return true;
    }

    internal static int IndexOfChars(JsRuntime rt, Chars text, Chars pat, uint from)
    {
        if (pat.Len == 0) return (int)from;
        if (pat.Len > text.Len || from > text.Len - pat.Len) return -1;

        if (!text.Wide && !pat.Wide)
        {
            int rel = rt.Narrow(text)[(int)from..].IndexOf(rt.Narrow(pat));
            return rel < 0 ? -1 : (int)from + rel;
        }
        if (text.Wide && pat.Wide)
        {
            int rel = rt.UnitsOf(text)[(int)from..].IndexOf(rt.UnitsOf(pat));
            return rel < 0 ? -1 : (int)from + rel;
        }
        if (!text.Wide && pat.Wide)
        {
            ReadOnlySpan<ushort> pu = rt.UnitsOf(pat);
            byte[] narrowPat = new byte[pu.Length];
            for (int i = 0; i < pu.Length; i++)
            {
                if (pu[i] > 255) return -1;
                narrowPat[i] = (byte)pu[i];
            }
            int rel = rt.Narrow(text)[(int)from..].IndexOf(narrowPat);
            return rel < 0 ? -1 : (int)from + rel;
        }
        else // text.Wide && !pat.Wide
        {
            ReadOnlySpan<byte> pb = rt.Narrow(pat);
            ushort[] widePat = new ushort[pb.Length];
            for (int i = 0; i < pb.Length; i++) widePat[i] = pb[i];
            int rel = rt.UnitsOf(text)[(int)from..].IndexOf(widePat);
            return rel < 0 ? -1 : (int)from + rel;
        }
    }

    private static int LastIndexOfChars(JsRuntime rt, Chars text, Chars pat, uint maxStart)
    {
        if (pat.Len == 0) return (int)Math.Min(maxStart, text.Len);
        if (pat.Len > text.Len) return -1;
        uint last = Math.Min(maxStart, text.Len - pat.Len);
        int sliceLen = (int)(last + pat.Len);

        if (!text.Wide && !pat.Wide)
            return rt.Narrow(text)[..sliceLen].LastIndexOf(rt.Narrow(pat));
        if (text.Wide && pat.Wide)
            return rt.UnitsOf(text)[..sliceLen].LastIndexOf(rt.UnitsOf(pat));
        if (!text.Wide && pat.Wide)
        {
            ReadOnlySpan<ushort> pu = rt.UnitsOf(pat);
            byte[] narrowPat = new byte[pu.Length];
            for (int i = 0; i < pu.Length; i++)
            {
                if (pu[i] > 255) return -1;
                narrowPat[i] = (byte)pu[i];
            }
            return rt.Narrow(text)[..sliceLen].LastIndexOf(narrowPat);
        }
        else
        {
            ReadOnlySpan<byte> pb = rt.Narrow(pat);
            ushort[] widePat = new ushort[pb.Length];
            for (int i = 0; i < pb.Length; i++) widePat[i] = pb[i];
            return rt.UnitsOf(text)[..sliceLen].LastIndexOf(widePat);
        }
    }

    private static JsValue Search(JsRuntime rt, uint id, JsValue s, JsValue arg, JsValue pos)
    {
        if ((id == 12 || id == 13 || id == 16) && arg.IsObject)
        {
            if (!rt.IsRegExp(arg, out bool isRe)) return JsValue.Empty;
            if (isRe) return rt.TypeErrorVal("Expected a non-RegExp argument");
        }

        JsValue needle = rt.ToString(arg);
        if (needle.IsEmpty) return JsValue.Empty;

        if (id == 17) // localeCompare
        {
            Chars cs = rt.CharsOf(s);
            Chars cn = rt.CharsOf(needle);
            if (!cs.Wide && !cn.Wide && JsRuntime.IsAscii(rt.Narrow(cs)) && JsRuntime.IsAscii(rt.Narrow(cn)))
            {
                int cmp = rt.StrCmp(s, needle);
                return JsValue.Int(cmp < 0 ? -1 : cmp > 0 ? 1 : 0);
            }
            string aStr = NormalizePreservingSurrogates(rt.ToClrString(s), NormalizationForm.FormC);
            string bStr = NormalizePreservingSurrogates(rt.ToClrString(needle), NormalizationForm.FormC);
            int cmpU = string.CompareOrdinal(aStr, bStr);
            return JsValue.Int(cmpU < 0 ? -1 : cmpU > 0 ? 1 : 0);
        }

        uint len = rt.StrLen(s);
        uint start;
        if (id == 12 && pos.IsUndefined)
        {
            start = len;
        }
        else if (id == 15) // lastIndexOf
        {
            if (!rt.ToNumber(pos, out double n)) return JsValue.Empty;
            start = double.IsNaN(n) ? len : ClampIndex(JsNum.ToInteger(n), len);
        }
        else
        {
            if (!rt.ToInteger(pos, out double n)) return JsValue.Empty;
            start = ClampIndex(n, len);
        }

        Chars c = rt.CharsOf(s);
        Chars pat = rt.CharsOf(needle);
        if (id == 12) return JsValue.Bool(start >= pat.Len && MatchUnits(rt, c, pat, start - pat.Len));
        if (id == 16) return JsValue.Bool(MatchUnits(rt, c, pat, start));

        JsValue absent = id == 13 ? JsValue.False : JsValue.Int(-1);
        if (pat.Len > len) return absent;

        if (id != 15) // includes (13) / indexOf (14)
        {
            if (start > len - pat.Len) return absent;
            int found = IndexOfChars(rt, c, pat, start);
            return id == 13 ? JsValue.Bool(found >= 0) : JsValue.Int(found);
        }

        int lastFound = LastIndexOfChars(rt, c, pat, start);
        return JsValue.Int(lastFound);
    }

    // -- Case Mapping & Unicode Normalization -----------------------------------------------------

    private static JsValue UnicodeMap(JsRuntime rt, uint id, JsValue s, JsValue arg)
    {
        NormalizationForm normForm = NormalizationForm.FormC;
        CultureInfo culture = CultureInfo.InvariantCulture;

        if (id == 18) // normalize
        {
            string form = "NFC";
            if (!arg.IsUndefined && !rt.ToText(arg, out form)) return JsValue.Empty;
            normForm = form switch
            {
                "NFC" => NormalizationForm.FormC,
                "NFD" => NormalizationForm.FormD,
                "NFKC" => NormalizationForm.FormKC,
                "NFKD" => NormalizationForm.FormKD,
                _ => (NormalizationForm)(-1)
            };
            if ((int)normForm < 0) return rt.RangeErrorVal("Invalid normalization form");
        }
        else if ((id == 25 || id == 26) && !arg.IsUndefined)
        {
            // Optional locale argument (best-effort lookup; fallback to InvariantCulture)
            if (arg.IsString)
            {
                string tag = rt.ToUtf8(arg);
                try { culture = CultureInfo.GetCultureInfo(tag); } catch (CultureNotFoundException) { }
            }
        }

        Chars c = rt.CharsOf(s);
        if (c.Len == 0) return s;

        // Fast ASCII path for toLowerCase / toUpperCase on Latin-1 strings
        if ((id == 27 || id == 28) && !c.Wide)
        {
            ReadOnlySpan<byte> narrow = rt.Narrow(c);
            bool ascii = JsRuntime.IsAscii(narrow);
            if (ascii)
            {
                bool lower = id == 27;
                byte[] buf = new byte[narrow.Length];
                bool changed = false;
                for (int k = 0; k < narrow.Length; k++)
                {
                    byte b = narrow[k];
                    byte m = b;
                    if (lower && b >= 'A' && b <= 'Z') { m = (byte)(b | 32); changed = true; }
                    else if (!lower && b >= 'a' && b <= 'z') { m = (byte)(b & ~32); changed = true; }
                    buf[k] = m;
                }
                return changed ? rt.StrLatin1(buf) : s;
            }
        }

        // Split around lone surrogates so .NET normalization/casing preserves unmatched surrogates verbatim
        var units = new ArenaVec<ushort>((int)c.Len);
        uint i = 0;
        uint start = 0;
        while (i <= c.Len)
        {
            uint cp = i < c.Len ? CodePointAt(rt, c, i) : 0u;
            if (i == c.Len || (cp >= 0xD800 && cp <= 0xDFFF))
            {
                if (i > start)
                {
                    string chunk = rt.ToClrString(rt.Substring(s, start, i));
                    string mapped = id switch
                    {
                        18 => chunk.Normalize(normForm),
                        25 or 27 => MapLower(chunk, culture),
                        _ => MapUpper(chunk, culture)
                    };
                    for (int k = 0; k < mapped.Length; k++) units.Push(mapped[k]);
                }
                if (i < c.Len) units.Push((ushort)cp);
                start = i + 1;
            }
            i += cp >= 0x10000 ? 2u : 1u;
        }
        return rt.StrUtf16(units.AsReadOnlySpan());
    }

    private static string NormalizePreservingSurrogates(string s, NormalizationForm form)
    {
        bool needsSplit = false;
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
                else { needsSplit = true; break; }
            }
            else if (char.IsLowSurrogate(ch)) { needsSplit = true; break; }
        }
        if (!needsSplit) return s.Normalize(form);
        var sb = new StringBuilder(s.Length);
        int start = 0;
        for (int i = 0; i <= s.Length; i++)
        {
            bool bad = false;
            if (i < s.Length)
            {
                char ch = s[i];
                if (char.IsHighSurrogate(ch))
                {
                    if (i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) { i++; continue; }
                    bad = true;
                }
                else if (char.IsLowSurrogate(ch)) bad = true;
            }
            if (i == s.Length || bad)
            {
                if (i > start) sb.Append(s.Substring(start, i - start).Normalize(form));
                if (bad) sb.Append(s[i]);
                start = i + 1;
            }
        }
        return sb.ToString();
    }

    private static bool IsCaseIgnorable(Rune r)
    {
        int cp = r.Value;
        if (cp == 0x200B) return false;
        if (cp is 0x0027 or 0x002E or 0x003A or 0x00AD or 0x00B7 or 0x0387 or 0x055F or 0x05F4
            or 0x180E or 0x2018 or 0x2019 or 0x2024 or 0x2027 or 0xFE13 or 0xFE52 or 0xFE55 or 0xFF07 or 0xFF0E or 0xFF1A)
            return true;
        UnicodeCategory cat = Rune.GetUnicodeCategory(r);
        return cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format
            or UnicodeCategory.ModifierLetter or UnicodeCategory.ModifierSymbol;
    }

    private static bool IsCased(Rune r)
    {
        UnicodeCategory cat = Rune.GetUnicodeCategory(r);
        if (cat is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter)
            return true;
        int cp = r.Value;
        // Other_Lowercase / Other_Uppercase common ranges (circled letters, Roman numerals, iota subscript, etc.)
        return (cp >= 0x2160 && cp <= 0x217F)
            || (cp >= 0x24B6 && cp <= 0x24E9)
            || (cp >= 0x1F130 && cp <= 0x1F189)
            || cp is 0x02B0 or 0x02B1 or 0x02B2 or 0x02B3 or 0x02B4 or 0x02B5 or 0x02B6 or 0x02B7 or 0x02B8
                or 0x02C0 or 0x02C1 or 0x02E0 or 0x02E1 or 0x02E2 or 0x02E3 or 0x02E4
                or 0x0345 or 0x037A or 0x1D2C or 0x1D2D or 0x1D2E or 0x1D2F
                or 0xAA or 0xBA;
    }

    private static bool FollowedByCased(string s, int index)
    {
        int i = index;
        while (i < s.Length)
        {
            Rune.DecodeFromUtf16(s.AsSpan(i), out Rune r, out int consumed);
            i += consumed;
            if (!IsCaseIgnorable(r)) return IsCased(r);
        }
        return false;
    }

    private static string MapLower(string s, CultureInfo culture)
    {
        bool hasSpecial = false;
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            if (ch == '\u03A3' || ch == '\u0130') { hasSpecial = true; break; }
        }
        if (!hasSpecial) return culture.TextInfo.ToLower(s);

        var sb = new StringBuilder(s.Length + 4);
        bool cased = false;
        int idx = 0;
        while (idx < s.Length)
        {
            Rune.DecodeFromUtf16(s.AsSpan(idx), out Rune r, out int consumed);
            int next = idx + consumed;
            int cp = r.Value;
            if (cp == 0x0130)
            {
                sb.Append("\u0069\u0307");
            }
            else if (cp == 0x03A3 && cased && !FollowedByCased(s, next))
            {
                sb.Append('\u03C2');
            }
            else if (consumed == 1)
            {
                sb.Append(culture.TextInfo.ToLower(s[idx]));
            }
            else
            {
                sb.Append(culture.TextInfo.ToLower(s.Substring(idx, consumed)));
            }
            if (!IsCaseIgnorable(r)) cased = IsCased(r);
            idx = next;
        }
        return sb.ToString();
    }

    private static string? SpecialUpper(int cp) => cp switch
    {
        0x00DF => "\u0053\u0053",
        0x0131 => "I",
        0x0149 => "\u02BC\u004E",
        0x01F0 => "\u004A\u030C",
        0x0390 => "\u0399\u0308\u0301",
        0x03B0 => "\u03A5\u0308\u0301",
        0x0587 => "\u0535\u0552",
        0x1E96 => "\u0048\u0331",
        0x1E97 => "\u0054\u0308",
        0x1E98 => "\u0057\u030A",
        0x1E99 => "\u0059\u030A",
        0x1E9A => "\u0041\u02BE",
        0x1F50 => "\u03A5\u0313",
        0x1F52 => "\u03A5\u0313\u0300",
        0x1F54 => "\u03A5\u0313\u0301",
        0x1F56 => "\u03A5\u0313\u0342",
        0x1F80 or 0x1F88 => "\u1F08\u0399",
        0x1F81 or 0x1F89 => "\u1F09\u0399",
        0x1F82 or 0x1F8A => "\u1F0A\u0399",
        0x1F83 or 0x1F8B => "\u1F0B\u0399",
        0x1F84 or 0x1F8C => "\u1F0C\u0399",
        0x1F85 or 0x1F8D => "\u1F0D\u0399",
        0x1F86 or 0x1F8E => "\u1F0E\u0399",
        0x1F87 or 0x1F8F => "\u1F0F\u0399",
        0x1F90 or 0x1F98 => "\u1F28\u0399",
        0x1F91 or 0x1F99 => "\u1F29\u0399",
        0x1F92 or 0x1F9A => "\u1F2A\u0399",
        0x1F93 or 0x1F9B => "\u1F2B\u0399",
        0x1F94 or 0x1F9C => "\u1F2C\u0399",
        0x1F95 or 0x1F9D => "\u1F2D\u0399",
        0x1F96 or 0x1F9E => "\u1F2E\u0399",
        0x1F97 or 0x1F9F => "\u1F2F\u0399",
        0x1FA0 or 0x1FA8 => "\u1F68\u0399",
        0x1FA1 or 0x1FA9 => "\u1F69\u0399",
        0x1FA2 or 0x1FAA => "\u1F6A\u0399",
        0x1FA3 or 0x1FAB => "\u1F6B\u0399",
        0x1FA4 or 0x1FAC => "\u1F6C\u0399",
        0x1FA5 or 0x1FAD => "\u1F6D\u0399",
        0x1FA6 or 0x1FAE => "\u1F6E\u0399",
        0x1FA7 or 0x1FAF => "\u1F6F\u0399",
        0x1FB2 => "\u1FBA\u0399",
        0x1FB3 or 0x1FBC => "\u0391\u0399",
        0x1FB4 => "\u0386\u0399",
        0x1FB6 => "\u0391\u0342",
        0x1FB7 => "\u0391\u0342\u0399",
        0x1FC2 => "\u1FCA\u0399",
        0x1FC3 or 0x1FCC => "\u0397\u0399",
        0x1FC4 => "\u0389\u0399",
        0x1FC6 => "\u0397\u0342",
        0x1FC7 => "\u0397\u0342\u0399",
        0x1FD2 => "\u0399\u0308\u0300",
        0x1FD3 => "\u0399\u0308\u0301",
        0x1FD6 => "\u0399\u0342",
        0x1FD7 => "\u0399\u0308\u0342",
        0x1FE2 => "\u03A5\u0308\u0300",
        0x1FE3 => "\u03A5\u0308\u0301",
        0x1FE4 => "\u03A1\u0313",
        0x1FE6 => "\u03A5\u0342",
        0x1FE7 => "\u03A5\u0308\u0342",
        0x1FF2 => "\u1FFA\u0399",
        0x1FF3 or 0x1FFC => "\u03A9\u0399",
        0x1FF4 => "\u038F\u0399",
        0x1FF6 => "\u03A9\u0342",
        0x1FF7 => "\u03A9\u0342\u0399",
        0xFB00 => "\u0046\u0046",
        0xFB01 => "\u0046\u0049",
        0xFB02 => "\u0046\u004C",
        0xFB03 => "\u0046\u0046\u0049",
        0xFB04 => "\u0046\u0046\u004C",
        0xFB05 or 0xFB06 => "\u0053\u0054",
        0xFB13 => "\u0544\u0546",
        0xFB14 => "\u0544\u0535",
        0xFB15 => "\u0544\u053B",
        0xFB16 => "\u054E\u0546",
        0xFB17 => "\u0544\u053D",
        _ => null
    };

    private static string MapUpper(string s, CultureInfo culture)
    {
        bool hasSpecial = false;
        for (int i = 0; i < s.Length; i++)
        {
            if (SpecialUpper(s[i]) is not null) { hasSpecial = true; break; }
        }
        if (!hasSpecial) return culture.TextInfo.ToUpper(s);

        var sb = new StringBuilder(s.Length + 8);
        int idx = 0;
        while (idx < s.Length)
        {
            Rune.DecodeFromUtf16(s.AsSpan(idx), out Rune r, out int consumed);
            string? sp = SpecialUpper(r.Value);
            if (sp is not null) sb.Append(sp);
            else if (consumed == 1) sb.Append(culture.TextInfo.ToUpper(s[idx]));
            else sb.Append(culture.TextInfo.ToUpper(s.Substring(idx, consumed)));
            idx += consumed;
        }
        return sb.ToString();
    }

    // -- Annex B HTML methods ---------------------------------------------------------------------

    private static JsValue HtmlWrap(JsRuntime rt, uint index, JsValue s, JsValue arg)
    {
        string tag = HtmlTags[(int)index];
        string attr = index switch { 0 => "name", 5 => "color", 6 => "size", 8 => "href", _ => "" };
        StrBuf b = StrBuf.New();
        b.PushUnit('<');
        b.PushAscii(tag);
        if (attr.Length > 0)
        {
            b.PushUnit(' ');
            b.PushAscii(attr);
            b.PushAscii("=\"");
            JsValue x = rt.ToString(arg);
            if (x.IsEmpty) return JsValue.Empty;
            Chars c = rt.CharsOf(x);
            for (uint i = 0; i < c.Len; i++)
            {
                uint ch = rt.UnitAt(c, i);
                if (ch == '"') b.PushAscii("&quot;");
                else b.PushUnit(ch);
                if ((ulong)b.Len > rt.HeapLimit) return rt.RangeErrorVal("Invalid string length");
            }
            b.PushUnit('"');
        }
        b.PushUnit('>');
        if (!AppendString(rt, ref b, s)) return JsValue.Empty;
        b.PushAscii("</");
        b.PushAscii(tag);
        b.PushUnit('>');
        return rt.Build(b);
    }

    // -- Annex B Global escape / unescape ---------------------------------------------------------

    private static int HexNibble(uint c)
    {
        if (c >= '0' && c <= '9') return (int)(c - '0');
        uint lower = c | 32u;
        if (lower >= 'a' && lower <= 'f') return (int)(lower - 'a' + 10);
        return -1;
    }

    private static bool ReadHexDigits(JsRuntime rt, Chars c, uint at, uint n, out uint value)
    {
        value = 0;
        if (at + n > c.Len) return false;
        uint v = 0;
        for (uint i = at; i < at + n; i++)
        {
            int d = HexNibble(rt.UnitAt(c, i));
            if (d < 0) return false;
            v = (v << 4) | (uint)d;
        }
        value = v;
        return true;
    }

    private static JsValue LegacyEscape(JsRuntime rt, JsValue x, bool encode)
    {
        const string HexUpper = "0123456789ABCDEF";
        JsValue s = rt.ToString(x);
        if (s.IsEmpty) return JsValue.Empty;
        Chars c = rt.CharsOf(s);
        StrBuf b = StrBuf.New();
        uint i = 0;
        uint start = 0;
        while (i < c.Len)
        {
            uint u = rt.UnitAt(c, i);
            if (encode)
            {
                if ((u >= '0' && u <= '9') || (u >= 'A' && u <= 'Z') || (u >= 'a' && u <= 'z')
                    || u is '@' or '*' or '_' or '+' or '-' or '.' or '/')
                {
                    i++;
                    continue;
                }
                b.PushChars(rt, c, start, i);
                if (u < 256)
                {
                    b.PushUnit('%');
                    b.PushUnit(HexUpper[(int)((u >> 4) & 15)]);
                    b.PushUnit(HexUpper[(int)(u & 15)]);
                }
                else
                {
                    b.PushAscii("%u");
                    b.PushUnit(HexUpper[(int)((u >> 12) & 15)]);
                    b.PushUnit(HexUpper[(int)((u >> 8) & 15)]);
                    b.PushUnit(HexUpper[(int)((u >> 4) & 15)]);
                    b.PushUnit(HexUpper[(int)(u & 15)]);
                }
                i++;
            }
            else
            {
                if (u != '%') { i++; continue; }
                bool wide = i + 1 < c.Len && rt.UnitAt(c, i + 1) == 'u';
                if (!ReadHexDigits(rt, c, i + (wide ? 2u : 1u), wide ? 4u : 2u, out uint v))
                {
                    i++;
                    continue;
                }
                b.PushChars(rt, c, start, i);
                b.PushUnit(v);
                i += wide ? 6u : 3u;
            }
            start = i;
            if ((ulong)b.Len + (c.Len - i) > Math.Min(rt.HeapLimit, (ulong)MAX_STRING))
                return rt.RangeErrorVal("Invalid string length");
        }
        if (start == 0) return s;
        b.PushChars(rt, c, start, c.Len);
        return rt.Build(b);
    }
}
