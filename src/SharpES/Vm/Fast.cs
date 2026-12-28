using System.Runtime.CompilerServices;
using static SharpES.Constants;
using static SharpES.Opcodes;

namespace SharpES;

/// <summary>
/// Fast-path helpers for operands, numeric leaf callbacks, shape transitions,
/// for-in shape snapshots, accessors, and method lookup (direct port of blood-browser fast.blood).
/// </summary>
public sealed partial class JsRuntime
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint RhsReg(uint r) => r < 128 ? r : (r | 0x8000_0000u);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue Operand(uint baseReg, uint c)
    {
        if (c < 128) return Stack.Items[(int)(baseReg + c)];
        if (c < RHS_CONST) return JsValue.Int((int)(c - 128));
        if (c < 0x8000_0000u) return Consts.Items[(int)(c & ~RHS_CONST)];
        return Stack.Items[(int)(baseReg + (c & 0x7FFF_FFFFu))];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal JsValue StepSlow(JsValue v, uint op)
    {
        JsValue x = ToNumeric(v);
        if (x.IsEmpty) return JsValue.Empty;
        JsValue one = x.IsBigInt ? NewBigInt(false, [1UL]) : JsValue.Int(1);
        return Binary(op, x, one);
    }

    internal static uint NumericLeaf(ReadOnlySpan<uint> code, ReadOnlySpan<JsValue> values, uint first)
    {
        int i = 0;
        while (i < code.Length && (code[i] & 255u) == ARG)
        {
            if (i >= 8 || (code[i] >> 8) != (((uint)i + 5u) | ((uint)i << 8))) return 0;
            i++;
        }
        uint argc = (uint)i;
        if (argc == 0) return 0;
        uint reg = NIL;
        uint literal = 0;
        if (i < code.Length && (code[i] & 127u) == LOAD)
        {
            uint loadIns = code[i++];
            reg = (loadIns >> 8) & 255u;
            uint index = loadIns >> 16;
            if ((loadIns & 128) != 0)
            {
                if (i + 3 > code.Length) return 0;
                reg = code[i];
                index = code[i + 1] | (code[i + 2] << 8);
                i += 3;
            }
            if (index < first || index - first >= (uint)values.Length) return 0;
            JsValue v = values[(int)(index - first)];
            if (!v.IsInt || v.Ix >= 128) return 0;
            literal = v.Ix + 128;
        }
        if (i + 2 > code.Length) return 0;
        uint ins = code[i];
        uint op = ins & 255u;
        if (op < BIN || op >= BIN + 20 || code[i + 1] != (RET | (ins & 0xFF00u))) return 0;
        uint b = (ins >> 16) & 255u;
        uint c = ins >> 24;
        uint x = b == reg ? literal : (b >= 5 && b < 5 + argc) ? b - 5 : NIL;
        if (x == NIL) return 0;
        uint y = c >= 128 ? c : c == reg ? literal : (c >= 5 && c < 5 + argc) ? c - 5 : NIL;
        if (y == NIL) return 0;
        return op | (x << 8) | (y << 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JsValue LeafValue(uint leaf, ReadOnlySpan<JsValue> args)
    {
        uint a = (leaf >> 8) & 255u;
        uint b = leaf >> 16;
        JsValue x = a >= 128 ? JsValue.Int((int)(a - 128)) : (a < (uint)args.Length ? args[(int)a] : JsValue.Empty);
        if (x.IsEmpty) return JsValue.Empty;
        JsValue y = b >= 128 ? JsValue.Int((int)(b - 128)) : (b < (uint)args.Length ? args[(int)b] : JsValue.Empty);
        if (y.IsEmpty || !x.IsNumber || !y.IsNumber) return JsValue.Empty;
        return Numeric((leaf & 255u) - BIN, x.AsNum, y.AsNum);
    }

    internal void CacheTransition(uint site, uint before, uint after, JsKey key)
    {
        Shape s = Shapes.Items[(int)before];
        if ((s.Flags & (SF_DICT | SF_NO_EXTEND)) != 0 || s.Hidden != 0 || s.Count >= s.InlineSlots || key.IsIndex) return;
        if (FindTransition(before, key.Bits, PLAIN) != after) return;
        uint at = s.Proto;
        for (int hop = 0; hop < 8; hop++)
        {
            if (at == 0)
            {
                ref Site st = ref Sites.Items[(int)site];
                st.Inherited = before;
                st.Holder = 0;
                st.Slot = after;
                st.Epoch = Epoch;
                return;
            }
            if (IsExotic(KindOf(at)) || (Heap.Items[(int)at] & HF_LAZY) != 0) return;
            uint shape = ShapeOf(at);
            if (FindProp(shape, key) != NIL) return;
            Heap.Items[(int)at] |= HF_WATCHED;
            at = Shapes.Items[(int)shape].Proto;
        }
    }

    internal uint EnumerationShape(JsValue src)
    {
        if (ClassOf(src) != CLASS_OBJECT || Elems(src.Ix) != 0) return 0;
        uint shape = ShapeOf(src.Ix);
        Shape s = Shapes.Items[(int)shape];
        if ((s.Flags & (SF_DICT | SF_INDEXES)) != 0 || s.Count > 65535) return 0;
        if (s.Proto != 0)
        {
            if (s.Proto != Proto(P_OBJECT).Ix || Elems(s.Proto) != 0) return 0;
            Shape parent = Shapes.Items[(int)ShapeOf(s.Proto)];
            if (parent.Proto != 0 || parent.Count > 64) return 0;
            Prop[] pProps = Tables.Items[(int)parent.Table].Props.Items;
            for (uint i = 0; i < parent.Count; i++)
            {
                Prop p = pProps[(int)i];
                if (p.Key != 0 && (p.Flags & ENUMERABLE) != 0) return 0;
            }
        }
        Prop[] props = Tables.Items[(int)s.Table].Props.Items;
        for (uint i = 0; i < s.Count; i++)
        {
            Prop p = props[(int)i];
            if ((p.Flags & ENUMERABLE) == 0 || (p.Key >> 48) != JsValue.TAG_STRING) return 0;
        }
        return shape;
    }

    internal JsValue AccessorHit(uint site, JsValue o, JsValue x, bool get, bool strict)
    {
        ref Site st = ref Sites.Items[(int)site];
        uint at = st.Holder;
        uint addr = st.Slot == OWN_ACCESS ? OwnAddress(o.Ix, at) : at;
        uint pair = (uint)Heap.Items[(int)addr];
        JsValue f = new(Heap.Items[(int)(pair + (get ? 1u : 2u))]);
        if (f.IsUndefined)
        {
            if (!get && strict)
            {
                string name = KeyText(st.Key);
                return TypeErrorVal($"Cannot assign to read only property '{name}' of object");
            }
            return JsValue.Undefined;
        }
        return CallAccessor(f, o, x, get);
    }

    internal JsValue CallGetter(JsValue f, JsValue o) =>
        f.IsUndefined ? JsValue.Undefined : CallAccessor(f, o, JsValue.Undefined, true);

    internal JsValue CallAccessor(JsValue f, JsValue o, JsValue x, bool get)
    {
        if (!f.IsObject || (byte)(Heap.Items[(int)f.Ix] >> 32) != CLASS_NATIVE)
        {
            if (get && ClassOf(f) == CLASS_FUNCTION)
            {
                uint n = (uint)Heap.Items[(int)(f.Ix + 2)];
                uint at = Top;
                if (Funcs.Items[(int)n].Expression.Op != 0 && Units[(int)Funcs.Items[(int)n].Unit].Realm == Realm && (ulong)at + 2 <= MaxStack)
                {
                    ReserveStack(at + 2);
                    Stack.Items[(int)at] = f;
                    Stack.Items[(int)(at + 1)] = o;
                    JsValue v = InlineExprEval(n, f, at, 0);
                    if (!v.IsEmpty) return v;
                }
            }
            return get ? VmCall(f, o, ReadOnlySpan<JsValue>.Empty) : VmCall(f, o, [x]);
        }
        uint top = Top;
        uint argc = get ? 0u : 1u;
        if ((ulong)top + 2 + argc > MaxStack)
        {
            Terminated = true;
            return RangeErrorVal("Maximum call stack size exceeded");
        }
        if (get && ClassOf(o) == CLASS_TYPED_ARRAY && QuickNumber(f) == Q_TYPED_LENGTH)
            return JsValue.UInt(TypedLength(o));
        Top = top + 2 + argc;
        try
        {
            if (Top > (uint)Stack.Count) ReserveStack(Top);
            Stack.Items[(int)top] = f;
            Stack.Items[(int)(top + 1)] = o;
            if (!get) Stack.Items[(int)(top + 2)] = x;
            return NativeWindow(f, top + 2, argc);
        }
        finally
        {
            Top = top;
        }
    }

    internal JsValue MethodLookup(uint site, JsValue receiver)
    {
        uint at = CachedSlot(site, receiver, true);
        if (at == NIL) return AccessorHit(site, receiver, JsValue.Undefined, true, false);
        if (at != 0) return Val(at);
        JsKey key = Sites.Items[(int)site].Key;
        JsValue value = VmGet(receiver, key);
        if (value.IsEmpty) return JsValue.Empty;
        FillSite(site, receiver);
        return value;
    }
}
