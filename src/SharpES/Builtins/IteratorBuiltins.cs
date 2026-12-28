using System.Runtime.CompilerServices;
using static SharpES.Constants;

namespace SharpES.Builtins;

/// <summary>
/// Iterators, ArrayIterator, StringIterator, AsyncIterator, AsyncFromSyncIterator,
/// Array.fromAsync, and ES2025 Iterator Helpers (map, filter, take, drop, flatMap,
/// reduce, toArray, forEach, some, every, find, concat, includes, join, chunks,
/// windows, zip, zipKeyed).
/// Direct port of blood-browser iterator.blood, lib_iterator.blood,
/// lib_iterator_more.blood, lib_zip.blood, and lib_async.blood.
/// </summary>
public static class IteratorBuiltins
{
    private const uint F_ITERATOR_LIB = 119;
    private const uint F_ARRAY_FROM_ASYNC = 118;

    private const uint HELP_INCLUDES = 23;
    private const uint HELP_JOIN = 24;
    private const uint HELP_CHUNKS = 25;
    private const uint HELP_WINDOWS = 26;
    private const uint HELP_ZIP = 27;
    private const uint HELP_KEYED = 28;

    private const uint ZIP_SHORTEST = 0;
    private const uint ZIP_LONGEST = 1;
    private const uint ZIP_STRICT = 2;

    public static void Install(JsRuntime rt)
    {
        InstallCoreIterators(rt);
        InstallHelpers(rt);
        InstallAsyncIterators(rt);

        rt.IterateHook = static (r, v) =>
        {
            bool ok = Iterate(r, v, out JsIter it);
            return (ok, it);
        };
        rt.StepHook = static (r, it) =>
        {
            bool ok = Step(r, it, out JsValue val, out bool done);
            return (ok, val, done);
        };
        rt.CloseIterHook = CloseIter;
        rt.AsyncIterateHook = static (r, v) =>
        {
            bool ok = AsyncIterate(r, v, out JsIter it);
            return (ok, it);
        };
        rt.AppendRestHook = AppendRest;
        rt.PlainIteratorHook = PlainIterator;
    }

    internal static void EnsureFromAsync(JsRuntime rt)
    {
        JsValue arrCtor = rt.Proto(F_ARRAY);
        JsValue fromAsync = rt.Proto(F_ARRAY_FROM_ASYNC);
        if (arrCtor.IsObject && fromAsync.IsObject)
            rt.DefineFlags(arrCtor, rt.Key("fromAsync"), fromAsync, HIDDEN);
    }

    // ============================================================================================
    // Core Iterator Protocol & Built-in Array/String Iterators (iterator.blood)
    // ============================================================================================

    private static void InstallCoreIterators(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(IteratorDispatch));
        JsValue iterator = rt.Proto(P_ITERATOR);
        rt.Install(iterator, m, [new Def("@@iterator", 0)]);

        JsValue array = rt.Proto(P_ARRAY);
        rt.Install(array, m, [new Def("keys", 1), new Def("entries", 2)]);
        JsValue values = rt.NewNative(m, 3, "values", 0);
        rt.SetIntrinsic(F_ARRAY_VALUES, values);
        rt.DefineFlags(array, rt.Key("values"), values, HIDDEN);
        rt.DefineFlags(array, Sym.AT_ITERATOR, values, HIDDEN);

        JsValue ap = rt.Proto(P_ARRAY_ITERATOR);
        rt.SetTag(ap, "Array Iterator");
        JsValue next = rt.NewNative(m, 4, "next", 0);
        rt.DefineFlags(ap, Sym.NEXT, next, HIDDEN);
        rt.SetIntrinsic(F_ARRAY_ITERATOR_NEXT, next);

        JsValue sp = rt.Proto(P_STRING_ITERATOR);
        rt.SetTag(sp, "String Iterator");
        JsValue step = rt.NewNative(m, 6, "next", 0);
        rt.DefineFlags(sp, Sym.NEXT, step, HIDDEN);
        rt.SetIntrinsic(F_STRING_ITERATOR_NEXT, step);

        JsValue walk = rt.NewNative(m, 5, "[Symbol.iterator]", 0);
        rt.DefineFlags(rt.Proto(P_STRING), Sym.AT_ITERATOR, walk, HIDDEN);
        rt.SetIntrinsic(F_STRING_VALUES, walk);
    }

    internal static JsValue ArrayIterator(JsRuntime rt, JsValue o, ulong mode) =>
        rt.NewStateObject(rt.Proto(P_ARRAY_ITERATOR), STATE_ARRAY_ITERATOR, [o, JsValue.Int(0), JsValue.Raw(mode)]);

    internal static bool Iterate(JsRuntime rt, JsValue v, out JsIter iter)
    {
        iter = default;
        JsValue f = rt.GetMethod(v, Sym.AT_ITERATOR);
        if (f.IsEmpty) return false;
        if (f.IsUndefined) return rt.TypeError("Value is not iterable");
        JsValue obj = v.IsObject && f == rt.Proto(F_ARRAY_VALUES)
            ? ArrayIterator(rt, v, 3)
            : rt.Call(f, v, ReadOnlySpan<JsValue>.Empty);
        if (obj.IsEmpty) return false;
        if (!obj.IsObject) return rt.TypeError("Iterator is not an object");
        JsValue next = rt.Get(obj, Sym.NEXT);
        if (next.IsEmpty) return false;
        iter = new JsIter(obj, next);
        return true;
    }

    internal static bool DirectIterator(JsRuntime rt, JsValue v, out JsIter iter)
    {
        iter = default;
        if (!v.IsObject) return rt.TypeError("Iterator must be an object");
        JsValue next = rt.Get(v, Sym.NEXT);
        if (next.IsEmpty) return false;
        iter = new JsIter(v, next);
        return true;
    }

    internal static uint PlainIterator(JsRuntime rt, JsIter it)
    {
        if (rt.ClassOf(it.Object) != CLASS_STATE) return 0;
        uint kind = (uint)rt.Hidden(it.Object, 0).Bits;
        uint nextIntrinsic = kind switch
        {
            STATE_ARRAY_ITERATOR => F_ARRAY_ITERATOR_NEXT,
            STATE_STRING_ITERATOR => F_STRING_ITERATOR_NEXT,
            STATE_MAP_ITERATOR => F_MAP_ITERATOR_NEXT,
            STATE_SET_ITERATOR => F_SET_ITERATOR_NEXT,
            _ => 0u
        };
        if (nextIntrinsic == 0) return 0;
        return it.Next == rt.Proto(nextIntrinsic) ? kind : 0u;
    }

    internal static bool Step(JsRuntime rt, JsIter it, out JsValue value, out bool done)
    {
        value = JsValue.Undefined;
        done = true;
        uint kind = PlainIterator(rt, it);
        if (kind != 0)
        {
            if (!rt.Tick()) return false;
            rt.NoGc++;
            try
            {
                return kind <= STATE_STRING_ITERATOR
                    ? IteratorNext(rt, it.Object, kind, out value, out done)
                    : CollectionsBuiltins.CollectionNext(rt, it.Object, kind, out value, out done);
            }
            finally
            {
                rt.NoGc--;
            }
        }
        JsValue o = rt.Call(it.Next, it.Object, ReadOnlySpan<JsValue>.Empty);
        if (o.IsEmpty) return false;
        if (!o.IsObject) return rt.TypeError("Iterator result is not an object");
        JsValue doneVal = rt.Get(o, Sym.DONE);
        if (doneVal.IsEmpty) return false;
        if (rt.Truthy(doneVal))
        {
            done = true;
            value = JsValue.Undefined;
            return true;
        }
        value = rt.Get(o, Sym.VALUE);
        if (value.IsEmpty) return false;
        done = false;
        return true;
    }

    internal static bool CloseIter(JsRuntime rt, JsIter it)
    {
        JsValue f = rt.GetMethod(it.Object, Sym.RETURN);
        if (f.IsEmpty) return false;
        if (f.IsUndefined) return true;
        JsValue result = rt.Call(f, it.Object, ReadOnlySpan<JsValue>.Empty);
        if (result.IsEmpty) return false;
        if (!result.IsObject) return rt.TypeError("Iterator return must produce an object");
        return true;
    }

    internal static void CloseAfterThrow(JsRuntime rt, JsIter it)
    {
        JsValue saved = rt.Exc;
        rt.ClearException();
        CloseIter(rt, it);
        rt.Exc = saved;
    }

    internal static bool AppendRest(JsRuntime rt, JsValue outArr, JsIter it)
    {
        if (PlainIterator(rt, it) == STATE_ARRAY_ITERATOR && rt.Hidden(it.Object, 3).Bits == 3)
        {
            JsValue o = rt.Hidden(it.Object, 1);
            JsValue index = rt.Hidden(it.Object, 2);
            if (rt.ClassOf(o) == CLASS_ARRAY && index.IsInt)
            {
                uint list = rt.Elems(o.Ix);
                uint i = index.Ix;
                uint n = Math.Min(rt.ArrayLen(o.Ix), rt.ListCap(list));
                while (i < n)
                {
                    if (!rt.Tick()) return false;
                    JsValue v = rt.ListGet(list, i);
                    if (v.IsEmpty) break;
                    rt.ArrayPush(outArr, v);
                    i++;
                }
                rt.SetHidden(it.Object, 2, JsValue.UInt(i));
                if (!rt.Tick()) return false;
            }
        }
        while (true)
        {
            if (!Step(rt, it, out JsValue v, out bool done)) return false;
            if (done) break;
            rt.ArrayPush(outArr, v);
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint CharEnd(JsRuntime rt, Chars c, uint i)
    {
        uint j = i + 1;
        uint first = rt.UnitAt(c, i);
        if (first >= 0xD800 && first < 0xDC00 && j < c.Len)
        {
            uint second = rt.UnitAt(c, j);
            if (second >= 0xDC00 && second < 0xE000) j++;
        }
        return j;
    }

    internal static bool WalksString(JsRuntime rt, JsValue x, JsValue method, out bool walks)
    {
        walks = false;
        if (!x.IsString || method != rt.Proto(F_STRING_VALUES)) return true;
        if (!rt.GetOwn(rt.Proto(P_STRING_ITERATOR).Ix, Sym.NEXT, out Desc? d)) return false;
        walks = d.HasValue && !d.Value.IsAccessor && d.Value.Value == rt.Proto(F_STRING_ITERATOR_NEXT);
        return true;
    }

    private static bool IteratorDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue thisVal = rt.This(new JsArgs(baseReg, argc));
        JsValue res = IteratorCall(rt, id, thisVal);
        if (res.IsEmpty) return false;
        rt.Ret = res;
        return true;
    }

    private static JsValue IteratorCall(JsRuntime rt, uint id, JsValue thisVal)
    {
        if (id == 0) return thisVal;
        if (id <= 3)
        {
            JsValue o = rt.ToObject(thisVal);
            if (o.IsEmpty) return JsValue.Empty;
            return ArrayIterator(rt, o, id);
        }
        if (id == 5)
        {
            if (thisVal.IsNullish) return rt.TypeErrorVal("String iterator needs a receiver");
            JsValue s = rt.ToString(thisVal);
            if (s.IsEmpty) return JsValue.Empty;
            return rt.NewStateObject(rt.Proto(P_STRING_ITERATOR), STATE_STRING_ITERATOR, [s, JsValue.Int(0)]);
        }
        if (!IteratorNext(rt, thisVal, id == 4 ? STATE_ARRAY_ITERATOR : STATE_STRING_ITERATOR, out JsValue v, out bool done))
            return JsValue.Empty;
        return rt.IterResult(done ? JsValue.Undefined : v, done);
    }

    private static bool IteratorNext(JsRuntime rt, JsValue thisVal, uint kind, out JsValue value, out bool done)
    {
        value = JsValue.Undefined;
        done = true;
        if (!rt.IsState(thisVal, kind)) return rt.TypeError("Invalid iterator receiver");
        JsValue o = rt.Hidden(thisVal, 1);
        if (o.IsUndefined) return true;
        JsValue index = rt.Hidden(thisVal, 2);
        ulong i = (ulong)index.AsNum;
        ulong len;
        if (kind == STATE_STRING_ITERATOR)
        {
            len = rt.StrLen(o);
        }
        else if (rt.ClassOf(o) == CLASS_TYPED_ARRAY)
        {
            if (!TypedArrayBuiltins.TryViewLength(rt, o, out len))
                return rt.TypeError("Invalid typed array iterator");
        }
        else
        {
            if (!rt.LengthOf(o, out len)) return false;
        }
        if (i >= len)
        {
            rt.SetHidden(thisVal, 1, JsValue.Undefined);
            return true;
        }
        if (kind == STATE_STRING_ITERATOR)
        {
            Chars c = rt.CharsOf(o);
            uint j = CharEnd(rt, c, (uint)i);
            rt.SetHidden(thisVal, 2, JsValue.UInt(j));
            value = rt.Substring(o, (uint)i, j);
            done = false;
            return true;
        }
        rt.SetHidden(thisVal, 2, JsValue.UInt(i + 1));
        ulong mode = rt.Hidden(thisVal, 3).Bits;
        if (mode == 1)
        {
            value = index;
            done = false;
            return true;
        }
        JsValue v = rt.IndexFast(o, index);
        if (v.IsEmpty)
        {
            if (rt.HasException) return false;
            v = rt.Get(o, rt.KeyAt(i));
            if (v.IsEmpty) return false;
        }
        value = mode == 2 ? rt.NewArray([index, v]) : v;
        done = false;
        return true;
    }

    // ============================================================================================
    // Iterator & ES2025 Iterator Helpers (lib_iterator.blood, lib_iterator_more.blood, lib_zip.blood)
    // ============================================================================================

    private static void InstallHelpers(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(HelperDispatch));
        JsValue p = rt.Proto(P_ITERATOR);
        JsValue ctor = rt.NewCtor(m, 0, "Iterator", 0, p);
        rt.SetIntrinsic(F_ITERATOR_LIB, ctor);
        rt.DefineGlobal("Iterator", ctor);
        rt.Install(ctor, m,
        [
            new Def("from", 1, 1),
            new Def("concat", 7),
            new Def("zip", HELP_ZIP, 1),
            new Def("zipKeyed", HELP_KEYED, 1)
        ]);
        rt.Install(p, m,
        [
            new Def("map", 2, 1),
            new Def("filter", 3, 1),
            new Def("take", 4, 1),
            new Def("drop", 5, 1),
            new Def("flatMap", 6, 1),
            new Def("reduce", 8, 1),
            new Def("toArray", 9),
            new Def("forEach", 10, 1),
            new Def("some", 11, 1),
            new Def("every", 12, 1),
            new Def("find", 13, 1),
            new Def("constructor", 14, 0, DefKind.Getter),
            new Def("constructor", 15, 0, DefKind.Setter),
            new Def("@@toStringTag", 16, 0, DefKind.Getter),
            new Def("@@toStringTag", 17, 0, DefKind.Setter),
            new Def("@@dispose", 18),
            new Def("includes", HELP_INCLUDES, 1),
            new Def("join", HELP_JOIN, 1),
            new Def("chunks", HELP_CHUNKS, 1),
            new Def("windows", HELP_WINDOWS, 1)
        ]);

        JsValue helper = rt.Proto(P_ITERATOR_HELPER);
        rt.ChangeProto(helper.Ix, p.Ix);
        rt.SetTag(helper, "Iterator Helper");
        rt.Install(helper, m, [new Def("next", 19), new Def("return", 20)]);

        JsValue wrap = rt.Proto(P_WRAP_ITERATOR);
        rt.ChangeProto(wrap.Ix, p.Ix);
        rt.Install(wrap, m, [new Def("next", 21), new Def("return", 22)]);
    }

    private static bool HelperDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        JsValue v = IteratorHelperCall(rt, id, new JsArgs(baseReg, argc));
        if (v.IsEmpty) return false;
        rt.Ret = v;
        return true;
    }

    private static bool Flattenable(JsRuntime rt, JsValue x, bool strings, out JsIter iter)
    {
        iter = default;
        if (!x.IsObject && !(strings && x.IsString))
            return rt.TypeError("Not an iterable object");
        JsValue method = rt.GetMethod(x, Sym.AT_ITERATOR);
        if (method.IsEmpty) return false;
        JsValue obj = method.IsUndefined ? x : rt.Call(method, x, ReadOnlySpan<JsValue>.Empty);
        if (obj.IsEmpty) return false;
        return DirectIterator(rt, obj, out iter);
    }

    private static JsValue HelperArg(JsRuntime rt, uint id, JsValue x)
    {
        if (id == 4 || id == 5)
        {
            if (!rt.ToNumber(x, out double n)) return JsValue.Empty;
            double count = JsNum.ToInteger(n);
            if (double.IsNaN(n) || count < 0.0 || (!double.IsPositiveInfinity(n) && count > 9007199254740991.0))
                return rt.RangeErrorVal("Invalid iterator limit");
            return JsValue.Num(count);
        }
        if (id != 9 && !rt.IsCallable(x)) return rt.TypeErrorVal("Callback is not callable");
        return x;
    }

    private static JsValue IteratorHelperCall(JsRuntime rt, uint id, JsArgs a)
    {
        JsValue thisVal = rt.This(a);
        JsValue x = rt.Arg(a, 0);

        if (id == 0)
        {
            if (rt.NewTarget.IsUndefined || rt.NewTarget == rt.Callee(a))
                return rt.TypeErrorVal("Iterator is abstract");
            JsValue p = rt.ProtoFromNewTarget(P_ITERATOR);
            if (p.IsEmpty) return JsValue.Empty;
            return rt.NewObjectWith(p, CLASS_OBJECT, 0);
        }
        if (id == 1) // Iterator.from
        {
            if (!Flattenable(rt, x, true, out JsIter it)) return JsValue.Empty;
            JsValue inst = rt.OrdinaryInstance(rt.Proto(F_ITERATOR_LIB), it.Object);
            if (inst.IsEmpty) return JsValue.Empty;
            if (inst == JsValue.True) return it.Object;
            return rt.NewStateObject(rt.Proto(P_WRAP_ITERATOR), STATE_WRAP_ITERATOR, [it.Object, it.Next]);
        }
        if (id == 7) // Iterator.concat
        {
            uint list = rt.NewList(2 * a.Argc + 1);
            rt.ListSet(list, 0, JsValue.Raw(a.Argc));
            for (uint i = 0; i < a.Argc; i++)
            {
                JsValue item = rt.Arg(a, i);
                if (!item.IsObject) return rt.TypeErrorVal("Expected iterable object");
                JsValue method = rt.GetMethod(item, Sym.AT_ITERATOR);
                if (method.IsEmpty) return JsValue.Empty;
                if (method.IsUndefined) return rt.TypeErrorVal("Expected iterable");
                rt.ListSet(list, 1 + 2 * i, item);
                rt.ListSet(list, 2 + 2 * i, method);
            }
            return MakeHelper(rt, id, new JsIter(JsValue.Undefined, JsValue.Undefined), JsValue.Cell(list));
        }
        if (id == 14) return rt.Proto(F_ITERATOR_LIB);
        if (id == 16) return rt.Str("Iterator");
        if (id == 15 || id == 17)
        {
            if (!thisVal.IsObject || thisVal == rt.Proto(P_ITERATOR))
                return rt.TypeErrorVal("Read-only property");
            JsKey k = id == 15 ? Sym.CONSTRUCTOR : Sym.AT_TO_STRING_TAG;
            if (!rt.GetOwn(thisVal.Ix, k, out Desc? own)) return JsValue.Empty;
            if (own.HasValue) { if (!rt.Set(thisVal, k, x)) return JsValue.Empty; }
            else { if (!rt.Create(thisVal, k, x)) return JsValue.Empty; }
            return JsValue.Undefined;
        }
        if (id == 18) // @@dispose
        {
            JsValue f = rt.GetMethod(thisVal, Sym.RETURN);
            if (f.IsEmpty) return JsValue.Empty;
            if (!f.IsUndefined && rt.Call(f, thisVal, ReadOnlySpan<JsValue>.Empty).IsEmpty) return JsValue.Empty;
            return JsValue.Undefined;
        }
        if (id >= HELP_INCLUDES) return MoreHelpers(rt, id, thisVal, x, rt.Arg(a, 1));
        if (id >= 21) // WrapForValidIterator
        {
            if (!rt.IsState(thisVal, STATE_WRAP_ITERATOR))
                return rt.TypeErrorVal("Invalid wrapper receiver");
            JsValue obj = rt.Hidden(thisVal, 1);
            if (id == 21) return rt.Call(rt.Hidden(thisVal, 2), obj, ReadOnlySpan<JsValue>.Empty);
            JsValue f = rt.GetMethod(obj, Sym.RETURN);
            if (f.IsEmpty) return JsValue.Empty;
            if (f.IsUndefined) return rt.IterResult(JsValue.Undefined, true);
            return rt.Call(f, obj, ReadOnlySpan<JsValue>.Empty);
        }
        if (id >= 19) return HelperResume(rt, thisVal, id == 20);
        if (!thisVal.IsObject) return rt.TypeErrorVal("Expected an iterator object");

        JsValue arg = HelperArg(rt, id, x);
        if (arg.IsEmpty)
        {
            CloseAfterThrow(rt, new JsIter(thisVal, JsValue.Undefined));
            return JsValue.Empty;
        }
        if (!DirectIterator(rt, thisVal, out JsIter iter)) return JsValue.Empty;
        if (id <= 6) return MakeHelper(rt, id, iter, arg);
        return ConsumeIterator(rt, iter, id, arg, a.Argc > 1 ? rt.Arg(a, 1) : JsValue.Empty);
    }

    private static JsValue ConsumeIterator(JsRuntime rt, JsIter it, uint id, JsValue cb, JsValue initial)
    {
        JsValue acc = id == 9 ? rt.NewArray(ReadOnlySpan<JsValue>.Empty) : initial;
        ulong i = 0;
        uint savedTop = rt.Top;
        rt.Push(it.Object);
        rt.Push(it.Next);
        uint itemSlot = rt.Push(JsValue.Undefined);
        try
        {
            while (true)
            {
                if (!Step(rt, it, out JsValue x, out bool done)) return JsValue.Empty;
                if (done) break;
                JsValue idx = JsValue.UInt(i++);
                if (id == 9) { rt.ArrayPush(acc, x); continue; }
                if (id == 8 && acc.IsEmpty) { acc = x; continue; }
                rt.Put(itemSlot, x);
                JsValue v = id == 8
                    ? rt.CallRooted(cb, JsValue.Undefined, [acc, x, idx])
                    : rt.CallRooted(cb, JsValue.Undefined, [x, idx]);
                if (v.IsEmpty)
                {
                    CloseAfterThrow(rt, it);
                    return JsValue.Empty;
                }
                if (id == 8) acc = v;
                if (id >= 11 && rt.Truthy(v) == (id != 12))
                {
                    if (!CloseIter(rt, it)) return JsValue.Empty;
                    return id == 13 ? x : JsValue.Bool(id == 11);
                }
            }
        }
        finally
        {
            rt.Top = savedTop;
        }
        if (id == 8 && acc.IsEmpty) return rt.TypeErrorVal("Reduce of empty iterator with no initial value");
        if (id <= 9) return acc;
        if (id == 11 || id == 12) return JsValue.Bool(id == 12);
        return JsValue.Undefined;
    }

    private static JsValue MakeHelper(JsRuntime rt, uint id, JsIter it, JsValue arg) =>
        rt.NewStateObject(rt.Proto(P_ITERATOR_HELPER), STATE_ITERATOR_HELPER,
            [JsValue.Raw(id), it.Object, it.Next, arg, JsValue.UInt(0), JsValue.Undefined, JsValue.Undefined, JsValue.Raw(0)]);

    private static JsValue HelperResume(JsRuntime rt, JsValue o, bool closing)
    {
        if (!rt.IsState(o, STATE_ITERATOR_HELPER)) return rt.TypeErrorVal("Invalid iterator helper receiver");
        ulong state = rt.Hidden(o, 8).Bits;
        if (state == 3) return rt.IterResult(JsValue.Undefined, true);
        if (state == 1) return rt.TypeErrorVal("Iterator helper already running");
        rt.SetHidden(o, 8, JsValue.Raw(closing && state == 0 ? 3UL : 1UL));
        bool done = true;
        try
        {
            var outer = new JsIter(rt.Hidden(o, 2), rt.Hidden(o, 3));
            if (closing)
            {
                if (rt.Hidden(o, 1).Ix >= HELP_ZIP && !ZipClose(rt, rt.Hidden(o, 4).Ix))
                    return JsValue.Empty;
                var inner = new JsIter(rt.Hidden(o, 6), rt.Hidden(o, 7));
                if (inner.Object.IsObject && !CloseIter(rt, inner))
                {
                    if (outer.Object.IsObject) CloseAfterThrow(rt, outer);
                    return JsValue.Empty;
                }
                if (outer.Object.IsObject && !CloseIter(rt, outer)) return JsValue.Empty;
            }
            else
            {
                if (!HelperAdvance(rt, o, outer, out JsValue x, out bool finished)) return JsValue.Empty;
                if (!finished)
                {
                    done = false;
                    return rt.IterResult(x, false);
                }
            }
            return rt.IterResult(JsValue.Undefined, true);
        }
        finally
        {
            rt.SetHidden(o, 8, JsValue.Raw(done ? 3UL : 2UL));
            if (done)
            {
                for (uint i = 2; i < 8; i++) rt.SetHidden(o, i, JsValue.Undefined);
            }
        }
    }

    private static bool HelperAdvance(JsRuntime rt, JsValue o, JsIter it, out JsValue value, out bool done)
    {
        value = JsValue.Undefined;
        done = true;
        uint id = rt.Hidden(o, 1).Ix;
        JsValue arg = rt.Hidden(o, 4);
        if (id >= HELP_ZIP)
        {
            if (!ZipNext(rt, arg.Ix, id == HELP_KEYED, out value, out done))
            {
                ZipAfterThrow(rt, arg.Ix);
                return false;
            }
            return true;
        }
        if (id >= HELP_CHUNKS)
            return GroupNext(rt, o, it, id, arg.Ix, out value, out done);
        if (id == 4) // take
        {
            if (arg.AsNum == 0.0)
            {
                if (!CloseIter(rt, it)) return false;
                return true;
            }
            rt.SetHidden(o, 4, JsValue.Num(arg.AsNum - 1.0));
        }
        else if (id == 5) // drop
        {
            double n = arg.AsNum;
            while (n > 0.0)
            {
                if (!StepOnly(rt, it, out bool hasMore)) return false;
                if (!hasMore) return true;
                n -= 1.0;
            }
            rt.SetHidden(o, 4, JsValue.Int(0));
        }

        while (true)
        {
            var inner = new JsIter(rt.Hidden(o, 6), rt.Hidden(o, 7));
            if (inner.Object.IsObject)
            {
                if (!Step(rt, inner, out JsValue nextVal, out bool innerDone))
                {
                    if (id == 6) CloseAfterThrow(rt, it);
                    return false;
                }
                if (!innerDone)
                {
                    value = nextVal;
                    done = false;
                    return true;
                }
                rt.SetHidden(o, 6, JsValue.Undefined);
                rt.SetHidden(o, 7, JsValue.Undefined);
            }

            JsValue idx = rt.Hidden(o, 5);
            if (id == 7) // concat
            {
                uint list = arg.Ix;
                uint i = (uint)idx.AsNum;
                if (i >= rt.ListGet(list, 0).Ix) return true;
                JsValue obj = rt.Call(rt.ListGet(list, 2 + 2 * i), rt.ListGet(list, 1 + 2 * i), ReadOnlySpan<JsValue>.Empty);
                if (obj.IsEmpty) return false;
                if (!DirectIterator(rt, obj, out JsIter record)) return false;
                rt.SetHidden(o, 6, record.Object);
                rt.SetHidden(o, 7, record.Next);
                rt.SetHidden(o, 5, JsValue.UInt((ulong)i + 1));
                continue;
            }

            if (!Step(rt, it, out JsValue x, out bool outerDone)) return false;
            if (outerDone) return true;
            if (id == 4 || id == 5)
            {
                value = x;
                done = false;
                return true;
            }

            rt.SetHidden(o, 5, JsValue.Num(idx.AsNum + 1.0));
            JsValue v = rt.Call(arg, JsValue.Undefined, [x, idx]);
            if (v.IsEmpty) { CloseAfterThrow(rt, it); return false; }
            if (id == 2) { value = v; done = false; return true; }
            if (id == 3 && rt.Truthy(v)) { value = x; done = false; return true; }
            if (id == 6)
            {
                if (!Flattenable(rt, v, false, out JsIter record))
                {
                    CloseAfterThrow(rt, it);
                    return false;
                }
                rt.SetHidden(o, 6, record.Object);
                rt.SetHidden(o, 7, record.Next);
            }
        }
    }

    private static bool StepOnly(JsRuntime rt, JsIter it, out bool hasMore)
    {
        hasMore = false;
        JsValue v = rt.Call(it.Next, it.Object, ReadOnlySpan<JsValue>.Empty);
        if (v.IsEmpty) return false;
        if (!v.IsObject) return rt.TypeError("Iterator result must be an object");
        JsValue done = rt.Get(v, Sym.DONE);
        if (done.IsEmpty) return false;
        hasMore = !rt.Truthy(done);
        return true;
    }

    private static JsValue ExtraArgument(JsRuntime rt, uint id, JsValue x, JsValue y)
    {
        if (id == HELP_JOIN) return x.IsUndefined ? rt.StrUnit(',') : rt.ToString(x);
        bool skip = id == HELP_INCLUDES;
        JsValue arg = skip ? y : x;
        if (skip && arg.IsUndefined) return JsValue.Int(0);
        if (!arg.IsNumber) return rt.TypeErrorVal("Expected a numeric count");
        double n = arg.AsNum;
        if (JsNum.ToInteger(n) != n || (!skip && double.IsInfinity(n)))
            return rt.TypeErrorVal("Expected an integral count");
        if (skip)
        {
            if (n < 0.0 || (!double.IsPositiveInfinity(n) && n > 9007199254740991.0))
                return rt.RangeErrorVal("Invalid skip count");
            return arg;
        }
        if (n < 1.0 || n > 4294967295.0) return rt.RangeErrorVal("Invalid group size");
        bool partial = id == HELP_CHUNKS;
        if (id == HELP_WINDOWS && !y.IsUndefined)
        {
            if (!y.IsString) return rt.TypeErrorVal("Invalid undersized option");
            string mode = rt.ToUtf8(y);
            partial = mode == "allow-partial";
            if (!partial && mode != "only-full") return rt.TypeErrorVal("Invalid undersized option");
        }
        uint list = rt.NewList(3);
        rt.ListSet(list, 0, arg);
        rt.ListSet(list, 1, JsValue.Bool(partial));
        return JsValue.Cell(list);
    }

    private static JsValue MoreHelpers(JsRuntime rt, uint id, JsValue o, JsValue x, JsValue y)
    {
        if (id >= HELP_ZIP) return MakeZip(rt, id, x, y);
        if (!o.IsObject) return rt.TypeErrorVal("Iterator must be an object");
        JsValue arg = ExtraArgument(rt, id, x, y);
        if (arg.IsEmpty)
        {
            CloseAfterThrow(rt, new JsIter(o, JsValue.Undefined));
            return JsValue.Empty;
        }
        if (!DirectIterator(rt, o, out JsIter it)) return JsValue.Empty;
        if (id >= HELP_CHUNKS) return MakeHelper(rt, id, it, arg);
        if (id == HELP_INCLUDES)
        {
            double n = arg.AsNum;
            while (n > 0.0)
            {
                if (!StepOnly(rt, it, out bool more)) return JsValue.Empty;
                if (!more) return JsValue.False;
                n -= 1.0;
            }
            while (true)
            {
                if (!Step(rt, it, out JsValue v, out bool done)) return JsValue.Empty;
                if (done) return JsValue.False;
                if (rt.SameValueZero(v, x))
                {
                    if (!CloseIter(rt, it)) return JsValue.Empty;
                    return JsValue.True;
                }
            }
        }
        bool first = true;
        StrBuf buf = StrBuf.New();
        while (true)
        {
            if (!Step(rt, it, out JsValue v, out bool done)) return JsValue.Empty;
            if (done) break;
            if (!first) buf.PushValue(rt, arg);
            first = false;
            if (!v.IsNullish)
            {
                JsValue s = rt.ToString(v);
                if (s.IsEmpty)
                {
                    CloseAfterThrow(rt, it);
                    return JsValue.Empty;
                }
                buf.PushValue(rt, s);
            }
            if ((ulong)buf.Len > MAX_STRING || (ulong)buf.Len > rt.HeapLimit / 2)
            {
                CloseAfterThrow(rt, it);
                return rt.RangeErrorVal("Invalid string length");
            }
        }
        return rt.Build(buf);
    }

    private static bool GroupNext(JsRuntime rt, JsValue o, JsIter it, uint id, uint s, out JsValue value, out bool done)
    {
        value = JsValue.Undefined;
        done = true;
        if (it.Object.IsUndefined) return true;
        uint n = (uint)rt.ListGet(s, 0).AsNum;
        JsValue buf = rt.ListGet(s, 2);
        if (!buf.IsObject) buf = rt.NewArray(ReadOnlySpan<JsValue>.Empty);
        bool full = rt.ArrayLen(buf.Ix) == n;
        while (true)
        {
            if (!Step(rt, it, out JsValue v, out bool finished)) return false;
            if (finished)
            {
                rt.SetHidden(o, 2, JsValue.Undefined);
                if (!full && rt.ListGet(s, 1) == JsValue.True && rt.ArrayLen(buf.Ix) > 0)
                {
                    value = buf;
                    done = false;
                }
                return true;
            }
            if (full)
            {
                int start = (int)rt.Elems(buf.Ix) + 1;
                if (n > 1) rt.Heap.CopyWithin(start, start + 1, (int)(n - 1));
                rt.ListSet(rt.Elems(buf.Ix), n - 1, v);
            }
            else
            {
                rt.ArrayPush(buf, v);
            }
            if (rt.ArrayLen(buf.Ix) == n) break;
        }
        if (id == HELP_CHUNKS)
        {
            value = buf;
            done = false;
            return true;
        }
        rt.ListSet(s, 2, buf);
        JsValue outArr = rt.NewArraySized(n);
        if (rt.Elems(outArr.Ix) == 0) rt.Heap.Items[(int)(outArr.Ix + 1)] = rt.NewList(n);
        rt.Heap.CopyWithin((int)rt.Elems(outArr.Ix) + 1, (int)rt.Elems(buf.Ix) + 1, (int)n);
        value = outArr;
        done = false;
        return true;
    }

    // ============================================================================================
    // Iterator.zip / Iterator.zipKeyed (lib_zip.blood)
    // ============================================================================================

    private static bool ZipClose(JsRuntime rt, uint s)
    {
        uint count = rt.ListGet(s, 1).Ix;
        JsValue failure = JsValue.Empty;
        while (count > 0)
        {
            count--;
            uint at = 2 + count * 4;
            JsValue obj = rt.ListGet(s, at);
            if (obj.IsUndefined) continue;
            rt.ListSet(s, at, JsValue.Undefined);
            if (!CloseIter(rt, new JsIter(obj, JsValue.Undefined)))
            {
                if (failure.IsEmpty) failure = rt.Exc;
                rt.ClearException();
            }
        }
        if (!failure.IsEmpty) return rt.Fail(failure);
        return true;
    }

    private static void ZipAfterThrow(JsRuntime rt, uint s)
    {
        JsValue saved = rt.Exc;
        rt.ClearException();
        ZipClose(rt, s);
        rt.Exc = saved;
    }

    private static bool ZipPush(JsRuntime rt, ref uint s, JsValue x, JsValue key)
    {
        uint n = rt.ListGet(s, 1).Ix;
        if (n >= rt.MaxStack) return rt.RangeError("Too many zip inputs");
        if (!Flattenable(rt, x, false, out JsIter it)) return false;
        uint at = 2 + 4 * n;
        if (at + 4 > rt.ListCap(s)) s = rt.GrowList(s, at * 2 + 4);
        rt.ListSet(s, at, it.Object);
        rt.ListSet(s, at + 1, it.Next);
        rt.ListSet(s, at + 2, JsValue.Undefined);
        rt.ListSet(s, at + 3, key);
        rt.ListSet(s, 1, JsValue.Raw((ulong)n + 1));
        return true;
    }

    private static bool ZipInputs(JsRuntime rt, ref uint s, bool keyed, JsValue input, JsValue padding)
    {
        if (keyed)
        {
            if (!rt.OwnKeys(input.Ix, out ArenaVec<JsKey> keys)) return false;
            for (int i = 0; i < keys.Count; i++)
            {
                JsKey k = keys.Items[i];
                if (!rt.GetOwn(input.Ix, k, out Desc? d)) return false;
                if (!d.HasValue || (d.Value.Flags & ENUMERABLE) == 0) continue;
                JsValue v = rt.Get(input, k);
                if (v.IsEmpty) return false;
                if (!v.IsUndefined && !ZipPush(rt, ref s, v, rt.KeyValue(k))) return false;
            }
        }
        else
        {
            if (!Iterate(rt, input, out JsIter it)) return false;
            while (true)
            {
                if (!Step(rt, it, out JsValue v, out bool done)) return false;
                if (done) break;
                if (!ZipPush(rt, ref s, v, JsValue.Undefined))
                {
                    ZipAfterThrow(rt, s);
                    CloseAfterThrow(rt, it);
                    return false;
                }
            }
        }
        if (padding.IsUndefined) return true;
        uint count = rt.ListGet(s, 1).Ix;
        if (keyed)
        {
            for (uint i = 0; i < count; i++)
            {
                uint at = 2 + 4 * i;
                if (!rt.ToKey(rt.ListGet(s, at + 3), out JsKey k)) return false;
                JsValue v = rt.Get(padding, k);
                if (v.IsEmpty) return false;
                rt.ListSet(s, at + 2, v);
            }
        }
        else
        {
            if (!Iterate(rt, padding, out JsIter it)) return false;
            for (uint i = 0; i < count; i++)
            {
                if (!Step(rt, it, out JsValue v, out bool done)) return false;
                if (done) return true;
                rt.ListSet(s, 4 + 4 * i, v);
            }
            if (!CloseIter(rt, it)) return false;
        }
        return true;
    }

    private static JsValue MakeZip(JsRuntime rt, uint id, JsValue input, JsValue opts)
    {
        if (!input.IsObject || (!opts.IsObject && !opts.IsUndefined))
            return rt.TypeErrorVal("Expected zip inputs and options");
        uint mode = ZIP_SHORTEST;
        JsValue padding = JsValue.Undefined;
        if (opts.IsObject)
        {
            JsValue v = rt.GetStr(opts, "mode");
            if (v.IsEmpty) return JsValue.Empty;
            if (!v.IsUndefined)
            {
                if (!v.IsString) return rt.TypeErrorVal("Invalid zip mode");
                string name = rt.ToUtf8(v);
                if (name == "longest") mode = ZIP_LONGEST;
                else if (name == "strict") mode = ZIP_STRICT;
                else if (name != "shortest") return rt.TypeErrorVal("Invalid zip mode");
            }
            if (mode == ZIP_LONGEST)
            {
                padding = rt.GetStr(opts, "padding");
                if (padding.IsEmpty) return JsValue.Empty;
                if (!padding.IsObject && !padding.IsUndefined) return rt.TypeErrorVal("Invalid padding");
            }
        }
        uint s = rt.NewList(10);
        rt.ListSet(s, 0, JsValue.Raw(mode));
        rt.ListSet(s, 1, JsValue.Raw(0));
        if (!ZipInputs(rt, ref s, id == HELP_KEYED, input, padding))
        {
            ZipAfterThrow(rt, s);
            return JsValue.Empty;
        }
        return MakeHelper(rt, id, new JsIter(JsValue.Undefined, JsValue.Undefined), JsValue.Cell(s));
    }

    private static bool ZipNext(JsRuntime rt, uint s, bool keyed, out JsValue value, out bool done)
    {
        value = JsValue.Undefined;
        done = true;
        uint mode = rt.ListGet(s, 0).Ix;
        uint count = rt.ListGet(s, 1).Ix;
        JsValue result = keyed ? rt.NewObjectWith(JsValue.Null, CLASS_OBJECT, 0) : rt.NewArray(ReadOnlySpan<JsValue>.Empty);
        bool checkDone = false;
        bool any = false;
        for (uint i = 0; i < count; i++)
        {
            uint at = 2 + 4 * i;
            var it = new JsIter(rt.ListGet(s, at), rt.ListGet(s, at + 1));
            JsValue v = rt.ListGet(s, at + 2);
            if (it.Object.IsObject)
            {
                rt.ListSet(s, at, JsValue.Undefined);
                if (checkDone)
                {
                    if (!StepOnly(rt, it, out bool more)) return false;
                    if (more)
                    {
                        rt.ListSet(s, at, it.Object);
                        return rt.TypeError("Unequal zip inputs");
                    }
                    continue;
                }
                if (!Step(rt, it, out JsValue stepped, out bool finished)) return false;
                if (!finished)
                {
                    rt.ListSet(s, at, it.Object);
                    v = stepped;
                    any = true;
                }
                else if (mode == ZIP_SHORTEST)
                {
                    if (!ZipClose(rt, s)) return false;
                    return true;
                }
                else if (mode == ZIP_STRICT)
                {
                    if (i != 0) return rt.TypeError("Unequal zip inputs");
                    checkDone = true;
                    continue;
                }
            }
            if (keyed)
            {
                if (!rt.ToKey(rt.ListGet(s, at + 3), out JsKey key)) return false;
                rt.Define(result, key, v);
            }
            else
            {
                rt.ArrayPush(result, v);
            }
        }
        if (any)
        {
            value = result;
            done = false;
        }
        return true;
    }

    // ============================================================================================
    // AsyncIterator, AsyncFromSyncIterator & Array.fromAsync (lib_async.blood)
    // ============================================================================================

    private static void InstallAsyncIterators(JsRuntime rt)
    {
        uint m = rt.AddMod(new NativeMod(AsyncIterDispatch));
        JsValue ap = rt.Proto(P_ASYNC_ITERATOR);
        rt.Install(ap, m,
        [
            new Def("@@asyncIterator", 0),
            new Def("@@asyncDispose", 1)
        ]);
        JsValue p = rt.Proto(P_ASYNC_FROM_SYNC);
        rt.ChangeProto(p.Ix, ap.Ix);
        rt.Install(p, m,
        [
            new Def("next", 3, 1),
            new Def("return", 4, 1),
            new Def("throw", 5, 1)
        ]);
        JsValue fromAsync = rt.NewNative(m, 8, "fromAsync", 1);
        rt.SetIntrinsic(F_ARRAY_FROM_ASYNC, fromAsync);
        EnsureFromAsync(rt);
    }

    internal static bool AsyncFromSync(JsRuntime rt, JsIter it, out JsIter result)
    {
        JsValue o = rt.NewStateObject(rt.Proto(P_ASYNC_FROM_SYNC), STATE_ASYNC_FROM_SYNC, [it.Object, it.Next]);
        return DirectIterator(rt, o, out result);
    }

    internal static bool AsyncIterate(JsRuntime rt, JsValue items, out JsIter iter)
    {
        iter = default;
        JsValue method = rt.GetMethod(items, Sym.AT_ASYNC_ITERATOR);
        if (method.IsEmpty) return false;
        if (method.IsUndefined)
        {
            if (!Iterate(rt, items, out JsIter sync)) return false;
            return AsyncFromSync(rt, sync, out iter);
        }
        JsValue obj = rt.Call(method, items, ReadOnlySpan<JsValue>.Empty);
        if (obj.IsEmpty) return false;
        return DirectIterator(rt, obj, out iter);
    }

    private static bool AsyncIterDispatch(JsRuntime rt, uint id, uint baseReg, uint argc)
    {
        var a = new JsArgs(baseReg, argc);
        JsValue f = rt.Callee(a);
        uint m = rt.Hidden(f, 0).Ix & 4095u;
        JsValue x = rt.Arg(a, 0);
        if (id == 0) { rt.Ret = rt.This(a); return true; }
        if (id == 2) { rt.Ret = JsValue.Undefined; return true; }
        if (id == 6) { rt.Ret = rt.IterResult(x, rt.Hidden(f, 2) == JsValue.True); return true; }
        if (id == 7)
        {
            CloseAfterThrow(rt, new JsIter(rt.Hidden(f, 2), JsValue.Undefined));
            return rt.Threw(x);
        }
        if (id <= 5)
        {
            JsValue promise = AsyncIteratorOp(rt, m, id, a);
            if (promise.IsEmpty)
            {
                JsValue err = rt.Exc;
                rt.ClearException();
                JsValue rejected = rt.NewPromise();
                rt.RejectPromise(rejected, err);
                promise = rejected;
            }
            rt.Ret = promise;
            return true;
        }
        uint state = id == 8 ? rt.NewList(11) : rt.Hidden(f, 2).Ix;
        if (id == 8)
        {
            JsValue p = rt.NewPromise();
            rt.ListSet(state, 0, p);
            rt.ListSet(state, 1, JsValue.Raw(m));
            if (!FromAsyncInit(rt, state, a))
            {
                JsValue err = rt.Exc;
                rt.ClearException();
                rt.RejectPromise(p, err);
            }
            rt.Ret = p;
        }
        else
        {
            if (!FromAsyncContinue(rt, state, id, x))
            {
                JsValue err = rt.Exc;
                rt.ClearException();
                FromAsyncFail(rt, state, err);
            }
            rt.Ret = JsValue.Undefined;
        }
        return true;
    }

    private static JsValue AsyncIteratorOp(JsRuntime rt, uint m, uint id, JsArgs a)
    {
        JsValue thisVal = rt.This(a);
        if (id == 1)
        {
            JsValue ret = rt.GetMethod(thisVal, Sym.RETURN);
            if (ret.IsEmpty) return JsValue.Empty;
            if (ret.IsUndefined) return rt.PromiseOf(JsValue.Undefined);
            JsValue result = rt.Call(ret, thisVal, ReadOnlySpan<JsValue>.Empty);
            if (result.IsEmpty) return JsValue.Empty;
            JsValue p = rt.PromiseOf(result);
            if (p.IsEmpty) return JsValue.Empty;
            JsValue unwrap = rt.NewNative(m, 2, "", 1);
            return PromiseBuiltins.ThenPromise(rt, p, unwrap, JsValue.Undefined);
        }
        if (!rt.IsState(thisVal, STATE_ASYNC_FROM_SYNC))
            return rt.TypeErrorVal("Invalid async iterator receiver");
        JsValue o = rt.Hidden(thisVal, 1);
        JsValue value = rt.Arg(a, 0);
        JsValue f = rt.Hidden(thisVal, 2);
        if (id != 3)
        {
            f = rt.GetMethod(o, id == 4 ? Sym.RETURN : Sym.THROW);
            if (f.IsEmpty) return JsValue.Empty;
            if (f.IsUndefined)
            {
                if (id == 4) return rt.PromiseOf(rt.IterResult(value, true));
                if (!CloseIter(rt, new JsIter(o, JsValue.Undefined))) return JsValue.Empty;
                return rt.TypeErrorVal("Iterator has no throw method");
            }
        }
        JsValue res = a.Argc == 0
            ? rt.Call(f, o, ReadOnlySpan<JsValue>.Empty)
            : rt.Call(f, o, [value]);
        if (res.IsEmpty) return JsValue.Empty;
        if (!res.IsObject) return rt.TypeErrorVal("Expected iterator result object");
        JsValue flag = rt.Get(res, Sym.DONE);
        if (flag.IsEmpty) return JsValue.Empty;
        bool done = rt.Truthy(flag);
        JsValue v = rt.Get(res, Sym.VALUE);
        if (v.IsEmpty) return JsValue.Empty;
        bool close = !done && id != 4;
        JsValue promise = rt.PromiseOf(v);
        if (promise.IsEmpty)
        {
            if (close) CloseAfterThrow(rt, new JsIter(o, JsValue.Undefined));
            return JsValue.Empty;
        }
        JsValue unwrapRes = rt.NewNativeWith(m, 6, "", 1, [JsValue.Bool(done)]);
        JsValue rejectRes = close ? rt.NewNativeWith(m, 7, "", 1, [o]) : JsValue.Undefined;
        return PromiseBuiltins.ThenPromise(rt, promise, unwrapRes, rejectRes);
    }

    private static bool FromAsyncInit(JsRuntime rt, uint s, JsArgs a)
    {
        JsValue ctor = rt.This(a);
        JsValue src = rt.Arg(a, 0);
        JsValue mapper = rt.Arg(a, 1);
        if (!mapper.IsUndefined && !rt.IsCallable(mapper)) return rt.TypeError("Invalid mapper");
        rt.ListSet(s, 7, mapper);
        rt.ListSet(s, 8, rt.Arg(a, 2));
        rt.ListSet(s, 6, JsValue.Int(0));
        JsValue method = rt.GetMethod(src, Sym.AT_ASYNC_ITERATOR);
        if (method.IsEmpty) return false;
        bool sync = method.IsUndefined;
        if (sync)
        {
            method = rt.GetMethod(src, Sym.AT_ITERATOR);
            if (method.IsEmpty) return false;
        }
        if (method.IsUndefined)
        {
            JsValue obj = rt.ToObject(src);
            if (obj.IsEmpty) return false;
            if (!rt.LengthOf(obj, out ulong n)) return false;
            JsValue dest;
            if (rt.IsConstructor(ctor))
            {
                dest = rt.Construct(ctor, [JsValue.UInt(n)]);
                if (dest.IsEmpty) return false;
            }
            else
            {
                if (n > 0xFFFF_FFFFUL) return rt.RangeError("Invalid array length");
                dest = rt.NewArraySized((uint)n);
            }
            rt.ListSet(s, 2, dest);
            rt.ListSet(s, 3, obj);
            rt.ListSet(s, 5, JsValue.UInt(n));
        }
        else
        {
            JsValue dest = rt.IsConstructor(ctor)
                ? rt.Construct(ctor, ReadOnlySpan<JsValue>.Empty)
                : rt.NewArray(ReadOnlySpan<JsValue>.Empty);
            if (dest.IsEmpty) return false;
            JsValue obj = rt.Call(method, src, ReadOnlySpan<JsValue>.Empty);
            if (obj.IsEmpty) return false;
            if (!DirectIterator(rt, obj, out JsIter it)) return false;
            if (sync && !AsyncFromSync(rt, it, out it)) return false;
            rt.ListSet(s, 2, dest);
            rt.ListSet(s, 3, it.Object);
            rt.ListSet(s, 4, it.Next);
        }
        return FromAsyncStep(rt, s);
    }

    private static bool FromAsyncAwait(JsRuntime rt, uint s, JsValue value, uint id)
    {
        uint m = rt.ListGet(s, 1).Ix;
        JsValue p = rt.PromiseOf(value);
        if (p.IsEmpty) return false;
        JsValue yes = rt.NewNativeWith(m, id, "", 1, [JsValue.Cell(s)]);
        JsValue no = id == 13 ? yes : rt.NewNativeWith(m, 12, "", 1, [JsValue.Cell(s)]);
        rt.ThenPromise(p, yes, no);
        return true;
    }

    private static bool FromAsyncStep(JsRuntime rt, uint s)
    {
        JsValue obj = rt.ListGet(s, 3);
        JsValue next = rt.ListGet(s, 4);
        ulong index = (ulong)rt.ListGet(s, 6).AsNum;
        if (!next.IsEmpty)
        {
            if (index >= 9007199254740991UL)
            {
                rt.ListSet(s, 9, JsValue.True);
                return rt.TypeError("Too many iterator results");
            }
            JsValue v = rt.Call(next, obj, ReadOnlySpan<JsValue>.Empty);
            if (v.IsEmpty) return false;
            return FromAsyncAwait(rt, s, v, 9);
        }
        if (index < (ulong)rt.ListGet(s, 5).AsNum)
        {
            JsValue v = rt.Get(obj, rt.KeyAt(index));
            if (v.IsEmpty) return false;
            return FromAsyncAwait(rt, s, v, 10);
        }
        return FromAsyncFinish(rt, s);
    }

    private static bool FromAsyncFinish(JsRuntime rt, uint s)
    {
        JsValue dest = rt.ListGet(s, 2);
        if (!rt.Set(dest, Sym.LENGTH, rt.ListGet(s, 6))) return false;
        rt.ResolvePromise(rt.ListGet(s, 0), dest);
        return true;
    }

    private static bool FromAsyncContinue(JsRuntime rt, uint s, uint id, JsValue x)
    {
        if (id == 13)
        {
            rt.RejectPromise(rt.ListGet(s, 0), rt.ListGet(s, 10));
            return true;
        }
        if (id == 12) return rt.Fail(x);
        JsValue v = x;
        if (id == 9)
        {
            if (!v.IsObject) return rt.TypeError("Expected iterator result object");
            JsValue done = rt.Get(v, Sym.DONE);
            if (done.IsEmpty) return false;
            if (rt.Truthy(done)) return FromAsyncFinish(rt, s);
            v = rt.Get(v, Sym.VALUE);
            if (v.IsEmpty) return false;
            rt.ListSet(s, 9, JsValue.True);
        }
        JsValue idx = rt.ListGet(s, 6);
        JsValue mapper = rt.ListGet(s, 7);
        if (id != 11 && !mapper.IsUndefined)
        {
            JsValue mapped = rt.Call(mapper, rt.ListGet(s, 8), [v, idx]);
            if (mapped.IsEmpty) return false;
            return FromAsyncAwait(rt, s, mapped, 11);
        }
        JsKey k = rt.KeyAt((ulong)idx.AsNum);
        if (!rt.Create(rt.ListGet(s, 2), k, v)) return false;
        rt.ListSet(s, 9, JsValue.False);
        rt.ListSet(s, 6, JsValue.Num(idx.AsNum + 1.0));
        return FromAsyncStep(rt, s);
    }

    private static void FromAsyncFail(JsRuntime rt, uint s, JsValue reason)
    {
        if (rt.ListGet(s, 9) == JsValue.True)
        {
            JsValue obj = rt.ListGet(s, 3);
            JsValue method = rt.GetMethod(obj, Sym.RETURN);
            if (method.IsEmpty) rt.ClearException();
            else if (!method.IsUndefined)
            {
                rt.ListSet(s, 10, reason);
                JsValue v = rt.Call(method, obj, ReadOnlySpan<JsValue>.Empty);
                if (!v.IsEmpty && FromAsyncAwait(rt, s, v, 13)) return;
                rt.ClearException();
            }
        }
        rt.RejectPromise(rt.ListGet(s, 0), reason);
    }
}
