using System.Diagnostics;
using System.Runtime.CompilerServices;
using MicroJit.Runtime;
using SharpES.Ast;
using SharpES.Jit;
using static SharpES.Constants;

[assembly: InternalsVisibleTo("SharpES.Tests")]
[assembly: InternalsVisibleTo("SharpES.Test262")]

namespace SharpES;

/// <summary>Configuration options for a <see cref="JsRuntime"/> instance.</summary>
public sealed class RuntimeOptions
{
    /// <summary>
    /// Enables tiered JIT compilation for both SharpES hot functions/loops (MicroJit) and Regine
    /// regular expressions (MicroJit and DynamicMethod IL tiers). Setting this to <see langword="false"/>
    /// disables all JIT code generation across the runtime.
    /// </summary>
    public bool EnableJit { get; set; } = true;
    /// <summary>
    /// Allows MicroJit to compile using its IR interpreter fallback when native machine-code execution
    /// is unavailable on the host (e.g. unsupported architectures or Hardened Runtime <c>CS_ENFORCEMENT</c>).
    /// Defaults to false so production runs stay on the faster SharpES register VM when native MicroJit
    /// execution is unavailable.
    /// </summary>
    public bool AllowJitInterpreterFallback { get; set; } = false;
    public int JitThreshold { get; set; } = 50;
    /// <summary>
    /// Optional explicit MicroJit optimization profile (<c>O0</c>–<c>Oz</c> or custom <see cref="OptimizationOptions"/>).
    /// When <see langword="null"/> (default), SharpES uses its built-in adaptive optimization and tiering policy.
    /// Setting this without setting <see cref="JitTiering"/> disables MicroJit internal tiering so the specified
    /// optimization level is applied directly.
    /// </summary>
    public OptimizationOptions? JitOptimization { get; set; }
    /// <summary>
    /// Optional explicit MicroJit adaptive tiered compilation settings (<see cref="TieringOptions"/>).
    /// When <see langword="null"/> (default), SharpES compiles self-recursive scalar functions and long single-entry
    /// OSR loops directly at <see cref="OptimizationLevel.O2"/>, while starting shorter/nested OSR loops and Tier 1A
    /// hot functions at <see cref="ExecutionTier.O1"/> and promoting them asynchronously to <see cref="OptimizationLevel.O2"/>.
    /// </summary>
    public TieringOptions? JitTiering { get; set; }
    public ulong HeapLimit { get; set; } = 268_435_456UL; // 256 MiB
    public long TimeoutMs { get; set; } = 0;
    public uint MaxDepth { get; set; } = 200;
    public uint MaxStack { get; set; } = 1_048_576;
    public bool GcStress { get; set; } = false;
}

/// <summary>Managed exception wrapper for uncaught JavaScript exceptions crossing the public host API.</summary>
public sealed class JsException : Exception
{
    public JsValue ThrownValue { get; }

    public JsException(JsValue thrownValue, string message) : base(message)
    {
        ThrownValue = thrownValue;
    }
}

/// <summary>
/// A native module dispatcher: runs native <paramref name="id"/> with arguments at
/// <c>Stack[baseReg..baseReg+argc]</c>. Stores the result in <see cref="JsRuntime.Ret"/> and returns true,
/// or stores a thrown value in <see cref="JsRuntime.Exc"/> and returns false.
/// </summary>
public delegate bool NativeModFn(JsRuntime rt, uint id, uint baseReg, uint argc);

/// <summary>
/// Exotic host object hook for <see cref="Constants.CLASS_HOST_EXOTIC"/> / <see cref="Constants.CLASS_HOST_ALL"/>.
/// Returns false to fall back to ordinary rules, or true when handled.
/// </summary>
public delegate bool ExoticModFn(JsRuntime rt, uint op, uint o, JsKey key, JsValue v);

/// <summary>Optional host trace callback invoked during GC marking of host objects.</summary>
public delegate void HostTraceFn(JsRuntime rt, uint cell);

/// <summary>Optional host finalizer callback invoked during GC sweep of host objects.</summary>
public delegate void HostFreeFn(JsRuntime rt, uint cell);

public readonly struct NativeMod
{
    public readonly NativeModFn Fn;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public NativeMod(NativeModFn fn) => Fn = fn;
}

public readonly struct ExoticMod
{
    public readonly ExoticModFn Fn;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ExoticMod(ExoticModFn fn) => Fn = fn;
}

public enum DefKind : byte
{
    Method = 0,
    Getter = 1,
    Setter = 2
}

/// <summary>One entry in a native module's property table. A name starting with "@@" is a well-known symbol.</summary>
public struct Def
{
    public string Name;
    public uint Id;
    public uint Len;
    public DefKind Kind;
    public bool Safe;
    public uint Flags;

    public Def(string name, uint id, uint len = 0, DefKind kind = DefKind.Method, bool safe = false, uint flags = HIDDEN)
    {
        Name = name;
        Id = id;
        Len = len;
        Kind = kind;
        Safe = safe;
        Flags = flags;
    }
}

[InlineArray(4)]
public struct UInt4
{
    private uint _e0;
}

public struct Site
{
    public JsKey Key;
    public UInt4 Shapes;
    public UInt4 Slots;
    public byte Next;
    public byte Scratch;
    public byte Parameter;
    public byte Watched;
    public uint Inherited;
    public uint Holder;
    public uint Slot;
    public uint Epoch;
    public uint InlineOffset;
}

public struct Handler
{
    public uint Frame;
    public uint Pc;
    public JsValue Env;
    public uint Dst;
    public bool Cleanup;
}

public struct Frame
{
    public uint Window;
    public uint Args;
    public uint Handler;
    public uint Pc;
    public uint Base;
    public uint Func;
    public uint Dst;
    public uint Argc;
    public uint Flags;
    public uint Realm;
    public JsValue NewTarget;
    public uint CallerRealm;
    public uint FirstSite;

    public static Frame Create() => new()
    {
        Window = NIL,
        NewTarget = JsValue.Undefined
    };
}

public struct Job
{
    public byte Kind;
    public JsValue A;
    public JsValue B;
    public JsValue C;
    public JsValue D;
    public uint Realm;
}

public struct Realm
{
    public JsValue Lexical;
}

public struct NameIC
{
    public uint Scope;
    public uint Owner;
    public uint Slot;
    public uint Module;
    public bool Writable;
    public bool Accessor;
}

public struct InlineExpr
{
    public uint Op;
    public uint Left;
    public uint Right;
}

public struct FuncInfo
{
    public uint Unit;
    public uint Index;
    public uint Start;
    public uint Regs;
    public uint End;
    public bool Ctor;
    public bool Strict;
    public FuncKind Kind;
    public bool Generator;
    public bool AsyncFn;
    public byte Prefix;
    internal byte JitState; // 0 = profiling, 1 = compiled, 2 = rejected
    public uint Leaf;
    public InlineExpr Expression;
    public uint FirstSite;
    public uint Scalar;
    public uint SelfName;
    public bool NamesValue;
    public uint ThisName;
}

public struct ScopeInfo
{
    public ArenaVec<JsKey> Names;
}

public sealed class Unit
{
    public bool Reusable;
    public uint Compiled;
    public uint FrameProgram = NIL;
    public Dictionary<uint, ArenaVec<uint>> SharedParams = new();
    public bool SyntaxLoan;
    public uint Realm;
    public AstProgram Tree = new();
    public string Name = "";
    public string? Referrer;
    public uint First;
    public ArenaVec<JsValue> Names;
    public ArenaVec<JsKey> Keys;
    public ArenaVec<NameIC> Bindings;
    public ArenaVec<uint> Lines;
    public uint Row;
    public uint Column;
    public string Origin = "";
    public ArenaVec<uint> Columns;
}

/// <summary>
/// The SharpES JavaScript runtime: flat arena heap, mark-and-sweep GC, shapes, objects, strings/ropes,
/// bytecode VM, and built-ins (direct port of blood-browser pkg/engine/js/runtime.blood).
/// </summary>
public sealed partial class JsRuntime : IDisposable
{
    private static int _serialCounter;

    // -- Options
    public readonly RuntimeOptions Options;
    internal MicroJitTier? JitTier;

    // -- Handshake between natives, core, and interpreter
    public JsValue Ret = JsValue.Undefined;
    public JsValue Exc = JsValue.Empty;
    public JsValue NewTarget = JsValue.Undefined;
    public Desc Desc = Desc.Data(JsValue.Undefined, 0);
    internal ArenaVec<JsKey> KeysBuf;

#pragma warning disable CS0649 // Fields populated by Wave 2 (VM) and Wave 3 (Builtins) partial classes
    // -- Interpreter state (internal for direct hot-loop access in VM)
    internal ArenaVec<JsValue> Stack;
    internal uint Top;
    internal uint Base;
    internal uint Pc;
    internal ArenaVec<Frame> Frames;
    internal ArenaVec<uint> Code;
    internal ArenaVec<(uint Pc, uint Pos)> CallPositions;
    internal ArenaVec<Site> Sites;
    internal ArenaVec<Handler> Handlers;
    internal ArenaVec<JsValue> Consts;
    internal ArenaVec<FuncInfo> Funcs;
    internal ArenaVec<ulong> CoverageHits;
    internal List<Unit> Units = new();
    internal ArenaVec<ScopeInfo> ScopeInfos;

    internal uint Epoch = 1;
    internal uint Absent;
    internal uint Depth;
    internal bool RecursionGuard;
    internal uint NativeLimit = 92;
    internal uint MaxDepth = 200;
    internal uint Nesting;
    internal uint OriginRow;
    internal uint OriginColumn;
    internal uint MaxStack = 1_048_576;
    internal int Fuel;
    internal long DeadlineTicks;
    internal bool Terminated;

    internal List<NativeMod> Mods = new();
    internal uint CoreMods;
    internal byte[] Quick = Array.Empty<byte>();
    internal uint ModNext = NIL;

    // -- Realms
    internal uint Realm;
    internal ArenaVec<JsValue> Intrinsics;
    internal ArenaVec<Realm> Realms;

    // -- Flat Heap Arena (heap.blood)
    internal ArenaVec<ulong> Heap;
    internal uint Bump;
    internal uint BumpEnd;
    internal Entry Entry;
    internal ArenaVec<ulong> Young;
    internal ulong Handed;
    internal ulong SiftedFrom;
    internal ulong SiftedTo;
    internal uint[] FreeLists = new uint[SMALL_LISTS];
    internal ArenaVec<ulong> Runs;
    internal ArenaVec<byte> Latin;
    internal ArenaVec<ushort> Wide;

    // -- ArrayBuffers
    internal List<byte[]> Buffers = new();
    internal ArenaVec<uint> FreeBuffers;
    internal ulong BufferBytes;

    // -- Interned string atoms
    internal uint[] Atoms = new uint[512];
    internal ulong AtomCount;

    // -- Shapes & property tables (shape.blood)
    internal ArenaVec<Shape> Shapes;
    internal ArenaVec<PropTable> Tables;
    internal Transition[] Transitions = new Transition[128];
    internal ulong TransitionCount;
    internal bool IndexProtos;
    internal ArenaVec<uint> Scratch;

    // -- Garbage Collection
    internal uint NoGc;
    internal bool OpenCall;
    internal bool Asked;
    internal ulong ReadHeap;
    internal bool GcStress;
    internal bool GcDue;
    internal bool FullDue;
    internal ulong Debt;
    internal ulong GcAt = 4_194_304;
    internal ulong GcMin = 4_194_304;
    internal ulong MetadataBytes;
    internal ulong ShedAt = SYNTAX_KEPT;
    internal ulong LiveBytes;
    internal ulong HeapLimit = 268_435_456;
    internal bool OutOfMemory;
    internal ulong GcCount;
    internal ulong GcNs;
    internal ArenaVec<uint> Marks;
    internal ArenaVec<uint> Weak;
    internal HashSet<ulong> Kept = new();
    internal ArenaVec<ulong> LiveChars;
    internal ArenaVec<ulong> LiveWide;
    internal ArenaVec<JsValue> Roots;
    internal uint Serial;
    internal ArenaVec<uint> FreeRoots;

    // -- Jobs & miscellaneous state
    internal ArenaVec<Job> Jobs;
    internal uint PromiseMod;
    internal Dictionary<uint, JsValue> PrivateSlots = new();
    internal Dictionary<uint, ulong> ResponseCells = new();
    internal uint ResponseEpoch;
    internal uint ClassMod;
    internal ulong NextJob;
    internal bool CountJobs;
    internal ulong JobThen;
    internal ulong JobAssimilate;
    internal ulong JobCall;
    internal ArenaVec<JsValue> Unhandled;
    internal ExoticMod ExoticMod;
    internal HostTraceFn? HostTrace;
    internal HostFreeFn? HostFree;
    internal ArenaVec<JsValue> SymbolRegistry;
    internal ArenaVec<JsValue> Joining;
    internal JsValue Made = JsValue.Undefined;
    internal JsValue Thrown = JsValue.Undefined;
    internal (string File, uint Line, uint Column)? ThrownAt;
    internal ulong MadeAt;
    internal ulong RandomState;
#pragma warning restore CS0649

    public JsRuntime(RuntimeOptions? options = null)
    {
        Options = options ?? new RuntimeOptions();
        HeapLimit = Options.HeapLimit;
        MaxDepth = Options.MaxDepth;
        MaxStack = Options.MaxStack;
        GcStress = Options.GcStress;
        if (Options.TimeoutMs > 0)
            SetTimeoutMs(Options.TimeoutMs);

        Serial = (uint)Interlocked.Increment(ref _serialCounter);
        if (Serial == 0) Serial = (uint)Interlocked.Increment(ref _serialCounter);

        ExoticMod = new ExoticMod(NoExotic);

        // Initialize Intrinsics for realm 0
        Intrinsics = ArenaVec<JsValue>.Filled((int)INTRINSICS, JsValue.Undefined);

        // Cell 0 is the sentinel empty list [KIND_LIST << 32, 0]
        Heap = ArenaVec<ulong>.Filled(8192, 0UL);
        Heap.Items[0] = (ulong)KIND_LIST << 32;
        Heap.Items[1] = 0UL;
        Bump = 2;
        BumpEnd = 8192;

        // Shape 0 and PropTable 0 are sentinels
        Shapes = new ArenaVec<Shape>(64);
        Shapes.Push(default);
        Tables = new ArenaVec<PropTable>(64);
        Tables.Push(new PropTable { Props = ArenaVec<Prop>.Empty, Index = ArenaVec<uint>.Empty });

        // Preallocate atoms: cell 2 = EMPTY_STRING, cells 4..514 = 256 1-char Latin-1,
        // cells 516..746 = 116 Sym.NAMES, cells 748..776 = 15 Sym.SYMBOLS.
        InitAtoms();

        // Initialize realm 0 intrinsics
        InitIntrinsics();

        // Absent sentinel cell that always holds undefined (for IC negative caching)
        JsValue nothing = NewStateObject(JsValue.Null, 0, [JsValue.Undefined]);
        Consts.Push(nothing);
        Absent = nothing.Ix + 3;

        if (Options.EnableJit && (MicroJit.Runtime.JitCompiler.IsNativeJitSupported || Options.AllowJitInterpreterFallback))
        {
            uint regCell = Alloc((uint)(MicroJitTier.MaxRegSlots + 1));
            Heap.Items[(int)regCell] = (uint)MicroJitTier.MaxRegSlots | ((ulong)KIND_RAW << 32);
            Consts.Push(JsValue.Cell(regCell));
            JitTier = new MicroJitTier(this, regCell);
            JitState = JitTier;
        }

        FindQuick();
        CoreMods = (uint)Mods.Count;
    }

    /// <summary>Releases any native executable memory slabs owned by the tiered MicroJit compiler.</summary>
    public void Dispose()
    {
        JitTier?.Dispose();
        JitTier = null;
        JitState = null;
    }

    // -- Zero-allocation error protocol -----------------------------------------------------------

    public bool HasException
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => !Exc.IsEmpty;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Fail(JsValue v)
    {
        Exc = v;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue FailVal(JsValue v)
    {
        Exc = v;
        return JsValue.Empty;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ClearException() => Exc = JsValue.Empty;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Threw(JsValue v)
    {
        Exc = v;
        return false;
    }

    public bool TypeError(string message) => Fail(NewError(P_TYPE_ERROR, message));
    public JsValue TypeErrorVal(string message) => FailVal(NewError(P_TYPE_ERROR, message));
    public bool RangeError(string message) => Fail(NewError(P_RANGE_ERROR, message));
    public JsValue RangeErrorVal(string message) => FailVal(NewError(P_RANGE_ERROR, message));
    public bool SyntaxError(string message) => Fail(NewError(P_SYNTAX_ERROR, message));
    public JsValue SyntaxErrorVal(string message) => FailVal(NewError(P_SYNTAX_ERROR, message));
    public bool ReferenceError(string message) => Fail(NewError(P_REFERENCE_ERROR, message));
    public JsValue ReferenceErrorVal(string message) => FailVal(NewError(P_REFERENCE_ERROR, message));
    public bool EvalError(string message) => Fail(NewError(P_EVAL_ERROR, message));
    public JsValue EvalErrorVal(string message) => FailVal(NewError(P_EVAL_ERROR, message));
    public bool UriError(string message) => Fail(NewError(P_URI_ERROR, message));
    public JsValue UriErrorVal(string message) => FailVal(NewError(P_URI_ERROR, message));

    public void SetHeapLimit(ulong bytes) => HeapLimit = bytes;

    public void SetTimeoutMs(long ms)
    {
        if (ms <= 0)
        {
            DeadlineTicks = 0;
            return;
        }
        DeadlineTicks = Stopwatch.GetTimestamp() + (long)(ms * (Stopwatch.Frequency / 1000.0));
        Terminated = false;
    }

    // -- Arguments & stack ------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue Arg(JsArgs a, uint i) => i < a.Argc ? Stack[(int)(a.Base + i)] : JsValue.Undefined;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue This(JsArgs a) => Stack[(int)(a.Base - 1)];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue Callee(JsArgs a) => Stack[(int)(a.Base - 2)];

    public uint Push(JsValue v)
    {
        uint at = Top;
        ReserveStack(at + 1);
        Stack[(int)at] = v;
        Top = at + 1;
        return at;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue At(uint place) => Stack[(int)place];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Put(uint place, JsValue v) => Stack[(int)place] = v;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ReserveStack(uint n)
    {
        if (n > (uint)Stack.Count) GrowStack(n);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowStack(uint n)
    {
        int to = Math.Max((int)n + 1024, Stack.Count * 2);
        Stack.Resize(to, JsValue.Undefined);
    }

    // -- Intrinsics & Realms ----------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue Proto(uint which) => Intrinsics[(int)(Realm * INTRINSICS + which)];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetIntrinsic(uint which, JsValue v) => Intrinsics[(int)(Realm * INTRINSICS + which)] = v;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue Global() => Proto(P_GLOBAL);

    public JsValue CreateRealm()
    {
        if (!NewRealm(out uint index)) return JsValue.Empty;
        return Intrinsics[(int)(index * INTRINSICS + P_GLOBAL)];
    }

    public bool DetachArrayBuffer(JsValue buffer) => Builtins.TypedArrayBuiltins.DetachArrayBuffer(this, buffer);

    public bool NewRealm(out uint realmIndex)
    {
        if (Realms.Count >= 250 || Mods.Count > 3900)
        {
            realmIndex = 0;
            return RangeError("Realm limit");
        }
        uint old = Realm;
        uint next = (uint)Realms.Count;
        Realm = next;
        try
        {
            Intrinsics.Resize(Intrinsics.Count + (int)INTRINSICS, JsValue.Undefined);
            ModNext = 0;
            InitIntrinsics();
            ModNext = NIL;
        }
        finally
        {
            Realm = old;
        }
        realmIndex = next;
        return true;
    }

    private void InitAtoms()
    {
        JsValue empty = StringCell(0, 0, false);
        Consts.Push(empty);
        for (uint i = 0; i < 256; i++)
        {
            Latin.Push((byte)i);
            JsValue c = StringCell(i, 1, false);
            Consts.Push(c);
        }
        foreach (string s in Sym.NAMES)
        {
            JsKey k = Key(s);
            Consts.Push(new JsValue(k.Bits));
        }
        foreach (string _ in Sym.SYMBOLS)
        {
            JsValue v = NewSymbol(JsValue.Undefined);
            Consts.Push(v);
        }
        for (int i = 0; i < Sym.SYMBOLS.Length; i++)
        {
            JsValue s = Str("Symbol." + Sym.SYMBOLS[i]);
            SetVal(Sym.FIRST_SYMBOL + (uint)i * 2 + 1, s);
        }
    }

    private void InitIntrinsics()
    {
        JsValue obj = NewObjectWith(JsValue.Null, CLASS_OBJECT, 0);
        SetIntrinsic(P_OBJECT, obj);
        JsValue lexical = NewObjectWith(JsValue.Null, CLASS_ENV, 3);
        Realms.Push(new Realm { Lexical = lexical });
        JsValue global = NewObjectWith(obj, CLASS_GLOBAL, 0);
        SetIntrinsic(P_GLOBAL, global);

        uint coreMod = AddMod(new NativeMod(CoreDispatch));
        JsValue fp = NewNative(coreMod, 0, "", 0);
        ChangeProto(fp.Ix, obj.Ix);
        SetIntrinsic(P_FUNCTION, fp);

        JsValue arr = NewObjectWith(obj, CLASS_ARRAY, 1);
        SetArrayLen(arr.Ix, 0);
        SetIntrinsic(P_ARRAY, arr);

        for (uint i = P_ERROR; i <= P_ASYNC_DISPOSABLE_STACK; i++)
        {
            JsValue p = (i > P_ERROR && i <= P_SUPPRESSED_ERROR) ? Proto(P_ERROR)
                : (i >= P_ARRAY_ITERATOR && i <= P_GENERATOR) ? Proto(P_ITERATOR)
                : obj;
            JsValue v = NewObjectWith(p, CLASS_OBJECT, 0);
            SetIntrinsic(i, v);
        }

        DefineGlobal("globalThis", global);
        DefineFlags(global, Sym.UNDEFINED, JsValue.Undefined, 0);
        DefineFlags(global, Sym.NAN, JsValue.NaN, 0);
        DefineFlags(global, Sym.INFINITY, JsValue.Double(double.PositiveInfinity), 0);

        InitCoreIntrinsics(coreMod);
    }

    // -- Objects ----------------------------------------------------------------------------------

    public JsValue NewObject()
    {
        uint shape = RootShape(Proto(P_OBJECT).Ix, CLASS_OBJECT, 0, 4);
        return JsValue.Object(NewCell(shape));
    }

    public JsValue NewObjectWith(JsValue proto, byte cls, uint hidden)
    {
        uint shape = RootShape(proto.IsObject ? proto.Ix : 0u, cls, hidden, cls == CLASS_OBJECT ? 4u : 0u);
        return JsValue.Object(NewCell(shape));
    }

    public JsValue NewArray(ReadOnlySpan<JsValue> items)
    {
        JsValue v = NewArraySized((uint)items.Length);
        if (items.Length > 0)
        {
            uint list = Elems(v.Ix);
            if (list == 0)
            {
                list = NewList((uint)items.Length);
                Heap[(int)(v.Ix + 1)] = list;
            }
            ulong[] heap = Heap.Items;
            int dst = (int)list + 1;
            for (int i = 0; i < items.Length; i++)
                heap[dst + i] = items[i].Bits;
        }
        return v;
    }

    public JsValue NewArraySized(uint n)
    {
        uint shape = RootShape(Proto(P_ARRAY).Ix, CLASS_ARRAY, 1, 0);
        uint o = NewCell(shape);
        SetArrayLen(o, n);
        if (n > 0 && n <= 0x0010_0000u)
        {
            uint list = NewList(n);
            Heap[(int)(o + 1)] = list;
        }
        return JsValue.Object(o);
    }

    public void ArrayPush(JsValue o, JsValue v)
    {
        uint n = ArrayLen(o.Ix);
        if (n == NIL)
        {
            OutOfMemory = true;
            return;
        }
        SetArrayLen(o.Ix, n + 1);
        PushElem(o.Ix, n, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsDense(JsValue v) =>
        v.IsObject && KindOf(v.Ix) == CLASS_ARRAY && ArrayLen(v.Ix) <= ListCap(Elems(v.Ix));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte ClassOf(JsValue v) => v.IsObject ? KindOf(v.Ix) : (byte)0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue Hidden(JsValue o, uint i) => Val(o.Ix + 2 + i);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetHidden(JsValue o, uint i, JsValue v) => SetVal(o.Ix + 2 + i, v);

    public JsValue NewStateObject(JsValue proto, uint kind, ReadOnlySpan<JsValue> state)
    {
        JsValue o = NewObjectWith(proto, CLASS_STATE, (uint)state.Length + 1);
        SetHidden(o, 0, JsValue.Raw(kind));
        for (int i = 0; i < state.Length; i++)
            SetHidden(o, (uint)i + 1, state[i]);
        return o;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsState(JsValue v, uint kind) =>
        ClassOf(v) == CLASS_STATE && Hidden(v, 0).Bits == kind;

    // -- Properties, as scripts see them ----------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JsValue Get(JsValue v, JsKey key)
    {
        if (v.IsObject) return GetProp(v.Ix, key, v);
        return GetOfPrimitive(v, key);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsValue GetOfPrimitive(JsValue v, JsKey key)
    {
        if (v.IsString)
        {
            if (key.Bits == Sym.LENGTH.Bits) return JsValue.UInt(StrLen(v));
            if (key.IsIndex && key.Ix < StrLen(v))
            {
                Chars c = CharsOf(v);
                return StrUnit(UnitAt(c, key.Ix));
            }
        }
        JsValue p = ProtoOfPrimitive(v);
        if (p.IsUndefined)
        {
            string what = KeyText(key);
            return TypeErrorVal($"Cannot read properties of {(v.IsNull ? "null" : "undefined")} (reading '{what}')");
        }
        return GetProp(p.Ix, key, v);
    }

    public JsValue ProtoOfPrimitive(JsValue v)
    {
        if (v.IsString) return Proto(P_STRING);
        if (v.IsNumber) return Proto(P_NUMBER);
        if (v.IsBool) return Proto(P_BOOLEAN);
        if (v.IsSymbol) return Proto(P_SYMBOL);
        if (v.IsBigInt) return Proto(P_BIGINT);
        return JsValue.Undefined;
    }

    public bool Set(JsValue v, JsKey key, JsValue x)
    {
        if (!TrySet(v, key, x, out bool ok)) return false;
        if (!ok)
        {
            string name = KeyText(key);
            return TypeError($"Cannot assign to read only property '{name}' of object");
        }
        return true;
    }

    public bool TrySet(JsValue v, JsKey key, JsValue x, out bool ok)
    {
        if (v.IsObject) return SetProp(v.Ix, key, x, v, out ok);
        JsValue p = ProtoOfPrimitive(v);
        if (p.IsUndefined)
        {
            string what = KeyText(key);
            ok = false;
            return TypeError($"Cannot set properties of {(v.IsNull ? "null" : "undefined")} (setting '{what}')");
        }
        if (v.IsString && (key.Bits == Sym.LENGTH.Bits || (key.IsIndex && key.Ix < StrLen(v))))
        {
            ok = false;
            return true;
        }
        return SetProp(p.Ix, key, x, v, out ok);
    }

    public JsValue GetStr(JsValue v, string name)
    {
        JsKey k = Key(name);
        return Get(v, k);
    }

    public bool SetStr(JsValue v, string name, JsValue x)
    {
        JsKey k = Key(name);
        return Set(v, k, x);
    }

    public bool Has(JsValue o, JsKey key, out bool result) => HasProp(o.Ix, key, out result);

    public bool Delete(JsValue o, JsKey key, out bool result) => DeleteOwn(o.Ix, key, out result);

    public JsValue GetMethod(JsValue v, JsKey key)
    {
        JsValue f = Get(v, key);
        if (f.IsEmpty) return JsValue.Empty;
        if (f.IsNullish) return JsValue.Undefined;
        if (!IsCallable(f))
        {
            string t = KeyText(key);
            return TypeErrorVal($"{t} is not a function");
        }
        return f;
    }

    public JsValue Invoke(JsValue v, JsKey key, ReadOnlySpan<JsValue> args)
    {
        JsValue f = Get(v, key);
        if (f.IsEmpty) return JsValue.Empty;
        if (!IsCallable(f))
        {
            string t = KeyText(key);
            return TypeErrorVal($"{t} is not a function");
        }
        return Call(f, v, args);
    }

    public void Define(JsValue o, JsKey key, JsValue x) => DefineFlags(o, key, x, PLAIN);

    public void DefineFlags(JsValue o, JsKey key, JsValue x, uint flags)
    {
        OrdinaryDefine(o.Ix, key, Desc.Data(x, flags));
        if (key.IsIndex && KindOf(o.Ix) == CLASS_ARRAY && key.Ix >= ArrayLen(o.Ix))
            SetArrayLen(o.Ix, key.Ix + 1);
    }

    public bool Create(JsValue o, JsKey key, JsValue x)
    {
        if (!DefineOwn(o.Ix, key, Desc.Data(x, PLAIN), out bool ok)) return false;
        if (!ok)
        {
            string t = KeyText(key);
            return TypeError($"Cannot define property {t}, object is not extensible");
        }
        return true;
    }

    public void DefineGlobal(string name, JsValue v)
    {
        JsKey k = Key(name);
        DefineFlags(Global(), k, v, HIDDEN);
    }

    // -- Native functions -------------------------------------------------------------------------

    public uint AddMod(NativeMod m)
    {
        if (ModNext < CoreMods)
        {
            ModNext++;
            return ModNext - 1;
        }
        Mods.Add(m);
        return (uint)Mods.Count - 1;
    }

    private JsValue NativeCell(uint m, uint id, uint len, uint flags, JsValue name, ReadOnlySpan<JsValue> state)
    {
        uint shape = RootShape(Proto(P_FUNCTION).Ix, CLASS_NATIVE, 2u + (uint)state.Length, 0);
        uint o = NewCell(shape);
        ulong raw = m
            | ((ulong)id << 12)
            | ((ulong)Math.Min(len, 255u) << 28)
            | ((ulong)flags << 36)
            | ((ulong)Realm << 40);
        SetVal(o + 2, JsValue.Raw(raw));
        SetVal(o + 3, name);
        for (int i = 0; i < state.Length; i++)
            SetVal(o + 4 + (uint)i, state[i]);
        Heap[(int)o] |= HF_LAZY;
        return JsValue.Object(o);
    }

    public JsValue NewNative(uint m, uint id, string name, uint len)
    {
        JsValue n = Str(name);
        return NativeCell(m, id, len, 0, n, ReadOnlySpan<JsValue>.Empty);
    }

    public JsValue NodeGetter(uint m, uint id, string name, uint op)
    {
        JsValue n = Str(name);
        return NativeCell(m, id, 0, NATIVE_NODE_GETTER, n, [JsValue.Raw(op)]);
    }

    public JsValue NewNativeWith(uint m, uint id, string name, uint len, ReadOnlySpan<JsValue> state)
    {
        JsValue n = Str(name);
        return NativeCell(m, id, len, 0, n, state);
    }

    public JsValue NewCtor(uint m, uint id, string name, uint len, JsValue proto)
    {
        JsValue n = Str(name);
        JsValue f = NativeCell(m, id, len, NATIVE_CTOR, n, ReadOnlySpan<JsValue>.Empty);
        if (proto.IsObject)
        {
            Unlazy(f.Ix);
            DefineFlags(f, Sym.PROTOTYPE, proto, 0);
            DefineFlags(proto, Sym.CONSTRUCTOR, f, HIDDEN);
        }
        return f;
    }

    public void Install(JsValue o, uint m, ReadOnlySpan<Def> defs)
    {
        foreach (ref readonly Def d in defs)
        {
            JsKey key;
            JsValue name;
            if (d.Name.StartsWith("@@", StringComparison.Ordinal))
            {
                key = WellKnown(d.Name);
                name = Str($"[Symbol.{d.Name.AsSpan(2)}]");
            }
            else
            {
                key = Key(d.Name);
                name = KeyValue(key);
            }
            uint flags = d.Safe ? NATIVE_SAFE : 0u;
            if (d.Kind == DefKind.Method)
            {
                JsValue f = NativeCell(m, d.Id, d.Len, flags, name, ReadOnlySpan<JsValue>.Empty);
                DefineFlags(o, key, f, d.Flags);
                continue;
            }
            bool getter = d.Kind == DefKind.Getter;
            string full = ToUtf8(name);
            name = Str(getter ? "get " + full : "set " + full);
            JsValue fn = NativeCell(m, d.Id, getter ? 0u : 1u, flags, name, ReadOnlySpan<JsValue>.Empty);
            Desc e = getter
                ? new Desc
                {
                    Value = JsValue.Undefined,
                    Get = fn,
                    Set = JsValue.Undefined,
                    Flags = CONFIGURABLE | (d.Flags & ENUMERABLE) | HAS_GET | HAS_ENUMERABLE | HAS_CONFIGURABLE
                }
                : new Desc
                {
                    Value = JsValue.Undefined,
                    Get = JsValue.Undefined,
                    Set = fn,
                    Flags = CONFIGURABLE | (d.Flags & ENUMERABLE) | HAS_SET | HAS_ENUMERABLE | HAS_CONFIGURABLE
                };
            OrdinaryDefine(o.Ix, key, e);
        }
    }

    private static JsKey WellKnown(string name)
    {
        ReadOnlySpan<char> shortName = name.AsSpan(2);
        string[] symbols = Sym.SYMBOLS;
        for (int i = 0; i < symbols.Length; i++)
        {
            if (shortName.SequenceEqual(symbols[i].AsSpan()))
                return new JsKey(JsValue.Symbol(Sym.FIRST_SYMBOL + (uint)i * 2).Bits);
        }
        return Sym.AT_ITERATOR;
    }

    public void SetTag(JsValue o, string tag)
    {
        JsValue t = Str(tag);
        DefineFlags(o, Sym.AT_TO_STRING_TAG, t, CONFIGURABLE);
    }

    public void Unlazy(uint o)
    {
        if ((Heap[(int)o] & HF_LAZY) == 0) return;
        Heap[(int)o] &= ~HF_LAZY;
        JsValue f = JsValue.Object(o);
        if (KindOf(o) == CLASS_NATIVE)
        {
            ulong raw = Val(o + 2).Bits;
            AddProp(o, Sym.LENGTH, CONFIGURABLE, JsValue.Int((int)((raw >> 28) & 0xFF)));
            AddProp(o, Sym.NAME, CONFIGURABLE, Val(o + 3));
            return;
        }
        UnlazyClosure(f);
    }

    // -- Errors & Symbols -------------------------------------------------------------------------

    public JsValue NewError(uint which, string message)
    {
        JsValue e = NewObjectWith(Proto(which), CLASS_ERROR, 1);
        JsValue m = Str(message);
        DefineFlags(e, Sym.MESSAGE, m, HIDDEN);
        CaptureStack(e);
        Made = e;
        MadeAt = (ulong)Frames.Count;
        return e;
    }

    public string KeyText(JsKey key)
    {
        if (key.IsSymbol)
        {
            JsValue d = Val(key.Ix + 1);
            if (!d.IsString) return "Symbol()";
            string t = ToUtf8(d);
            return (Heap[(int)key.Ix] & HF_PRIVATE) != 0 ? t : $"Symbol({t})";
        }
        JsValue v = KeyValue(key);
        return ToUtf8(v);
    }

    public JsValue NewSymbol(JsValue description)
    {
        uint at = Alloc(2);
        Heap[(int)at] = Head(KIND_SYMBOL, 0, 2);
        Heap[(int)(at + 1)] = description.Bits;
        return JsValue.Symbol(at);
    }

    public JsKey NewPrivateName(JsValue description)
    {
        JsValue s = NewSymbol(description);
        Heap[(int)s.Ix] |= HF_PRIVATE;
        return new JsKey(s.Bits);
    }

    // -- Hooks ------------------------------------------------------------------------------------

    private static bool NoExotic(JsRuntime rt, uint op, uint o, JsKey key, JsValue v) => false;

    public bool Exotic(uint op, uint o, JsKey key, JsValue v, out bool done)
    {
        Exc = JsValue.Empty;
        Ret = JsValue.True;
        done = ExoticMod.Fn(this, op, o, key, v);
        if (!Exc.IsEmpty) return false;
        return true;
    }

    // -- Callable / Constructor checks ------------------------------------------------------------

    public bool IsCallable(JsValue v) => ClassOf(v) switch
    {
        CLASS_NATIVE or CLASS_FUNCTION or CLASS_BOUND or CLASS_HOST_ALL => true,
        CLASS_PROXY => (Hidden(v, 2).Bits & 3) != 0,
        _ => false
    };

    public bool IsConstructor(JsValue v)
    {
        JsValue f = v;
        while (ClassOf(f) == CLASS_BOUND)
            f = Hidden(f, 0);
        return ClassOf(f) switch
        {
            CLASS_NATIVE => (Hidden(f, 0).Bits & (1UL << 36)) != 0,
            CLASS_FUNCTION => Funcs[(int)Hidden(f, 0).Ix].Ctor,
            CLASS_PROXY => (Hidden(f, 2).Bits & 3) == 2,
            _ => false
        };
    }
}
