using System.Runtime.CompilerServices;
using static SharpES.Constants;

namespace SharpES;

/// <summary>
/// Fast-path indexed reads and writes (`x[k]`) that require no conversions and execute no JS
/// (direct port of blood-browser index.blood).
/// </summary>
public sealed partial class JsRuntime
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue VmIndexFast(JsValue obj, JsValue key)
    {
        if (obj.IsString)
        {
            if (!key.IsInt || key.AsInt < 0 || key.Ix >= StrLen(obj)) return JsValue.Empty;
            Chars c = CharsOf(obj);
            return StrUnit(UnitAt(c, key.Ix));
        }
        if (!obj.IsObject) return JsValue.Empty;
        uint o = obj.Ix;
        byte cls = KindOf(o);
        if (key.IsInt)
        {
            if (key.AsInt < 0) return JsValue.Empty;
            if (cls == CLASS_TYPED_ARRAY)
            {
                JsValue v = TypedGetQuick(o, key.Ix);
                return v.IsEmpty ? TypedRead(obj, key.Ix) : v;
            }
            if (cls == CLASS_ARRAY)
            {
                uint list = Elems(o);
                if (key.Ix < ListCap(list))
                {
                    JsValue v = ListGet(list, key.Ix);
                    if (!v.IsEmpty) return v;
                }
                if (InheritsElements(o) || (Shapes.Items[(int)ShapeOf(o)].Flags & SF_INDEXES) != 0)
                    return JsValue.Empty;
                return JsValue.Undefined;
            }
            if (cls == CLASS_ARGUMENTS)
            {
                uint map = Hidden(obj, 1).Ix;
                if (key.Ix < ListCap(map) && !ListGet(map, key.Ix).IsEmpty)
                {
                    uint slot = ArgSlot(o, new JsKey(key.Bits));
                    return slot != 0 ? Val(slot) : JsValue.Empty;
                }
            }
            else if (IsExotic(cls) || cls == CLASS_STATE)
            {
                return JsValue.Empty;
            }
            uint elems = Elems(o);
            return key.Ix < ListCap(elems) ? ListGet(elems, key.Ix) : JsValue.Empty;
        }
        if (!key.IsString || (Heap.Items[(int)key.Ix] & HF_ATOM) == 0) return JsValue.Empty;
        var k = new JsKey(key.Bits);
        if (k.Bits == Sym.CALLER.Bits || k.Bits == Sym.ARGUMENTS.Bits) return JsValue.Empty;
        uint at = o;
        for (int hop = 0; hop < 8; hop++)
        {
            byte c = KindOf(at);
            if (IsExotic(c) || ((Heap.Items[(int)at] & HF_LAZY) != 0 && (c == CLASS_STATE || IsLazyKey(k))))
                return JsValue.Empty;
            uint shape = ShapeOf(at);
            uint pos = FindProp(shape, k);
            if (pos != NIL)
            {
                Prop p = PropAt(shape, pos);
                return (p.Flags & ACCESSOR) == 0 ? Val(SlotAt(at, shape, p.Slot)) : JsValue.Empty;
            }
            at = Shapes.Items[(int)shape].Proto;
            if (at == 0) return JsValue.Undefined;
        }
        return JsValue.Empty;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool VmSetIndexFast(JsValue obj, JsValue key, JsValue v)
    {
        if (!obj.IsObject) return false;
        uint o = obj.Ix;
        byte cls = KindOf(o);
        if (key.IsInt)
        {
            if (key.AsInt < 0) return false;
            if (cls == CLASS_TYPED_ARRAY && TypedSetQuick(o, key.Ix, v)) return true;
            if (cls == CLASS_TYPED_ARRAY && v.IsNumber && Hidden(obj, 3).Ix != 7 && Hidden(obj, 3).Ix != 8 && !ImmutableView(obj))
            {
                JsValue savedExc = Exc;
                bool ok = TypedWrite(obj, key.Ix, v);
                if (!ok) { Exc = savedExc; return false; }
                return true;
            }
            if (cls != CLASS_ARRAY || InheritsElements(o)) return false;
            if ((Heap.Items[(int)o] & (HF_FROZEN_ELEMS | HF_SEALED_ELEMS | HF_NO_EXTEND | HF_FIXED_LENGTH | HF_PROTO)) != 0)
                return false;
            if ((Shapes.Items[(int)ShapeOf(o)].Flags & (SF_INDEXES | SF_NO_EXTEND)) != 0) return false;
            uint n = ArrayLen(o);
            uint i = key.Ix;
            if (i > n || (i < n && i >= ListCap(Elems(o)))) return false;
            if (i == n) SetArrayLen(o, n + 1);
            PushElem(o, i, v);
            return true;
        }
        if (cls != CLASS_OBJECT || !key.IsString || (Heap.Items[(int)key.Ix] & HF_ATOM) == 0) return false;
        uint shape = ShapeOf(o);
        uint pos = FindProp(shape, new JsKey(key.Bits));
        if (pos == NIL) return false;
        Prop p = PropAt(shape, pos);
        if ((p.Flags & (ACCESSOR | WRITABLE)) != WRITABLE) return false;
        SetVal(SlotAt(o, shape, p.Slot), v);
        return true;
    }
}
