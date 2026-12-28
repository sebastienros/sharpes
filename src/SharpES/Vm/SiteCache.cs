using System.Runtime.CompilerServices;
using static SharpES.Constants;
using static SharpES.Opcodes;

namespace SharpES;

/// <summary>
/// Monomorphic / 4-way polymorphic property inline caches and prototype-chain watching
/// (direct port of blood-browser bytecode.blood site cache).
/// </summary>
public sealed partial class JsRuntime
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint CachedSlot(uint site, JsValue v, bool read)
    {
        ref Site st = ref Sites.Items[(int)site];
        if (!v.IsObject)
        {
            return (read && v.IsString && st.Inherited == OF_STRING && st.Epoch == Epoch) ? st.Holder : 0u;
        }
        uint ix = v.Ix;
        ulong[] heap = Heap.Items;
        uint shape = (uint)heap[(int)ix];
        if (read && st.Key.Bits == Sym.LENGTH.Bits && (byte)(heap[(int)ix] >> 32) == CLASS_ARRAY)
            return ix + 2;
        if (st.Inherited == shape && st.Epoch == Epoch)
        {
            uint o = st.Holder;
            if (o != 0 && st.Slot >= ACCESS_SLOT) return NIL;
            if (read && o != 0) return o;
            if (!read && o == 0 && (heap[(int)ix] & (HF_WATCHED | HF_LAZY)) == 0)
            {
                SetShape(ix, st.Slot);
                return ix + 2 + Shapes.Items[(int)shape].Count;
            }
        }
        for (int i = 0; i < 4; i++)
        {
            if (st.Shapes[i] == shape)
            {
                uint off = st.Slots[i];
                if ((st.Watched & (1 << i)) != 0)
                {
                    if (read && st.Epoch == Epoch) return off;
                    return 0;
                }
                return OwnAddress(ix, off);
            }
        }
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint OwnAddress(uint o, uint offset) =>
        (offset & OVERFLOW_OFFSET) == 0
            ? o + offset
            : (uint)(Heap.Items[(int)(o + 1)] >> 32) + (offset & ~OVERFLOW_OFFSET);

    private bool OrdinaryNames(byte cls, JsKey key)
    {
        if (cls == CLASS_ARRAY || cls == CLASS_ARGUMENTS) return true;
        if (cls == CLASS_TYPED_ARRAY) return !TypedIndex(key, out _);
        return cls != CLASS_STATE && !IsExotic(cls);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void FillSite(uint site, JsValue o)
    {
        JsKey key = Sites.Items[(int)site].Key;
        if (key.IsIndex) return;
        if (!o.IsObject)
        {
            if (o.IsString && key.Bits != Sym.LENGTH.Bits) CacheStringMethod(site, key);
            return;
        }
        if (!OrdinaryNames(KindOf(o.Ix), key)) return;
        uint shape = ShapeOf(o.Ix);
        uint pos = FindProp(shape, key);
        if (pos == NIL)
        {
            bool typed = key.Bits == Sym.LENGTH.Bits && KindOf(o.Ix) == CLASS_TYPED_ARRAY;
            if (typed || (key.Bits != Sym.LENGTH.Bits && key.Bits != Sym.NAME.Bits && key.Bits != Sym.PROTOTYPE.Bits))
                CacheInherited(site, shape, key);
            return;
        }
        Prop prop = PropAt(shape, pos);
        Shape s = Shapes.Items[(int)shape];
        uint offset = prop.Slot < s.InlineSlots
            ? 2u + s.Hidden + prop.Slot
            : OVERFLOW_OFFSET | (prop.Slot - s.InlineSlots + 1u);
        ref Site st = ref Sites.Items[(int)site];
        if ((prop.Flags & ACCESSOR) != 0)
        {
            if (key.Bits == Sym.CALLER.Bits || key.Bits == Sym.ARGUMENTS.Bits) return;
            if (st.Scratch != 0) RememberMethod(ref st, Epoch);
            st.Inherited = shape;
            st.Holder = offset;
            st.Slot = OWN_ACCESS;
            st.Epoch = Epoch;
            if ((s.Flags & SF_DICT) != 0) Shapes.Items[(int)shape].Flags |= SF_CACHED;
            return;
        }
        if ((prop.Flags & WRITABLE) == 0) return;
        byte i = st.Next;
        st.Watched &= (byte)~(1 << i);
        st.Shapes[i] = shape;
        st.Slots[i] = offset;
        if (i == 0) st.InlineOffset = prop.Slot < s.InlineSlots ? offset : 0u;
        st.Next = (byte)((i + 1) & 3);
        if ((Shapes.Items[(int)shape].Flags & SF_DICT) != 0) Shapes.Items[(int)shape].Flags |= SF_CACHED;
    }

    private static void RememberMethod(ref Site site, uint epoch)
    {
        if (site.Epoch != epoch)
        {
            for (int j = 0; j < 4; j++)
            {
                if ((site.Watched & (1 << j)) != 0) site.Shapes[j] = 0;
            }
            site.Watched = 0;
            return;
        }
        if (site.Slot != DATA_SLOT || site.Holder == 0) return;
        byte i = site.Next;
        site.Shapes[i] = site.Inherited;
        site.Slots[i] = site.Holder;
        site.Watched |= (byte)(1 << i);
        if (i == 0) site.InlineOffset = 0;
        site.Next = (byte)((i + 1) & 3);
    }

    private void CacheStringMethod(uint site, JsKey key)
    {
        uint at = Proto(P_STRING).Ix;
        for (int hop = 0; hop < 2; hop++)
        {
            if (at == 0 || (Heap.Items[(int)at] & HF_LAZY) != 0) return;
            byte cls = KindOf(at);
            if (cls != CLASS_STRING && cls != CLASS_OBJECT) return;
            uint s = ShapeOf(at);
            uint pos = FindProp(s, key);
            Heap.Items[(int)at] |= HF_WATCHED;
            if (pos != NIL)
            {
                Prop p = PropAt(s, pos);
                if ((p.Flags & ACCESSOR) != 0) return;
                ref Site st = ref Sites.Items[(int)site];
                if (st.Scratch != 0) RememberMethod(ref st, Epoch);
                st.Inherited = OF_STRING;
                st.Holder = SlotAt(at, s, p.Slot);
                st.Slot = DATA_SLOT;
                st.Epoch = Epoch;
                return;
            }
            at = Shapes.Items[(int)s].Proto;
        }
    }

    private void CacheInherited(uint site, uint shape, JsKey key)
    {
        uint at = Shapes.Items[(int)shape].Proto;
        if (key.Bits == Sym.CALLER.Bits || key.Bits == Sym.ARGUMENTS.Bits) return;
        for (int hop = 0; hop < 8; hop++)
        {
            if (at == 0)
            {
                if ((Shapes.Items[(int)shape].Flags & SF_DICT) != 0) Shapes.Items[(int)shape].Flags |= SF_CACHED_MISS;
                ref Site st = ref Sites.Items[(int)site];
                if (st.Scratch != 0) RememberMethod(ref st, Epoch);
                st.Inherited = shape;
                st.Holder = Absent;
                st.Slot = DATA_SLOT;
                st.Epoch = Epoch;
                return;
            }
            byte cls = KindOf(at);
            if (cls == CLASS_STATE || (cls != CLASS_ARRAY && IsExotic(cls))) return;
            if (key.Bits == Sym.LENGTH.Bits && cls != CLASS_OBJECT) return;
            uint s = ShapeOf(at);
            uint pos = FindProp(s, key);
            Heap.Items[(int)at] |= HF_WATCHED;
            if (pos != NIL)
            {
                Prop p = PropAt(s, pos);
                if ((Shapes.Items[(int)shape].Flags & SF_DICT) != 0) Shapes.Items[(int)shape].Flags |= SF_CACHED_MISS;
                ref Site st = ref Sites.Items[(int)site];
                if (st.Scratch != 0) RememberMethod(ref st, Epoch);
                st.Inherited = shape;
                st.Holder = SlotAt(at, s, p.Slot);
                st.Slot = (p.Flags & ACCESSOR) != 0 ? ACCESS_SLOT : DATA_SLOT;
                st.Epoch = Epoch;
                return;
            }
            at = Shapes.Items[(int)s].Proto;
        }
    }
}
