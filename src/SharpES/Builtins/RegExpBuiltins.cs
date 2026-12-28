using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Regine;
using static SharpES.Constants;

namespace SharpES.Builtins;

/// <summary>
/// ECMAScript RegExp and String RegExp methods powered by <see cref="Regine.RegExp"/>
/// (port of blood-browser regexp_native.blood, regexp_methods.blood, regexp_replace.blood).
/// </summary>
public static class RegExpBuiltins
{
    private const int RxKept = 512;
    private const int RxMaxPatternLen = 33_554_432;
    private const ulong RxMaxResults = 4_194_304;

    private static readonly RegExpOptions NoJitRegExpOptions = RegExpOptions.Default with
    {
        DisableIlCompilation = true,
        DisableMicroJitCompilation = true,
    };

    private static readonly Def[] RxProtoDefs =
    [
        new("exec", 1, 1),
        new("test", 2, 1),
        new("toString", 3, 0),
        new("source", 4, 0, DefKind.Getter),
        new("flags", 5, 0, DefKind.Getter),
        new("compile", 6, 2),
        new("@@match", 10, 1),
        new("@@matchAll", 11, 1),
        new("@@search", 12, 1),
        new("@@replace", 13, 2),
        new("@@split", 14, 2)
    ];

    private static readonly Def[] RxStrDefs =
    [
        new("match", 20, 1),
        new("matchAll", 21, 1),
        new("search", 22, 1),
        new("replace", 23, 2),
        new("split", 24, 2),
        new("replaceAll", 25, 2)
    ];

    private static readonly string[] RxFlagNames =
    [
        "hasIndices", "global", "ignoreCase", "multiline", "dotAll", "unicode", "unicodeSets", "sticky"
    ];

    private static readonly JsKey[] RxFlagKeys =
    [
        Sym.HAS_INDICES, Sym.GLOBAL, Sym.IGNORE_CASE, Sym.MULTILINE,
        Sym.DOT_ALL, Sym.UNICODE, Sym.UNICODE_SETS, Sym.STICKY
    ];

    private const string RxLetters = "dgimsuvy";

    private static readonly string[] RxLegacy =
    [
        "input", "lastMatch", "lastParen", "leftContext", "rightContext",
        "$1", "$2", "$3", "$4", "$5", "$6", "$7", "$8", "$9",
        "$_", "$&", "$+", "$`", "$'"
    ];

    internal sealed class RxEntry
    {
        public required string Pattern;
        public required string Flags;
        public required RegExp Engine;
        public ulong Ticket;
        public bool MaybeNamedGroups;
    }

    internal sealed class RegExpCache
    {
        public readonly List<RxEntry> Programs = new(32);
        public readonly Dictionary<ulong, int> Places = new(64);
        public ulong Ticket;
        public char[] CharScratch = new char[1024];
        public ulong LastTextBits;
        public ulong LastTextGcCount = ulong.MaxValue;
        public int LastTextLen;
        public readonly List<JsValue> ItemsScratch = new(64);

        // Fast-path epoch cache verifying RegExp.prototype.exec is unmodified and plain shape has lastIndex at slot 0.
        public uint PlainCheckEpoch;
        public uint PlainCheckRealm;
        public uint PlainRegExpShape;
        public uint PlainLastIndexOffset;

        // Symbol-method epoch cache verifying flags, flag getters, constructor, and @@species are also unmodified.
        public uint PlainSymbolEpoch;
        public uint PlainSymbolRealm;
        public uint RegExpModId = NIL;

        // Lazy Annex B RegExp.$* statics: avoid allocating 3 substring cells per match until actually read.
        public bool StaticsDirty;
        public bool StaticsInvalid;
        public int StaticsGroupCount;
        public int StaticsCapLen;
        public int[] StaticsCaps = new int[20];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static RegExpCache GetCache(JsRuntime rt)
    {
        if (rt.RegExpCacheState is RegExpCache cache) return cache;
        cache = new RegExpCache();
        rt.RegExpCacheState = cache;
        return cache;
    }

    public static void Install(JsRuntime rt)
    {
        rt.RegexpLiteralHook = CreateLiteral;
        rt.IsRegExpHook = static (r, v) => (IsRegExp(r, v, out bool isRe), isRe);
        rt.NewRegExpHook = NewRegExp;

        uint m = rt.AddMod(new NativeMod(Dispatch));
        GetCache(rt).RegExpModId = m;
        JsValue proto = rt.Proto(P_REGEXP);
        JsValue ctor = rt.NewCtor(m, 0, "RegExp", 2, proto);
        rt.SetIntrinsic(F_REGEXP, ctor);
        rt.DefineGlobal("RegExp", ctor);
        rt.Install(proto, m, RxProtoDefs);

        JsValue exec = rt.Get(proto, Sym.EXEC);
        rt.SetIntrinsic(F_RX_EXEC, exec.IsEmpty ? JsValue.Undefined : exec);

        rt.Install(ctor, m, [
            new Def("escape", 7, 1),
            new Def("@@species", 8, 0, DefKind.Getter)
        ]);
        rt.Install(rt.Proto(P_STRING), m, RxStrDefs);

        JsValue iter = rt.Proto(P_REGEXP_STRING_ITERATOR);
        rt.Install(iter, m, [new Def("next", 15, 0)]);
        rt.SetTag(iter, "RegExp String Iterator");

        for (int i = 0; i < RxFlagNames.Length; i++)
            rt.Install(proto, m, [new Def(RxFlagNames[i], 30u + (uint)i, 0, DefKind.Getter)]);

        JsValue statics = rt.NewObjectWith(JsValue.Null, CLASS_OBJECT, 14);
        rt.SetIntrinsic(REGEXP_STATICS, statics);
        for (int i = 0; i < RxLegacy.Length; i++)
        {
            uint k = (uint)(i % 14);
            rt.SetHidden(statics, k, JsValue.EmptyString);
            rt.Install(ctor, m, [new Def(RxLegacy[i], 40u + k, 0, DefKind.Getter)]);
            if (k == 0)
                rt.Install(ctor, m, [new Def(RxLegacy[i], 54u, 0, DefKind.Setter)]);
        }
    }

    /// <summary>Creates a lazy-compiled RegExp instance for a regex literal.</summary>
    public static JsValue CreateLiteral(JsRuntime rt, JsValue pattern, JsValue flags)
    {
        uint shape = rt.RootShape(rt.Proto(P_REGEXP).Ix, CLASS_REGEXP, 4, 1);
        JsValue o = JsValue.Object(rt.NewCell(shape));
        rt.SetHidden(o, 0, pattern);
        rt.SetHidden(o, 1, flags);
        rt.SetHidden(o, 3, rt.Proto(F_REGEXP));
        rt.DefineFlags(o, Sym.LAST_INDEX, JsValue.Int(0), WRITABLE);
        return o;
    }

    /// <summary>ECMAScript IsRegExp(argument), including Symbol.match opt-in/opt-out.</summary>
    public static bool IsRegExp(JsRuntime rt, JsValue v, out bool result)
    {
        if (!v.IsObject) { result = false; return true; }
        JsValue m = rt.Get(v, Sym.AT_MATCH);
        if (m.IsEmpty) { result = false; return false; }
        result = m.IsUndefined ? rt.ClassOf(v) == CLASS_REGEXP : rt.Truthy(m);
        return true;
    }

    /// <summary>Creates and eagerly compiles a RegExp object using the intrinsic RegExp.prototype.</summary>
    public static JsValue NewRegExp(JsRuntime rt, JsValue pattern, JsValue flags)
    {
        return Create(rt, rt.Proto(P_REGEXP), pattern, flags, legacy: true);
    }

    private static bool Dispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue v = Call(rt, id, new JsArgs(baseReg, argc));
        if (v.IsEmpty) return false;
        rt.Ret = v;
        return true;
    }

    private static JsValue PlainFlags(JsRuntime rt, JsValue o)
    {
        uint proto = rt.Proto(P_REGEXP).Ix;
        if (rt.ClassOf(o) != CLASS_REGEXP) return JsValue.Empty;
        ref Shape own = ref rt.Shapes.Items[(int)rt.ShapeOf(o.Ix)];
        if (own.Count != 1 || own.Proto != proto) return JsValue.Empty;
        ulong m = rt.Heap.Items[(int)(rt.Proto(F_REGEXP).Ix + 2)] & 4095UL;
        uint shape = rt.ShapeOf(proto);
        for (int i = 0; i < RxFlagKeys.Length; i++)
        {
            uint pos = rt.FindProp(shape, RxFlagKeys[i]);
            if (pos == NIL) return JsValue.Empty;
            Prop p = rt.PropAt(shape, pos);
            if ((p.Flags & ACCESSOR) == 0) return JsValue.Empty;
            uint accCell = (uint)rt.Heap.Items[(int)rt.SlotAt(proto, shape, p.Slot)];
            var f = new JsValue(rt.Heap.Items[(int)(accCell + 1)]);
            if (rt.ClassOf(f) != CLASS_NATIVE || (rt.Heap.Items[(int)(f.Ix + 2)] & 0x0FFF_FFFFUL) != (m | ((ulong)(30 + i) << 12)))
                return JsValue.Empty;
        }
        JsValue flags = rt.Hidden(o, 1);
        if (!flags.IsString) return JsValue.Empty;
        Chars c = rt.CharsOf(flags);
        for (uint i = 1; i < c.Len; i++)
        {
            if (rt.UnitAt(c, i - 1) >= rt.UnitAt(c, i)) return JsValue.Empty;
        }
        return flags;
    }

    private static JsValue Call(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue o = rt.This(a);
        JsValue x = rt.Arg(a, 0);
        JsValue y = rt.Arg(a, 1);

        if (id == 0) return Ctor(rt, x, y);
        if (id == 7) return Escape(rt, x);
        if (id == 8) return o;
        if (id >= 20 && id <= 25) return StringMethod(rt, id, o, x, y);

        if (id >= 40)
        {
            if (o != rt.Proto(F_REGEXP)) return rt.TypeErrorVal("Invalid RegExp static receiver");
            JsValue state = rt.Proto(REGEXP_STATICS);
            RegExpCache cache = GetCache(rt);
            if (id != 54)
            {
                if (cache.StaticsDirty) MaterializeStatics(rt, cache, state);
                JsValue value = rt.Hidden(state, id - 40);
                if (value.IsUndefined) return rt.TypeErrorVal("Invalidated RegExp static property");
                return value;
            }
            JsValue text = rt.ToString(x);
            if (text.IsEmpty) return JsValue.Empty;
            if (cache.StaticsDirty) MaterializeStatics(rt, cache, state);
            rt.SetHidden(state, 0, text);
            return JsValue.Undefined;
        }

        if (!o.IsObject) return rt.TypeErrorVal("RegExp method requires an object");
        if (id == 15) return Next(rt, o);

        if (id >= 10 && id <= 14)
        {
            JsValue text = rt.ToString(x);
            if (text.IsEmpty) return JsValue.Empty;
            return SymbolMethod(rt, id, o, text, y);
        }

        if (id == 2)
        {
            JsValue text = rt.ToString(x);
            if (text.IsEmpty) return JsValue.Empty;
            JsValue res = DispatchExec(rt, o, text, testing: true);
            if (res.IsEmpty) return JsValue.Empty;
            return JsValue.Bool(!res.IsNull);
        }

        if (id == 3)
        {
            JsValue srcProp = rt.Get(o, Sym.SOURCE);
            if (srcProp.IsEmpty) return JsValue.Empty;
            JsValue s = rt.ToString(srcProp);
            if (s.IsEmpty) return JsValue.Empty;
            JsValue flProp = rt.Get(o, Sym.FLAGS);
            if (flProp.IsEmpty) return JsValue.Empty;
            JsValue flags = rt.ToString(flProp);
            if (flags.IsEmpty) return JsValue.Empty;
            JsValue slash = rt.StrUnit('/');
            JsValue left = rt.Concat(slash, s);
            if (left.IsEmpty) return JsValue.Empty;
            JsValue right = rt.Concat(slash, flags);
            if (right.IsEmpty) return JsValue.Empty;
            return rt.Concat(left, right);
        }

        if (id == 5)
        {
            JsValue plain = PlainFlags(rt, o);
            if (!plain.IsEmpty) return plain;
            StrBuf b = StrBuf.New();
            for (int i = 0; i < RxFlagKeys.Length; i++)
            {
                JsValue on = rt.Get(o, RxFlagKeys[i]);
                if (on.IsEmpty) return JsValue.Empty;
                if (rt.Truthy(on)) b.PushUnit(RxLetters[i]);
            }
            return rt.Build(b);
        }

        if (rt.ClassOf(o) != CLASS_REGEXP)
        {
            if (o == rt.Proto(P_REGEXP))
            {
                if (id == 4) return rt.Str("(?:)");
                if (id >= 30) return JsValue.Undefined;
            }
            return rt.TypeErrorVal("Incompatible RegExp receiver");
        }

        if (id == 1)
        {
            JsValue text = rt.ToString(x);
            if (text.IsEmpty) return JsValue.Empty;
            return BuiltinExec(rt, o, text, testing: false);
        }

        if (id == 4) return EscapeSource(rt, rt.Hidden(o, 0));

        if (id == 6)
        {
            if (rt.Hidden(o, 3) != rt.Proto(F_REGEXP))
                return rt.TypeErrorVal("Invalid RegExp.compile receiver");
            if (rt.ClassOf(x) == CLASS_REGEXP)
            {
                if (!y.IsUndefined) return rt.TypeErrorVal("Cannot supply flags when compiling a RegExp");
                return Init(rt, o, rt.Hidden(x, 0), rt.Hidden(x, 1));
            }
            return Init(rt, o, x, y);
        }

        return JsValue.Bool(HasFlag(rt, rt.Hidden(o, 1), RxLetters[(int)(id - 30)]));
    }

    private static bool HasFlag(JsRuntime rt, JsValue s, uint flag)
    {
        Chars c = rt.CharsOf(s);
        for (uint i = 0; i < c.Len; i++)
        {
            if (rt.UnitAt(c, i) == flag) return true;
        }
        return false;
    }

    private static JsValue Ctor(JsRuntime rt, JsValue p, JsValue f)
    {
        JsValue target = rt.NewTarget;
        if (!IsRegExp(rt, p, out bool isRe)) return JsValue.Empty;
        if (target.IsUndefined && isRe && f.IsUndefined)
        {
            JsValue c = rt.Get(p, Sym.CONSTRUCTOR);
            if (c.IsEmpty) return JsValue.Empty;
            if (c == rt.Proto(F_REGEXP)) return p;
        }

        JsValue pattern = p;
        JsValue flags = f;
        if (rt.ClassOf(p) == CLASS_REGEXP)
        {
            pattern = rt.Hidden(p, 0);
            if (f.IsUndefined) flags = rt.Hidden(p, 1);
        }
        else if (isRe)
        {
            pattern = rt.Get(p, Sym.SOURCE);
            if (pattern.IsEmpty) return JsValue.Empty;
            if (f.IsUndefined)
            {
                flags = rt.Get(p, Sym.FLAGS);
                if (flags.IsEmpty) return JsValue.Empty;
            }
        }

        JsValue proto = rt.ProtoFromNewTarget(P_REGEXP);
        if (proto.IsEmpty) return JsValue.Empty;
        return Create(rt, proto, pattern, flags, legacy: target.IsUndefined || target == rt.Proto(F_REGEXP));
    }

    private static JsValue Create(JsRuntime rt, JsValue proto, JsValue p, JsValue f, bool legacy)
    {
        uint shape = rt.RootShape(proto.IsObject ? proto.Ix : 0u, CLASS_REGEXP, 4, 1);
        JsValue o = JsValue.Object(rt.NewCell(shape));
        if (legacy) rt.SetHidden(o, 3, rt.Proto(F_REGEXP));
        rt.DefineFlags(o, Sym.LAST_INDEX, JsValue.Int(0), WRITABLE);
        return Init(rt, o, p, f);
    }

    private static JsValue Init(JsRuntime rt, JsValue o, JsValue p, JsValue f)
    {
        JsValue source = p.IsUndefined ? JsValue.EmptyString : rt.ToString(p);
        if (source.IsEmpty) return JsValue.Empty;
        JsValue flags = f.IsUndefined ? JsValue.EmptyString : rt.ToString(f);
        if (flags.IsEmpty) return JsValue.Empty;
        if (Compile(rt, o, source, flags) < 0) return JsValue.Empty;
        if (!rt.Set(o, Sym.LAST_INDEX, JsValue.Int(0))) return JsValue.Empty;
        return o;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static JsValue Seal(ulong ticket, int place) => JsValue.Raw((ticket << 10) | (uint)place);

    private static ulong PatternHash(JsRuntime rt, Chars c, string flags)
    {
        ulong h = (ulong)c.Len + 1UL;
        for (int i = 0; i < flags.Length; i++)
            h = unchecked((h ^ flags[i]) * 0x9E37_79B9_7F4A_7C15UL);
        uint n = Math.Min(c.Len, 24u);
        for (uint i = 0; i < n; i++)
        {
            h = unchecked((h ^ rt.UnitAt(c, i)) * 0x9E37_79B9_7F4A_7C15UL);
            h = unchecked(((h ^ (h >> 29)) ^ rt.UnitAt(c, c.Len - 1 - i)) * 0xC2B2_AE3D_27D4_EB4FUL);
        }
        return h ^ (h >> 32);
    }

    private static bool SamePattern(JsRuntime rt, Chars c, string pattern)
    {
        if (pattern.Length != (int)c.Len) return false;
        if (c.Wide)
            return MemoryMarshal.Cast<ushort, char>(rt.UnitsOf(c)).SequenceEqual(pattern.AsSpan());
        ReadOnlySpan<byte> bytes = rt.Narrow(c);
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != pattern[i]) return false;
        }
        return true;
    }

    private static bool PatternMayHaveNamedGroups(string pattern)
    {
        int idx = 0;
        while ((idx = pattern.IndexOf("(?<", idx, StringComparison.Ordinal)) >= 0)
        {
            int next = idx + 3;
            if (next < pattern.Length && pattern[next] != '=' && pattern[next] != '!')
                return true;
            idx = next;
        }
        return false;
    }

    private static int Compile(JsRuntime rt, JsValue o, JsValue p, JsValue f)
    {
        if (rt.StrLen(f) > 8)
        {
            rt.SyntaxError("Invalid regular expression flags");
            return -1;
        }
        string flags = rt.ToClrString(f);
        Chars c = rt.CharsOf(p);
        if (c.Len > RxMaxPatternLen)
        {
            rt.SyntaxError("Regular expression too large");
            return -1;
        }

        RegExpCache cache = GetCache(rt);
        ulong hash = PatternHash(rt, c, flags);
        if (cache.Places.TryGetValue(hash, out int place) && place < cache.Programs.Count)
        {
            RxEntry existing = cache.Programs[place];
            if (existing.Flags == flags && SamePattern(rt, c, existing.Pattern))
            {
                rt.SetHidden(o, 0, p);
                rt.SetHidden(o, 1, f);
                rt.SetHidden(o, 2, Seal(existing.Ticket, place));
                return place;
            }
        }

        string pattern = rt.ToClrString(p);
        RegExp engine;
        try
        {
            engine = rt.Options.EnableJit
                ? new RegExp(pattern, flags)
                : new RegExp(pattern, flags, NoJitRegExpOptions);
        }
        catch (RegExpSyntaxException ex)
        {
            rt.SyntaxError($"Invalid regular expression: {ex.Message}");
            return -1;
        }

        ulong k = ++cache.Ticket;
        var entry = new RxEntry
        {
            Pattern = pattern,
            Flags = flags,
            Engine = engine,
            Ticket = k,
            MaybeNamedGroups = engine.CaptureCount > 0 && PatternMayHaveNamedGroups(pattern)
        };

        int slot;
        if (cache.Programs.Count < RxKept)
        {
            slot = cache.Programs.Count;
            cache.Programs.Add(entry);
        }
        else
        {
            slot = (int)(k % RxKept);
            cache.Programs[slot] = entry;
        }
        cache.Places[hash] = slot;
        rt.SetHidden(o, 0, p);
        rt.SetHidden(o, 1, f);
        rt.SetHidden(o, 2, Seal(k, slot));
        return slot;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CachedSlot(JsRuntime rt, RegExpCache cache, JsValue o)
    {
        JsValue seal = rt.Hidden(o, 2);
        if (seal.IsUndefined) return -1;
        int slot = (int)(seal.Bits & 1023UL);
        if (slot >= cache.Programs.Count || Seal(cache.Programs[slot].Ticket, slot) != seal)
            return -1;
        return slot;
    }

    private static JsValue Exec(JsRuntime rt, JsValue o, JsValue text) =>
        DispatchExec(rt, o, text, testing: false);

    private static bool IsPlainRegExpExec(JsRuntime rt, RegExpCache cache, JsValue o, out uint lastIndexCell)
    {
        lastIndexCell = 0;
        if (rt.ClassOf(o) != CLASS_REGEXP) return false;
        uint shape = rt.ShapeOf(o.Ix);
        if (cache.PlainCheckEpoch == rt.Epoch && cache.PlainCheckRealm == rt.Realm && shape == cache.PlainRegExpShape && cache.PlainLastIndexOffset != 0)
        {
            lastIndexCell = o.Ix + cache.PlainLastIndexOffset;
            return true;
        }
        ref Shape s = ref rt.Shapes.Items[(int)shape];
        JsValue proto = rt.Proto(P_REGEXP);
        if (s.Proto != proto.Ix || s.Count != 1 || (s.Flags & SF_DICT) != 0) return false;
        Prop p0 = rt.PropAt(shape, 0);
        if (p0.Key != Sym.LAST_INDEX.Bits || (p0.Flags & ACCESSOR) != 0 || (p0.Flags & WRITABLE) == 0 || p0.Slot >= s.InlineSlots) return false;
        // Verify RegExp.prototype.exec == F_RX_EXEC and watch prototype chain.
        uint pShape = rt.ShapeOf(proto.Ix);
        uint pos = rt.FindProp(pShape, Sym.EXEC);
        if (pos == NIL) return false;
        Prop ep = rt.PropAt(pShape, pos);
        if ((ep.Flags & ACCESSOR) != 0) return false;
        JsValue execFn = rt.Val(rt.SlotAt(proto.Ix, pShape, ep.Slot));
        if (execFn != rt.Proto(F_RX_EXEC)) return false;
        rt.Heap.Items[(int)proto.Ix] |= HF_WATCHED;
        uint off = 2u + s.Hidden + p0.Slot;
        cache.PlainCheckEpoch = rt.Epoch;
        cache.PlainCheckRealm = rt.Realm;
        cache.PlainRegExpShape = shape;
        cache.PlainLastIndexOffset = off;
        lastIndexCell = o.Ix + off;
        return true;
    }

    private static bool IsOwnNativeGetter(JsRuntime rt, uint objIx, uint shape, JsKey key, uint modId, uint nativeId)
    {
        uint pos = rt.FindProp(shape, key);
        if (pos == NIL) return false;
        Prop p = rt.PropAt(shape, pos);
        if ((p.Flags & ACCESSOR) == 0) return false;
        JsValue pair = rt.Val(rt.SlotAt(objIx, shape, p.Slot));
        JsValue getter = rt.Val(pair.Ix + 1);
        if (rt.ClassOf(getter) != CLASS_NATIVE) return false;
        ulong raw = rt.Heap.Items[(int)(getter.Ix + 2)];
        return (uint)(raw & 4095UL) == modId && (uint)((raw >> 12) & 65535UL) == nativeId;
    }

    private static bool IsPlainRegExpForSymbol(JsRuntime rt, RegExpCache cache, JsValue o, out uint liCell)
    {
        if (!IsPlainRegExpExec(rt, cache, o, out liCell)) return false;
        if (cache.PlainSymbolEpoch == rt.Epoch && cache.PlainSymbolRealm == rt.Realm) return true;

        uint modId = cache.RegExpModId;
        if (modId == NIL) return false;

        JsValue proto = rt.Proto(P_REGEXP);
        JsValue ctor = rt.Proto(F_REGEXP);
        uint pShape = rt.ShapeOf(proto.Ix);

        // Verify constructor == RegExp, flags getter == built-in id 5, all 8 flag getters == built-in 30..37.
        uint cPos = rt.FindProp(pShape, Sym.CONSTRUCTOR);
        if (cPos == NIL) return false;
        Prop cp = rt.PropAt(pShape, cPos);
        if ((cp.Flags & ACCESSOR) != 0) return false;
        if (rt.Val(rt.SlotAt(proto.Ix, pShape, cp.Slot)) != ctor) return false;

        if (!IsOwnNativeGetter(rt, proto.Ix, pShape, Sym.FLAGS, modId, 5)) return false;
        for (int i = 0; i < RxFlagKeys.Length; i++)
        {
            if (!IsOwnNativeGetter(rt, proto.Ix, pShape, RxFlagKeys[i], modId, 30u + (uint)i))
                return false;
        }

        // Verify RegExp[@@species] == built-in id 8.
        uint ctorShape = rt.ShapeOf(ctor.Ix);
        if (!IsOwnNativeGetter(rt, ctor.Ix, ctorShape, Sym.AT_SPECIES, modId, 8)) return false;

        rt.Heap.Items[(int)proto.Ix] |= HF_WATCHED;
        rt.Heap.Items[(int)ctor.Ix] |= HF_WATCHED;
        cache.PlainSymbolEpoch = rt.Epoch;
        cache.PlainSymbolRealm = rt.Realm;
        return true;
    }

    private static JsValue DispatchExec(JsRuntime rt, JsValue o, JsValue text, bool testing)
    {
        if (testing)
        {
            RegExpCache cache = GetCache(rt);
            if (IsPlainRegExpExec(rt, cache, o, out uint liCell))
                return BuiltinExecFast(rt, cache, o, text, liCell);
        }
        JsValue exec = rt.Get(o, Sym.EXEC);
        if (exec.IsEmpty) return JsValue.Empty;
        if ((!testing || exec != rt.Proto(F_RX_EXEC)) && rt.IsCallable(exec))
        {
            JsValue result = rt.Call(exec, o, [text]);
            if (result.IsEmpty) return JsValue.Empty;
            if (!result.IsObject && !result.IsNull)
                return rt.TypeErrorVal("RegExp exec must return an object or null");
            return result;
        }
        if (rt.ClassOf(o) != CLASS_REGEXP)
            return rt.TypeErrorVal("Incompatible RegExp receiver");
        return BuiltinExec(rt, o, text, testing);
    }

    [SkipLocalsInit]
    private static JsValue BuiltinExecFast(JsRuntime rt, RegExpCache cache, JsValue o, JsValue text, uint liCell)
    {
        JsValue liVal = new(rt.Heap.Items[(int)liCell]);
        ulong index;
        if (liVal.IsInt && liVal.AsInt >= 0)
            index = (ulong)liVal.AsInt;
        else if (!rt.ToLength(liVal, out index))
            return JsValue.Empty;

        int slot = CachedSlot(rt, cache, o);
        if (slot < 0)
        {
            slot = Compile(rt, o, rt.Hidden(o, 0), rt.Hidden(o, 1));
            if (slot < 0) return JsValue.Empty;
        }

        RxEntry entry = cache.Programs[slot];
        RegExp engine = entry.Engine;
        bool update = engine.Global || engine.Sticky;
        ulong start = update ? index : 0UL;

        Chars c = rt.CharsOf(text);
        if (start > c.Len)
        {
            if (update) rt.Heap.Items[(int)liCell] = JsValue.Int(0).Bits;
            return JsValue.Null;
        }

        int startIdx = (int)start;
        JsValue owner = rt.Hidden(o, 3);

        Span<char> stackChars = stackalloc char[256];
        ReadOnlySpan<char> span = TextToCharSpan(rt, text, c, cache, stackChars, out char[]? rentedChars);
        try
        {
            int capCount = engine.CaptureCount;
            if (capCount == 0)
            {
                bool matched;
                RegExpMatchSpan mSpan;
                try
                {
                    matched = engine.TryMatch(span, out mSpan, startIdx);
                }
                catch (RegExpMatchTimeoutException)
                {
                    rt.Terminated = true;
                    return rt.RangeErrorVal("Regular expression budget exceeded");
                }
                if (update) rt.Heap.Items[(int)liCell] = JsValue.UInt(matched ? (ulong)mSpan.End : 0UL).Bits;
                if (!matched) return JsValue.Null;
                RecordLazyStatics(rt, cache, 0, text, mSpan.Index, mSpan.End, ReadOnlySpan<int>.Empty, owner);
                return JsValue.True;
            }

            int regLen = (capCount + 1) * 2;
            int[]? rentedRegs = regLen > 64 ? ArrayPool<int>.Shared.Rent(regLen) : null;
            Span<int> regs = rentedRegs is not null ? rentedRegs.AsSpan(0, regLen) : stackalloc int[regLen];
            try
            {
                bool matched;
                try
                {
                    matched = engine.TryMatch(span, regs, startIdx);
                }
                catch (RegExpMatchTimeoutException)
                {
                    rt.Terminated = true;
                    return rt.RangeErrorVal("Regular expression budget exceeded");
                }
                if (update) rt.Heap.Items[(int)liCell] = JsValue.UInt(matched ? (ulong)regs[1] : 0UL).Bits;
                if (!matched) return JsValue.Null;
                RecordLazyStatics(rt, cache, capCount, text, regs[0], regs[1], regs, owner);
                return JsValue.True;
            }
            finally
            {
                if (rentedRegs is not null) ArrayPool<int>.Shared.Return(rentedRegs);
            }
        }
        finally
        {
            if (rentedChars is not null) ArrayPool<char>.Shared.Return(rentedChars);
        }
    }

    private static ReadOnlySpan<char> TextToCharSpan(JsRuntime rt, JsValue text, Chars c, RegExpCache cache, Span<char> stackBuf, out char[]? rented)
    {
        rented = null;
        if (c.Wide)
            return MemoryMarshal.Cast<ushort, char>(rt.UnitsOf(c));

        int len = (int)c.Len;
        if (len == 0) return ReadOnlySpan<char>.Empty;

        if (len > stackBuf.Length && len <= 524_288 && cache.LastTextBits == text.Bits && cache.LastTextGcCount == rt.GcCount && cache.LastTextLen == len && cache.CharScratch.Length >= len)
            return cache.CharScratch.AsSpan(0, len);

        ReadOnlySpan<byte> narrow = rt.Narrow(c);
        Span<char> dst;
        bool saveCached = false;
        if (len <= stackBuf.Length)
        {
            dst = stackBuf[..len];
        }
        else if (len <= cache.CharScratch.Length)
        {
            dst = cache.CharScratch.AsSpan(0, len);
            saveCached = len <= 524_288;
        }
        else if (len <= 524_288)
        {
            cache.CharScratch = new char[len];
            dst = cache.CharScratch.AsSpan(0, len);
            saveCached = true;
        }
        else
        {
            rented = ArrayPool<char>.Shared.Rent(len);
            dst = rented.AsSpan(0, len);
        }

        int i = 0;
        if (Vector128.IsHardwareAccelerated && len >= 16)
        {
            ref byte srcRef = ref MemoryMarshal.GetReference(narrow);
            ref ushort dstRef = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(dst));
            int limit = len - 16;
            for (; i <= limit; i += 16)
            {
                Vector128<byte> v = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
                (Vector128<ushort> lo, Vector128<ushort> hi) = Vector128.Widen(v);
                lo.StoreUnsafe(ref dstRef, (nuint)i);
                hi.StoreUnsafe(ref dstRef, (nuint)(i + 8));
            }
        }
        for (; i < len; i++)
            dst[i] = (char)narrow[i];

        if (saveCached)
        {
            cache.LastTextBits = text.Bits;
            cache.LastTextGcCount = rt.GcCount;
            cache.LastTextLen = len;
        }
        return dst;
    }

    private static ReadOnlySpan<char> TextToCharSpan(JsRuntime rt, Chars c, RegExpCache cache, Span<char> stackBuf, out char[]? rented)
        => TextToCharSpan(rt, JsValue.Empty, c, cache, stackBuf, out rented);

    [SkipLocalsInit]
    private static JsValue BuiltinExec(JsRuntime rt, JsValue o, JsValue text, bool testing)
    {
        JsValue liVal = rt.Get(o, Sym.LAST_INDEX);
        if (liVal.IsEmpty) return JsValue.Empty;
        if (!rt.ToLength(liVal, out ulong index)) return JsValue.Empty;

        RegExpCache cache = GetCache(rt);
        int slot = CachedSlot(rt, cache, o);
        if (slot < 0)
        {
            slot = Compile(rt, o, rt.Hidden(o, 0), rt.Hidden(o, 1));
            if (slot < 0) return JsValue.Empty;
        }

        RxEntry entry = cache.Programs[slot];
        RegExp engine = entry.Engine;
        bool update = engine.Global || engine.Sticky;
        ulong start = update ? index : 0UL;

        Chars c = rt.CharsOf(text);
        if (start > c.Len)
        {
            if (update && !rt.Set(o, Sym.LAST_INDEX, JsValue.Int(0))) return JsValue.Empty;
            return JsValue.Null;
        }

        int startIdx = (int)start;
        JsValue owner = rt.Hidden(o, 3);

        // Named-groups exec path: use RegExp.Exec(string) to populate match.Groups & match.GroupIndices cleanly
        if (!testing && entry.MaybeNamedGroups)
        {
            string clrText = rt.ToClrString(text);
            engine.LastIndex = startIdx;
            RegExpMatch? match;
            try
            {
                match = engine.Exec(clrText);
            }
            catch (RegExpMatchTimeoutException)
            {
                rt.Terminated = true;
                return rt.RangeErrorVal("Regular expression budget exceeded");
            }

            if (update)
            {
                ulong nextEnd = match is not null ? (ulong)match.End : 0UL;
                if (!rt.Set(o, Sym.LAST_INDEX, JsValue.UInt(nextEnd))) return JsValue.Empty;
            }
            if (match is null) return JsValue.Null;
            return BuildMatchResult(rt, engine, text, match, owner);
        }

        // Zero-allocation span path for test() and non-named exec()!
        Span<char> stackChars = stackalloc char[256];
        ReadOnlySpan<char> span = TextToCharSpan(rt, text, c, cache, stackChars, out char[]? rentedChars);
        try
        {
            int capCount = engine.CaptureCount;
            if (testing && capCount == 0)
            {
                bool matched;
                RegExpMatchSpan mSpan;
                try
                {
                    matched = engine.TryMatch(span, out mSpan, startIdx);
                }
                catch (RegExpMatchTimeoutException)
                {
                    rt.Terminated = true;
                    return rt.RangeErrorVal("Regular expression budget exceeded");
                }

                if (update)
                {
                    ulong nextEnd = matched ? (ulong)mSpan.End : 0UL;
                    if (!rt.Set(o, Sym.LAST_INDEX, JsValue.UInt(nextEnd))) return JsValue.Empty;
                }
                if (!matched) return JsValue.Null;

                Span<int> two = stackalloc int[2];
                two[0] = mSpan.Index;
                two[1] = mSpan.End;
                UpdateStatics(rt, 0, text, two, owner, ReadOnlySpan<JsValue>.Empty);
                return JsValue.True;
            }

            int regLen = (capCount + 1) * 2;
            int[]? rentedRegs = regLen > 64 ? ArrayPool<int>.Shared.Rent(regLen) : null;
            Span<int> regs = rentedRegs is not null ? rentedRegs.AsSpan(0, regLen) : stackalloc int[regLen];
            try
            {
                bool matched;
                try
                {
                    matched = engine.TryMatch(span, regs, startIdx);
                }
                catch (RegExpMatchTimeoutException)
                {
                    rt.Terminated = true;
                    return rt.RangeErrorVal("Regular expression budget exceeded");
                }

                if (update)
                {
                    ulong nextEnd = matched ? (ulong)regs[1] : 0UL;
                    if (!rt.Set(o, Sym.LAST_INDEX, JsValue.UInt(nextEnd))) return JsValue.Empty;
                }
                if (!matched) return JsValue.Null;

                if (testing)
                {
                    UpdateStatics(rt, capCount, text, regs, owner, ReadOnlySpan<JsValue>.Empty);
                    return JsValue.True;
                }
                return BuildRegsResult(rt, engine, text, regs, owner);
            }
            finally
            {
                if (rentedRegs is not null) ArrayPool<int>.Shared.Return(rentedRegs);
            }
        }
        finally
        {
            if (rentedChars is not null) ArrayPool<char>.Shared.Return(rentedChars);
        }
    }

    private static JsValue BuildRegsResult(JsRuntime rt, RegExp engine, JsValue text, ReadOnlySpan<int> regs, JsValue owner)
    {
        int groups = regs.Length / 2;
        uint from = (uint)regs[0];
        bool hasIndices = engine.HasIndices;

        JsValue[] items = new JsValue[groups];
        JsValue[]? pairs = hasIndices ? new JsValue[groups] : null;
        for (int g = 0; g < groups; g++)
        {
            int a = regs[g * 2];
            int b = regs[g * 2 + 1];
            items[g] = a < 0 ? JsValue.Undefined : rt.Substring(text, (uint)a, (uint)b);
            if (pairs is not null)
                pairs[g] = a < 0 ? JsValue.Undefined : rt.NewArray([JsValue.UInt((ulong)a), JsValue.UInt((ulong)b)]);
        }

        UpdateStatics(rt, engine.CaptureCount, text, regs, owner, items);
        JsValue arr = rt.NewArray(items);
        rt.Define(arr, Sym.INDEX, JsValue.UInt(from));
        rt.Define(arr, Sym.INPUT, text);
        rt.Define(arr, Sym.GROUPS, JsValue.Undefined);
        if (pairs is not null)
        {
            JsValue d = rt.NewArray(pairs);
            rt.Define(d, Sym.GROUPS, JsValue.Undefined);
            rt.Define(arr, Sym.INDICES, d);
        }
        return arr;
    }

    private static JsValue BuildMatchResult(JsRuntime rt, RegExp engine, JsValue text, RegExpMatch match, JsValue owner)
    {
        int groups = match.GroupCount;
        bool hasIndices = engine.HasIndices;
        JsValue[] items = new JsValue[groups];
        JsValue[]? pairs = hasIndices ? new JsValue[groups] : null;
        Span<int> regs = groups <= 32 ? stackalloc int[groups * 2] : new int[groups * 2];

        for (int g = 0; g < groups; g++)
        {
            RegExpGroup grp = match[g];
            regs[g * 2] = grp.Index;
            regs[g * 2 + 1] = grp.End;
            items[g] = grp.Success ? rt.Substring(text, (uint)grp.Index, (uint)grp.End) : JsValue.Undefined;
            if (pairs is not null)
                pairs[g] = grp.Success ? rt.NewArray([JsValue.UInt((ulong)grp.Index), JsValue.UInt((ulong)grp.End)]) : JsValue.Undefined;
        }

        UpdateStatics(rt, engine.CaptureCount, text, regs, owner, items);

        JsValue arr = rt.NewArray(items);
        rt.Define(arr, Sym.INDEX, JsValue.UInt((ulong)match.Index));
        rt.Define(arr, Sym.INPUT, text);

        IReadOnlyDictionary<string, string?>? named = match.Groups;
        if (named is not null && named.Count > 0)
        {
            JsValue groupObj = rt.NewObjectWith(JsValue.Null, CLASS_OBJECT, 0);
            foreach (var kvp in named)
            {
                JsKey key = rt.Key(kvp.Key);
                JsValue val = kvp.Value is null ? JsValue.Undefined : rt.Str(kvp.Value);
                rt.Define(groupObj, key, val);
            }
            rt.Define(arr, Sym.GROUPS, groupObj);
        }
        else
        {
            rt.Define(arr, Sym.GROUPS, JsValue.Undefined);
        }

        if (pairs is not null)
        {
            JsValue d = rt.NewArray(pairs);
            IReadOnlyDictionary<string, RegExpIndexPair>? namedIdx = match.GroupIndices;
            if (namedIdx is not null && namedIdx.Count > 0)
            {
                JsValue groupIdxObj = rt.NewObjectWith(JsValue.Null, CLASS_OBJECT, 0);
                foreach (var kvp in namedIdx)
                {
                    JsKey key = rt.Key(kvp.Key);
                    JsValue val = kvp.Value.Success
                        ? rt.NewArray([JsValue.UInt((ulong)kvp.Value.Start), JsValue.UInt((ulong)kvp.Value.End)])
                        : JsValue.Undefined;
                    rt.Define(groupIdxObj, key, val);
                }
                rt.Define(d, Sym.GROUPS, groupIdxObj);
            }
            else
            {
                rt.Define(d, Sym.GROUPS, JsValue.Undefined);
            }
            rt.Define(arr, Sym.INDICES, d);
        }

        return arr;
    }

    private static void RecordLazyStatics(JsRuntime rt, RegExpCache cache, int groupCount, JsValue text, int from, int to, ReadOnlySpan<int> caps, JsValue owner)
    {
        JsValue statics = rt.Proto(REGEXP_STATICS);
        if (owner.IsUndefined)
        {
            cache.StaticsDirty = true;
            cache.StaticsInvalid = true;
            return;
        }
        if (owner != rt.Proto(F_REGEXP)) return;

        // Root `text` in slot 0 so GC keeps it alive even before materialization.
        rt.SetHidden(statics, 0, text);
        cache.StaticsDirty = true;
        cache.StaticsInvalid = false;
        cache.StaticsGroupCount = groupCount;
        int need = Math.Min(groupCount + 1, 10) * 2;
        if (cache.StaticsCaps.Length < need) cache.StaticsCaps = new int[need];
        cache.StaticsCaps[0] = from;
        cache.StaticsCaps[1] = to;
        if (!caps.IsEmpty)
        {
            int copy = Math.Min(caps.Length, need);
            for (int i = 2; i < copy; i++) cache.StaticsCaps[i] = caps[i];
            cache.StaticsCapLen = copy;
        }
        else
        {
            cache.StaticsCapLen = 2;
        }
    }

    private static void MaterializeStatics(JsRuntime rt, RegExpCache cache, JsValue statics)
    {
        cache.StaticsDirty = false;
        if (cache.StaticsInvalid)
        {
            for (uint i = 0; i < 14; i++) rt.SetHidden(statics, i, JsValue.Undefined);
            return;
        }
        JsValue text = rt.Hidden(statics, 0);
        uint from = (uint)cache.StaticsCaps[0];
        uint to = (uint)cache.StaticsCaps[1];
        rt.SetHidden(statics, 3, rt.Substring(text, 0, from));
        rt.SetHidden(statics, 4, rt.Substring(text, to, rt.StrLen(text)));
        rt.SetHidden(statics, 1, rt.Substring(text, from, to));
        int groupCount = cache.StaticsGroupCount;
        for (int i = 0; i < 10; i++)
        {
            int g = i == 0 ? groupCount : i;
            JsValue v = JsValue.Undefined;
            if (g > 0 && g <= groupCount && g * 2 + 1 < cache.StaticsCapLen && cache.StaticsCaps[g * 2] >= 0)
                v = rt.Substring(text, (uint)cache.StaticsCaps[g * 2], (uint)cache.StaticsCaps[g * 2 + 1]);
            uint slotIdx = i == 0 ? 2u : (uint)(i + 4);
            rt.SetHidden(statics, slotIdx, v.IsUndefined ? JsValue.EmptyString : v);
        }
    }

    private static void UpdateStatics(JsRuntime rt, int groupCount, JsValue text, ReadOnlySpan<int> caps, JsValue owner, ReadOnlySpan<JsValue> items)
    {
        RegExpCache cache = GetCache(rt);
        cache.StaticsDirty = false;
        JsValue statics = rt.Proto(REGEXP_STATICS);
        if (owner.IsUndefined)
        {
            for (uint i = 0; i < 14; i++) rt.SetHidden(statics, i, JsValue.Undefined);
            return;
        }
        if (owner != rt.Proto(F_REGEXP)) return;

        uint from = (uint)caps[0];
        uint to = (uint)caps[1];
        rt.SetHidden(statics, 0, text);
        rt.SetHidden(statics, 3, rt.Substring(text, 0, from));
        rt.SetHidden(statics, 4, rt.Substring(text, to, rt.StrLen(text)));
        rt.SetHidden(statics, 1, items.IsEmpty ? rt.Substring(text, from, to) : items[0]);

        for (int i = 0; i < 10; i++)
        {
            int g = i == 0 ? groupCount : i;
            JsValue v = JsValue.Undefined;
            if (g > 0 && g <= groupCount)
            {
                if (!items.IsEmpty)
                    v = items[g];
                else if (caps[g * 2] >= 0)
                    v = rt.Substring(text, (uint)caps[g * 2], (uint)caps[g * 2 + 1]);
            }
            uint slotIdx = i == 0 ? 2u : (uint)(i + 4);
            rt.SetHidden(statics, slotIdx, v.IsUndefined ? JsValue.EmptyString : v);
        }
    }

    // -- RegExp.escape & source escaping ----------------------------------------------------------

    private static void PushHex(ref StrBuf b, uint c, int n)
    {
        const string digits = "0123456789abcdef";
        b.PushAscii(n == 2 ? "\\x" : "\\u");
        for (int i = 0; i < n; i++)
            b.PushUnit(digits[(int)((c >> ((n - 1 - i) * 4)) & 15u)]);
    }

    private static JsValue Escape(JsRuntime rt, JsValue x)
    {
        if (!x.IsString) return rt.TypeErrorVal("RegExp.escape requires a string");
        Chars text = rt.CharsOf(x);
        StrBuf b = StrBuf.New();
        uint i = 0;
        while (i < text.Len)
        {
            uint c = rt.UnitAt(text, i);
            bool first = i == 0;
            i++;
            if (first && ((c >= '0' && c <= '9') || ((c | 32u) >= 'a' && (c | 32u) <= 'z')))
            {
                PushHex(ref b, c, 2);
            }
            else
            {
                switch (c)
                {
                    case '^': case '$': case '\\': case '.': case '*': case '+': case '?':
                    case '(': case ')': case '[': case ']': case '{': case '}': case '|': case '/':
                        b.PushUnit('\\');
                        b.PushUnit(c);
                        break;
                    case ',': case '-': case '=': case '<': case '>': case '#': case '&':
                    case '!': case '%': case ':': case ';': case '@': case '~': case '\'':
                    case '"': case '`': case ' ': case 160:
                        PushHex(ref b, c, 2);
                        break;
                    case 9: b.PushAscii("\\t"); break;
                    case 10: b.PushAscii("\\n"); break;
                    case 11: b.PushAscii("\\v"); break;
                    case 12: b.PushAscii("\\f"); break;
                    case 13: b.PushAscii("\\r"); break;
                    case 0x1680: case 0x2028: case 0x2029: case 0x202F: case 0x205F: case 0x3000: case 0xFEFF:
                        PushHex(ref b, c, 4);
                        break;
                    default:
                        if (c >= 0xD800 && c < 0xDC00 && i < text.Len && rt.UnitAt(text, i) >= 0xDC00 && rt.UnitAt(text, i) < 0xE000)
                        {
                            b.PushUnit(c);
                            b.PushUnit(rt.UnitAt(text, i));
                            i++;
                        }
                        else if ((c >= 0xD800 && c < 0xE000) || (c >= 0x2000 && c <= 0x200A))
                        {
                            PushHex(ref b, c, 4);
                        }
                        else
                        {
                            b.PushUnit(c);
                        }
                        break;
                }
            }
            if ((uint)b.Len > MAX_STRING) return rt.RangeErrorVal("Invalid string length");
        }
        return rt.Build(b);
    }

    private static JsValue EscapeSource(JsRuntime rt, JsValue x)
    {
        Chars text = rt.CharsOf(x);
        if (text.Len == 0) return rt.Str("(?:)");
        StrBuf b = StrBuf.New();
        bool escaped = false;
        bool inside = false;
        for (uint i = 0; i < text.Len; i++)
        {
            uint c = rt.UnitAt(text, i);
            if (c == 10 || c == 13 || c == 0x2028 || c == 0x2029)
            {
                if (!escaped) b.PushUnit('\\');
                b.PushAscii(c switch { 10 => "n", 13 => "r", 0x2028 => "u2028", _ => "u2029" });
            }
            else
            {
                if (!escaped)
                {
                    if (c == '[') inside = true;
                    if (c == ']') inside = false;
                    if (c == '/' && !inside) b.PushUnit('\\');
                }
                b.PushUnit(c);
            }
            escaped = !escaped && c == '\\';
        }
        if ((uint)b.Len > MAX_STRING) return rt.RangeErrorVal("Invalid string length");
        return rt.Build(b);
    }

    // -- String.prototype RegExp methods & RegExp.prototype[@@*] ----------------------------------

    private static JsValue StringMethod(JsRuntime rt, uint id, JsValue o, JsValue x, JsValue y)
    {
        if (o.IsNullish) return rt.TypeErrorVal("String method called on null or undefined");
        JsKey key = id switch
        {
            20 => Sym.AT_MATCH,
            21 => Sym.AT_MATCH_ALL,
            22 => Sym.AT_SEARCH,
            24 => Sym.AT_SPLIT,
            _ => Sym.AT_REPLACE
        };

        if (x.IsObject)
        {
            if (id == 21 || id == 25)
            {
                if (!IsRegExp(rt, x, out bool isRe)) return JsValue.Empty;
                if (isRe)
                {
                    JsValue f = rt.Get(x, Sym.FLAGS);
                    if (f.IsEmpty) return JsValue.Empty;
                    if (f.IsNullish) return rt.TypeErrorVal("Expected a global regular expression");
                    JsValue fs = rt.ToString(f);
                    if (fs.IsEmpty) return JsValue.Empty;
                    if (!HasFlag(rt, fs, 'g')) return rt.TypeErrorVal("Expected a global regular expression");
                }
            }
            JsValue method = rt.GetMethod(x, key);
            if (method.IsEmpty) return JsValue.Empty;
            if (!method.IsNullish)
            {
                return id < 23
                    ? rt.Call(method, x, [o])
                    : rt.Call(method, x, [o, y]);
            }
        }

        JsValue text = rt.ToString(o);
        if (text.IsEmpty) return JsValue.Empty;
        if (id <= 22)
        {
            JsValue flags = id == 21 ? rt.StrUnit('g') : JsValue.Undefined;
            JsValue re = NewRegExp(rt, x, flags);
            if (re.IsEmpty) return JsValue.Empty;
            return rt.Invoke(re, key, [text]);
        }
        if (id == 24) return PlainSplit(rt, text, x, y);
        JsValue needle = rt.ToString(x);
        if (needle.IsEmpty) return JsValue.Empty;
        return PlainReplace(rt, text, needle, y, all: id == 25);
    }

    private static bool IsUnicode(JsRuntime rt, JsValue flags) =>
        HasFlag(rt, flags, 'u') || HasFlag(rt, flags, 'v');

    private static JsValue SymbolMethod(JsRuntime rt, uint id, JsValue o, JsValue text, JsValue arg)
    {
        if (id == 12) // @@search
        {
            JsValue old = rt.Get(o, Sym.LAST_INDEX);
            if (old.IsEmpty) return JsValue.Empty;
            if (!rt.SameValue(old, JsValue.Int(0)) && !rt.Set(o, Sym.LAST_INDEX, JsValue.Int(0)))
                return JsValue.Empty;
            JsValue m = Exec(rt, o, text);
            if (m.IsEmpty) return JsValue.Empty;
            JsValue now = rt.Get(o, Sym.LAST_INDEX);
            if (now.IsEmpty) return JsValue.Empty;
            if (!rt.SameValue(now, old) && !rt.Set(o, Sym.LAST_INDEX, old))
                return JsValue.Empty;
            return m.IsNull ? JsValue.Int(-1) : rt.Get(m, Sym.INDEX);
        }

        // Fast path for unmodified plain CLASS_REGEXP instances: convert subject string ONCE
        // and run Regine directly without per-match MatchArray objects or eager UpdateStatics.
        if (id is 10 or 13 or 14)
        {
            RegExpCache cache = GetCache(rt);
            if (IsPlainRegExpForSymbol(rt, cache, o, out uint liCell))
            {
                JsValue fast = TryFastSymbolMethod(rt, cache, id, o, text, arg, liCell);
                if (!fast.IsEmpty || rt.HasException) return fast;
            }
        }

        JsValue ctor = JsValue.Undefined;
        if (id == 11 || id == 14)
        {
            ctor = Species(rt, o);
            if (ctor.IsEmpty) return JsValue.Empty;
        }

        JsValue replacement = arg;
        if (id == 13 && !rt.IsCallable(arg))
        {
            replacement = rt.ToString(arg);
            if (replacement.IsEmpty) return JsValue.Empty;
        }

        JsValue flagsProp = rt.Get(o, Sym.FLAGS);
        if (flagsProp.IsEmpty) return JsValue.Empty;
        JsValue flags = rt.ToString(flagsProp);
        if (flags.IsEmpty) return JsValue.Empty;
        bool global = HasFlag(rt, flags, 'g');
        bool unicode = IsUnicode(rt, flags);

        if (id == 11) // @@matchAll
        {
            JsValue matcher = rt.Construct(ctor, [o, flags]);
            if (matcher.IsEmpty) return JsValue.Empty;
            JsValue li = rt.Get(o, Sym.LAST_INDEX);
            if (li.IsEmpty) return JsValue.Empty;
            if (!rt.ToLength(li, out ulong index)) return JsValue.Empty;
            if (!rt.Set(matcher, Sym.LAST_INDEX, JsValue.UInt(index))) return JsValue.Empty;
            return rt.NewStateObject(
                rt.Proto(P_REGEXP_STRING_ITERATOR),
                STATE_REGEXP_ITERATOR,
                [matcher, text, JsValue.Bool(global), JsValue.Bool(unicode), JsValue.False]);
        }

        if (id == 14) // @@split
        {
            JsValue f = HasFlag(rt, flags, 'y') ? flags : rt.Concat(flags, rt.StrUnit('y'));
            if (f.IsEmpty) return JsValue.Empty;
            JsValue splitter = rt.Construct(ctor, [o, f]);
            if (splitter.IsEmpty) return JsValue.Empty;
            if (!LimitArg(rt, arg, out uint limit)) return JsValue.Empty;
            return Split(rt, splitter, text, unicode, limit);
        }

        if (id == 10 && !global) return Exec(rt, o, text);
        if (global && !rt.Set(o, Sym.LAST_INDEX, JsValue.Int(0))) return JsValue.Empty;

        var results = new List<JsValue>();
        while (true)
        {
            if (!PollResults(rt, (ulong)results.Count)) return JsValue.Empty;
            JsValue m = Exec(rt, o, text);
            if (m.IsEmpty) return JsValue.Empty;
            if (m.IsNull) break;
            if (id == 13) results.Add(m);
            if (!global) break;
            JsValue m0 = rt.Get(m, JsKey.Index(0));
            if (m0.IsEmpty) return JsValue.Empty;
            JsValue matched = rt.ToString(m0);
            if (matched.IsEmpty) return JsValue.Empty;
            if (id == 10) results.Add(matched);
            if (rt.StrLen(matched) == 0 && !Bump(rt, o, text, unicode)) return JsValue.Empty;
        }

        if (id == 13) return ReplaceResults(rt, text, results, replacement);
        return results.Count == 0 ? JsValue.Null : rt.NewArray(CollectionsMarshal.AsSpan(results));
    }

    private static bool PollResults(JsRuntime rt, ulong count)
    {
        if ((count & 255UL) == 0)
        {
            if (!rt.Poll()) return false;
            if (count >= RxMaxResults) return rt.RangeError("Too many regular expression results");
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AdvanceSpan(ReadOnlySpan<char> span, int i, bool unicode)
    {
        if (unicode && i + 1 < span.Length)
        {
            char a = span[i];
            char b = span[i + 1];
            if (a >= 0xD800 && a < 0xDC00 && b >= 0xDC00 && b < 0xE000) return i + 2;
        }
        return i + 1;
    }

    [SkipLocalsInit]
    private static JsValue TryFastSymbolMethod(JsRuntime rt, RegExpCache cache, uint id, JsValue o, JsValue text, JsValue arg, uint liCell)
    {
        int slot = CachedSlot(rt, cache, o);
        if (slot < 0)
        {
            slot = Compile(rt, o, rt.Hidden(o, 0), rt.Hidden(o, 1));
            if (slot < 0) return JsValue.Empty;
        }
        RxEntry entry = cache.Programs[slot];
        RegExp engine = entry.Engine;
        bool global = engine.Global;
        bool unicode = engine.Unicode || engine.UnicodeSets;
        JsValue owner = rt.Hidden(o, 3);

        if (id == 10) // @@match
        {
            if (!global) return JsValue.Empty; // fall back to single Exec(o, text)
            rt.Heap.Items[(int)liCell] = JsValue.Int(0).Bits;
            Chars c = rt.CharsOf(text);
            Span<char> stackChars = stackalloc char[256];
            ReadOnlySpan<char> span = TextToCharSpan(rt, text, c, cache, stackChars, out char[]? rentedChars);
            int capCount = engine.CaptureCount;
            int regLen = (capCount + 1) * 2;
            int[]? rentedRegs = regLen > 64 ? ArrayPool<int>.Shared.Rent(regLen) : null;
            Span<int> regs = rentedRegs is not null ? rentedRegs.AsSpan(0, regLen) : stackalloc int[regLen];
            int[]? lastRegs = null;
            int lastStart = -1, lastEnd = -1;
            List<JsValue> items = cache.ItemsScratch;
            items.Clear();
            try
            {
                int pos = 0;
                while (pos <= span.Length)
                {
                    if (!PollResults(rt, (ulong)items.Count)) return JsValue.Empty;
                    bool matched;
                    try { matched = engine.TryMatch(span, regs, pos); }
                    catch (RegExpMatchTimeoutException)
                    {
                        rt.Terminated = true;
                        return rt.RangeErrorVal("Regular expression budget exceeded");
                    }
                    if (!matched) break;
                    int mStart = regs[0];
                    int mEnd = regs[1];
                    items.Add(rt.Substring(text, (uint)mStart, (uint)mEnd));
                    lastStart = mStart;
                    lastEnd = mEnd;
                    if (capCount > 0)
                    {
                        lastRegs ??= new int[regLen];
                        regs.CopyTo(lastRegs);
                    }
                    pos = mEnd == mStart ? AdvanceSpan(span, mStart, unicode) : mEnd;
                }
                if (lastStart >= 0)
                    RecordLazyStatics(rt, cache, capCount, text, lastStart, lastEnd, lastRegs is not null ? lastRegs.AsSpan(0, regLen) : ReadOnlySpan<int>.Empty, owner);
                return items.Count == 0 ? JsValue.Null : rt.NewArray(CollectionsMarshal.AsSpan(items));
            }
            finally
            {
                items.Clear();
                if (rentedRegs is not null) ArrayPool<int>.Shared.Return(rentedRegs);
                if (rentedChars is not null) ArrayPool<char>.Shared.Return(rentedChars);
            }
        }

        if (id == 14) // @@split
        {
            // If limit is not undefined or number, valueOf() could mutate RegExp.prototype.exec.
            if (!arg.IsUndefined && !arg.IsNumber) return JsValue.Empty;
            if (!LimitArg(rt, arg, out uint limit)) return JsValue.Empty;
            if (limit == 0) return rt.NewArray(ReadOnlySpan<JsValue>.Empty);

            Chars c = rt.CharsOf(text);
            // Ultra-fast path for empty pattern /(?:)/ (splits into code units / code points with zero regex invocations).
            if (entry.Pattern.Length == 0 || entry.Pattern == "(?:)")
            {
                if (c.Len == 0)
                {
                    RecordLazyStatics(rt, cache, 0, text, 0, 0, ReadOnlySpan<int>.Empty, owner);
                    return rt.NewArray(ReadOnlySpan<JsValue>.Empty);
                }
                List<JsValue> emptyItems = cache.ItemsScratch;
                emptyItems.Clear();
                try
                {
                    uint p = 0;
                    uint nLimit = Math.Min(c.Len, limit);
                    if (!unicode || !c.Wide)
                    {
                        if (emptyItems.Capacity < (int)nLimit) emptyItems.Capacity = (int)nLimit;
                        if (!c.Wide)
                        {
                            ReadOnlySpan<byte> nb = rt.Narrow(c);
                            for (uint i = 0; i < nLimit; i++)
                                emptyItems.Add(JsValue.String(CHAR_CELLS + (uint)nb[(int)i] * 2u));
                        }
                        else
                        {
                            for (uint i = 0; i < nLimit; i++)
                                emptyItems.Add(rt.StrUnit(rt.UnitAt(c, i)));
                        }
                        if (nLimit < c.Len) RecordLazyStatics(rt, cache, 0, text, (int)nLimit, (int)nLimit, ReadOnlySpan<int>.Empty, owner);
                        else RecordLazyStatics(rt, cache, 0, text, (int)(c.Len - 1), (int)(c.Len - 1), ReadOnlySpan<int>.Empty, owner);
                        return rt.NewArray(CollectionsMarshal.AsSpan(emptyItems));
                    }
                    while (p < c.Len && (uint)emptyItems.Count < limit)
                    {
                        uint next = (uint)Advance(rt, c, p, true);
                        emptyItems.Add(rt.Substring(text, p, next));
                        p = next;
                    }
                    RecordLazyStatics(rt, cache, 0, text, (int)Math.Min(p, c.Len), (int)Math.Min(p, c.Len), ReadOnlySpan<int>.Empty, owner);
                    return rt.NewArray(CollectionsMarshal.AsSpan(emptyItems));
                }
                finally
                {
                    emptyItems.Clear();
                }
            }

            Span<char> stackChars = stackalloc char[256];
            ReadOnlySpan<char> span = TextToCharSpan(rt, text, c, cache, stackChars, out char[]? rentedChars);
            int capCount = engine.CaptureCount;
            int regLen = (capCount + 1) * 2;
            int[]? rentedRegs = regLen > 64 ? ArrayPool<int>.Shared.Rent(regLen) : null;
            Span<int> regs = rentedRegs is not null ? rentedRegs.AsSpan(0, regLen) : stackalloc int[regLen];
            int[]? lastRegs = null;
            int lastStart = -1, lastEnd = -1;
            List<JsValue> items = cache.ItemsScratch;
            items.Clear();
            try
            {
                if (span.Length == 0)
                {
                    bool matched;
                    try { matched = engine.TryMatch(span, regs, 0); }
                    catch (RegExpMatchTimeoutException)
                    {
                        rt.Terminated = true;
                        return rt.RangeErrorVal("Regular expression budget exceeded");
                    }
                    if (!matched) return rt.NewArray([text]);
                    RecordLazyStatics(rt, cache, capCount, text, regs[0], regs[1], regs, owner);
                    return rt.NewArray(ReadOnlySpan<JsValue>.Empty);
                }

                int p = 0;
                int q = 0;
                ulong steps = 0;
                bool sticky = engine.Sticky;
                while (q < span.Length)
                {
                    if (!PollResults(rt, steps)) return JsValue.Empty;
                    steps++;
                    bool matched;
                    try { matched = engine.TryMatch(span, regs, q); }
                    catch (RegExpMatchTimeoutException)
                    {
                        rt.Terminated = true;
                        return rt.RangeErrorVal("Regular expression budget exceeded");
                    }
                    if (!matched)
                    {
                        if (!sticky) break;
                        q = AdvanceSpan(span, q, unicode);
                        continue;
                    }
                    int mStart = regs[0];
                    int mEnd = regs[1];
                    if (mStart >= span.Length) break;
                    lastStart = mStart;
                    lastEnd = mEnd;
                    if (capCount > 0)
                    {
                        lastRegs ??= new int[regLen];
                        regs.CopyTo(lastRegs);
                    }
                    if (mEnd == p)
                    {
                        q = AdvanceSpan(span, mStart, unicode);
                        continue;
                    }
                    items.Add(rt.Substring(text, (uint)p, (uint)mStart));
                    if ((uint)items.Count >= limit)
                    {
                        RecordLazyStatics(rt, cache, capCount, text, lastStart, lastEnd, lastRegs is not null ? lastRegs.AsSpan(0, regLen) : ReadOnlySpan<int>.Empty, owner);
                        return rt.NewArray(CollectionsMarshal.AsSpan(items));
                    }
                    p = mEnd;
                    for (int g = 1; g <= capCount; g++)
                    {
                        int cs = regs[g * 2];
                        int ce = regs[g * 2 + 1];
                        items.Add(cs < 0 ? JsValue.Undefined : rt.Substring(text, (uint)cs, (uint)ce));
                        if ((uint)items.Count >= limit)
                        {
                            RecordLazyStatics(rt, cache, capCount, text, lastStart, lastEnd, lastRegs is not null ? lastRegs.AsSpan(0, regLen) : ReadOnlySpan<int>.Empty, owner);
                            return rt.NewArray(CollectionsMarshal.AsSpan(items));
                        }
                    }
                    q = p;
                }
                if (lastStart >= 0)
                    RecordLazyStatics(rt, cache, capCount, text, lastStart, lastEnd, lastRegs is not null ? lastRegs.AsSpan(0, regLen) : ReadOnlySpan<int>.Empty, owner);
                items.Add(rt.Substring(text, (uint)p, (uint)span.Length));
                return rt.NewArray(CollectionsMarshal.AsSpan(items));
            }
            finally
            {
                items.Clear();
                if (rentedRegs is not null) ArrayPool<int>.Shared.Return(rentedRegs);
                if (rentedChars is not null) ArrayPool<char>.Shared.Return(rentedChars);
            }
        }

        // id == 13: @@replace
        if (entry.MaybeNamedGroups) return JsValue.Empty; // fall back to named-groups slow path

        bool isFn = rt.IsCallable(arg);
        // Only take fast path when replacement is already a string or function (no user toString side effects).
        if (!isFn && !arg.IsString) return JsValue.Empty;
        JsValue replacement = arg;

        ulong startPos = 0;
        if (global)
        {
            rt.Heap.Items[(int)liCell] = JsValue.Int(0).Bits;
        }
        else
        {
            JsValue liVal = new(rt.Heap.Items[(int)liCell]);
            // Avoid user valueOf() side effects (e.g. making lastIndex non-writable or recompiling regex).
            if (!liVal.IsInt || liVal.AsInt < 0) return JsValue.Empty;
            if (engine.Sticky) startPos = (ulong)liVal.AsInt;
        }

        Chars input = rt.CharsOf(text);
        if (startPos > input.Len)
        {
            if (engine.Sticky) rt.Heap.Items[(int)liCell] = JsValue.Int(0).Bits;
            return text;
        }

        Span<char> stackCharsR = stackalloc char[256];
        ReadOnlySpan<char> spanR = TextToCharSpan(rt, text, input, cache, stackCharsR, out char[]? rentedCharsR);
        int capCountR = engine.CaptureCount;
        int regLenR = (capCountR + 1) * 2;
        int[]? rentedRegsR = regLenR > 64 ? ArrayPool<int>.Shared.Rent(regLenR) : null;
        Span<int> regsR = rentedRegsR is not null ? rentedRegsR.AsSpan(0, regLenR) : stackalloc int[regLenR];
        try
        {
            if (!isFn)
            {
                // String replacement fast path: stream directly into StrBuf with zero MatchArray allocations.
                bool hasDollar = false;
                Chars subChars = rt.CharsOf(replacement);
                for (uint k = 0; k < subChars.Len; k++)
                {
                    if (rt.UnitAt(subChars, k) == '$') { hasDollar = true; break; }
                }

                StrBuf b = StrBuf.New();
                uint from = 0;
                int pos = (int)startPos;
                int matchCount = 0;
                int[]? lastRegs = null;
                int lastStart = -1, lastEnd = -1;
                ulong maxOut = Math.Min((ulong)MAX_STRING, rt.HeapLimit);
                while (pos <= spanR.Length)
                {
                    if (!PollResults(rt, (ulong)matchCount)) return JsValue.Empty;
                    bool matched;
                    try { matched = engine.TryMatch(spanR, regsR, pos); }
                    catch (RegExpMatchTimeoutException)
                    {
                        rt.Terminated = true;
                        return rt.RangeErrorVal("Regular expression budget exceeded");
                    }
                    if (!matched)
                    {
                        if (!global && engine.Sticky) rt.Heap.Items[(int)liCell] = JsValue.Int(0).Bits;
                        break;
                    }
                    matchCount++;
                    int mStart = regsR[0];
                    int mEnd = regsR[1];
                    lastStart = mStart;
                    lastEnd = mEnd;
                    if (capCountR > 0)
                    {
                        lastRegs ??= new int[regLenR];
                        regsR.CopyTo(lastRegs);
                    }
                    if (!global && engine.Sticky) rt.Heap.Items[(int)liCell] = JsValue.UInt((ulong)mEnd).Bits;

                    if ((ulong)b.Len + (ulong)((uint)mStart - from) > maxOut)
                        return rt.RangeErrorVal("Invalid string length");
                    b.PushChars(rt, input, from, (uint)mStart);
                    if (!hasDollar)
                    {
                        if ((ulong)b.Len + subChars.Len > maxOut)
                            return rt.RangeErrorVal("Invalid string length");
                        b.PushValue(rt, replacement);
                    }
                    else
                    {
                        if (!SubstituteFastString(rt, ref b, replacement, input, regsR, capCountR, maxOut))
                            return JsValue.Empty;
                    }
                    from = (uint)mEnd;
                    if (!global) break;
                    pos = mEnd == mStart ? AdvanceSpan(spanR, mStart, unicode) : mEnd;
                }

                if (lastStart >= 0)
                    RecordLazyStatics(rt, cache, capCountR, text, lastStart, lastEnd, lastRegs is not null ? lastRegs.AsSpan(0, regLenR) : ReadOnlySpan<int>.Empty, owner);
                if (matchCount == 0) return text;
                if (from < input.Len)
                {
                    if ((ulong)b.Len + (ulong)(input.Len - from) > maxOut)
                        return rt.RangeErrorVal("Invalid string length");
                    b.PushChars(rt, input, from, input.Len);
                }
                return FinishStrBuf(rt, b);
            }
            else
            {
                // Function replacement fast path: collect all raw capture index spans first (spec order),
                // then invoke callback per match without allocating JS MatchArray objects.
                var rawMatches = new List<int>(64);
                int pos = (int)startPos;
                int matchCount = 0;
                while (pos <= spanR.Length)
                {
                    if (!PollResults(rt, (ulong)matchCount)) return JsValue.Empty;
                    bool matched;
                    try { matched = engine.TryMatch(spanR, regsR, pos); }
                    catch (RegExpMatchTimeoutException)
                    {
                        rt.Terminated = true;
                        return rt.RangeErrorVal("Regular expression budget exceeded");
                    }
                    if (!matched)
                    {
                        if (!global && engine.Sticky) rt.Heap.Items[(int)liCell] = JsValue.Int(0).Bits;
                        break;
                    }
                    matchCount++;
                    int mStart = regsR[0];
                    int mEnd = regsR[1];
                    if (!global && engine.Sticky) rt.Heap.Items[(int)liCell] = JsValue.UInt((ulong)mEnd).Bits;
                    for (int g = 0; g < regLenR; g++) rawMatches.Add(regsR[g]);
                    if (!global) break;
                    pos = mEnd == mStart ? AdvanceSpan(spanR, mStart, unicode) : mEnd;
                }

                if (matchCount == 0) return text;
                int lastOff = (matchCount - 1) * regLenR;
                RecordLazyStatics(rt, cache, capCountR, text, rawMatches[lastOff], rawMatches[lastOff + 1],
                    CollectionsMarshal.AsSpan(rawMatches).Slice(lastOff, regLenR), owner);

                StrBuf b = StrBuf.New();
                uint from = 0;
                JsValue[] callArgs = new JsValue[capCountR + 3];
                for (int mi = 0; mi < matchCount; mi++)
                {
                    int off = mi * regLenR;
                    int mStart = rawMatches[off];
                    int mEnd = rawMatches[off + 1];
                    callArgs[0] = rt.Substring(text, (uint)mStart, (uint)mEnd);
                    for (int g = 1; g <= capCountR; g++)
                    {
                        int cs = rawMatches[off + g * 2];
                        int ce = rawMatches[off + g * 2 + 1];
                        callArgs[g] = cs < 0 ? JsValue.Undefined : rt.Substring(text, (uint)cs, (uint)ce);
                    }
                    callArgs[capCountR + 1] = JsValue.UInt((uint)mStart);
                    callArgs[capCountR + 2] = text;

                    JsValue callRes = rt.Call(replacement, JsValue.Undefined, callArgs);
                    if (callRes.IsEmpty) return JsValue.Empty;
                    JsValue repStr = rt.ToString(callRes);
                    if (repStr.IsEmpty) return JsValue.Empty;

                    Chars curInput = rt.CharsOf(text);
                    if ((uint)mStart >= from)
                    {
                        b.PushChars(rt, curInput, from, (uint)mStart);
                        b.PushValue(rt, repStr);
                        from = (uint)mEnd;
                    }
                    if ((uint)b.Len > MAX_STRING) return rt.RangeErrorVal("Invalid string length");
                }
                Chars endInput = rt.CharsOf(text);
                if (from < endInput.Len) b.PushChars(rt, endInput, from, endInput.Len);
                return FinishStrBuf(rt, b);
            }
        }
        finally
        {
            if (rentedRegsR is not null) ArrayPool<int>.Shared.Return(rentedRegsR);
            if (rentedCharsR is not null) ArrayPool<char>.Shared.Return(rentedCharsR);
        }
    }

    private static bool SubstituteFastString(JsRuntime rt, ref StrBuf b, JsValue replacement, Chars input, ReadOnlySpan<int> regs, int capCount, ulong maxOut)
    {
        Chars sub = rt.CharsOf(replacement);
        uint mStart = (uint)regs[0];
        uint mEnd = (uint)regs[1];
        uint i = 0;
        while (i < sub.Len)
        {
            if ((ulong)b.Len >= maxOut) return rt.RangeError("Invalid string length");
            uint c = rt.UnitAt(sub, i);
            i++;
            if (c != '$' || i == sub.Len)
            {
                b.PushUnit(c);
                continue;
            }
            uint d = rt.UnitAt(sub, i);
            if (d == '$') b.PushUnit('$');
            else if (d == '&')
            {
                if ((ulong)b.Len + (ulong)(mEnd - mStart) > maxOut) return rt.RangeError("Invalid string length");
                b.PushChars(rt, input, mStart, mEnd);
            }
            else if (d == '`')
            {
                if ((ulong)b.Len + mStart > maxOut) return rt.RangeError("Invalid string length");
                b.PushChars(rt, input, 0, mStart);
            }
            else if (d == '\'')
            {
                if (mEnd < input.Len)
                {
                    if ((ulong)b.Len + (ulong)(input.Len - mEnd) > maxOut) return rt.RangeError("Invalid string length");
                    b.PushChars(rt, input, mEnd, input.Len);
                }
            }
            else if (d >= '0' && d <= '9')
            {
                uint k = d - '0';
                if (i + 1 < sub.Len)
                {
                    uint e = rt.UnitAt(sub, i + 1);
                    if (e >= '0' && e <= '9' && k * 10 + (e - '0') <= (uint)capCount)
                    {
                        uint two = k * 10 + (e - '0');
                        if (two != 0)
                        {
                            k = two;
                            i++;
                        }
                    }
                }
                if (k == 0 || k > (uint)capCount)
                {
                    b.PushUnit('$');
                    continue;
                }
                int cs = regs[(int)k * 2];
                int ce = regs[(int)k * 2 + 1];
                if (cs >= 0)
                {
                    if ((ulong)b.Len + (ulong)(ce - cs) > maxOut) return rt.RangeError("Invalid string length");
                    b.PushChars(rt, input, (uint)cs, (uint)ce);
                }
            }
            else
            {
                b.PushUnit('$');
                continue;
            }
            i++;
        }
        return true;
    }

    private static JsValue Species(JsRuntime rt, JsValue o)
    {
        JsValue c = rt.Get(o, Sym.CONSTRUCTOR);
        if (c.IsEmpty) return JsValue.Empty;
        if (c.IsUndefined) return rt.Proto(F_REGEXP);
        if (!c.IsObject) return rt.TypeErrorVal("Invalid RegExp constructor");
        JsValue species = rt.Get(c, Sym.AT_SPECIES);
        if (species.IsEmpty) return JsValue.Empty;
        if (species.IsNullish) return rt.Proto(F_REGEXP);
        if (!rt.IsConstructor(species)) return rt.TypeErrorVal("RegExp species is not a constructor");
        return species;
    }

    private static ulong Advance(JsRuntime rt, Chars c, ulong i, bool unicode)
    {
        if (unicode && i + 1 < c.Len)
        {
            uint a = rt.UnitAt(c, (uint)i);
            uint b = rt.UnitAt(c, (uint)i + 1);
            if (a >= 0xD800 && a < 0xDC00 && b >= 0xDC00 && b < 0xE000) return i + 2;
        }
        return i + 1;
    }

    private static bool Bump(JsRuntime rt, JsValue o, JsValue text, bool unicode)
    {
        JsValue li = rt.Get(o, Sym.LAST_INDEX);
        if (li.IsEmpty) return false;
        if (!rt.ToLength(li, out ulong index)) return false;
        Chars c = rt.CharsOf(text);
        return rt.Set(o, Sym.LAST_INDEX, JsValue.UInt(Advance(rt, c, index, unicode)));
    }

    private static JsValue Next(JsRuntime rt, JsValue o)
    {
        if (!rt.IsState(o, STATE_REGEXP_ITERATOR))
            return rt.TypeErrorVal("Invalid RegExp String Iterator");

        JsValue value = JsValue.Undefined;
        if (rt.Hidden(o, 5) != JsValue.True)
        {
            JsValue matcher = rt.Hidden(o, 1);
            JsValue text = rt.Hidden(o, 2);
            JsValue m = Exec(rt, matcher, text);
            if (m.IsEmpty) return JsValue.Empty;
            if (m.IsNull)
            {
                rt.SetHidden(o, 5, JsValue.True);
            }
            else
            {
                value = m;
                if (rt.Hidden(o, 3) != JsValue.True)
                {
                    rt.SetHidden(o, 5, JsValue.True);
                }
                else
                {
                    JsValue m0 = rt.Get(m, JsKey.Index(0));
                    if (m0.IsEmpty) return JsValue.Empty;
                    JsValue matched = rt.ToString(m0);
                    if (matched.IsEmpty) return JsValue.Empty;
                    if (rt.StrLen(matched) == 0 && !Bump(rt, matcher, text, rt.Hidden(o, 4) == JsValue.True))
                        return JsValue.Empty;
                }
            }
        }
        return rt.IterResult(value, value.IsUndefined);
    }

    private static bool LimitArg(JsRuntime rt, JsValue v, out uint limit)
    {
        if (v.IsUndefined) { limit = uint.MaxValue; return true; }
        return rt.ToUInt32(v, out limit);
    }

    private static JsValue Split(JsRuntime rt, JsValue o, JsValue text, bool unicode, uint limit)
    {
        if (limit == 0) return rt.NewArray(ReadOnlySpan<JsValue>.Empty);
        Chars c = rt.CharsOf(text);
        if (c.Len == 0)
        {
            JsValue m = Exec(rt, o, text);
            if (m.IsEmpty) return JsValue.Empty;
            return m.IsNull ? rt.NewArray([text]) : rt.NewArray(ReadOnlySpan<JsValue>.Empty);
        }

        var items = new List<JsValue>();
        uint p = 0;
        uint q = 0;
        ulong steps = 0;
        while (q < c.Len)
        {
            if (!PollResults(rt, steps)) return JsValue.Empty;
            steps++;
            if (!rt.Set(o, Sym.LAST_INDEX, JsValue.UInt(q))) return JsValue.Empty;
            JsValue m = Exec(rt, o, text);
            if (m.IsEmpty) return JsValue.Empty;
            if (!m.IsNull)
            {
                JsValue li = rt.Get(o, Sym.LAST_INDEX);
                if (li.IsEmpty) return JsValue.Empty;
                if (!rt.ToLength(li, out ulong last)) return JsValue.Empty;
                uint end = (uint)Math.Min(last, (ulong)c.Len);
                if (end != p)
                {
                    items.Add(rt.Substring(text, p, q));
                    if ((uint)items.Count >= limit) return rt.NewArray(CollectionsMarshal.AsSpan(items));
                    p = end;
                    if (!rt.LengthOf(m, out ulong n)) return JsValue.Empty;
                    for (ulong i = 1; i < n; i++)
                    {
                        if (!PollResults(rt, (ulong)items.Count)) return JsValue.Empty;
                        JsValue cap = rt.Get(m, rt.KeyAt(i));
                        if (cap.IsEmpty) return JsValue.Empty;
                        items.Add(cap);
                        if ((uint)items.Count >= limit) return rt.NewArray(CollectionsMarshal.AsSpan(items));
                    }
                    q = p;
                    continue;
                }
            }
            q = (uint)Advance(rt, c, q, unicode);
        }
        items.Add(rt.Substring(text, p, c.Len));
        return rt.NewArray(CollectionsMarshal.AsSpan(items));
    }

    // -- Plain string split & replace + GetSubstitution -------------------------------------------

    private static bool FindPositions(JsRuntime rt, Chars text, Chars needle, uint limit, List<uint> outPos)
    {
        if (limit == 0 || needle.Len > text.Len) return true;
        if (needle.Len == 0)
        {
            for (uint i = 0; i <= text.Len; i++)
            {
                if (!PollResults(rt, (ulong)outPos.Count)) return false;
                outPos.Add(i);
                if ((uint)outPos.Count == limit) break;
            }
            return true;
        }

        uint at = 0;
        while ((uint)outPos.Count < limit && at <= text.Len - needle.Len)
        {
            if (!PollResults(rt, (ulong)outPos.Count)) return false;
            int idx = StringsBuiltins.IndexOfChars(rt, text, needle, at);
            if (idx < 0) break;
            outPos.Add((uint)idx);
            at = (uint)idx + needle.Len;
        }
        return true;
    }

    private static JsValue PlainSplit(JsRuntime rt, JsValue text, JsValue sep, JsValue arg)
    {
        if (!LimitArg(rt, arg, out uint limit)) return JsValue.Empty;
        JsValue s = rt.ToString(sep);
        if (s.IsEmpty) return JsValue.Empty;
        if (limit == 0) return rt.NewArray(ReadOnlySpan<JsValue>.Empty);
        if (sep.IsUndefined) return rt.NewArray([text]);

        Chars c = rt.CharsOf(text);
        Chars needle = rt.CharsOf(s);
        var items = new List<JsValue>();
        if (needle.Len == 0)
        {
            uint n = Math.Min(c.Len, limit);
            for (uint i = 0; i < n; i++)
            {
                if (!PollResults(rt, (ulong)items.Count)) return JsValue.Empty;
                items.Add(rt.StrUnit(rt.UnitAt(c, i)));
            }
        }
        else
        {
            var positions = new List<uint>();
            if (!FindPositions(rt, c, needle, limit, positions)) return JsValue.Empty;
            uint from = 0;
            for (int i = 0; i < positions.Count; i++)
            {
                uint pos = positions[i];
                items.Add(rt.Substring(text, from, pos));
                from = pos + needle.Len;
            }
            if ((uint)items.Count < limit)
                items.Add(rt.Substring(text, from, c.Len));
        }
        return rt.NewArray(CollectionsMarshal.AsSpan(items));
    }

    private static JsValue PlainReplace(JsRuntime rt, JsValue text, JsValue needle, JsValue arg, bool all)
    {
        JsValue replacement = arg;
        if (!rt.IsCallable(arg))
        {
            replacement = rt.ToString(arg);
            if (replacement.IsEmpty) return JsValue.Empty;
        }

        Chars input = rt.CharsOf(text);
        Chars pattern = rt.CharsOf(needle);
        var positions = new List<uint>();
        if (!FindPositions(rt, input, pattern, all ? uint.MaxValue : 1u, positions)) return JsValue.Empty;
        if (positions.Count == 0) return text;

        StrBuf b = StrBuf.New();
        uint from = 0;
        JsValue[] caps = [needle];
        for (int i = 0; i < positions.Count; i++)
        {
            uint pos = positions[i];
            b.PushChars(rt, input, from, pos);
            if (!Substitute(rt, ref b, replacement, text, pos, caps, JsValue.Undefined))
                return JsValue.Empty;
            // Re-fetch Chars in case callback triggered string flattening/allocation
            input = rt.CharsOf(text);
            from = pos + pattern.Len;
        }
        b.PushChars(rt, input, from, input.Len);
        return FinishStrBuf(rt, b);
    }

    private static JsValue ReplaceResults(JsRuntime rt, JsValue text, List<JsValue> results, JsValue replacement)
    {
        if (results.Count == 0) return text;
        uint inputLen = rt.StrLen(text);
        uint from = 0;
        StrBuf b = StrBuf.New();
        var captures = new List<JsValue>();

        for (int r = 0; r < results.Count; r++)
        {
            JsValue m = results[r];
            if (!rt.LengthOf(m, out ulong n)) return JsValue.Empty;
            JsValue m0 = rt.Get(m, JsKey.Index(0));
            if (m0.IsEmpty) return JsValue.Empty;
            JsValue matched = rt.ToString(m0);
            if (matched.IsEmpty) return JsValue.Empty;
            JsValue idxVal = rt.Get(m, Sym.INDEX);
            if (idxVal.IsEmpty) return JsValue.Empty;
            if (!rt.ToInteger(idxVal, out double index)) return JsValue.Empty;
            uint pos = index <= 0.0 ? 0u : (index >= inputLen ? inputLen : (uint)index);

            captures.Clear();
            captures.Add(matched);
            if (n > 1_048_576UL) return rt.RangeErrorVal("Too many captures");
            for (ulong i = 1; i < n; i++)
            {
                JsValue item = rt.Get(m, JsKey.Index((uint)i));
                if (item.IsEmpty) return JsValue.Empty;
                if (item.IsUndefined)
                {
                    captures.Add(JsValue.Undefined);
                }
                else
                {
                    JsValue s = rt.ToString(item);
                    if (s.IsEmpty) return JsValue.Empty;
                    captures.Add(s);
                }
            }
            JsValue groups = rt.Get(m, Sym.GROUPS);
            if (groups.IsEmpty) return JsValue.Empty;

            if (pos < from)
            {
                StrBuf discard = StrBuf.New();
                if (!Substitute(rt, ref discard, replacement, text, pos, CollectionsMarshal.AsSpan(captures), groups))
                    return JsValue.Empty;
            }
            else
            {
                Chars input = rt.CharsOf(text);
                b.PushChars(rt, input, from, pos);
                if (!Substitute(rt, ref b, replacement, text, pos, CollectionsMarshal.AsSpan(captures), groups))
                    return JsValue.Empty;
                from = pos + rt.StrLen(matched);
            }
        }
        if (from < inputLen)
            b.PushChars(rt, rt.CharsOf(text), from, inputLen);
        return FinishStrBuf(rt, b);
    }

    private static JsValue FinishStrBuf(JsRuntime rt, StrBuf b)
    {
        if ((uint)b.Len > MAX_STRING) return rt.RangeErrorVal("Invalid string length");
        return rt.Build(b);
    }

    private static bool Substitute(JsRuntime rt, ref StrBuf b, JsValue replacement, JsValue text, uint pos, ReadOnlySpan<JsValue> captures, JsValue named)
    {
        if (rt.IsCallable(replacement))
        {
            int argCount = captures.Length + 2 + (named.IsUndefined ? 0 : 1);
            JsValue[] args = new JsValue[argCount];
            captures.CopyTo(args);
            args[captures.Length] = JsValue.UInt(pos);
            args[captures.Length + 1] = text;
            if (!named.IsUndefined) args[captures.Length + 2] = named;

            JsValue result = rt.Call(replacement, JsValue.Undefined, args);
            if (result.IsEmpty) return false;
            JsValue s = rt.ToString(result);
            if (s.IsEmpty) return false;
            b.PushValue(rt, s);
            if ((uint)b.Len > MAX_STRING) return rt.RangeError("Invalid string length");
            return true;
        }

        JsValue groups = JsValue.Undefined;
        if (!named.IsUndefined)
        {
            groups = rt.ToObject(named);
            if (groups.IsEmpty) return false;
        }

        Chars input = rt.CharsOf(text);
        Chars sub = rt.CharsOf(replacement);
        bool noClose = false;
        uint i = 0;
        while (i < sub.Len)
        {
            if ((uint)b.Len > MAX_STRING) return rt.RangeError("Invalid string length");
            uint c = rt.UnitAt(sub, i);
            i++;
            if (c != '$' || i == sub.Len)
            {
                b.PushUnit(c);
                continue;
            }
            uint d = rt.UnitAt(sub, i);
            if (d == '$')
            {
                b.PushUnit('$');
            }
            else if (d == '&')
            {
                b.PushValue(rt, captures[0]);
            }
            else if (d == '`')
            {
                b.PushChars(rt, input, 0, pos);
            }
            else if (d == '\'')
            {
                uint end = pos + rt.StrLen(captures[0]);
                if (end < input.Len) b.PushChars(rt, input, end, input.Len);
            }
            else if (d >= '0' && d <= '9')
            {
                uint k = d - '0';
                if (i + 1 < sub.Len)
                {
                    uint e = rt.UnitAt(sub, i + 1);
                    if (e >= '0' && e <= '9' && k * 10 + (e - '0') < (uint)captures.Length)
                    {
                        uint two = k * 10 + (e - '0');
                        if (two != 0)
                        {
                            k = two;
                            i++;
                        }
                    }
                }
                if (k == 0 || k >= (uint)captures.Length)
                {
                    b.PushUnit('$');
                    continue;
                }
                if (!captures[(int)k].IsUndefined) b.PushValue(rt, captures[(int)k]);
            }
            else if (d == '<' && !noClose && !groups.IsUndefined)
            {
                uint j = i + 1;
                while (j < sub.Len && rt.UnitAt(sub, j) != '>') j++;
                if (j == sub.Len)
                {
                    noClose = true;
                    b.PushUnit('$');
                    continue;
                }
                JsValue name = rt.Substring(replacement, i + 1, j);
                JsValue item = rt.Get(groups, rt.KeyOf(name));
                if (item.IsEmpty) return false;
                if (!item.IsUndefined)
                {
                    JsValue s = rt.ToString(item);
                    if (s.IsEmpty) return false;
                    b.PushValue(rt, s);
                }
                // Re-fetch Chars after potential getter execution
                input = rt.CharsOf(text);
                sub = rt.CharsOf(replacement);
                i = j;
            }
            else
            {
                b.PushUnit('$');
                continue;
            }
            i++;
        }
        return true;
    }
}
