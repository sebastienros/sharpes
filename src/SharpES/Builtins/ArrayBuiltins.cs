using System.Runtime.CompilerServices;
using static SharpES.Constants;

namespace SharpES.Builtins;

/// <summary>
/// Array constructor, static methods, all ES2025 Array.prototype methods, dense fast paths,
/// and V8-compatible Powersort/TimSort
/// (direct port of blood-browser array.blood, array_dense.blood, lib_array.blood, lib_sort.blood,
/// find.blood, peek.blood).
/// </summary>
public static class ArrayBuiltins
{
    private const ulong SORT_MIN_MERGE = 64;
    private const ulong SORT_MIN_GALLOP = 7;
    private const ulong SORT_SHORT = 16;

    public static void Install(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(ArrayDispatch));
        JsValue p = rt.Proto(P_ARRAY);
        JsValue ctor = rt.NewCtor(m, 0, "Array", 1, p);
        rt.SetIntrinsic(F_ARRAY, ctor);
        rt.DefineGlobal("Array", ctor);
        rt.Install(ctor, m,
        [
            new Def("isArray", 1, 1),
            new Def("of", 2),
            new Def("from", 3, 1),
            new Def("@@species", 4, 0, DefKind.Getter)
        ]);
        rt.Install(p, m,
        [
            new Def("toString", 5),
            new Def("join", 6, 1),
            new Def("push", 7, 1),
            new Def("pop", 8),
            new Def("slice", 9, 2),
            new Def("at", 10, 1),
            new Def("indexOf", 11, 1),
            new Def("includes", 12, 1),
            new Def("lastIndexOf", 13, 1),
            new Def("fill", 14, 1),
            new Def("concat", 15, 1),
            new Def("reverse", 16),
            new Def("shift", 17),
            new Def("unshift", 18, 1),
            new Def("sort", 19, 1),
            new Def("map", 20, 1),
            new Def("filter", 21, 1),
            new Def("some", 22, 1),
            new Def("every", 23, 1),
            new Def("forEach", 24, 1),
            new Def("find", 25, 1),
            new Def("findIndex", 26, 1),
            new Def("reduce", 27, 1),
            new Def("reduceRight", 28, 1),
            new Def("findLast", 29, 1),
            new Def("findLastIndex", 30, 1),
            new Def("splice", 31, 2),
            new Def("copyWithin", 32, 2),
            new Def("toSorted", 33, 1),
            new Def("toReversed", 34),
            new Def("with", 35, 2),
            new Def("toSpliced", 36, 2)
        ]);

        // Share Array.prototype.toString with %TypedArray%.prototype.toString
        JsValue arrayText = rt.Get(p, Sym.TO_STRING);
        if (!arrayText.IsEmpty)
            rt.DefineFlags(rt.Proto(P_TYPED_ARRAY), Sym.TO_STRING, arrayText, HIDDEN);

        // Install flat, flatMap, toLocaleString, @@unscopables (lib_array.blood)
        uint lm = rt.AddMod(new NativeMod(LibArrayDispatch));
        rt.Install(p, lm,
        [
            new Def("flat", 0),
            new Def("flatMap", 1, 1),
            new Def("toLocaleString", 2)
        ]);
        JsValue skip = rt.NewObjectWith(JsValue.Null, CLASS_OBJECT, 0);
        ReadOnlySpan<string> unscopables =
        [
            "at", "copyWithin", "entries", "fill", "find", "findIndex", "findLast", "findLastIndex",
            "flat", "flatMap", "includes", "keys", "toReversed", "toSorted", "toSpliced", "values"
        ];
        foreach (string name in unscopables)
            rt.Define(skip, rt.Key(name), JsValue.True);
        rt.DefineFlags(p, Sym.AT_UNSCOPABLES, skip, CONFIGURABLE);

        IteratorBuiltins.EnsureFromAsync(rt);
    }

    // ============================================================================================
    // Main Array Dispatch (array.blood)
    // ============================================================================================

    private static bool ArrayDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue res = ArrayCall(rt, id, new JsArgs(baseReg, argc));
        if (res.IsEmpty) return false;
        rt.Ret = res;
        return true;
    }

    private static JsValue ArrayCall(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue thisVal = rt.This(a);
        JsValue x = rt.Arg(a, 0);
        JsValue y = rt.Arg(a, 1);
        JsValue z = rt.Arg(a, 2);

        if (id == 1) return rt.IsArray(x, out bool isArr) ? JsValue.Bool(isArr) : JsValue.Empty;
        if (id == 4) return thisVal;
        if (id == 2 && thisVal != rt.Proto(F_ARRAY)) return LibArrayOf(rt, thisVal, a);
        if (id == 0 || id == 2)
        {
            JsValue proto = id == 0 ? rt.ProtoFromNewTarget(P_ARRAY) : rt.Proto(P_ARRAY);
            if (proto.IsEmpty) return JsValue.Empty;
            JsValue result = rt.NewArray(ReadOnlySpan<JsValue>.Empty);
            if (proto != rt.Proto(P_ARRAY)) rt.ChangeProto(result.Ix, proto.Ix);
            if (id == 0 && a.Argc == 1 && x.IsNumber)
            {
                double d = x.AsNum;
                uint len = (uint)d;
                if ((double)len != d) return rt.RangeErrorVal("Invalid array length");
                rt.SetArrayLen(result.Ix, len);
            }
            else
            {
                for (uint i = 0; i < a.Argc; i++)
                    rt.ArrayPush(result, rt.Arg(a, i));
            }
            return result;
        }
        if (id == 3) return LibArrayFrom(rt, thisVal, x, y, z);
        if (id == 19 || id == 33)
        {
            if (!x.IsUndefined && !rt.IsCallable(x)) return rt.TypeErrorVal("Invalid compare function");
        }

        JsValue o = rt.ToObject(thisVal);
        if (o.IsEmpty) return JsValue.Empty;
        if (id == 5)
        {
            JsValue f = rt.Get(o, Sym.JOIN);
            if (f.IsEmpty) return JsValue.Empty;
            if (rt.IsCallable(f)) return rt.Call(f, o, ReadOnlySpan<JsValue>.Empty);
            return FundamentalsBuiltins.ObjectString(rt, o);
        }
        if (id == 15) return LibArrayConcat(rt, o, a);
        if (!rt.LengthOf(o, out ulong n)) return JsValue.Empty;
        if (id == 6) return ArrayJoin(rt, o, n, x);

        if (id == 7) // push
        {
            if (n + a.Argc > 9007199254740991UL) return rt.TypeErrorVal("Invalid array length");
            if (rt.ClassOf(o) == CLASS_ARRAY && n + a.Argc <= 0xFFFF_FFFFUL && !rt.InheritsElements(o.Ix)
                && (rt.Heap.Items[(int)o.Ix] & (HF_FIXED_LENGTH | HF_NO_EXTEND)) == 0)
            {
                for (uint i = 0; i < a.Argc; i++)
                    rt.ArrayPush(o, rt.Arg(a, i));
            }
            else
            {
                for (uint i = 0; i < a.Argc; i++)
                {
                    JsKey key = rt.KeyAt(n + i);
                    if (!rt.Set(o, key, rt.Arg(a, i))) return JsValue.Empty;
                }
                if (!rt.Set(o, Sym.LENGTH, JsValue.UInt(n + a.Argc))) return JsValue.Empty;
            }
            return JsValue.UInt(n + a.Argc);
        }

        if (id == 8) // pop
        {
            if (n == 0)
            {
                if (!rt.Set(o, Sym.LENGTH, JsValue.Int(0))) return JsValue.Empty;
                return JsValue.Undefined;
            }
            uint list = FreeList(rt, o, n);
            if (list != 0)
            {
                JsValue last = rt.ListGet(list, (uint)n - 1);
                rt.ListSet(list, (uint)n - 1, JsValue.Empty);
                rt.SetArrayLen(o.Ix, (uint)n - 1);
                return last.IsEmpty ? JsValue.Undefined : last;
            }
            JsKey k = rt.KeyAt(n - 1);
            JsValue result = rt.Get(o, k);
            if (result.IsEmpty) return JsValue.Empty;
            if (!DeleteRequired(rt, o, k)) return JsValue.Empty;
            if (!rt.Set(o, Sym.LENGTH, JsValue.UInt(n - 1))) return JsValue.Empty;
            return result;
        }

        if (id == 10 || id == 35) // at / with
        {
            if (!rt.ToInteger(x, out double rel)) return JsValue.Empty;
            double pos = rel < 0.0 ? n + rel : rel;
            if (pos < 0.0 || pos >= n)
            {
                if (id == 10) return JsValue.Undefined;
                return rt.RangeErrorVal("Index out of range");
            }
            ulong targetIdx = (ulong)pos;
            if (id == 10) return rt.Get(o, rt.KeyAt(targetIdx));
            if (n > 0xFFFF_FFFFUL) return rt.RangeErrorVal("Invalid array length");
            JsValue outArr = rt.NewArray(ReadOnlySpan<JsValue>.Empty);
            for (ulong i = 0; i < n; i++)
            {
                if ((i & 255) == 0 && !rt.Poll()) return JsValue.Empty;
                JsValue v = i == targetIdx ? y : rt.Get(o, JsKey.Index((uint)i));
                if (v.IsEmpty) return JsValue.Empty;
                rt.ArrayPush(outArr, v);
            }
            return outArr;
        }

        if (id >= 11 && id <= 13) // indexOf / includes / lastIndexOf
        {
            JsValue miss = id == 12 ? JsValue.False : JsValue.Int(-1);
            if (n == 0) return miss;
            double from;
            if (id == 13 && a.Argc < 2) from = n - 1.0;
            else if (!rt.ToInteger(y, out from)) return JsValue.Empty;
            double start = from < 0.0 ? n + from : from;
            if (id == 13 && start < 0.0) return miss;
            ulong lo = id == 13 ? 0UL : (start <= 0.0 ? 0UL : start >= n ? n : (ulong)start);
            ulong hi = id == 13 ? (start >= n - 1.0 ? n : (ulong)start + 1UL) : n;
            JsValue quick = FindDense(rt, o, n, id, x, lo, hi);
            if (!quick.IsEmpty) return quick;
            for (ulong j = lo; j < hi; j++)
            {
                if ((j & 255) == 0 && !rt.Poll()) return JsValue.Empty;
                ulong i = id == 13 ? hi - 1 - j : j;
                JsKey k = rt.KeyAt(i);
                if (id != 12)
                {
                    if (!rt.Has(o, k, out bool has)) return JsValue.Empty;
                    if (!has) continue;
                }
                JsValue v = rt.Get(o, k);
                if (v.IsEmpty) return JsValue.Empty;
                if (id == 12)
                {
                    if (rt.SameValueZero(v, x)) return JsValue.True;
                }
                else if (rt.StrictEq(v, x))
                {
                    return JsValue.UInt(i);
                }
            }
            return miss;
        }

        if (id == 9 || id == 14) // slice / fill
        {
            if (!rt.ToPosition(id == 9 ? x : y, n, 0, out ulong lo)) return JsValue.Empty;
            if (!rt.ToPosition(id == 9 ? y : z, n, n, out ulong hi)) return JsValue.Empty;
            if (id == 9) return ArraySlice(rt, o, lo, hi);
            uint list = FreeList(rt, o, n);
            if (list != 0)
            {
                for (ulong i = lo; i < hi; i++) rt.ListSet(list, (uint)i, x);
                return o;
            }
            for (ulong i = lo; i < hi; i++)
            {
                if ((i & 255) == 0 && !rt.Poll()) return JsValue.Empty;
                if (!rt.Set(o, rt.KeyAt(i), x)) return JsValue.Empty;
            }
            return o;
        }

        if (id == 16 || id == 34) // reverse / toReversed
        {
            if (id == 34 && n > 0xFFFF_FFFFUL) return rt.RangeErrorVal("Invalid array length");
            JsValue result = id == 34 ? rt.NewArray(ReadOnlySpan<JsValue>.Empty) : o;
            ulong count = id == 34 ? n : n / 2;
            uint list = id == 16 ? FreeList(rt, o, n) : 0u;
            if (list != 0)
            {
                uint nu = (uint)n;
                uint cu = (uint)count;
                for (uint i = 0; i < cu; i++)
                {
                    JsValue v = rt.ListGet(list, i);
                    rt.ListSet(list, i, rt.ListGet(list, nu - 1 - i));
                    rt.ListSet(list, nu - 1 - i, v);
                }
                return o;
            }
            for (ulong i = 0; i < count; i++)
            {
                if ((i & 255) == 0 && !rt.Poll()) return JsValue.Empty;
                JsKey l = rt.KeyAt(i);
                JsKey r = rt.KeyAt(n - 1 - i);
                if (id == 34)
                {
                    JsValue value = rt.Get(o, r);
                    if (value.IsEmpty) return JsValue.Empty;
                    rt.ArrayPush(result, value);
                }
                else
                {
                    if (!MaybeElement(rt, o, l, out JsValue left)) return JsValue.Empty;
                    if (!MaybeElement(rt, o, r, out JsValue right)) return JsValue.Empty;
                    if (left.IsEmpty && right.IsEmpty) continue;
                    if (!WriteElement(rt, o, l, right)) return JsValue.Empty;
                    if (!WriteElement(rt, o, r, left)) return JsValue.Empty;
                }
            }
            return result;
        }

        if (id == 19 && n < 2) return o;
        if (id == 19 || id == 33) return ArraySort(rt, o, n, x, id == 33);
        if (id == 17 || id == 18 || id >= 31) return Rearrange(rt, o, n, id, a);
        return ArrayCallback(rt, o, n, id, a);
    }

    private static bool JoiningContains(JsRuntime rt, JsValue o)
    {
        for (int i = 0; i < rt.Joining.Count; i++)
            if (rt.Joining.Items[i] == o) return true;
        return false;
    }

    private static JsValue ArrayJoin(JsRuntime rt, JsValue o, ulong n, JsValue sep)
    {
        JsValue s = sep.IsUndefined ? rt.StrUnit(',') : rt.ToString(sep);
        if (s.IsEmpty) return JsValue.Empty;
        if (JoiningContains(rt, o)) return JsValue.EmptyString;
        rt.Joining.Push(o);
        try
        {
            StrBuf buf = StrBuf.New();
            for (ulong i = 0; i < n; i++)
            {
                if ((i & 255) == 0 && !rt.Poll()) return JsValue.Empty;
                if (i > 0) buf.PushValue(rt, s);
                JsValue v = Element(rt, o, i);
                if (v.IsEmpty) return JsValue.Empty;
                if (!v.IsNullish)
                {
                    JsValue text = rt.ToString(v);
                    if (text.IsEmpty) return JsValue.Empty;
                    buf.PushValue(rt, text);
                }
                if ((ulong)buf.Len > MAX_STRING || (ulong)buf.Len > rt.HeapLimit / 2)
                    return rt.RangeErrorVal("Invalid string length");
            }
            return rt.Build(buf);
        }
        finally
        {
            rt.Joining.Truncate(rt.Joining.Count - 1);
        }
    }

    private static JsValue ArraySlice(JsRuntime rt, JsValue o, ulong lo, ulong hi)
    {
        ulong count = hi > lo ? hi - lo : 0UL;
        if (!ArraySpeciesCtor(rt, o, out JsValue ctor)) return JsValue.Empty;
        JsValue result = ArrayAlloc(rt, ctor, count);
        if (result.IsEmpty) return JsValue.Empty;
        if (ctor.IsUndefined && count > 0 && count <= 1_048_576UL && rt.IsDense(o) && hi <= rt.ArrayLen(o.Ix) && !rt.InheritsElements(o.Ix))
        {
            int from = (int)(rt.Elems(o.Ix) + lo + 1);
            int to = (int)(rt.Elems(result.Ix) + 1);
            rt.Heap.CopyWithin(to, from, (int)count);
            return result;
        }
        for (ulong i = lo; i < hi; i++)
        {
            if ((i & 255) == 0 && !rt.Poll()) return JsValue.Empty;
            JsKey k = rt.KeyAt(i);
            if (!rt.Has(o, k, out bool has)) return JsValue.Empty;
            if (has)
            {
                JsValue value = rt.Get(o, k);
                if (value.IsEmpty) return JsValue.Empty;
                if (!rt.Create(result, rt.KeyAt(i - lo), value)) return JsValue.Empty;
            }
        }
        if (!rt.Set(result, Sym.LENGTH, JsValue.UInt(count))) return JsValue.Empty;
        return result;
    }

    private static JsValue ArrayCallback(JsRuntime rt, JsValue o, ulong n, uint id, JsArgs a)
    {
        JsValue f = rt.Arg(a, 0);
        if (!rt.IsCallable(f)) return rt.TypeErrorVal("Invalid callback");
        JsValue receiver = rt.Arg(a, 1);
        bool reduce = id == 27 || id == 28;
        JsValue acc = a.Argc >= 2 ? receiver : JsValue.Empty;
        JsValue species = JsValue.Undefined;
        JsValue result = JsValue.Undefined;
        if (id == 20 || id == 21)
        {
            if (!ArraySpeciesCtor(rt, o, out species)) return JsValue.Empty;
            result = ArrayAlloc(rt, species, id == 20 ? n : 0UL);
            if (result.IsEmpty) return JsValue.Empty;
        }
        bool dense = rt.ClassOf(o) == CLASS_ARRAY;
        uint listOut = id == 20 && species.IsUndefined ? rt.Elems(result.Ix) : 0u;
        ulong output = 0;

        uint savedTop = rt.Top;
        rt.Push(o);
        rt.Push(result);
        uint itemSlot = rt.Push(JsValue.Undefined);
        try
        {
            for (ulong j = 0; j < n; j++)
            {
                if ((j & 255) == 0 && !rt.Poll()) return JsValue.Empty;
                ulong i = id >= 28 ? n - j - 1 : j;
                JsValue v = JsValue.Empty;
                if (dense)
                {
                    uint list = rt.Elems(o.Ix);
                    if (i < rt.ListCap(list)) v = rt.ListGet(list, (uint)i);
                }
                if (v.IsEmpty)
                {
                    JsKey key = rt.KeyAt(i);
                    if (id < 25 || reduce)
                    {
                        if (!rt.Has(o, key, out bool has)) return JsValue.Empty;
                        if (!has) continue;
                    }
                    v = rt.Get(o, key);
                    if (v.IsEmpty) return JsValue.Empty;
                }
                if (reduce)
                {
                    if (acc.IsEmpty) acc = v;
                    else
                    {
                        acc = rt.CallRooted(f, JsValue.Undefined, [acc, v, JsValue.UInt(i), o]);
                        if (acc.IsEmpty) return JsValue.Empty;
                    }
                    continue;
                }
                rt.Put(itemSlot, v);
                JsValue x = rt.CallRooted(f, receiver, [v, JsValue.UInt(i), o]);
                if (x.IsEmpty) return JsValue.Empty;
                bool yes = rt.Truthy(x);
                switch (id)
                {
                    case 20:
                        if (listOut != 0) rt.ListSet(listOut, (uint)i, x);
                        else if (!rt.Create(result, rt.KeyAt(i), x)) return JsValue.Empty;
                        break;
                    case 21:
                        if (yes)
                        {
                            if (species.IsUndefined && output < 0xFFFF_FFFFUL) rt.ArrayPush(result, v);
                            else if (!rt.Create(result, rt.KeyAt(output), v)) return JsValue.Empty;
                            output++;
                        }
                        break;
                    case 22:
                        if (yes) return JsValue.True;
                        break;
                    case 23:
                        if (!yes) return JsValue.False;
                        break;
                    case 25:
                    case 29:
                        if (yes) return v;
                        break;
                    case 26:
                    case 30:
                        if (yes) return JsValue.UInt(i);
                        break;
                }
            }
        }
        finally
        {
            rt.Top = savedTop;
        }

        if (reduce)
        {
            if (acc.IsEmpty) return rt.TypeErrorVal("Reduce of empty array with no initial value");
            return acc;
        }
        return id switch
        {
            22 => JsValue.False,
            23 => JsValue.True,
            26 or 30 => JsValue.Int(-1),
            _ => result
        };
    }

    private static bool DeleteRequired(JsRuntime rt, JsValue o, JsKey k)
    {
        if (!rt.Delete(o, k, out bool deleted)) return false;
        if (!deleted) return rt.TypeError("Cannot delete array element");
        return true;
    }

    private static bool MaybeElement(JsRuntime rt, JsValue o, JsKey k, out JsValue value)
    {
        if (!rt.Has(o, k, out bool has)) { value = JsValue.Empty; return false; }
        if (!has) { value = JsValue.Empty; return true; }
        value = rt.Get(o, k);
        return !value.IsEmpty;
    }

    private static bool WriteElement(JsRuntime rt, JsValue o, JsKey k, JsValue v) =>
        v.IsEmpty ? DeleteRequired(rt, o, k) : rt.Set(o, k, v);

    private static JsValue Rearrange(JsRuntime rt, JsValue o, ulong n, uint id, JsArgs a)
    {
        ulong lo = 0;
        if (id >= 19 && !rt.ToPosition(rt.Arg(a, 0), n, 0, out lo)) return JsValue.Empty;
        if (id == 32) // copyWithin
        {
            if (!rt.ToPosition(rt.Arg(a, 1), n, 0, out ulong from)) return JsValue.Empty;
            if (!rt.ToPosition(rt.Arg(a, 2), n, n, out ulong end)) return JsValue.Empty;
            ulong count = Math.Min(n - lo, end > from ? end - from : 0UL);
            if (count == 0) return o;
            uint list = FreeList(rt, o, n);
            if (list != 0)
            {
                if (lo == from) return o;
                if (!rt.Poll()) return JsValue.Empty;
                int first = (int)list + 1;
                Array.Copy(rt.Heap.Items, first + (int)from, rt.Heap.Items, first + (int)lo, (int)count);
                return o;
            }
            for (ulong j = 0; j < count; j++)
            {
                if ((j & 255) == 0 && !rt.Poll()) return JsValue.Empty;
                ulong i = lo > from ? count - j - 1 : j;
                JsKey src = rt.KeyAt(from + i);
                JsKey dest = rt.KeyAt(lo + i);
                if (!MaybeElement(rt, o, src, out JsValue v)) return JsValue.Empty;
                if (!WriteElement(rt, o, dest, v)) return JsValue.Empty;
            }
            return o;
        }

        ulong remove;
        if (id == 17) remove = Math.Min(n, 1UL);
        else if (id == 18 || a.Argc == 0) remove = 0;
        else if (a.Argc == 1) remove = n - lo;
        else
        {
            if (!rt.ToInteger(rt.Arg(a, 1), out double dc)) return JsValue.Empty;
            remove = dc <= 0.0 ? 0UL : dc >= n - lo ? n - lo : (ulong)dc;
        }
        ulong add = id == 18 ? a.Argc : id == 17 ? 0UL : (a.Argc > 2 ? (ulong)(a.Argc - 2) : 0UL);
        ulong len = n - remove + add;
        if (len > 9007199254740991UL) return rt.TypeErrorVal("Invalid length");

        if (id == 36) // toSpliced
        {
            if (len > 0xFFFF_FFFFUL) return rt.RangeErrorVal("Invalid array length");
            JsValue outArr = rt.NewArray(ReadOnlySpan<JsValue>.Empty);
            for (ulong i = 0; i < len; i++)
            {
                if ((i & 255) == 0 && !rt.Poll()) return JsValue.Empty;
                JsValue value = (i >= lo && i < lo + add)
                    ? rt.Arg(a, (uint)(i - lo) + 2)
                    : rt.Get(o, rt.KeyAt(i < lo ? i : i - add + remove));
                if (value.IsEmpty) return JsValue.Empty;
                rt.ArrayPush(outArr, value);
            }
            return outArr;
        }

        JsValue result;
        if (id == 17 && n > 0)
        {
            result = rt.Get(o, JsKey.Index(0));
            if (result.IsEmpty) return JsValue.Empty;
        }
        else if (id == 31)
        {
            result = ArraySlice(rt, o, lo, lo + remove);
            if (result.IsEmpty) return JsValue.Empty;
        }
        else if (id == 18)
        {
            result = JsValue.UInt(len);
        }
        else
        {
            result = JsValue.Undefined;
        }

        if (OpenGap(rt, o, n, lo, remove, add))
        {
            uint list = rt.Elems(o.Ix);
            uint argOff = id == 18 ? 0u : 2u;
            for (ulong i = 0; i < add; i++)
                rt.ListSet(list, (uint)(lo + i), rt.Arg(a, (uint)i + argOff));
            return result;
        }

        if (remove != add)
        {
            ulong count = n - lo - remove;
            for (ulong j = 0; j < count; j++)
            {
                if ((j & 255) == 0 && !rt.Poll()) return JsValue.Empty;
                ulong i = lo + (add > remove ? count - j - 1 : j);
                JsKey fromK = rt.KeyAt(i + remove);
                JsKey toK = rt.KeyAt(i + add);
                if (!MaybeElement(rt, o, fromK, out JsValue v)) return JsValue.Empty;
                if (!WriteElement(rt, o, toK, v)) return JsValue.Empty;
            }
            ulong drop = n > len ? n - len : 0UL;
            for (ulong j = 0; j < drop; j++)
            {
                if ((j & 255) == 0 && !rt.Poll()) return JsValue.Empty;
                if (!DeleteRequired(rt, o, rt.KeyAt(n - 1 - j))) return JsValue.Empty;
            }
        }
        uint argOffset = id == 18 ? 0u : 2u;
        for (ulong i = 0; i < add; i++)
        {
            if (!rt.Set(o, rt.KeyAt(lo + i), rt.Arg(a, (uint)i + argOffset))) return JsValue.Empty;
        }
        if (!rt.Set(o, Sym.LENGTH, JsValue.UInt(len))) return JsValue.Empty;
        return result;
    }

    // ============================================================================================
    // Dense Fast Paths (array_dense.blood)
    // ============================================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetElems(JsRuntime rt, uint o, uint list)
    {
        rt.Heap.Items[(int)(o + 1)] = (rt.Heap.Items[(int)(o + 1)] & 0xFFFF_FFFF_0000_0000UL) | list;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint FreeList(JsRuntime rt, JsValue o, ulong n)
    {
        if (rt.ClassOf(o) != CLASS_ARRAY || rt.InheritsElements(o.Ix) || n == 0 || n > 0x3FFF_FFFFUL) return 0;
        uint at = o.Ix;
        if ((rt.Heap.Items[(int)at] & (HF_FROZEN_ELEMS | HF_SEALED_ELEMS | HF_NO_EXTEND | HF_FIXED_LENGTH | HF_PROTO)) != 0) return 0;
        if ((rt.Shapes.Items[(int)rt.ShapeOf(at)].Flags & (SF_INDEXES | SF_NO_EXTEND)) != 0) return 0;
        uint list = rt.Elems(at);
        if (rt.ArrayLen(at) != n || n > rt.ListCap(list)) return 0;
        return list;
    }

    private static bool OpenGap(JsRuntime rt, JsValue o, ulong n, ulong lo, ulong remove, ulong add)
    {
        uint list = FreeList(rt, o, n);
        ulong len = n - remove + add;
        if (list == 0 || len > 0x3FFF_FFFFUL) return false;
        ulong cap = rt.ListCap(list);
        if (len > cap)
        {
            list = rt.GrowList(list, (uint)Math.Max(len, cap * 2));
            SetElems(rt, o.Ix, list);
        }
        int first = (int)list + 1;
        if (remove != add)
            rt.Heap.CopyWithin(first + (int)(lo + add), first + (int)(lo + remove), (int)(n - lo - remove));
        ulong[] heap = rt.Heap.Items;
        for (ulong i = len; i < n; i++) heap[first + (int)i] = JsValue.Empty.Bits;
        rt.SetArrayLen(o.Ix, (uint)len);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static JsValue Element(JsRuntime rt, JsValue o, ulong i)
    {
        if (rt.ClassOf(o) == CLASS_ARRAY)
        {
            uint list = rt.Elems(o.Ix);
            if (i < rt.ListCap(list))
            {
                JsValue v = rt.ListGet(list, (uint)i);
                if (!v.IsEmpty) return v;
            }
        }
        return rt.Get(o, rt.KeyAt(i));
    }

    private static JsValue FindDense(JsRuntime rt, JsValue o, ulong n, uint id, JsValue x, ulong lo, ulong hi)
    {
        uint list = FreeList(rt, o, n);
        if (list == 0 || hi > n) return JsValue.Empty;
        bool text = x.IsString;
        bool number = x.IsNumber;
        double num = number ? x.AsNum : 0.0;
        bool notNaN = number && !double.IsNaN(num);
        ulong[] heap = rt.Heap.Items;
        int baseIdx = (int)list + 1;
        for (ulong j = lo; j < hi; j++)
        {
            ulong i = id == 13 ? lo + (hi - 1 - j) : j;
            var v = new JsValue(heap[baseIdx + (int)i]);
            bool hit;
            if (v.Bits == x.Bits) hit = !number || id == 12 || notNaN;
            else if (number) hit = v.IsNumber && v.AsNum == num;
            else if (text) hit = v.IsString && rt.StrEq(v, x);
            else if (x.IsUndefined) hit = id == 12 && v.IsEmpty;
            else if (x.IsBigInt) hit = rt.StrictEq(v, x);
            else hit = false;
            if (hit) return id == 12 ? JsValue.True : JsValue.UInt(i);
        }
        return id == 12 ? JsValue.False : JsValue.Int(-1);
    }

    // ============================================================================================
    // Sort & V8-Compatible TimSort / Powersort (array.blood + lib_sort.blood)
    // ============================================================================================

    private static JsValue ArraySort(JsRuntime rt, JsValue o, ulong n, JsValue compare, bool copy)
    {
        if (n > rt.HeapLimit / 16) return rt.RangeErrorVal("Array too large to sort");
        var items = new ArenaVec<JsValue>((int)Math.Min(n, 4096UL));
        for (ulong i = 0; i < n; i++)
        {
            if ((i & 255) == 0 && !rt.Poll()) return JsValue.Empty;
            uint list = rt.ClassOf(o) == CLASS_ARRAY ? rt.Elems(o.Ix) : 0u;
            JsValue v = i < rt.ListCap(list) ? rt.ListGet(list, (uint)i) : JsValue.Empty;
            if (!v.IsEmpty) { items.Push(v); continue; }
            JsKey k = rt.KeyAt(i);
            if (!copy)
            {
                if (!rt.Has(o, k, out bool has)) return JsValue.Empty;
                if (!has) continue;
            }
            JsValue got = rt.Get(o, k);
            if (got.IsEmpty) return JsValue.Empty;
            items.Push(got);
        }

        int size = items.Count;
        int known = size;
        if (!compare.IsUndefined)
        {
            known = 0;
            for (int i = 0; i < size; i++)
            {
                if (!items.Items[i].IsUndefined) items.Items[known++] = items.Items[i];
            }
            for (int i = known; i < size; i++) items.Items[i] = JsValue.Undefined;
        }

        uint held = rt.NewList((uint)size);
        for (int i = 0; i < size; i++) rt.ListSet(held, (uint)i, items.Items[i]);
        uint savedTop = rt.Top;
        rt.Push(o);
        rt.Push(JsValue.Cell(held));
        try
        {
            if (!compare.IsUndefined)
            {
                items.Truncate(known);
                if (!TimSort(rt, compare, ref items)) return JsValue.Empty;
                for (int k = known; k < size; k++) items.Push(JsValue.Undefined);
            }
            else
            {
                var temp = ArenaVec<JsValue>.Filled(size, JsValue.Undefined);
                int width = 1;
                while (width < size)
                {
                    int start = 0;
                    while (start < size)
                    {
                        int mid = Math.Min(start + width, size);
                        int end = Math.Min(mid + width, size);
                        int l = start;
                        int r = mid;
                        for (int i = start; i < end; i++)
                        {
                            if ((i & 255) == 0 && !rt.Poll()) return JsValue.Empty;
                            bool takeLeft;
                            if (r == end) takeLeft = true;
                            else if (l == mid) takeLeft = false;
                            else if (!InOrder(rt, items.Items[l], items.Items[r], out takeLeft)) return JsValue.Empty;
                            if (takeLeft) temp.Items[i] = items.Items[l++];
                            else temp.Items[i] = items.Items[r++];
                        }
                        start = end;
                    }
                    (temp, items) = (items, temp);
                    width *= 2;
                }
            }
        }
        finally
        {
            rt.Top = savedTop;
        }

        if (copy) return rt.NewArray(items.AsReadOnlySpan());
        uint outList = FreeList(rt, o, n);
        if (outList != 0)
        {
            for (ulong i = 0; i < n; i++)
                rt.ListSet(outList, (uint)i, i < (ulong)size ? items.Items[(int)i] : JsValue.Empty);
            return o;
        }
        for (ulong i = 0; i < n; i++)
        {
            if ((i & 255) == 0 && !rt.Poll()) return JsValue.Empty;
            JsKey k = rt.KeyAt(i);
            if (i < (ulong)size)
            {
                if (!rt.Set(o, k, items.Items[(int)i])) return JsValue.Empty;
            }
            else
            {
                if (!DeleteRequired(rt, o, k)) return JsValue.Empty;
            }
        }
        return o;
    }

    private static bool InOrder(JsRuntime rt, JsValue a, JsValue b, out bool ordered)
    {
        if (b.IsUndefined) { ordered = true; return true; }
        if (a.IsUndefined) { ordered = false; return true; }
        JsValue x = rt.ToString(a);
        if (x.IsEmpty) { ordered = false; return false; }
        JsValue y = rt.ToString(b);
        if (y.IsEmpty) { ordered = false; return false; }
        ordered = rt.StrCmp(x, y) <= 0;
        return true;
    }

    private struct TimState
    {
        public JsValue F;
        public ulong Gallop;
        public List<(ulong Start, ulong Len, ulong Depth)> Runs;
    }

    private static bool SortOrder(JsRuntime rt, JsValue f, JsValue x, JsValue y, out double order)
    {
        JsValue result = rt.CallRooted(f, JsValue.Undefined, [x, y]);
        if (result.IsEmpty) { order = 0; return false; }
        if (!rt.ToNumber(result, out double v)) { order = 0; return false; }
        order = double.IsNaN(v) ? 0.0 : v;
        return true;
    }

    private static bool TimSort(JsRuntime rt, JsValue f, ref ArenaVec<JsValue> a)
    {
        ulong n = (ulong)a.Count;
        if (n < 2) return true;
        if (n < SORT_SHORT) return InsertSorted(rt, f, a.Items, 0, 0, n);
        var t = new TimState { F = f, Gallop = SORT_MIN_GALLOP, Runs = new List<(ulong, ulong, ulong)>(16) };
        int shift = 0;
        while ((n >> shift) >= SORT_MIN_MERGE) shift++;
        ulong rest = 0;
        ulong low = 0;
        while (low < n)
        {
            if (!rt.Poll()) return false;
            rest += n;
            ulong least = rest >> shift;
            rest -= least << shift;
            if (!CountRun(rt, f, a.Items, low, n, out ulong len)) return false;
            if (len < least)
            {
                ulong force = Math.Min(least, n - low);
                if (!InsertSorted(rt, f, a.Items, low, low + len, low + force)) return false;
                len = force;
            }
            if (t.Runs.Count > 0)
            {
                int top = t.Runs.Count - 1;
                ulong depth = BorderDepth(t.Runs[top].Start, t.Runs[top].Len, len, n);
                while (t.Runs.Count > 1 && t.Runs[t.Runs.Count - 2].Depth > depth)
                {
                    if (!MergeAt(rt, ref t, a.Items, t.Runs.Count - 2)) return false;
                }
                var last = t.Runs[t.Runs.Count - 1];
                t.Runs[t.Runs.Count - 1] = (last.Start, last.Len, depth);
            }
            t.Runs.Add((low, len, 0));
            low += len;
        }
        while (t.Runs.Count > 1)
        {
            int i = t.Runs.Count - 2;
            if (i > 0 && t.Runs[i - 1].Len < t.Runs[i + 1].Len) i--;
            if (!MergeAt(rt, ref t, a.Items, i)) return false;
        }
        return true;
    }

    private static ulong BorderDepth(ulong start, ulong len, ulong next, ulong n)
    {
        ulong l = 2 * start + len;
        ulong r = l + len + next;
        ulong depth = 0;
        while (true)
        {
            depth++;
            if (l >= n) { l -= n; r -= n; }
            else if (r >= n) return depth;
            l <<= 1;
            r <<= 1;
        }
    }

    private static bool CountRun(JsRuntime rt, JsValue f, JsValue[] a, ulong low, ulong high, out ulong len)
    {
        len = 1;
        if (low + 1 == high) return true;
        if (!SortOrder(rt, f, a[low + 1], a[low], out double cmp)) return false;
        bool falls = cmp < 0.0;
        ulong at = low + 2;
        while (at < high)
        {
            if (!SortOrder(rt, f, a[at], a[at - 1], out double c)) return false;
            if ((c < 0.0) != falls) break;
            at++;
        }
        if (falls)
        {
            ulong l = low;
            ulong r = at - 1;
            while (l < r)
            {
                (a[l], a[r]) = (a[r], a[l]);
                l++;
                r--;
            }
        }
        len = at - low;
        return true;
    }

    private static bool InsertSorted(JsRuntime rt, JsValue f, JsValue[] a, ulong low, ulong start, ulong high)
    {
        for (ulong i = start == low ? start + 1 : start; i < high; i++)
        {
            JsValue pivot = a[i];
            ulong l = low;
            ulong r = i;
            while (l < r)
            {
                ulong mid = l + ((r - l) >> 1);
                if (!SortOrder(rt, f, pivot, a[mid], out double c)) return false;
                if (c < 0.0) r = mid;
                else l = mid + 1;
            }
            for (ulong k = i; k > l; k--) a[k] = a[k - 1];
            a[l] = pivot;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong NextOffset(ulong offset, ulong most) => Math.Min(offset * 2 + 1, most);

    private static bool Beyond(JsRuntime rt, JsValue f, JsValue x, JsValue key, bool left, out bool res)
    {
        if (left)
        {
            if (!SortOrder(rt, f, x, key, out double c)) { res = false; return false; }
            res = c < 0.0;
            return true;
        }
        if (!SortOrder(rt, f, key, x, out double c2)) { res = false; return false; }
        res = !(c2 < 0.0);
        return true;
    }

    private static bool Gallop(JsRuntime rt, JsValue f, JsValue[] a, JsValue key, ulong baseIdx, ulong len, ulong hint, bool left, out ulong pos)
    {
        pos = 0;
        ulong last = 0;
        ulong offset = 1;
        if (!Beyond(rt, f, a[baseIdx + hint], key, left, out bool right)) return false;
        if (right)
        {
            ulong most = len - hint;
            while (offset < most)
            {
                if (!Beyond(rt, f, a[baseIdx + hint + offset], key, left, out bool b)) return false;
                if (!b) break;
                last = offset;
                offset = NextOffset(offset, most);
            }
            offset = Math.Min(offset, most) + hint;
            last += hint + 1;
        }
        else
        {
            ulong most = hint + 1;
            while (offset < most)
            {
                if (!Beyond(rt, f, a[baseIdx + hint - offset], key, left, out bool b)) return false;
                if (b) break;
                last = offset;
                offset = NextOffset(offset, most);
            }
            offset = Math.Min(offset, most);
            ulong from = hint + 1 - offset;
            offset = hint - last;
            last = from;
        }
        while (last < offset)
        {
            ulong mid = last + ((offset - last) >> 1);
            if (!Beyond(rt, f, a[baseIdx + mid], key, left, out bool b)) return false;
            if (b) last = mid + 1;
            else offset = mid;
        }
        pos = offset;
        return true;
    }

    private static bool MergeAt(JsRuntime rt, ref TimState t, JsValue[] a, int i)
    {
        (ulong from, ulong la, _) = t.Runs[i];
        (ulong baseIdx, ulong lb, ulong border) = t.Runs[i + 1];
        t.Runs[i] = (from, la + lb, border);
        t.Runs.RemoveAt(i + 1);

        if (!Gallop(rt, t.F, a, a[baseIdx], from, la, 0, false, out ulong skip)) return false;
        from += skip;
        la -= skip;
        if (la == 0) return true;
        if (!Gallop(rt, t.F, a, a[from + la - 1], baseIdx, lb, lb - 1, true, out lb)) return false;
        if (lb == 0) return true;
        return la <= lb
            ? MergeLow(rt, ref t, a, from, la, baseIdx, lb)
            : MergeHigh(rt, ref t, a, from, la, baseIdx, lb);
    }

    private static JsValue[] Piece(JsValue[] a, ulong from, ulong n)
    {
        var outArr = new JsValue[(int)n];
        Array.Copy(a, (int)from, outArr, 0, (int)n);
        return outArr;
    }

    private static bool MergeLow(JsRuntime rt, ref TimState t, JsValue[] a, ulong from, ulong left, ulong baseIdx, ulong right)
    {
        ulong la = left;
        ulong lb = right;
        JsValue[] temp = Piece(a, from, la);
        ulong dest = from;
        ulong i = 0;
        ulong j = baseIdx;
        a[dest++] = a[j++];
        lb--;
        ulong wins = 0;
        ulong losses = 0;
        bool galloping = false;
        bool again = false;
        while (lb > 0 && la > 1)
        {
            if (!galloping)
            {
                if (!SortOrder(rt, t.F, a[j], temp[i], out double cmp)) return false;
                if (cmp < 0.0)
                {
                    a[dest++] = a[j++];
                    lb--;
                    losses++;
                    wins = 0;
                }
                else
                {
                    a[dest++] = temp[i++];
                    la--;
                    wins++;
                    losses = 0;
                }
                if (lb > 0 && la > 1 && Math.Max(wins, losses) >= t.Gallop) { galloping = true; again = true; t.Gallop++; }
                continue;
            }
            if (!again && wins < SORT_MIN_GALLOP && losses < SORT_MIN_GALLOP)
            {
                t.Gallop++;
                galloping = false;
                wins = 0;
                losses = 0;
                continue;
            }
            again = false;
            t.Gallop = Math.Max(1UL, t.Gallop - 1);
            if (!Gallop(rt, t.F, temp, a[j], i, la, 0, false, out wins)) return false;
            for (ulong k = 0; k < wins; k++) a[dest + k] = temp[i + k];
            dest += wins;
            i += wins;
            la -= wins;
            if (la <= 1) break;
            a[dest++] = a[j++];
            lb--;
            if (lb == 0) break;
            if (!Gallop(rt, t.F, a, temp[i], j, lb, 0, true, out losses)) return false;
            for (ulong k = 0; k < losses; k++) a[dest + k] = a[j + k];
            dest += losses;
            j += losses;
            lb -= losses;
            if (lb == 0) break;
            a[dest++] = temp[i++];
            la--;
        }
        if (lb == 0 || la == 0)
        {
            for (ulong k = 0; k < la; k++) a[dest + k] = temp[i + k];
        }
        else
        {
            for (ulong k = 0; k < lb; k++) a[dest + k] = a[j + k];
            a[dest + lb] = temp[i];
        }
        return true;
    }

    private static bool MergeHigh(JsRuntime rt, ref TimState t, JsValue[] a, ulong from, ulong left, ulong baseIdx, ulong right)
    {
        ulong la = left;
        ulong lb = right;
        JsValue[] temp = Piece(a, baseIdx, lb);
        ulong dest = baseIdx + lb;
        ulong i = from + la;
        ulong j = lb;
        a[--dest] = a[--i];
        la--;
        ulong wins = 0;
        ulong losses = 0;
        bool galloping = false;
        bool again = false;
        while (la > 0 && lb > 1)
        {
            if (!galloping)
            {
                dest--;
                if (!SortOrder(rt, t.F, temp[j - 1], a[i - 1], out double cmp)) return false;
                if (cmp < 0.0)
                {
                    a[dest] = a[--i];
                    la--;
                    wins++;
                    losses = 0;
                }
                else
                {
                    a[dest] = temp[--j];
                    lb--;
                    losses++;
                    wins = 0;
                }
                if (la > 0 && lb > 1 && Math.Max(wins, losses) >= t.Gallop) { galloping = true; again = true; t.Gallop++; }
                continue;
            }
            if (!again && wins < SORT_MIN_GALLOP && losses < SORT_MIN_GALLOP)
            {
                t.Gallop++;
                galloping = false;
                wins = 0;
                losses = 0;
                continue;
            }
            again = false;
            t.Gallop = Math.Max(1UL, t.Gallop - 1);
            if (!Gallop(rt, t.F, a, temp[j - 1], from, la, la - 1, false, out ulong gw)) return false;
            wins = la - gw;
            for (ulong k = 0; k < wins; k++) a[--dest] = a[--i];
            la -= wins;
            if (la == 0) break;
            a[--dest] = temp[--j];
            lb--;
            if (lb == 1) break;
            if (!Gallop(rt, t.F, temp, a[i - 1], 0, lb, lb - 1, true, out ulong gl)) return false;
            losses = lb - gl;
            for (ulong k = 0; k < losses; k++) a[--dest] = temp[--j];
            lb -= losses;
            if (lb <= 1) break;
            a[--dest] = a[--i];
            la--;
        }
        if (la == 0 || lb == 0)
        {
            for (ulong k = 0; k < lb; k++) a[--dest] = temp[--j];
        }
        else
        {
            for (ulong k = 0; k < la; k++) a[--dest] = a[--i];
            a[dest - 1] = temp[j - 1];
        }
        return true;
    }

    // ============================================================================================
    // flat, flatMap, toLocaleString, Array.of, Array.from, concat (lib_array.blood)
    // ============================================================================================

    private static bool LibArrayDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue v = LibArrayExtra(rt, id, new JsArgs(baseReg, argc));
        if (v.IsEmpty) return false;
        rt.Ret = v;
        return true;
    }

    private struct FlatFrame
    {
        public JsValue Src;
        public ulong Index;
        public ulong Len;
        public double Depth;
    }

    private static JsValue LibArrayExtra(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue o = rt.ToObject(rt.This(a));
        if (o.IsEmpty) return JsValue.Empty;
        if (!rt.LengthOf(o, out ulong len)) return JsValue.Empty;

        if (id == 2) // toLocaleString
        {
            if (JoiningContains(rt, o)) return JsValue.EmptyString;
            rt.Joining.Push(o);
            try
            {
                StrBuf buf = StrBuf.New();
                for (ulong i = 0; i < len; i++)
                {
                    if ((i & 255) == 0 && !rt.Poll()) return JsValue.Empty;
                    if (i != 0) buf.PushValue(rt, rt.StrUnit(','));
                    JsValue v = rt.Get(o, rt.KeyAt(i));
                    if (v.IsEmpty) return JsValue.Empty;
                    if (!v.IsNullish)
                    {
                        JsValue item = rt.Invoke(v, Sym.TO_LOCALE_STRING, ReadOnlySpan<JsValue>.Empty);
                        if (item.IsEmpty) return JsValue.Empty;
                        JsValue text = rt.ToString(item);
                        if (text.IsEmpty) return JsValue.Empty;
                        buf.PushValue(rt, text);
                    }
                    if ((ulong)buf.Len > MAX_STRING || (ulong)buf.Len > rt.HeapLimit / 2)
                        return rt.RangeErrorVal("Invalid string length");
                }
                return rt.Build(buf);
            }
            finally
            {
                rt.Joining.Truncate(rt.Joining.Count - 1);
            }
        }

        JsValue x = rt.Arg(a, 0);
        if (id == 1 && !rt.IsCallable(x)) return rt.TypeErrorVal("Mapper must be a function");
        double depth;
        if (id == 1 || x.IsUndefined) depth = 1.0;
        else if (!rt.ToInteger(x, out depth)) return JsValue.Empty;

        JsValue result = LibSpeciesArray(rt, o, 0);
        if (result.IsEmpty) return JsValue.Empty;
        var frames = new Stack<FlatFrame>(8);
        var current = new FlatFrame { Src = o, Index = 0, Len = len, Depth = depth };
        ulong output = 0;

        uint savedTop = rt.Top;
        rt.Push(o);
        rt.Push(result);
        try
        {
            while (true)
            {
                if (current.Index >= current.Len)
                {
                    if (frames.Count == 0) break;
                    current = frames.Pop();
                    continue;
                }
                ulong i = current.Index++;
                if ((i & 255) == 0 && !rt.Poll()) return JsValue.Empty;
                JsKey k = rt.KeyAt(i);
                if (!rt.Has(current.Src, k, out bool has)) return JsValue.Empty;
                if (!has) continue;
                JsValue v = rt.Get(current.Src, k);
                if (v.IsEmpty) return JsValue.Empty;
                if (id == 1 && frames.Count == 0)
                {
                    v = rt.CallRooted(x, rt.Arg(a, 1), [v, JsValue.UInt(i), o]);
                    if (v.IsEmpty) return JsValue.Empty;
                }
                bool isArr = false;
                if (current.Depth > 0.0 && !rt.IsArray(v, out isArr)) return JsValue.Empty;
                if (isArr)
                {
                    if (frames.Count >= 65536) return rt.RangeErrorVal("Maximum flattening depth exceeded");
                    if (!rt.LengthOf(v, out ulong subLen)) return JsValue.Empty;
                    frames.Push(current);
                    current = new FlatFrame { Src = v, Index = 0, Len = subLen, Depth = current.Depth - 1.0 };
                }
                else
                {
                    if (output >= 9007199254740991UL) return rt.TypeErrorVal("Too many flattened elements");
                    if (!rt.Create(result, rt.KeyAt(output), v)) return JsValue.Empty;
                    output++;
                }
            }
        }
        finally
        {
            rt.Top = savedTop;
        }
        return result;
    }

    private static bool ArraySpeciesCtor(JsRuntime rt, JsValue src, out JsValue ctor)
    {
        ctor = JsValue.Undefined;
        if (!rt.IsArray(src, out bool isArr)) return false;
        if (!isArr) return true;
        JsValue c = rt.Get(src, Sym.CONSTRUCTOR);
        if (c.IsEmpty) return false;
        if (rt.IsConstructor(c))
        {
            JsValue intrinsic = rt.DefaultPrototype(c, F_ARRAY);
            if (intrinsic.IsEmpty) return false;
            if (c == intrinsic && intrinsic != rt.Proto(F_ARRAY)) return true;
        }
        if (c.IsObject)
        {
            c = rt.Get(c, Sym.AT_SPECIES);
            if (c.IsEmpty) return false;
            if (c.IsNull) return true;
        }
        if (c == rt.Proto(F_ARRAY)) return true;
        if (!c.IsUndefined && !rt.IsConstructor(c)) return rt.TypeError("Invalid array species");
        ctor = c;
        return true;
    }

    private static JsValue ArrayAlloc(JsRuntime rt, JsValue ctor, ulong n)
    {
        if (rt.IsConstructor(ctor) && ctor != rt.Proto(F_ARRAY))
            return rt.Construct(ctor, [JsValue.UInt(n)]);
        if (n > 0xFFFF_FFFFUL) return rt.RangeErrorVal("Invalid array length");
        return rt.NewArraySized((uint)n);
    }

    private static JsValue LibSpeciesArray(JsRuntime rt, JsValue o, ulong n)
    {
        if (!ArraySpeciesCtor(rt, o, out JsValue ctor)) return JsValue.Empty;
        return ArrayAlloc(rt, ctor, n);
    }

    private static JsValue LibArrayOf(JsRuntime rt, JsValue ctor, JsArgs a)
    {
        JsValue result = ArrayAlloc(rt, ctor, a.Argc);
        if (result.IsEmpty) return JsValue.Empty;
        for (uint i = 0; i < a.Argc; i++)
        {
            if (!rt.Create(result, JsKey.Index(i), rt.Arg(a, i))) return JsValue.Empty;
        }
        if (!rt.Set(result, Sym.LENGTH, JsValue.UInt(a.Argc))) return JsValue.Empty;
        return result;
    }

    private static JsValue LibArrayFrom(JsRuntime rt, JsValue ctor, JsValue src, JsValue map, JsValue thisVal)
    {
        if (!map.IsUndefined && !rt.IsCallable(map)) return rt.TypeErrorVal("Invalid mapping function");
        JsValue f = rt.GetMethod(src, Sym.AT_ITERATOR);
        if (f.IsEmpty) return JsValue.Empty;
        if (!f.IsUndefined)
        {
            JsValue result = rt.IsConstructor(ctor)
                ? rt.Construct(ctor, ReadOnlySpan<JsValue>.Empty)
                : rt.NewArray(ReadOnlySpan<JsValue>.Empty);
            if (result.IsEmpty) return JsValue.Empty;
            JsValue obj = rt.Call(f, src, ReadOnlySpan<JsValue>.Empty);
            if (obj.IsEmpty) return JsValue.Empty;
            if (!IteratorBuiltins.DirectIterator(rt, obj, out JsIter it)) return JsValue.Empty;

            ulong i = 0;
            uint savedTop = rt.Top;
            rt.Push(result);
            rt.Push(it.Object);
            rt.Push(it.Next);
            try
            {
                while (true)
                {
                    if (!rt.Step(it, out JsValue v, out bool done)) return JsValue.Empty;
                    if (done) break;
                    if (i >= 9007199254740991UL)
                    {
                        JsValue err = rt.NewError(P_TYPE_ERROR, "Too many iterator results");
                        IteratorBuiltins.CloseAfterThrow(rt, it);
                        return rt.FailVal(err);
                    }
                    JsValue x = map.IsUndefined ? v : rt.CallRooted(map, thisVal, [v, JsValue.UInt(i)]);
                    if (x.IsEmpty)
                    {
                        JsValue err = rt.Exc;
                        rt.ClearException();
                        IteratorBuiltins.CloseAfterThrow(rt, it);
                        return rt.FailVal(err);
                    }
                    if (!rt.Create(result, rt.KeyAt(i), x))
                    {
                        JsValue err = rt.Exc;
                        rt.ClearException();
                        IteratorBuiltins.CloseAfterThrow(rt, it);
                        return rt.FailVal(err);
                    }
                    i++;
                }
            }
            finally
            {
                rt.Top = savedTop;
            }
            if (!rt.Set(result, Sym.LENGTH, JsValue.UInt(i))) return JsValue.Empty;
            return result;
        }

        JsValue o = rt.ToObject(src);
        if (o.IsEmpty) return JsValue.Empty;
        if (!rt.LengthOf(o, out ulong n)) return JsValue.Empty;
        JsValue res = ArrayAlloc(rt, ctor, n);
        if (res.IsEmpty) return JsValue.Empty;
        uint top = rt.Top;
        rt.Push(o);
        rt.Push(res);
        try
        {
            for (ulong i = 0; i < n; i++)
            {
                if ((i & 255) == 0 && !rt.Poll()) return JsValue.Empty;
                JsKey k = rt.KeyAt(i);
                JsValue v = rt.Get(o, k);
                if (v.IsEmpty) return JsValue.Empty;
                JsValue x = map.IsUndefined ? v : rt.CallRooted(map, thisVal, [v, JsValue.UInt(i)]);
                if (x.IsEmpty) return JsValue.Empty;
                if (!rt.Create(res, k, x)) return JsValue.Empty;
            }
        }
        finally
        {
            rt.Top = top;
        }
        if (!rt.Set(res, Sym.LENGTH, JsValue.UInt(n))) return JsValue.Empty;
        return res;
    }

    private static JsValue LibArrayConcat(JsRuntime rt, JsValue o, JsArgs a)
    {
        JsValue result = LibSpeciesArray(rt, o, 0);
        if (result.IsEmpty) return JsValue.Empty;
        ulong index = 0;
        for (uint j = 0; j <= a.Argc; j++)
        {
            JsValue src = j == 0 ? o : rt.Arg(a, j - 1);
            JsValue spread = src.IsObject ? rt.Get(src, Sym.AT_IS_CONCAT_SPREADABLE) : JsValue.Undefined;
            if (spread.IsEmpty) return JsValue.Empty;
            bool shouldSpread;
            if (spread.IsUndefined)
            {
                if (!rt.IsArray(src, out shouldSpread)) return JsValue.Empty;
            }
            else
            {
                shouldSpread = rt.Truthy(spread);
            }
            if (shouldSpread)
            {
                if (!rt.LengthOf(src, out ulong n)) return JsValue.Empty;
                if (index + n > 9007199254740991UL) return rt.TypeErrorVal("Invalid length");
                for (ulong i = 0; i < n; i++)
                {
                    if ((i & 255) == 0 && !rt.Poll()) return JsValue.Empty;
                    if (!MaybeElement(rt, src, rt.KeyAt(i), out JsValue v)) return JsValue.Empty;
                    if (!v.IsEmpty && !rt.Create(result, rt.KeyAt(index), v)) return JsValue.Empty;
                    index++;
                }
            }
            else
            {
                if (index >= 9007199254740991UL) return rt.TypeErrorVal("Invalid length");
                if (!rt.Create(result, rt.KeyAt(index), src)) return JsValue.Empty;
                index++;
            }
        }
        if (!rt.Set(result, Sym.LENGTH, JsValue.UInt(index))) return JsValue.Empty;
        return result;
    }

    // ============================================================================================
    // Fast Substring Search (find.blood) & Cross-Realm Peek (peek.blood)
    // ============================================================================================

    internal static int FindText(JsRuntime rt, Chars text, Chars pat, int from)
    {
        if (pat.Len == 0) return from;
        if (pat.Len > text.Len || from < 0 || (uint)from + pat.Len > text.Len) return -1;
        if (!text.Wide && !pat.Wide)
        {
            int idx = rt.Narrow(text)[from..].IndexOf(rt.Narrow(pat));
            return idx < 0 ? -1 : from + idx;
        }
        if (text.Wide && pat.Wide)
        {
            int idx = rt.UnitsOf(text)[from..].IndexOf(rt.UnitsOf(pat));
            return idx < 0 ? -1 : from + idx;
        }
        if (text.Wide)
        {
            ReadOnlySpan<byte> pb = rt.Narrow(pat);
            ushort[] wide = new ushort[pb.Length];
            for (int i = 0; i < pb.Length; i++) wide[i] = pb[i];
            int idx = rt.UnitsOf(text)[from..].IndexOf(wide);
            return idx < 0 ? -1 : from + idx;
        }
        ReadOnlySpan<ushort> pu = rt.UnitsOf(pat);
        byte[] thin = new byte[pu.Length];
        for (int i = 0; i < pu.Length; i++)
        {
            if (pu[i] > 255) return -1;
            thin[i] = (byte)pu[i];
        }
        int r = rt.Narrow(text)[from..].IndexOf(thin);
        return r < 0 ? -1 : from + r;
    }

    internal static bool PeekProperty(JsRuntime rt, uint o, uint? index, ReadOnlySpan<byte> name, out JsValue value)
    {
        value = JsValue.Empty;
        if (rt.Terminated) return false;
        JsKey key;
        if (index.HasValue) key = JsKey.Index(index.Value);
        else if (!rt.FindKey(name, out key)) return false;

        uint at = o;
        for (int hop = 0; hop < 64; hop++)
        {
            byte cls = rt.KindOf(at);
            if (cls == CLASS_ARRAY)
            {
                if (key.Bits == Sym.LENGTH.Bits) return PeekableValue(rt, rt.Val(at + 2), out value);
            }
            else if (JsRuntime.IsExotic(cls))
            {
                return false;
            }
            if ((rt.Heap.Items[(int)at] & HF_LAZY) != 0 && (cls == CLASS_STATE || key == Sym.LENGTH || key == Sym.NAME || key == Sym.PROTOTYPE))
                return false;
            if (key.IsIndex)
            {
                uint list = rt.Elems(at);
                if (key.Ix < rt.ListCap(list))
                {
                    JsValue v = rt.ListGet(list, key.Ix);
                    if (!v.IsEmpty) return PeekableValue(rt, v, out value);
                }
            }
            uint shape = rt.ShapeOf(at);
            uint pos = rt.FindProp(shape, key);
            if (pos != NIL)
            {
                Prop p = rt.PropAt(shape, pos);
                if ((p.Flags & ACCESSOR) != 0) return false;
                return PeekableValue(rt, rt.Val(rt.SlotAt(at, shape, p.Slot)), out value);
            }
            at = rt.Shapes.Items[(int)shape].Proto;
            if (at == 0) { value = JsValue.Undefined; return true; }
        }
        return false;
    }

    private static bool PeekableValue(JsRuntime rt, JsValue v, out JsValue result)
    {
        if (v.IsSymbol || v.IsBigInt || v.IsEmpty) { result = JsValue.Empty; return false; }
        if (v.IsString && (rt.Heap.Items[(int)v.Ix] & (HF_ROPE | HF_WIDE)) != 0) { result = JsValue.Empty; return false; }
        result = v;
        return true;
    }
}
