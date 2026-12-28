using System.Runtime.CompilerServices;
using static SharpES.Constants;

namespace SharpES;

/// <summary>ECMAScript Property Descriptor (direct port of blood-browser pkg/engine/js/object.blood).</summary>
public struct Desc
{
    public JsValue Value;
    public JsValue Get;
    public JsValue Set;
    public uint Flags;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Desc Data(JsValue value, uint flags) => new()
    {
        Value = value,
        Get = JsValue.Undefined,
        Set = JsValue.Undefined,
        Flags = flags | HAS_VALUE | HAS_WRITABLE | HAS_ENUMERABLE | HAS_CONFIGURABLE
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Desc Accessor(JsValue get, JsValue set, uint flags) => new()
    {
        Value = JsValue.Undefined,
        Get = get,
        Set = set,
        Flags = flags | ACCESSOR | HAS_GET | HAS_SET | HAS_ENUMERABLE | HAS_CONFIGURABLE
    };

    public readonly bool IsAccessor
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (Flags & (HAS_GET | HAS_SET)) != 0;
    }

    public readonly bool IsData
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (Flags & (HAS_VALUE | HAS_WRITABLE)) != 0;
    }
}

public sealed partial class JsRuntime
{
    private const ulong HF_HOST_FIXED_PROTO = HF_FIXED_LENGTH;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsArrayCell(uint o) => KindOf(o) == CLASS_ARRAY;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Elems(uint o) => (uint)Heap.Items[(int)(o + 1)];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetElems(uint o, uint list)
    {
        Heap.Items[(int)(o + 1)] = (Heap.Items[(int)(o + 1)] & 0xFFFF_FFFF_0000_0000UL) | list;
    }

    /// <summary>Allocate an object cell of <paramref name="shape"/> with 6-word unrolled fast path.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint NewCell(uint shape)
    {
        ref Shape s = ref Shapes.Items[(int)shape];
        uint words = s.Words;
        byte cls = s.Class;
        uint o = Alloc(words);
        ulong[] heap = Heap.Items;
        heap[(int)o] = Head(cls, shape, words);
        heap[(int)(o + 1)] = 0;
        ulong undef = JsValue.Undefined.Bits;
        if (words == 6)
        {
            heap[(int)(o + 2)] = undef;
            heap[(int)(o + 3)] = undef;
            heap[(int)(o + 4)] = undef;
            heap[(int)(o + 5)] = undef;
        }
        else
        {
            for (uint i = o + 2; i < o + words; i++)
                heap[(int)i] = undef;
        }
        return o;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ArrayLen(uint o)
    {
        JsValue v = Val(o + 2);
        return v.IsInt ? (uint)v.Bits : (uint)v.AsNum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetArrayLen(uint o, uint n) => SetVal(o + 2, JsValue.UInt(n));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsExotic(byte cls) => cls switch
    {
        CLASS_ARRAY or CLASS_STRING or CLASS_ARGUMENTS or CLASS_TYPED_ARRAY
            or CLASS_PROXY or CLASS_MODULE or CLASS_HOST_EXOTIC or CLASS_HOST_ALL => true,
        _ => false
    };

    // -- [[GetOwnProperty]] -----------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ElemFlags(uint o)
    {
        ulong h = Heap.Items[(int)o];
        if ((h & (HF_FROZEN_ELEMS | HF_SEALED_ELEMS)) == 0) return PLAIN;
        return (h & HF_FROZEN_ELEMS) != 0 ? ENUMERABLE : (ENUMERABLE | WRITABLE);
    }

    public Desc? OrdinaryGetOwn(uint o, JsKey key)
    {
        if (key.IsIndex)
        {
            uint list = Elems(o);
            if (key.Ix < ListCap(list))
            {
                JsValue v = ListGet(list, key.Ix);
                if (!v.IsEmpty) return Desc.Data(v, ElemFlags(o));
            }
            if ((Shapes.Items[(int)ShapeOf(o)].Flags & SF_INDEXES) == 0) return null;
        }
        if ((Heap.Items[(int)o] & HF_LAZY) != 0) Unlazy(o);
        uint shape = ShapeOf(o);
        uint pos = FindProp(shape, key);
        if (pos == NIL) return null;
        Prop p = PropAt(shape, pos);
        JsValue val = Val(SlotAt(o, shape, p.Slot));
        if ((p.Flags & ACCESSOR) != 0)
            return Desc.Accessor(Val(val.Ix + 1), Val(val.Ix + 2), p.Flags & 6u);
        return Desc.Data(val, p.Flags & 7u);
    }

    public bool GetOwn(uint o, JsKey key, out Desc? result)
    {
        byte cls = KindOf(o);
        if (cls == CLASS_PROXY && ProxyVisible(key))
            return ProxyOwn(o, key, out result);

        switch (cls)
        {
            case CLASS_MODULE:
                return ModuleGet(o, key, out result);
            case CLASS_TYPED_ARRAY:
                if (TypedIndex(key, out ulong ti))
                {
                    JsValue tv = TypedRead(JsValue.Object(o), ti);
                    if (!tv.IsUndefined && ImmutableView(JsValue.Object(o)))
                    {
                        result = Desc.Data(tv, ENUMERABLE);
                        return true;
                    }
                    result = tv.IsUndefined ? null : Desc.Data(tv, PLAIN);
                    return true;
                }
                break;
            case CLASS_ARRAY:
                if (key.Bits == Sym.LENGTH.Bits)
                {
                    result = Desc.Data(Val(o + 2), (Heap.Items[(int)o] & HF_FIXED_LENGTH) != 0 ? 0u : WRITABLE);
                    return true;
                }
                break;
            case CLASS_STRING:
                {
                    JsValue s = Val(o + 2);
                    if (key.Bits == Sym.LENGTH.Bits)
                    {
                        result = Desc.Data(JsValue.UInt(StrLen(s)), 0);
                        return true;
                    }
                    if (key.IsIndex && key.Ix < StrLen(s))
                    {
                        Chars c = CharsOf(s);
                        result = Desc.Data(StrUnit(UnitAt(c, key.Ix)), ENUMERABLE);
                        return true;
                    }
                }
                break;
            case CLASS_ARGUMENTS:
                {
                    uint slot = ArgSlot(o, key);
                    if (slot != 0)
                    {
                        JsValue av = Val(slot);
                        Desc? d = OrdinaryGetOwn(o, key);
                        if (d.HasValue)
                        {
                            Desc copy = d.Value;
                            copy.Value = av;
                            result = copy;
                        }
                        else
                        {
                            result = null;
                        }
                        return true;
                    }
                }
                break;
            case CLASS_HOST_EXOTIC:
            case CLASS_HOST_ALL:
                if (!Exotic(EXOTIC_GET, o, key, JsValue.Empty, out bool handled))
                {
                    result = null;
                    return false;
                }
                if (handled)
                {
                    result = Desc;
                    return true;
                }
                break;
        }

        result = OrdinaryGetOwn(o, key);
        return true;
    }

    private uint ArgSlot(uint o, JsKey key)
    {
        if (!key.IsIndex) return 0;
        uint map = Val(o + 3).Ix;
        if (key.Ix >= ListCap(map)) return 0;
        JsValue v = ListGet(map, key.Ix);
        if (!v.IsString) return 0;
        uint scope = Val(o + 2).Ix;
        uint shape = ShapeOf(scope);
        uint pos = FindProp(shape, new JsKey(v.Bits));
        if (pos == NIL) return 0;
        return SlotAt(scope, shape, PropAt(shape, pos).Slot);
    }

    // -- [[Get]] ----------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.NoInlining)]
    public JsValue GetProp(uint o, JsKey key, JsValue receiver)
    {
        uint at = o;
        while (true)
        {
            byte cls = KindOf(at);
            if (cls == CLASS_PROXY && ProxyVisible(key))
                return ProxyAccess(at, key, receiver, JsValue.Empty);
            if (cls == CLASS_TYPED_ARRAY && TypedIndex(key, out ulong ti))
                return TypedRead(JsValue.Object(at), ti);

            if (IsExotic(cls))
            {
                if (!GetOwn(at, key, out Desc? d)) return JsValue.Empty;
                if (d.HasValue)
                {
                    Desc desc = d.Value;
                    if ((desc.Flags & ACCESSOR) == 0) return desc.Value;
                    if (desc.Get.IsUndefined) return JsValue.Undefined;
                    return Call(desc.Get, receiver, ReadOnlySpan<JsValue>.Empty);
                }
            }
            else
            {
                if (key.IsIndex)
                {
                    uint list = Elems(at);
                    if (key.Ix < ListCap(list))
                    {
                        JsValue ev = ListGet(list, key.Ix);
                        if (!ev.IsEmpty) return ev;
                    }
                }
                if ((Heap.Items[(int)at] & HF_LAZY) != 0 && (cls == CLASS_STATE || IsLazyKey(key)))
                    Unlazy(at);
                uint shape = ShapeOf(at);
                uint pos = FindProp(shape, key);
                if (pos != NIL)
                {
                    Prop p = PropAt(shape, pos);
                    JsValue v = Val(SlotAt(at, shape, p.Slot));
                    if ((p.Flags & ACCESSOR) == 0) return v;
                    JsValue g = Val(v.Ix + 1);
                    if ((key == Sym.CALLER || key == Sym.ARGUMENTS) && g == Proto(F_THROW_TYPE_ERROR) && at == Proto(P_FUNCTION).Ix)
                    {
                        if (key == Sym.CALLER)
                        {
                            JsValue caller = SloppyCaller(receiver);
                            if (!caller.IsEmpty) return caller;
                        }
                        else
                        {
                            JsValue args = SloppyArguments(receiver);
                            if (!args.IsEmpty) return args;
                        }
                    }
                    if (g.IsUndefined) return JsValue.Undefined;
                    return Call(g, receiver, ReadOnlySpan<JsValue>.Empty);
                }
            }
            at = Shapes.Items[(int)ShapeOf(at)].Proto;
            if (at == 0) return JsValue.Undefined;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsLazyKey(JsKey key) =>
        key.Bits == Sym.LENGTH.Bits || key.Bits == Sym.NAME.Bits || key.Bits == Sym.PROTOTYPE.Bits;

    public bool HasProp(uint o, JsKey key, out bool result)
    {
        uint at = o;
        while (true)
        {
            byte cls = KindOf(at);
            if (cls == CLASS_MODULE) return ModuleHas(at, key, out result);
            if (cls == CLASS_PROXY && ProxyVisible(key)) return ProxyHasDelete(at, key, isDelete: false, out result);
            if (cls == CLASS_TYPED_ARRAY && TypedIndex(key, out ulong ti))
            {
                result = ti < TypedLength(JsValue.Object(at));
                return true;
            }
            if (!key.IsIndex && !IsExotic(cls) && (Heap.Items[(int)at] & HF_LAZY) == 0)
            {
                uint shape = ShapeOf(at);
                if (FindProp(shape, key) != NIL)
                {
                    result = true;
                    return true;
                }
                at = Shapes.Items[(int)shape].Proto;
            }
            else
            {
                if (!GetOwn(at, key, out Desc? d))
                {
                    result = false;
                    return false;
                }
                if (d.HasValue)
                {
                    result = true;
                    return true;
                }
                at = Shapes.Items[(int)ShapeOf(at)].Proto;
            }
            if (at == 0)
            {
                result = false;
                return true;
            }
        }
    }

    // -- [[Set]] ----------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.NoInlining)]
    public bool SetProp(uint o, JsKey key, JsValue v, JsValue receiver, out bool ok)
    {
        if (receiver == JsValue.Object(o) && KindOf(o) == CLASS_HOST_EXOTIC)
        {
            if (!Exotic(EXOTIC_SET, o, key, v, out bool handled))
            {
                ok = false;
                return false;
            }
            if (handled)
            {
                ok = Ret != JsValue.False;
                return true;
            }
        }

        uint at = o;
        while (true)
        {
            byte cls = KindOf(at);
            if (cls == CLASS_MODULE)
            {
                ok = false;
                return true;
            }
            if (cls == CLASS_PROXY && ProxyVisible(key))
            {
                JsValue pr = ProxyAccess(at, key, receiver, v);
                if (pr.IsEmpty)
                {
                    ok = false;
                    return false;
                }
                ok = pr == JsValue.True;
                return true;
            }
            if (cls == CLASS_TYPED_ARRAY && TypedIndex(key, out ulong ti))
            {
                if (ImmutableView(JsValue.Object(at)))
                {
                    ok = false;
                    return true;
                }
                if (receiver == JsValue.Object(at))
                {
                    if (!TypedWrite(receiver, ti, v))
                    {
                        ok = false;
                        return false;
                    }
                    ok = true;
                    return true;
                }
                if (ti >= TypedLength(JsValue.Object(at)))
                {
                    ok = true;
                    return true;
                }
            }

            if (IsExotic(cls) || (Heap.Items[(int)at] & HF_LAZY) != 0 || (key.IsIndex && (!receiver.IsObject || at != receiver.Ix)))
            {
                if (!GetOwn(at, key, out Desc? d))
                {
                    ok = false;
                    return false;
                }
                if (d.HasValue) return SetFound(d.Value, key, v, receiver, at, out ok);
            }
            else
            {
                if (key.IsIndex)
                {
                    uint list = Elems(at);
                    if (key.Ix < ListCap(list) && !ListGet(list, key.Ix).IsEmpty)
                    {
                        if ((Heap.Items[(int)at] & HF_FROZEN_ELEMS) != 0)
                        {
                            ok = false;
                            return true;
                        }
                        ListSet(list, key.Ix, v);
                        ok = true;
                        return true;
                    }
                }
                uint shape = ShapeOf(at);
                uint pos = FindProp(shape, key);
                if (pos != NIL)
                {
                    Prop p = PropAt(shape, pos);
                    uint slot = SlotAt(at, shape, p.Slot);
                    if ((p.Flags & ACCESSOR) != 0)
                    {
                        JsValue s = Val(Val(slot).Ix + 2);
                        if (s.IsUndefined)
                        {
                            ok = false;
                            return true;
                        }
                        JsValue r = Call(s, receiver, [v]);
                        if (r.IsEmpty)
                        {
                            ok = false;
                            return false;
                        }
                        ok = true;
                        return true;
                    }
                    if ((p.Flags & WRITABLE) == 0)
                    {
                        ok = false;
                        return true;
                    }
                    if (receiver.IsObject && receiver.Ix == at)
                    {
                        SetVal(slot, v);
                        ok = true;
                        return true;
                    }
                    return PutOnReceiver(key, v, receiver, out ok);
                }
            }

            at = Shapes.Items[(int)ShapeOf(at)].Proto;
            if (at == 0) return PutOnReceiver(key, v, receiver, out ok);
        }
    }

    private bool SetFound(Desc d, JsKey key, JsValue v, JsValue receiver, uint at, out bool ok)
    {
        if ((d.Flags & ACCESSOR) != 0)
        {
            if (d.Set.IsUndefined)
            {
                ok = false;
                return true;
            }
            JsValue r = Call(d.Set, receiver, [v]);
            if (r.IsEmpty)
            {
                ok = false;
                return false;
            }
            ok = true;
            return true;
        }
        if ((d.Flags & WRITABLE) == 0)
        {
            ok = false;
            return true;
        }
        if (receiver.IsObject && receiver.Ix == at && KindOf(at) != CLASS_HOST_EXOTIC)
        {
            return DefineOwn(at, key, new Desc
            {
                Value = v,
                Get = JsValue.Undefined,
                Set = JsValue.Undefined,
                Flags = HAS_VALUE
            }, out ok);
        }
        return PutOnReceiver(key, v, receiver, out ok);
    }

    private bool PutOnReceiver(JsKey key, JsValue v, JsValue receiver, out bool ok)
    {
        if (!receiver.IsObject)
        {
            ok = false;
            return true;
        }
        uint r = receiver.Ix;
        byte cls = KindOf(r);
        if (!IsExotic(cls) && (Heap.Items[(int)r] & HF_LAZY) == 0 && !key.IsIndex)
        {
            uint shape = ShapeOf(r);
            if (FindProp(shape, key) == NIL)
            {
                if ((Shapes.Items[(int)shape].Flags & SF_NO_EXTEND) != 0)
                {
                    ok = false;
                    return true;
                }
                AddProp(r, key, PLAIN, v);
                ok = true;
                return true;
            }
        }
        if (cls == CLASS_ARRAY && key.IsIndex && (Heap.Items[(int)r] & HF_NO_EXTEND) == 0)
        {
            if (!OrdinaryGetOwn(r, key).HasValue)
            {
                ok = ArrayAdd(r, key.Ix, v);
                return true;
            }
        }
        if (!GetOwn(r, key, out Desc? d))
        {
            ok = false;
            return false;
        }
        if (d.HasValue)
        {
            Desc desc = d.Value;
            if ((desc.Flags & ACCESSOR) != 0 || (desc.Flags & WRITABLE) == 0)
            {
                ok = false;
                return true;
            }
            return DefineOwn(r, key, new Desc
            {
                Value = v,
                Get = JsValue.Undefined,
                Set = JsValue.Undefined,
                Flags = HAS_VALUE
            }, out ok);
        }
        return DefineOwn(r, key, Desc.Data(v, PLAIN), out ok);
    }

    private bool ArrayAdd(uint o, uint i, JsValue v)
    {
        uint len = ArrayLen(o);
        if (i >= len)
        {
            if ((Heap.Items[(int)o] & HF_FIXED_LENGTH) != 0) return false;
            SetArrayLen(o, i + 1);
        }
        AddElem(o, i, v, PLAIN);
        return true;
    }

    public void PushElem(uint o, uint i, JsValue v) => AddElem(o, i, v, PLAIN);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddElem(uint o, uint i, JsValue v, uint flags)
    {
        uint list = Elems(o);
        uint cap = ListCap(list);
        if (flags == PLAIN && i < cap && (Heap.Items[(int)o] & (HF_FROZEN_ELEMS | HF_SEALED_ELEMS)) == 0)
        {
            ListSet(list, i, v);
            if ((Heap.Items[(int)o] & HF_PROTO) != 0) IndexProtos = true;
            return;
        }
        AddElemSlow(o, i, v, flags);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AddElemSlow(uint o, uint i, JsValue v, uint flags)
    {
        uint list = Elems(o);
        uint cap = ListCap(list);
        if ((Heap.Items[(int)o] & HF_PROTO) != 0) IndexProtos = true;
        bool dense = flags == PLAIN
            && (Heap.Items[(int)o] & (HF_FROZEN_ELEMS | HF_SEALED_ELEMS)) == 0
            && (Shapes.Items[(int)ShapeOf(o)].Flags & SF_INDEXES) == 0;
        uint near = KindOf(o) == CLASS_ARRAY ? cap + 1024u : Math.Min(cap * 2u + 32u, 1024u);
        if (dense && i < 0x0800_0000u && (i <= near || (i / 8 < cap && Filled(list) > i / 8)))
        {
            uint to = GrowList(list, Math.Max(i + 1, i < 4 ? 4u : cap + cap / 2 + 1));
            SetElems(o, to);
            ListSet(to, i, v);
            return;
        }
        AddProp(o, JsKey.Index(i), flags, v);
    }

    private uint Filled(uint list)
    {
        uint n = 0;
        uint cap = ListCap(list);
        for (uint i = 0; i < cap; i++)
        {
            if (!ListGet(list, i).IsEmpty) n++;
        }
        return n;
    }

    private void Undense(uint o)
    {
        uint list = Elems(o);
        uint flags = ElemFlags(o);
        SetElems(o, 0);
        Heap.Items[(int)o] &= ~(HF_FROZEN_ELEMS | HF_SEALED_ELEMS);
        uint cap = ListCap(list);
        for (uint i = 0; i < cap; i++)
        {
            JsValue v = ListGet(list, i);
            if (!v.IsEmpty) AddProp(o, JsKey.Index(i), flags, v);
        }
        MakeDict(o);
        Shapes.Items[(int)ShapeOf(o)].Flags |= SF_INDEXES;
    }

    // -- [[DefineOwnProperty]] --------------------------------------------------------------------

    public bool DefineOwn(uint o, JsKey key, Desc d, out bool ok)
    {
        byte cls = KindOf(o);
        if (cls == CLASS_PROXY && ProxyVisible(key))
            return ProxyDefine(o, key, d, out ok);

        switch (cls)
        {
            case CLASS_MODULE:
                if (!GetOwn(o, key, out Desc? cur))
                {
                    ok = false;
                    return false;
                }
                if (!cur.HasValue)
                {
                    ok = false;
                    return true;
                }
                if ((d.Flags & HAS_WRITABLE) != 0 && ((d.Flags ^ cur.Value.Flags) & WRITABLE) != 0)
                {
                    ok = false;
                    return true;
                }
                if ((d.Flags & HAS_VALUE) != 0 && !SameValue(d.Value, cur.Value.Value))
                {
                    ok = false;
                    return true;
                }
                ok = Compatible(cur.Value, d);
                return true;

            case CLASS_TYPED_ARRAY:
                if (TypedIndex(key, out ulong ti))
                    return TypedDefine(JsValue.Object(o), ti, d, out ok);
                break;

            case CLASS_ARRAY:
                if (key.Bits == Sym.LENGTH.Bits)
                    return DefineLength(o, d, out ok);
                if (key.IsIndex)
                {
                    uint len = ArrayLen(o);
                    if (key.Ix >= len)
                    {
                        if ((Heap.Items[(int)o] & HF_FIXED_LENGTH) != 0)
                        {
                            ok = false;
                            return true;
                        }
                        if (!OrdinaryDefine(o, key, d))
                        {
                            ok = false;
                            return true;
                        }
                        SetArrayLen(o, key.Ix + 1);
                        ok = true;
                        return true;
                    }
                }
                break;

            case CLASS_STRING:
                if (!GetOwn(o, key, out Desc? sc))
                {
                    ok = false;
                    return false;
                }
                if (sc.HasValue && (sc.Value.Flags & CONFIGURABLE) == 0 && !OrdinaryGetOwn(o, key).HasValue)
                {
                    ok = Compatible(sc.Value, d);
                    return true;
                }
                break;

            case CLASS_ARGUMENTS:
                return DefineArgument(o, key, d, out ok);

            case CLASS_HOST_EXOTIC:
            case CLASS_HOST_ALL:
                Desc = d;
                if (!Exotic(EXOTIC_DEFINE, o, key, d.Value, out bool handled))
                {
                    ok = false;
                    return false;
                }
                if (handled)
                {
                    ok = Ret.Bits != JsValue.False.Bits;
                    return true;
                }
                break;
        }

        ok = OrdinaryDefine(o, key, d);
        return true;
    }

    private bool Compatible(Desc cur, Desc d)
    {
        if ((cur.Flags & CONFIGURABLE) != 0) return true;
        if ((d.Flags & HAS_CONFIGURABLE) != 0 && (d.Flags & CONFIGURABLE) != 0) return false;
        if ((d.Flags & HAS_ENUMERABLE) != 0 && ((d.Flags ^ cur.Flags) & ENUMERABLE) != 0) return false;
        if (!d.IsAccessor && !d.IsData) return true;
        if (d.IsAccessor != ((cur.Flags & ACCESSOR) != 0)) return false;
        if ((cur.Flags & ACCESSOR) != 0)
        {
            if ((d.Flags & HAS_GET) != 0 && d.Get != cur.Get) return false;
            if ((d.Flags & HAS_SET) != 0 && d.Set != cur.Set) return false;
            return true;
        }
        if ((cur.Flags & WRITABLE) != 0) return true;
        if ((d.Flags & HAS_WRITABLE) != 0 && (d.Flags & WRITABLE) != 0) return false;
        if ((d.Flags & HAS_VALUE) != 0 && !SameValue(d.Value, cur.Value)) return false;
        return true;
    }

    public bool OrdinaryDefine(uint o, JsKey key, Desc d)
    {
        Desc? existing = OrdinaryGetOwn(o, key);
        if (!existing.HasValue)
        {
            if ((Heap.Items[(int)o] & HF_NO_EXTEND) != 0) return false;
            uint newFlags = d.Flags & 7u;
            if (d.IsAccessor)
            {
                uint pair = NewAccessor(d.Get, d.Set);
                AddProp(o, key, (newFlags & 6u) | ACCESSOR, JsValue.Cell(pair));
                return true;
            }
            if (key.IsIndex) AddElem(o, key.Ix, d.Value, newFlags);
            else AddProp(o, key, newFlags, d.Value);
            return true;
        }

        Desc cur = existing.Value;
        if (!Compatible(cur, d)) return false;

        uint mask = 0;
        if ((d.Flags & HAS_ENUMERABLE) != 0) mask |= ENUMERABLE;
        if ((d.Flags & HAS_CONFIGURABLE) != 0) mask |= CONFIGURABLE;
        uint flags = (cur.Flags & 6u & ~mask) | (d.Flags & mask);
        JsValue value = cur.Value;

        if (d.IsAccessor)
        {
            JsValue get = (d.Flags & HAS_GET) != 0 ? d.Get : cur.Get;
            JsValue set = (d.Flags & HAS_SET) != 0 ? d.Set : cur.Set;
            value = JsValue.Cell(NewAccessor(get, set));
            flags |= ACCESSOR;
        }
        else if ((cur.Flags & ACCESSOR) != 0 && !d.IsData)
        {
            value = JsValue.Cell(NewAccessor(cur.Get, cur.Set));
            flags |= ACCESSOR;
        }
        else
        {
            if ((d.Flags & HAS_VALUE) != 0) value = d.Value;
            else if ((cur.Flags & ACCESSOR) != 0) value = JsValue.Undefined;
            flags |= (d.Flags & HAS_WRITABLE) != 0 ? (d.Flags & WRITABLE) : (cur.Flags & WRITABLE);
        }

        if (key.IsIndex)
        {
            uint list = Elems(o);
            if (key.Ix < ListCap(list) && !ListGet(list, key.Ix).IsEmpty)
            {
                if (flags == ElemFlags(o))
                {
                    ListSet(list, key.Ix, value);
                    return true;
                }
                Undense(o);
            }
        }

        uint pos = FindProp(ShapeOf(o), key);
        SetPropFlags(o, pos, flags);
        uint shape = ShapeOf(o);
        uint at = SlotAt(o, shape, PropAt(shape, pos).Slot);
        SetVal(at, value);
        return true;
    }

    private bool DefineArgument(uint o, JsKey key, Desc d, out bool ok)
    {
        uint slot = ArgSlot(o, key);
        if (slot == 0)
        {
            ok = OrdinaryDefine(o, key, d);
            return true;
        }
        Desc e = d;
        if (d.IsData && (d.Flags & HAS_VALUE) == 0 && (d.Flags & HAS_WRITABLE) != 0 && (d.Flags & WRITABLE) == 0)
        {
            e.Value = Val(slot);
            e.Flags |= HAS_VALUE;
        }
        if (!OrdinaryDefine(o, key, e))
        {
            ok = false;
            return true;
        }
        uint map = Val(o + 3).Ix;
        if (d.IsAccessor)
        {
            ListSet(map, key.Ix, JsValue.Empty);
        }
        else
        {
            if ((d.Flags & HAS_VALUE) != 0) SetVal(slot, d.Value);
            if ((d.Flags & HAS_WRITABLE) != 0 && (d.Flags & WRITABLE) == 0)
                ListSet(map, key.Ix, JsValue.Empty);
        }
        ok = true;
        return true;
    }

    private bool DefineLength(uint o, Desc d, out bool ok)
    {
        uint old = ArrayLen(o);
        uint n = old;
        if ((d.Flags & HAS_VALUE) != 0)
        {
            if (!ToUInt32(d.Value, out uint x))
            {
                ok = false;
                return false;
            }
            if (!ToNumber(d.Value, out double y))
            {
                ok = false;
                return false;
            }
            if ((double)x != y)
            {
                ok = false;
                return RangeError("Invalid array length");
            }
            n = x;
        }
        bool isFixed = (Heap.Items[(int)o] & HF_FIXED_LENGTH) != 0;
        Desc cur = Desc.Data(JsValue.UInt(ArrayLen(o)), isFixed ? 0u : WRITABLE);
        Desc e = d;
        if ((d.Flags & HAS_VALUE) != 0) e.Value = JsValue.UInt(n);
        if (!Compatible(cur, e))
        {
            ok = false;
            return true;
        }
        ok = true;
        if (n != ArrayLen(o)) ok = TruncateArray(o, n);
        if ((d.Flags & HAS_WRITABLE) != 0 && (d.Flags & WRITABLE) == 0)
            Heap.Items[(int)o] |= HF_FIXED_LENGTH;
        return true;
    }

    public bool SetLength(uint o, uint n)
    {
        if ((Heap.Items[(int)o] & HF_FIXED_LENGTH) != 0) return n == ArrayLen(o);
        return TruncateArray(o, n);
    }

    public bool TruncateArray(uint o, uint n)
    {
        uint old = ArrayLen(o);
        if (n < old)
        {
            uint list = Elems(o);
            uint cap = ListCap(list);
            if ((Heap.Items[(int)o] & (HF_FROZEN_ELEMS | HF_SEALED_ELEMS)) != 0)
            {
                uint i = Math.Min(cap, old);
                while (i > n)
                {
                    if (!ListGet(list, i - 1).IsEmpty)
                    {
                        SetArrayLen(o, i);
                        return false;
                    }
                    i--;
                }
            }
            else if (n < cap)
            {
                if (cap > 64 && n < cap / 4)
                {
                    uint keep = (n + 1u) | 1u;
                    Heap.Items[(int)list] = (Heap.Items[(int)list] & 0xFFFF_FFFF_0000_0000UL) | keep;
                    Retire(list + keep + 1, list + 1 + cap);
                    for (uint i = n; i < keep; i++) ListSet(list, i, JsValue.Empty);
                }
                else
                {
                    uint limit = Math.Min(cap, old);
                    for (uint i = n; i < limit; i++) ListSet(list, i, JsValue.Empty);
                }
            }

            if ((Shapes.Items[(int)ShapeOf(o)].Flags & SF_INDEXES) != 0)
            {
                var doomed = new ArenaVec<uint>(16);
                uint shape = ShapeOf(o);
                uint count = Shapes.Items[(int)shape].Count;
                for (uint i = 0; i < count; i++)
                {
                    var k = new JsKey(PropAt(shape, i).Key);
                    if (k.Bits != 0 && k.IsIndex && k.Ix >= n) doomed.Push(k.Ix);
                }
                doomed.AsSpan().Sort();
                for (int i = doomed.Count - 1; i >= 0; i--)
                {
                    uint idx = doomed.Items[i];
                    uint pos = FindProp(ShapeOf(o), JsKey.Index(idx));
                    if ((PropAt(ShapeOf(o), pos).Flags & CONFIGURABLE) == 0)
                    {
                        SetArrayLen(o, idx + 1);
                        return false;
                    }
                    RemoveProp(o, pos);
                }
            }
        }
        SetArrayLen(o, n);
        return true;
    }

    // -- [[Delete]] -------------------------------------------------------------------------------

    public bool DeleteOwn(uint o, JsKey key, out bool ok)
    {
        byte cls = KindOf(o);
        if (cls == CLASS_PROXY && ProxyVisible(key))
            return ProxyHasDelete(o, key, isDelete: true, out ok);

        switch (cls)
        {
            case CLASS_MODULE:
                if (!ModuleHas(o, key, out bool has))
                {
                    ok = false;
                    return false;
                }
                ok = !has;
                return true;

            case CLASS_TYPED_ARRAY:
                if (TypedIndex(key, out ulong ti))
                {
                    ok = ti >= TypedLength(JsValue.Object(o));
                    return true;
                }
                break;

            case CLASS_ARRAY:
                if (key.Bits == Sym.LENGTH.Bits)
                {
                    ok = false;
                    return true;
                }
                break;

            case CLASS_ERROR:
                if (key == Sym.STACK)
                {
                    if (!GetOwn(o, key, out Desc? ed))
                    {
                        ok = false;
                        return false;
                    }
                    if (!ed.HasValue) SetHidden(JsValue.Object(o), 0, JsValue.Undefined);
                }
                break;

            case CLASS_STRING:
                if (!GetOwn(o, key, out Desc? sd))
                {
                    ok = false;
                    return false;
                }
                if (sd.HasValue && (sd.Value.Flags & CONFIGURABLE) == 0)
                {
                    ok = false;
                    return true;
                }
                break;

            case CLASS_ARGUMENTS:
                if (!OrdinaryDelete(o, key))
                {
                    ok = false;
                    return true;
                }
                if (ArgSlot(o, key) != 0)
                {
                    uint map = Val(o + 3).Ix;
                    ListSet(map, key.Ix, JsValue.Empty);
                }
                ok = true;
                return true;

            case CLASS_HOST_EXOTIC:
            case CLASS_HOST_ALL:
                if (!Exotic(EXOTIC_DELETE, o, key, JsValue.Empty, out bool handled))
                {
                    ok = false;
                    return false;
                }
                if (handled)
                {
                    ok = Ret.Bits != JsValue.False.Bits;
                    return true;
                }
                break;
        }

        ok = OrdinaryDelete(o, key);
        return true;
    }

    private bool OrdinaryDelete(uint o, JsKey key)
    {
        if (key.IsIndex)
        {
            uint list = Elems(o);
            if (key.Ix < ListCap(list) && !ListGet(list, key.Ix).IsEmpty)
            {
                if ((Heap.Items[(int)o] & (HF_FROZEN_ELEMS | HF_SEALED_ELEMS)) != 0) return false;
                ListSet(list, key.Ix, JsValue.Empty);
                return true;
            }
        }
        if ((Heap.Items[(int)o] & HF_LAZY) != 0) Unlazy(o);
        uint shape = ShapeOf(o);
        uint pos = FindProp(shape, key);
        if (pos == NIL) return true;
        if ((PropAt(shape, pos).Flags & CONFIGURABLE) == 0) return false;
        RemoveProp(o, pos);
        return true;
    }

    // -- [[OwnPropertyKeys]] ----------------------------------------------------------------------

    private bool IndexKeys(ulong n, out ArenaVec<JsKey> result)
    {
        if (n > HeapLimit / 32)
        {
            result = ArenaVec<JsKey>.Empty;
            return RangeError("Too many keys");
        }
        result = new ArenaVec<JsKey>((int)n + 1);
        for (ulong i = 0; i < n; i++) result.Push(JsKey.Index((uint)i));
        return true;
    }

    public bool OwnKeys(uint o, out ArenaVec<JsKey> keys)
    {
        byte cls = KindOf(o);
        if (cls == CLASS_PROXY) return ProxyKeys(o, out keys);

        keys = ArenaVec<JsKey>.Empty;
        switch (cls)
        {
            case CLASS_MODULE:
                return ModuleKeys(o, out keys);
            case CLASS_TYPED_ARRAY:
                if (!IndexKeys(TypedLength(JsValue.Object(o)), out keys)) return false;
                break;
            case CLASS_STRING:
                if (!IndexKeys(StrLen(Val(o + 2)), out keys)) return false;
                break;
            case CLASS_HOST_EXOTIC:
            case CLASS_HOST_ALL:
                KeysBuf.Clear();
                if (!Exotic(EXOTIC_KEYS, o, JsKey.Index(0), JsValue.Empty, out _)) return false;
                keys = KeysBuf;
                KeysBuf = ArenaVec<JsKey>.Empty;
                break;
        }

        if ((Heap.Items[(int)o] & HF_LAZY) != 0) Unlazy(o);

        uint list = Elems(o);
        uint cap = ListCap(list);
        for (uint i = 0; i < cap; i++)
        {
            if (!ListGet(list, i).IsEmpty) keys.Push(JsKey.Index(i));
        }

        uint shape = ShapeOf(o);
        uint count = Shapes.Items[(int)shape].Count;
        if ((Shapes.Items[(int)shape].Flags & SF_INDEXES) != 0)
        {
            int start = keys.Count;
            for (uint i = 0; i < count; i++)
            {
                var k = new JsKey(PropAt(shape, i).Key);
                if (k.Bits != 0 && k.IsIndex) keys.Push(k);
            }
            if (start > 0 || keys.Count > 1)
                keys.AsSpan().Sort(static (a, b) => a.Bits.CompareTo(b.Bits));
        }

        if (cls == CLASS_ARRAY || cls == CLASS_STRING)
            keys.Push(Sym.LENGTH);

        bool hasSymbols = false;
        for (uint i = 0; i < count; i++)
        {
            var k = new JsKey(PropAt(shape, i).Key);
            if (k.IsString) keys.Push(k);
            else if (k.IsSymbol) hasSymbols = true;
        }
        if (hasSymbols)
        {
            for (uint i = 0; i < count; i++)
            {
                var k = new JsKey(PropAt(shape, i).Key);
                if (k.IsSymbol && (Heap.Items[(int)k.Ix] & HF_PRIVATE) == 0)
                    keys.Push(k);
            }
        }
        return true;
    }

    // -- Prototype and extensibility --------------------------------------------------------------

    public JsValue PlainProto(JsValue o)
    {
        uint p = Shapes.Items[(int)ShapeOf(o.Ix)].Proto;
        return p == 0 ? JsValue.Null : JsValue.Object(p);
    }

    public JsValue ProtoOf(uint o)
    {
        if (KindOf(o) == CLASS_PROXY) return ProxyProto(o, JsValue.Empty);
        uint p = Shapes.Items[(int)ShapeOf(o)].Proto;
        return p == 0 ? JsValue.Null : JsValue.Object(p);
    }

    public void PinHostPrototype(JsValue v)
    {
        if (ClassOf(v) == CLASS_HOST) Heap.Items[(int)v.Ix] |= HF_HOST_FIXED_PROTO;
    }

    private bool PinnedHost(uint o) => KindOf(o) == CLASS_HOST && (Heap.Items[(int)o] & HF_HOST_FIXED_PROTO) != 0;

    public bool SetProtoOf(uint o, JsValue proto, out bool ok)
    {
        if (KindOf(o) == CLASS_PROXY)
        {
            JsValue r = ProxyProto(o, proto);
            if (r.IsEmpty)
            {
                ok = false;
                return false;
            }
            ok = r == JsValue.True;
            return true;
        }
        uint p = proto.IsObject ? proto.Ix : 0u;
        if (Shapes.Items[(int)ShapeOf(o)].Proto == p)
        {
            ok = true;
            return true;
        }
        if (PinnedHost(o) || (Heap.Items[(int)o] & HF_NO_EXTEND) != 0 || KindOf(o) == CLASS_MODULE || o == Proto(P_OBJECT).Ix)
        {
            ok = false;
            return true;
        }
        uint q = p;
        while (q != 0)
        {
            if (q == o)
            {
                ok = false;
                return true;
            }
            if (KindOf(q) == CLASS_PROXY) break;
            q = Shapes.Items[(int)ShapeOf(q)].Proto;
        }
        ChangeProto(o, p);
        ok = true;
        return true;
    }

    public bool IsExtensible(uint o, out bool result)
    {
        if (KindOf(o) == CLASS_PROXY) return ProxyExtensible(o, prevent: false, out result);
        result = (Heap.Items[(int)o] & HF_NO_EXTEND) == 0;
        return true;
    }

    public bool PreventExtensions(uint o, out bool ok)
    {
        if (PinnedHost(o))
        {
            ok = false;
            return true;
        }
        if (KindOf(o) == CLASS_PROXY) return ProxyExtensible(o, prevent: true, out ok);
        if (KindOf(o) == CLASS_TYPED_ARRAY)
        {
            JsValue buffer = Val(o + 2);
            if (!Hidden(buffer, 1).IsUndefined && (Hidden(buffer, 2) != JsValue.True || Val(o + 4).IsUndefined))
            {
                ok = false;
                return true;
            }
        }
        if ((Heap.Items[(int)o] & HF_LAZY) != 0) Unlazy(o);
        StopExtending(o);
        ok = true;
        return true;
    }

    public void LockElems(uint o, bool freeze)
    {
        Heap.Items[(int)o] |= freeze ? (HF_FROZEN_ELEMS | HF_SEALED_ELEMS) : HF_SEALED_ELEMS;
    }
}
