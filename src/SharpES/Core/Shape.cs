using System.Runtime.CompilerServices;
using static SharpES.Constants;

namespace SharpES;

/// <summary>
/// Hidden class (shape) describing an object's prototype, class, own property layout, and inline slot count
/// (direct port of blood-browser pkg/engine/js/shape.blood).
/// </summary>
public struct Shape
{
    public uint Proto;
    public uint Table;
    public uint Count;
    public byte Class;
    public byte Flags;
    public ushort Words;
    public byte Hidden;
    public byte InlineSlots;
    public bool Marked;
}

public struct Prop
{
    /// <summary>Bits of a <see cref="JsKey"/>; 0 once deleted.</summary>
    public ulong Key;
    public uint Slot;
    public uint Flags;
}

public struct PropTable
{
    public ArenaVec<Prop> Props;
    /// <summary>Open-addressing hash index storing (pos + 1), created when Props.Count > 8.</summary>
    public ArenaVec<uint> Index;
    public uint Live;
    public bool Marked;
}

internal struct Transition
{
    public uint From;
    public uint To;
    public ulong Key;
    public uint Flags;
}

public sealed partial class JsRuntime
{
    private const uint MAX_FAST = 512;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong KeyHash(ulong k) => unchecked(((k ^ (k >> 41)) * 0x9E37_79B9_7F4A_7C15UL) >> 32);

    /// <summary>Position of <paramref name="key"/> among the properties of <paramref name="shape"/>, or NIL.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint FindProp(uint shape, JsKey key)
    {
        ref Shape s = ref Shapes.Items[(int)shape];
        uint count = s.Count;
        if (count == 0) return NIL;
        ref PropTable pt = ref Tables.Items[(int)s.Table];
        Prop[] props = pt.Props.Items;
        ulong kb = key.Bits;

        if (count <= 8)
        {
            if (props[0].Key == kb) return 0;
            if (count == 1) return NIL;
            if (props[1].Key == kb) return 1;
            if (count == 2) return NIL;
            if (props[2].Key == kb) return 2;
            if (count == 3) return NIL;
            if (props[3].Key == kb) return 3;
            for (int i = 4; i < (int)count; i++)
            {
                if (props[i].Key == kb) return (uint)i;
            }
            return NIL;
        }

        uint[] index = pt.Index.Items;
        uint mask = (uint)pt.Index.Count - 1;
        uint slot = (uint)KeyHash(kb) & mask;
        while (true)
        {
            uint e = index[(int)slot];
            if (e == 0) return NIL;
            if (e <= count && props[(int)(e - 1)].Key == kb) return e - 1;
            slot = (slot + 1) & mask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Prop PropAt(uint shape, uint pos) => Tables.Items[(int)Shapes.Items[(int)shape].Table].Props.Items[(int)pos];

    private static void IndexProp(ref PropTable t, ulong key, uint pos)
    {
        uint mask = (uint)t.Index.Count - 1;
        uint i = (uint)KeyHash(key) & mask;
        uint[] idx = t.Index.Items;
        while (idx[(int)i] != 0) i = (i + 1) & mask;
        idx[(int)i] = pos + 1;
    }

    private static void PushProp(ref PropTable t, Prop p)
    {
        t.Props.Push(p);
        t.Live++;
        int n = t.Props.Count;
        if (n <= 8) return;
        if (n * 2 > t.Index.Count)
        {
            int newSize = Math.Max(32, t.Index.Count * 2);
            t.Index = ArenaVec<uint>.Filled(newSize, 0);
            for (int i = 0; i < n; i++)
            {
                ulong k = t.Props.Items[i].Key;
                if (k != 0) IndexProp(ref t, k, (uint)i);
            }
        }
        else
        {
            IndexProp(ref t, p.Key, (uint)(n - 1));
        }
    }

    private uint AddShape(Shape s)
    {
        Shapes.Push(s);
        ChargeMetadata(32);
        return (uint)(Shapes.Count - 1);
    }

    /// <summary>Root shape for an object with no properties yet.</summary>
    public uint RootShape(uint proto, byte cls, uint hidden, uint inlineSlots)
    {
        uint words = (2u + hidden + Math.Min(inlineSlots, 120u) + 1u) & 0xFFFEu;
        uint id = (words << 16) | (hidden << 8) | cls;
        uint known = FindTransition(proto | 0x8000_0000u, 0UL, id);
        if (known != 0) return known;
        if (proto != 0) BecameProto(proto);
        uint s = AddShape(new Shape
        {
            Proto = proto,
            Table = 0,
            Count = 0,
            Class = cls,
            Flags = 0,
            Words = (ushort)words,
            Hidden = (byte)hidden,
            InlineSlots = (byte)(words - 2 - hidden),
            Marked = false
        });
        AddTransition(new Transition { From = proto | 0x8000_0000u, To = s, Key = 0UL, Flags = id });
        return s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong TransitionHash(uint from, ulong key, uint flags) =>
        unchecked(((from * 0x9E37_79B9_7F4A_7C15UL) ^ (key * 0xC2B2_AE3D_27D4_EB4FUL) ^ (flags * 0x1656_67B1_9E37_79F9UL)) >> 29);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint FindTransition(uint from, ulong key, uint flags)
    {
        Transition[] table = Transitions;
        uint mask = (uint)table.Length - 1;
        uint i = (uint)TransitionHash(from, key, flags) & mask;
        while (true)
        {
            ref Transition entry = ref table[(int)i];
            if (entry.To == 0) return 0;
            if (entry.From == from && entry.Key == key && entry.Flags == flags) return entry.To;
            i = (i + 1) & mask;
        }
    }

    private void AddTransition(Transition t)
    {
        TransitionCount++;
        if (TransitionCount * 2 > (ulong)Transitions.Length)
        {
            Transition[] old = Transitions;
            Transition[] next = new Transition[old.Length * 2];
            for (int i = 0; i < old.Length; i++)
            {
                if (old[i].To != 0) PutTransition(next, old[i]);
            }
            Transitions = next;
        }
        PutTransition(Transitions, t);
    }

    private static void PutTransition(Transition[] table, Transition t)
    {
        uint mask = (uint)table.Length - 1;
        uint i = (uint)TransitionHash(t.From, t.Key, t.Flags) & mask;
        while (table[(int)i].To != 0) i = (i + 1) & mask;
        table[(int)i] = t;
    }

    /// <summary>
    /// Transition to a child shape adding <paramref name="key"/>, or 0 if the object should convert to a dictionary.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public uint ShapeWith(uint shape, JsKey key, uint flags)
    {
        uint known = FindTransition(shape, key.Bits, flags);
        if (known != 0) return known;
        Shape s = Shapes.Items[(int)shape];
        if (s.Count >= MAX_FAST) return 0;
        var p = new Prop { Key = key.Bits, Slot = s.Count, Flags = flags };
        uint table = s.Table;
        if (table == 0 || Tables.Items[(int)table].Props.Count != (int)s.Count)
        {
            // Another child extended the shared table first, so fork this branch
            table = CopyTable(s.Table, s.Count);
        }
        PushProp(ref Tables.Items[(int)table], p);
        s.Table = table;
        s.Count += 1;
        s.Marked = false;
        uint to = AddShape(s);
        AddTransition(new Transition { From = shape, To = to, Key = key.Bits, Flags = flags });
        return to;
    }

    private uint CopyTable(uint from, uint count)
    {
        var t = new PropTable
        {
            Props = new ArenaVec<Prop>((int)count + 4),
            Index = ArenaVec<uint>.Empty,
            Live = 0,
            Marked = false
        };
        if (count > 0)
        {
            Prop[] src = Tables.Items[(int)from].Props.Items;
            for (int i = 0; i < (int)count; i++)
                PushProp(ref t, src[i]);
        }
        Tables.Push(t);
        ChargeMetadata((ulong)count * 16UL + 80UL);
        return (uint)(Tables.Count - 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ShapeOf(uint o) => (uint)Heap.Items[(int)o];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetShape(uint o, uint shape)
    {
        Heap.Items[(int)o] = (Heap.Items[(int)o] & 0xFFFF_FFFF_0000_0000UL) | shape;
    }

    /// <summary>Call before mutating an object's property set, attributes, or prototype.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ShapeChanges(uint o)
    {
        if ((Heap.Items[(int)o] & HF_WATCHED) != 0)
        {
            Heap.Items[(int)o] &= ~HF_WATCHED;
            Epoch++;
        }
    }

    /// <summary>Convert <paramref name="o"/> to an unshared dictionary shape.</summary>
    public void MakeDict(uint o)
    {
        uint old = ShapeOf(o);
        Shape s = Shapes.Items[(int)old];
        if ((s.Flags & SF_DICT) != 0) return;
        uint table = CopyTable(s.Table, s.Count);
        s.Table = table;
        s.Flags |= SF_DICT;
        s.Marked = false;
        uint to = AddShape(s);
        SetShape(o, to);
    }

    /// <summary>Assign a fresh shape number to a dictionary object so inline caches miss.</summary>
    private void Renew(uint o)
    {
        uint old = ShapeOf(o);
        Shape s = Shapes.Items[(int)old];
        s.Flags &= unchecked((byte)~(SF_CACHED | SF_CACHED_MISS));
        uint to = AddShape(s);
        Shapes.Items[(int)old].Table = 0;
        Shapes.Items[(int)old].Count = 0;
        Shapes.Items[(int)old].Proto = 0;
        SetShape(o, to);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint SlotAt(uint o, uint shape, uint slot)
    {
        ref Shape s = ref Shapes.Items[(int)shape];
        uint n = s.InlineSlots;
        if (slot < n) return o + 2u + s.Hidden + slot;
        return (uint)(Heap.Items[(int)(o + 1)] >> 32) + 1u + slot - n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SlotRoom(uint o, uint shape, uint slot)
    {
        uint n = Shapes.Items[(int)shape].InlineSlots;
        if (slot < n) return;
        uint list = (uint)(Heap.Items[(int)(o + 1)] >> 32);
        uint need = slot - n + 1;
        uint cap = ListCap(list);
        if (need > cap)
        {
            uint to = GrowList(list, Math.Max(Math.Max(need, cap * 2), 3u));
            Heap.Items[(int)(o + 1)] = (uint)Heap.Items[(int)(o + 1)] | ((ulong)to << 32);
        }
    }

    /// <summary>Add a property <paramref name="o"/> does not yet have.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void AddProp(uint o, JsKey key, uint flags, JsValue v)
    {
        ShapeChanges(o);
        uint shape = ShapeOf(o);
        if ((Shapes.Items[(int)shape].Flags & SF_DICT) == 0)
        {
            uint to = key.IsIndex ? 0u : ShapeWith(shape, key, flags);
            if (to != 0)
            {
                uint fastSlot = Shapes.Items[(int)to].Count - 1;
                SlotRoom(o, to, fastSlot);
                SetShape(o, to);
                SetVal(SlotAt(o, to, fastSlot), v);
                return;
            }
            MakeDict(o);
        }
        else if ((Shapes.Items[(int)shape].Flags & SF_CACHED_MISS) != 0)
        {
            Renew(o);
        }

        shape = ShapeOf(o);
        if (key.IsIndex)
        {
            Shapes.Items[(int)shape].Flags |= SF_INDEXES;
            if ((Heap.Items[(int)o] & HF_PROTO) != 0) IndexProtos = true;
        }
        uint t = Shapes.Items[(int)shape].Table;
        if (Tables.Items[(int)t].Props.Count > 32 && (ulong)Tables.Items[(int)t].Live * 2 < (ulong)Tables.Items[(int)t].Props.Count)
            Squeeze(o);

        shape = ShapeOf(o);
        t = Shapes.Items[(int)shape].Table;
        uint slot = (uint)Tables.Items[(int)t].Props.Count;
        PushProp(ref Tables.Items[(int)t], new Prop { Key = key.Bits, Slot = slot, Flags = flags });
        Shapes.Items[(int)shape].Count = slot + 1;
        ChargeMetadata(24);
        SlotRoom(o, shape, slot);
        SetVal(SlotAt(o, shape, slot), v);
    }

    /// <summary>Compact deleted entries out of a dictionary shape and pack remaining slot values.</summary>
    private void Squeeze(uint o)
    {
        Renew(o);
        uint shape = ShapeOf(o);
        uint t = Shapes.Items[(int)shape].Table;
        ArenaVec<Prop> old = Tables.Items[(int)t].Props;
        Tables.Items[(int)t].Props = new ArenaVec<Prop>((int)Tables.Items[(int)t].Live + 4);
        Tables.Items[(int)t].Index = ArenaVec<uint>.Empty;
        Tables.Items[(int)t].Live = 0;

        for (int i = 0; i < old.Count; i++)
        {
            Prop p = old.Items[i];
            if (p.Key == 0) continue;
            uint slot = (uint)Tables.Items[(int)t].Props.Count;
            uint fromAddr = SlotAt(o, shape, p.Slot);
            uint toAddr = SlotAt(o, shape, slot);
            SetVal(toAddr, Val(fromAddr));
            p.Slot = slot;
            PushProp(ref Tables.Items[(int)t], p);
        }
        Shapes.Items[(int)shape].Count = (uint)Tables.Items[(int)t].Props.Count;
    }

    public void RemoveProp(uint o, uint pos)
    {
        ShapeChanges(o);
        MakeDict(o);
        if ((Shapes.Items[(int)ShapeOf(o)].Flags & SF_CACHED) != 0) Renew(o);
        uint shape = ShapeOf(o);
        uint t = Shapes.Items[(int)shape].Table;
        ref PropTable pt = ref Tables.Items[(int)t];
        uint at = SlotAt(o, shape, pt.Props.Items[(int)pos].Slot);
        SetVal(at, JsValue.Undefined);
        pt.Props.Items[(int)pos].Key = 0;
        pt.Live--;
    }

    public void SetPropFlags(uint o, uint pos, uint flags)
    {
        uint shape = ShapeOf(o);
        Prop old = PropAt(shape, pos);
        if (old.Flags == flags) return;
        ShapeChanges(o);
        if ((Shapes.Items[(int)shape].Flags & SF_DICT) != 0)
        {
            if ((Shapes.Items[(int)shape].Flags & SF_CACHED) != 0) Renew(o);
            uint t = Shapes.Items[(int)ShapeOf(o)].Table;
            Tables.Items[(int)t].Props.Items[(int)pos].Flags = flags;
            return;
        }
        uint id = flags | 0x100u;
        uint to = FindTransition(shape, old.Key, id);
        if (to == 0)
        {
            Shape s = Shapes.Items[(int)shape];
            uint table = CopyTable(s.Table, s.Count);
            Tables.Items[(int)table].Props.Items[(int)pos].Flags = flags;
            s.Table = table;
            s.Marked = false;
            to = AddShape(s);
            AddTransition(new Transition { From = shape, To = to, Key = old.Key, Flags = id });
        }
        SetShape(o, to);
    }

    public void StopExtending(uint o)
    {
        uint shape = ShapeOf(o);
        if ((Shapes.Items[(int)shape].Flags & SF_NO_EXTEND) != 0) return;
        Heap.Items[(int)o] |= HF_NO_EXTEND;
        ShapeChanges(o);
        if ((Shapes.Items[(int)shape].Flags & SF_DICT) != 0)
        {
            Renew(o);
            Shapes.Items[(int)ShapeOf(o)].Flags |= SF_NO_EXTEND;
            return;
        }
        uint to = FindTransition(shape, 0UL, 0x200u);
        if (to == 0)
        {
            Shape s = Shapes.Items[(int)shape];
            uint table = CopyTable(s.Table, s.Count);
            s.Table = table;
            s.Flags |= SF_NO_EXTEND;
            s.Marked = false;
            to = AddShape(s);
            AddTransition(new Transition { From = shape, To = to, Key = 0UL, Flags = 0x200u });
        }
        SetShape(o, to);
    }

    public void ChangeProto(uint o, uint proto)
    {
        ShapeChanges(o);
        Shape s = Shapes.Items[(int)ShapeOf(o)];
        if (s.Proto == proto) return;
        if (proto != 0) BecameProto(proto);
        if ((s.Flags & SF_DICT) != 0)
        {
            Renew(o);
            Shapes.Items[(int)ShapeOf(o)].Proto = proto;
            return;
        }
        if (s.Count > 64 || (s.Flags & SF_NO_EXTEND) != 0)
        {
            MakeDict(o);
            Shapes.Items[(int)ShapeOf(o)].Proto = proto;
            return;
        }
        uint to = RootShape(proto, s.Class, s.Hidden, s.InlineSlots);
        for (uint i = 0; i < s.Count; i++)
        {
            Prop p = Tables.Items[(int)s.Table].Props.Items[(int)i];
            to = ShapeWith(to, new JsKey(p.Key), p.Flags);
        }
        SetShape(o, to);
    }

    public void BecameProto(uint o)
    {
        Heap.Items[(int)o] |= HF_PROTO;
        if (!IndexProtos && HasIndexes(o)) IndexProtos = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool InheritsElements(uint o) => IndexProtos && ChainHasIndexes(o);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ChainHasIndexes(uint o)
    {
        uint at = Shapes.Items[(int)ShapeOf(o)].Proto;
        while (at != 0)
        {
            if (HasIndexes(at)) return true;
            at = Shapes.Items[(int)ShapeOf(at)].Proto;
        }
        return false;
    }

    private bool HasIndexes(uint o)
    {
        byte c = KindOf(o);
        if (c == CLASS_PROXY || c == CLASS_TYPED_ARRAY || c == CLASS_HOST_EXOTIC || c == CLASS_HOST_ALL || c == CLASS_ARGUMENTS || c == CLASS_MODULE)
            return true;
        if (c == CLASS_STRING) return StrLen(Val(o + 2)) > 0;
        if ((Shapes.Items[(int)ShapeOf(o)].Flags & SF_INDEXES) != 0) return true;
        uint list = (uint)Heap.Items[(int)(o + 1)];
        uint cap = ListCap(list);
        for (uint i = 0; i < cap; i++)
        {
            if (!ListGet(list, i).IsEmpty) return true;
        }
        return false;
    }
}
