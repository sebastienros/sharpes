using System.Numerics;
using System.Reflection;
using SharpES.Ast;
using Xunit;
using static SharpES.Constants;

namespace SharpES.Tests;

public class CoreMemoryTests
{
    // -------------------------------------------------------------------------
    // 1. JsValue NaN-boxing
    // -------------------------------------------------------------------------

    [Fact]
    public void JsValue_NanBoxing_AllTypesAndEdgeCases()
    {
        // Int32
        JsValue zero = JsValue.Int(0);
        JsValue minInt = JsValue.Int(int.MinValue);
        JsValue maxInt = JsValue.Int(int.MaxValue);
        Assert.True(zero.IsInt && zero.IsNumber && !zero.IsDouble);
        Assert.Equal(0, zero.AsInt);
        Assert.Equal(0.0, zero.AsNum);
        Assert.Equal(int.MinValue, minInt.AsInt);
        Assert.Equal(int.MaxValue, maxInt.AsInt);

        // -0.0 stays a double, +0.0 becomes int32
        JsValue posZero = JsValue.Num(0.0);
        JsValue negZero = JsValue.Num(-0.0);
        Assert.True(posZero.IsInt);
        Assert.True(negZero.IsDouble && negZero.IsNumber && !negZero.IsInt);
        Assert.Equal(0x8000_0000_0000_0000UL, negZero.Bits);

        // NaN canonicalization (negative NaN, signaling NaN payload)
        double weirdNaN = BitConverter.UInt64BitsToDouble(0xFFFF_DEAD_BEEF_1234UL);
        JsValue canon1 = JsValue.Num(weirdNaN);
        JsValue canon2 = JsValue.Double(weirdNaN);
        Assert.Equal(JsValue.NaN.Bits, canon1.Bits);
        Assert.Equal(JsValue.NaN.Bits, canon2.Bits);
        Assert.True(canon1.IsDouble && canon1.IsNumber);
        Assert.True(double.IsNaN(canon1.AsNum));

        // Regular doubles & UInt
        JsValue pi = JsValue.Num(3.14159);
        Assert.True(pi.IsDouble && pi.IsNumber);
        Assert.Equal(3.14159, pi.AsNum);
        Assert.True(JsValue.UInt(42).IsInt);
        Assert.True(JsValue.UInt(0x8000_0000UL).IsDouble);
        Assert.Equal((double)0x8000_0000UL, JsValue.UInt(0x8000_0000UL).AsNum);

        // Specials
        Assert.True(JsValue.Undefined.IsUndefined && JsValue.Undefined.IsNullish);
        Assert.True(JsValue.Null.IsNull && JsValue.Null.IsNullish);
        Assert.True(JsValue.True.IsBool && JsValue.False.IsBool);
        Assert.True(JsValue.Empty.IsEmpty);
        Assert.Equal(JsValue.True, JsValue.Bool(true));
        Assert.Equal(JsValue.False, JsValue.Bool(false));

        // Heap-tagged values
        Assert.True(JsValue.Object(10).IsObject && JsValue.Object(10).Ix == 10);
        Assert.True(JsValue.String(20).IsString && JsValue.String(20).Ix == 20);
        Assert.True(JsValue.Symbol(30).IsSymbol && JsValue.Symbol(30).Ix == 30);
        Assert.True(JsValue.BigInt(40).IsBigInt && JsValue.BigInt(40).Ix == 40);
        Assert.True(JsValue.Cell(50).IsCell && JsValue.Cell(50).Ix == 50);

        // Raw 48-bit payload
        JsValue raw = JsValue.Raw(0xFFFF_1234_5678_9ABCUL);
        Assert.Equal(0x0000_1234_5678_9ABCUL, raw.Bits);
    }

    // -------------------------------------------------------------------------
    // 2. InitAtoms exact cell layout verification
    // -------------------------------------------------------------------------

    [Fact]
    public void InitAtoms_ExactCellLayoutMatchesEverySymConstant()
    {
        var rt = new JsRuntime();

        // Cell 2 = EMPTY_STRING
        Assert.Equal(2u, JsValue.EmptyString.Ix);
        Assert.Equal(0u, rt.StrLen(JsValue.EmptyString));
        Assert.Equal("", rt.ToUtf8(JsValue.EmptyString));

        // Cells 4..514 = 256 1-char Latin-1 strings
        for (uint i = 0; i < 256; i++)
        {
            JsValue ch = rt.StrUnit(i);
            Assert.Equal(CHAR_CELLS + i * 2, ch.Ix);
            Assert.Equal(1u, rt.StrLen(ch));
            Chars c = rt.CharsOf(ch);
            Assert.Equal(i, rt.UnitAt(c, 0));
        }

        // Cells 516..746 = 116 Sym.NAMES
        Assert.Equal(116, Sym.NAMES.Length);
        for (int i = 0; i < Sym.NAMES.Length; i++)
        {
            uint expectedCell = Sym.FIRST_NAME + (uint)i * 2;
            JsKey expectedKey = new(JsValue.STRING_BITS | expectedCell);
            JsKey resolved = rt.Key(Sym.NAMES[i]);
            Assert.Equal(expectedKey.Bits, resolved.Bits);
            Assert.Equal(Sym.NAMES[i], rt.ToUtf8(new JsValue(resolved.Bits)));
            Assert.True((rt.Word(expectedCell) & HF_ATOM) != 0);
        }

        // Verify every public static JsKey field on Sym matches rt.Key / well-known symbol cell
        FieldInfo[] fields = typeof(Sym).GetFields(BindingFlags.Public | BindingFlags.Static);
        int verifiedNames = 0;
        int verifiedSymbols = 0;
        foreach (FieldInfo f in fields)
        {
            if (f.FieldType != typeof(JsKey)) continue;
            var k = (JsKey)f.GetValue(null)!;
            if (k.IsString)
            {
                int idx = (int)((k.Ix - Sym.FIRST_NAME) / 2);
                Assert.InRange(idx, 0, Sym.NAMES.Length - 1);
                Assert.Equal(k.Bits, rt.Key(Sym.NAMES[idx]).Bits);
                verifiedNames++;
            }
            else if (k.IsSymbol)
            {
                int idx = (int)((k.Ix - Sym.FIRST_SYMBOL) / 2);
                Assert.InRange(idx, 0, Sym.SYMBOLS.Length - 1);
                Assert.Equal(KIND_SYMBOL, rt.KindOf(k.Ix));
                JsValue desc = rt.Val(k.Ix + 1);
                Assert.Equal("Symbol." + Sym.SYMBOLS[idx], rt.ToUtf8(desc));
                verifiedSymbols++;
            }
        }
        Assert.Equal(116, verifiedNames);
        Assert.Equal(15, verifiedSymbols);
    }

    // -------------------------------------------------------------------------
    // 3. Heap, Free Lists, Free Runs, GC, Text Compaction, Ephemerons & Roots
    // -------------------------------------------------------------------------

    [Fact]
    public void Heap_AllocRetireFreeListsAndFreeRuns()
    {
        var rt = new JsRuntime();

        // Retire a small 6-word cell and re-allocate it from small free-list[3]
        uint c1 = rt.Alloc(6);
        uint c2 = rt.Alloc(6);
        rt.Retire(c1, c1 + 6);
        Assert.Equal(c1, rt.FreeLists[3]);

        // Exhaust bump pointer so AllocSlow pulls from FreeLists[3]
        rt.Retire(rt.Bump, rt.BumpEnd);
        rt.Bump = 0;
        rt.BumpEnd = 0;
        uint reused = rt.Alloc(6);
        Assert.Equal(c1, reused);

        // Retire a large run (120 words >= 66) and allocate from Runs
        uint big = rt.Alloc(120);
        rt.Retire(rt.Bump, rt.BumpEnd);
        rt.Bump = 0;
        rt.BumpEnd = 0;
        rt.Retire(big, big + 120);
        Assert.True(rt.Runs.Count > 0);
        uint fromRun = rt.Alloc(10);
        Assert.Equal(big, fromRun);
        Assert.Equal(big + 10, rt.Bump);
        Assert.Equal(big + 120, rt.BumpEnd);
        _ = c2;
    }

    [Fact]
    public void Gc_MarkSweep_RootsAndCrossHeapOwnership()
    {
        var rt1 = new JsRuntime();
        var rt2 = new JsRuntime();

        JsValue obj = rt1.NewObject();
        JsValue arr = rt1.NewArray([JsValue.Int(10), JsValue.Int(20)]);
        JsKey k = rt1.Key("arr");
        rt1.Define(obj, k, arr);
        Root r = rt1.Root(obj);

        // Allocate lots of unrooted garbage
        for (int i = 0; i < 2000; i++)
        {
            JsValue tmp = rt1.NewObject();
            rt1.Define(tmp, k, JsValue.Int(i));
        }

        ulong beforeGc = rt1.GcCount;
        rt1.Collect();
        Assert.Equal(beforeGc + 1, rt1.GcCount);

        // Rooted object and its array survive intact
        Assert.Equal(arr, rt1.Get(obj, k));
        Assert.Equal(JsValue.Int(10), rt1.Get(arr, JsKey.Index(0)));
        Assert.Equal(JsValue.Int(20), rt1.Get(arr, JsKey.Index(1)));

        // Cross-heap root isolation
        Assert.True(rt1.Owns(r));
        Assert.False(rt2.Owns(r));
        Assert.Equal(JsValue.Undefined, rt2.Rooted(r));
        rt2.Unroot(r); // no-op on rt2
        Assert.Equal(obj, rt1.Rooted(r));

        rt1.Unroot(r);
        Assert.Equal(JsValue.Undefined, rt1.Rooted(r));
        rt1.Collect();
    }

    [Fact]
    public void Gc_TextCompaction_PreservesLiveAndOverlappingSubstrings()
    {
        var rt = new JsRuntime();

        // Create dead strings before live strings
        for (int i = 0; i < 200; i++)
            _ = rt.Str("dead_latin_string_" + i);
        for (int i = 0; i < 200; i++)
            _ = rt.Str("dead_wide_\u2603_" + i);

        JsValue liveLatin = rt.Str("hello_world_compaction");
        JsValue subLatin = rt.Substring(liveLatin, 6, 11); // "world" overlapping
        JsValue liveWide = rt.Str("alpha_\u03B1\u03B2\u03B3_omega");
        JsValue subWide = rt.Substring(liveWide, 6, 9); // "αβγ" overlapping

        Root r1 = rt.Root(liveLatin);
        Root r2 = rt.Root(subLatin);
        Root r3 = rt.Root(liveWide);
        Root r4 = rt.Root(subWide);

        int latinBefore = rt.Latin.Count;
        int wideBefore = rt.Wide.Count;

        rt.Collect();
        // Force compaction even below 1 MiB threshold
        rt.Collect();
        // Mark & populate LiveChars/LiveWide by running a collect then CompactText
        // Wait: CompactText uses LiveChars/LiveWide collected during Sweep!
        rt.CompactText();

        Assert.True(rt.Latin.Count < latinBefore);
        Assert.True(rt.Wide.Count < wideBefore);
        Assert.Equal("hello_world_compaction", rt.ToUtf8(liveLatin));
        Assert.Equal("world", rt.ToUtf8(subLatin));
        Assert.Equal("alpha_\u03B1\u03B2\u03B3_omega", rt.ToUtf8(liveWide));
        Assert.Equal("\u03B1\u03B2\u03B3", rt.ToUtf8(subWide));

        // Verify cached hash survived compaction
        uint h1 = rt.StrHash(liveLatin);
        Assert.NotEqual(0u, h1);

        rt.Unroot(r1);
        rt.Unroot(r2);
        rt.Unroot(r3);
        rt.Unroot(r4);
    }

    [Fact]
    public void Gc_Ephemerons_WeakRefAndWeakMap()
    {
        var rt = new JsRuntime();

        // WeakRef: alive target survives, dead target gets cleared
        JsValue aliveTarget = rt.NewObject();
        JsValue deadTarget = rt.NewObject();
        JsValue wrAlive = rt.NewObjectWith(rt.Proto(P_WEAK_REF), CLASS_WEAK_REF, 1);
        JsValue wrDead = rt.NewObjectWith(rt.Proto(P_WEAK_REF), CLASS_WEAK_REF, 1);
        rt.SetHidden(wrAlive, 0, aliveTarget);
        rt.SetHidden(wrDead, 0, deadTarget);

        // WeakMap: entry with live key keeps value alive; entry with dead key becomes tombstone
        JsValue wm = rt.NewObjectWith(rt.Proto(P_WEAK_MAP), CLASS_WEAK_MAP, 1);
        uint table = rt.NewList(4);
        JsValue liveVal = rt.Str("kept_by_ephemeron");
        JsValue deadVal = rt.Str("collected_with_dead_key");
        rt.ListSet(table, 0, aliveTarget);
        rt.ListSet(table, 1, liveVal);
        rt.ListSet(table, 2, deadTarget);
        rt.ListSet(table, 3, deadVal);
        rt.SetHidden(wm, 0, JsValue.Cell(table));

        Root rTarget = rt.Root(aliveTarget);
        Root rWrAlive = rt.Root(wrAlive);
        Root rWrDead = rt.Root(wrDead);
        Root rWm = rt.Root(wm);

        rt.Collect();

        Assert.Equal(aliveTarget, rt.Hidden(wrAlive, 0));
        Assert.Equal(JsValue.Undefined, rt.Hidden(wrDead, 0));

        // Live entry survived and its value is still valid
        Assert.Equal(aliveTarget, rt.ListGet(table, 0));
        Assert.Equal("kept_by_ephemeron", rt.ToUtf8(rt.ListGet(table, 1)));
        // Dead entry tombstoned (key = Null, val = Empty)
        Assert.Equal(JsValue.Null, rt.ListGet(table, 2));
        Assert.Equal(JsValue.Empty, rt.ListGet(table, 3));

        rt.Unroot(rTarget);
        rt.Unroot(rWrAlive);
        rt.Unroot(rWrDead);
        rt.Unroot(rWm);
    }

    // -------------------------------------------------------------------------
    // 4. Shapes: Transitions, Forking, Hash Index, Dictionary, Renew, Squeeze, Watch
    // -------------------------------------------------------------------------

    [Fact]
    public void Shapes_TransitionsForkingHashIndexAndDict()
    {
        var rt = new JsRuntime();

        JsValue a = rt.NewObject();
        JsValue b = rt.NewObject();
        JsKey kx = rt.Key("x");
        JsKey ky = rt.Key("y");
        JsKey kz = rt.Key("z");

        // Same transition sequence shares exact same shape
        rt.Define(a, kx, JsValue.Int(1));
        rt.Define(a, ky, JsValue.Int(2));
        rt.Define(b, kx, JsValue.Int(10));
        rt.Define(b, ky, JsValue.Int(20));
        Assert.Equal(rt.ShapeOf(a.Ix), rt.ShapeOf(b.Ix));
        Assert.Equal(0, rt.Shapes[(int)rt.ShapeOf(a.Ix)].Flags & SF_DICT);

        // Forking from (x, y) to (x, y, z) vs (x, y, w) produces distinct shapes with separate PropTables
        JsKey kw = rt.Key("w");
        rt.Define(a, kz, JsValue.Int(3));
        rt.Define(b, kw, JsValue.Int(4));
        Assert.NotEqual(rt.ShapeOf(a.Ix), rt.ShapeOf(b.Ix));
        Assert.NotEqual(rt.Shapes[(int)rt.ShapeOf(a.Ix)].Table, rt.Shapes[(int)rt.ShapeOf(b.Ix)].Table);
        Assert.Equal(JsValue.Int(3), rt.Get(a, kz));
        Assert.Equal(JsValue.Undefined, rt.Get(a, kw));
        Assert.Equal(JsValue.Int(4), rt.Get(b, kw));
        Assert.Equal(JsValue.Undefined, rt.Get(b, kz));

        // > 8 properties triggers open-addressing hash index on PropTable
        JsValue many = rt.NewObject();
        for (int i = 0; i < 20; i++)
            rt.Define(many, rt.Key("p" + i), JsValue.Int(i));
        uint manyShape = rt.ShapeOf(many.Ix);
        Assert.True(rt.Tables[(int)rt.Shapes[(int)manyShape].Table].Index.Count >= 32);
        for (int i = 0; i < 20; i++)
            Assert.Equal(JsValue.Int(i), rt.Get(many, rt.Key("p" + i)));

        // > 512 properties converts to SF_DICT
        JsValue big = rt.NewObject();
        for (int i = 0; i < 520; i++)
            rt.Define(big, rt.Key("k" + i), JsValue.Int(i));
        Assert.True((rt.Shapes[(int)rt.ShapeOf(big.Ix)].Flags & SF_DICT) != 0);
        Assert.Equal(JsValue.Int(519), rt.Get(big, rt.Key("k519")));

        // Delete converts to dictionary and triggers Squeeze when >32 props & live*2 < props.Count
        JsValue dict = rt.NewObject();
        for (int i = 0; i < 40; i++)
            rt.Define(dict, rt.Key("d" + i), JsValue.Int(i));
        for (int i = 0; i < 30; i++)
        {
            Assert.True(rt.Delete(dict, rt.Key("d" + i), out bool delOk) && delOk);
        }
        // Adding one more triggers Squeeze
        rt.Define(dict, rt.Key("afterSqueeze"), JsValue.Int(999));
        uint dShape = rt.ShapeOf(dict.Ix);
        Assert.Equal(11u, rt.Shapes[(int)dShape].Count);
        Assert.Equal(JsValue.Int(999), rt.Get(dict, rt.Key("afterSqueeze")));
        for (int i = 30; i < 40; i++)
            Assert.Equal(JsValue.Int(i), rt.Get(dict, rt.Key("d" + i)));
    }

    [Fact]
    public void Shapes_WatchedEpochInvalidationAndDictRenew()
    {
        var rt = new JsRuntime();

        JsValue proto = rt.NewObject();
        rt.Heap[(int)proto.Ix] |= HF_WATCHED;
        uint epochBefore = rt.Epoch;
        rt.Define(proto, rt.Key("foo"), JsValue.Int(1));
        Assert.Equal(epochBefore + 1, rt.Epoch);
        Assert.Equal(0UL, rt.Heap[(int)proto.Ix] & HF_WATCHED);

        // Dictionary SF_CACHED / SF_CACHED_MISS renews shape number
        JsValue obj = rt.NewObject();
        JsKey k1 = rt.Key("a");
        JsKey k2 = rt.Key("b");
        rt.Define(obj, k1, JsValue.Int(1));
        rt.MakeDict(obj.Ix);
        uint s1 = rt.ShapeOf(obj.Ix);
        rt.Shapes[(int)s1].Flags |= SF_CACHED_MISS;
        rt.Define(obj, k2, JsValue.Int(2));
        uint s2 = rt.ShapeOf(obj.Ix);
        Assert.NotEqual(s1, s2);
        Assert.Equal(0, rt.Shapes[(int)s2].Flags & SF_CACHED_MISS);

        // Renew on remove when SF_CACHED
        rt.Shapes[(int)s2].Flags |= SF_CACHED;
        Assert.True(rt.Delete(obj, k1, out bool ok) && ok);
        uint s3 = rt.ShapeOf(obj.Ix);
        Assert.NotEqual(s2, s3);
    }

    // -------------------------------------------------------------------------
    // 5. Objects: Inline/Overflow Slots, Arrays, Internal Methods, Accessors
    // -------------------------------------------------------------------------

    [Fact]
    public void Objects_InternalMethods_ArraysAndPrototypeChain()
    {
        var rt = new JsRuntime();

        // Prototype inheritance & SetProtoOf cycle rejection
        JsValue parent = rt.NewObject();
        JsValue child = rt.NewObjectWith(parent, CLASS_OBJECT, 0);
        JsKey kp = rt.Key("inherited");
        rt.Define(parent, kp, JsValue.Int(77));
        Assert.Equal(JsValue.Int(77), rt.Get(child, kp));
        Assert.True(rt.Has(child, kp, out bool has) && has);
        Assert.True(rt.GetOwn(child.Ix, kp, out Desc? ownDesc) && !ownDesc.HasValue);

        // Cycle rejected by SetProtoOf
        Assert.True(rt.SetProtoOf(parent.Ix, child, out bool cycleOk));
        Assert.False(cycleOk);

        // PreventExtensions
        Assert.True(rt.IsExtensible(child.Ix, out bool ext1) && ext1);
        Assert.True(rt.PreventExtensions(child.Ix, out bool prevOk) && prevOk);
        Assert.True(rt.IsExtensible(child.Ix, out bool ext2) && !ext2);
        Assert.True(rt.TrySet(child, rt.Key("blocked"), JsValue.Int(1), out bool setOk) && !setOk);

        // Dense array growth, truncation, sparse index, and OwnKeys order
        JsValue arr = rt.NewArray([]);
        for (int i = 0; i < 500; i++)
            rt.ArrayPush(arr, JsValue.Int(i));
        Assert.True(rt.IsDense(arr));
        Assert.Equal(500u, rt.ArrayLen(arr.Ix));
        Assert.Equal(JsValue.Int(499), rt.Get(arr, JsKey.Index(499)));

        // Truncate shrinks length and clears elements
        Assert.True(rt.SetLength(arr.Ix, 10));
        Assert.Equal(10u, rt.ArrayLen(arr.Ix));
        Assert.Equal(JsValue.Undefined, rt.Get(arr, JsKey.Index(10)));
        Assert.Equal(JsValue.Int(9), rt.Get(arr, JsKey.Index(9)));

        // Sparse index far away stores in dictionary properties without huge list allocation
        Assert.True(rt.Set(arr, JsKey.Index(10_000_000), JsValue.Int(42)));
        Assert.Equal(10_000_001u, rt.ArrayLen(arr.Ix));
        Assert.Equal(JsValue.Int(42), rt.Get(arr, JsKey.Index(10_000_000)));

        // OwnKeys order: ascending indexes, then strings ("length", custom), then symbols
        JsValue sym = rt.NewSymbol(rt.Str("s"));
        rt.Define(arr, rt.Key("z"), JsValue.Int(1));
        rt.Define(arr, rt.Key("a"), JsValue.Int(2));
        rt.Define(arr, new JsKey(sym.Bits), JsValue.Int(3));
        Assert.True(rt.OwnKeys(arr.Ix, out ArenaVec<JsKey> keys));
        // 0..9 (10), 10000000 (1), length (1), z (1), a (1), sym (1) => 15 keys
        Assert.Equal(15, keys.Count);
        Assert.Equal(JsKey.Index(0), keys[0]);
        Assert.Equal(JsKey.Index(9), keys[9]);
        Assert.Equal(JsKey.Index(10_000_000), keys[10]);
        Assert.Equal(Sym.LENGTH, keys[11]);
        Assert.Equal(rt.Key("z"), keys[12]);
        Assert.Equal(rt.Key("a"), keys[13]);
        Assert.Equal(new JsKey(sym.Bits), keys[14]);

        // Non-configurable element stops TruncateArray
        Assert.True(rt.DefineOwn(arr.Ix, JsKey.Index(5), Desc.Data(JsValue.Int(55), ENUMERABLE), out bool defOk) && defOk);
        Assert.False(rt.SetLength(arr.Ix, 2));
        Assert.Equal(6u, rt.ArrayLen(arr.Ix));
        Assert.Equal(JsValue.Int(55), rt.Get(arr, JsKey.Index(5)));
    }

    [Fact]
    public void Objects_NativeModule_GettersSettersAndCtor()
    {
        var rt = new JsRuntime();
        JsKey kVal = rt.Key("_v");

        uint mod = rt.AddMod(new NativeMod((r, id, baseReg, argc) =>
        {
            var a = new JsArgs(baseReg, argc);
            JsValue self = r.This(a);
            if (id == 0)
            {
                JsValue p = r.ProtoFromNewTarget(P_OBJECT);
                if (p.IsEmpty) return false;
                JsValue o = r.NewObjectWith(p, CLASS_OBJECT, 0);
                r.Define(o, kVal, r.Arg(a, 0));
                r.Ret = o;
                return true;
            }
            if (id == 1)
            {
                JsValue v = r.Get(self, kVal);
                if (v.IsEmpty) return false;
                r.Ret = v;
                return true;
            }
            if (id == 2)
            {
                if (!r.Set(self, kVal, r.Arg(a, 0))) return false;
                r.Ret = JsValue.Undefined;
                return true;
            }
            return r.TypeError("unknown");
        }));

        JsValue proto = rt.NewObject();
        rt.Install(proto, mod, [
            new Def("val", 1, kind: DefKind.Getter),
            new Def("val", 2, kind: DefKind.Setter)
        ]);
        rt.SetTag(proto, "Box");
        JsValue ctor = rt.NewCtor(mod, 0, "Box", 1, proto);

        JsValue box = rt.Construct(ctor, [JsValue.Int(123)]);
        Assert.False(box.IsEmpty);
        Assert.Equal(JsValue.Int(123), rt.GetStr(box, "val"));
        Assert.True(rt.SetStr(box, "val", JsValue.Int(456)));
        Assert.Equal(JsValue.Int(456), rt.GetStr(box, "val"));
        Assert.Equal("Box", rt.ToUtf8(rt.Get(box, Sym.AT_TO_STRING_TAG)));

        // instanceof works via OrdinaryInstance
        Assert.Equal(JsValue.True, rt.InstanceOf(box, ctor));
        Assert.Equal(JsValue.False, rt.InstanceOf(rt.NewObject(), ctor));
    }

    // -------------------------------------------------------------------------
    // 6. Strings, Ropes, In-Place Append, Substrings, WTF-8, Interning
    // -------------------------------------------------------------------------

    [Fact]
    public void Strings_LatinWideRopesInPlaceAppendAndAtomSweep()
    {
        var rt = new JsRuntime();

        // In-place append fast path for Latin-1 (`s += suffix` where `s` sits at the tail of Latin)
        JsValue suffix = rt.Str("def");
        JsValue s = rt.Str("abc");
        uint off0 = rt.CharsOf(s).Off;
        JsValue s2 = rt.Concat(s, suffix);
        Assert.Equal(off0, rt.CharsOf(s2).Off); // appended in place!
        Assert.Equal("abcdef", rt.ToUtf8(s2));
        JsValue s3 = rt.Concat(s2, suffix);
        Assert.Equal(off0, rt.CharsOf(s3).Off); // still appended in place!
        Assert.Equal("abcdefdef", rt.ToUtf8(s3));

        // Ropes: concatenating two strings whose sum > 256 creates a rope
        JsValue chunk = rt.Str(new string('a', 200));
        JsValue chunk2 = rt.Str(new string('b', 200));
        JsValue rope = rt.Concat(chunk, chunk2);
        Assert.True((rt.Word(rope.Ix) & HF_ROPE) != 0);
        Assert.Equal(400u, rt.StrLen(rope));

        // Reading flattens the rope lazily
        Chars flat = rt.CharsOf(rope);
        Assert.Equal(0UL, rt.Word(rope.Ix) & HF_ROPE);
        Assert.Equal(400u, flat.Len);
        Assert.Equal(new string('a', 200) + new string('b', 200), rt.ToUtf8(rope));

        // Wide UTF-16 & surrogate pairs
        JsValue emoji = rt.Concat(rt.Str("abc\U0001F310"), rt.Str("\U0001F415"));
        Assert.Equal("abc\U0001F310\U0001F415", rt.ToUtf8(emoji));
        Assert.Equal(7u, rt.StrLen(emoji)); // 3 + 2 + 2 UTF-16 code units

        // Lone surrogate WTF-8 round-trip vs ToUtf8 U+FFFD replacement
        JsValue lone = rt.StrUtf16([0x0041, 0xD800, 0x0042]);
        Assert.Equal("A\uFFFDB", rt.ToUtf8(lone));
        byte[] wtf8 = rt.ToWtf8(lone);
        JsValue roundTripped = rt.StrWtf8(wtf8);
        Assert.True(rt.StrEq(lone, roundTripped));

        // StrBuf widens cleanly
        StrBuf sb = StrBuf.New();
        sb.PushAscii("hi ");
        sb.PushCodePoint(0x1F600);
        JsValue built = rt.Build(sb);
        Assert.Equal("hi \U0001F600", rt.ToUtf8(built));

        // Atom interning & GC sweeping of unreachable atoms
        JsKey tempKey = rt.Key("ephemeral_unique_atom_key_xyz");
        Assert.True(rt.FindKey("ephemeral_unique_atom_key_xyz"u8, out JsKey found) && found == tempKey);
        rt.Collect();
        Assert.False(rt.FindKey("ephemeral_unique_atom_key_xyz"u8, out _));
    }

    // -------------------------------------------------------------------------
    // 7. Conversions, Comparisons, Operators, and BigInt
    // -------------------------------------------------------------------------

    [Fact]
    public void Conversions_NumberStringBooleanKeyAndEquality()
    {
        var rt = new JsRuntime();

        // Truthy
        Assert.False(rt.Truthy(JsValue.Undefined));
        Assert.False(rt.Truthy(JsValue.Null));
        Assert.False(rt.Truthy(JsValue.False));
        Assert.False(rt.Truthy(JsValue.Int(0)));
        Assert.False(rt.Truthy(JsValue.Num(-0.0)));
        Assert.False(rt.Truthy(JsValue.NaN));
        Assert.False(rt.Truthy(JsValue.EmptyString));
        Assert.False(rt.Truthy(rt.StoreBig(BigInteger.Zero)));
        Assert.True(rt.Truthy(JsValue.True));
        Assert.True(rt.Truthy(JsValue.Int(1)));
        Assert.True(rt.Truthy(rt.Str("0")));
        Assert.True(rt.Truthy(rt.NewObject()));
        Assert.True(rt.Truthy(rt.StoreBig(BigInteger.One)));

        // NumberToString ECMAScript edge cases
        Assert.Equal("0", rt.ToUtf8(rt.NumberToString(JsValue.Num(-0.0))));
        Assert.Equal("NaN", rt.ToUtf8(rt.NumberToString(JsValue.NaN)));
        Assert.Equal("Infinity", rt.ToUtf8(rt.NumberToString(JsValue.Double(double.PositiveInfinity))));
        Assert.Equal("-Infinity", rt.ToUtf8(rt.NumberToString(JsValue.Double(double.NegativeInfinity))));
        Assert.Equal("0.000001", rt.ToUtf8(rt.NumberToString(JsValue.Double(1e-6))));
        Assert.Equal("1e-7", rt.ToUtf8(rt.NumberToString(JsValue.Double(1e-7))));
        Assert.Equal("100000000000000000000", rt.ToUtf8(rt.NumberToString(JsValue.Double(1e20))));
        Assert.Equal("1e+21", rt.ToUtf8(rt.NumberToString(JsValue.Double(1e21))));
        Assert.Equal("-42", rt.ToUtf8(rt.NumberToString(JsValue.Int(-42))));

        // StringToNumber ECMAScript edge cases
        Assert.Equal(0.0, rt.StringToNumber(rt.Str("   \t\n\uFEFF  ")));
        Assert.Equal(255.0, rt.StringToNumber(rt.Str(" 0xff ")));
        Assert.Equal(10.0, rt.StringToNumber(rt.Str("0b1010")));
        Assert.Equal(63.0, rt.StringToNumber(rt.Str("0o77")));
        Assert.Equal(double.PositiveInfinity, rt.StringToNumber(rt.Str("+Infinity")));
        Assert.Equal(double.NegativeInfinity, rt.StringToNumber(rt.Str("-Infinity")));
        Assert.True(double.IsNaN(rt.StringToNumber(rt.Str("12px"))));

        // ToInt32 / ToUInt32 / ToLength / ToIndex
        Assert.True(rt.ToInt32(JsValue.Double(4294967296.0 + 5.0), out int i32) && i32 == 5);
        Assert.True(rt.ToUInt32(JsValue.Int(-1), out uint u32) && u32 == 0xFFFF_FFFFu);
        Assert.True(rt.ToLength(JsValue.Double(-10.0), out ulong len0) && len0 == 0);
        Assert.True(rt.ToLength(JsValue.Double(1e30), out ulong lenMax) && lenMax == 9007199254740991UL);
        Assert.False(rt.ToIndex(JsValue.Int(-1), out _));
        Assert.True(rt.HasException);
        rt.ClearException();

        // StrictEq, SameValue, SameValueZero, LooseEq
        Assert.False(rt.StrictEq(JsValue.NaN, JsValue.NaN));
        Assert.True(rt.SameValue(JsValue.NaN, JsValue.NaN));
        Assert.True(rt.SameValueZero(JsValue.NaN, JsValue.NaN));
        Assert.True(rt.StrictEq(JsValue.Int(0), JsValue.Num(-0.0)));
        Assert.False(rt.SameValue(JsValue.Int(0), JsValue.Num(-0.0)));
        Assert.True(rt.SameValueZero(JsValue.Int(0), JsValue.Num(-0.0)));
        Assert.True(rt.LooseEq(JsValue.Null, JsValue.Undefined, out bool eqNU) && eqNU);
        Assert.True(rt.LooseEq(JsValue.Int(42), rt.Str("42"), out bool eqNS) && eqNS);
        Assert.True(rt.LooseEq(JsValue.True, rt.Str("1"), out bool eqBS) && eqBS);
    }

    [Fact]
    public void Operators_NumericStringBigIntUnaryAndQuickPaths()
    {
        var rt = new JsRuntime();

        // Arithmetic & overflow to double
        Assert.Equal(JsValue.Int(5), rt.Binary((uint)BinaryOp.Add, JsValue.Int(2), JsValue.Int(3)));
        JsValue ov = rt.Binary((uint)BinaryOp.Add, JsValue.Int(int.MaxValue), JsValue.Int(1));
        Assert.True(ov.IsDouble && ov.AsNum == (double)int.MaxValue + 1.0);

        // Exponentiation edge case: 1 ** Infinity === NaN
        JsValue powNaN = rt.Binary((uint)BinaryOp.Exp, JsValue.Int(1), JsValue.Double(double.PositiveInfinity));
        Assert.Equal(JsValue.NaN, powNaN);
        Assert.Equal(JsValue.Int(8), rt.Binary((uint)BinaryOp.Exp, JsValue.Int(2), JsValue.Int(3)));

        // Bitwise & unsigned right shift
        Assert.Equal(JsValue.UInt(0x7FFF_FFFFu), rt.Binary((uint)BinaryOp.UShr, JsValue.Int(-1), JsValue.Int(1)));
        Assert.Equal(JsValue.Int(-1), rt.Binary((uint)BinaryOp.Shr, JsValue.Int(-1), JsValue.Int(1)));

        // String addition & comparison
        JsValue cat = rt.Binary((uint)BinaryOp.Add, rt.Str("val="), JsValue.Int(42));
        Assert.Equal("val=42", rt.ToUtf8(cat));
        Assert.Equal(JsValue.True, rt.Binary((uint)BinaryOp.Lt, rt.Str("abc"), rt.Str("abd")));

        // Unary & QuickUnary / QuickEqual
        Assert.Equal(JsValue.Int(-7), rt.QuickUnary((uint)UnaryOp.Neg, JsValue.Int(7)));
        Assert.Equal(JsValue.Int(~5), rt.QuickUnary((uint)UnaryOp.BitNot, JsValue.Int(5)));
        Assert.Equal(JsValue.True, rt.QuickUnary((uint)UnaryOp.Not, JsValue.False));
        Assert.Equal(new JsValue(Sym.NUMBER.Bits), rt.Unary((uint)UnaryOp.Typeof, JsValue.Int(1)));
        Assert.Equal(new JsValue(Sym.OBJECT.Bits), rt.Unary((uint)UnaryOp.Typeof, JsValue.Null));
        Assert.Equal(JsValue.True, rt.QuickEqual((uint)BinaryOp.Eq, JsValue.Null, JsValue.Undefined));
        Assert.Equal(JsValue.False, rt.QuickEqual((uint)BinaryOp.StrictEq, JsValue.Null, JsValue.Undefined));

        // In operator
        JsValue o = rt.NewObject();
        rt.Define(o, rt.Key("present"), JsValue.Int(1));
        Assert.Equal(JsValue.True, rt.InOp(rt.Str("present"), o));
        Assert.Equal(JsValue.False, rt.InOp(rt.Str("absent"), o));

        // BigInt arithmetic & arena round-trip (multi-limb > 128 bits)
        BigInteger bigA = BigInteger.Pow(10, 40) + 7;
        BigInteger bigB = BigInteger.Pow(10, 40) - 3;
        JsValue vA = rt.StoreBig(bigA);
        JsValue vB = rt.StoreBig(bigB);
        Assert.Equal(bigA, rt.RuntimeBig(vA));
        Assert.Equal(bigB, rt.RuntimeBig(vB));

        JsValue sum = rt.Binary((uint)BinaryOp.Add, vA, vB);
        Assert.Equal(bigA + bigB, rt.RuntimeBig(sum));
        JsValue diff = rt.Binary((uint)BinaryOp.Sub, vB, vA);
        Assert.Equal(bigB - bigA, rt.RuntimeBig(diff));
        Assert.True(rt.BigIntNegative(diff));
        JsValue negA = rt.Unary((uint)UnaryOp.Neg, vA);
        Assert.Equal(-bigA, rt.RuntimeBig(negA));
        JsValue notZero = rt.Unary((uint)UnaryOp.BitNot, rt.StoreBig(BigInteger.Zero));
        Assert.Equal(BigInteger.MinusOne, rt.RuntimeBig(notZero));

        // Mixing BigInt and Number throws TypeError on arithmetic, works on relational & loose equality
        JsValue mixed = rt.Binary((uint)BinaryOp.Add, vA, JsValue.Int(1));
        Assert.True(mixed.IsEmpty && rt.HasException);
        rt.ClearException();

        Assert.Equal(JsValue.True, rt.Binary((uint)BinaryOp.Gt, vA, JsValue.Int(100)));
        Assert.True(rt.LooseEq(rt.StoreBig(42), JsValue.Int(42), out bool bigEqNum) && bigEqNum);
        Assert.True(rt.LooseEq(rt.StoreBig(42), rt.Str("42"), out bool bigEqStr) && bigEqStr);
    }

    [Fact]
    public void ToPrimitive_InvokesCustomSymbolToPrimitiveAndValueOf()
    {
        var rt = new JsRuntime();
        uint mod = rt.AddMod(new NativeMod((r, id, baseReg, argc) =>
        {
            var a = new JsArgs(baseReg, argc);
            if (id == 0)
            {
                // [Symbol.toPrimitive](hint)
                JsValue hint = r.Arg(a, 0);
                r.Ret = r.StrictEq(hint, new JsValue(Sym.NUMBER.Bits)) ? JsValue.Int(99) : r.Str("custom");
                return true;
            }
            if (id == 1)
            {
                // valueOf()
                r.Ret = JsValue.Int(12);
                return true;
            }
            return false;
        }));

        JsValue obj1 = rt.NewObject();
        rt.Define(obj1, Sym.AT_TO_PRIMITIVE, rt.NewNative(mod, 0, "[Symbol.toPrimitive]", 1));
        Assert.Equal(JsValue.Int(99), rt.ToPrimitive(obj1, Hint.Number));
        Assert.Equal("custom", rt.ToUtf8(rt.ToPrimitive(obj1, Hint.String)));
        Assert.True(rt.ToNumber(obj1, out double n1) && n1 == 99.0);

        JsValue obj2 = rt.NewObject();
        rt.Define(obj2, Sym.VALUE_OF, rt.NewNative(mod, 1, "valueOf", 0));
        Assert.Equal(JsValue.Int(12), rt.ToPrimitive(obj2, Hint.Number));
        Assert.Equal(JsValue.Int(15), rt.Binary((uint)BinaryOp.Add, obj2, JsValue.Int(3)));
    }

    [Fact]
    public void Gc_CollectYoung_PreservesOlderGenerationAndCollectsYoungGarbage()
    {
        var rt = new JsRuntime();

        // Allocate an "older" object NOT rooted anywhere — simulates a native holding it in a local var
        JsValue older = rt.NewObject();
        JsKey k = rt.Key("oldProp");
        rt.Define(older, k, JsValue.Int(777));

        // Simulate native entering a script with NoGc = 1
        rt.NoGc = 1;
        Entry before = rt.Enter();

        // Allocate young garbage and one rooted young object
        JsValue youngKept = rt.NewObject();
        rt.Define(youngKept, k, JsValue.Int(888));
        uint place = rt.Push(youngKept);
        for (int i = 0; i < 500; i++)
        {
            JsValue g = rt.NewObject();
            rt.Define(g, k, JsValue.Int(i));
        }

        rt.CollectYoung();

        // Both older (even though unrooted!) and rooted young survive
        Assert.Equal(JsValue.Int(777), rt.Get(older, k));
        Assert.Equal(JsValue.Int(888), rt.Get(rt.At(place), k));

        rt.Top = place;
        rt.Leave(before);
        rt.NoGc = 0;
    }

    [Fact]
    public void Gc_ArrayBufferFinalizer_ReleasesBufferSlotAndBytes()
    {
        var rt = new JsRuntime();

        JsValue bufObj = rt.NewObjectWith(rt.Proto(P_ARRAY_BUFFER), CLASS_ARRAY_BUFFER, 1);
        rt.Buffers.Add(new byte[4096]);
        rt.BufferBytes += 4096;
        rt.SetHidden(bufObj, 0, JsValue.Int(0));

        Assert.Equal(4096UL, rt.BufferBytes);
        rt.Collect();
        Assert.Equal(0UL, rt.BufferBytes);
        Assert.Equal(1, rt.FreeBuffers.Count);
        Assert.Equal(0u, rt.FreeBuffers[0]);
    }

    [Fact]
    public void Realms_NewRealmIsolatesIntrinsicsAndSharesCoreMods()
    {
        var rt = new JsRuntime();
        JsValue global0 = rt.Global();
        JsValue objProto0 = rt.Proto(P_OBJECT);

        Assert.True(rt.NewRealm(out uint r1));
        Assert.Equal(1u, r1);
        Assert.Equal(0u, rt.Realm); // caller stays in realm 0

        rt.Realm = r1;
        JsValue global1 = rt.Global();
        JsValue objProto1 = rt.Proto(P_OBJECT);
        Assert.NotEqual(global0, global1);
        Assert.NotEqual(objProto0, objProto1);
        rt.Realm = 0;
    }
}
