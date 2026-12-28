using System.Runtime.CompilerServices;
using static SharpES.Constants;

namespace SharpES.Builtins;

/// <summary>
/// Map, Set (with all 7 ES2025 Set methods), Map.groupBy, Object.groupBy,
/// WeakMap, WeakSet (ephemeron tables in KIND_LIST), WeakRef, and FinalizationRegistry.
/// Direct port of blood-browser lib_collections.blood, lib_table.blood, lib_sets.blood, lib_weak.blood.
/// </summary>
public static class CollectionsBuiltins
{
    private const uint SET_UNION = 15;
    private const uint SET_INTERSECTION = 16;
    private const uint SET_DIFFERENCE = 17;
    private const uint SET_SYMMETRIC = 18;
    private const uint SET_SUB = 19;
    private const uint SET_SUPER = 20;
    private const uint SET_DISJOINT = 21;

    public static void Install(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(CollectionDispatch));
        InstallCollection(rt, m, "Map", 0);
        InstallCollection(rt, m, "Set", 32);
        InstallSetOps(rt, m);
        InstallCollection(rt, m, "WeakMap", 64);
        InstallCollection(rt, m, "WeakSet", 96);
        InstallWeak(rt);

        JsValue objCtor = rt.Get(rt.Proto(P_OBJECT), Sym.CONSTRUCTOR);
        if (!objCtor.IsEmpty && objCtor.IsObject)
            rt.Install(objCtor, m, [new Def("groupBy", 23, 2)]);
        else if (rt.HasException)
            rt.ClearException();
    }

    private static void InstallCollection(JsRuntime rt, uint m, string name, uint offset)
    {
        bool isSet = (offset & 32) != 0;
        JsValue proto = rt.Proto(P_MAP + offset / 32);
        JsValue ctor = rt.NewCtor(m, offset, name, 0, proto);
        rt.DefineGlobal(name, ctor);
        rt.SetTag(proto, name);
        rt.Install(proto, m,
        [
            new Def("delete", offset + 1, 1),
            new Def("has", offset + 2, 1)
        ]);
        if (isSet)
        {
            rt.Install(proto, m, [new Def("add", offset + 3, 1)]);
        }
        else
        {
            rt.Install(proto, m,
            [
                new Def("set", offset + 3, 2),
                new Def("get", offset + 4, 1),
                new Def("getOrInsert", offset + 5, 2),
                new Def("getOrInsertComputed", offset + 6, 2)
            ]);
        }
        if (offset >= 64) return;

        if (!isSet) rt.Install(ctor, m, [new Def("groupBy", 22, 2)]);
        rt.Install(ctor, m, [new Def("@@species", 7, 0, DefKind.Getter)]);
        rt.Install(proto, m,
        [
            new Def("clear", offset + 8),
            new Def("size", offset + 9, 0, DefKind.Getter),
            new Def("forEach", offset + 10, 1, DefKind.Method, safe: true)
        ]);
        JsValue entries = rt.NewNative(m, offset + 11, "entries", 0);
        JsValue values = rt.NewNative(m, offset + 12, "values", 0);
        JsValue keys = isSet ? values : rt.NewNative(m, offset + 13, "keys", 0);
        rt.DefineFlags(proto, Sym.ENTRIES, entries, HIDDEN);
        rt.DefineFlags(proto, rt.Key("values"), values, HIDDEN);
        rt.DefineFlags(proto, Sym.KEYS, keys, HIDDEN);
        rt.DefineFlags(proto, Sym.AT_ITERATOR, isSet ? values : entries, HIDDEN);

        JsValue ip = rt.Proto(isSet ? P_SET_ITERATOR : P_MAP_ITERATOR);
        rt.SetTag(ip, $"{name} Iterator");
        JsValue next = rt.NewNative(m, offset + 14, "next", 0);
        rt.DefineFlags(ip, Sym.NEXT, next, HIDDEN);
        rt.SetIntrinsic(isSet ? F_SET_ITERATOR_NEXT : F_MAP_ITERATOR_NEXT, next);
    }

    private static void InstallSetOps(JsRuntime rt, uint m)
    {
        rt.Install(rt.Proto(P_SET), m,
        [
            new Def("union", 32 + SET_UNION, 1),
            new Def("intersection", 32 + SET_INTERSECTION, 1),
            new Def("difference", 32 + SET_DIFFERENCE, 1),
            new Def("symmetricDifference", 32 + SET_SYMMETRIC, 1),
            new Def("isSubsetOf", 32 + SET_SUB, 1),
            new Def("isSupersetOf", 32 + SET_SUPER, 1),
            new Def("isDisjointFrom", 32 + SET_DISJOINT, 1)
        ]);
    }

    // ============================================================================================
    // Ordered Open-Addressed Hash Table in KIND_LIST (lib_table.blood)
    // ============================================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static JsValue CollectionKey(JsValue x)
    {
        if (!x.IsDouble) return x;
        if (x.AsNum == 0.0) return JsValue.Int(0);
        return JsValue.Num(x.AsNum);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint LibMix(uint x)
    {
        unchecked
        {
            uint v = (x ^ (x >> 16)) * 0x7FEB_352Du;
            v = (v ^ (v >> 15)) * 0x846C_A68Bu;
            return v ^ (v >> 16);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint CollectionHash(JsRuntime rt, JsValue k)
    {
        if (k.IsInt) return LibMix(k.Ix);
        if (k.IsString) return LibMix(rt.StrHash(k));
        if (k.IsBigInt)
        {
            uint h = 1;
            ReadOnlySpan<ulong> digits = rt.BigIntDigits(k);
            for (int i = 0; i < digits.Length; i++)
            {
                ulong d = digits[i];
                h = LibMix(h ^ (uint)d ^ (uint)(d >> 32));
            }
            return h;
        }
        return LibMix(k.Ix ^ (uint)(k.Bits >> 32));
    }

    private static JsValue OrderedNew(JsRuntime rt, JsValue proto, byte cls)
    {
        JsValue o = rt.NewObjectWith(proto, cls, 5);
        for (uint i = 0; i < 5; i++) rt.SetHidden(o, i, JsValue.Raw(0));
        return o;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint OrderedSize(JsRuntime rt, JsValue o) => rt.Hidden(o, 3).Ix;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool BigIntEq(JsRuntime rt, JsValue a, JsValue b) =>
        rt.BigIntNegative(a) == rt.BigIntNegative(b) && rt.BigIntDigits(a).SequenceEqual(rt.BigIntDigits(b));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint OrderedFind(JsRuntime rt, JsValue o, JsValue k)
    {
        uint n = rt.Hidden(o, 1).Ix;
        if (n == 0) return 0;
        uint list = rt.Hidden(o, 0).Ix;
        uint mask = n - 1;
        uint h = CollectionHash(rt, k) & mask;
        ulong[] heap = rt.Heap.Items;
        int buckets = (int)list + 1;
        while (true)
        {
            uint p = (uint)heap[buckets + (int)h];
            if (p == 0) return 0;
            uint addr = list + p;
            var x = new JsValue(heap[(int)addr]);
            if (x.Bits == k.Bits
                || (k.IsString && x.IsString && rt.StrEq(x, k))
                || (k.IsBigInt && x.IsBigInt && BigIntEq(rt, x, k)))
                return addr;
            h = (h + 1) & mask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OrderedAppend(JsRuntime rt, uint list, uint n, uint len, JsValue k, JsValue v, JsValue serial)
    {
        uint mask = n - 1;
        uint h = CollectionHash(rt, k) & mask;
        ulong[] heap = rt.Heap.Items;
        int buckets = (int)list + 1;
        while ((uint)heap[buckets + (int)h] != 0) h = (h + 1) & mask;
        uint p = n + 1 + 3 * len;
        heap[buckets + (int)h] = JsValue.Raw(p).Bits;
        heap[(int)(list + p)] = k.Bits;
        heap[(int)(list + p + 1)] = v.Bits;
        heap[(int)(list + p + 2)] = serial.Bits;
    }

    private static bool OrderedGrow(JsRuntime rt, JsValue o)
    {
        uint old = rt.Hidden(o, 0).Ix;
        uint cap = rt.Hidden(o, 1).Ix;
        uint live = OrderedSize(rt, o);
        uint n = Math.Max(8u, live > cap / 4 ? cap * 2 : cap);
        if (n > 16_777_216u || (ulong)n * 20UL > rt.HeapLimit)
            return rt.RangeError("Collection too large");
        uint list = rt.NewList(n + (n / 2) * 3);
        ulong[] heap = rt.Heap.Items;
        int buckets = (int)list + 1;
        for (uint i = 0; i < n; i++) heap[buckets + (int)i] = 0UL;
        uint len = 0;
        uint oldLen = rt.Hidden(o, 2).Ix;
        for (uint i = 0; i < oldLen; i++)
        {
            uint p = old + cap + 1 + i * 3;
            JsValue key = rt.Val(p);
            if (!key.IsEmpty)
            {
                OrderedAppend(rt, list, n, len, key, rt.Val(p + 1), rt.Val(p + 2));
                len++;
            }
        }
        if (old != 0) rt.Retire(old, old + 1 + rt.ListCap(old));
        rt.SetHidden(o, 0, JsValue.Cell(list));
        rt.SetHidden(o, 1, JsValue.Raw(n));
        rt.SetHidden(o, 2, JsValue.Raw(len));
        return true;
    }

    private static bool OrderedInsert(JsRuntime rt, JsValue o, JsValue k, JsValue v)
    {
        if (rt.Hidden(o, 2).Ix == rt.Hidden(o, 1).Ix / 2)
        {
            if (!OrderedGrow(rt, o)) return false;
        }
        uint len = rt.Hidden(o, 2).Ix;
        JsValue serial = rt.Hidden(o, 4);
        if (serial.Bits == 0xFFFF_FFFF_FFFFUL) return rt.RangeError("Too many collection mutations");
        OrderedAppend(rt, rt.Hidden(o, 0).Ix, rt.Hidden(o, 1).Ix, len, k, v, serial);
        rt.SetHidden(o, 2, JsValue.Raw((ulong)len + 1));
        rt.SetHidden(o, 3, JsValue.Raw(rt.Hidden(o, 3).Bits + 1));
        rt.SetHidden(o, 4, JsValue.Raw(serial.Bits + 1));
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OrderedRemove(JsRuntime rt, JsValue o, uint p)
    {
        rt.SetVal(p, JsValue.Empty);
        rt.SetVal(p + 1, JsValue.Empty);
        rt.SetHidden(o, 3, JsValue.Raw(rt.Hidden(o, 3).Bits - 1));
    }

    private struct OrderedCursor
    {
        public uint Index;
        public ulong Serial;
    }

    private static uint OrderedNext(JsRuntime rt, JsValue o, ref OrderedCursor c)
    {
        uint size = rt.Hidden(o, 2).Ix;
        if (size == 0) return 0;
        uint data = rt.Hidden(o, 0).Ix + rt.Hidden(o, 1).Ix + 1;
        ulong[] heap = rt.Heap.Items;
        if (c.Index > size || (c.Index > 0 && heap[(int)(data + c.Index * 3 - 1)] >= c.Serial))
        {
            uint hi = size;
            c.Index = 0;
            while (hi > c.Index)
            {
                uint mid = (hi + c.Index) >> 1;
                if (heap[(int)(data + mid * 3 + 2)] < c.Serial) c.Index = mid + 1;
                else hi = mid;
            }
        }
        while (c.Index < size)
        {
            uint p = data + c.Index * 3;
            c.Index++;
            if (heap[(int)p] != JsValue.Empty.Bits)
            {
                c.Serial = heap[(int)(p + 2)] + 1;
                return p;
            }
        }
        return 0;
    }

    // ============================================================================================
    // Collection Dispatch & Iterators (lib_collections.blood)
    // ============================================================================================

    private static bool CollectionDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue res = CollectionCall(rt, id, new JsArgs(baseReg, argc));
        if (res.IsEmpty) return false;
        rt.Ret = res;
        return true;
    }

    private static bool AddCollectionItem(JsRuntime rt, JsValue o, JsValue adder, JsValue item, bool isSet)
    {
        if (isSet)
            return !rt.Call(adder, o, [item]).IsEmpty;
        if (!item.IsObject) return rt.TypeError("Map iterator value is not an entry object");
        JsValue k = rt.Get(item, JsKey.Index(0));
        if (k.IsEmpty) return false;
        JsValue v = rt.Get(item, JsKey.Index(1));
        if (v.IsEmpty) return false;
        return !rt.Call(adder, o, [k, v]).IsEmpty;
    }

    private static JsValue FillCollection(JsRuntime rt, JsValue o, JsValue input, bool isSet)
    {
        if (input.IsNullish) return o;
        JsValue add = rt.Get(o, isSet ? Sym.ADD : Sym.SET);
        if (add.IsEmpty) return JsValue.Empty;
        if (!rt.IsCallable(add)) return rt.TypeErrorVal("Collection adder is not callable");
        if (!rt.Iterate(input, out JsIter it)) return JsValue.Empty;
        while (true)
        {
            if (!rt.Step(it, out JsValue x, out bool done)) return JsValue.Empty;
            if (done) break;
            if (!AddCollectionItem(rt, o, add, x, isSet))
            {
                IteratorBuiltins.CloseAfterThrow(rt, it);
                return JsValue.Empty;
            }
        }
        return o;
    }

    internal static bool CollectionNext(JsRuntime rt, JsValue thisVal, uint kind, out JsValue value, out bool done)
    {
        value = JsValue.Undefined;
        done = true;
        if (!rt.IsState(thisVal, kind)) return rt.TypeError("Incompatible iterator receiver");
        JsValue o = rt.Hidden(thisVal, 1);
        if (!o.IsUndefined)
        {
            var cursor = new OrderedCursor { Index = rt.Hidden(thisVal, 2).Ix, Serial = rt.Hidden(thisVal, 3).Bits };
            uint p = OrderedNext(rt, o, ref cursor);
            if (p != 0)
            {
                rt.SetHidden(thisVal, 2, JsValue.Raw(cursor.Index));
                rt.SetHidden(thisVal, 3, JsValue.Raw(cursor.Serial));
                JsValue k = rt.Val(p);
                JsValue v = rt.Val(p + 1);
                value = rt.Hidden(thisVal, 4).Bits switch
                {
                    11 => rt.NewArray([k, v]),
                    12 => v,
                    _ => k
                };
                done = false;
                return true;
            }
            rt.SetHidden(thisVal, 1, JsValue.Undefined);
        }
        return true;
    }

    private static JsValue CollectionCall(JsRuntime rt, uint id, JsArgs a)
    {
        uint op = id & 31u;
        bool isSet = (id & 32u) != 0;
        byte cls = isSet ? CLASS_SET : CLASS_MAP;
        uint kind = isSet ? STATE_SET_ITERATOR : STATE_MAP_ITERATOR;
        JsValue thisVal = rt.This(a);
        JsValue x = rt.Arg(a, 0);
        JsValue y = rt.Arg(a, 1);

        if (id >= 64) return WeakCall(rt, op, isSet, thisVal, x, y);
        if (op == 0)
        {
            if (rt.NewTarget.IsUndefined) return rt.TypeErrorVal("Collection requires new");
            JsValue proto = rt.ProtoFromNewTarget(P_MAP + id / 32);
            if (proto.IsEmpty) return JsValue.Empty;
            JsValue o = OrderedNew(rt, proto, cls);
            return FillCollection(rt, o, x, isSet);
        }
        if (op == 22 || op == 23) return GroupItems(rt, x, y, op == 22);
        if (op == 7) return thisVal;
        if (op == 14)
        {
            if (!CollectionNext(rt, thisVal, kind, out JsValue v, out bool done)) return JsValue.Empty;
            return rt.IterResult(done ? JsValue.Undefined : v, done);
        }
        if (rt.ClassOf(thisVal) != cls) return rt.TypeErrorVal("Incompatible collection receiver");
        if (op == 8) // clear
        {
            uint old = rt.Hidden(thisVal, 0).Ix;
            if (old != 0) rt.Retire(old, old + 1 + rt.ListCap(old));
            for (uint i = 0; i < 4; i++) rt.SetHidden(thisVal, i, JsValue.Raw(0));
            return JsValue.Undefined;
        }
        if (op == 9) return JsValue.UInt(OrderedSize(rt, thisVal));
        if (op == 10) // forEach
        {
            if (!rt.IsCallable(x)) return rt.TypeErrorVal("Callback is not callable");
            OrderedCursor cursor = default;
            while (true)
            {
                uint at = OrderedNext(rt, thisVal, ref cursor);
                if (at == 0) break;
                if (rt.CallOpen(x, y, [rt.Val(at + 1), rt.Val(at), thisVal]).IsEmpty) return JsValue.Empty;
            }
            return JsValue.Undefined;
        }
        if (op >= 15) return SetOp(rt, op, thisVal, x);
        if (op >= 11)
        {
            JsValue ip = rt.Proto(isSet ? P_SET_ITERATOR : P_MAP_ITERATOR);
            return rt.NewStateObject(ip, kind, [thisVal, JsValue.Raw(0), JsValue.Raw(0), JsValue.Raw(op)]);
        }
        if (op == 6 && !rt.IsCallable(y)) return rt.TypeErrorVal("Callback is not callable");

        JsValue k = CollectionKey(x);
        uint p = OrderedFind(rt, thisVal, k);
        if (op <= 2)
        {
            if (op == 1 && p != 0) OrderedRemove(rt, thisVal, p);
            return JsValue.Bool(p != 0);
        }
        if (op != 3 && p != 0) return rt.Val(p + 1);
        if (op == 4) return JsValue.Undefined;

        JsValue val = isSet ? k : y;
        if (op == 6)
        {
            val = rt.Call(y, JsValue.Undefined, [k]);
            if (val.IsEmpty) return JsValue.Empty;
            p = OrderedFind(rt, thisVal, k);
        }
        if (p == 0)
        {
            if (!OrderedInsert(rt, thisVal, k, val)) return JsValue.Empty;
        }
        else
        {
            rt.SetVal(p + 1, val);
        }
        return op == 3 ? thisVal : val;
    }

    // ============================================================================================
    // ES2025 Set Operations & Map/Object.groupBy (lib_sets.blood)
    // ============================================================================================

    private static JsValue SetOp(JsRuntime rt, uint op, JsValue o, JsValue other)
    {
        if (!other.IsObject) return rt.TypeErrorVal("Expected a set-like object");
        JsValue raw = rt.Get(other, Sym.SIZE);
        if (raw.IsEmpty) return JsValue.Empty;
        if (!rt.ToNumber(raw, out double number)) return JsValue.Empty;
        if (double.IsNaN(number)) return rt.TypeErrorVal("Invalid set size");
        double size = JsNum.ToInteger(number);
        if (size < 0.0) return rt.RangeErrorVal("Negative set size");
        JsValue has = rt.Get(other, Sym.HAS);
        if (has.IsEmpty) return JsValue.Empty;
        if (!rt.IsCallable(has)) return rt.TypeErrorVal("Expected a has method");
        JsValue keys = rt.Get(other, Sym.KEYS);
        if (keys.IsEmpty) return JsValue.Empty;
        if (!rt.IsCallable(keys)) return rt.TypeErrorVal("Expected a keys method");

        double own = OrderedSize(rt, o);
        if ((op == SET_SUB && own > size) || (op == SET_SUPER && own < size)) return JsValue.False;
        JsValue outVal = op >= SET_SUB ? JsValue.True : OrderedNew(rt, rt.Proto(P_SET), CLASS_SET);
        bool walkOwn = op == SET_SUB || (own <= size && op != SET_SUPER && op != SET_UNION && op != SET_SYMMETRIC);
        JsIter it = new JsIter(JsValue.Undefined, JsValue.Undefined);

        if (op == SET_UNION || op == SET_SYMMETRIC)
        {
            JsValue obj = rt.Call(keys, other, ReadOnlySpan<JsValue>.Empty);
            if (obj.IsEmpty) return JsValue.Empty;
            if (!IteratorBuiltins.DirectIterator(rt, obj, out it)) return JsValue.Empty;
        }
        if (op == SET_UNION || op == SET_SYMMETRIC || op == SET_DIFFERENCE)
        {
            OrderedCursor c = default;
            while (true)
            {
                uint p = OrderedNext(rt, o, ref c);
                if (p == 0) break;
                JsValue k = rt.Val(p);
                if (!OrderedInsert(rt, outVal, k, k)) return JsValue.Empty;
            }
        }
        if (walkOwn)
        {
            JsValue src = op == SET_DIFFERENCE ? outVal : o;
            OrderedCursor c = default;
            while (true)
            {
                uint p = OrderedNext(rt, src, ref c);
                if (p == 0) break;
                JsValue k = rt.Val(p);
                JsValue res = rt.Call(has, other, [k]);
                if (res.IsEmpty) return JsValue.Empty;
                if (rt.Truthy(res))
                {
                    if (op == SET_DISJOINT) return JsValue.False;
                    if (op == SET_DIFFERENCE) OrderedRemove(rt, outVal, p);
                    if (op == SET_INTERSECTION && OrderedFind(rt, outVal, k) == 0)
                    {
                        if (!OrderedInsert(rt, outVal, k, k)) return JsValue.Empty;
                    }
                }
                else if (op == SET_SUB)
                {
                    return JsValue.False;
                }
            }
            return outVal;
        }

        if (it.Object.IsUndefined)
        {
            JsValue obj = rt.Call(keys, other, ReadOnlySpan<JsValue>.Empty);
            if (obj.IsEmpty) return JsValue.Empty;
            if (!IteratorBuiltins.DirectIterator(rt, obj, out it)) return JsValue.Empty;
        }
        while (true)
        {
            if (!rt.Step(it, out JsValue x, out bool done)) return JsValue.Empty;
            if (done) break;
            JsValue k = CollectionKey(x);
            if (op == SET_DISJOINT || op == SET_SUPER)
            {
                if ((OrderedFind(rt, o, k) != 0) == (op == SET_DISJOINT))
                {
                    if (!rt.CloseIter(it)) return JsValue.Empty;
                    return JsValue.False;
                }
                continue;
            }
            uint at = OrderedFind(rt, outVal, k);
            if (op == SET_DIFFERENCE || (op == SET_SYMMETRIC && OrderedFind(rt, o, k) != 0))
            {
                if (at != 0) OrderedRemove(rt, outVal, at);
            }
            else if (at == 0 && (op != SET_INTERSECTION || OrderedFind(rt, o, k) != 0))
            {
                if (!OrderedInsert(rt, outVal, k, k)) return JsValue.Empty;
            }
        }
        return outVal;
    }

    private static JsValue GroupItems(JsRuntime rt, JsValue items, JsValue cb, bool isMap)
    {
        if (items.IsNullish || !rt.IsCallable(cb)) return rt.TypeErrorVal("Expected iterable and callback");
        if (!rt.Iterate(items, out JsIter it)) return JsValue.Empty;
        JsValue outVal = isMap
            ? OrderedNew(rt, rt.Proto(P_MAP), CLASS_MAP)
            : rt.NewObjectWith(JsValue.Null, CLASS_OBJECT, 0);
        ulong i = 0;
        while (true)
        {
            if (!rt.Step(it, out JsValue x, out bool done)) return JsValue.Empty;
            if (done) break;
            if (i >= 9007199254740991UL)
            {
                JsValue err = rt.NewError(P_TYPE_ERROR, "Too many items");
                IteratorBuiltins.CloseAfterThrow(rt, it);
                return rt.FailVal(err);
            }
            JsValue key = rt.Call(cb, JsValue.Undefined, [x, JsValue.UInt(i)]);
            if (key.IsEmpty)
            {
                IteratorBuiltins.CloseAfterThrow(rt, it);
                return JsValue.Empty;
            }
            JsValue list;
            if (isMap)
            {
                JsValue k = CollectionKey(key);
                uint p = OrderedFind(rt, outVal, k);
                if (p == 0)
                {
                    list = rt.NewArray(ReadOnlySpan<JsValue>.Empty);
                    if (!OrderedInsert(rt, outVal, k, list))
                    {
                        IteratorBuiltins.CloseAfterThrow(rt, it);
                        return JsValue.Empty;
                    }
                }
                else
                {
                    list = rt.Val(p + 1);
                }
            }
            else
            {
                if (!rt.ToKey(key, out JsKey k))
                {
                    IteratorBuiltins.CloseAfterThrow(rt, it);
                    return JsValue.Empty;
                }
                list = rt.Get(outVal, k);
                if (list.IsEmpty)
                {
                    IteratorBuiltins.CloseAfterThrow(rt, it);
                    return JsValue.Empty;
                }
                if (list.IsUndefined)
                {
                    list = rt.NewArray(ReadOnlySpan<JsValue>.Empty);
                    rt.Define(outVal, k, list);
                }
            }
            rt.ArrayPush(list, x);
            i++;
        }
        return outVal;
    }

    // ============================================================================================
    // WeakMap, WeakSet, WeakRef & FinalizationRegistry (lib_weak.blood)
    // ============================================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool WeakKey(JsRuntime rt, JsValue x) =>
        x.IsObject || (x.IsSymbol && !FundamentalsBuiltins.SymbolRegistryContains(rt, x));

    private static uint WeakSlot(JsRuntime rt, uint list, JsValue key)
    {
        uint mask = rt.ListCap(list) / 2 - 1;
        uint i = LibMix(key.Ix) & mask;
        uint deleted = 0;
        ulong[] heap = rt.Heap.Items;
        while (true)
        {
            uint p = list + 1 + 2 * i;
            var k = new JsValue(heap[(int)p]);
            if (k == key) return p;
            if (k.IsEmpty) return deleted != 0 ? deleted : p;
            if (k.IsNull && deleted == 0) deleted = p;
            i = (i + 1) & mask;
        }
    }

    private static bool WeakGrow(JsRuntime rt, JsValue o)
    {
        uint old = rt.Hidden(o, 0).Ix;
        uint n = rt.ListCap(old) / 2;
        uint live = 0;
        for (uint i = 0; i < n; i++)
        {
            JsValue x = rt.ListGet(old, i * 2);
            if (x.IsObject || x.IsSymbol) live++;
        }
        uint size = Math.Max(8u, live > n / 4 ? 2 * n : n);
        if (size > 8_388_608u) return rt.RangeError("Weak collection too large");
        uint list = rt.NewList(size * 2);
        for (uint i = 0; i < n; i++)
        {
            JsValue x = rt.ListGet(old, i * 2);
            if (x.IsObject || x.IsSymbol)
            {
                uint at = WeakSlot(rt, list, x);
                rt.SetVal(at, x);
                rt.SetVal(at + 1, rt.ListGet(old, i * 2 + 1));
            }
        }
        if (old != 0) rt.Retire(old, old + 1 + rt.ListCap(old));
        rt.SetHidden(o, 0, JsValue.Cell(list));
        rt.SetHidden(o, 1, JsValue.Raw(live));
        return true;
    }

    private static JsValue WeakCall(JsRuntime rt, uint op, bool isSet, JsValue o, JsValue x, JsValue y)
    {
        if (op == 0)
        {
            if (rt.NewTarget.IsUndefined) return rt.TypeErrorVal("Weak collection requires new");
            JsValue proto = rt.ProtoFromNewTarget(isSet ? P_WEAK_SET : P_WEAK_MAP);
            if (proto.IsEmpty) return JsValue.Empty;
            JsValue obj = rt.NewObjectWith(proto, CLASS_WEAK_MAP, 3);
            rt.SetHidden(obj, 0, JsValue.Raw(0));
            rt.SetHidden(obj, 1, JsValue.Raw(0));
            rt.SetHidden(obj, 2, JsValue.Bool(isSet));
            return FillCollection(rt, obj, x, isSet);
        }
        if (rt.ClassOf(o) != CLASS_WEAK_MAP || rt.Hidden(o, 2) != JsValue.Bool(isSet))
            return rt.TypeErrorVal("Invalid weak collection receiver");
        if (op == 6 && !rt.IsCallable(y)) return rt.TypeErrorVal("Callback is not callable");
        if (!WeakKey(rt, x))
        {
            if (op == 4) return JsValue.Undefined;
            if (op < 3) return JsValue.False;
            return rt.TypeErrorVal("Invalid weak key");
        }
        uint table = rt.Hidden(o, 0).Ix;
        uint at = table != 0 ? WeakSlot(rt, table, x) : 0u;
        bool found = at != 0 && rt.Val(at) == x;
        if (op <= 2)
        {
            if (found && op == 1) { rt.SetVal(at, JsValue.Null); rt.SetVal(at + 1, JsValue.Empty); }
            return JsValue.Bool(found);
        }
        if (op != 3 && found) return rt.Val(at + 1);
        if (op == 4) return JsValue.Undefined;
        JsValue value = op == 6 ? rt.Call(y, JsValue.Undefined, [x]) : isSet ? JsValue.True : y;
        if (value.IsEmpty) return JsValue.Empty;
        table = rt.Hidden(o, 0).Ix;
        if (rt.Hidden(o, 1).Ix >= rt.ListCap(table) / 4)
        {
            if (!WeakGrow(rt, o)) return JsValue.Empty;
            table = rt.Hidden(o, 0).Ix;
        }
        at = WeakSlot(rt, table, x);
        if (rt.Val(at).IsEmpty) rt.SetHidden(o, 1, JsValue.Raw(rt.Hidden(o, 1).Bits + 1));
        rt.SetVal(at, x);
        rt.SetVal(at + 1, value);
        return op == 3 ? o : value;
    }

    private static void InstallWeak(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(WeakDispatch));
        JsValue p = rt.Proto(P_WEAK_REF);
        JsValue ctor = rt.NewCtor(m, 0, "WeakRef", 1, p);
        rt.DefineGlobal("WeakRef", ctor);
        rt.SetTag(p, "WeakRef");
        rt.Install(p, m, [new Def("deref", 1)]);

        JsValue f = rt.Proto(P_FINALIZATION_REGISTRY);
        JsValue reg = rt.NewCtor(m, 2, "FinalizationRegistry", 1, f);
        rt.DefineGlobal("FinalizationRegistry", reg);
        rt.SetTag(f, "FinalizationRegistry");
        rt.Install(f, m,
        [
            new Def("register", 3, 2),
            new Def("unregister", 4, 1)
        ]);
    }

    private static bool WeakDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue res = WeakReference(rt, id, new JsArgs(baseReg, argc));
        if (res.IsEmpty) return false;
        rt.Ret = res;
        return true;
    }

    private static JsValue MakeWeakRef(JsRuntime rt, JsValue proto, JsValue x)
    {
        JsValue obj = rt.NewObjectWith(proto, CLASS_WEAK_REF, 2);
        rt.SetHidden(obj, 0, x);
        return obj;
    }

    /// <summary>Hook for GC MarkEphemerons: clear dead WeakRef and enqueue FinalizationRegistry cleanup.</summary>
    internal static void ClearWeakRef(JsRuntime rt, uint at)
    {
        rt.SetVal(at + 2, JsValue.Undefined);
        JsValue cleanup = rt.Val(at + 3);
        if (cleanup.IsObject) PromiseBuiltins.Enqueue(rt, cleanup);
    }

    private static JsValue WeakReference(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue x = rt.Arg(a, 0);
        JsValue thisVal = rt.This(a);
        if (id == 0)
        {
            if (rt.NewTarget.IsUndefined || !WeakKey(rt, x)) return rt.TypeErrorVal("Invalid WeakRef target");
            JsValue proto = rt.ProtoFromNewTarget(P_WEAK_REF);
            if (proto.IsEmpty) return JsValue.Empty;
            rt.Kept.Add(x.Bits);
            return MakeWeakRef(rt, proto, x);
        }
        if (id == 1)
        {
            if (rt.ClassOf(thisVal) != CLASS_WEAK_REF) return rt.TypeErrorVal("Invalid WeakRef receiver");
            JsValue obj = rt.Hidden(thisVal, 0);
            if (!obj.IsUndefined) rt.Kept.Add(obj.Bits);
            return obj;
        }
        if (id == 2)
        {
            if (rt.NewTarget.IsUndefined || !rt.IsCallable(x)) return rt.TypeErrorVal("Expected cleanup callback");
            JsValue proto = rt.ProtoFromNewTarget(P_FINALIZATION_REGISTRY);
            if (proto.IsEmpty) return JsValue.Empty;
            return rt.NewStateObject(proto, STATE_FINALIZATION, [x, JsValue.Undefined]);
        }
        if (id == 5)
        {
            JsValue cleanup = rt.Callee(a);
            JsValue registry = rt.Hidden(cleanup, 2);
            if (!registry.IsUndefined)
            {
                JsValue heldVal = rt.Hidden(cleanup, 3);
                UnlinkRegistration(rt, registry, cleanup, true);
                if (rt.Call(rt.Hidden(registry, 1), JsValue.Undefined, [heldVal]).IsEmpty) return JsValue.Empty;
            }
            return JsValue.Undefined;
        }
        if (!rt.IsState(thisVal, STATE_FINALIZATION) || !WeakKey(rt, x))
            return rt.TypeErrorVal("Invalid registry or target");
        if (id == 4) return JsValue.Bool(UnlinkRegistration(rt, thisVal, x, false));

        JsValue held = rt.Arg(a, 1);
        JsValue token = rt.Arg(a, 2);
        if (held == x || (!token.IsUndefined && !WeakKey(rt, token)))
            return rt.TypeErrorVal("Invalid registration");
        JsValue target = MakeWeakRef(rt, JsValue.Null, x);
        JsValue weak = token.IsUndefined ? JsValue.Undefined : MakeWeakRef(rt, JsValue.Null, token);
        uint m = rt.Hidden(rt.Callee(a), 0).Ix & 4095u;
        JsValue cleanupFn = rt.NewNativeWith(m, 5, "", 0, [thisVal, held, weak, rt.Hidden(thisVal, 2), target]);
        rt.SetHidden(target, 1, cleanupFn);
        rt.SetHidden(thisVal, 2, cleanupFn);
        return JsValue.Undefined;
    }

    private static bool UnlinkRegistration(JsRuntime rt, JsValue reg, JsValue key, bool single)
    {
        JsValue prev = reg;
        uint slot = 2;
        bool removed = false;
        while (true)
        {
            JsValue cur = rt.Hidden(prev, slot);
            if (!cur.IsObject) break;
            JsValue weak = rt.Hidden(cur, 4);
            if ((single && cur == key) || (!single && weak.IsObject && rt.Hidden(weak, 0) == key))
            {
                rt.SetHidden(prev, slot, rt.Hidden(cur, 5));
                rt.SetHidden(rt.Hidden(cur, 6), 1, JsValue.Undefined);
                for (uint i = 2; i < 7; i++) rt.SetHidden(cur, i, JsValue.Undefined);
                removed = true;
                if (single) break;
            }
            else
            {
                prev = cur;
                slot = 5;
            }
        }
        return removed;
    }
}
