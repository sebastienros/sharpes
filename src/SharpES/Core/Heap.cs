using System.Diagnostics;
using System.Runtime.CompilerServices;
using static SharpES.Constants;

namespace SharpES;

/// <summary>
/// A GC root handle that outlives a native call. Release with <see cref="JsRuntime.Unroot"/>.
/// </summary>
public readonly struct Root : IEquatable<Root>
{
    public readonly uint Ix;
    public readonly uint Heap;

    public Root(uint ix, uint heap = 0)
    {
        Ix = ix;
        Heap = heap;
    }

    public bool Equals(Root other) => Ix == other.Ix && Heap == other.Heap;
    public override bool Equals(object? obj) => obj is Root r && Equals(r);
    public override int GetHashCode() => HashCode.Combine(Ix, Heap);
    public static bool operator ==(Root left, Root right) => left.Equals(right);
    public static bool operator !=(Root left, Root right) => !left.Equals(right);
}

internal struct Entry
{
    public uint Level;
    public int Young;
    public uint From;
    public uint To;
    public int Latin;
    public int Wide;
    public ulong Handed;
    public ulong Clock;
}

public sealed partial class JsRuntime
{
    internal const uint REGION = 32768;
    internal const int SMALL_LISTS = 33;
    internal const ulong LEFTOVER = 8_388_608UL;
    internal const ulong SYNTAX_KEPT = 16_777_216UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Head(byte kind, uint low, uint words) =>
        low | ((ulong)kind << 32) | ((ulong)words << 48);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong Word(uint at) => Heap.Items[(int)at];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte KindOf(uint cell) => (byte)(Heap.Items[(int)cell] >> 32);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue Val(uint at) => new(Heap.Items[(int)at]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetVal(uint at, JsValue v) => Heap.Items[(int)at] = v.Bits;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint CellWords(ulong h) => (byte)(h >> 32) switch
    {
        KIND_FREE => (uint)h,
        KIND_LIST or KIND_RAW or KIND_BIGINT => unchecked(((uint)h + 2u) & 0xFFFF_FFFEu),
        _ => (uint)(h >> 48)
    };

    /// <summary>
    /// Allocate <paramref name="words"/> words (even, >= 2) from the flat arena.
    /// Fast path is a single bump-pointer check.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Alloc(uint words)
    {
        uint at = Bump;
        if (unchecked(BumpEnd - at) >= words)
        {
            Bump = at + words;
            return at;
        }
        return AllocSlow(words);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public uint AllocSlow(uint words)
    {
        uint cls = words >> 1;
        if (cls < SMALL_LISTS)
        {
            uint at = FreeLists[(int)cls];
            if (at != 0)
            {
                FreeLists[(int)cls] = (uint)Heap.Items[(int)(at + 1)];
                HandOut(at, at + words);
                return at;
            }
        }

        // Check up to 8 newest free runs
        int n = Runs.Count;
        int check = n < 8 ? n : 8;
        for (int back = 0; back < check; back++)
        {
            int i = n - 1 - back;
            ulong run = Runs.Items[i];
            uint len = (uint)(run >> 32);
            if (len >= words)
            {
                uint at = (uint)run;
                Runs.SwapRemove(i);
                HandOut(at, at + len);
                if (words >= 1024)
                {
                    Retire(at + words, at + len);
                    return at;
                }
                Retire(Bump, BumpEnd);
                Bump = at + words;
                BumpEnd = at + len;
                return at;
            }
        }

        uint end = (uint)Heap.Count;
        if (BumpEnd != end)
        {
            Retire(Bump, BumpEnd);
            Bump = end;
        }
        uint have = end - Bump;
        uint need = words - have;
        uint cap = (uint)Heap.Capacity;
        uint nextRegion = (end + REGION) & ~(REGION - 1u);
        uint target;
        if (end + need <= cap)
        {
            target = Math.Min(cap, Math.Max(end + need, nextRegion));
        }
        else
        {
            uint minTarget = end + need;
            uint nextCap = cap == 0 ? 8192u : cap * 2u;
            while (nextCap < minTarget) nextCap *= 2u;
            target = Math.Min(nextCap, Math.Max(minTarget, nextRegion));
        }
        uint grow = target - end;
        Heap.Resize((int)target, 0UL);
        BumpEnd = target;
        HandOut(end, target);
        Charge((ulong)grow * 8UL);
        uint result = Bump;
        Bump += words;
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void HandOut(uint from, uint to)
    {
        if (Entry.Level != 0)
        {
            Young.Push(((ulong)from << 32) | to);
            Handed += to - from;
        }
    }

    internal void ChargeMetadata(ulong bytes)
    {
        MetadataBytes += bytes;
        Charge(bytes);
    }

    internal void ChargeSyntax(ulong bytes)
    {
        MetadataBytes += bytes;
        LiveBytes += bytes;
        if (MetadataBytes >= ShedAt)
        {
            FullDue = true;
            Fuel = 0;
        }
        Charge(0);
    }

    internal void ReleaseSyntax(ulong bytes)
    {
        MetadataBytes -= Math.Min(MetadataBytes, bytes);
        LiveBytes -= Math.Min(LiveBytes, bytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Charge(ulong bytes)
    {
        Debt += bytes;
        ulong limit = Asked ? ReadHeap : HeapLimit;
        if ((Debt > GcAt && !GcDue) || LiveBytes + Debt > limit)
            WantGc();
    }

    /// <summary>Return words [from..to) to small free-lists or free runs.</summary>
    public void Retire(uint from, uint to)
    {
        if (to <= from) return;
        uint len = to - from;
        ulong[] heap = Heap.Items;
        heap[(int)from] = len; // KIND_FREE = 0
        uint cls = len >> 1;
        if (cls < SMALL_LISTS)
        {
            heap[(int)(from + 1)] = FreeLists[(int)cls];
            FreeLists[(int)cls] = from;
        }
        else
        {
            heap[(int)(from + 1)] = 0;
            Runs.Push(from | ((ulong)len << 32));
        }
    }

    /// <summary>Allocate a KIND_LIST cell with room for at least <paramref name="cap"/> values, all Empty.</summary>
    public uint NewList(uint cap)
    {
        uint n = cap | 1u;
        uint at = Alloc(n + 1);
        ulong[] heap = Heap.Items;
        heap[(int)at] = n | ((ulong)KIND_LIST << 32);
        heap.AsSpan((int)(at + 1), (int)n).Fill(JsValue.Empty.Bits);
        return at;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ListCap(uint list) => (uint)Heap.Items[(int)list];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue ListGet(uint list, uint i) => new(Heap.Items[(int)(list + 1 + i)]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ListSet(uint list, uint i, JsValue v) => Heap.Items[(int)(list + 1 + i)] = v.Bits;

    /// <summary>Grow a list cell and immediately retire the old one.</summary>
    public uint GrowList(uint list, uint cap)
    {
        uint old = ListCap(list);
        uint at = NewList(cap);
        uint n = Math.Min(old, ListCap(at));
        if (n > 0)
            Heap.CopyWithin((int)(at + 1), (int)(list + 1), (int)n);
        if (list != 0)
            Retire(list, list + old + 1);
        return at;
    }

    public uint NewAccessor(JsValue get, JsValue set)
    {
        uint at = Alloc(4);
        ulong[] heap = Heap.Items;
        heap[(int)at] = Head(KIND_ACCESSOR, 0, 4);
        heap[(int)(at + 1)] = get.Bits;
        heap[(int)(at + 2)] = set.Bits;
        heap[(int)(at + 3)] = 0;
        return at;
    }

    /// <summary>Allocate a KIND_SCOPE cell with <paramref name="n"/> slots initialized to Empty.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint NewScope(uint parent, uint n)
    {
        uint words = unchecked((n + 2u) & 0xFFFEu);
        uint at = Alloc(words);
        ulong[] heap = Heap.Items;
        heap[(int)at] = Head(KIND_SCOPE, parent, words);
        heap.AsSpan((int)(at + 1), (int)(words - 1)).Fill(JsValue.Empty.Bits);
        return at;
    }

    /// <summary>Allocate a KIND_BIGINT cell with sign and little-endian 64-bit magnitude digits.</summary>
    public JsValue NewBigInt(bool negative, ReadOnlySpan<ulong> digits)
    {
        uint n = (uint)digits.Length;
        uint words = unchecked((n + 2u) & 0xFFFF_FFFEu);
        uint at = Alloc(words);
        ulong[] heap = Heap.Items;
        heap[(int)at] = n | ((ulong)KIND_BIGINT << 32) | (negative && n > 0 ? HF_NEG : 0UL);
        heap[(int)(at + (n | 1u))] = 0;
        for (int i = 0; i < (int)n; i++)
            heap[(int)at + 1 + i] = digits[i];
        return JsValue.BigInt(at);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<ulong> BigIntDigits(JsValue v)
    {
        int at = (int)v.Ix;
        int len = (int)(uint)Heap.Items[at];
        return new ReadOnlySpan<ulong>(Heap.Items, at + 1, len);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool BigIntNegative(JsValue v) => (Heap.Items[(int)v.Ix] & HF_NEG) != 0;

    // -- Roots ------------------------------------------------------------------------------------

    public Root Root(JsValue v)
    {
        if (FreeRoots.Count > 0)
        {
            uint ix = FreeRoots.Pop();
            Roots[(int)ix] = v;
            return new Root(ix, Serial);
        }
        Roots.Push(v);
        return new Root((uint)(Roots.Count - 1), Serial);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Owns(Root r) => r.Ix < (uint)Roots.Count && (r.Heap == 0 || r.Heap == Serial);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue Rooted(Root r) => Owns(r) ? Roots[(int)r.Ix] : JsValue.Undefined;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetRoot(Root r, JsValue v)
    {
        if (Owns(r)) Roots[(int)r.Ix] = v;
    }

    public void Unroot(Root r)
    {
        if (!Owns(r)) return;
        Roots[(int)r.Ix] = JsValue.Undefined;
        FreeRoots.Push(r.Ix);
    }

    // -- Marking ----------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Mark(JsValue v)
    {
        if (v.Bits >= JsValue.OBJECT_BITS) MarkCell(v.Ix);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void MarkCell(uint cell)
    {
        ulong h = Heap.Items[(int)cell];
        if ((h & HF_MARK) == 0)
        {
            Heap.Items[(int)cell] = h | HF_MARK;
            Marks.Push(cell);
        }
    }

    private void MarkWords(uint from, uint to)
    {
        ulong[] heap = Heap.Items;
        for (uint i = from; i < to; i++)
        {
            ulong bits = heap[(int)i];
            if (bits >= JsValue.OBJECT_BITS)
                MarkCell((uint)bits);
        }
    }

    private void MarkShape(uint shape)
    {
        ref Shape s = ref Shapes[(int)shape];
        if (s.Marked) return;
        s.Marked = true;
        if (s.Proto != 0) MarkCell(s.Proto);
        ref PropTable t = ref Tables[(int)s.Table];
        if (!t.Marked)
        {
            t.Marked = true;
            for (int i = 0; i < t.Props.Count; i++)
            {
                ulong k = t.Props.Items[i].Key;
                if (k >= JsValue.OBJECT_BITS) MarkCell((uint)k);
            }
        }
    }

    internal void DrainMarks()
    {
        while (Marks.Count > 0)
        {
            uint at = Marks.Pop();
            ulong h = Heap.Items[(int)at];
            byte kind = (byte)(h >> 32);
            if (PrivateSlots.Count > 0 && kind >= CLASS_OBJECT)
            {
                if (PrivateSlots.TryGetValue(at, out JsValue record))
                    Mark(record);
            }
            switch (kind)
            {
                case KIND_LIST:
                    MarkWords(at + 1, at + 1 + (uint)h);
                    break;
                case KIND_STRING:
                    if ((h & HF_ROPE) != 0)
                    {
                        ulong w = Heap.Items[(int)(at + 1)];
                        MarkCell((uint)w);
                        MarkCell((uint)(w >> 32));
                    }
                    break;
                case KIND_SYMBOL:
                    MarkWords(at + 1, at + 2);
                    break;
                case KIND_SCOPE:
                    if ((uint)h != 0) MarkCell((uint)h);
                    MarkWords(at + 1, at + (uint)(h >> 48));
                    break;
                case KIND_ACCESSOR:
                    MarkWords(at + 1, at + 3);
                    break;
                case KIND_BIGINT:
                case KIND_RAW:
                case KIND_FREE:
                    break;
                case CLASS_WEAK_REF:
                    // Target in slot 0 is not marked; cleared in MarkEphemerons if unreachable
                    MarkShape((uint)h);
                    {
                        ulong w = Heap.Items[(int)(at + 1)];
                        MarkCell((uint)w);
                        MarkCell((uint)(w >> 32));
                    }
                    MarkWords(at + 3, at + (uint)(h >> 48));
                    Weak.Push(at);
                    break;
                case CLASS_WEAK_MAP:
                    // Slot 0 is the table list of (key, value) pairs; traced in MarkEphemerons
                    MarkShape((uint)h);
                    {
                        ulong w = Heap.Items[(int)(at + 1)];
                        MarkCell((uint)w);
                        MarkCell((uint)(w >> 32));
                    }
                    MarkWords(at + 3, at + (uint)(h >> 48));
                    Weak.Push(at);
                    break;
                default:
                    if (HostTrace is not null && (kind == CLASS_HOST || kind == CLASS_HOST_EXOTIC || kind == CLASS_HOST_ALL || kind == CLASS_GLOBAL))
                        HostTrace(this, at);
                    MarkShape((uint)h);
                    {
                        ulong w = Heap.Items[(int)(at + 1)];
                        MarkCell((uint)w);
                        MarkCell((uint)(w >> 32));
                    }
                    MarkWords(at + 2, at + (uint)(h >> 48));
                    break;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Reached(uint o) => (Heap.Items[(int)o] & HF_MARK) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsMarked(JsValue v) => v.Bits < JsValue.OBJECT_BITS || (Heap.Items[(int)v.Ix] & HF_MARK) != 0;

    public void KeptClear()
    {
        if (Frames.Count == 0) Kept.Clear();
    }

    private void MarkEphemerons()
    {
        bool again = true;
        while (again)
        {
            again = false;
            int k = 0;
            while (k < Weak.Count)
            {
                uint o = Weak.Items[k++];
                if (KindOf(o) != CLASS_WEAK_MAP) continue;
                JsValue t = Val(o + 2);
                if (!t.IsCell) continue;
                uint table = t.Ix;
                Heap.Items[(int)table] |= HF_MARK;
                uint cap = ListCap(table);
                for (uint i = 0; i + 1 < cap; i += 2)
                {
                    JsValue key = ListGet(table, i);
                    if (!key.IsEmpty && key.Bits >= JsValue.OBJECT_BITS && IsMarked(key))
                    {
                        JsValue v = ListGet(table, i + 1);
                        if (!IsMarked(v))
                        {
                            Mark(v);
                            again = true;
                        }
                    }
                }
            }
            DrainMarks();
        }

        for (int k = 0; k < Weak.Count; k++)
        {
            uint o = Weak.Items[k];
            JsValue t = Val(o + 2);
            if (KindOf(o) == CLASS_WEAK_REF)
            {
                if (!IsMarked(t)) ClearWeakRef(o);
                continue;
            }
            if (!t.IsCell) continue;
            uint table = t.Ix;
            uint cap = ListCap(table);
            for (uint i = 0; i + 1 < cap; i += 2)
            {
                JsValue key = ListGet(table, i);
                if (key.Bits >= JsValue.OBJECT_BITS && !IsMarked(key))
                {
                    // Tombstone keeps open-addressing probe sequences intact
                    ListSet(table, i, JsValue.Null);
                    ListSet(table, i + 1, JsValue.Empty);
                }
            }
        }
    }

    // -- Scheduling & Safepoints ------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WantGc()
    {
        GcDue = true;
        Fuel = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Refuel() => Fuel = GcStress ? 0 : 256;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Safepoint()
    {
        if (NoGc == 0 && (FullDue || (Debt >= 4 * LEFTOVER && HeapPressure())))
        {
            Collect();
        }
        else if (GcDue || GcStress)
        {
            if (NoGc == 0) Collect();
            else if (NoGc == Entry.Level) CollectYoung();
        }
    }

    public void Tidy()
    {
        if ((!GcDue && !FullDue && !GcStress) || NoGc != 0 || Frames.Count != 0) return;
        Collect();
        if (LiveBytes <= HeapLimit) OutOfMemory = false;
    }

    public uint Relax()
    {
        uint held = NoGc;
        if (held == 1 && Frames.Count == 0) NoGc = 0;
        return held;
    }

    public void Restrict(uint held) => NoGc = held;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Collect()
    {
        Entry = default;
        Young.Clear();
        Collection(partial: false);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Entry Enter()
    {
        Entry before = Entry;
        if (NoGc != before.Level)
        {
            Entry = NoGc == 0
                ? default
                : new Entry
                {
                    Level = NoGc,
                    Young = Young.Count,
                    From = Bump,
                    To = BumpEnd,
                    Handed = Handed,
                    Latin = Latin.Count,
                    Wide = Wide.Count,
                    Clock = (ulong)GC.GetTotalAllocatedBytes(precise: false)
                };
        }
        return before;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void LastChance(JsValue result)
    {
        if (Entry.Level == 0 || NoGc != Entry.Level) return;
        ulong floor = Math.Max(SiftedFrom, Entry.Handed);
        ulong seen = SiftedTo > floor ? SiftedTo - floor : 0;
        ulong words = Handed - Entry.Handed - seen;
        if (words * 8 < LEFTOVER || words * 32 < LiveBytes) return;
        uint top = Top;
        Push(result);
        CollectYoung();
        Top = top;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Leave(Entry before)
    {
        Entry = before;
        if (before.Level == 0) Young.Clear();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void CollectYoung() => Collection(partial: true);

    private void MarkOlder()
    {
        Entry e = Entry;
        if (e.To > e.From)
            Young.Push(((ulong)e.From << 32) | e.To);

        int count = Young.Count - e.Young;
        if (count > 0)
        {
            Span<ulong> list = Young.Slice(e.Young, count);
            list.Sort();
            int write = e.Young;
            for (int i = 0; i < count; i++)
            {
                ulong r = Young.Items[e.Young + i];
                if (write > e.Young && (r >> 32) <= (Young.Items[write - 1] & 0xFFFF_FFFFUL))
                {
                    ulong last = Young.Items[write - 1];
                    Young.Items[write - 1] = (last & 0xFFFF_FFFF_0000_0000UL) | Math.Max(last & 0xFFFF_FFFFUL, r & 0xFFFF_FFFFUL);
                }
                else
                {
                    Young.Items[write++] = r;
                }
            }
            Young.Truncate(write);
        }

        int k = e.Young;
        uint at = 2;
        uint end = (uint)Heap.Count;
        while (at < end)
        {
            ulong h = Heap.Items[(int)at];
            while (k < Young.Count && (uint)Young.Items[k] <= at) k++;
            bool old = k >= Young.Count || (uint)(Young.Items[k] >> 32) > at;
            byte kind = (byte)(h >> 32);
            if ((h & HF_MARK) == 0 && kind != KIND_FREE)
            {
                if (old)
                {
                    MarkCell(at);
                    DrainMarks();
                }
            }
            at += CellWords(h);
        }
    }

    private bool HeapPressure() => LiveBytes + Debt >= HeapLimit - HeapLimit / 4;

    private void ShedSyntax()
    {
        if (MetadataBytes < SYNTAX_KEPT && !GcStress) return;
        for (int i = 0; i < Units.Count; i++)
        {
            Unit u = Units[i];
            if (u.First < (uint)Funcs.Count && Funcs[(int)u.First].Start == NIL) continue;
            if (u.SyntaxLoan || u.FrameProgram != NIL) continue;
            ulong freed = ShedSyntaxProgram(u.Tree);
            if (freed == 0) continue;
            u.Reusable = false;
            ReleaseSyntax(freed);
        }
        ShedAt = MetadataBytes + SYNTAX_KEPT;
    }

    private void Collection(bool partial)
    {
        long t0 = Stopwatch.GetTimestamp();
        if (!partial) ShedSyntax();
        Retire(Bump, BumpEnd);
        Bump = 0;
        BumpEnd = 0;
        Marks.Clear();
        Weak.Clear();
        for (int i = 0; i < Shapes.Count; i++) Shapes.Items[i].Marked = false;
        for (int i = 0; i < Tables.Count; i++) Tables.Items[i].Marked = false;

        MarkRoots();
        DrainMarks();
        if (partial) MarkOlder();
        MarkEphemerons();

        // Sweep dead interned atoms
        uint[] atoms = Atoms;
        ulong[] heap = Heap.Items;
        for (int i = 0; i < atoms.Length; i++)
        {
            uint c = atoms[i];
            if (c > DEAD_ATOM && (heap[(int)c] & HF_MARK) == 0)
                atoms[i] = DEAD_ATOM;
        }

        Sweep();
        GcCount++;
        Debt = 0;
        GcDue = false;
        SiftedFrom = partial ? Entry.Handed : 0;
        SiftedTo = Handed;
        GcAt = Math.Max(GcMin, LiveBytes);
        long elapsed = Stopwatch.GetTimestamp() - t0;
        GcNs += (ulong)(elapsed * 1_000_000_000.0 / Stopwatch.Frequency);

        if (!partial && FullDue && LiveBytes <= HeapLimit) OutOfMemory = false;
        FullDue = partial && HeapPressure();
        if (LiveBytes > HeapLimit) OutOfMemory = true;
    }

    private void MarkRoots()
    {
        foreach (ulong bits in Kept) Mark(new JsValue(bits));
        for (int i = 0; i < Intrinsics.Count; i++) Mark(Intrinsics.Items[i]);
        for (int i = 0; i < Realms.Count; i++) Mark(Realms.Items[i].Lexical);
        for (int i = 0; i < SymbolRegistry.Count; i++) Mark(SymbolRegistry.Items[i]);
        for (int i = 0; i < Unhandled.Count; i++) Mark(Unhandled.Items[i]);

        int top = Math.Min((int)Top, Stack.Count);
        for (int i = 0; i < top; i++) Mark(Stack.Items[i]);
        for (int i = top; i < Stack.Count; i++) Stack.Items[i] = JsValue.Undefined;

        for (int i = 0; i < Roots.Count; i++) Mark(Roots.Items[i]);
        for (int i = 0; i < Consts.Count; i++) Mark(Consts.Items[i]);

        for (int i = 0; i < Units.Count; i++)
        {
            ref ArenaVec<JsValue> names = ref Units[i].Names;
            for (int j = 0; j < names.Count; j++) Mark(names.Items[j]);
        }

        for (int i = 0; i < Jobs.Count; i++)
        {
            ref Job j = ref Jobs.Items[i];
            Mark(j.A);
            Mark(j.B);
            Mark(j.C);
            Mark(j.D);
        }

        for (int i = 0; i < Handlers.Count; i++) Mark(Handlers.Items[i].Env);
        for (int i = 0; i < Frames.Count; i++) Mark(Frames.Items[i].NewTarget);

        Mark(Ret);
        Mark(Exc);
        Mark(NewTarget);

        // Keep all shapes alive because inline caches reference shape IDs directly
        for (uint i = 1; i < (uint)Shapes.Count; i++) MarkShape(i);
    }

    private void Sweep()
    {
        Array.Clear(FreeLists);
        Runs.Clear();
        LiveChars.Clear();
        LiveWide.Clear();

        uint at = 2;
        uint end = (uint)Heap.Count;
        uint run = 0;
        ulong live = 0;
        ulong[] heap = Heap.Items;

        while (at < end)
        {
            ulong h = heap[(int)at];
            uint n = CellWords(h);
            if ((h & HF_MARK) != 0)
            {
                heap[(int)at] = h & ~HF_MARK;
                if ((byte)(h >> 32) == KIND_STRING && (h & HF_ROPE) == 0)
                {
                    ulong e = (heap[(int)(at + 1)] << 32) | at;
                    if ((h & HF_WIDE) != 0) LiveWide.Push(e);
                    else LiveChars.Push(e);
                }
                if (run != 0)
                {
                    Retire(run, at);
                    run = 0;
                }
                live += n;
            }
            else
            {
                byte kind = (byte)(h >> 32);
                if (kind == KIND_STRING && ResponseCells.Count > 0) ResponseCells.Remove(at);
                if (kind >= CLASS_OBJECT && PrivateSlots.Count > 0) PrivateSlots.Remove(at);
                if (HostFree is not null && (kind == CLASS_HOST || kind == CLASS_HOST_EXOTIC || kind == CLASS_HOST_ALL))
                    HostFree(this, at);
                if (kind == CLASS_ARRAY_BUFFER) FinalizeBuffer(at);
                if (run == 0) run = at;
            }
            at += n;
        }
        if (run != 0) Retire(run, end);
        heap[0] = (ulong)KIND_LIST << 32;

        ulong before = (ulong)Latin.Count + (ulong)Wide.Count * 2UL;
        if (before > 1_048_576UL || before > HeapLimit / 4UL)
            CompactText();

        LiveBytes = live * 8UL + (ulong)Latin.Count + (ulong)Wide.Count * 2UL + BufferBytes + MetadataBytes;
    }

    /// <summary>Force text compaction (public/internal helper for testing and explicit compaction).</summary>
    internal void CompactText()
    {
        ulong[] heap = Heap.Items;

        LiveChars.AsSpan().Sort();
        int to = 0;
        int from = 0;
        int end = Entry.Latin;
        for (int i = 0; i < LiveChars.Count; i++)
        {
            ulong entry = LiveChars.Items[i];
            uint cell = (uint)entry;
            int off = (int)(entry >> 32);
            int len = (int)(uint)heap[(int)cell];
            if (off >= end)
            {
                if (end > from)
                {
                    if (to != from) Latin.CopyWithin(to, from, end - from);
                    to += end - from;
                }
                from = off;
                end = off;
            }
            if (off + len > end) end = off + len;
            heap[(int)(cell + 1)] = (heap[(int)(cell + 1)] & 0xFFFF_FFFF_0000_0000UL) | (uint)(to + (off - from));
        }
        if (end > from)
        {
            if (to != from) Latin.CopyWithin(to, from, end - from);
            to += end - from;
        }
        Latin.Truncate(to);

        LiveWide.AsSpan().Sort();
        to = 0;
        from = 0;
        end = Entry.Wide;
        for (int i = 0; i < LiveWide.Count; i++)
        {
            ulong entry = LiveWide.Items[i];
            uint cell = (uint)entry;
            int off = (int)(entry >> 32);
            int len = (int)(uint)heap[(int)cell];
            if (off >= end)
            {
                if (end > from)
                {
                    if (to != from) Wide.CopyWithin(to, from, end - from);
                    to += end - from;
                }
                from = off;
                end = off;
            }
            if (off + len > end) end = off + len;
            heap[(int)(cell + 1)] = (heap[(int)(cell + 1)] & 0xFFFF_FFFF_0000_0000UL) | (uint)(to + (off - from));
        }
        if (end > from)
        {
            if (to != from) Wide.CopyWithin(to, from, end - from);
            to += end - from;
        }
        Wide.Truncate(to);
    }

    private void FinalizeBuffer(uint o)
    {
        JsValue v = Val(o + 2);
        if (v.IsInt && v.AsInt >= 0)
        {
            int i = v.AsInt;
            if (i < Buffers.Count)
            {
                BufferBytes -= Math.Min(BufferBytes, (ulong)Buffers[i].Length);
                Buffers[i] = Array.Empty<byte>();
                FreeBuffers.Push((uint)i);
            }
        }
    }

    public ArenaVec<uint> AllObjects()
    {
        Collect();
        var result = new ArenaVec<uint>(64);
        uint at = 2;
        uint end = (uint)Heap.Count;
        ulong[] heap = Heap.Items;
        while (at < end)
        {
            ulong h = heap[(int)at];
            uint n = CellWords(h);
            if (n == 0) break;
            if ((byte)(h >> 32) >= CLASS_OBJECT) result.Push(at);
            at += n;
        }
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong CellBytes(uint o) => (ulong)CellWords(Heap.Items[(int)o]) * 8UL;
}
